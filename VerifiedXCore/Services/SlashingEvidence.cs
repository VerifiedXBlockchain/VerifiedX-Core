using LiteDB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>A validator's recorded equivocation (TM-S3), as chain state holds it: one row per offence.</summary>
    public sealed class ValidatorEvidenceRow
    {
        /// <summary>The offence (<see cref="SlashingEvidence.OffenceKey"/>): <c>signer|Attestation|height</c> or <c>signer|Election|epochHash|rung</c>.</summary>
        [BsonId] public string Key { get; set; } = "";
        /// <summary>The validator whose key signed both messages.</summary>
        public string Address { get; set; } = "";
        /// <summary><see cref="SlashingEvidence.AttestationKind"/> or <see cref="SlashingEvidence.ElectionKind"/>.</summary>
        public string Kind { get; set; } = "";
        /// <summary>The height of the older of the two messages (an attestation's height, a record's effective height).</summary>
        public long MessageHeight { get; set; }
        public string TransactionHash { get; set; } = "";
        public string SubmittedBy { get; set; } = "";
        public long RecordedAtHeight { get; set; }
        /// <summary>The evidence as it was sent: both messages and both signatures, for anyone to check again.</summary>
        public string Evidence { get; set; } = "";
        /// <summary>Whether this evidence burned the signer's bond. False while evidence is only recorded.</summary>
        public bool Burned { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// A fast rollback is removing the evidence rows recorded above <see cref="TargetHeight"/> (<see cref="SlashingEvidence.UndoAbove"/>):
    /// written in the same write as the removal and deleted once the blocks above the target are gone, so a node that stops in
    /// between finds at its next start the rows the blocks it still holds recorded (<see cref="SlashingEvidence.RollbackPending"/>).
    /// Local to this node: no snapshot carries it and no state hash reads it.
    /// </summary>
    public sealed class EvidenceRollbackPending
    {
        [BsonId] public int Id { get; set; } = 1;
        public long TargetHeight { get; set; }
        /// <summary>The tip the rollback started from, and its hash: while that block is still stored, the blocks above the target are.</summary>
        public long TipHeight { get; set; }
        public string TipHash { get; set; } = "";
        /// <summary>Each block the rollback was removing, by height, with its hash: only a block still stored with its own hash is one of them.</summary>
        public Dictionary<long, string> BlockHashes { get; set; } = new();
        /// <summary>The rows removed, as they were.</summary>
        public List<ValidatorEvidenceRow> Rows { get; set; } = new();
    }

    /// <summary>
    /// Evidence that one validator key signed two conflicting messages (trust model of 3 December 2026, TM-S3): two V2 block
    /// attestations at one height of different blocks that are not a released re-sign, or two V2 election texts for one
    /// epoch and rung. From <see cref="Globals.EvidenceRecordHeight"/> any account may send it, with no fee and nothing paid
    /// for it. Every node checks it from the two signed messages and chain data alone: the membership chain (the signer sat
    /// on the committee the text names, or was an elector of the election), the bond row (held at the message height), this
    /// chain's id and epoch at that height, and the evidence table. Each offence is recorded once, from the block that
    /// carries its first accepted evidence; nothing else changes. Nobody is burned or ejected, and P is untouched.
    /// </summary>
    public static class SlashingEvidence
    {
        public const string Collection = "validator_evidence";
        /// <summary>The one <see cref="EvidenceRollbackPending"/> row, while a fast rollback has removed rows and not yet its blocks.</summary>
        public const string RollbackPendingCollection = "evidence_rollback_pending";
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
        /// <summary>The most offences recorded against one signer while evidence burns nothing.</summary>
        public const int MaxRowsPerSigner = 16;

        private static LiteDatabase Db => DbContext.DB_BtcAttest;
        private static ILiteCollection<ValidatorEvidenceRow> Rows(LiteDatabase? db) => (db ?? Db).GetCollection<ValidatorEvidenceRow>(Collection);
        private static ILiteCollection<EvidenceRollbackPending> Pending(LiteDatabase? db) => (db ?? Db).GetCollection<EvidenceRollbackPending>(RollbackPendingCollection);

        public static bool Active(long height) => height >= Globals.EvidenceRecordHeight;

        public static void EnsureIndexes(LiteDatabase db)
        {
            var rows = db.GetCollection<ValidatorEvidenceRow>(Collection);
            rows.EnsureIndex(x => x.LastModifiedHeight);
            rows.EnsureIndex(x => x.Address);
        }

        /// <summary>The key of one offence: the signer, the kind, and the height (an attestation) or the epoch and rung (an election).</summary>
        public static string OffenceKey(string signer, string kind, params object[] at) => string.Join("|", new object[] { signer, kind }.Concat(at));

        /// <summary>The evidence recorded for an offence, or null. (The store's lookups ignore case; a key is matched exactly.)</summary>
        public static ValidatorEvidenceRow? Row(string? key, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(key) || (db == null && Db == null)) return null;
            var row = Rows(db).FindById(key);
            return row != null && string.Equals(row.Key, key, StringComparison.Ordinal) ? row : null;
        }

        /// <summary>Every offence recorded against an address, oldest first. (An address is matched exactly.)</summary>
        public static List<ValidatorEvidenceRow> RowsFor(string? address, LiteDatabase? db = null) =>
            string.IsNullOrEmpty(address) || (db == null && Db == null) ? new List<ValidatorEvidenceRow>()
            : Rows(db).Find(x => x.Address == address).Where(r => string.Equals(r.Address, address, StringComparison.Ordinal))
                .OrderBy(r => r.RecordedAtHeight).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();

        /// <summary>Every recorded evidence, for the read route.</summary>
        public static List<ValidatorEvidenceRow> AllRows(LiteDatabase? db = null) =>
            (db == null && Db == null) ? new List<ValidatorEvidenceRow>() : Rows(db).FindAll().OrderBy(r => r.RecordedAtHeight).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();

        /// <summary>
        /// Whether the address has already lost its bond to evidence. Nothing is slashed while evidence is only recorded, so
        /// never; the burn (Globals.SlashBurnHeight) answers it from the bond row, and evidence against a slashed address is
        /// then refused.
        /// </summary>
        public static bool AlreadySlashed(string address, LiteDatabase? db = null) => false;

        /// <summary>What a checked evidence says: whose key, which kind, the older message's height, and the offence.</summary>
        public sealed record Finding(string Signer, string Kind, long MessageHeight, string Key);

        /// <summary>
        /// One offence as its messages state it, from their structure alone: the key, the older message's height, the check
        /// of the two signatures, and the read that places the signer on the chain (the committee or the electorate), which
        /// gives the height its bond is judged at or why it is refused. An attestation's bond height is its own, known
        /// before that read (<c>BondHeightBeforeSeat</c>); an election's is the election's.
        /// </summary>
        private sealed record Claim(string Key, long MessageHeight, long? BondHeightBeforeSeat, Func<bool> SignaturesHold, Func<(string? Refusal, long BondHeight)> Seat);

        /// <summary>Test seam: called before each read of the membership chain or an election's epoch that a check makes.</summary>
        internal static Action? BeforeChainReadForTests;

        /// <summary>
        /// Why an evidence transaction mined at <paramref name="height"/> is refused, or null with what it proves. The same
        /// answer on every node at a given height: it reads the transaction, this chain's id, its membership chain and
        /// blocks below the height, the bond row and the evidence table only. In order of cost: the structure of the two
        /// messages (heights, window, chain, epoch hash and rung) first, then the two signatures against the signer they
        /// name, then the evidence table and the bond row, and only then the membership chain or the election's epoch, which
        /// read blocks. Judged against the state before the block: a second evidence for one offence in the same block passes
        /// here and changes nothing when applied (<see cref="OnTransactionApplied"/>), and in any later block it is refused.
        /// </summary>
        public static (string? Refusal, Finding? Finding) Check(Transaction tx, long height, LiteDatabase? db = null) =>
            CheckAgainst(tx, height, db, null);

        /// <summary>
        /// <see cref="Check"/>, reading only the rows of the evidence table that <paramref name="counts"/> takes (all when
        /// null). The apply reads the table as the block's parent left it this way, to tell a refusal the block's own earlier
        /// evidence caused from any other.
        /// </summary>
        private static (string? Refusal, Finding? Finding) CheckAgainst(Transaction tx, long height, LiteDatabase? db, Func<ValidatorEvidenceRow, bool>? counts)
        {
            bool Counts(ValidatorEvidenceRow r) => counts == null || counts(r);
            if (!Active(height)) return ("Evidence of a validator's conflicting signatures is taken only from the evidence height.", null);
            if (tx.Amount != 0M) return ("An evidence transaction carries no amount.", null);
            if (tx.Fee != 0M) return ("An evidence transaction pays no fee.", null);
            if (tx.ToAddress != tx.FromAddress) return ("An evidence transaction is sent to its own sender.", null);
            if (string.IsNullOrEmpty(tx.Data) || tx.Data.Length > MaxDataChars) return ($"An evidence transaction's data is 1 to {MaxDataChars} characters.", null);
            JObject data;
            try { data = ConsensusData.ParseObjectNoDates(tx.Data, height); }
            catch { return ("The evidence cannot be read.", null); }

            var signer = data["Signer"]?.Type == JTokenType.String ? data["Signer"]!.Value<string>() : null;
            if (string.IsNullOrEmpty(signer)) return ("The evidence names no signer.", null);
            var kind = data["Kind"]?.Type == JTokenType.String ? data["Kind"]!.Value<string>() : null;
            (string? refusal, Claim? claim) = kind switch
            {
                AttestationKind => CheckAttestations(data, signer!, height),
                ElectionKind => CheckElectionRecords(data, signer!, height),
                _ => ($"The evidence's kind is {AttestationKind} or {ElectionKind}.", (Claim?)null),
            };
            if (refusal != null) return (refusal, null);

            if (!claim!.SignaturesHold()) return ($"A message in the evidence is not signed by {signer}.", null);
            if (AlreadySlashed(signer!, db)) return ($"{signer} is already slashed.", null);
            if (Row(claim.Key, db) is { } recorded && Counts(recorded)) return ($"Evidence of this offence by {signer} is already recorded.", null);
            if (RowsFor(signer, db).Count(Counts) >= MaxRowsPerSigner) return ($"{MaxRowsPerSigner} offences by {signer} are already recorded.", null);
            // The bond before any block is read, where its height is known (an attestation's): no validator signed otherwise.
            var bond = ValidatorBond.Row(signer, db);
            string NoBond(long? at) => $"{signer} held no validator bond{(at is { } h ? $" at block {h}" : "")}: there is no validator to record evidence against.";
            if (bond == null) return (NoBond(claim.BondHeightBeforeSeat), null);
            if (claim.BondHeightBeforeSeat is { } known && !ValidatorBond.HeldAt(bond, known)) return (NoBond(known), null);
            BeforeChainReadForTests?.Invoke();
            var (seatRefusal, bondHeight) = claim.Seat();
            if (seatRefusal != null) return (seatRefusal, null);
            if (!ValidatorBond.HeldAt(bond, bondHeight)) return (NoBond(bondHeight), null);
            return (null, new Finding(signer!, kind!, claim.MessageHeight, claim.Key));
        }

        /// <summary>
        /// Two V2 attestation texts by <paramref name="signer"/> at one height h of different blocks (rule D spec 4.1): each
        /// parses, names this chain at its epoch at h, h is inside the window and at or below the carrying block, one text
        /// names a committee of this chain at h with the signer on it, A's block hash is below B's, and neither is a released
        /// re-sign of the other (<see cref="Exempt"/>). The texts are read as carried and never rebuilt.
        /// </summary>
        private static (string?, Claim?) CheckAttestations(JObject data, string signer, long height)
        {
            var a = SignedText(data["A"]);
            var b = SignedText(data["B"]);
            if (a == null || b == null) return ("The evidence needs two attestations, each a text and its signature.", null);
            if (!AttestationV2.TryParse(a.Value.Text, out var ta) || !AttestationV2.TryParse(b.Value.Text, out var tb))
                return ("An attestation in the evidence is not a V2 attestation text.", null);
            var h = ta!.Height;
            if (tb!.Height != h) return ("The two attestations are not at one height.", null);
            if (!ConsensusMessageFormatter.NamesTheChainAt(h)) return ("An attestation below the height its form names the chain is never taken as evidence.", null);
            if (WindowRefusal(h, h, height) is { } window) return (window, null);
            var chain = ConsensusMessageFormatter.ChainIdAt(h);
            if (ta.Chain != chain || tb.Chain != chain) return ($"An attestation names another chain, or another epoch of this one, than {chain}.", null);
            // Two texts over one block are never evidence: an honest caster keeps one text per block, and this release
            // punishes only two blocks.
            if (ta.Block == tb.Block) return ("The two attestations are of the same block.", null);
            if (string.CompareOrdinal(ta.Block, tb.Block) > 0) return ("The attestations are in canonical order: A's block hash is below B's.", null);
            if (Exempt(ta, tb)) return ("One attestation names the other at its time, with one parent and one committee: a released re-sign, not an offence.", null);
            return (null, new Claim(OffenceKey(signer, AttestationKind, h), h, h,
                () => SignatureService.VerifySignature(signer, a.Value.Text, a.Value.Signature) && SignatureService.VerifySignature(signer, b.Value.Text, b.Value.Signature),
                () => (CommitteeRefusal(signer, h, height, ta.Committee, tb.Committee), h)));
        }

        /// <summary>
        /// The evidence with its two attestations in the order a block takes them (A's block hash below B's), for a sender
        /// that gave them the other way round; anything else as given. The order is part of the transaction's hash, so the
        /// local route sorts before it builds and signs.
        /// </summary>
        public static JObject InCanonicalOrder(JObject evidence)
        {
            if (evidence["Kind"]?.Type != JTokenType.String || evidence["Kind"]!.Value<string>() != AttestationKind) return evidence;
            var (a, b) = (SignedText(evidence["A"]), SignedText(evidence["B"]));
            if (a == null || b == null || !AttestationV2.TryParse(a.Value.Text, out var ta) || !AttestationV2.TryParse(b.Value.Text, out var tb)
                || string.CompareOrdinal(ta!.Block, tb!.Block) <= 0)
                return evidence;
            var sorted = (JObject)evidence.DeepClone();
            (sorted["A"], sorted["B"]) = (evidence["B"]!.DeepClone(), evidence["A"]!.DeepClone());
            return sorted;
        }

        private static (string Text, string Signature)? SignedText(JToken? t)
        {
            if (t is not JObject o || o["Text"]?.Type != JTokenType.String || o["Signature"]?.Type != JTokenType.String) return null;
            var (text, sig) = (o["Text"]!.Value<string>(), o["Signature"]!.Value<string>());
            return string.IsNullOrEmpty(text) || text!.Length > AttestationV2.MaxTextBytes || string.IsNullOrEmpty(sig) ? null : (text, sig!);
        }

        /// <summary>
        /// Why neither committee field is a committee of this chain at <paramref name="h"/> with <paramref name="signer"/> on
        /// it, or null (rule D spec 5, E5). The committees are G_h, the chain's last record before h, and E_h, the election or
        /// reset this chain's block at h carried; E_h is read only below the carrying block, whose parent holds that block.
        /// Refused outright where the membership chain does not judge h.
        /// </summary>
        private static string? CommitteeRefusal(string signer, long h, long height, params string[] fields)
        {
            var (governing, seated) = CommitteesAt(h, height);
            if (governing == null) return $"The membership chain does not judge height {h}: no committee holds a signer to it.";
            bool Seats(string field, CasterMembershipRecord? r) =>
                r != null && field == (r.RecordHash ?? "").ToLowerInvariant() && (r.Casters?.Any(c => c.Address == signer) ?? false);
            return fields.Any(f => Seats(f, governing) || Seats(f, seated)) ? null
                : $"Neither attestation names a committee of this chain at height {h} with {signer} on it.";
        }

        /// <summary>
        /// G_h and E_h for evidence carried by a block at <paramref name="height"/> (G_h null where the chain does not judge h;
        /// E_h null unless this chain's block at h seated another record, and read only below the carrying block). The same
        /// answers as <see cref="MembershipChain.ChainBefore"/> and <see cref="MembershipChain.ChainAt"/> at h, read through
        /// fewer of their cached keys: the records before h are those of the blocks below h that carried any, so they are the
        /// records before t for every t above the last such block and at or below h. t is taken one above the last height
        /// in the window at which the record in force changes (<see cref="MembershipChain.ChangeHeights"/>; a block that
        /// carried records changes it at its own height or the next), so the evidence one block judges reads one chain per
        /// change in its window, not one per height it names. E_h differs from G_h only where the block at h carried an
        /// election or reset, which is a change at h.
        /// </summary>
        internal static (CasterMembershipRecord? Governing, CasterMembershipRecord? Seated) CommitteesAt(long h, long height)
        {
            var from = height - WindowBlocks - 1;
            var changes = h > from ? MembershipChain.ChangeHeights(from, h) : new List<long>();
            var t = h <= Globals.MembershipChainHeight ? h
                : Math.Min(h, Math.Max(changes.Count == 0 ? Math.Min(h, from + 1) : changes.Max() + 1, Globals.MembershipChainHeight + 1));
            var before = MembershipChain.ChainBefore(t);
            if (before == null || before.Count == 0) return (null, null);
            var governing = before[^1];
            var seated = h < height && changes.Contains(h) && MembershipChain.ChainAt(h) is { Count: > 0 } at
                && !string.Equals(at[^1].RecordHash, governing.RecordHash, StringComparison.OrdinalIgnoreCase) ? at[^1] : null;
            return (governing, seated);
        }

        /// <summary>
        /// Whether two attestations at one height are a released re-sign (rule D spec E7): one parent and one committee field
        /// that is not '-', at least one text names the other's block among those it gave up, and every such naming carries
        /// the named text's own time. An entry's time is below its own text's (the parse rule), so only the later text can
        /// name the earlier one validly.
        /// </summary>
        internal static bool Exempt(AttestationV2Fields a, AttestationV2Fields b)
        {
            if (a.Prev != b.Prev || a.Committee != b.Committee || a.Committee == AttestationV2.None) return false;
            var aNamesB = a.GaveUp.Where(e => e.Hash == b.Block).ToList();
            var bNamesA = b.GaveUp.Where(e => e.Hash == a.Block).ToList();
            if (aNamesB.Count == 0 && bNamesA.Count == 0) return false;
            return aNamesB.All(e => e.Time == b.Time) && bNamesA.All(e => e.Time == a.Time);
        }

        /// <summary>Why messages at <paramref name="oldest"/> to <paramref name="newest"/> are not taken by a block at <paramref name="height"/>, or null.</summary>
        private static string? WindowRefusal(long oldest, long newest, long height)
        {
            if (newest > height) return $"A message in the evidence is at height {newest}, above this block's.";
            if (oldest < height - WindowBlocks) return $"The older message (height {oldest}) is more than {WindowBlocks} blocks below this one: it is too old to be taken.";
            return null;
        }

        /// <summary>
        /// Two election records by <paramref name="signer"/> for one epoch and rung, each signed as the V2 election text of
        /// this chain, whose texts differ, from an elector of that election as this chain gives it
        /// (<see cref="VreeElection.EpochOnChain"/>), the bond judged at the election's bond height. Two texts that differ
        /// only in caster IPs or keys are one text: the offence is two texts for one rung, never two payloads.
        /// </summary>
        private static (string?, Claim?) CheckElectionRecords(JObject data, string signer, long height)
        {
            var a = ElectionRecord(data["A"]);
            var b = ElectionRecord(data["B"]);
            if (a == null || b == null) return ("The evidence needs two election records, each with its signature.", null);
            var (ra, sa) = a.Value;
            var (rb, sb) = b.Value;
            if (!string.Equals(ConsensusMessageFormatter.NormalizeHash(ra.EpochHash), ConsensusMessageFormatter.NormalizeHash(rb.EpochHash), StringComparison.Ordinal) || ra.Rung != rb.Rung)
                return ("The two records are not for one epoch and rung.", null);
            if (!ConsensusMessageFormatter.NamesTheChainAt(ra.EffectiveFromHeight) || !ConsensusMessageFormatter.NamesTheChainAt(rb.EffectiveFromHeight))
                return ("A record below the height its form names the chain is never taken as evidence.", null);
            var messageHeight = Math.Min(ra.EffectiveFromHeight, rb.EffectiveFromHeight);
            if (WindowRefusal(messageHeight, Math.Max(ra.EffectiveFromHeight, rb.EffectiveFromHeight), height) is { } window) return (window, null);
            string pa, pb;
            try { (pa, pb) = (CasterMembershipStore.CanonicalPayload(ra), CasterMembershipStore.CanonicalPayload(rb)); }
            catch { return ("A record in the evidence cannot be read.", null); }
            // The V2 text holds every field the chain acts on and no IP, key or probe result, so an honest elector, which signs
            // one record per epoch and rung, never signs two texts there: any two different texts are the offence, the same
            // caster set on two forks included.
            if (string.Equals(pa, pb, StringComparison.Ordinal))
                return ("The two records are the same record.", null);
            return (null, new Claim(OffenceKey(signer, ElectionKind, ra.EpochHash, ra.Rung), messageHeight, null,
                () => SignatureService.VerifySignature(signer, pa, sa) && SignatureService.VerifySignature(signer, pb, sb),
                () =>
                {
                    // One record of this chain's election is enough, as one committee field is for attestations.
                    var epoch = new[] { ra, rb }.Select(VreeElection.EpochOnChainUncached).FirstOrDefault(e => e != null && e.Electors.ContainsKey(signer));
                    return epoch == null ? ($"{signer} is not an elector of this chain's election for that epoch.", 0L) : (null, epoch.BondHeight);
                }));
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

        /// <summary>What applying one transaction did to the evidence table.</summary>
        public enum ApplyOutcome
        {
            /// <summary>Not an evidence transaction, or below the evidence height: nothing read, nothing written.</summary>
            NotEvidence,
            /// <summary>The offence's row was written, with everything else the evidence writes, in one write.</summary>
            Recorded,
            /// <summary>
            /// Nothing written, the same on every node: the check, run against the state the block has left so far, refuses it
            /// only because of what this block's earlier evidence recorded (the same offence, or the signer's cap reached by
            /// those rows); the check throws on what the transaction carries; or the table already holds the offence under a
            /// key spelled otherwise. Any other refusal at apply is a fault of this node (<see cref="NodeStateFaultException"/>).
            /// </summary>
            NoOp,
        }

        /// <summary>Test seam: called after each write of an evidence's apply or undo (its index from 0), before the writes are committed together.</summary>
        internal static Action<int>? AfterEachWriteForTests;

        /// <summary>
        /// Block application: the first accepted evidence of an offence is recorded, from the block it is in. A second one for
        /// the same offence in the same block changes nothing (each was judged against the state before it), and neither does
        /// one past the signer's cap reached by rows this block recorded. The block passed the same check against its parent,
        /// so a refusal for any other reason means this node's state is not the parent's the block was judged against: a fault
        /// of this node (<see cref="NodeStateFaultException"/>), as are a check or a write that fails on this node's storage
        /// (<see cref="StateData.IsNodeLocalFault"/>). The block is then flagged as not applied here, and nothing of the
        /// evidence is left written. A check that throws on what the transaction carries throws on every node alike: nothing
        /// is recorded and no node is marked.
        /// </summary>
        public static ApplyOutcome OnTransactionApplied(Transaction tx, long height, LiteDatabase? db = null)
        {
            if (tx.TransactionType != TransactionType.VALIDATOR_EVIDENCE || !Active(height)) return ApplyOutcome.NotEvidence;
            // What is recorded is what the check read: the same signer, kind, message height and offence, never a second
            // reading of the data (a record's fields are matched without regard to case there, and would be here only by luck).
            (string? Refusal, Finding? Finding) judged, asParent = default;
            try
            {
                judged = Check(tx, height, db);
                // The table as the block's parent left it: every row but those this block recorded.
                if (judged.Finding == null) asParent = CheckAgainst(tx, height, db, r => r.RecordedAtHeight != height);
            }
            catch (Exception ex) when (StateData.IsNodeLocalFault(ex)) { throw Fault(tx, height, "could not be checked", ex); }
            catch (Exception ex)
            {
                // Thrown by what the transaction carries: the same on every node, and block validation runs this check first.
                LogUtility.Log($"Evidence {tx.Hash} in block {height} records nothing: its check failed on its data ({ex.Message}).", "SlashingEvidence.OnTransactionApplied()");
                return ApplyOutcome.NoOp;
            }
            if (judged.Finding is not { } finding)
            {
                if (asParent.Finding == null)
                    throw new NodeStateFaultException($"evidence {tx.Hash} in block {height} is refused on this node against the state its block was judged on ({asParent.Refusal ?? judged.Refusal}): this node's state is not the chain's");
                LogUtility.Log($"Evidence {tx.Hash} in block {height} records nothing, because of evidence earlier in the block: {judged.Refusal}", "SlashingEvidence.OnTransactionApplied()");
                return ApplyOutcome.NoOp;
            }
            var d = db ?? Db;
            try
            {
                // The store finds an id whatever its case, and the check matches a key exactly: a row under the same key spelled
                // otherwise is the same offence, and is never written over.
                if (Rows(d).FindById(finding.Key) is { } held)
                {
                    LogUtility.Log($"Evidence {tx.Hash} in block {height} records nothing: the offence is recorded as {held.Key}.", "SlashingEvidence.OnTransactionApplied()");
                    return ApplyOutcome.NoOp;
                }
                var row = new ValidatorEvidenceRow
                {
                    Key = finding.Key,
                    Address = finding.Signer,
                    Kind = finding.Kind,
                    MessageHeight = finding.MessageHeight,
                    TransactionHash = tx.Hash ?? "",
                    SubmittedBy = tx.FromAddress ?? "",
                    RecordedAtHeight = height,
                    Evidence = tx.Data ?? "",
                    Burned = false,
                    LastModifiedHeight = StateWriteContext.StampHeight,
                };
                // Every write the evidence makes, in order, landed together or not at all. The burn adds its writes here.
                WriteTogether(d, new Action[]
                {
                    () =>
                    {
                        Rows(d).Insert(row);
                        if (Row(row.Key, d) == null) throw new NodeStateFaultException($"the row of offence {row.Key} was not written");
                    },
                });
                return ApplyOutcome.Recorded;
            }
            catch (Exception ex) when (StateData.IsNodeLocalFault(ex)) { throw Fault(tx, height, "could not be recorded", ex); }
            catch (Exception ex)
            {
                // Rolled back with the rest of the evidence's writes; thrown by what the transaction carries, on every node alike.
                LogUtility.Log($"Evidence {tx.Hash} in block {height} records nothing: its row could not be written from its data ({ex.Message}).", "SlashingEvidence.OnTransactionApplied()");
                return ApplyOutcome.NoOp;
            }
        }

        /// <summary>
        /// Runs <paramref name="writes"/> as one write to <paramref name="db"/>: each in turn, then committed together, or
        /// rolled back on any throw. Synchronous, as LiteDB's transactions belong to a thread.
        /// </summary>
        private static void WriteTogether(LiteDatabase db, IReadOnlyList<Action> writes)
        {
            var began = db.BeginTrans();
            try
            {
                for (var i = 0; i < writes.Count; i++)
                {
                    writes[i]();
                    AfterEachWriteForTests?.Invoke(i);
                }
                if (began && !db.Commit()) throw new NodeStateFaultException("the evidence's writes were not committed");
            }
            catch
            {
                if (began) db.Rollback();
                throw;
            }
        }

        /// <summary>A fault of this node's storage or state (<see cref="StateData.IsNodeLocalFault"/>) at an evidence's apply, as one.</summary>
        private static NodeStateFaultException Fault(Transaction tx, long height, string what, Exception ex) =>
            ex as NodeStateFaultException ?? new NodeStateFaultException($"evidence {tx.Hash} in block {height} {what} on this node: {ex.Message}", ex);

        /// <summary>
        /// Why the evidence rows written above <paramref name="vfxHeight"/> cannot be undone by removing them, or null. A row is
        /// written once, by the block whose evidence recorded its offence, and stamped with that block's height; removing the
        /// rows recorded above the height undoes exactly those blocks. A row recorded at or below it and changed above it
        /// would need its earlier image, which is not kept.
        /// </summary>
        public static string? WhyNotUndoableAbove(long vfxHeight, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return null;
            var changed = Rows(d).Find(x => x.LastModifiedHeight > vfxHeight).FirstOrDefault(r => r.RecordedAtHeight <= vfxHeight);
            return changed == null ? null : $"The evidence row {changed.Key}, recorded at block {changed.RecordedAtHeight}, was changed above block {vfxHeight}.";
        }

        /// <summary>
        /// Rollback: removes the evidence rows written above <paramref name="vfxHeight"/> and records them, with the target
        /// and the rollback's <paramref name="tip"/> (the stored tip when null), in the <see cref="EvidenceRollbackPending"/>
        /// row, all in one write; returns them as they were, for <see cref="PutBack"/> when the rollback does not complete.
        /// With no row to remove nothing is written. Only for rows <see cref="WhyNotUndoableAbove"/> passes.
        /// </summary>
        public static List<ValidatorEvidenceRow> UndoAbove(long vfxHeight, LiteDatabase? db = null, Block? tip = null, IReadOnlyList<Block>? removing = null)
        {
            var d = db ?? Db;
            if (d == null) return new List<ValidatorEvidenceRow>();
            if (WhyNotUndoableAbove(vfxHeight, d) is { } why) throw new InvalidOperationException(why);
            var rows = Rows(d).Find(x => x.LastModifiedHeight > vfxHeight).ToList();
            if (rows.Count == 0) return rows;
            tip ??= Globals.LastBlock;
            var pending = new EvidenceRollbackPending { TargetHeight = vfxHeight, TipHeight = tip?.Height ?? vfxHeight, TipHash = tip?.Hash ?? "", Rows = rows.ToList() };
            foreach (var b in removing ?? (tip != null ? new[] { tip } : Array.Empty<Block>()))
                if (b != null && b.Height > vfxHeight) pending.BlockHashes[b.Height] = b.Hash;
            var writes = rows.Select(r => (Action)(() =>
            {
                if (!Rows(d).Delete(r.Key)) throw new InvalidOperationException($"the evidence row {r.Key} was not removed");
            })).ToList();
            writes.Add(() => Pending(d).Upsert(pending));
            WriteTogether(d, writes);
            return rows;
        }

        /// <summary>
        /// A rollback that removed <paramref name="rows"/> (<see cref="UndoAbove"/>) and then did not complete left the blocks
        /// that recorded them in place: the rows go back, field for field, and the <see cref="EvidenceRollbackPending"/> row is
        /// deleted, all in one write. Throws when they cannot.
        /// </summary>
        public static void PutBack(IReadOnlyList<ValidatorEvidenceRow> rows, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null || rows.Count == 0) return;
            var writes = rows.Select(r => (Action)(() =>
            {
                Rows(d).Insert(r);
                if (Row(r.Key, d) == null) throw new NodeStateFaultException($"the evidence row {r.Key} was not put back");
            })).ToList();
            writes.Add(() => Pending(d).Delete(1));
            WriteTogether(d, writes);
        }

        /// <summary>The rows a fast rollback removed and whose blocks it has not yet removed (<see cref="EvidenceRollbackPending"/>), or null.</summary>
        public static EvidenceRollbackPending? RollbackPending(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            return d == null ? null : Pending(d).FindById(1);
        }

        /// <summary>The fast rollback completed, or its rows were put back or replaced by a restore: the pending row goes.</summary>
        public static void ClearRollbackPending(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d != null) Pending(d).Delete(1);
        }

        /// <summary>
        /// The unsigned evidence transaction from <paramref name="fromAddress"/> carrying <paramref name="evidence"/> (the
        /// Kind, the Signer and the two messages), with no fee. Shared by the wallet route, which signs it with a key this
        /// node holds, and by the raw route, whose caller signs the hash.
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
            tx.Build();
            return tx;
        }
    }
}
