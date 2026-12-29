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
        /// <summary>
        /// The offence (<see cref="SlashingEvidence.OffenceKey"/>): <c>signer|Attestation|height</c>, <c>signer|Election|epochHash|rung</c>,
        /// <c>voter|FinalityDouble|targetEpoch</c> or <c>voter|FinalitySurround|outerTargetEpoch|innerTargetEpoch</c>.
        /// </summary>
        [BsonId] public string Key { get; set; } = "";
        /// <summary>The validator whose key signed both messages.</summary>
        public string Address { get; set; } = "";
        /// <summary>
        /// <see cref="SlashingEvidence.AttestationKind"/>, <see cref="SlashingEvidence.ElectionKind"/>,
        /// <see cref="SlashingEvidence.FinalityDoubleKind"/> or <see cref="SlashingEvidence.FinalitySurroundKind"/>.
        /// </summary>
        public string Kind { get; set; } = "";
        /// <summary>
        /// The height of the older of the two messages (an attestation's height, a record's effective height, the lower of two
        /// finality votes' target checkpoint heights).
        /// </summary>
        public long MessageHeight { get; set; }
        public string TransactionHash { get; set; } = "";
        public string SubmittedBy { get; set; } = "";
        public long RecordedAtHeight { get; set; }
        /// <summary>The evidence as it was sent: both messages and both signatures, for anyone to check again.</summary>
        public string Evidence { get; set; } = "";
        /// <summary>
        /// The VFX this evidence burned from the signer: min(balance, the stake its bond held) for an offence at or above the
        /// burn height of its kind, 0 for one that is only recorded (or whose bond no longer held a stake, which still ejects)
        /// and for one held (<see cref="Held"/>) until a resume burns it (<see cref="HeldBurnedAtHeight"/>).
        /// A rollback across its block puts it back (a restore, as the bond row changed with it).
        /// </summary>
        public decimal Burned { get; set; }
        /// <summary>
        /// Set while this row's burn is written but its debit is not known to have landed: the row and the slash are one
        /// write, the balance (another database) is debited after it, and the mark comes off once the debit has. A row still
        /// marked when no block is being applied is a burn a stopped node left half done (<see cref="SlashingEvidence.CompletePendingBurns"/>).
        /// </summary>
        public bool DebitPending { get; set; }
        /// <summary>The signer's balance as the burn read it, before its debit: what tells, after a stop, whether the debit landed.</summary>
        public decimal BalanceBeforeDebit { get; set; }
        /// <summary>
        /// The block whose correction (Globals.SlashCorrections) credited back this row's burn and lifted its slash; null while
        /// none has. The row itself, its amount and its digest entry stay as recorded: the correction is an entry of its own.
        /// </summary>
        public long? CorrectedAtHeight { get; set; }
        /// <summary>
        /// The block at which the correction or held burn this row's offence was pinned for could not have its writes worked
        /// out from the rows (SlashingEvidence.PlanFaultIsNoOp, from CsReportV3RulesHeight): it is a no-op on every node, and
        /// this mark, written alike by every node, says so to every later look (the node's checks, a restore, a rebuild,
        /// which redoes it). Null otherwise, and so on every row written before the height.
        /// </summary>
        public long? PlanRefusedAtHeight { get; set; }
        /// <summary>As <see cref="DebitPending"/>, for a correction's credit: set while the correction is written and its credit not known to have landed.</summary>
        public bool CreditPending { get; set; }
        /// <summary>The signer's balance as the correction read it, before its credit.</summary>
        public decimal BalanceBeforeCredit { get; set; }
        /// <summary>
        /// True for an offence that would have burned and was held instead (from Globals.SlashEjectionCapHeight): past the
        /// ejection cap, or while burning was paused (<see cref="SlashingEvidence.BurnPaused"/>). It burned nothing and ejected
        /// nobody when recorded, and it pauses burning until a resume. Null for every other row, whose stored form is then unchanged.
        /// </summary>
        public bool? Held { get; set; }
        /// <summary>
        /// The block at which a resume (Globals.SlashResumes) burned this held offence and slashed its bond (the block after the
        /// resume's own, where it takes effect); null while none has.
        /// <see cref="Burned"/>, <see cref="DebitPending"/> and <see cref="BalanceBeforeDebit"/> then describe that burn.
        /// </summary>
        public long? HeldBurnedAtHeight { get; set; }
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
        /// <summary>The slashing digest entries removed with them, as they were (none in a row written before the digest).</summary>
        public List<SlashDigestEntry> DigestEntries { get; set; } = new();
    }

    /// <summary>
    /// Evidence that one validator key signed two conflicting messages (trust model of 3 December 2026, TM-S3): two V2 block
    /// attestations at one height of different blocks that are not a released re-sign, or two V2 election texts for one
    /// epoch and rung. From <see cref="Globals.EvidenceRecordHeight"/> any account may send it, with no fee and nothing paid
    /// for it. Every node checks it from the two signed messages and chain data alone: the membership chain (the signer sat
    /// on the committee the text names, or was an elector of the election), the bond row (held at the message height), this
    /// chain's id and epoch at that height, and the evidence table. Each offence is recorded once, from the block that
    /// carries its first accepted evidence. From <see cref="Globals.SlashBurnHeight"/> an attestation offence at or above that
    /// height (an election one from <see cref="Globals.ElectionSlashBurnHeight"/>, a finality one from
    /// <see cref="Globals.FinalitySlashBurnHeight"/>) also burns min(balance, the stake) from
    /// the signer, with nothing credited, and slashes its bond for good (<see cref="ValidatorBondRow.SlashedAtHeight"/>): the
    /// address is ejected, and evidence against it is refused from then on. P is untouched until its next change point. From
    /// that height too an attestation signed above the signer's exit height is no offence: its roles ended there.
    /// From <see cref="Globals.FinalityVoteHeight"/> it also takes the two finality offences (FinalityVote): two different
    /// votes of one voter for one target epoch, or one vote whose link surrounds another's, each vote from a voter of its
    /// link whose bond held at its target, recorded the same way and burned from <see cref="Globals.FinalitySlashBurnHeight"/>.
    /// From <see cref="Globals.SlashEjectionCapHeight"/> (at or below every burn height) at most max(2, floor(N / 10)) addresses
    /// are ejected in any window of <see cref="WindowBlocks"/> blocks; an offence past it is held, and burning pauses until a
    /// pinned resume (SlashingEvidence.Cap).
    /// </summary>
    public static partial class SlashingEvidence
    {
        public const string Collection = "validator_evidence";
        /// <summary>The one <see cref="EvidenceRollbackPending"/> row, while a fast rollback has removed rows and not yet its blocks.</summary>
        public const string RollbackPendingCollection = "evidence_rollback_pending";
        public const string AttestationKind = "Attestation";
        public const string ElectionKind = "Election";
        /// <summary>One voter's two different finality votes for one target epoch (FinalityVote.IsDouble), from Globals.FinalityVoteHeight.</summary>
        public const string FinalityDoubleKind = "FinalityDouble";
        /// <summary>One voter's two finality votes, one link strictly inside the other (FinalityVote.Surrounds), from Globals.FinalityVoteHeight.</summary>
        public const string FinalitySurroundKind = "FinalitySurround";

        /// <summary>Whether <paramref name="kind"/> is one of the two finality offences.</summary>
        public static bool IsFinalityKind(string? kind) => kind == FinalityDoubleKind || kind == FinalitySurroundKind;

        /// <summary>Whether a block at <paramref name="height"/> takes finality evidence: from Globals.FinalityVoteHeight (never before the evidence height).</summary>
        public static bool FinalityActive(long height) => Active(height) && height >= Globals.FinalityVoteHeight;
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

        /// <summary>
        /// The bounds a text of evidence is read with before any of it is turned into objects, wherever it comes from (the
        /// operator's SubmitEvidence body, a record the watcher kept): an election record's replaced members as many as
        /// evidence can hold, as admission and blocks take them (<see cref="RecordFormRefusal"/>); every other list and
        /// member as plain JSON within the host's shape (casters at most 256, as <see cref="MaxRecordCasters"/>).
        /// </summary>
        public sealed class EvidenceRecordShape
        {
            [VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.EvidenceEntries)]
            public List<string>? Replaced { get; set; }
        }

        /// <summary>One message of evidence: an election record's is <see cref="EvidenceRecordShape"/>.</summary>
        public sealed class EvidenceMessageShape
        {
            public EvidenceRecordShape? Record { get; set; }
        }

        /// <summary>Evidence: its two messages.</summary>
        public sealed class EvidenceShape
        {
            public EvidenceMessageShape? A { get; set; }
            public EvidenceMessageShape? B { get; set; }
        }

        /// <summary>The body of the operator's SubmitEvidence route: { FromAddress, Evidence }.</summary>
        public sealed class SubmitEvidenceShape
        {
            public EvidenceShape? Evidence { get; set; }
        }
        /// <summary>The most offences recorded against one signer that burn nothing. An offence that burns is never refused by it.</summary>
        public const int MaxRowsPerSigner = 16;

        private static LiteDatabase Db => DbContext.DB_BtcAttest;
        private static ILiteCollection<ValidatorEvidenceRow> Rows(LiteDatabase? db) => (db ?? Db).GetCollection<ValidatorEvidenceRow>(Collection);
        private static ILiteCollection<EvidenceRollbackPending> RollbackPendingRows(LiteDatabase? db) => (db ?? Db).GetCollection<EvidenceRollbackPending>(RollbackPendingCollection);

        public static bool Active(long height) => height >= Globals.EvidenceRecordHeight;

        public static void EnsureIndexes(LiteDatabase db)
        {
            var rows = db.GetCollection<ValidatorEvidenceRow>(Collection);
            rows.EnsureIndex(x => x.LastModifiedHeight);
            rows.EnsureIndex(x => x.Address);
            rows.EnsureIndex(x => x.DebitPending);
            rows.EnsureIndex(x => x.CreditPending);
            rows.EnsureIndex(x => x.RecordedAtHeight);
            rows.EnsureIndex(x => x.Held);
        }

        /// <summary>The key of one offence: the signer, the kind, and the height (an attestation) or the epoch and rung (an election).</summary>
        public static string OffenceKey(string signer, string kind, params object[] at) => string.Join("|", new object[] { signer, kind }.Concat(at));

        /// <summary>
        /// Whether the table holds the offence under any spelling of its key (the store's lookups ignore case). Node-local
        /// readers only (the watcher): what the check reads is <see cref="Row"/>, matched exactly.
        /// </summary>
        internal static bool RecordedUnderAnySpelling(string? key) => !string.IsNullOrEmpty(key) && Db != null && Rows(null).FindById(key) != null;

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

        /// <summary>
        /// The VFX that evidence recorded by the block at <paramref name="height"/> burned from <paramref name="address"/>, its
        /// debit landed: what the block's parent left on the balance beyond what it holds now. Zero for a block not yet applied.
        /// </summary>
        public static decimal BurnedInBlock(string? address, long height, LiteDatabase? db = null) =>
            RowsFor(address, db).Where(r => BurnHeightOf(r) == height && !r.DebitPending).Sum(r => r.Burned);

        /// <summary>Every recorded evidence, for the read route.</summary>
        public static List<ValidatorEvidenceRow> AllRows(LiteDatabase? db = null) =>
            (db == null && Db == null) ? new List<ValidatorEvidenceRow>() : Rows(db).FindAll().OrderBy(r => r.RecordedAtHeight).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();

        /// <summary>
        /// Whether the address had lost its bond to evidence as of the parent of a block at <paramref name="height"/>: its bond
        /// row carries a block below the height that slashed it (<see cref="ValidatorBondRow.SlashedAtHeight"/>, written only
        /// from Globals.SlashBurnHeight). A slash at or above the height is not read, so a later one never changes how an
        /// earlier block is judged. Evidence against an address so slashed is refused.
        /// </summary>
        public static bool AlreadySlashed(string address, long height, LiteDatabase? db = null) => ValidatorBond.SlashedBefore(address, height, db);

        /// <summary>
        /// Whether an offence of <paramref name="kind"/> by a message at <paramref name="messageHeight"/> burns: an attestation
        /// from <see cref="Globals.SlashBurnHeight"/>, an election from <see cref="Globals.ElectionSlashBurnHeight"/>, a double or
        /// surround finality vote from <see cref="Globals.FinalitySlashBurnHeight"/> (the lower target's checkpoint height). The
        /// message height decides, so an act from before the gate is only ever recorded.
        /// </summary>
        public static bool Burns(string kind, long messageHeight) =>
            kind == AttestationKind ? messageHeight >= Globals.SlashBurnHeight
            : kind == ElectionKind ? messageHeight >= Globals.ElectionSlashBurnHeight
            : IsFinalityKind(kind) && messageHeight >= Globals.FinalitySlashBurnHeight;

        /// <summary>What a checked evidence says: whose key, which kind, the older message's height, and the offence.</summary>
        public sealed record Finding(string Signer, string Kind, long MessageHeight, string Key);

        /// <summary>
        /// One offence as its messages state it, from their structure alone: the key, the older message's height, the check
        /// of the two signatures, and the read that places the signer on the chain (the committee or the electorate), which
        /// gives the height its bond is judged at or why it is refused. An attestation's bond height is its own, known
        /// before that read (<c>BondHeightBeforeSeat</c>); an election's is the election's. With <c>BondAsCounted</c> (finality
        /// votes) the bond also holds where Finality.Countable took it (ValidatorBond.Holds on the row as it stands), so a vote
        /// that counted is never refused for its bond.
        /// </summary>
        /// <summary>
        /// One offence as judged. MessageHeight is the lower of its two messages' heights (the window, the burn gate and the exit
        /// read it); LatestHeight, when the two differ, the higher: a correction forgives only an offence both of whose messages
        /// were signed below it, so it reads that one.
        /// </summary>
        private sealed record Claim(string Key, long MessageHeight, long? BondHeightBeforeSeat, Func<bool> SignaturesHold, Func<(string? Refusal, long BondHeight)> Seat, string SeatKey, bool BondAsCounted = false, long? LatestHeight = null);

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
        /// Only rows recorded, and slashes made, by blocks below the height are read: a node judging an older block (a
        /// rescan) on a later table reaches the verdict that block was given.
        /// </summary>
        public static (string? Refusal, Finding? Finding) Check(Transaction tx, long height, LiteDatabase? db = null) =>
            CheckAgainst(tx, height, db, sameBlock: false);

        /// <summary>
        /// <see cref="Check"/> as the table stands: as the block's parent left it (<paramref name="sameBlock"/> false: only rows
        /// recorded and slashes made below the height), or as the block being applied has left it so far (true: this block's
        /// own earlier evidence too). The apply reads both, to tell a refusal the block's own earlier evidence caused from any other.
        /// </summary>
        private static (string? Refusal, Finding? Finding) CheckAgainst(Transaction tx, long height, LiteDatabase? db, bool sameBlock)
        {
            var (refusal, finding, _) = Judge(tx, height, db, sameBlock);
            return (refusal, finding);
        }

        /// <summary>
        /// <see cref="Check"/>, with whether a refusal holds for good: the transaction or its two messages are wrong in
        /// themselves (their form, chain, order, an exempt pair, a signature), so every node refuses them at every height. A
        /// refusal that depends on when or where it is judged (the gate, the window, the evidence table, the bond, the
        /// membership chain) does not: an honest node may have judged it otherwise a moment before. Node-local use only (a
        /// relaying peer's penalty, the watcher dropping a pair); what a block may hold reads <see cref="Check"/>. Reads the
        /// table as <see cref="CheckAgainst"/> does for <paramref name="sameBlock"/> (false: as the block's parent left it).
        /// With <paramref name="admission"/> (mempool admission only, never a block), a refusal from the membership chain or
        /// the election's epoch is remembered for a short while (<see cref="AdmissionRefusal"/> reads it first).
        /// </summary>
        internal static (string? Refusal, Finding? Finding, bool ForGood) Judge(Transaction tx, long height, LiteDatabase? db = null, bool sameBlock = false, bool admission = false)
        {
            bool Counts(ValidatorEvidenceRow r) => sameBlock ? r.RecordedAtHeight <= height : r.RecordedAtHeight < height;
            // Slashed as of the block's parent, or (the apply) by the block itself so far: a corrected slash reads to its lift.
            bool Slashed(ValidatorBondRow? r) => ValidatorBond.BurnActive(height) && (sameBlock ? ValidatorBond.SlashedAsOfThisBlock(r, height) : ValidatorBond.SlashedBefore(r, height));
            if (!Active(height)) return ("Evidence of a validator's conflicting signatures is taken only from the evidence height.", null, false);
            if (tx.Amount != 0M) return ("An evidence transaction carries no amount.", null, true);
            if (tx.Fee != 0M) return ("An evidence transaction pays no fee.", null, true);
            if (tx.ToAddress != tx.FromAddress) return ("An evidence transaction is sent to its own sender.", null, true);
            if (string.IsNullOrEmpty(tx.Data) || tx.Data.Length > MaxDataChars) return ($"An evidence transaction's data is 1 to {MaxDataChars} characters.", null, true);
            JObject data;
            try { data = ConsensusData.ParseObjectNoDates(tx.Data, height); }
            catch { return ("The evidence cannot be read.", null, true); }

            var signer = data["Signer"]?.Type == JTokenType.String ? data["Signer"]!.Value<string>() : null;
            if (string.IsNullOrEmpty(signer)) return ("The evidence names no signer.", null, true);
            var kind = data["Kind"]?.Type == JTokenType.String ? data["Kind"]!.Value<string>() : null;
            var timed = false;
            (string? refusal, Claim? claim) = kind switch
            {
                AttestationKind => CheckAttestations(data, signer!, height, out timed),
                ElectionKind => CheckElectionRecords(data, signer!, height, out timed),
                FinalityDoubleKind or FinalitySurroundKind => CheckFinalityVotes(data, signer!, kind!, height, db, out timed),
                _ => (KindRefusal(height), (Claim?)null),
            };
            if (refusal != null) return (refusal, null, !timed);

            // An election record is signed as the V2 election text, which names this chain's epoch at its height from this
            // node's list of epochs (a custom testnet's come from its configuration, and a release raises them): a node with
            // another list reads another text, so a signature that fails here may hold there. Not for good. An attestation
            // is carried as the text signed, so its signature fails on every node alike.
            // A finality vote, like an attestation, is carried as the text signed.
            if (!claim!.SignaturesHold()) return ($"A message in the evidence is not signed by {signer}.", null, kind != ElectionKind);
            // Slashed as the table is read: by a block below this one, or (the apply, so far) by this block's earlier evidence.
            if (Slashed(ValidatorBond.Row(signer, db))) return ($"{signer} is already slashed.", null, false);
            // A correction answered for everything the address signed below its block: none of it burns the address again.
            if (ValidatorBond.ForgivenByCorrection(ValidatorBond.Row(signer, db), claim.LatestHeight ?? claim.MessageHeight, height, sameBlock))
                return ($"{signer}'s slash was corrected at block {ValidatorBond.Row(signer, db)!.SlashCorrectedAtHeight}: nothing it signed below that block is evidence.", null, false);
            if (Row(claim.Key, db) is { } recorded && Counts(recorded)) return ($"Evidence of this offence by {signer} is already recorded.", null, false);
            // The cap bounds rows that burn nothing; it never shields a burn. An offence held while burning is paused
            // (Globals.SlashEjectionCapHeight) burns nothing, and is bounded by it once the signer has a held row of the pause:
            // its first one is always taken, so that the pause's release can list it.
            if (!MayBurn(kind!, claim.MessageHeight, height, db, sameBlock) && RowsFor(signer, db).Count(Counts) >= MaxRowsPerSigner
                && !(Burns(kind!, claim.MessageHeight) && CapActive(height) && !HeldInPause(signer, height, db, sameBlock)))
                return ($"{MaxRowsPerSigner} offences by {signer} are already recorded.", null, false);
            // The bond before any block is read, where its height is known (an attestation's): no validator signed otherwise.
            var bond = ValidatorBond.Row(signer, db);
            string NoBond(long? at) => $"{signer} held no validator bond{(at is { } h ? $" at block {h}" : "")}: there is no validator to record evidence against.";
            if (bond == null) return (NoBond(claim.BondHeightBeforeSeat), null, false);
            bool BondHeld(long at) => ValidatorBond.HeldAt(bond, at, db) || (claim.BondAsCounted && ValidatorBond.Holds(bond, at, db));
            if (claim.BondHeightBeforeSeat is { } known && !BondHeld(known)) return (NoBond(known), null, false);
            // From the burn height a member's roles end at its exit height: the verifier counts nothing it signs above it, so
            // such an attestation is no offence. Read at the message's own height, as the verifier read the member there (an
            // act below the gate counted, and stays evidence).
            if (kind == AttestationKind && ValidatorBond.BurnActive(claim.MessageHeight) && ValidatorBond.ExitAsOf(bond, claim.MessageHeight) is long exitedAt)
                return ($"{signer} exited at block {exitedAt}: its role had ended before height {claim.MessageHeight}, so nothing it signed there counts.", null, false);
            BeforeChainReadForTests?.Invoke();
            var (seatRefusal, bondHeight) = claim.Seat();
            seatRefusal ??= BondHeld(bondHeight) ? null : NoBond(bondHeight);
            if (seatRefusal != null)
            {
                if (admission) RememberSeatRefusal(claim.SeatKey, seatRefusal);
                return (seatRefusal, null, false);
            }
            return (null, new Finding(signer!, kind!, claim.MessageHeight, claim.Key), false);
        }

        /// <summary>
        /// Two V2 attestation texts by <paramref name="signer"/> at one height h of different blocks (rule D spec 4.1): each
        /// parses, names this chain at its epoch at h, h is inside the window and at or below the carrying block, one text
        /// names a committee of this chain at h with the signer on it, A's block hash is below B's, and neither is a released
        /// re-sign of the other (<see cref="Exempt"/>). The texts are read as carried and never rebuilt.
        /// </summary>
        private static (string?, Claim?) CheckAttestations(JObject data, string signer, long height, out bool timed)
        {
            timed = false;
            var a = SignedText(data["A"]);
            var b = SignedText(data["B"]);
            if (a == null || b == null) return ("The evidence needs two attestations, each a text and its signature.", null);
            if (!AttestationV2.TryParse(a.Value.Text, out var ta) || !AttestationV2.TryParse(b.Value.Text, out var tb))
                return ("An attestation in the evidence is not a V2 attestation text.", null);
            var h = ta!.Height;
            if (tb!.Height != h) return ("The two attestations are not at one height.", null);
            if (!ConsensusMessageFormatter.NamesTheChainAt(h)) return ("An attestation below the height its form names the chain is never taken as evidence.", null);
            if (WindowRefusal(h, h, height) is { } window) { timed = true; return (window, null); }
            var chain = ConsensusMessageFormatter.ChainIdAt(h);
            if (ta.Chain != chain || tb.Chain != chain)
            {
                // Another network or genesis is wrong on every node. Another epoch of this chain is not: the epochs come from
                // each node's list (a custom testnet's from its configuration, and a release raises them), so a node with
                // another list may take what this one refuses.
                timed = OfThisChain(ta.Chain) && OfThisChain(tb.Chain);
                return ($"An attestation names another chain, or another epoch of this one, than {chain}.", null);
            }
            // Two texts over one block are never evidence: an honest caster keeps one text per block, and this release
            // punishes only two blocks.
            if (ta.Block == tb.Block) return ("The two attestations are of the same block.", null);
            if (string.CompareOrdinal(ta.Block, tb.Block) > 0) return ("The attestations are in canonical order: A's block hash is below B's.", null);
            if (Exempt(ta, tb)) return ("One attestation names the other at its time, with one parent and one committee: a released re-sign, not an offence.", null);
            var key = OffenceKey(signer, AttestationKind, h);
            return (null, new Claim(key, h, h,
                () => SignatureService.VerifySignature(signer, a.Value.Text, a.Value.Signature) && SignatureService.VerifySignature(signer, b.Value.Text, b.Value.Signature),
                () => (CommitteeRefusal(signer, h, height, ta.Committee, tb.Committee), h),
                AttestationSeatKey(key, ta.Committee, tb.Committee)));
        }

        /// <summary>Whether a chain id names this network and genesis, at any epoch.</summary>
        private static bool OfThisChain(string? chain) => chain != null && chain.StartsWith(ConsensusMessageFormatter.ChainId + ":", StringComparison.Ordinal);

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
        internal static string? CommitteeRefusal(string signer, long h, long height, params string[] fields)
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
        private static (string?, Claim?) CheckElectionRecords(JObject data, string signer, long height, out bool timed)
        {
            timed = false;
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
            if (WindowRefusal(messageHeight, Math.Max(ra.EffectiveFromHeight, rb.EffectiveFromHeight), height) is { } window) { timed = true; return (window, null); }
            string pa, pb;
            try { (pa, pb) = (CasterMembershipStore.CanonicalPayload(ra), CasterMembershipStore.CanonicalPayload(rb)); }
            catch (Exception ex) { StateData.IsOutOfMemory(ex); return ("A record in the evidence cannot be read.", null); }
            // The V2 text holds every field the chain acts on and no IP, key or probe result, so an honest elector, which signs
            // one record per epoch and rung, never signs two texts there: any two different texts are the offence, the same
            // caster set on two forks included.
            if (string.Equals(pa, pb, StringComparison.Ordinal))
                return ("The two records are the same record.", null);
            var key = OffenceKey(signer, ElectionKind, ra.EpochHash, ra.Rung);
            return (null, new Claim(key, messageHeight, null,
                () => SignatureService.VerifySignature(signer, pa, sa) && SignatureService.VerifySignature(signer, pb, sb),
                () =>
                {
                    // One record of this chain's election is enough, as one committee field is for attestations.
                    var epoch = new[] { ra, rb }.Select(VreeElection.EpochOnChainUncached).FirstOrDefault(e => e != null && e.Electors.ContainsKey(signer));
                    return epoch == null ? ($"{signer} is not an elector of this chain's election for that epoch.", 0L) : (null, epoch.BondHeight);
                },
                ElectionSeatKey(key, ra, rb), LatestHeight: Math.Max(ra.EffectiveFromHeight, rb.EffectiveFromHeight)));
        }

        private static (CasterMembershipRecord Record, string Signature)? ElectionRecord(JToken? t)
        {
            if (t is not JObject o || o["Record"] is not JObject r || o["Signature"]?.Type != JTokenType.String) return null;
            if (r["Casters"] is not JArray casters || casters.Count == 0 || casters.Count > MaxRecordCasters) return null;
            CasterMembershipRecord? record;
            try { record = TextReads.Parsed(r, written => written.ToObject<CasterMembershipRecord>()); }
            catch { return null; }
            var sig = o["Signature"]!.Value<string>();
            // Election records only, each of an epoch: a maintenance hold has neither epoch nor rung (all at rung 0), so two
            // holds an honest validator signed would pass for one rung signed twice.
            return record == null || !VreeElection.IsElectionRecord(record) || string.IsNullOrWhiteSpace(record.EpochHash) || string.IsNullOrEmpty(sig)
                ? null : (record, sig!);
        }

        /// <summary>
        /// Why the evidence's kind is not one this height takes. Below Globals.FinalityVoteHeight the answer every node gave
        /// before the finality kinds existed; a finality kind there is refused for now, not for good (a node a block ahead takes it).
        /// </summary>
        private static string KindRefusal(long height) =>
            FinalityActive(height) ? $"The evidence's kind is {AttestationKind}, {ElectionKind}, {FinalityDoubleKind} or {FinalitySurroundKind}."
            : $"The evidence's kind is {AttestationKind} or {ElectionKind}.";

        private const string FinalityGateRefusal = "Evidence of a finality vote is taken only from the finality vote height.";

        /// <summary>
        /// Two finality votes by <paramref name="signer"/> (FinalityVote), the offence <paramref name="kind"/> names: a double
        /// (two different texts for one target epoch, FinalityVote.IsDouble) or a surround (one link strictly inside the
        /// other, FinalityVote.Surrounds), in either order. Each text parses in its one spelling, names the signer as its
        /// voter and this chain at its epoch at its target checkpoint's height, and its target is above the epoch of
        /// Globals.FinalityVoteHeight, inside the window measured from its own checkpoint height, at or below the carrying
        /// block, and outside every pinned checkpoint's pardoned range (Finality.Pardoned). The bond is judged at both target
        /// heights (the lower before any state is read, the higher after), held there as ValidatorBond.HeldAt reads it or as
        /// counting took it (ValidatorBond.Holds), and the signer must be one of the voters counting can have read for each
        /// link (<see cref="MayHaveCounted"/>, as the carrying block's parent left the checkpoints). Evidence takes a superset
        /// of what counts. The texts are read as carried and never rebuilt.
        /// </summary>
        private static (string?, Claim?) CheckFinalityVotes(JObject data, string signer, string kind, long height, LiteDatabase? db, out bool timed)
        {
            timed = false;
            if (!FinalityActive(height)) { timed = true; return (FinalityGateRefusal, null); }
            var a = SignedText(data["A"]);
            var b = SignedText(data["B"]);
            if (a == null || b == null) return ("The evidence needs two finality votes, each a text and its signature.", null);
            if (!FinalityVote.TryParse(a.Value.Text, out var va, out _) || !FinalityVote.TryParse(b.Value.Text, out var vb, out _))
                return ("A vote in the evidence is not a finality vote text.", null);
            if (va!.Voter != signer || vb!.Voter != signer) return ($"A vote in the evidence is not {signer}'s.", null);
            if (string.Equals(a.Value.Text, b.Value.Text, StringComparison.Ordinal)) return ("The two votes are the same vote.", null);
            if (FinalityOffenceKey(signer, kind, va, vb) is not { } key)
                return (kind == FinalityDoubleKind
                    ? "The two votes are not for one target epoch: not a double vote."
                    : "Neither vote's link lies strictly inside the other's: not a surround vote.", null);
            // A target at or below the gate's own epoch is never one a vote counted, on any node.
            var floor = FinalityVote.EpochOf(Globals.FinalityVoteHeight);
            if (va.TargetEpoch <= floor || vb.TargetEpoch <= floor)
                return ("A vote whose target is at or below the finality vote height's checkpoint is never taken as evidence.", null);
            // Each target's checkpoint height, from the epoch, once the epoch is known to be at or below this block's (no overflow).
            var newestEpoch = Math.Max(va.TargetEpoch, vb.TargetEpoch);
            if (newestEpoch > FinalityVote.EpochOf(height)) { timed = true; return ($"A vote in the evidence targets epoch {newestEpoch}, above this block's.", null); }
            var (ha, hb) = (FinalityVote.HeightOf(va.TargetEpoch), FinalityVote.HeightOf(vb.TargetEpoch));
            if (WindowRefusal(Math.Min(ha, hb), Math.Max(ha, hb), height) is { } window) { timed = true; return (window, null); }
            var (ca, cb) = (ConsensusMessageFormatter.ChainIdAt(ha), ConsensusMessageFormatter.ChainIdAt(hb));
            if (va.ChainId != ca || vb.ChainId != cb)
            {
                // As for attestations: another network or genesis is wrong on every node, another epoch of this chain is not.
                timed = OfThisChain(va.ChainId) && OfThisChain(vb.ChainId);
                return ($"A vote names another chain, or another epoch of this one, than the chain at its target ({ca}).", null);
            }
            // A pin a release adds pardons what it covers; a node of an earlier release, without it, judges otherwise.
            if (Finality.Pardoned(va.TargetEpoch) || Finality.Pardoned(vb.TargetEpoch))
            {
                timed = true;
                return ("A vote's target epoch is pardoned by a pinned checkpoint: never finality evidence.", null);
            }
            var (va2, vb2) = (va, vb);
            var (sa, sb) = (a.Value, b.Value);
            return (null, new Claim(key, Math.Min(ha, hb), Math.Min(ha, hb),
                () => SignatureService.VerifySignature(signer, sa.Text, sa.Signature) && SignatureService.VerifySignature(signer, sb.Text, sb.Signature),
                () => (FinalityVoterRefusal(signer, va2, height, db) ?? FinalityVoterRefusal(signer, vb2, height, db), Math.Max(ha, hb)),
                FinalitySeatKey(key, va2, vb2), BondAsCounted: true, LatestHeight: Math.Max(ha, hb)));
        }

        /// <summary>
        /// The offence two votes by <paramref name="signer"/> are under <paramref name="kind"/>, or null when they are not it:
        /// <c>voter|FinalityDouble|targetEpoch</c>, or <c>voter|FinalitySurround|outerTargetEpoch|innerTargetEpoch</c> in
        /// whichever order the two are given. Pure.
        /// </summary>
        internal static string? FinalityOffenceKey(string signer, string? kind, FinalityVote a, FinalityVote b)
        {
            if (a.Voter != signer || b.Voter != signer) return null;
            if (kind == FinalityDoubleKind)
                return FinalityVote.IsDouble(a, b) ? OffenceKey(signer, FinalityDoubleKind, a.TargetEpoch) : null;
            if (kind != FinalitySurroundKind) return null;
            var (outer, inner) = FinalityVote.Surrounds(a, b) ? (a, b) : FinalityVote.Surrounds(b, a) ? (b, a) : (null, null);
            return outer == null ? null : OffenceKey(signer, FinalitySurroundKind, outer.TargetEpoch, inner!.TargetEpoch);
        }

        /// <summary>
        /// Why <paramref name="signer"/> is not one of the voters <see cref="MayHaveCounted"/> gives for <paramref name="vote"/>'s
        /// link to a block at <paramref name="height"/>, or null. A vote no node could count is no offence.
        /// </summary>
        private static string? FinalityVoterRefusal(string signer, FinalityVote vote, long height, LiteDatabase? db) =>
            MayHaveCounted(signer, vote.SourceEpoch, vote.TargetEpoch, height, db)
                ? null
                : $"{signer} is not one of the voters of the link {vote.SourceEpoch}->{vote.TargetEpoch} at its target.";

        /// <summary>
        /// Whether <paramref name="signer"/> is in any set of voters Finality.Count can have read for the link
        /// <paramref name="sourceEpoch"/> → <paramref name="targetEpoch"/>, as the chain stands for a block at
        /// <paramref name="height"/> (only checkpoints made final by a block below it, so the answer is the same whether the
        /// block is judged against its parent or while it is applied). Evidence takes a superset of what counts, so every
        /// vote finality counts is slashable.
        /// <para>Count reads the members of P at the last checkpoint final at or below the source (ValidatorSeats.SetForCheckpoint), at each block that carries
        /// a vote of the link, the earliest of which is the target's checkpoint plus Globals.FinalityVoteDelayBlocks. That
        /// checkpoint only rises as blocks go on, and it is never above the source. So the sets it can have read are those of
        /// the final checkpoints at or below the source from the last one final before that earliest block up to the newest:
        /// every one of them is read here, newest first. A checkpoint made final in between but never the newest at a
        /// counting block is read too; that only widens the set. For a target a whole exit time above such a checkpoint Count reads the
        /// seats in force at the target instead (Finality.VotersAsOf, asked here too).</para>
        /// <para>No seat state is read: a seat suspended or out at the block judged (Count leaves those out from
        /// Globals.FinalityEnforceHeight) is still one of the members of P at that checkpoint, so going quiet or leaving after
        /// a double vote does not escape it. An honest seat never signs two votes that conflict (FinalityVoteRecord.TrySign),
        /// so the wider set costs it nothing.</para>
        /// </summary>
        internal static bool MayHaveCounted(string signer, long sourceEpoch, long targetEpoch, long height, LiteDatabase? db = null)
        {
            var earliestCarry = FinalityVote.HeightOf(targetEpoch) + Globals.FinalityVoteDelayBlocks;
            // Newest first along the key's index, read lazily: the loop stops at the cutoff below, so a recent link reads only
            // the few newest checkpoints, not the whole history.
            var finals = (db ?? Db).GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Query()
                .Where(x => x.Epoch <= sourceEpoch).OrderByDescending(x => x.Epoch).ToEnumerable()
                .Where(x => x.Final && x.FinalAtHeight < height);
            var changePoints = new HashSet<long>();
            foreach (var checkpoint in finals)
            {
                var asOf = Finality.VotersAsOf(checkpoint.Epoch, targetEpoch);
                // One read per change point: checkpoints under one set read the same members.
                if (changePoints.Add(ValidatorSeats.ChangePointAtOrBelow(asOf - 1))
                    && (ValidatorSeats.SetForCheckpoint(asOf, db)?.Members.BinarySearch(signer, StringComparer.Ordinal) ?? -1) >= 0)
                    return true;
                // The last checkpoint final before the earliest carrying block: no block that counts the link reads below it.
                if (checkpoint.FinalAtHeight < earliestCarry) break;
            }
            return false;
        }

        private static string FinalitySeatKey(string key, FinalityVote a, FinalityVote b) =>
            $"{key}|{a.SourceEpoch}|{a.TargetEpoch}|{b.SourceEpoch}|{b.TargetEpoch}";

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
        /// <param name="stateRoot">The block's state root, set on the signer's account when a burn debits it, as every other
        /// account write of the block sets it.</param>
        public static ApplyOutcome OnTransactionApplied(Transaction tx, long height, LiteDatabase? db = null, string? stateRoot = null)
        {
            if (tx.TransactionType != TransactionType.VALIDATOR_EVIDENCE || !Active(height)) return ApplyOutcome.NotEvidence;
            // What is recorded is what the check read: the same signer, kind, message height and offence, never a second
            // reading of the data (a record's fields are matched without regard to case there, and would be here only by luck).
            (string? Refusal, Finding? Finding) judged, asParent = default;
            try
            {
                // The table as this block has left it so far, its own earlier evidence included.
                judged = CheckAgainst(tx, height, db, sameBlock: true);
                // The table as the block's parent left it: every row but those this block recorded.
                if (judged.Finding == null) asParent = CheckAgainst(tx, height, db, sameBlock: false);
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
                // The burn (from the burn height of the offence's kind): min(balance, the stake the bond holds here), nothing
                // credited, and the bond slashed for good. A bond that no longer holds its stake is ejected with nothing burned.
                // From the cap height an offence past the window's ejection cap, or while burning is paused, is held instead:
                // recorded, burning nothing and ejecting nobody, and burning pauses from it (SlashingEvidence.Cap).
                var burns = Burns(finding.Kind, finding.MessageHeight);
                var holdReason = burns ? HoldReason(height, d) : null;
                if (holdReason != null) burns = false;
                var account = burns ? StateData.GetSpecificAccountStateTrei(finding.Signer) : null;
                var burned = burns ? Math.Min(Math.Max(0M, account?.Balance ?? 0M), ValidatorBond.StakeHeldAt(finding.Signer, height, d)) : 0M;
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
                    Burned = burned,
                    DebitPending = burned > 0M,
                    BalanceBeforeDebit = burned > 0M ? account!.Balance : 0M,
                    Held = holdReason != null ? true : null,
                    LastModifiedHeight = StateWriteContext.WriteHeight,
                };
                // Every write the evidence makes in this table, in order, landed together or not at all: the row, for a burn
                // the bond's slash, and the row's slashing digest entry (its burned amount, 0 for a row that burned nothing;
                // SlashDigest). The balance is in another database: it is debited after them, and a debit that fails takes
                // them off again. The row is written marked as owing its debit, with the balance the debit is taken from, and
                // the mark comes off once the debit has landed: a node that stops between any two of these writes holds a marked
                // row, and judges no block until the debit is completed once (or found landed) from those two numbers and then its
                // state is restored or rebuilt (CompletePendingBurns). A replay of the block finds the row and never debits twice.
                ValidatorBond.SlashMarkPrior priorBondStamp = default;
                var writes = new List<Action>
                {
                    () =>
                    {
                        Rows(d).Insert(row);
                        if (Row(row.Key, d) == null) throw new NodeStateFaultException($"the row of offence {row.Key} was not written");
                    },
                };
                if (burns) writes.Add(() => priorBondStamp = ValidatorBond.MarkSlashed(finding.Signer, height, d));
                writes.Add(() => SlashDigest.Append(d, row.Kind, row.Address, height, row.Burned, row.Key));
                // A held row's hold is an entry of its own, after the row's (amount 0): the pause is part of what the digest covers.
                if (holdReason != null) writes.Add(() => SlashDigest.Append(d, SlashDigest.HeldKind, row.Address, height, 0M, SlashResumes.HeldSourceOf(row.Key)));
                WriteTogether(d, writes);
                if (burned > 0M)
                {
                    StopAfterRowForTests?.Invoke();
                    Debit(account!, burned, tx, height, row, burns, priorBondStamp, d, stateRoot);
                    StopAfterDebitForTests?.Invoke();
                    MarkDebited(row.Key, d);
                }
                if (burns)
                    LogUtility.Log($"Evidence {tx.Hash} in block {height} burned {burned} VFX from {finding.Signer} and ejected it ({finding.Key}).", "SlashingEvidence.OnTransactionApplied()");
                else if (holdReason != null)
                    LogUtility.Log($"Evidence {tx.Hash} in block {height} is held: recorded, nothing burned and nobody ejected ({finding.Key}), because {holdReason}. Burning resumes only at a pinned resume.", "SlashingEvidence.OnTransactionApplied()");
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

        /// <summary>Test seam: answers the burn's balance write in place of the store.</summary>
        internal static Func<AccountStateTrei, bool>? BurnDebitForTests;

        /// <summary>Test seams: a node that stops after the burn's row and slash are written, or after its debit, before the next write.</summary>
        internal static Action? StopAfterRowForTests, StopAfterDebitForTests;

        /// <summary>
        /// The burn's debit of <paramref name="burned"/> from the signer's balance, after the row, the slash and the digest entry
        /// are written. A debit that fails takes the three off again, in one write, and faults this node either way.
        /// </summary>
        private static void Debit(AccountStateTrei account, decimal burned, Transaction tx, long height, ValidatorEvidenceRow row, bool slashed, ValidatorBond.SlashMarkPrior priorBondStamp, LiteDatabase d, string? stateRoot)
        {
            try
            {
                account.Balance -= burned;
                if (stateRoot != null) account.StateRoot = stateRoot;
                var written = BurnDebitForTests?.Invoke(account) ?? StateData.GetAccountStateTrei().UpdateSafe(account);
                if (!written) throw new NodeStateFaultException($"the balance of {row.Address} was not written");
            }
            catch (Exception debit)
            {
                try
                {
                    WriteTogether(d, new Action[]
                    {
                        () => { if (!Rows(d).Delete(row.Key)) throw new NodeStateFaultException($"the row of offence {row.Key} was not taken off"); },
                        () => { if (slashed) ValidatorBond.UnmarkSlashed(row.Address, height, priorBondStamp, d); },
                        () => SlashDigest.Remove(d, row.Key, height),
                    });
                }
                catch (Exception undo)
                {
                    throw new NodeStateFaultException($"evidence {tx.Hash} in block {height}: the burn's debit failed ({debit.Message}) and its row and slash could not be taken off ({undo.Message})", debit);
                }
                throw Fault(tx, height, "burned nothing: its debit failed", debit);
            }
        }

        /// <summary>The burn's debit of <paramref name="key"/> has landed: its row's mark comes off. Throws when it cannot.</summary>
        private static void MarkDebited(string key, LiteDatabase d)
        {
            var row = Rows(d).FindById(key) ?? throw new NodeStateFaultException($"the row of offence {key} is gone before its debit was marked");
            row.DebitPending = false;
            row.LastModifiedHeight = StateWriteContext.WriteHeight;
            if (!Rows(d).Update(row) || Rows(d).FindById(key)?.DebitPending != false)
                throw new NodeStateFaultException($"the debit of offence {key} landed and was not marked on its row");
        }

        /// <summary>
        /// Whether a burn's row still owes its debit (<see cref="ValidatorEvidenceRow.DebitPending"/>), or a correction its
        /// credit (<see cref="ValidatorEvidenceRow.CreditPending"/>).
        /// </summary>
        public static bool AnyDebitPending(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            return d != null && (Rows(d).Exists(x => x.DebitPending) || Rows(d).Exists(x => x.CreditPending));
        }

        /// <summary>
        /// Called only when no block is being applied (at startup, and before each block is judged): a burn whose row is still
        /// marked as owing its debit was cut off by a stop between its writes. The signer's balance says which: still the
        /// balance the burn read, the debit never landed and is made now, once; that less the amount burned, it landed and
        /// only the mark is taken off. Either way the rest of that block's writes may be missing, so the state is flagged as
        /// cut off in a burn (StateTreiStatus.BurnCutOff), before the debit or the mark, and the node judges and commits no
        /// block until a snapshot restore or a rebuild repairs it (<see cref="HoldsBlocks"/>). A flag that cannot be written
        /// leaves the row marked, to be looked at again. Any other balance proves neither: the row stays marked, the state is
        /// flagged, and the node judges no block until a snapshot restore or a rebuild replaces the state. Returns how many
        /// burns are still owed.
        /// </summary>
        public static int CompletePendingBurns(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return 0;
            var pending = Rows(d).Find(x => x.DebitPending).OrderBy(r => r.RecordedAtHeight).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
            var owed = 0;
            foreach (var row in pending)
            {
                try
                {
                    var account = StateData.GetSpecificAccountStateTrei(row.Address);
                    bool debitNow;
                    string done;
                    if (account != null && account.Balance == row.BalanceBeforeDebit)
                        (debitNow, done) = (true, $"its debit of {row.Burned} VFX had not landed and is made now");
                    else if (account != null && account.Balance == row.BalanceBeforeDebit - row.Burned)
                        (debitNow, done) = (false, "its debit had landed");
                    else
                    {
                        owed++;
                        StateTreiStatusService.SetBurnCutOff(
                            $"The burn of offence {row.Key} in block {BurnHeightOf(row)} was cut off before its debit was known to land, and the balance of {row.Address} " +
                            $"({account?.Balance.ToString() ?? "no account"}) is neither {row.BalanceBeforeDebit} nor {row.BalanceBeforeDebit - row.Burned}: no block is judged until a snapshot restore or a rebuild ('rebuildstate').");
                        continue;
                    }
                    // The hold is written before the debit and the mark: a stop from here on leaves the row still marked (looked
                    // at again) or the state flagged, never neither. Not written, the row stays marked and blocks stay held.
                    if (!StateTreiStatusService.SetBurnCutOff($"Block {BurnHeightOf(row)} was cut off in the burn of offence {row.Key} ({done}); the rest of that block's writes may be missing: no block is judged until a snapshot restore or a rebuild ('rebuildstate')."))
                    {
                        owed++;
                        continue;
                    }
                    if (debitNow)
                    {
                        account!.Balance -= row.Burned;
                        if (BlockchainData.GetBlockByHeight(BurnHeightOf(row))?.GetStateRoot() is { } root) account.StateRoot = root;
                        var written = BurnDebitForTests?.Invoke(account) ?? StateData.GetAccountStateTrei().UpdateSafe(account);
                        if (!written) throw new NodeStateFaultException($"the balance of {row.Address} was not written");
                    }
                    MarkDebited(row.Key, d);
                }
                catch (Exception ex)
                {
                    owed++;
                    StateTreiStatusService.SetBurnCutOff($"The burn of offence {row.Key} in block {BurnHeightOf(row)} owes its debit and could not be completed ({ex.Message}): no block is judged until a snapshot restore or a rebuild ('rebuildstate').");
                    continue;
                }
            }
            return owed + CompletePendingCredits(d);
        }

        /// <summary>
        /// Whether this node may judge no block: a burn still owes its debit (or a correction its credit) after
        /// <see cref="CompletePendingBurns"/>, or a burn or correction a stop cut off was completed (or found landed) and the
        /// rest of its block's writes may be missing, until a snapshot restore or a rebuild repairs the state
        /// (StateTreiStatusService.HeldForBurnRepair). Called under the block lock only,
        /// where no block is being applied (a row is marked while its own block applies).
        /// </summary>
        public static bool HoldsBlocks(LiteDatabase? db = null) =>
            (AnyDebitPending(db) && CompletePendingBurns(db) > 0) || StateTreiStatusService.HeldForBurnRepair();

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
        /// would need its earlier image, which is not kept. A burn above it is not undone in place either: its slash is on the
        /// bond row and its debit on the balance, which a snapshot restore (or a rebuild) brings back with the row, its amount
        /// credited and the slash cleared. The slashing digest's entries above it follow the same rule (SlashDigest.WhyNotUndoableAbove).
        /// </summary>
        public static string? WhyNotUndoableAbove(long vfxHeight, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return null;
            var above = Rows(d).Find(x => x.LastModifiedHeight > vfxHeight).ToList();
            var changed = above.FirstOrDefault(r => r.RecordedAtHeight <= vfxHeight);
            if (changed != null) return $"The evidence row {changed.Key}, recorded at block {changed.RecordedAtHeight}, was changed above block {vfxHeight}.";
            var burned = above.FirstOrDefault(r => r.Burned != 0M);
            if (burned != null) return $"The evidence {burned.Key}, recorded at block {burned.RecordedAtHeight}, burned {burned.Burned} VFX above block {vfxHeight}.";
            var slashed = ValidatorBond.AllRows(d).FirstOrDefault(r => r.SlashedAtHeight > vfxHeight);
            if (slashed != null) return $"The bond of {slashed.Address} was slashed at block {slashed.SlashedAtHeight}, above block {vfxHeight}.";
            var corrected = ValidatorBond.AllRows(d).FirstOrDefault(r => r.SlashCorrectedAtHeight > vfxHeight);
            if (corrected != null) return $"The slash of {corrected.Address} was corrected at block {corrected.SlashCorrectedAtHeight}, above block {vfxHeight}.";
            return SlashDigest.WhyNotUndoableAbove(vfxHeight, d);
        }

        /// <summary>What a rollback's undo removed (<see cref="UndoAbove"/>): the evidence rows and the slashing digest entries above its target.</summary>
        public sealed class Removed
        {
            public List<ValidatorEvidenceRow> Rows { get; } = new();
            public List<SlashDigestEntry> DigestEntries { get; } = new();
            public int Count => Rows.Count + DigestEntries.Count;

            /// <summary>Everything held, handed over once: this copy is empty afterwards.</summary>
            public Removed Take()
            {
                var taken = new Removed();
                taken.Rows.AddRange(Rows);
                taken.DigestEntries.AddRange(DigestEntries);
                Rows.Clear();
                DigestEntries.Clear();
                return taken;
            }
        }

        /// <summary>
        /// Rollback: removes the evidence rows written above <paramref name="vfxHeight"/> and the slashing digest entries applied
        /// above it, and records them, with the target and the rollback's <paramref name="tip"/> (the stored tip when null), in
        /// the <see cref="EvidenceRollbackPending"/> row, all in one write; returns them as they were, for <see cref="PutBack"/>
        /// when the rollback does not complete. With nothing to remove nothing is written. Only for what
        /// <see cref="WhyNotUndoableAbove"/> passes.
        /// </summary>
        public static Removed UndoAbove(long vfxHeight, LiteDatabase? db = null, Block? tip = null, IReadOnlyList<Block>? removing = null)
        {
            var removed = new Removed();
            var d = db ?? Db;
            if (d == null) return removed;
            if (WhyNotUndoableAbove(vfxHeight, d) is { } why) throw new InvalidOperationException(why);
            var rows = Rows(d).Find(x => x.LastModifiedHeight > vfxHeight).ToList();
            var entries = SlashDigest.Above(vfxHeight, d);
            if (rows.Count == 0 && entries.Count == 0) return removed;
            tip ??= Globals.LastBlock;
            var pending = new EvidenceRollbackPending { TargetHeight = vfxHeight, TipHeight = tip?.Height ?? vfxHeight, TipHash = tip?.Hash ?? "", Rows = rows.ToList(), DigestEntries = entries.ToList() };
            foreach (var b in removing ?? (tip != null ? new[] { tip } : Array.Empty<Block>()))
                if (b != null && b.Height > vfxHeight) pending.BlockHashes[b.Height] = b.Hash;
            var writes = rows.Select(r => (Action)(() =>
            {
                if (!Rows(d).Delete(r.Key)) throw new InvalidOperationException($"the evidence row {r.Key} was not removed");
            })).Concat(SlashDigest.Removals(d, entries)).ToList();
            writes.Add(() => RollbackPendingRows(d).Upsert(pending));
            WriteTogether(d, writes);
            removed.Rows.AddRange(rows);
            removed.DigestEntries.AddRange(entries);
            return removed;
        }

        /// <summary>
        /// A rollback that removed <paramref name="removed"/> (<see cref="UndoAbove"/>) and then did not complete left the blocks
        /// that recorded them in place: the rows and the digest entries go back, field for field, and the
        /// <see cref="EvidenceRollbackPending"/> row is deleted, all in one write. Throws when they cannot.
        /// </summary>
        public static void PutBack(Removed removed, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null || removed.Count == 0) return;
            var writes = removed.Rows.Select(r => (Action)(() =>
            {
                Rows(d).Insert(r);
                if (Row(r.Key, d) == null) throw new NodeStateFaultException($"the evidence row {r.Key} was not put back");
            })).Concat(SlashDigest.PutBacks(d, removed.DigestEntries)).ToList();
            writes.Add(() => RollbackPendingRows(d).Delete(1));
            WriteTogether(d, writes);
        }

        /// <summary>The rows a fast rollback removed and whose blocks it has not yet removed (<see cref="EvidenceRollbackPending"/>), or null.</summary>
        public static EvidenceRollbackPending? RollbackPending(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            return d == null ? null : RollbackPendingRows(d).FindById(1);
        }

        /// <summary>The fast rollback completed, or its rows were put back or replaced by a restore: the pending row goes.</summary>
        public static void ClearRollbackPending(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d != null) RollbackPendingRows(d).Delete(1);
        }

        // ── The mempool (node-local: what a block may hold is judged by Check alone) ──────────────────────────────────

        /// <summary>
        /// The longest attestation evidence the mempool takes: two texts of at most <see cref="AttestationV2.MaxTextBytes"/>,
        /// two signatures (under 200 characters each), the signer and the keys come to under 2,700 characters, so anything
        /// near this is padding carried for free. Election evidence carries two records and keeps <see cref="MaxDataChars"/>.
        /// </summary>
        public const int MaxAttestationEvidenceChars = 4_096;

        private static readonly HashSet<string> EvidenceKeys = new(StringComparer.Ordinal) { "Kind", "Signer", "A", "B" };
        private static readonly HashSet<string> SignedTextKeys = new(StringComparer.Ordinal) { "Text", "Signature" };
        private static readonly HashSet<string> SignedRecordKeys = new(StringComparer.Ordinal) { "Record", "Signature" };
        private static readonly HashSet<string> RecordKeys = new(typeof(CasterMembershipRecord).GetProperties().Select(p => p.Name), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// What an evidence transaction names, read from its structure alone (no signature, no chain read): the offence, and
        /// <c>SeatKey</c>, the offence with every field the check's read of the membership chain or the election's epoch
        /// depends on (<see cref="AdmissionRefusal"/>).
        /// </summary>
        public sealed record Pending(string Key, string Signer, string Kind, long MessageHeight, string SeatKey);

        private static string AttestationSeatKey(string key, string committeeA, string committeeB) => $"{key}|{committeeA}|{committeeB}";

        private static string ElectionSeatKey(string key, CasterMembershipRecord a, CasterMembershipRecord b) =>
            $"{key}|{a.ChangeType}|{a.EffectiveFromHeight}|{ConsensusMessageFormatter.NormalizeHash(a.EpochHash)}|{b.ChangeType}|{b.EffectiveFromHeight}|{ConsensusMessageFormatter.NormalizeHash(b.EpochHash)}";

        // ── Seat refusals remembered at admission (node-local) ──────────────────────────────────────

        /// <summary>
        /// How long a refusal from the membership chain or the election's epoch is remembered at admission: two minutes, a
        /// dozen blocks. Its answer changes only with the chain (a block that seats a committee, a reorg), so evidence that
        /// names the same seat inputs again within it is refused before its signatures and the chain read; a sender that
        /// was refused because this node was behind sends it again later, as the watcher does after its interval.
        /// </summary>
        public static readonly TimeSpan SeatRefusalTtl = TimeSpan.FromMinutes(2);
        /// <summary>Seat refusals remembered at once; past it, expired ones go and nothing new is kept until one does.</summary>
        public const int MaxSeatRefusals = 4_096;
        private static readonly Dictionary<string, (string Refusal, DateTime UntilUtc)> SeatRefusals = new(StringComparer.Ordinal);

        private static void RememberSeatRefusal(string seatKey, string refusal)
        {
            var now = DateTime.UtcNow;
            lock (SeatRefusals)
            {
                if (SeatRefusals.Count >= MaxSeatRefusals)
                    foreach (var gone in SeatRefusals.Where(kv => kv.Value.UntilUtc <= now).Select(kv => kv.Key).ToList())
                        SeatRefusals.Remove(gone);
                if (SeatRefusals.Count < MaxSeatRefusals || SeatRefusals.ContainsKey(seatKey))
                    SeatRefusals[seatKey] = (refusal, now + SeatRefusalTtl);
            }
        }

        private static string? RememberedSeatRefusal(string seatKey)
        {
            lock (SeatRefusals)
            {
                if (!SeatRefusals.TryGetValue(seatKey, out var held)) return null;
                if (held.UntilUtc > DateTime.UtcNow) return held.Refusal;
                SeatRefusals.Remove(seatKey);
                return null;
            }
        }

        /// <summary>Test seam: forgets the seat refusals remembered at admission.</summary>
        internal static void ForgetSeatRefusalsForTests() { lock (SeatRefusals) SeatRefusals.Clear(); }

        /// <summary>
        /// The offence <paramref name="tx"/> names, as <see cref="Check"/> keys it, and the older message's height; null when it
        /// is not evidence or cannot be read. Keys of one offence spelled in another case are one offence here.
        /// </summary>
        public static Pending? PendingOf(Transaction tx)
        {
            if (tx?.TransactionType != TransactionType.VALIDATOR_EVIDENCE || string.IsNullOrEmpty(tx.Data) || tx.Data.Length > MaxDataChars) return null;
            JObject data;
            try { data = ConsensusData.ParseObjectNoDates(tx.Data, (Globals.LastBlock?.Height ?? 0) + 1); }
            catch { return null; }
            var signer = data["Signer"]?.Type == JTokenType.String ? data["Signer"]!.Value<string>() : null;
            var kind = data["Kind"]?.Type == JTokenType.String ? data["Kind"]!.Value<string>() : null;
            if (string.IsNullOrEmpty(signer)) return null;
            if (kind == AttestationKind)
            {
                var (a, b) = (SignedText(data["A"]), SignedText(data["B"]));
                if (a == null || b == null || !AttestationV2.TryParse(a.Value.Text, out var ta) || !AttestationV2.TryParse(b.Value.Text, out var tb)) return null;
                var key = OffenceKey(signer!, AttestationKind, ta!.Height);
                return new Pending(key, signer!, kind, ta.Height, AttestationSeatKey(key, ta.Committee, tb!.Committee));
            }
            if (kind == ElectionKind)
            {
                var (a, b) = (ElectionRecord(data["A"]), ElectionRecord(data["B"]));
                if (a == null || b == null) return null;
                var key = OffenceKey(signer!, ElectionKind, a.Value.Record.EpochHash, a.Value.Record.Rung);
                return new Pending(key, signer!, kind, Math.Min(a.Value.Record.EffectiveFromHeight, b.Value.Record.EffectiveFromHeight),
                    ElectionSeatKey(key, a.Value.Record, b.Value.Record));
            }
            if (IsFinalityKind(kind))
            {
                var (a, b) = (SignedText(data["A"]), SignedText(data["B"]));
                if (a == null || b == null || !FinalityVote.TryParse(a.Value.Text, out var va, out _) || !FinalityVote.TryParse(b.Value.Text, out var vb, out _)) return null;
                // As for the other kinds, the offence the pair names, before the check says whether it is one: two votes of
                // the signer for one target epoch name a double, two whose links nest a surround.
                if (va!.Voter != signer || vb!.Voter != signer) return null;
                var key = kind == FinalityDoubleKind
                    ? (va.TargetEpoch == vb.TargetEpoch ? OffenceKey(signer!, FinalityDoubleKind, va.TargetEpoch) : null)
                    : FinalityOffenceKey(signer!, kind, va, vb);
                if (key == null) return null;
                // The lower target's checkpoint height, for an epoch whose height a long holds.
                var lower = Math.Min(va.TargetEpoch, vb.TargetEpoch);
                if (Globals.FinalityEpochBlocks <= 0 || lower > long.MaxValue / Globals.FinalityEpochBlocks) return null;
                return new Pending(key, signer!, kind!, FinalityVote.HeightOf(lower), FinalitySeatKey(key, va, vb));
            }
            return null;
        }

        /// <summary>
        /// Why the mempool refuses evidence for a block at <paramref name="height"/> before any signature is checked, or null,
        /// with whether the refusal holds for good. In order of cost: the size (an attestation's or a finality pair's at most
        /// <see cref="MaxAttestationEvidenceChars"/>), the form (only the fields the check reads, written compactly, so
        /// nothing rides along for free), the kind, the window, then one row read each for the signer's bond and the offence's
        /// record; then a refusal from the membership chain, the election's epoch or a finality link's voters remembered for these seat inputs
        /// (<see cref="SeatRefusalTtl"/>), and evidence of the offence already waiting in the pool (one per offence: every
        /// valid evidence of it records the same row). The full <see cref="Check"/> follows once the sender's signature
        /// holds. Admission only: a block is judged by <see cref="Check"/> as before.
        /// </summary>
        public static (string? Refusal, bool ForGood) AdmissionRefusal(Transaction tx, long height)
        {
            if (tx.TransactionType != TransactionType.VALIDATOR_EVIDENCE || !Active(height)) return (null, false);
            if (string.IsNullOrEmpty(tx.Data) || tx.Data.Length > MaxDataChars) return ($"An evidence transaction's data is 1 to {MaxDataChars} characters.", true);
            JObject data;
            try { data = ConsensusData.ParseObjectNoDates(tx.Data, height); }
            catch { return ("The evidence cannot be read.", true); }
            var kind = data["Kind"]?.Type == JTokenType.String ? data["Kind"]!.Value<string>() : null;
            // Below the finality vote height a finality kind is refused as before, but not for good: a node a block ahead takes it.
            if (IsFinalityKind(kind) && !FinalityActive(height)) return (FinalityGateRefusal, false);
            if (kind == AttestationKind && tx.Data.Length > MaxAttestationEvidenceChars)
                return ($"Attestation evidence is at most {MaxAttestationEvidenceChars} characters in the mempool.", true);
            // Two vote texts of at most 512 characters and two signatures: well inside the attestation bound.
            if (IsFinalityKind(kind) && tx.Data.Length > MaxAttestationEvidenceChars)
                return ($"Finality evidence is at most {MaxAttestationEvidenceChars} characters in the mempool.", true);
            if (FormRefusal(data, kind, height) is { } form) return (form, true);
            if (tx.Data.Length > data.ToString(Formatting.None).Length) return ("Evidence is sent written compactly, with nothing between its fields.", true);
            if (PendingOf(tx) is not { } pending) return ("The evidence names no offence that can be read.", true);
            if (pending.MessageHeight > height || pending.MessageHeight < height - WindowBlocks)
                return ($"The evidence's message (height {pending.MessageHeight}) is outside the {WindowBlocks} blocks below {height}.", false);
            if (ValidatorBond.Row(pending.Signer) == null) return ($"{pending.Signer} holds no validator bond.", false);
            if (Row(pending.Key) != null) return ($"Evidence of this offence by {pending.Signer} is already recorded.", false);
            if (RememberedSeatRefusal(pending.SeatKey) is { } seat) return (seat, false);
            if (MempoolEvictionUtility.EvidencePendingRefusal(tx) is { } waiting) return (waiting, false);
            return (null, false);
        }

        /// <summary>Why the evidence carries a field the check does not read, or null.</summary>
        private static string? FormRefusal(JObject data, string? kind, long height)
        {
            const string extra = "Evidence carries only the fields its check reads.";
            if (kind != AttestationKind && kind != ElectionKind && !(IsFinalityKind(kind) && FinalityActive(height))) return KindRefusal(height);
            if (data.Properties().Any(p => !EvidenceKeys.Contains(p.Name))) return extra;
            foreach (var side in new[] { data["A"], data["B"] })
            {
                if (side is not JObject o) return "The evidence needs two messages.";
                if (o.Properties().Any(p => !(kind == ElectionKind ? SignedRecordKeys : SignedTextKeys).Contains(p.Name))) return extra;
                if (kind != ElectionKind) continue;
                if (o["Record"] is not JObject record || record.Properties().Any(p => !RecordKeys.Contains(p.Name))) return extra;
                if (RecordFormRefusal(record) is { } recordForm) return recordForm;
            }
            return null;
        }

        /// <summary>
        /// The longest a record's text field may be in evidence the mempool takes. A hash (the record's, its predecessor's,
        /// the epoch's block) is 64 hex characters; an address is about 34 and never past 64; a caster's IP is at most 45 (the
        /// longest written IPv6 address, an IPv4 tail included); its key at most 130 (an uncompressed secp256k1 key in hex);
        /// a change type is a short name. None of the IP, the key or the record hash is in the V2 election text the signature
        /// covers, so without a bound each would be room carried for free.
        /// </summary>
        private static readonly Dictionary<string, int> RecordStringBounds = new(StringComparer.OrdinalIgnoreCase)
        {
            [nameof(CasterMembershipRecord.PrevRecordHash)] = 64, [nameof(CasterMembershipRecord.RecordHash)] = 64,
            [nameof(CasterMembershipRecord.EpochHash)] = 64, [nameof(CasterMembershipRecord.ChangedAddress)] = 64,
            [nameof(CasterMembershipRecord.ChangeType)] = 32,
        };
        private static readonly Dictionary<string, int> CasterStringBounds = new(StringComparer.OrdinalIgnoreCase)
        {
            [nameof(CasterInfo.Address)] = 64, [nameof(CasterInfo.PeerIP)] = 45, [nameof(CasterInfo.PublicKey)] = 130,
        };
        private const int MaxReplacedAddressChars = 64;

        /// <summary>
        /// Why a record in election evidence carries more than the check reads, or null: no signatures (the evidence carries
        /// the one signature it names beside the record), each text field within <see cref="RecordStringBounds"/>, each caster
        /// an object with fields within <see cref="CasterStringBounds"/>, and the replaced members addresses. The replaced
        /// members are in the text the signature covers, and a rung may replace as many as its election leaves candidates
        /// for (VreeElection.ReplacedRefusal), so their count is bounded here only as a block bounds it, by
        /// <see cref="MaxDataChars"/>: evidence a block takes is not refused for good here. Numbers are as the record has them.
        /// </summary>
        private static string? RecordFormRefusal(JObject record)
        {
            const string extra = "Evidence carries only the fields its check reads.";
            static bool Within(JToken? v, int bound) => v == null || v.Type == JTokenType.Null || (v.Type == JTokenType.String && v.Value<string>()!.Length <= bound);
            foreach (var p in record.Properties())
            {
                if (p.Name.Equals(nameof(CasterMembershipRecord.Signatures), StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Value.Type != JTokenType.Null && (p.Value is not JArray signatures || signatures.Count != 0))
                        return "A record in evidence carries no signatures: the evidence names the one it shows.";
                }
                else if (p.Name.Equals(nameof(CasterMembershipRecord.Casters), StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Value is not JArray casters) return extra;
                    foreach (var c in casters)
                        if (c is not JObject co || co.Properties().Any(f => !CasterStringBounds.TryGetValue(f.Name, out var bound) || !Within(f.Value, bound)))
                            return extra;
                }
                else if (p.Name.Equals(nameof(CasterMembershipRecord.Replaced), StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Value.Type != JTokenType.Null && (p.Value is not JArray replaced
                        || replaced.Any(r => r.Type != JTokenType.String || !Within(r, MaxReplacedAddressChars))))
                        return extra;
                }
                else if (RecordStringBounds.TryGetValue(p.Name, out var bound) ? !Within(p.Value, bound) : p.Value is JContainer)
                    return extra;
            }
            return null;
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

        /// <summary>
        /// The check of <paramref name="evidence"/> (the Kind, the Signer and the two messages) as a block at
        /// <paramref name="height"/> would judge it from any sender, against the table as the block's parent left it.
        /// Node-local: the watcher asks it before it keeps a pair, so it keeps only what a block would take.
        /// </summary>
        internal static (string? Refusal, Finding? Finding, bool ForGood) JudgeEvidence(JObject evidence, long height)
        {
            var tx = new Transaction
            {
                FromAddress = "-", ToAddress = "-", Amount = 0M.ToNormalizeDecimal(), Fee = 0M.ToNormalizeDecimal(),
                TransactionType = TransactionType.VALIDATOR_EVIDENCE, Data = evidence.ToString(Formatting.None),
            };
            return Judge(tx, height);
        }
    }
}
