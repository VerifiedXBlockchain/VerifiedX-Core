using LiteDB;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Whether the Bitcoin report signers take part (from <see cref="Globals.SignerEndorsementHeight"/>). A seat was kept by
    /// heartbeats alone, and a report needs two thirds of the set: seats that never sign, whether withheld or an honest
    /// validator whose Bitcoin connection had stopped, counted toward the quorum and gave nothing, and the chain did not
    /// show which they were. A third of them stalled attestation for good.
    ///
    /// Each signer now endorses, in its own heartbeat, the report it signed last: its signature over that report's hash,
    /// recorded on chain. That signature is a valid report signature, so a seat cannot keep its place and still withhold
    /// it (report builders take endorsements from the chain), and nobody can endorse for another. An epoch is judged two
    /// epochs on, once every heartbeat of it has had time to land: a member that neither signed a report mined under the
    /// epoch nor endorsed a hash that was mined or that more than half the set endorsed sits out the following epochs,
    /// until it endorses such a hash. An epoch with no mined report and no majority hash judges nobody. At most a third
    /// of the eligible validators are benched, so the set always holds two thirds of them.
    /// </summary>
    public static class BtcSignerAttendance
    {
        /// <summary>The heartbeat field an endorsement is carried in.</summary>
        public const string HeartbeatField = "ReportEndorsement";
        /// <summary>Endorsements kept per validator per epoch: the newest.</summary>
        public const int EndorsementsKept = 4;

        /// <summary>An endorsement as a heartbeat carries it.</summary>
        public sealed class Endorsement
        {
            public long Epoch { get; set; }
            public string ReportHash { get; set; } = "";
            public string Signature { get; set; } = "";
        }

        /// <summary>Reads a heartbeat's endorsement; false when it carries none or it does not have the shape.</summary>
        public static bool TryRead(string? heartbeatData, long vfxHeight, out Endorsement endorsement)
        {
            endorsement = new Endorsement();
            if (string.IsNullOrEmpty(heartbeatData)) return false;
            try
            {
                if (ConsensusData.ParseObjectNoDates(heartbeatData, vfxHeight)[HeartbeatField] is not JObject e) return false;
                var epoch = e["Epoch"];
                var hash = e["ReportHash"];
                var signature = e["Signature"];
                if (epoch?.Type != JTokenType.Integer || hash?.Type != JTokenType.String || signature?.Type != JTokenType.String) return false;
                endorsement = new Endorsement { Epoch = epoch.Value<long>(), ReportHash = hash.Value<string>()!, Signature = signature.Value<string>()! };
                return true;
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return false; }
        }

        /// <summary>
        /// Why <paramref name="address"/>'s endorsement in a heartbeat of the block at <paramref name="vfxHeight"/> is not
        /// taken, or null: of this epoch or the one before, a report hash, from a member of that epoch's set or one it
        /// benched, signed by the address over that hash as a report signature is, in its one spelling.
        /// </summary>
        public static string? Refusal(string? address, Endorsement endorsement, long vfxHeight, LiteDatabase? db = null) =>
            Refusal(address, endorsement, vfxHeight, db, out _);

        /// <summary>
        /// <see cref="Refusal(string?, Endorsement, long, LiteDatabase?)"/>, with the epoch's signer-set row it read when the
        /// endorsement is taken. Everything judged on the endorsement alone (its epoch, its hash, its signature) comes before the
        /// row is read: the row grows with the set and its endorsements, and a heartbeat that fails on its own is refused without
        /// it. The verdict is the same in either order; only what a refused heartbeat costs changes.
        /// </summary>
        public static string? Refusal(string? address, Endorsement endorsement, long vfxHeight, LiteDatabase? db, out AttestationSignerSetRow? set)
        {
            set = null;
            if (string.IsNullOrEmpty(address)) return "no address";
            var current = BtcAttestRules.EpochOf(vfxHeight);
            if (endorsement.Epoch != current && endorsement.Epoch != current - 1) return "an endorsement is of this epoch or the one before";
            if (endorsement.ReportHash.Length != 64 || !endorsement.ReportHash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                return "an endorsement names a report hash";
            var halves = endorsement.Signature.Split('.', 2);
            if (halves.Length != 2 || !SignatureSpelling.IsCanonical(halves[0], halves[1])) return "the signature is not in its one spelling";
            if (!SignatureService.VerifySignature(address, BtcReport.SigningMessage(endorsement.ReportHash), endorsement.Signature))
                return "the signature is not the endorser's over that report";
            var row = BtcAttestStore.SignerSet(endorsement.Epoch, db);
            // A seat suspended for an attestation outage endorses too: a report signature on chain is how it comes back (BtcReportOutage.HeldBack).
            if (row == null || !(row.Addresses.Contains(address, StringComparer.Ordinal) || (row.Benched?.Contains(address, StringComparer.Ordinal) ?? false)
                                 || (BtcReportOutage.Active(vfxHeight) && BtcReportOutage.IsSuspended(address, vfxHeight, db))))
                return "the endorser is not a signer of that epoch, nor benched in it";
            set = row;
            return null;
        }

        /// <summary>Records a heartbeat's endorsement when it is taken (applied blocks only; a heartbeat is never refused for it).</summary>
        public static void OnHeartbeat(Transaction tx, long vfxHeight, LiteDatabase? db = null)
        {
            if (vfxHeight < Globals.SignerEndorsementHeight || tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) return;
            // The row the check read is the one written: read once a heartbeat, not twice.
            if (!TryRead(tx.Data, vfxHeight, out var endorsement) || Refusal(tx.FromAddress, endorsement, vfxHeight, db, out var row) != null || row == null) return;
            row.Endorsements ??= new Dictionary<string, List<ReportEndorsementEntry>>(StringComparer.Ordinal);
            var kept = row.Endorsements.TryGetValue(tx.FromAddress, out var list) ? list : new List<ReportEndorsementEntry>();
            kept.RemoveAll(e => e.ReportHash == endorsement.ReportHash);
            kept.Add(new ReportEndorsementEntry { ReportHash = endorsement.ReportHash, Signature = endorsement.Signature, AtVfxHeight = vfxHeight });
            row.Endorsements[tx.FromAddress] = kept.Skip(Math.Max(0, kept.Count - EndorsementsKept)).ToList();
            BtcAttestStore.SaveSignerSet(row, db);
        }

        /// <summary>Records a mined report or rewind under its signer epoch: its hash, and who signed it.</summary>
        public static void OnMined(BtcReport report, string reportHash, long vfxHeight, LiteDatabase? db = null)
        {
            if (vfxHeight < Globals.SignerEndorsementHeight) return;
            var row = BtcAttestStore.SignerSet(report.SignerEpoch, db);
            if (row == null) return;
            row.MinedReports ??= new List<string>();
            if (!row.MinedReports.Contains(reportHash, StringComparer.Ordinal)) row.MinedReports.Add(reportHash);
            row.SignedMined = (row.SignedMined ?? new List<string>())
                .Union((report.Signatures ?? new List<BtcReportSignature>()).Select(s => s.ValidatorAddress), StringComparer.Ordinal)
                .OrderBy(a => a, StringComparer.Ordinal).ToList();
            BtcAttestStore.SaveSignerSet(row, db);
        }

        /// <summary>The endorsements on chain of a report under its signer epoch, by members of that epoch's set: signatures a report can carry.</summary>
        public static List<BtcReportSignature> EndorsedSignatures(string reportHash, long epoch, LiteDatabase? db = null)
        {
            var set = BtcAttestStore.SignerSet(epoch, db);
            if (set?.Endorsements == null) return new List<BtcReportSignature>();
            var members = new HashSet<string>(set.Addresses, StringComparer.Ordinal);
            return set.Endorsements
                .Where(e => members.Contains(e.Key))
                .SelectMany(e => e.Value.Where(x => x.ReportHash == reportHash).Select(x => new BtcReportSignature { ValidatorAddress = e.Key, Signature = x.Signature }))
                .ToList();
        }

        /// <summary>
        /// Who sits out the epoch starting with <paramref name="epoch"/>, of <paramref name="eligible"/>: those benched for the
        /// epoch before, and the members of the epoch two before that did not take part in it, less whoever took part in
        /// it. At most a third of the eligible, and never so many that fewer than the minimum of signers are left.
        /// </summary>
        public static List<string> Bench(long epoch, IReadOnlyCollection<string> eligible, LiteDatabase? db = null)
        {
            var stillEligible = new HashSet<string>(eligible, StringComparer.Ordinal);
            var bench = new SortedSet<string>((BtcAttestStore.SignerSet(epoch - 1, db)?.Benched ?? new List<string>()).Where(stillEligible.Contains), StringComparer.Ordinal);
            var judged = BtcAttestStore.SignerSet(epoch - 2, db);
            if (judged != null && judged.AtVfxHeight >= Globals.SignerEndorsementHeight)
            {
                var endorsements = judged.Endorsements ?? new Dictionary<string, List<ReportEndorsementEntry>>();
                var members = new HashSet<string>(judged.Addresses, StringComparer.Ordinal);
                var known = new HashSet<string>(judged.MinedReports ?? new List<string>(), StringComparer.Ordinal);
                foreach (var majority in endorsements.Where(e => members.Contains(e.Key))
                             .SelectMany(e => e.Value.Select(x => x.ReportHash).Distinct().Select(h => (h, e.Key)))
                             .GroupBy(x => x.h, StringComparer.Ordinal)
                             .Where(g => g.Count() * 2 > judged.Addresses.Count))
                    known.Add(majority.Key);
                if (known.Count > 0)
                {
                    var tookPart = new HashSet<string>(judged.SignedMined ?? new List<string>(), StringComparer.Ordinal);
                    foreach (var e in endorsements.Where(e => e.Value.Any(x => known.Contains(x.ReportHash))))
                        tookPart.Add(e.Key);
                    bench.ExceptWith(tookPart);
                    foreach (var member in judged.Addresses.Where(m => !tookPart.Contains(m) && stillEligible.Contains(m)))
                        bench.Add(member);
                }
            }
            var most = Math.Max(0, Math.Min(eligible.Count / 3, eligible.Count - BtcAttestRules.MinSigners));
            return bench.Take(most).ToList();
        }
    }
}
