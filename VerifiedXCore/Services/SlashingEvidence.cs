using LiteDB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>A validator's recorded equivocation (TM-S3), as chain state holds it. The id is the validator's address.</summary>
    public sealed class ValidatorEvidenceRow
    {
        [BsonId] public string Address { get; set; } = "";
        /// <summary><see cref="SlashingEvidence.AttestationKind"/> or <see cref="SlashingEvidence.ElectionKind"/>.</summary>
        public string Kind { get; set; } = "";
        /// <summary>The height of the older of the two messages (an attestation's height, a record's effective height).</summary>
        public long MessageHeight { get; set; }
        public string TransactionHash { get; set; } = "";
        public string SubmittedBy { get; set; } = "";
        public long RecordedAtHeight { get; set; }
        /// <summary>The evidence as it was sent: both messages and both signatures, for anyone to check again.</summary>
        public string Evidence { get; set; } = "";
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// Evidence that one validator key signed two conflicting messages (trust model of 3 December 2026, TM-S3): two block
    /// attestations for one chain and height with different hashes, or two emergency election records for one chain,
    /// epoch and rung. From <see cref="Globals.EvidenceRecordHeight"/> any account may send it as an ordinary transaction
    /// with the normal fee; nothing is paid for it. Every node checks it from the evidence and the bond row alone:
    /// both messages must be in the form that names this chain (an old-format message is never taken), the older of the
    /// two inside <see cref="WindowBlocks"/> of the block, and the signer bonded. The first accepted evidence against an
    /// address is recorded in chain state; nothing else changes. Nobody is burned or ejected, and P is untouched.
    /// </summary>
    public static class SlashingEvidence
    {
        public const string Collection = "validator_evidence";
        public const string AttestationKind = "Attestation";
        public const string ElectionKind = "Election";
        /// <summary>
        /// The older message must be at most this many blocks below the block that carries the evidence: the heights a
        /// validator's signing record covers (<see cref="Globals.SigningRecordBlocks"/>), one value per network that no node
        /// configuration changes, so a validator always still holds the record of anything evidence can name.
        /// </summary>
        public static long WindowBlocks => Globals.SigningRecordBlocks;
        /// <summary>An evidence transaction's Data is at most this long: two records of a committee are a few kilobytes.</summary>
        public const int MaxDataChars = 32_768;
        /// <summary>A record with more casters than this is not a committee's: refused before any payload is built.</summary>
        public const int MaxRecordCasters = 256;

        private static LiteDatabase Db => DbContext.DB_BtcAttest;
        private static ILiteCollection<ValidatorEvidenceRow> Rows(LiteDatabase? db) => (db ?? Db).GetCollection<ValidatorEvidenceRow>(Collection);

        public static bool Active(long height) => height >= Globals.EvidenceRecordHeight;

        public static void EnsureIndexes(LiteDatabase db) => db.GetCollection<ValidatorEvidenceRow>(Collection).EnsureIndex(x => x.LastModifiedHeight);

        /// <summary>Whether a row of this table was written by a block above <paramref name="vfxHeight"/> (the rollback guard).</summary>
        public static bool ChangedAbove(long vfxHeight, LiteDatabase? db = null) => Rows(db).Exists(x => x.LastModifiedHeight > vfxHeight);

        /// <summary>The evidence recorded against an address, or null. (The store's lookups ignore case; an address is matched exactly.)</summary>
        public static ValidatorEvidenceRow? Row(string? address, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(address) || (db == null && Db == null)) return null;
            var row = Rows(db).FindById(address);
            return row != null && string.Equals(row.Address, address, StringComparison.Ordinal) ? row : null;
        }

        /// <summary>Every recorded evidence, for the read route.</summary>
        public static List<ValidatorEvidenceRow> AllRows(LiteDatabase? db = null) =>
            (db == null && Db == null) ? new List<ValidatorEvidenceRow>() : Rows(db).FindAll().OrderBy(r => r.RecordedAtHeight).ThenBy(r => r.Address, StringComparer.Ordinal).ToList();

        /// <summary>What a checked evidence says: whose key, which kind, and the older message's height.</summary>
        public sealed record Finding(string Signer, string Kind, long MessageHeight);

        /// <summary>
        /// Why an evidence transaction mined at <paramref name="height"/> is refused, or null with what it proves. The same
        /// answer on every node at a given height: it reads the transaction, this chain's id, the bond row and the
        /// evidence table only.
        /// </summary>
        public static (string? Refusal, Finding? Finding) Check(Transaction tx, long height, LiteDatabase? db = null)
        {
            if (!Active(height)) return ("Evidence of a validator's conflicting signatures is taken only from the evidence height.", null);
            if (tx.Amount != 0M) return ("An evidence transaction carries no amount.", null);
            if (tx.ToAddress != tx.FromAddress) return ("An evidence transaction is sent to its own sender.", null);
            if (string.IsNullOrEmpty(tx.Data) || tx.Data.Length > MaxDataChars) return ($"An evidence transaction's data is 1 to {MaxDataChars} characters.", null);
            JObject data;
            try { data = ConsensusData.ParseObjectNoDates(tx.Data, height); }
            catch { return ("The evidence cannot be read.", null); }

            var signer = data["Signer"]?.Type == JTokenType.String ? data["Signer"]!.Value<string>() : null;
            if (string.IsNullOrEmpty(signer)) return ("The evidence names no signer.", null);
            if (ValidatorBond.Row(signer, db) == null) return ($"{signer} has no validator bond: there is no validator to record evidence against.", null);
            if (Row(signer, db) != null) return ($"Evidence against {signer} is already recorded.", null);

            var kind = data["Kind"]?.Type == JTokenType.String ? data["Kind"]!.Value<string>() : null;
            var (refusal, messageHeight) = kind switch
            {
                AttestationKind => CheckAttestations(data, signer!),
                ElectionKind => CheckElectionRecords(data, signer!),
                _ => ($"The evidence's kind is {AttestationKind} or {ElectionKind}.", 0L),
            };
            if (refusal != null) return (refusal, null);
            if (messageHeight < height - WindowBlocks)
                return ($"The older message (height {messageHeight}) is more than {WindowBlocks} blocks below this one: it is too old to be taken.", null);
            return (null, new Finding(signer!, kind!, messageHeight));
        }

        /// <summary>Two attestations by <paramref name="signer"/> at one height, of different blocks, each in the form that names this chain.</summary>
        private static (string?, long) CheckAttestations(JObject data, string signer)
        {
            if (data["Height"]?.Type != JTokenType.Integer) return ("The evidence names no height.", 0);
            var h = data["Height"]!.Value<long>();
            if (!ConsensusMessageFormatter.NamesTheChainAt(h)) return ("An attestation below the height its form names the chain is never taken as evidence.", 0);
            var a = Attestation(data["A"]);
            var b = Attestation(data["B"]);
            if (a == null || b == null) return ("The evidence needs two attestations, each with a block hash, a winner, a previous hash and a signature.", 0);
            if (string.Equals(ConsensusMessageFormatter.NormalizeHash(a.Value.Hash), ConsensusMessageFormatter.NormalizeHash(b.Value.Hash), StringComparison.Ordinal))
                return ("The two attestations are of the same block.", 0);
            foreach (var x in new[] { a.Value, b.Value })
                if (!SignatureService.VerifySignature(signer, ConsensusMessageFormatter.FormatAttestationV2(h, x.Hash, x.Winner, x.Prev), x.Signature))
                    return ($"An attestation in the evidence is not signed by {signer} in the form that names this chain.", 0);
            return (null, h);
        }

        private static (string Hash, string Winner, string Prev, string Signature)? Attestation(JToken? t)
        {
            if (t is not JObject o) return null;
            string? S(string name) => o[name]?.Type == JTokenType.String ? o[name]!.Value<string>() : null;
            var (hash, winner, prev, sig) = (S("BlockHash"), S("Winner"), S("PrevHash"), S("Signature"));
            return string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(winner) || string.IsNullOrEmpty(prev) || string.IsNullOrEmpty(sig)
                ? null : (hash!, winner!, prev!, sig!);
        }

        /// <summary>
        /// Two election records by <paramref name="signer"/> for one epoch and rung whose V2 election texts differ, each signed as
        /// the V2 election text of this chain. An honest elector signs one record per epoch and rung, so any two different texts
        /// there are the offence, including the same casters under another signed field (a later lapse, another parent). The
        /// text holds no IP, key or probe result, so two copies that differ only there are one record.
        /// </summary>
        private static (string?, long) CheckElectionRecords(JObject data, string signer)
        {
            var a = ElectionRecord(data["A"]);
            var b = ElectionRecord(data["B"]);
            if (a == null || b == null) return ("The evidence needs two election records, each with its signature.", 0);
            var (ra, sa) = a.Value;
            var (rb, sb) = b.Value;
            if (!string.Equals(ConsensusMessageFormatter.NormalizeHash(ra.EpochHash), ConsensusMessageFormatter.NormalizeHash(rb.EpochHash), StringComparison.Ordinal) || ra.Rung != rb.Rung)
                return ("The two records are not for one epoch and rung.", 0);
            if (!ConsensusMessageFormatter.NamesTheChainAt(ra.EffectiveFromHeight) || !ConsensusMessageFormatter.NamesTheChainAt(rb.EffectiveFromHeight))
                return ("A record below the height its form names the chain is never taken as evidence.", 0);
            string pa, pb;
            try { (pa, pb) = (CasterMembershipStore.CanonicalPayload(ra), CasterMembershipStore.CanonicalPayload(rb)); }
            catch { return ("A record in the evidence cannot be read.", 0); }
            // The V2 text holds every field the chain acts on and no IP, key or probe result, so an honest elector, which signs
            // one record per epoch and rung, never signs two texts there: any two different texts are the offence, the same
            // caster set on two forks included.
            if (string.Equals(pa, pb, StringComparison.Ordinal))
                return ("The two records are the same record.", 0);
            if (!SignatureService.VerifySignature(signer, pa, sa) || !SignatureService.VerifySignature(signer, pb, sb))
                return ($"A record in the evidence is not signed by {signer}.", 0);
            return (null, Math.Min(ra.EffectiveFromHeight, rb.EffectiveFromHeight));
        }

        private static (CasterMembershipRecord Record, string Signature)? ElectionRecord(JToken? t)
        {
            if (t is not JObject o || o["Record"] is not JObject r || o["Signature"]?.Type != JTokenType.String) return null;
            if (r["Casters"] is not JArray casters || casters.Count == 0 || casters.Count > MaxRecordCasters) return null;
            CasterMembershipRecord? record;
            try { record = r.ToObject<CasterMembershipRecord>(); }
            catch { return null; }
            var sig = o["Signature"]!.Value<string>();
            // Election records only, each of an epoch: a maintenance hold has neither epoch nor rung (all at rung 0), so two
            // holds an honest validator signed would pass for one rung signed twice.
            return record == null || !VreeElection.IsElectionRecord(record) || string.IsNullOrWhiteSpace(record.EpochHash) || string.IsNullOrEmpty(sig)
                ? null : (record, sig!);
        }

        /// <summary>
        /// Block application: the first accepted evidence against an address is recorded, from the block it is in. A second
        /// one against the same address in the same block changes nothing (each was judged against the state before it).
        /// </summary>
        public static void OnTransactionApplied(Transaction tx, long height, LiteDatabase? db = null)
        {
            if (tx.TransactionType != TransactionType.VALIDATOR_EVIDENCE || !Active(height)) return;
            // What is recorded is what the check read: the same signer, kind and message height, never a second reading of
            // the data (a record's fields are matched without regard to case there, and would be here only by luck).
            Finding? finding;
            try { finding = Check(tx, height, db).Finding; }
            catch { return; }
            if (finding == null) return;   // a second evidence against the same address in this block
            Rows(db).Upsert(new ValidatorEvidenceRow
            {
                Address = finding.Signer,
                Kind = finding.Kind,
                MessageHeight = finding.MessageHeight,
                TransactionHash = tx.Hash ?? "",
                SubmittedBy = tx.FromAddress ?? "",
                RecordedAtHeight = height,
                Evidence = tx.Data ?? "",
                LastModifiedHeight = StateWriteContext.StampHeight,
            });
        }

        /// <summary>
        /// The unsigned evidence transaction from <paramref name="fromAddress"/> carrying <paramref name="evidence"/> (the
        /// Kind, the Signer and the two messages). Shared by the wallet route, which signs it with a key this node holds,
        /// and by the raw route, whose caller signs the hash.
        /// </summary>
        public static Transaction BuildTransaction(string fromAddress, JObject evidence)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = fromAddress,
                // Normalized before the hash, as a node that reads the transaction back computes it.
                ToAddress = fromAddress.ToAddressNormalize(),
                Amount = 0M.ToNormalizeDecimal(),
                Fee = 0M.ToNormalizeDecimal(),
                Nonce = AccountStateTrei.GetNextNonce(fromAddress),
                TransactionType = TransactionType.VALIDATOR_EVIDENCE,
                Data = evidence.ToString(Formatting.None),
            };
            // Spelled without trailing zeros: the raw route reads numbers back as doubles, and a fee spelled 0.00001860 there
            // hashes as 0.0000186, so a transaction built here and sent raw would not match its own hash.
            tx.Fee = FeeCalcService.CalculateTXFee(tx) / 1.000000000000000000000000000000000m;
            tx.Build();
            return tx;
        }
    }
}
