using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>A validator's bond as chain state holds it. The id is the validator's address.</summary>
    public sealed class ValidatorBondRow
    {
        [BsonId] public string Address { get; set; } = "";
        /// <summary>The block whose registration or heartbeat started this bond.</summary>
        public long BondedAtHeight { get; set; }
        /// <summary>The block that mined its exit; 0 while it has not exited.</summary>
        public long ExitHeight { get; set; }
        /// <summary>
        /// The first block at which the address was seen bonded and holding the validator balance (0 until then).
        /// From that block on the balance cannot fall below it while the bond lasts, so this is how long the stake
        /// has really been locked: what the minimum age for a key ceremony counts from.
        /// </summary>
        public long FundedSinceHeight { get; set; }
        /// <summary>
        /// Set when the bonds start, for a validator that was already active at Globals.ValidatorBondGrandfatherHeight
        /// (a height fixed in the release, before anybody could know of the bond): its stake counts as aged if it is
        /// there at the first look.
        /// </summary>
        public bool Grandfathered { get; set; }
        /// <summary>
        /// Set at the first look for a validator bonded by the start alone that did not hold its stake, and by a correction
        /// of its slash (<see cref="SlashCorrectedAtHeight"/>): the bond holds nothing of it. (A later registration or
        /// heartbeat, which needs the balance, starts a bond of its own.)
        /// </summary>
        public bool Released { get; set; }
        /// <summary>
        /// The funded spans this address held before the current one, closed by an exit: by a heartbeat that resumed the
        /// bond and started its age again, or by a registration after a full exit. An election is judged at the height
        /// of the stall or lapse it answers, on any tip above it (<see cref="ValidatorBond.AgedAt"/>): the stake that was
        /// aged there must still read as aged there once the row has moved on.
        /// </summary>
        public List<BondSpan> ClosedSpans { get; set; } = new();
        /// <summary>
        /// The block whose evidence burned this bond and ejected the address for good (from Globals.SlashBurnHeight); null
        /// while it has not. The bond then holds nothing (<see cref="ValidatorBond.Holds"/>), and the address does not
        /// register, send a heartbeat, sit on a committee, elect or take part in a vault's funds from the next block. Only a
        /// correction lifts it (<see cref="SlashCorrectedAtHeight"/>), and then only from its lift: the mark stays as history.
        /// </summary>
        public long? SlashedAtHeight { get; set; }
        /// <summary>
        /// The block whose correction (Globals.SlashCorrections) credited back this address's burn; null while none has. The
        /// slash stays on the row as history, read until <see cref="ValidatorBond.SlashLiftHeight"/>; the bond it ended stays
        /// ended (exited at its slash and released), so the address takes no seat or role back: it registers again and its new
        /// bond ages from the start. Carried to that new bond, with the slash; a later slash moves the pair to
        /// <see cref="CorrectedSlashes"/>.
        /// </summary>
        public long? SlashCorrectedAtHeight { get; set; }
        /// <summary>
        /// The earlier corrected slashes a later burn replaced on <see cref="SlashedAtHeight"/>, oldest first: each still reads
        /// as a slash from its block up to its lift, as it did when those blocks were judged. Null while there are none (the
        /// row's stored form is then unchanged).
        /// </summary>
        public List<CorrectedSlash>? CorrectedSlashes { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>A slash and the correction that lifted it, kept on the bond row once a later burn replaced the mark.</summary>
    public sealed class CorrectedSlash
    {
        public long SlashedAtHeight { get; set; }
        public long CorrectedAtHeight { get; set; }
    }

    /// <summary>
    /// A span of a bond an exit closed: from the block that started it, and from its first funded look (0 when it was never
    /// seen funded), to the exit.
    /// </summary>
    public sealed class BondSpan
    {
        public long FundedSinceHeight { get; set; }
        public long ExitHeight { get; set; }
        /// <summary>The block whose registration or heartbeat started the bond; 0 on a span closed by a build that did not note it.</summary>
        public long BondedAtHeight { get; set; }
    }

    /// <summary>
    /// The validator stake is bonded (owner decision, 13 October 2026). A registered validator's 5,000 VFX cannot be
    /// sent while it is registered, and stays locked for <see cref="ExitWaitBlocks"/> blocks after its exit is mined.
    ///
    /// Before this the balance was only looked at: when a validator registered or sent a heartbeat, when it produced
    /// a block, when a vault's key ceremony was judged and when an epoch's Bitcoin report signers were listed. For
    /// block production that is enough, since it is looked at every round. The vBTC roles are decided at one block
    /// and then last: a vault's key shares for good, a place among the report signers for up to two epochs. The stake
    /// was needed for that one block and could leave in the next.
    ///
    /// <list type="bullet">
    /// <item><b>Bond.</b> A mined registration or heartbeat bonds the sender. From then on no transaction of that
    /// address may take its balance below the validator amount: refused at admission, in a block, and for the
    /// address's transactions of one block taken together.</item>
    /// <item><b>Exit.</b> A mined exit starts the wait. The stake unlocks <see cref="ExitWaitBlocks"/> blocks later:
    /// two signer epochs, the longest a report signed under a set the validator was in is still accepted. From
    /// Globals.SlashBurnHeight a bond still locked there is held through the evidence window (<see cref="WaitAfter"/>), and
    /// its roles end at its exit height. Going quiet unlocks nothing; only the exit does. Below that height and the seats'
    /// height a registration or heartbeat during the wait resumes the bond; from either it is refused, and the address
    /// registers again once its stake unlocks.</item>
    /// <item><b>Age.</b> A validator counts for a key ceremony, and for an epoch's Bitcoin report signers, once its
    /// stake has been locked for <see cref="CeremonyAgeBlocks"/> blocks (two days), and only while it is still active
    /// (<see cref="CeremonyEligible"/>, <see cref="SignerEligible"/>).</item>
    /// <item><b>Validators already active when the rule starts</b> are bonded at that block. Of those, the ones that
    /// were validators already at Globals.ValidatorBondGrandfatherHeight (a height fixed in the release) and hold the
    /// balance in the block after count as aged: they were validators before there was a bond to age. One that
    /// registered between that height and the start waits its two days like any new validator (a registration made
    /// once the bond was public would otherwise have bought the age for nothing). One that does not hold the balance
    /// in the block after is treated as having exited at the start: nothing is locked that was not there.</item>
    /// <item><b>The bonds start one block before Bitcoin recording does</b> (Globals.ValidatorBondHeight), so the first
    /// report signer set is taken from stakes that are already locked.</item>
    /// </list>
    ///
    /// The rows live with the other chain-derived tables that are stamped by height, so a snapshot, a rollback and
    /// a replay treat them like any other state.
    /// </summary>
    public static class ValidatorBond
    {
        /// <summary>
        /// VFX blocks the stake stays locked after the exit is mined: two report-signer epochs (about four and a half hours).
        /// The wait of every bond freed by Globals.SlashBurnHeight; one still locked there waits <see cref="HoldBlocks"/>
        /// (<see cref="WaitAfter"/>).
        /// </summary>
        public const int ExitWaitBlocks = 1_200;

        /// <summary>
        /// The most closed spans a bond row keeps (<see cref="ValidatorBondRow.ClosedSpans"/>), from Globals.CsReportV3RulesHeight:
        /// each exit a heartbeat or registration resumes or follows adds one, and the row is one stored document. A registration
        /// or heartbeat that would close another is refused (<see cref="SpansFullRefusal"/>) and, applied anyway, changes nothing:
        /// the exit stands. Far above any operator's own exits and returns; far below the store's document size.
        /// </summary>
        public const int MaxClosedSpans = 1_024;
        /// <summary>Blocks the hold runs past the evidence window, for evidence carried at the window's end to be mined.</summary>
        public const int HoldMarginBlocks = 100;

        /// <summary>
        /// The design's K: where the seats are off, an exit mined at a height is recorded K blocks above it, and the address's
        /// roles end there (from Globals.SlashBurnHeight). It is 0, so one mined exit ends a caster's role at once, and three
        /// exits in one block of a five-member committee halt certification until an election. From that height the caster's
        /// own heartbeat or registration in the wait is refused (InExitWaitRefusal): it does not cancel the exit, and the
        /// address comes back only by registering once its stake unlocks. The value is Aaron's call, still open (B2 review S3). A K above 0 records an exit
        /// height above the mined one: every reader of ExitHeight (Holds, ExitAsOf, the wait refusals, the seats) must be
        /// checked for that before it changes. Where the seats are active the exit is their paced change point and K does not apply.
        /// </summary>
        public const long ExitRoleDelayBlocks = 0;

        /// <summary>
        /// The hold: from Globals.SlashBurnHeight a bond stays burnable for the evidence window after its exit
        /// (Globals.SigningRecordBlocks, SlashingEvidence.WindowBlocks) and <see cref="HoldMarginBlocks"/> more, and never less
        /// than <see cref="ExitWaitBlocks"/>: 14,500 on mainnet and testnet, 1,200 on Marigold's devnet (window 600).
        /// </summary>
        public static long HoldBlocks => Math.Max(ExitWaitBlocks, Globals.SigningRecordBlocks + HoldMarginBlocks);

        /// <summary>
        /// The wait of a bond whose exit was recorded at <paramref name="exitHeight"/>: <see cref="HoldBlocks"/> for one still
        /// locked at Globals.SlashBurnHeight under the old wait (its exit + <see cref="ExitWaitBlocks"/> above the gate, so a bond
        /// freed a block after the gate is held too), else <see cref="ExitWaitBlocks"/> as before: a bond freed by the gate
        /// stays free. A pure function of the row and the network's constants, so a replay agrees. Also the wait an exit mined
        /// at <paramref name="exitHeight"/> would get, for what the routes tell a sender.
        /// </summary>
        public static long WaitAfter(long exitHeight) => exitHeight + ExitWaitBlocks > Globals.SlashBurnHeight ? HoldBlocks : ExitWaitBlocks;

        /// <summary>The wait of an exit mined in the next block, as the routes word it to a validator that sends one.</summary>
        public static string WaitForAnExitNowWords => ExitWaitWords((Globals.LastBlock?.Height ?? 0) + 1);

        /// <summary>From Globals.KeyShareHoldHeight, the least an exited bond is held after its exit point, keys or none.</summary>
        public const long KeyShareMinHoldBlocks = 29_400;
        /// <summary>From Globals.KeyShareHoldHeight, the most: the bond is released here whatever keys still list it.</summary>
        public const long KeyShareMaxHoldBlocks = 204_000;

        /// <summary>
        /// Whether the key-share hold applies to a bond whose exit was recorded at <paramref name="exitHeight"/>: from
        /// Globals.KeyShareHoldHeight, to every bond still locked there under <see cref="WaitAfter"/>, so a bond freed by the
        /// gate stays free. Below the gate every read is as before. A pure function of the exit and the network's constants.
        /// </summary>
        public static bool KeyShareHoldApplies(long exitHeight) =>
            exitHeight > 0 && Globals.KeyShareHoldHeight != long.MaxValue && exitHeight + WaitAfter(exitHeight) > Globals.KeyShareHoldHeight;

        /// <summary>
        /// The least wait of an exit recorded at <paramref name="exitHeight"/>: <see cref="WaitAfter"/>, and under the key-share
        /// hold never less than <see cref="KeyShareMinHoldBlocks"/> (the longer of the two applies).
        /// </summary>
        public static long LeastWaitAfter(long exitHeight) =>
            KeyShareHoldApplies(exitHeight) ? Math.Max(WaitAfter(exitHeight), KeyShareMinHoldBlocks) : WaitAfter(exitHeight);

        /// <summary>The most wait of an exit recorded at <paramref name="exitHeight"/>: <see cref="KeyShareMaxHoldBlocks"/> under the key-share hold, else <see cref="WaitAfter"/>.</summary>
        public static long MostWaitAfter(long exitHeight) =>
            KeyShareHoldApplies(exitHeight) ? Math.Max(LeastWaitAfter(exitHeight), KeyShareMaxHoldBlocks) : WaitAfter(exitHeight);

        /// <summary>
        /// The first block at which a stake whose exit was recorded at <paramref name="exitHeight"/> is free, with whether that
        /// is the latest it can be rather than known (<paramref name="atTheLatest"/>: a key not retired still lists the address).
        /// Under the key-share hold: the first block from <see cref="LeastWaitAfter"/> on as of whose parent no vault's current
        /// key lists the address (BtcVaultKeys.FirstBlockNotListing), and never above <see cref="MostWaitAfter"/>. Below it the
        /// exit plus <see cref="WaitAfter"/>, as before.
        /// </summary>
        public static long UnlockAt(string address, long exitHeight, out bool atTheLatest, LiteDatabase? db = null)
        {
            atTheLatest = false;
            var least = exitHeight + LeastWaitAfter(exitHeight);
            if (!KeyShareHoldApplies(exitHeight)) return least;
            var most = exitHeight + MostWaitAfter(exitHeight);
            var free = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.FirstBlockNotListing(address, least, most, db);
            atTheLatest = free == long.MaxValue;
            return Math.Min(free, most);
        }

        /// <summary>
        /// Whether a stake whose exit was recorded at <paramref name="exitHeight"/> is still held for a block at
        /// <paramref name="height"/> (<see cref="UnlockAt"/>), reading the keys only inside the key-share hold's span.
        /// </summary>
        private static bool HeldAfterExit(string address, long exitHeight, long height, LiteDatabase? db)
        {
            var least = exitHeight + LeastWaitAfter(exitHeight);
            if (height < least) return true;
            if (!KeyShareHoldApplies(exitHeight) || height >= exitHeight + MostWaitAfter(exitHeight)) return false;
            // Held while every block from the least wait through this one had a current key listing the address.
            return VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.FirstBlockNotListing(address, least, height + 1, db) > height;
        }

        /// <summary>
        /// The longest any bond is held past its exit as of the block after <paramref name="tip"/>: <see cref="WaitAfter"/>, or
        /// from Globals.KeyShareHoldHeight the time since the oldest exit whose stake is still held there, if longer. For reads
        /// that must reach every address inside its hold (the Base list's contacts).
        /// </summary>
        public static long LongestWaitAt(long tip, LiteDatabase? db = null)
        {
            var wait = WaitAfter(tip);
            if (tip < Globals.KeyShareHoldHeight) return wait;
            foreach (var row in AllRows(db).Where(r => r.ExitHeight > 0 && !r.Released && tip + 1 - r.ExitHeight > wait))
                if (Holds(row, tip + 1, db)) wait = tip + 1 - row.ExitHeight;
            return wait;
        }

        /// <summary>The wait an exit recorded at <paramref name="exitHeight"/> gets, as the routes and refusals word it.</summary>
        public static string ExitWaitWords(long exitHeight) =>
            KeyShareHoldApplies(exitHeight)
                ? $"at least {LeastWaitAfter(exitHeight)} blocks (up to {MostWaitAfter(exitHeight)} while a vault's current key lists it among its holders)"
                : $"{WaitAfter(exitHeight)} blocks";

        /// <summary>The block an exited bond's stake unlocks at, as the routes and refusals word it, read on the state as it stands.</summary>
        public static string UnlockWords(ValidatorBondRow row, LiteDatabase? db = null)
        {
            var unlock = UnlockAt(row.Address, row.ExitHeight, out var atTheLatest, db);
            return atTheLatest
                ? $"block {unlock} at the latest (from block {row.ExitHeight + LeastWaitAfter(row.ExitHeight)}, once no vault's current key lists it among its holders)"
                : $"block {unlock}";
        }

        /// <summary>VFX blocks a stake must have been locked before its validator counts for a key ceremony or among the Bitcoin report signers: two days at twelve seconds a block.</summary>
        public const int CeremonyAgeBlocks = 14_400;
        /// <summary>How often bonds not yet seen funded are looked at again, in blocks.</summary>
        public const int FundedCheckBlocks = 100;

        public const string Collection = "validator_bonds";
        private const string SeededMarker = "#seeded";

        private static LiteDatabase Db => DbContext.DB_BtcAttest;
        private static ILiteCollection<ValidatorBondRow> Rows(LiteDatabase? db) => (db ?? Db).GetCollection<ValidatorBondRow>(Collection);

        public static void EnsureIndexes(LiteDatabase db)
        {
            var rows = db.GetCollection<ValidatorBondRow>(Collection);
            rows.EnsureIndex(x => x.FundedSinceHeight);
            rows.EnsureIndex(x => x.LastModifiedHeight);
        }

        /// <summary>Whether a row of this table was written by a block above <paramref name="vfxHeight"/> (the rollback guard).</summary>
        public static bool ChangedAbove(long vfxHeight, LiteDatabase? db = null) =>
            Rows(db).Exists(x => x.LastModifiedHeight > vfxHeight);

        public static bool Active(long height) => height >= Globals.ValidatorBondHeight;

        /// <summary>
        /// Whether a transaction mined at <paramref name="height"/> is judged under the bond's rules: from the block after
        /// the one that seeds the bonds. The rows are written while that block is applied, so its own transactions were
        /// judged against no bonds at all: an exit in it was refused ("no validator bond") and a registration with a
        /// send was held to the stake, which builds without the bond accept, splitting the network one block before
        /// the recording height (fourth review, round 6). That block's transactions are judged as before the bond.
        /// </summary>
        public static bool TransactionRulesActive(long height) => height > Globals.ValidatorBondHeight;

        private static decimal Stake => ValidatorService.ValidatorRequiredAmount();

        /// <summary>The bond of an address, or null when it has none. (The store's lookups ignore case; an address is matched exactly.)</summary>
        public static ValidatorBondRow? Row(string? address, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(address) || address == SeededMarker || (db == null && Db == null)) return null;
            var row = Rows(db).FindById(address);
            return row != null && string.Equals(row.Address, address, StringComparison.Ordinal) ? row : null;
        }

        /// <summary>Every bond row (the seeding marker left out), for read-only figures.</summary>
        /// <summary>
        /// The highest block any bond row was last written at, how many rows there are, and a count of the writes to them: it
        /// moves whenever a row is written, added, taken away or put back, and when the rows are replaced from outside this
        /// class (a snapshot slot copied back, the tables wiped, the databases' open writes rolled back; all move
        /// BtcAttestStore.ScriptsVersion). Rows replaced by others written at the same height move it too. For a node-local
        /// reader that keeps something worked out from every row.
        /// </summary>
        internal static (long Height, int Count, long Writes) WriteMark(LiteDatabase? db = null)
        {
            // Read before the rows: a write after this read moves the next mark.
            var writes = Interlocked.Read(ref _writes) + VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ScriptsVersion;
            if (db == null && Db == null) return (-1, 0, writes);
            try
            {
                var rows = Rows(db);
                var count = rows.Count();
                return (count == 0 ? -1 : rows.Max(x => x.LastModifiedHeight), count, writes);
            }
            catch { return (long.MinValue, -1, writes); }
        }

        private static long _writes;
        private static void NoteWritten() => Interlocked.Increment(ref _writes);

        public static IEnumerable<ValidatorBondRow> AllRows(LiteDatabase? db = null) =>
            (db == null && Db == null) ? Enumerable.Empty<ValidatorBondRow>() : Rows(db).FindAll().Where(r => r.Address != SeededMarker);

        private static void Save(ValidatorBondRow row, LiteDatabase? db)
        {
            row.LastModifiedHeight = StateWriteContext.StampHeight;
            Rows(db).Upsert(row);
            NoteWritten();
        }

        /// <summary>
        /// The first block at which an exited validator's stake is free again (<see cref="UnlockAt"/>); 0 while it has not
        /// exited. Under the key-share hold, while a key not retired lists the address, the latest it can be.
        /// </summary>
        public static long UnlockHeight(ValidatorBondRow row, LiteDatabase? db = null) => row.ExitHeight == 0 ? 0 : UnlockAt(row.Address, row.ExitHeight, out _, db);

        /// <summary>
        /// Whether the bond holds the stake for a transaction mined at <paramref name="height"/>. A bond slashed by a block
        /// below the height holds nothing: its stake was burned. An exited bond holds it through its wait, and from
        /// Globals.KeyShareHoldHeight while a vault's current key lists the address (<see cref="UnlockAt"/>), read as of the
        /// block's parent. Past whichever of those holds applies it still holds while it is frozen by a held offence
        /// (<see cref="FrozenByHeldOffence"/>): the stake waits for the release that resumes burning.
        /// </summary>
        public static bool Holds(ValidatorBondRow? row, long height, LiteDatabase? db = null) =>
            row != null && !row.Released && !SlashedBefore(row, height)
            && (row.ExitHeight == 0 || HeldAfterExit(row.Address, row.ExitHeight, height, db) || SlashingEvidence.HeldFreezes(row, height, db));

        /// <summary>
        /// Whether the bond is past its exit's hold (the wait, or the key-share hold where it applies) for a transaction mined
        /// at <paramref name="height"/> and still holds the stake only because a held offence freezes it
        /// (SlashingEvidence.HeldFreezes): its stake stays locked, and burnable, until a resume burns it or frees it.
        /// </summary>
        public static bool FrozenByHeldOffence(ValidatorBondRow? row, long height, LiteDatabase? db = null) =>
            row != null && row.ExitHeight != 0 && !HeldAfterExit(row.Address, row.ExitHeight, height, db) && Holds(row, height, db);

        // ── Ejection ────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Whether evidence mined at <paramref name="height"/> burns and ejects, and ejections are read there.</summary>
        public static bool BurnActive(long height) => height >= Globals.SlashBurnHeight;

        /// <summary>
        /// Whether the bond was slashed by a block below <paramref name="height"/>: as of the parent of a block at that height.
        /// A corrected slash reads as one up to its lift (<see cref="SlashLiftHeight"/>) and no more from there.
        /// </summary>
        public static bool SlashedBefore(ValidatorBondRow? row, long height) =>
            row != null && (SlashReads(row.SlashedAtHeight, row.SlashCorrectedAtHeight, height)
                || row.CorrectedSlashes?.Any(p => SlashReads(p.SlashedAtHeight, p.CorrectedAtHeight, height)) == true);

        /// <summary>
        /// Whether the bond was slashed as of the parent of a block at <paramref name="height"/>, or by that block itself so far
        /// (its earlier evidence, as the block being applied has left the row): the read of a block's own apply. Unlike
        /// <see cref="SlashedBefore"/> at the next height, the last block a corrected slash reads in stays slashed.
        /// </summary>
        public static bool SlashedAsOfThisBlock(ValidatorBondRow? row, long height) =>
            SlashedBefore(row, height) || row?.SlashedAtHeight == height;

        /// <summary>Whether a slash at <paramref name="slashedAt"/>, lifted by a correction at <paramref name="correctedAt"/> (or not), reads for a block at <paramref name="height"/>.</summary>
        private static bool SlashReads(long? slashedAt, long? correctedAt, long height) =>
            slashedAt is long s && s < height && !(correctedAt is long c && height >= LiftOf(s, c));

        /// <summary>
        /// The first block for which a corrected slash no longer reads (long.MaxValue for a slash not corrected): the block
        /// after both its correction and the first change point above the slash, where the seats ejected the address (none
        /// where the seats were not running at the slash). Up to there the address is out of every role and funds path as a
        /// slashed one, so a correction landing before that change point still ejects it there, with the reference lowered at
        /// once, and the set in force until then never counts it again; from there it may register and send heartbeats. A
        /// pure function of the row and the network's constants, so every node, a rebuild and a restore agree.
        /// </summary>
        public static long SlashLiftHeight(ValidatorBondRow row) =>
            row.SlashedAtHeight is long s && row.SlashCorrectedAtHeight is long c ? LiftOf(s, c) : long.MaxValue;

        /// <summary>The lift of a slash at <paramref name="s"/> corrected at <paramref name="c"/> (<see cref="SlashLiftHeight"/>).</summary>
        private static long LiftOf(long s, long c)
        {
            var ejectedAt = ValidatorSeats.Active(s) && Globals.SeatChangePointBlocks > 0 ? ValidatorSeats.ChangePointAtOrBelow(s) + Globals.SeatChangePointBlocks : -1;
            return Math.Max(c, ejectedAt) + 1;
        }

        /// <summary>
        /// Whether its exit was recorded by a block below <paramref name="height"/>: the role of the bond in force as of the
        /// parent of a block at that height had ended there (<see cref="ExitAsOf"/>). A bond released at the start (it never
        /// held a stake) is not an exit: nothing the address did ended a role.
        /// </summary>
        public static bool ExitedBefore(ValidatorBondRow? row, long height) => ExitAsOf(row, height) != null;

        /// <summary>
        /// The exit height of the bond in force as of the parent of a block at <paramref name="height"/>, when that exit was
        /// recorded below the height (its roles ended there); null when the bond then had not exited, or there was none. Read
        /// from the row on any tip at or above that parent, so a later bond does not change the answer: the current bond when it
        /// started below the height, else the latest span an exit closed that started below it
        /// (<see cref="ValidatorBondRow.ClosedSpans"/>). On the tip itself this is the current bond's exit, as before.
        /// </summary>
        public static long? ExitAsOf(ValidatorBondRow? row, long height)
        {
            if (row == null) return null;
            // A bond a correction ended (released, its span closed at its slash) reads its exit from that span, as any closed one.
            if (row.BondedAtHeight < height && !(row.Released && row.SlashCorrectedAtHeight != null))
                return !row.Released && row.ExitHeight != 0 && row.ExitHeight < height ? row.ExitHeight : null;
            var span = row.ClosedSpans?.Where(s => SpanStart(s) is > 0 and var start && start < height)
                .OrderByDescending(SpanStart).ThenByDescending(s => s.ExitHeight).FirstOrDefault();
            return span != null && span.ExitHeight < height ? span.ExitHeight : null;
        }

        /// <summary>
        /// Whether <paramref name="address"/> was slashed as of the parent of a block at <paramref name="height"/>; never below
        /// Globals.SlashBurnHeight. The same answer on any tip at or above that parent: the slash height stays on the row.
        /// </summary>
        public static bool SlashedBefore(string? address, long height, LiteDatabase? db = null) =>
            BurnActive(height) && SlashedBefore(Row(address, db), height);

        /// <summary>The addresses of <paramref name="addresses"/> slashed as of the parent of a block at <paramref name="height"/>.</summary>
        public static HashSet<string> SlashedAmong(IEnumerable<string>? addresses, long height, LiteDatabase? db = null) =>
            !BurnActive(height) || addresses == null ? new HashSet<string>(StringComparer.Ordinal)
            : addresses.Where(a => SlashedBefore(Row(a, db), height)).ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// Whether no bond held a stake for the address as of the parent of a block at <paramref name="height"/>: it has no
        /// bond row, or its row held nothing at that parent (released, never registered by then, or past an exit's wait),
        /// read from the row's history (<see cref="HeldAt"/>) so a later registration does not change the answer. Evidence
        /// cannot burn such an address, so from Globals.SlashBurnHeight it holds no committee role (<see cref="DepartedAmong"/>).
        /// </summary>
        public static bool UnbondedBefore(ValidatorBondRow? row, long height, LiteDatabase? db = null) => row == null || !HeldAt(row, height - 1, db);

        /// <summary>
        /// The addresses of <paramref name="addresses"/> slashed, whose exit was recorded, or that held no bond, as of the
        /// parent of a block at <paramref name="height"/>; none below Globals.SlashBurnHeight. A committee member so read has
        /// ended its role, or never had one evidence could answer for: its attestations and record signatures count for
        /// nothing, it is removed with no grace, counts as unreachable for an election, and stops casting itself; no record
        /// seats such an address.
        /// </summary>
        public static HashSet<string> DepartedAmong(IEnumerable<string>? addresses, long height, LiteDatabase? db = null) =>
            !BurnActive(height) || addresses == null ? new HashSet<string>(StringComparer.Ordinal)
            : addresses.Where(a => DepartureReason(Row(a, db), height, db) != null).ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// Why <see cref="DepartedAmong"/> drops an address whose bond row is <paramref name="row"/> for a block at
        /// <paramref name="height"/>, read whatever Globals.SlashBurnHeight is (the gate's readout asks before it is set), or
        /// null when it holds its roles there: slashed, else exited, else holding no bond, as of the block's parent.
        /// </summary>
        public static string? DepartureReason(ValidatorBondRow? row, long height, LiteDatabase? db = null)
        {
            if (SlashedBefore(row, height)) return $"slashed at block {row!.SlashedAtHeight}";
            if (ExitAsOf(row, height) is long exit) return $"exit recorded at block {exit}";
            if (!UnbondedBefore(row, height, db)) return null;
            if (row == null) return "no validator bond";
            if (row.Released) return "bond released: it held no stake";
            return $"no bond held a stake at block {height - 1}";
        }

        /// <summary>
        /// Why a registration or heartbeat mined at <paramref name="height"/> is refused because its sender was slashed, or null:
        /// slashed as of the block's parent, or past a corrected slash's lift while the membership record in force as of that
        /// parent (MembershipChain, chain data) still names it (<see cref="CorrectedStillSeatedRefusal"/>).
        /// </summary>
        public static string? SlashedRefusal(string? address, long height) =>
            SlashedBefore(address, height) ? $"{address} was slashed at block {Row(address)!.SlashedAtHeight}: it can never be a validator again."
            : CorrectedStillSeatedRefusal(address, height);

        /// <summary>
        /// Why an address whose slash a correction lifted may not start a new bond at <paramref name="height"/> yet, or null:
        /// the bond the slash ended is still its bond (released, not replaced by a registration), and the last record of the
        /// membership chain as of the block's parent still names it. Its attestations count for nothing while that bond is its
        /// bond (<see cref="DepartedAmong"/> reads it exited at its slash); a new bond would make them count again on a bond
        /// not aged. Read from the chain's records below the block only, so admission, validation and a rebuild agree. A
        /// Demotion or an election that leaves it out ends the refusal.
        /// </summary>
        public static string? CorrectedStillSeatedRefusal(string? address, long height)
        {
            if (string.IsNullOrEmpty(address) || !BurnActive(height)) return null;
            var row = Row(address);
            if (row?.SlashCorrectedAtHeight == null || !row.Released) return null;
            var head = MembershipChain.ChainBefore(height)?.LastOrDefault();
            if (head?.Casters?.Any(c => string.Equals(c.Address, address, StringComparison.Ordinal)) != true) return null;
            return $"{address}'s slash was corrected at block {row.SlashCorrectedAtHeight}, and membership record {head.RecordSeq} still names it: it registers again once a record leaves it out.";
        }

        /// <summary>The stake the bond of <paramref name="address"/> holds for a block at <paramref name="height"/>: what a burn there takes at most.</summary>
        internal static decimal StakeHeldAt(string address, long height, LiteDatabase? db) => Holds(Row(address, db), height, db) ? Stake : 0M;

        /// <summary>
        /// The burn's write to the bond (<see cref="SlashingEvidence"/>): the row is slashed at <paramref name="height"/>, for
        /// good. Part of the evidence's one write; returns the row's height stamp before it, which an incomplete burn puts back.
        /// </summary>
        internal static SlashMarkPrior MarkSlashed(string address, long height, LiteDatabase? db)
        {
            var row = Row(address, db) ?? throw new VerifiedXCore.Data.NodeStateFaultException($"the bond of {address} is gone at its burn in block {height}");
            // Slashed as this block has left it so far. A corrected slash past its lift is history: a new burn moves it to the
            // row's corrected slashes, where it still reads up to its lift.
            if (SlashedAsOfThisBlock(row, height)) throw new VerifiedXCore.Data.NodeStateFaultException($"the bond of {address} is already slashed at block {row.SlashedAtHeight}");
            var prior = new SlashMarkPrior(row.LastModifiedHeight, row.SlashedAtHeight, row.SlashCorrectedAtHeight, row.CorrectedSlashes?.Count);
            if (row.SlashedAtHeight is long earlier && row.SlashCorrectedAtHeight is long correctedAt)
                (row.CorrectedSlashes ??= new List<CorrectedSlash>()).Add(new CorrectedSlash { SlashedAtHeight = earlier, CorrectedAtHeight = correctedAt });
            row.SlashedAtHeight = height;
            row.SlashCorrectedAtHeight = null;
            Save(row, db);
            if (Row(address, db)?.SlashedAtHeight != height) throw new VerifiedXCore.Data.NodeStateFaultException($"the bond of {address} was not marked slashed");
            return prior;
        }

        /// <summary>What a burn's mark replaced on the bond row, which a burn that did not complete puts back.</summary>
        internal readonly record struct SlashMarkPrior(long ModifiedHeight, long? SlashedAtHeight, long? SlashCorrectedAtHeight, int? CorrectedSlashCount);

        /// <summary>A burn that did not complete: the mark it wrote is taken off again (its row's earlier fields put back).</summary>
        internal static void UnmarkSlashed(string address, long height, SlashMarkPrior prior, LiteDatabase? db)
        {
            var row = Row(address, db);
            if (row == null || row.SlashedAtHeight != height) return;
            row.SlashedAtHeight = prior.SlashedAtHeight;
            row.SlashCorrectedAtHeight = prior.SlashCorrectedAtHeight;
            row.CorrectedSlashes = prior.CorrectedSlashCount is int count ? row.CorrectedSlashes?.Take(count).ToList() : null;
            row.LastModifiedHeight = prior.ModifiedHeight;
            Rows(db).Upsert(row);
            NoteWritten();
        }

        /// <summary>
        /// A correction's write to the bond (SlashingEvidence.ApplyCorrection), inside its one write: the bond the slash ended
        /// stays ended. Its exit is recorded at the slash (or at an earlier exit), its span kept for the heights it held, and it
        /// is released, so it holds no stake and no role from here, and no age or seat: the address registers again for a new
        /// bond, which ages from the start. The slash stays as history until <see cref="SlashLiftHeight"/>. Returns the row as
        /// it was, which a correction that does not complete puts back.
        /// </summary>
        internal static ValidatorBondRow MarkSlashCorrected(string address, long slashedAt, long height, LiteDatabase? db)
        {
            var row = Row(address, db) ?? throw new VerifiedXCore.Data.NodeStateFaultException($"the bond of {address} is gone at its correction in block {height}");
            if (row.SlashedAtHeight != slashedAt || row.SlashCorrectedAtHeight != null)
                throw new VerifiedXCore.Data.NodeStateFaultException($"the bond of {address} is not slashed at block {slashedAt} uncorrected at its correction in block {height}");
            var prior = Copy(row);
            if (!row.Released)
            {
                var endedAt = row.ExitHeight != 0 && row.ExitHeight < slashedAt ? row.ExitHeight : slashedAt;
                row.ExitHeight = endedAt;
                CloseSpan(row);
                row.Released = true;
            }
            row.SlashCorrectedAtHeight = height;
            Save(row, db);
            if (Row(address, db)?.SlashCorrectedAtHeight != height) throw new VerifiedXCore.Data.NodeStateFaultException($"the bond of {address} was not marked corrected");
            return prior;
        }

        /// <summary>A correction that did not complete: the bond row goes back as it was, field for field.</summary>
        internal static void PutBack(ValidatorBondRow prior, LiteDatabase? db) { Rows(db).Upsert(prior); NoteWritten(); }

        private static ValidatorBondRow Copy(ValidatorBondRow row) => new()
        {
            Address = row.Address, BondedAtHeight = row.BondedAtHeight, ExitHeight = row.ExitHeight, FundedSinceHeight = row.FundedSinceHeight,
            Grandfathered = row.Grandfathered, Released = row.Released,
            ClosedSpans = row.ClosedSpans?.Select(s => new BondSpan { FundedSinceHeight = s.FundedSinceHeight, ExitHeight = s.ExitHeight, BondedAtHeight = s.BondedAtHeight }).ToList() ?? new List<BondSpan>(),
            SlashedAtHeight = row.SlashedAtHeight, SlashCorrectedAtHeight = row.SlashCorrectedAtHeight,
            CorrectedSlashes = row.CorrectedSlashes?.Select(p => new CorrectedSlash { SlashedAtHeight = p.SlashedAtHeight, CorrectedAtHeight = p.CorrectedAtHeight }).ToList(),
            LastModifiedHeight = row.LastModifiedHeight,
        };

        /// <summary>
        /// Whether a correction of the address's slash forgives an offence at <paramref name="messageHeight"/>, for evidence
        /// judged at <paramref name="height"/> (<paramref name="sameBlock"/>: as the block being applied has left the table):
        /// everything it signed below the correction's block, which the correction answered for. Read from the bond row, which
        /// carries the correction to the address's next bond, so a burn the correction gave back is never taken again.
        /// </summary>
        public static bool ForgivenByCorrection(ValidatorBondRow? row, long messageHeight, long height, bool sameBlock) =>
            row?.SlashCorrectedAtHeight is long c && (sameBlock ? c <= height : c < height) && messageHeight < c;

        /// <summary>
        /// Whether the bond held the stake at block <paramref name="height"/>, read from its row on a tip at or above it: the
        /// current bond, or a span an earlier exit closed (<see cref="ValidatorBondRow.ClosedSpans"/>), from the block that
        /// started it to the end of its exit wait, as <see cref="Holds"/> judged each block then. Whether or when the stake
        /// was first seen funded does not count: a registration or heartbeat needs the balance, and the bond holds it from
        /// that block. A later exit, or a later bond, does not change the answer for an earlier height. A span closed by a
        /// build that did not note its start is read from its first funded look, and one never seen funded was not kept.
        /// </summary>
        public static bool HeldAt(ValidatorBondRow? row, long height, LiteDatabase? db = null) =>
            row != null
            && ((!row.Released && row.BondedAtHeight <= height && (row.ExitHeight == 0 || HeldAfterExit(row.Address, row.ExitHeight, height, db)))
                || (row.ClosedSpans?.Any(s => SpanStart(s) is > 0 and var start && start <= height && HeldAfterExit(row.Address, s.ExitHeight, height, db)) ?? false));

        private static long SpanStart(BondSpan s) => s.BondedAtHeight != 0 ? s.BondedAtHeight : s.FundedSinceHeight;

        /// <summary>The VFX of an address that a transaction mined at <paramref name="height"/> may not touch.</summary>
        public static decimal LockedAmount(string? address, long height, LiteDatabase? db = null) =>
            Active(height) && Holds(Row(address, db), height, db) ? Stake : 0M;

        // ── Block application ───────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Before a block's transactions. At the first block under the rule, every validator active at the block
        /// before is bonded. In the next block, and then every <see cref="FundedCheckBlocks"/> blocks, bonds not yet
        /// seen funded are looked at against the balances the previous block left.
        /// </summary>
        public static void OnBlockStart(long height, LiteDatabase? db = null)
        {
            if (!Active(height)) return;
            // No catch here: these rows are consensus state. A step that fails on this node must fail the block's
            // application (StateData counts it), not leave this node with other bonds than everybody else.
            var marker = Rows(db).FindById(SeededMarker);
            if (marker == null)
            {
                // The bonds start at one block, the same on every node. A state that reaches a later block without them
                // was built by a release that did not have them: seeding here would bond other validators, at another
                // height, than the rest of the network did.
                if (height != Globals.ValidatorBondHeight)
                    throw new VerifiedXCore.Data.NodeStateFaultException($"the validator bonds start at block {Globals.ValidatorBondHeight} and this node's state has none at block {height}: it was built without them and must be rebuilt from the chain");

                // The validators active before this block are bonded here; whether each holds its stake is looked at in
                // the next block, once this block's own transactions (which were judged before any bond existed) have
                // been applied.
                var old = Globals.ValidatorBondGrandfatherHeight > 0 && Globals.ValidatorBondGrandfatherHeight < height
                    ? new HashSet<string>(VBTCValidatorRegistry.GetActiveValidatorsAt(Globals.ValidatorBondGrandfatherHeight).Select(v => v.ValidatorAddress ?? ""), StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                foreach (var validator in VBTCValidatorRegistry.GetActiveValidatorsAt(height - 1)
                             .Where(v => !string.IsNullOrEmpty(v.ValidatorAddress)).OrderBy(v => v.ValidatorAddress, StringComparer.Ordinal))
                {
                    if (Row(validator.ValidatorAddress, db) == null)
                        Save(new ValidatorBondRow { Address = validator.ValidatorAddress, BondedAtHeight = height, Grandfathered = old.Contains(validator.ValidatorAddress) }, db);
                }
                Save(new ValidatorBondRow { Address = SeededMarker, BondedAtHeight = height }, db);
                LogUtility.Log($"Validator bonds start at block {height}: every validator active at block {height - 1} is bonded ({old.Count} were validators at block {Globals.ValidatorBondGrandfatherHeight}).", "ValidatorBond.OnBlockStart()");
                return;
            }

            // A bond is seen funded at the start of a block, against the balances the block before left. The bond
            // was already in state when that block was judged, so from here the balance cannot fall below the
            // stake. Looked at in the first block after the rule starts, then every FundedCheckBlocks blocks.
            var firstLook = marker.FundedSinceHeight == 0;
            if (!firstLook && height % FundedCheckBlocks != 0) return;
            foreach (var row in Rows(db).Find(x => x.FundedSinceHeight == 0).Where(r => r.Address != SeededMarker)
                         .OrderBy(r => r.Address, StringComparer.Ordinal).ToList())
            {
                if (!Holds(row, height, db) || row.BondedAtHeight >= height || row.ExitHeight != 0) continue;
                var funded = VBTCValidatorRegistry.HoldsValidatorBalance(row.Address);
                if (firstLook && !funded && row.BondedAtHeight == marker.BondedAtHeight)
                {
                    // Bonded by the start alone, and its stake is not there: the bond holds nothing of it. (It was in
                    // no signer set under the bond: the first is taken from funded validators. A later registration
                    // or heartbeat, which needs the balance, bonds it again.)
                    row.ExitHeight = row.BondedAtHeight;
                    row.Released = true;
                    Save(row, db);
                    continue;
                }
                if (!funded) continue;
                // A validator from before the bond was known that holds its stake at this first look counts as aged.
                // Everyone else waits the full time.
                row.FundedSinceHeight = firstLook && row.Grandfathered && row.BondedAtHeight == marker.BondedAtHeight ? height - CeremonyAgeBlocks : height;
                Save(row, db);
            }
            if (firstLook)
            {
                marker.FundedSinceHeight = height;
                Save(marker, db);
            }
        }

        /// <summary>A mined registration or heartbeat bonds its sender; a mined exit starts the wait.</summary>
        public static void OnTransactionApplied(Transaction tx, long height, LiteDatabase? db = null)
        {
            if (tx == null || !Active(height) || string.IsNullOrEmpty(tx.FromAddress)) return;
            // No catch here either (see OnBlockStart): a failure counts against the transaction's application.
            switch (tx.TransactionType)
            {
                case TransactionType.VBTC_V2_VALIDATOR_REGISTER:
                case TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT:
                {
                    var row = Row(tx.FromAddress, db);
                    if (row != null && row.ExitHeight == 0) return;          // bonded already: nothing changes
                    // From the seats' height, and from the burn height, an exit cannot be withdrawn: a registration or heartbeat
                    // in the wait (which admission and blocks refuse; one after the exit in the exit's own block reaches here)
                    // changes nothing. A mined exit ends the address's roles for good, and its stake is held through the wait.
                    if (row != null && Holds(row, height, db) && ExitIsFinal(height)) return;
                    // A row that keeps no more closed spans (refused at admission and in a block): applied anyway, the exit stands.
                    if (SpansFull(row, height)) return;
                    if (row != null && Holds(row, height, db))
                    {
                        // ... but its age starts again (from the path-audit rules): a validator could leave in the middle of
                        // each ceremony and come back aged at once, so every re-key including it failed (fifth review, round 14).
                        // The span it closes stays on the row: an election judged at a height inside it still counts the stake.
                        if (height >= Globals.PathAuditRulesHeight)
                        {
                            DropOutOfReach(row, height);
                            CloseSpan(row);
                            row.FundedSinceHeight = 0;
                        }
                        row.ExitHeight = 0;                                    // in its exit wait: the bond resumes, the stake never left
                        Save(row, db);
                        return;
                    }
                    // A new bond (or one after a full exit, which keeps the spans the old bond held, and a slash for good: a
                    // registration judged before the block's own evidence slashed it does not lift it).
                    var fresh = new ValidatorBondRow { Address = tx.FromAddress, BondedAtHeight = height };
                    if (row != null)
                    {
                        DropOutOfReach(row, height);
                        CloseSpan(row);
                        fresh.ClosedSpans = row.ClosedSpans;
                        fresh.SlashedAtHeight = row.SlashedAtHeight;
                        // A corrected slash goes with it: read as history up to its lift, and what it forgave stays forgiven.
                        fresh.SlashCorrectedAtHeight = row.SlashCorrectedAtHeight;
                        fresh.CorrectedSlashes = row.CorrectedSlashes;
                    }
                    Save(fresh, db);
                    return;
                }
                case TransactionType.VBTC_V2_VALIDATOR_EXIT:
                {
                    var row = Row(tx.FromAddress, db);
                    if (row == null || row.ExitHeight != 0) return;
                    // A request already open (a second exit in the block that opened it) changes nothing: the first is
                    // served at the pace, and this one must not record an exit of its own.
                    if (ValidatorSeats.Active(height) && ValidatorSeats.Row(tx.FromAddress, db)?.LeaveRequestedAtHeight > 0) return;
                    // A seat's exit is a request to leave P, served at the pace: the exit is recorded at its exit point.
                    if (ValidatorSeats.TakesExitAsRequest(tx.FromAddress, height, db))
                    {
                        ValidatorSeats.RequestLeave(tx.FromAddress, height, toS3C: false, db);
                        return;
                    }
                    // Where the seats are off the exit is recorded at the mined height plus the design's K (ExitRoleDelayBlocks,
                    // 0): from Globals.SlashBurnHeight the address's roles end there (ExitAsOf), and its stake is held WaitAfter it.
                    row.ExitHeight = height + ExitRoleDelayBlocks;
                    Save(row, db);
                    return;
                }
            }
        }

        /// <summary>
        /// A seat's request to leave served at its exit point <paramref name="height"/> (ValidatorSeats): the exit is recorded
        /// there, and the stake unlocks <see cref="WaitAfter"/> its height blocks after it.
        /// </summary>
        public static void RecordExitPoint(string address, long height, LiteDatabase? db = null)
        {
            var row = Row(address, db);
            if (row == null || row.ExitHeight != 0) return;
            row.ExitHeight = height;
            Save(row, db);
        }

        /// <summary>
        /// Whether an exit mined before <paramref name="height"/> stands for good: from the seats' height (where it is a paced
        /// leave) and from Globals.SlashBurnHeight (where it ends the address's roles at once). A registration or heartbeat in
        /// its wait is then refused, and resumes nothing. Read from the height alone.
        /// </summary>
        private static bool ExitIsFinal(long height) => ValidatorSeats.Active(height) || BurnActive(height);

        /// <summary>
        /// Whether a registration or heartbeat from the address of <paramref name="row"/> mined at <paramref name="height"/>
        /// would close a span the row has no room for (<see cref="MaxClosedSpans"/>): it has an exit not released, and holds
        /// as many spans already. Never below Globals.CsReportV3RulesHeight.
        /// </summary>
        private static bool SpansFull(ValidatorBondRow? row, long height) =>
            height >= Globals.CsReportV3RulesHeight && row != null && row.ExitHeight != 0 && !row.Released
            && (row.ClosedSpans?.Count ?? 0) - OutOfReach(row, height) >= MaxClosedSpans;

        /// <summary>
        /// How far below a block a closed span can still be read by a rule judged there: the evidence window (a slash or hold
        /// judged at an offence's height, SlashingEvidence.WindowBlocks) and the stake's hold after an exit (<see cref="HoldBlocks"/>).
        /// Elections, seats and certificates read the spans at their own block or just below.
        /// </summary>
        public static long ClosedSpanReachBlocks => SlashingEvidence.WindowBlocks + HoldBlocks;

        /// <summary>The closed spans of <paramref name="row"/> no rule judged at <paramref name="height"/> can read: ended more than <see cref="ClosedSpanReachBlocks"/> below it.</summary>
        private static int OutOfReach(ValidatorBondRow row, long height) =>
            row.ClosedSpans?.Count(s => s.ExitHeight < height - ClosedSpanReachBlocks) ?? 0;

        /// <summary>
        /// From Globals.CsReportV3RulesHeight, a row at <see cref="MaxClosedSpans"/> about to close one more first lets go of the
        /// spans no rule can read any more (<see cref="OutOfReach"/>). Refused instead, an address that came back that often was
        /// locked out of validating for good, though the spans that filled its row could no longer matter. A row below the cap
        /// keeps every span, as before.
        /// </summary>
        private static void DropOutOfReach(ValidatorBondRow row, long height)
        {
            if (height < Globals.CsReportV3RulesHeight || row.ClosedSpans == null || row.ClosedSpans.Count < MaxClosedSpans) return;
            row.ClosedSpans.RemoveAll(s => s.ExitHeight < height - ClosedSpanReachBlocks);
        }

        /// <summary>
        /// Why a registration or heartbeat mined at <paramref name="height"/> is refused because its bond row keeps no more
        /// closed spans (<see cref="MaxClosedSpans"/>), or null. Read from the state, at admission and in a block alike.
        /// </summary>
        public static string? SpansFullRefusal(string? address, long height)
        {
            if (height < Globals.CsReportV3RulesHeight) return null;
            return SpansFull(Row(address), height)
                ? $"This validator has exited and come back {MaxClosedSpans} times within {ClosedSpanReachBlocks} blocks, the most its bond keeps: it can register or send a heartbeat after its exit again once its oldest returns are that far back."
                : null;
        }

        /// <summary>
        /// Why a registration or heartbeat mined at <paramref name="height"/> is refused by the bond, or null: from the seats'
        /// height, and from Globals.SlashBurnHeight, an exit cannot be withdrawn, so an address in its exit wait registers again
        /// only once its stake is free. Below both a registration or heartbeat in the wait resumes the bond, as before.
        /// </summary>
        public static string? InExitWaitRefusal(string? address, long height)
        {
            if (!ExitIsFinal(height)) return null;
            var row = Row(address);
            if (row == null || row.ExitHeight == 0 || !Holds(row, height)) return null;
            return FrozenByHeldOffence(row, height)
                ? $"This validator exited at block {row.ExitHeight}: an exit cannot be withdrawn, and its stake is frozen by a held offence until a release resumes burning; it can register again once its stake is free."
                : $"This validator exited at block {row.ExitHeight}: an exit cannot be withdrawn, and it can register again from {UnlockWords(row)}, when its stake unlocks.";
        }

        /// <summary>
        /// Whether a transaction mined at <paramref name="height"/> starts (or resumes) a bond on its sender: a
        /// registration or heartbeat from an address the bond does not hold at that block. Its stake is then held from
        /// that block's start: the address's other transactions of the same block are judged against what is above
        /// it (SameBlockDebitGuard). Without that a heartbeat and a send of the whole balance could share a block: each
        /// was valid alone, the bond started on an empty address, and the stake moved on to do the same from the next
        /// address (second path audit, 14 October 2026).
        /// </summary>
        public static bool StartsBond(Transaction tx, long height) =>
            tx != null && TransactionRulesActive(height) && !string.IsNullOrEmpty(tx.FromAddress)
            && (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER || tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)
            && !Holds(Row(tx.FromAddress), height); // a stake the bond already holds (bonded, or in its exit wait) needs no second hold

        // ── Rules ───────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Why a transaction mined at <paramref name="height"/> is refused because it would take a bonded validator's
        /// balance below its stake; null when it is not. The VFX a transaction takes from its sender is read the way
        /// its apply takes it (<see cref="SameBlockDebitGuard.GetDebits"/>), so a sale's inner payments and a shield
        /// count like a plain send.
        /// </summary>
        public static string? SpendRefusal(Transaction tx, long height)
        {
            if (tx == null || !TransactionRulesActive(height) || string.IsNullOrEmpty(tx.FromAddress)) return null;
            var row = Row(tx.FromAddress);
            if (!Holds(row, height)) return null;
            var spend = SameBlockDebitGuard.GetDebits(tx, height).Where(d => d.Key.Kind == SameBlockDebitGuard.LedgerKind.Native).Sum(d => d.Amount);
            if (spend <= 0M) return null;
            var account = StateData.GetSpecificAccountStateTrei(tx.FromAddress);
            if (account == null || account.Balance - Stake >= spend) return null;

            var free = Math.Max(0M, account.Balance - Stake);
            return row!.ExitHeight == 0
                ? $"{tx.FromAddress} is a registered validator: {Stake} VFX of its balance is bonded and cannot be sent. It can send {free} VFX now. To free the stake, stop validating (the validator exit transaction); it unlocks {ExitWaitWords(height)} after the exit is mined."
                : FrozenByHeldOffence(row, height)
                    ? $"{tx.FromAddress} has exited as a validator at block {row.ExitHeight}: its {Stake} VFX stake is frozen by a held offence while burning is paused, until a release resumes it. It can send {free} VFX now."
                    : $"{tx.FromAddress} has exited as a validator at block {row.ExitHeight}: its {Stake} VFX stake stays bonded until {UnlockWords(row)}. It can send {free} VFX now.";
        }

        /// <summary>Whether the stake of an address has been locked for the minimum age, as of a transaction mined at <paramref name="height"/>.</summary>
        public static bool IsAged(string? address, long height, LiteDatabase? db = null)
        {
            var row = Row(address, db);
            return row != null && row.ExitHeight == 0 && row.FundedSinceHeight != 0 && height - row.FundedSinceHeight >= CeremonyAgeBlocks;
        }

        /// <summary>
        /// Whether a bond was aged and unexited at <paramref name="height"/>, read from its row on a tip at or above that
        /// height: an exit or a funding after the height does not count against it, and neither does a heartbeat or a
        /// registration after that exit, which closed the span the height falls in (<see cref="ValidatorBondRow.ClosedSpans"/>).
        /// The same as <see cref="IsAged"/> at the tip, so a node judging an election at its stall tip and a node judging the
        /// same election later, from fork choice or a record it missed, agree.
        /// </summary>
        public static bool AgedAt(ValidatorBondRow? row, long height) =>
            row != null
            && ((!row.Released && AgedIn(row.FundedSinceHeight, row.ExitHeight, height))
                || (row.ClosedSpans?.Any(s => AgedIn(s.FundedSinceHeight, s.ExitHeight, height)) ?? false));

        private static bool AgedIn(long fundedSinceHeight, long exitHeight, long height) =>
            fundedSinceHeight != 0 && height - fundedSinceHeight >= CeremonyAgeBlocks && (exitHeight == 0 || exitHeight > height);

        /// <summary>
        /// Keeps the span an exit closed on the row, before the bond moves on from it: a funded span for the ages read at
        /// heights inside it (<see cref="AgedAt"/>, which skip a span never seen funded), and any span for whether the bond
        /// held the stake at those heights (<see cref="HeldAt"/>). A released bond held nothing and is not kept.
        /// </summary>
        private static void CloseSpan(ValidatorBondRow row)
        {
            if (row.Released || row.ExitHeight == 0) return;
            row.ClosedSpans ??= new List<BondSpan>();
            row.ClosedSpans.Add(new BondSpan { FundedSinceHeight = row.FundedSinceHeight, ExitHeight = row.ExitHeight, BondedAtHeight = row.BondedAtHeight });
        }

        /// <summary>
        /// The validators that count for a vault's key ceremony judged at <paramref name="height"/>, out of those given
        /// (the active set): holding the validator balance as the block's parent left it (<see cref="FundedBefore"/>) and,
        /// from the bond height, with a stake locked for the minimum age. The list a ceremony is checked against, and the
        /// list a coordinator picks from.
        /// </summary>
        public static List<VBTCValidator> CeremonyEligible(IEnumerable<VBTCValidator> active, long height)
        {
            var funded = SeatsOnly(FundedBefore(active, height), height);
            return Active(height) ? funded.Where(v => IsAged(v.ValidatorAddress, height)).ToList() : funded;
        }

        /// <summary>
        /// The validators of <paramref name="validators"/> that held the validator balance as the parent of the block at
        /// <paramref name="height"/> left it: the balance now, with what evidence recorded earlier in that block burned from it
        /// added back (SlashingEvidence.BurnedInBlock). Block validation judges a ceremony against the parent and apply judges
        /// it again after the block's earlier transactions; a burn placed before a re-key took a participant below the
        /// balance at apply only, and the re-key validation accepted was skipped. The bond keeps a send from going below
        /// the stake, so within a block only a burn does. Below Globals.SlashBurnHeight nothing burns and this is
        /// <see cref="VBTCValidatorRegistry.FundedOnly"/>, as it is for the next block (no evidence recorded there yet).
        /// </summary>
        internal static List<VBTCValidator> FundedBefore(IEnumerable<VBTCValidator> validators, long height, LiteDatabase? db = null) =>
            !BurnActive(height) ? VBTCValidatorRegistry.FundedOnly(validators)
            : validators.Where(v => v != null && VBTCValidatorRegistry.HoldsValidatorBalance(v.ValidatorAddress, SlashingEvidence.BurnedInBlock(v.ValidatorAddress, height, db))).ToList();

        /// <summary>
        /// From Globals.SeatRolesHeight a public validator counts for a key ceremony only as a seat in force at
        /// <paramref name="height"/> (ValidatorSeats), and from Globals.MigrateFirstHeight only one that has not asked to leave;
        /// S3C validators, which hold their owners' vaults, are left as they are.
        /// The list leaders and wallets pick a ceremony's participants from, and the one participants check.
        /// </summary>
        private static List<VBTCValidator> SeatsOnly(List<VBTCValidator> validators, long height)
        {
            if (height < Globals.SeatRolesHeight) return WithoutSlashed(validators, height);
            var seats = new HashSet<string>(ValidatorSeats.SetInForceAt(height)?.Members ?? new List<string>(), StringComparer.Ordinal);
            // From Globals.MigrateFirstHeight a seat that asked to leave holds no share of a new key: its keys move without it.
            seats.ExceptWith(ValidatorSeats.Leaving(height));
            return WithoutSlashed(validators.Where(v => v.IsS3C || seats.Contains(v.ValidatorAddress ?? "")).ToList(), height);
        }

        /// <summary>
        /// From Globals.SlashBurnHeight a slashed address takes part in no key ceremony and signs for no Bitcoin report epoch,
        /// from the block after its slash.
        /// </summary>
        private static List<VBTCValidator> WithoutSlashed(List<VBTCValidator> validators, long height, LiteDatabase? db = null) =>
            BurnActive(height) ? validators.Where(v => !SlashedBefore(Row(v.ValidatorAddress, db), height)).ToList() : validators;

        /// <summary>
        /// <see cref="CeremonyEligible"/> with an exit mined in the block at <paramref name="height"/> itself not counted
        /// against a validator: aged at that height, as <see cref="IsAged"/> judges it (so the validators a ceremony picks
        /// for the next block are the ones it accepts), and not exited before it. A transaction judged in block validation
        /// against the state before the block, and again at apply after the block's earlier transactions, then gets the
        /// same answer both times. (The stake is held by the bond, so within a block only an exit, and a burn, which
        /// <see cref="FundedBefore"/> adds back, change who is eligible.)
        /// </summary>
        public static List<VBTCValidator> CeremonyEligibleBefore(IEnumerable<VBTCValidator> active, long height, LiteDatabase? db = null)
        {
            var funded = SeatsOnly(FundedBefore(active, height, db), height);
            return Active(height) ? funded.Where(v => AgedNotExitedBefore(Row(v.ValidatorAddress, db), height)).ToList() : funded;
        }

        /// <summary>
        /// Aged at <paramref name="height"/>, and not exited by a block below it: an exit at the height itself does not count,
        /// and neither does a registration or heartbeat after it in the same block, which closed that span into
        /// <see cref="ValidatorBondRow.ClosedSpans"/> and started the age again.
        /// </summary>
        private static bool AgedNotExitedBefore(ValidatorBondRow? row, long height) =>
            row != null
            && ((!row.Released && AgedThrough(row.FundedSinceHeight, row.ExitHeight, height))
                || (row.ClosedSpans?.Any(s => AgedThrough(s.FundedSinceHeight, s.ExitHeight, height)) ?? false));

        private static bool AgedThrough(long fundedSinceHeight, long exitHeight, long height) =>
            fundedSinceHeight != 0 && height - fundedSinceHeight >= CeremonyAgeBlocks && (exitHeight == 0 || exitHeight >= height);

        /// <summary>
        /// The validators whose signatures count for the Bitcoin reports of the epoch that starts at
        /// <paramref name="height"/>, out of those given (the active set): holding the validator balance now and, from
        /// the bond height, with a stake locked for the minimum age (owner decision, 13 October 2026). A validator
        /// that has just registered waits two days before it signs, like it waits before it holds a key share.
        ///
        /// The set is taken before the block's own bond step. In the block where the bonds start and in the one after
        /// it no stake has been looked at yet, so there the set is the funded validators, as it was before the bond:
        /// the same validators the first look then counts as aged. From Globals.SlashBurnHeight an address slashed by a
        /// block below <paramref name="height"/> is never eligible, funded and aged or not.
        /// </summary>
        public static List<VBTCValidator> SignerEligible(IEnumerable<VBTCValidator> active, long height, LiteDatabase? db = null)
        {
            var funded = WithoutSlashed(VBTCValidatorRegistry.FundedOnly(active), height, db);
            if (!Active(height)) return funded;
            var marker = Rows(db).FindById(SeededMarker);
            if (marker == null) return funded;
            if (marker.FundedSinceHeight == 0)
            {
                // Before the first look only the grandfathered bonds count as aged (that look ages them alone); a
                // validator that registered after the grandfather height entered the epoch-zero signer set unaged.
                // From SignerAgeFromEpochZeroHeight it waits like any other.
                return height >= Globals.SignerAgeFromEpochZeroHeight
                    ? funded.Where(v => Row(v.ValidatorAddress, db)?.Grandfathered == true).ToList()
                    : funded;
            }
            return funded.Where(v => IsAged(v.ValidatorAddress, height, db)).ToList();
        }

        /// <summary>What the API shows for an address.</summary>
        public static object Describe(string address)
        {
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            var row = Row(address);
            var account = StateData.GetSpecificAccountStateTrei(address);
            var held = Holds(row, next) && Active(next);
            var heldForKeys = false;
            return new
            {
                Address = address,
                RuleActive = Active(next),
                RuleStartsAtHeight = Globals.ValidatorBondHeight < long.MaxValue / 2 ? Globals.ValidatorBondHeight : (long?)null,
                Bonded = held,
                BondedAmount = held ? Stake : 0M,
                Balance = account?.Balance ?? 0M,
                Spendable = account == null ? 0M : Math.Max(0M, account.Balance - (held ? Stake : 0M)),
                BondedAtHeight = row?.BondedAtHeight,
                ExitHeight = row == null || row.ExitHeight == 0 ? (long?)null : row.ExitHeight,
                UnlocksAtHeight = row == null || row.ExitHeight == 0 ? (long?)null : UnlockAt(row.Address, row.ExitHeight, out heldForKeys),
                // True while a vault's current key lists the address (Globals.KeyShareHoldHeight): UnlocksAtHeight is then the latest.
                UnlocksAtTheLatest = heldForKeys,
                ExitWaitBlocks = row == null || row.ExitHeight == 0 ? LeastWaitAfter(next) : LeastWaitAfter(row.ExitHeight),
                ExitWaitAtMostBlocks = row == null || row.ExitHeight == 0 ? MostWaitAfter(next) : MostWaitAfter(row.ExitHeight),
                StakeLockedSinceHeight = row == null || row.FundedSinceHeight == 0 ? (long?)null : row.FundedSinceHeight,
                CountsForKeyCeremoniesFromHeight = row == null || row.ExitHeight != 0 || row.FundedSinceHeight == 0 ? (long?)null : row.FundedSinceHeight + CeremonyAgeBlocks,
                CountsForKeyCeremoniesNow = IsAged(address, next),
                // The same age: it is in the signer set taken at the first epoch start at or after this height (while active).
                CountsForReportSignersFromHeight = row == null || row.ExitHeight != 0 || row.FundedSinceHeight == 0 ? (long?)null : row.FundedSinceHeight + CeremonyAgeBlocks,
                FrozenByHeldOffence = Active(next) && FrozenByHeldOffence(row, next),
                SlashedAtHeight = row?.SlashedAtHeight,
                SlashCorrectedAtHeight = row?.SlashCorrectedAtHeight,
                Note = !Active(next) ? "The validator bond is not in force yet."
                    : row == null ? "This address has no validator bond."
                    : row.SlashCorrectedAtHeight != null && SlashedBefore(row, next) ? $"Slashed at block {row.SlashedAtHeight}, corrected at block {row.SlashCorrectedAtHeight}: its burn was credited back; it may register again from block {SlashLiftHeight(row)}, once no membership record names it, and its new bond ages from the start."
                    : row.SlashCorrectedAtHeight != null && row.Released ? CorrectedStillSeatedRefusal(row.Address, next) is { } seated
                        ? $"Slashed at block {row.SlashedAtHeight}, corrected at block {row.SlashCorrectedAtHeight}: its burn was credited back; {seated}"
                        : $"Slashed at block {row.SlashedAtHeight}, corrected at block {row.SlashCorrectedAtHeight}: its burn was credited back and it may register again; its new bond ages from the start."
                    : row.SlashedAtHeight != null && SlashedBefore(row, next) ? $"Slashed at block {row.SlashedAtHeight}: its stake was burned and the address is ejected for good."
                    : row.ExitHeight != 0 && held && FrozenByHeldOffence(row, next) ? "Exited: the stake is frozen by a held offence while burning is paused, until a release resumes it (it burns then if the release lists the offence, else it is free)."
                    : row.ExitHeight != 0 && held ? $"Exited: the stake unlocks at {UnlockWords(row)}."
                    : row.ExitHeight != 0 ? "Exited and unlocked."
                    : row.FundedSinceHeight == 0 ? $"Bonded, but not yet seen holding {Stake} VFX: it counts for nothing until it does."
                    : "Bonded.",
            };
        }
    }
}
