using LiteDB;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>Where an address stands with the seats.</summary>
    public enum SeatState
    {
        /// <summary>Not a seat and not waiting: never qualified, or left.</summary>
        Out = 0,
        /// <summary>Qualified and waiting in the join queue.</summary>
        Queued = 1,
        /// <summary>A seat: one of P.</summary>
        Seat = 2,
        /// <summary>
        /// A seat with no sign of life for Globals.SeatSuspendBlocks: out of P, nothing burned. A sign of life brings it back
        /// through the queue; silence for Globals.SeatSuspendedExitBlocks more makes it an exit.
        /// </summary>
        Suspended = 3,
    }

    /// <summary>An address as the seats hold it. The id is the address.</summary>
    public sealed class ValidatorSeatRow
    {
        [BsonId] public string Address { get; set; } = "";
        public SeatState State { get; set; }
        /// <summary>The block from which its current bond's stake was aged for a seat: the order of the join queue.</summary>
        public long AgedAtHeight { get; set; }
        /// <summary>
        /// The funded start of the bond it queued or sat with (ValidatorBondRow.FundedSinceHeight). A seat or a place in the
        /// queue belongs to that bond: an exit and a new funding start a new bond, which queues again once it is aged.
        /// </summary>
        public long BondFundedSinceHeight { get; set; }
        /// <summary>The change point at which it joined the queue (0 if never).</summary>
        public long QueuedAtHeight { get; set; }
        /// <summary>The change point at which it last became a seat (0 if never).</summary>
        public long EnteredAtHeight { get; set; }
        /// <summary>The last block that mined a registration or heartbeat from it.</summary>
        public long LastSignOfLifeHeight { get; set; }
        /// <summary>
        /// From Globals.SweepAndStepAgreeHeight: <see cref="LastSignOfLifeHeight"/> as it stood before the block that last raised it
        /// (-1: there was no row before that block), so a rule judged as the block before left the seats
        /// (<see cref="ValidatorSeats.SignOfLifeBefore"/>) reads alike at block validation and after the block's earlier
        /// transactions at apply. Null below the height, and a null field is not stored: rows stay as they were.
        /// </summary>
        public long? PriorSignOfLifeHeight { get; set; }
        /// <summary>Whether its last registration or heartbeat that said so declared it an S3C validator.</summary>
        public bool IsS3C { get; set; }
        /// <summary>The change point at which it was last suspended (0 if never).</summary>
        public long SuspendedAtHeight { get; set; }
        /// <summary>Queued on its return from a suspension: it still counts towards the reference until it is a seat again.</summary>
        public bool Returning { get; set; }
        /// <summary>The block that mined its request to leave P (an exit, or a declaration of S3C); 0 when none is open.</summary>
        public long LeaveRequestedAtHeight { get; set; }
        /// <summary>The open request is a declaration of S3C: at its exit point the address goes on as an S3C validator.</summary>
        public bool LeaveToS3C { get; set; }
        /// <summary>The change point at which it last left P by request (0 if never).</summary>
        public long ExitPointHeight { get; set; }
        /// <summary>The block it last declared itself public after being S3C: its age for a seat starts again there.</summary>
        public long PublicSinceHeight { get; set; }
        /// <summary>
        /// Its suspension was for a finality outage (no vote counted while finality stalled, Finality.OutageSince): while
        /// suspended so it is not one of a finality link's voters.
        /// </summary>
        public bool SuspendedForFinality { get; set; }
        /// <summary>
        /// From Globals.CeremonyLivenessHeight: the change point a suspended seat's exit is counted from (its first suspension
        /// for silence or an attestation outage), kept through a return and a later suspension, and cleared only once it has
        /// served a whole exit time as a seat. Null when no clock runs (and below the height, so rows stay as they were). From
        /// Globals.ExitClockTimeAwayHeight a seat past it is out of the reference while it is away and comes back at the pace of the
        /// joins; <see cref="AwayClockFromHeight"/> says when it is out for good.
        /// </summary>
        public long? ExitClockFromHeight { get; set; }
        /// <summary>
        /// From Globals.ExitClockTimeAwayHeight: the block the seat's time away is counted from. It starts at a suspension and is
        /// cleared with <see cref="ExitClockFromHeight"/>, or when the seat queues with its stake aged anew. Each later suspension
        /// moves it on by the blocks since the return (in the queue, and served), so however a seat's absences are cut up, they get
        /// one exit time together and the time it was back is no part of it. Null below the height and while none runs, and a null
        /// field is not stored: rows stay as they were.
        /// </summary>
        public long? AwayClockFromHeight { get; set; }
        /// <summary>From Globals.SeatRollCallHeight: the address its last registration or heartbeat announced. Null before one is mined from it (and below the height, so rows stay as they were).</summary>
        public string? LastIPAddress { get; set; }
        /// <summary>From Globals.SeatRollCallHeight: the change point its last roll call is for, and whom it named there (SeatRollCall). Null when it named nobody.</summary>
        public long? RollCallFor { get; set; }
        public string? RollCallSilent { get; set; }
        public string? RollCallNotVoting { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>P as taken at one change point. The id is the change point's height.</summary>
    public sealed class SeatSetRow
    {
        [BsonId] public long ChangePointHeight { get; set; }
        /// <summary>The seats, ordered by address (ordinal).</summary>
        public List<string> Members { get; set; } = new();
        /// <summary>
        /// The reference count the ceremony stop compares P with: the seats, the suspended seats and those queued on their
        /// return. It falls only when one of them leaves for good (an exit by request, an S3C declaration, silence past
        /// Globals.SeatSuspendedExitBlocks, or from Globals.SlashBurnHeight an ejection), never by a suspension. From
        /// Globals.ExitClockTimeAwayHeight also for a seat outside P past its exit clock, which may still come back
        /// (<see cref="ValidatorSeats.CountsInReference"/>).
        /// </summary>
        public int Reference { get; set; }
        /// <summary>
        /// From Globals.SeatRollCallHeight: the last address on chain of each of <see cref="Members"/> in their order, null for
        /// one that has none. Kept with the set, not read from the rows, so an election reads the same ones on every node
        /// whatever its tip. Null below the height.
        /// </summary>
        public List<string>? MemberAddresses { get; set; }
        /// <summary>
        /// From Globals.KeyHoldersBySeatHeight: the <see cref="Members"/> found silent at this change point
        /// (ValidatorSeats.SilentForTheirKeys). They are seats all the same; the keys they hold do not count them
        /// (<see cref="ValidatorSeats.HeardFrom"/>). Null below the height.
        /// </summary>
        public List<string>? SilentMembers { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// The seats (trust model of 3 December 2026, section 4.1). A seat is an address whose validator bond has been funded
    /// for <see cref="Globals.SeatAgeBlocks"/>, that is public (not S3C), and that has not left. P is the set of seats. From
    /// <see cref="Globals.SeatAnchorAgeHeight"/> a bond funded by the anchor, a block before the first seats, is aged at once.
    ///
    /// <list type="bullet">
    /// <item><b>Change points.</b> P changes only at fixed blocks: <see cref="Globals.SeatPopulationHeight"/> and every
    /// <see cref="Globals.SeatChangePointBlocks"/> blocks after it. At each the set is stored, and it is the set in force
    /// for the blocks after it up to the next (<see cref="SetInForceAt"/>).</item>
    /// <item><b>The first P</b> is the bonds funded since <see cref="Globals.SeatAnchorHeight"/> or earlier, unexited, aged at
    /// the start, public, with a registration or heartbeat in the <see cref="Globals.SeatSignOfLifeBlocks"/> blocks before
    /// it.</item>
    /// <item><b>Every later seat enters through the join queue,</b> in the order its stake became aged, then by address (from
    /// <see cref="Globals.SeatReturnsUnpacedHeight"/> in the order they queued, <see cref="InQueueOrder"/>). At
    /// most <see cref="JoinsAt"/> enter at one change point: about 10% of N in <see cref="Globals.SeatJoinWindowBlocks"/>
    /// blocks, and at least one.</item>
    /// <item><b>A heartbeat does not decide who is in P.</b> A seat stays a seat whether or not its last heartbeat was mined.
    /// What a heartbeat gives is a sign of life, which the queue asks for.</item>
    /// <item><b>Suspension.</b> A seat with no sign of life for <see cref="Globals.SeatSuspendBlocks"/> is suspended at the next
    /// change point: out of P, nothing burned. A sign of life brings it back as a join, through the queue; from
    /// <see cref="Globals.SeatReturnsUnpacedHeight"/> at once, beside the joins the pace lets in. A suspended seat
    /// silent for <see cref="Globals.SeatSuspendedExitBlocks"/> more is treated as an exit; what it was suspended for before
    /// counts too, until it has served that long without a break (<see cref="ValidatorSeatRow.ExitClockFromHeight"/>). From
    /// <see cref="Globals.SeatRollCallHeight"/> it is suspended only when more than half of the reference says it did not hear
    /// from it either (<see cref="SeatRollCall"/>): the block committee chooses what blocks carry, so blocks without a
    /// seat's messages alone do not show that it is away.</item>
    /// <item><b>The ceremony stop.</b> Each set keeps a reference count that a suspension does not lower
    /// (<see cref="SeatSetRow.Reference"/>). While P is below 90% of it, key ceremonies stop
    /// (<see cref="CeremoniesStoppedAt"/>): an outage, or a committee that leaves heartbeats out, stalls ceremonies rather
    /// than leaving them to whoever stayed online.</item>
    /// <item><b>Leaving is paced</b> (from the same height): a seat's exit, or its declaration of S3C, is a request to leave
    /// that cannot be withdrawn or repeated. Requests are served in order at <see cref="LeavesAt"/> a change point; until
    /// its exit point the seat is a full seat. At the exit point the bond's exit is recorded, so its stake unlocks
    /// ValidatorBond.WaitAfter it (from Globals.SlashBurnHeight the hold), and from that height its roles end: the exit point
    /// is its one exit height. A suspended seat's request is served at the next change point, unpaced. An S3C
    /// validator that declares itself public joins through the queue, its age started again.</item>
    /// <item>A seat or a place in the queue belongs to the bond it was taken with: if that bond exits and a new one is
    /// funded between two change points, the new one starts again from the queue once it is aged.</item>
    /// <item><b>Ejection</b> (from Globals.SlashBurnHeight): an address whose bond was slashed by a block below a change point
    /// is out at that change point, the first after its slash, without waiting for the leave pace, and never a seat or queued
    /// again. The reference drops by it there too: previous - <see cref="LeavesAt"/>(n) + new seats - ejected. Until that
    /// change point it is still in the set stored; the funds paths leave it out from the block after the slash, and so do
    /// the Bitcoin report signers of an epoch that starts after the slash (drawn at its first block).</item>
    /// </list>
    ///
    /// Nothing reads P for a decision before <see cref="Globals.SeatRolesHeight"/>. The rows live with the other
    /// height-stamped chain tables, so a snapshot, a rollback and a replay treat them like the bonds.
    /// </summary>
    public static class ValidatorSeats
    {
        public const string Collection = "validator_seats";
        public const string SetsCollection = "validator_seat_sets";
        private const string SeededMarker = "#seeded";
        internal const string SeededMarkerForTests = SeededMarker;

        private static LiteDatabase Db => DbContext.DB_BtcAttest;
        private static ILiteCollection<ValidatorSeatRow> Rows(LiteDatabase? db) => (db ?? Db).GetCollection<ValidatorSeatRow>(Collection);
        private static ILiteCollection<SeatSetRow> Sets(LiteDatabase? db) => (db ?? Db).GetCollection<SeatSetRow>(SetsCollection);

        public static void EnsureIndexes(LiteDatabase db)
        {
            var rows = db.GetCollection<ValidatorSeatRow>(Collection);
            rows.EnsureIndex(x => x.State);
            rows.EnsureIndex(x => x.LastModifiedHeight);
            db.GetCollection<SeatSetRow>(SetsCollection).EnsureIndex(x => x.LastModifiedHeight);
        }

        /// <summary>Whether a row of these tables was written by a block above <paramref name="vfxHeight"/> (the rollback guard).</summary>
        public static bool ChangedAbove(long vfxHeight, LiteDatabase? db = null) =>
            Rows(db).Exists(x => x.LastModifiedHeight > vfxHeight) || Sets(db).Exists(x => x.LastModifiedHeight > vfxHeight);

        public static bool Active(long height) => height >= Globals.SeatPopulationHeight;

        /// <summary>
        /// The most seats P holds: the most holders a key may have (FrostDkgAttestation.MaxParticipants, 512). A ceremony
        /// takes every reachable seat, not only the 90% it needs, so with all of P online every seat is in it; above this no
        /// public vault key could be made or re-keyed. A full P takes a join only as a seat leaves; the queue keeps its order.
        /// Lowered in tests.
        /// </summary>
        public static int MaxSeats { get; internal set; } = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants;

        /// <summary>Whether <paramref name="height"/> is a change point.</summary>
        public static bool IsChangePoint(long height) =>
            Active(height) && Globals.SeatChangePointBlocks > 0 && (height - Globals.SeatPopulationHeight) % Globals.SeatChangePointBlocks == 0;

        /// <summary>The last change point at or below <paramref name="height"/>; -1 below the first.</summary>
        public static long ChangePointAtOrBelow(long height) =>
            !Active(height) || Globals.SeatChangePointBlocks <= 0 ? -1
            : Globals.SeatPopulationHeight + (height - Globals.SeatPopulationHeight) / Globals.SeatChangePointBlocks * Globals.SeatChangePointBlocks;

        /// <summary>
        /// How many seats may enter at one change point when P has <paramref name="n"/> seats: N divided by ten times the
        /// most change points a join window can hold, rounded down, and at least one. So the joins inside any
        /// <see cref="Globals.SeatJoinWindowBlocks"/> blocks are at most a tenth of N (or one a change point, for a set too
        /// small for a tenth to be a whole seat).
        /// </summary>
        public static int JoinsAt(int n) => Math.Max(1, n / (10 * ChangePointsPerJoinWindow));

        /// <summary>
        /// How many requests to leave are served at one change point when P has <paramref name="n"/> seats: a hundredth of N in
        /// any <see cref="Globals.SeatLeaveWindowBlocks"/> blocks, rounded down, and at least one a change point.
        /// </summary>
        public static int LeavesAt(int n) => Math.Max(1, n / (100 * ChangePointsPer(Globals.SeatLeaveWindowBlocks)));

        private static int ChangePointsPer(long window) =>
            Globals.SeatChangePointBlocks <= 0 ? 1 : (int)Math.Max(1, (window + Globals.SeatChangePointBlocks - 1) / Globals.SeatChangePointBlocks);

        /// <summary>
        /// Whether an exit mined at <paramref name="height"/> from <paramref name="address"/> is a seat's request to leave, served
        /// at the pace, and not an exit at once: the address is a seat (or a suspended seat) with no request open.
        /// </summary>
        public static bool TakesExitAsRequest(string? address, long height, LiteDatabase? db = null) =>
            Active(height) && Row(address, db) is { } row && (row.State == SeatState.Seat || row.State == SeatState.Suspended) && row.LeaveRequestedAtHeight == 0;

        /// <summary>Why an exit mined at <paramref name="height"/> is refused by the seats, or null: a request to leave is made once.</summary>
        /// <summary>
        /// Blocks a seat that asked to leave waits, at most, for its keys to be migrated (Globals.MigrateFirstHeight): past
        /// them its exit point is served at the pace whatever it still holds (ceremonies refused or stalled), and the
        /// bond's hold covers what is left.
        /// </summary>
        public const long MigrateFirstMaxBlocks = 29_400;

        /// <summary>Whether a seat that asked to leave migrates first at <paramref name="height"/>.</summary>
        public static bool MigratesFirst(long height) => Active(height) && height >= Globals.MigrateFirstHeight;

        /// <summary>
        /// From Globals.MigrateFirstHeight, the seats (or suspended seats) that asked to leave by a block below
        /// <paramref name="height"/> and are not out yet: their keys are migrated without them and they take part in no
        /// new key. Read from the state the block before left, so block validation and apply agree. Empty below the height.
        /// </summary>
        public static HashSet<string> Leaving(long height, LiteDatabase? db = null)
        {
            var leaving = new HashSet<string>(StringComparer.Ordinal);
            if (!MigratesFirst(height)) return leaving;
            foreach (var row in Rows(db).Find(r => r.State == SeatState.Seat || r.State == SeatState.Suspended))
                if (row.LeaveRequestedAtHeight > 0 && row.LeaveRequestedAtHeight < height) leaving.Add(row.Address);
            // A request served at this change point (OnBlockStart, before the block's transactions) is cleared by then, while
            // the set in force for the block still holds the seat: it is still leaving for this block, as block validation saw
            // it from the parent's state, so a ceremony judged here is judged alike at both.
            foreach (var row in Rows(db).Find(r => r.ExitPointHeight == height))
                leaving.Add(row.Address);
            return leaving;
        }

        public static string? ExitRefusal(string? address, long height, LiteDatabase? db = null) =>
            Active(height) && Row(address, db) is { LeaveRequestedAtHeight: > 0 } row
                ? $"This validator asked to leave at block {row.LeaveRequestedAtHeight}: the request cannot be repeated or withdrawn, and is served in order at the next change points."
                : null;

        /// <summary>Records a seat's request to leave P, mined at <paramref name="height"/> (an exit, or a declaration of S3C).</summary>
        public static void RequestLeave(string address, long height, bool toS3C, LiteDatabase? db = null)
        {
            var row = Row(address, db);
            if (row == null || row.LeaveRequestedAtHeight != 0) return;
            row.LeaveRequestedAtHeight = height;
            row.LeaveToS3C = toS3C;
            Save(row, db);
        }

        /// <summary>The most change points any <see cref="Globals.SeatJoinWindowBlocks"/> consecutive blocks can hold.</summary>
        public static int ChangePointsPerJoinWindow =>
            Globals.SeatChangePointBlocks <= 0 ? 1 : (int)Math.Max(1, (Globals.SeatJoinWindowBlocks + Globals.SeatChangePointBlocks - 1) / Globals.SeatChangePointBlocks);

        public static ValidatorSeatRow? Row(string? address, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(address) || address == SeededMarker || (db == null && Db == null)) return null;
            var row = Rows(db).FindById(address);
            return row != null && string.Equals(row.Address, address, StringComparison.Ordinal) ? row : null;
        }

        /// <summary>Every seat row (the seeding marker left out), for read-only figures.</summary>
        public static IEnumerable<ValidatorSeatRow> AllRows(LiteDatabase? db = null) =>
            (db == null && Db == null) ? Enumerable.Empty<ValidatorSeatRow>() : Rows(db).FindAll().Where(r => r.Address != SeededMarker);

        /// <summary>
        /// A seat outside P that the Base list keeps (BaseSignerSetPolicy.TargetV6, from Globals.BaseListReferenceRuleHeight):
        /// one an outage suspended (finality, or the attestation outage), or one on its way back into P (queued, returning).
        /// Never an S3C seat. From Globals.OutageRowsBoundHeight an attestation outage keeps it only for the suspension it is in.
        /// From Globals.SeatReturnsUnpacedHeight only one an outage suspended: a returning seat is in P at the change point it
        /// comes back at, and one that waits (P is full, or it is past its exit clock) is off the target as it is out of P. Kept
        /// while it waited, one suspended for its own silence gave its party more seats on the list than it had in P.
        /// </summary>
        internal static bool KeptOnBaseListOutsideP(ValidatorSeatRow r, long height, LiteDatabase? db = null) =>
            !r.IsS3C
            && ((r.State == SeatState.Suspended && (r.SuspendedForFinality || OutageSuspended(r, height, db)))
                || (r.State == SeatState.Queued && r.Returning && height < Globals.SeatReturnsUnpacedHeight));

        /// <summary>
        /// A suspended seat that has shown life since its suspension and has not asked to leave: on its way back, as a rule at
        /// the next change point. Also one that waits its turn in the queue, its bond not exited (from the queue that is at once).
        /// </summary>
        internal static bool ComesBack(ValidatorSeatRow r) =>
            (r.State == SeatState.Suspended && r.LeaveRequestedAtHeight == 0 && r.LastSignOfLifeHeight >= r.SuspendedAtHeight)
            || (r.State == SeatState.Queued && r.Returning && ValidatorBond.Row(r.Address) is { ExitHeight: 0 });

        private static bool OutageSuspended(ValidatorSeatRow r, long height, LiteDatabase? db) =>
            VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.RowsBound(height)
                ? VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.SuspendedAt(r.Address, r.SuspendedAtHeight, db)
                : VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.IsSuspended(r.Address, db);

        /// <summary>From Globals.OutageRowsBoundHeight a seat leaving its suspension takes its attestation-outage record with it.</summary>
        private static void ForgetOutage(ValidatorSeatRow row, long height, LiteDatabase? db)
        {
            if (VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.RowsBound(height))
                VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.Forget(row.Address, db);
        }

        private static void Save(ValidatorSeatRow row, LiteDatabase? db)
        {
            row.LastModifiedHeight = StateWriteContext.WriteHeight;
            Rows(db).Upsert(row);
        }

        /// <summary>The set stored at the change point <paramref name="changePoint"/>, or null.</summary>
        public static SeatSetRow? SetAt(long changePoint, LiteDatabase? db = null) =>
            changePoint < 0 || (db == null && Db == null) ? null : Sets(db).FindById(changePoint);

        /// <summary>
        /// P in force for a block at <paramref name="height"/>: the set stored at the last change point below it. A block
        /// is judged before it is applied, so the set taken at its own block start (if it is a change point) governs the
        /// blocks after it, never itself. Null before the first set.
        /// </summary>
        public static SeatSetRow? SetInForceAt(long height, LiteDatabase? db = null) => SetAt(ChangePointAtOrBelow(height - 1), db);

        /// <summary>
        /// The seats a final checkpoint at <paramref name="checkpointHeight"/> hands to the links from it (Finality.VotersFor):
        /// the set in force at the checkpoint, or the first set when the checkpoint is the seats' first change point. That is
        /// the finality gate on a network that starts the seats and finality at one height, where no set is in force at the
        /// gate itself and the first link would otherwise have no voters at all. Null below the seats.
        /// </summary>
        public static SeatSetRow? SetForCheckpoint(long checkpointHeight, LiteDatabase? db = null) =>
            SetInForceAt(checkpointHeight, db) ?? (checkpointHeight == Globals.SeatPopulationHeight ? SetAt(checkpointHeight, db) : null);

        /// <summary>
        /// Whether key ceremonies are stopped for a block at <paramref name="height"/>: P in force is below 90% of its
        /// reference count. False before the first set. From Globals.CeremonyStopCountsLeavingHeight, for a new vault's key
        /// (<paramref name="countLeaving"/>), the seats that asked to leave (<see cref="Leaving"/>) count as gone: they take
        /// part in no new key, and participation is counted against the seats that stay, so counted as present they let a
        /// small part of P make a key while many seats waited to leave. A re-key is not judged so: it moves keys off the
        /// seats that are leaving.
        /// </summary>
        public static bool CeremoniesStoppedAt(long height, LiteDatabase? db = null, bool countLeaving = false)
        {
            var set = SetInForceAt(height, db);
            if (set == null) return false;
            long present = set.Members.Count;
            if (countLeaving && height >= Globals.CeremonyStopCountsLeavingHeight)
            {
                var leaving = Leaving(height, db);
                present -= set.Members.Count(leaving.Contains);
            }
            return present * 10 < (long)set.Reference * 9;
        }

        /// <summary>Whether <paramref name="address"/> is a seat for a block at <paramref name="height"/>.</summary>
        public static bool IsSeatAt(string? address, long height, LiteDatabase? db = null) =>
            !string.IsNullOrEmpty(address) && (SetInForceAt(height, db)?.Members.BinarySearch(address, StringComparer.Ordinal) ?? -1) >= 0;

        /// <summary>
        /// The seats in force for a block at <paramref name="height"/> that count as online for the public vault keys they hold
        /// (BtcVaultKeys), whatever heartbeats blocks carried: all but those found silent at the set's change point
        /// (<see cref="SeatSetRow.SilentMembers"/>) with no sign of life on chain since. Read as the block before left the seats, so
        /// validation and apply agree. Null before the first set taken from Globals.KeyHoldersBySeatHeight.
        /// </summary>
        public static HashSet<string>? HeardFrom(long height, LiteDatabase? db = null)
        {
            var set = SetInForceAt(height, db);
            if (set?.SilentMembers == null) return null;
            var heard = new HashSet<string>(set.Members, StringComparer.Ordinal);
            heard.ExceptWith(set.SilentMembers.Where(a => Row(a, db) is not { } row || !(SignOfLifeBefore(row, height) >= set.ChangePointHeight)));
            return heard;
        }

        // ── Block application ───────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Before a block's transactions, after the bonds' own block step. At a change point the seats are judged and P is
        /// stored; at the first change point the first P is seeded.
        /// </summary>
        public static void OnBlockStart(long height, LiteDatabase? db = null)
        {
            if (!IsChangePoint(height)) return;
            // No catch: these rows are consensus state (as the bonds are). A failure fails the block's application.
            var marker = Rows(db).FindById(SeededMarker);
            if (marker == null)
            {
                if (height != Globals.SeatPopulationHeight)
                    throw new NodeStateFaultException($"the seats start at block {Globals.SeatPopulationHeight} and this node's state has none at block {height}: it was built without them and must be rebuilt from the chain");
                Seed(height, db);
                // The first set is the seeded seats alone: nobody enters from the queue at the start, or a bond funded after
                // the anchor would sit in the first set.
                Step(height, db, admit: false);
                return;
            }
            Step(height, db, admit: true);
        }

        /// <summary>The first P (see the class summary), and a row for every validator seen recently.</summary>
        private static void Seed(long height, LiteDatabase? db)
        {
            // The registry's window counts both ends; a sign of life is one in the SeatSignOfLifeBlocks blocks before this one.
            var seen = VBTCValidatorRegistry.GetValidatorsSeenWithin(height - 1, (int)Globals.SeatSignOfLifeBlocks)
                .Where(v => !string.IsNullOrEmpty(v.ValidatorAddress) && HasSignOfLife(v.LastHeartbeatBlock, height))
                .GroupBy(v => v.ValidatorAddress, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.LastHeartbeatBlock).First(), StringComparer.Ordinal);
            var seated = 0;
            var qualified = new List<(ValidatorSeatRow Row, ValidatorBondRow Bond)>();
            foreach (var address in seen.Keys.OrderBy(a => a, StringComparer.Ordinal))
            {
                var v = seen[address];
                var bond = ValidatorBond.Row(address, db);
                var row = new ValidatorSeatRow { Address = address, LastSignOfLifeHeight = v.LastHeartbeatBlock, IsS3C = v.IsS3C };
                if (Qualifies(bond, row, height) && bond!.FundedSinceHeight <= Globals.SeatAnchorHeight) qualified.Add((row, bond));
                else Save(row, db);
            }
            // At most MaxSeats, the longest aged first (then by address); the rest queue at the next change point.
            foreach (var (row, bond) in qualified.OrderBy(q => AgedAt(q.Bond, height)).ThenBy(q => q.Row.Address, StringComparer.Ordinal))
            {
                if (seated < MaxSeats)
                {
                    row.State = SeatState.Seat;
                    row.EnteredAtHeight = height;
                    row.AgedAtHeight = AgedAt(bond, height);
                    row.BondFundedSinceHeight = bond.FundedSinceHeight;
                    seated++;
                }
                Save(row, db);
            }
            Save(new ValidatorSeatRow { Address = SeededMarker, EnteredAtHeight = height }, db);
            LogUtility.Log($"Seats start at block {height}: {seated} seat(s) from the bonds funded by block {Globals.SeatAnchorHeight}, out of {seen.Count} validator(s) seen in the {Globals.SeatSignOfLifeBlocks} blocks before it.", "ValidatorSeats.Seed()");
        }

        /// <summary>
        /// One change point: seats that left are out, qualified addresses queue, the queue's head enters, P is stored. From
        /// Globals.SlashBurnHeight an address whose bond was slashed by a block below the change point is ejected here, at the
        /// first change point after its slash: out of P and out of the queue, outside the leave pace, and the reference drops
        /// by it at once.
        /// </summary>
        private static void Step(long height, LiteDatabase? db, bool admit)
        {
            var rows = Rows(db).FindAll().Where(r => r.Address != SeededMarker).OrderBy(r => r.Address, StringComparer.Ordinal).ToList();
            // From the finality enforce height: when finality has stalled long enough, the last final checkpoint's epoch. From
            // Globals.TrustModelRepairHeight only while some seat's vote is counted since then: the rule lets the seats still
            // voting finalize without the rest. When no vote counts at all (no voters, every vote kept out, a fault every node
            // shares) it would suspend every seat at once and leave P empty, with nobody left to finalize, elect or sign.
            var outage = Finality.OutageSince(height, db);
            if (outage is long stalledSince && height >= Globals.TrustModelRepairHeight && !Finality.SomeVoteCountedSince(stalledSince, db))
                outage = null;
            // From AttestationOutageSuspendHeight: an attestation outage (a stalled Bitcoin report on the attested state as it
            // still stands, old enough) and the seats with a signature on one of its stalled reports. Nobody is suspended for it
            // when fewer than the least signer set took part: a fault every node shares must not empty P.
            var attestationOutage = VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.At(height, db);
            if (attestationOutage != null
                && rows.Count(r => r.State == SeatState.Seat && attestationOutage.TookPart.Contains(r.Address)) < VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.MinSigners)
                attestationOutage = null;
            // From SeatRollCallHeight: whom more than half of the reference named, and who a finality outage can suspend at all (a
            // seat back in P since the last final checkpoint is no voter yet, so that it did not vote says nothing; nor does it of one
            // that got its vote within the checkpoints judged, after a whole exit time without a final one: Finality.VotersAsOf).
            var named = SeatRollCall.Active(height)
                ? SeatRollCall.NamedAt(height, rows.Where(r => r.State == SeatState.Seat && r.RollCallFor == height && HoldsItsSeat(r, ValidatorBond.Row(r.Address, db), height)), db) : null;
            var voting = named != null && outage != null ? new Finality.VotingLook(Finality.NewestDueTarget(height), db) : null;
            var voters = voting != null && Finality.LastJustified(db) is { } justified
                ? new HashSet<string>(Finality.VotersFor(justified.Epoch, voting.Oldest, db, height), StringComparer.Ordinal) : null;
            bool Silent(ValidatorSeatRow row) => QuietAt(row, height) && (named == null || named.Silent.Contains(row.Address));
            bool StoppedVoting(ValidatorSeatRow row, long lastFinal) => named == null ? !Finality.VotedSince(row.Address, lastFinal, db)
                : named.NotVoting.Contains(row.Address) && voters?.Contains(row.Address) == true && voting?.VotesRegularly(row.Address) == false;
            var n = rows.Count(r => r.State == SeatState.Seat);
            // Those in the reference count (CountsInReference) ejected here.
            var ejected = 0;

            foreach (var row in rows)
            {
                var bond = ValidatorBond.Row(row.Address, db);
                switch (row.State)
                {
                    case SeatState.Seat:
                    case SeatState.Queued:
                    case SeatState.Suspended:
                        if (!HoldsItsSeat(row, bond, height))
                        {
                            // Judged as the last change point left the row, as the reference it lowers was.
                            if (Ejected(bond, height) && CountsInReference(row, height - Globals.SeatChangePointBlocks)) ejected++;
                            // It left for good (its bond exited or was slashed, or it declared S3C): out, and off the reference.
                            row.State = SeatState.Out;
                            row.Returning = false;
                            Save(row, db);
                            ForgetOutage(row, height, db);
                        }
                        else if (row.State == SeatState.Seat && Silent(row))
                        {
                            row.State = SeatState.Suspended;
                            row.SuspendedAtHeight = height;
                            row.SuspendedForFinality = false;
                            ClockAtSuspension(row, height, starts: true, backUntil: height);
                            Save(row, db);
                        }
                        else if (row.State == SeatState.Seat && outage is long lastFinal && StoppedVoting(row, lastFinal))
                        {
                            // Finality has stalled and this seat has not voted since: out of the voters until it shows life
                            // again, so the seats still voting can finalize (a third of P offline otherwise freezes it for
                            // the three days of the plain suspension). Nothing is burned; a sign of life brings it back.
                            row.State = SeatState.Suspended;
                            row.SuspendedAtHeight = height;
                            row.SuspendedForFinality = true;
                            // It starts no clock, but the time away that runs is moved on as at any other suspension.
                            ClockAtSuspension(row, height, starts: false, backUntil: height);
                            Save(row, db);
                        }
                        else if (row.State == SeatState.Seat && attestationOutage != null && !attestationOutage.TookPart.Contains(row.Address))
                        {
                            // Bitcoin attestation is out and this seat signed none of the stalled reports that show a report was
                            // ready: out of P until a report signature of its own is on chain again, so the seats that sign
                            // can make two thirds of it. Nothing is burned.
                            row.State = SeatState.Suspended;
                            row.SuspendedAtHeight = height;
                            row.SuspendedForFinality = false;
                            ClockAtSuspension(row, height, starts: true, backUntil: height);
                            Save(row, db);
                            VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.NoteSuspended(row.Address, height, db);
                        }
                        else if (row.State == SeatState.Suspended && row.LeaveRequestedAtHeight == 0 && row.LastSignOfLifeHeight >= row.SuspendedAtHeight
                                 && !VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.HeldBack(row.Address, row.SuspendedAtHeight, height, db))
                        {
                            // One suspended for an attestation outage needs a report signature on chain too, not a heartbeat alone.
                            VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.Forget(row.Address, db);
                            // A sign of life since the suspension: back as a join, in its place in the queue. One mined in the
                            // suspending block itself counts: the suspension is judged at that block's start, before its
                            // transactions.
                            row.State = SeatState.Queued;
                            row.QueuedAtHeight = height;
                            row.Returning = true;
                            Save(row, db);
                        }
                        else if (row.State == SeatState.Suspended && row.LeaveRequestedAtHeight == 0
                                 && (height - row.SuspendedAtHeight >= Globals.SeatSuspendedExitBlocks || ExitTimeUsedUp(row, height)))
                        {
                            // Silent this long after its suspension: treated as an exit, and only now off the reference. From
                            // the liveness height the time is counted from its first suspension when it returned since and was
                            // suspended again (ExitClockFromHeight): a later suspension does not push its exit back. From
                            // ExitClockTimeAwayHeight what it served in between is not counted (AwayClockFromHeight).
                            row.State = SeatState.Out;
                            Save(row, db);
                            ForgetOutage(row, height, db);
                        }
                        break;
                    case SeatState.Out:
                        if (Qualifies(bond, row, height) && HasSignOfLife(row.LastSignOfLifeHeight, height))
                        {
                            row.State = SeatState.Queued;
                            row.QueuedAtHeight = height;
                            row.AgedAtHeight = AgedAt(bond!, height, row);
                            row.BondFundedSinceHeight = bond!.FundedSinceHeight;
                            // Its clock from an earlier stint is kept: only a whole exit time served as a seat clears it. Cleared
                            // here, a seat could go out, queue again and go quiet once more on a fresh clock, and a few seats
                            // taking turns kept the reference above P, and ceremonies stopped, for good. Its time away is not
                            // kept once its stake was aged anew (a new bond, or public again after S3C): that age is no absence.
                            if (row.AwayClockFromHeight < Math.Max(bond.FundedSinceHeight, row.PublicSinceHeight)) row.AwayClockFromHeight = null;
                            Save(row, db);
                        }
                        break;
                }
            }

            // Requests to leave: a suspended seat's at once, the seats' in the order they were made, at the pace. From
            // Globals.MigrateFirstHeight a seat's request waits its turn until the seat holds no share of a key not yet swept
            // (its keys fell due without it), or MigrateFirstMaxBlocks after it asked; a request still migrating takes no
            // place in the pace. A suspended seat's request is still served at once, holding keys or not: held back, it would
            // stay in the reference (InReference) for up to MigrateFirstMaxBlocks and could keep ceremonies stopped, the very
            // re-keys that move its shares. It is gone from its keys already (Leaving, SeatRooms), and the bond's hold covers it.
            foreach (var row in rows.Where(r => r.LeaveRequestedAtHeight > 0 && r.State == SeatState.Suspended).ToList())
                Leave(row, height, db);
            var asking = rows.Where(r => r.LeaveRequestedAtHeight > 0 && r.State == SeatState.Seat).ToList();
            var unswept = MigratesFirst(height) && asking.Count > 0 ? VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.HoldersOfUnswept(asking.Select(r => r.Address).ToList(), db) : null;
            foreach (var row in asking
                         .Where(r => unswept == null || !unswept.Contains(r.Address) || height - r.LeaveRequestedAtHeight >= MigrateFirstMaxBlocks)
                         .OrderBy(r => r.LeaveRequestedAtHeight).ThenBy(r => r.Address, StringComparer.Ordinal)
                         .Take(LeavesAt(n)).ToList())
                Leave(row, height, db);
            // A request left over from a seat that is no longer one (its bond exited some other way) has nothing to serve.
            foreach (var row in rows.Where(r => r.LeaveRequestedAtHeight > 0 && r.State != SeatState.Seat && r.State != SeatState.Suspended).ToList())
            {
                row.LeaveRequestedAtHeight = 0;
                row.LeaveToS3C = false;
                Save(row, db);
            }

            // The queue's head enters, at the pace. An address enters only with a sign of life recent enough that it is not
            // suspended at the next change point for want of one: a stale entry is passed over and the next one taken. A
            // returning seat passed over is suspended again from here (it stays in the reference, and its silence counts to
            // an exit from here); any other stays queued, out of the reference, until a sign of life.
            // Every queued row is looked at, also once the pace is used up: a stale returning seat further back is suspended
            // again now, not left queued (and in the reference) until it reaches the head.
            var admitWindow = Math.Max(1, Globals.SeatSuspendBlocks - Globals.SeatChangePointBlocks);
            // ...and never past MaxSeats: a full P takes a join only as a seat leaves. From SeatReturnsUnpacedHeight a new seat
            // also leaves the suspended and returning seats their places: they come back without waiting for one.
            var joins = Math.Min(JoinsAt(n), Math.Max(0, MaxSeats - rows.Count(r => r.State == SeatState.Seat)));
            var seated = rows.Count(r => r.State == SeatState.Seat);
            var newSeats = 0;
            // From Globals.TrustModelRepairHeight a seat suspended for a finality outage comes back without the pace: it is still
            // in the reference count, so its return lets no new stake into P, and a finality outage suspends every seat that
            // could not vote at once (all of P when nobody could), which the pace would take a change point per seat to undo.
            // A seat suspended for its own silence, and every new seat, still take their turn; from SeatReturnsUnpacedHeight
            // only new seats do, and from ExitClockTimeAwayHeight the returning ones past their exit clocks.
            var repaired = height >= Globals.TrustModelRepairHeight;
            var returnsUnpaced = height >= Globals.SeatReturnsUnpacedHeight;
            // From SeatReturnsUnpacedHeight a return whose exit time has run is a new seat (below) before any place is given:
            // still counted in the reference while the seats ahead of it are judged, it kept a full P's free place from them
            // and then took it itself.
            foreach (var row in admit && returnsUnpaced ? rows.Where(r => r.State == SeatState.Queued && r.Returning && ExitTimeUsedUp(r, height)).ToList() : new List<ValidatorSeatRow>())
                JoinsAsNew(row);
            foreach (var row in admit ? InQueueOrder(rows, height).ToList() : new List<ValidatorSeatRow>())
            {
                // From the liveness height a returning seat's exit is counted from its first suspension, whatever it sent since:
                // a heartbeat now and then restarted the count, so seats coming back and going quiet again kept the reference
                // up, and ceremonies stopped, for good. Once that time has run it is off the reference and joins as a new seat,
                // at the pace; going quiet in the queue then leaves it queued, not suspended back in. Its clock is kept (only a
                // whole exit time served as a seat clears it): suspended again once it has entered, it is out at the next change
                // point, so seats taking turns through the queue do not each buy another exit time in the reference. From
                // ExitClockTimeAwayHeight it joins as a new seat only once it has been away that long; until then it is off the
                // reference and at the pace all the same (ExitClockPassed), but still a seat on its way back.
                if (row.Returning && ExitTimeUsedUp(row, height)) JoinsAsNew(row);
                if (!HasSignOfLife(row.LastSignOfLifeHeight, height, admitWindow))
                {
                    if (row.Returning)
                    {
                        // From the liveness height the exit clock keeps counting from the first suspension (a finality outage's
                        // started none, so it starts here).
                        if (height >= Globals.CeremonyLivenessHeight) row.ExitClockFromHeight ??= row.SuspendedForFinality ? height : row.SuspendedAtHeight;
                        ClockAtSuspension(row, height, starts: true, backUntil: row.LastSignOfLifeHeight);
                        row.State = SeatState.Suspended;
                        row.SuspendedAtHeight = height;
                        row.Returning = false;
                        // Suspended again for its own silence, not the outage: it returns at the pace from here.
                        if (repaired) row.SuspendedForFinality = false;
                        Save(row, db);
                    }
                    continue;
                }
                // From KeptSeatsHoldJoinsHeight a new seat waits while the Base list keeps a seat from outside P: taking its place
                // put one more address on the list than the reference counts, and a coalition just under a third of P reached
                // the contract's veto. A seat on its way back still enters, and with it the hold ends. So it does for a kept seat
                // the reference no longer counts: new seats do not wait for one past its exit clock.
                if (!row.Returning && height >= Globals.KeptSeatsHoldJoinsHeight
                    && rows.Any(r => r.State != SeatState.Seat && CountsInReference(r, height) && KeptOnBaseListOutsideP(r, height, db))) continue;
                // One past its exit clock takes its turn like a new seat, as it did when that clock put it out, so the ceremony stop is
                // not drawn out by seats that take turns to be away; but its place in a full P is kept for it.
                var outsideThePace = row.Returning && !ExitClockPassed(row, height) && (returnsUnpaced || (repaired && row.SuspendedForFinality));
                if (outsideThePace ? seated >= MaxSeats : joins == 0 || (returnsUnpaced && !row.Returning ? rows.Count(InReference) : seated) >= MaxSeats) continue;
                // A returning seat is counted already. From ClockedReturnReferenceHeight so is one coming back on its running exit
                // clock: it is in the reference while it sits in P, and raising it as a new seat let seats taking turns through
                // the queue hold the reference above P for good.
                if (!row.Returning && !(height >= Globals.ClockedReturnReferenceHeight && row.ExitClockFromHeight != null)) newSeats++;
                row.State = SeatState.Seat;
                row.EnteredAtHeight = height;
                row.Returning = false;
                Save(row, db);
                seated++;
                if (!outsideThePace) joins--;
            }

            void JoinsAsNew(ValidatorSeatRow row)
            {
                row.Returning = false;
                row.SuspendedForFinality = false;
                Save(row, db);
            }

            // A seat that has served a whole exit time since it entered earns a fresh clock: only service clears it, so seats
            // taking turns in P do not reset theirs.
            if (height >= Globals.CeremonyLivenessHeight)
                foreach (var row in rows.Where(r => r.State == SeatState.Seat && r.ExitClockFromHeight != null && height - r.EnteredAtHeight >= Globals.SeatSuspendedExitBlocks).ToList())
                {
                    row.ExitClockFromHeight = null;
                    row.AwayClockFromHeight = null;
                    Save(row, db);
                }

            var members = rows.Where(r => r.State == SeatState.Seat).Select(r => r.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            // The reference falls only at the pace: by at most LeavesAt(n) a change point from the last set's, whatever took the
            // seats out (a request served, a suspended seat's exit served at once, a long silence, a bond gone). Exits are still
            // served at once; only the count the ceremony stop compares against keeps them until their turn. A new seat raises it
            // at once, the carried count too, so a join does not hide an exit still waiting its turn. An ejection lowers it at
            // once, outside the pace (0 below Globals.SlashBurnHeight): previous - LeavesAt(n) + new seats - ejected.
            // From ExitClockTimeAwayHeight a seat outside P past its exit clock may still have its seat, and is left out here all the same.
            var counted = rows.Count(r => CountsInReference(r, height));
            var previous = SetInForceAt(height, db);
            var reference = Math.Max(counted, (previous?.Reference ?? 0) - LeavesAt(n) + newSeats - ejected);
            List<string>? addresses = null;
            if (SeatRollCall.Active(height))
            {
                if (previous?.MemberAddresses == null) ReadAddresses(rows, height, db);
                var byAddress = rows.Where(r => r.State == SeatState.Seat).ToDictionary(r => r.Address, r => r.LastIPAddress ?? "", StringComparer.Ordinal);
                addresses = members.Select(m => byAddress[m]).ToList();
            }
            var silent = height >= Globals.KeyHoldersBySeatHeight && named != null ? SilentForTheirKeys(rows, named, previous, height) : null;
            Sets(db).Upsert(new SeatSetRow { ChangePointHeight = height, Members = members, Reference = reference, MemberAddresses = addresses, SilentMembers = silent, LastModifiedHeight = StateWriteContext.WriteHeight });
        }

        /// <summary>
        /// At the first set taken from Globals.SeatRollCallHeight: the last address each row announced before the height, but for one
        /// that is out and cannot enter P without another heartbeat. Read from the blocks, the newest first, further back than a
        /// sign of life counts for: a carried vote is one too, so a row may have none of its own heartbeats there, and this block's
        /// may bring back one suspended just now. Every row has a registration or heartbeat in the blocks the first seats were read
        /// from, or later.
        /// </summary>
        private static void ReadAddresses(List<ValidatorSeatRow> rows, long height, LiteDatabase? db)
        {
            var missing = rows.Where(r => r.LastIPAddress == null && (r.State != SeatState.Out || HasSignOfLife(r.LastSignOfLifeHeight, height)))
                .ToDictionary(r => r.Address, StringComparer.Ordinal);
            var oldest = Math.Max(0, Globals.SeatPopulationHeight - Globals.SeatSignOfLifeBlocks);
            // Ten blocks a query, read forward: a query keeps the pages it read until it ends (a gigabyte for a thousand full
            // blocks), and one that reads backward looks for its first block from the end of the index.
            for (var to = height - 1; to >= oldest && missing.Count > 0; to -= 10)
            {
                var last = new Dictionary<string, string?>(StringComparer.Ordinal);                    // null: it asked to leave, no candidate
                foreach (var block in BlockchainData.GetBlocks().Query().Where(DbQuery.Between(nameof(Block.Height), Math.Max(oldest, to - 9), to)).OrderBy(b => b.Height).ToEnumerable())
                    foreach (var tx in block.Transactions ?? new List<Transaction>())
                    {
                        if (!missing.ContainsKey(tx.FromAddress ?? "")) continue;
                        if (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT) last[tx.FromAddress!] = null;
                        else if (tx.TransactionType is TransactionType.VBTC_V2_VALIDATOR_REGISTER or TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT
                                 && SeatRollCall.AnnouncedAddress(tx.Data, block.Height) is { } ip) last[tx.FromAddress!] = ip;
                    }
                foreach (var (address, ip) in last)
                {
                    if (ip != null)
                    {
                        missing[address].LastIPAddress = ip;
                        Save(missing[address], db);
                    }
                    missing.Remove(address);
                }
            }
        }

        /// <summary>
        /// The queue in the order the change point at <paramref name="height"/> serves it. From Globals.SeatReturnsUnpacedHeight:
        /// the returning seats, which take no place in the pace, then the new ones in the order they queued (then by age and
        /// address). A seat past its exit clock is one of the latter. In the order they queued, nobody who queues later, with an
        /// older bond or by falling silent and coming back, goes ahead of a seat that is waiting.
        /// </summary>
        public static IEnumerable<ValidatorSeatRow> InQueueOrder(IEnumerable<ValidatorSeatRow> rows, long height)
        {
            var queued = rows.Where(r => r.State == SeatState.Queued);
            if (height >= Globals.SeatReturnsUnpacedHeight)
                return queued.OrderBy(r => !r.Returning || ExitClockPassed(r, height)).ThenBy(r => r.QueuedAtHeight)
                    .ThenBy(r => r.AgedAtHeight).ThenBy(r => r.Address, StringComparer.Ordinal);
            // From KeptSeatsHoldJoinsHeight the seats on their way back go first: a new seat held for a kept one is
            // then judged after every kept seat that comes back at this change point, not passed over for it. From
            // ExitClockTimeAwayHeight one past its exit clock goes with the new ones.
            var returnsFirst = height >= Globals.KeptSeatsHoldJoinsHeight;
            return queued.OrderBy(r => returnsFirst && (!r.Returning || (CountsTimeAway(height) && ExitClockPassed(r, height)))).ThenBy(r => r.AgedAtHeight).ThenBy(r => r.Address, StringComparer.Ordinal);
        }

        /// <summary>
        /// A request to leave served at <paramref name="height"/>, its exit point: the address is out of P, and an exit unlocks
        /// the bond ValidatorBond.WaitAfter this block (from Globals.SlashBurnHeight the hold), its roles ending here. A
        /// declaration of S3C keeps the bond: the address goes on as an S3C validator.
        /// </summary>
        private static void Leave(ValidatorSeatRow row, long height, LiteDatabase? db)
        {
            row.State = SeatState.Out;
            row.Returning = false;
            row.ExitPointHeight = height;
            if (row.LeaveToS3C) row.IsS3C = true;
            else ValidatorBond.RecordExitPoint(row.Address, height, db);
            row.LeaveRequestedAtHeight = 0;
            row.LeaveToS3C = false;
            Save(row, db);
            ForgetOutage(row, height, db);
        }

        /// <summary>From the finality enforce height a carried finality vote is a sign of life for its voter (Finality.Apply).</summary>
        public static void NoteSignOfLife(string address, long height, LiteDatabase? db = null)
        {
            if (!Active(height) || string.IsNullOrEmpty(address)) return;
            var row = Row(address, db);
            if (row == null || row.LastSignOfLifeHeight >= height) return;
            RaiseSignOfLife(row, height, isNew: false);
            Save(row, db);
        }

        /// <summary>Raises a row's sign of life to <paramref name="height"/>, keeping from Globals.SweepAndStepAgreeHeight what it was before.</summary>
        private static void RaiseSignOfLife(ValidatorSeatRow row, long height, bool isNew)
        {
            if (row.LastSignOfLifeHeight >= height) return;
            if (height >= Globals.SweepAndStepAgreeHeight) row.PriorSignOfLifeHeight = isNew ? -1 : row.LastSignOfLifeHeight;
            row.LastSignOfLifeHeight = height;
        }

        /// <summary>
        /// A row's last sign of life as the block at <paramref name="height"/> found it, before its own transactions: what
        /// block validation reads from the parent's state. Null when the address had no row then.
        /// </summary>
        public static long? SignOfLifeBefore(ValidatorSeatRow row, long height) =>
            row.LastSignOfLifeHeight < height ? row.LastSignOfLifeHeight
            : row.PriorSignOfLifeHeight is { } prior ? (prior < 0 ? null : prior) : row.LastSignOfLifeHeight;

        /// <summary>A mined registration or heartbeat is a sign of life, and says whether its sender is S3C.</summary>
        public static void OnTransactionApplied(Transaction tx, long height, LiteDatabase? db = null)
        {
            if (tx == null || !Active(height) || string.IsNullOrEmpty(tx.FromAddress)) return;
            if (tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_REGISTER && tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) return;
            var existing = Row(tx.FromAddress, db);
            var row = existing ?? new ValidatorSeatRow { Address = tx.FromAddress };
            RaiseSignOfLife(row, height, isNew: existing == null);
            if (SeatRollCall.Active(height))
            {
                row.LastIPAddress = SeatRollCall.AnnouncedAddress(tx.Data, height) ?? row.LastIPAddress;
                if (SeatRollCall.ChangePointJudged(height) != null)
                {
                    // The last one before a change point is what the seat says there, also when it names nobody.
                    var said = SeatRollCall.Read(row.Address, tx.Data, height, db);
                    (row.RollCallFor, row.RollCallSilent, row.RollCallNotVoting) = (said?.ChangePoint, said?.Silent, said?.NotVoting);
                }
            }
            var isS3C = DeclaredS3C(tx.Data, height);
            Save(row, db);
            if (isS3C == true && !row.IsS3C && (row.State == SeatState.Seat || row.State == SeatState.Suspended))
                RequestLeave(row.Address, height, toS3C: true, db);   // a seat that declares S3C asks to leave P, at the pace
            else if (isS3C.HasValue && isS3C.Value != row.IsS3C)
            {
                row.IsS3C = isS3C.Value;                               // present only, as the registry reads it
                if (!row.IsS3C) row.PublicSinceHeight = height;        // public again: its age for a seat starts again
                if (row.State == SeatState.Queued)
                {
                    // Its place in the queue was for the status it had: it queues again, aged anew, if it qualifies.
                    row.State = SeatState.Out;
                    row.Returning = false;
                }
                Save(row, db);
            }
        }

        /// <summary>
        /// The IsS3C field of a registration or heartbeat mined at <paramref name="height"/>, read as consensus reads a
        /// transaction's Data; null when it is absent or not a boolean. The registry reads such data as saying nothing, and
        /// so does this.
        /// </summary>
        private static bool? DeclaredS3C(string? data, long height)
        {
            if (string.IsNullOrEmpty(data)) return null;
            try
            {
                var flag = ConsensusData.ParseObjectNoDates(data, height)["IsS3C"];
                // From the rule a JSON boolean only, which never throws; below it as it was read.
                return height >= Globals.CsReportV3RulesHeight ? ConsensusData.StrictBool(flag) : flag?.ToObject<bool?>();
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidCastException or FormatException or ArgumentException) { return null; }
        }

        /// <summary>
        /// The clocks of a seat suspended at <paramref name="height"/>, from Globals.CeremonyLivenessHeight: the exit clock runs on from
        /// an earlier suspension, or starts here, but not for a finality outage (<paramref name="starts"/> false). From
        /// Globals.ExitClockTimeAwayHeight its time away does too, moved on by the blocks it was back: from when it queued, a wait for
        /// its turn included, to <paramref name="backUntil"/> (this height, or in the queue its last sign of life).
        /// </summary>
        private static void ClockAtSuspension(ValidatorSeatRow row, long height, bool starts, long backUntil)
        {
            if (starts && height >= Globals.CeremonyLivenessHeight) row.ExitClockFromHeight ??= height;
            if (!CountsTimeAway(height)) return;
            if (row.AwayClockFromHeight is long from) row.AwayClockFromHeight = from + Math.Max(0, backUntil - row.QueuedAtHeight);
            else if (starts) row.AwayClockFromHeight = height;
        }

        private static bool CountsTimeAway(long height) => height >= Globals.CeremonyLivenessHeight && height >= Globals.ExitClockTimeAwayHeight;

        private static bool RanOut(long? clock, long height) => clock is long from && height - from >= Globals.SeatSuspendedExitBlocks;

        /// <summary>From Globals.CeremonyLivenessHeight: whether a whole exit time has run since the first suspension of a seat, by its exit clock.</summary>
        private static bool ExitClockPassed(ValidatorSeatRow row, long height) =>
            height >= Globals.CeremonyLivenessHeight && RanOut(row.ExitClockFromHeight, height);

        /// <summary>
        /// Whether a seat outside P has had its whole exit time: by its exit clock, and from Globals.ExitClockTimeAwayHeight by its time
        /// away, which stands still while it is back in the queue.
        /// </summary>
        private static bool ExitTimeUsedUp(ValidatorSeatRow row, long height) =>
            CountsTimeAway(height) ? RanOut(row.AwayClockFromHeight, row.State == SeatState.Queued ? row.QueuedAtHeight : height) : ExitClockPassed(row, height);

        // ── Rules ───────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>A registration or heartbeat at <paramref name="lastHeight"/> is a sign of life for the change point at <paramref name="height"/>: it is in the SeatSignOfLifeBlocks blocks before it.</summary>
        private static bool HasSignOfLife(long lastHeight, long height) => HasSignOfLife(lastHeight, height, Globals.SeatSignOfLifeBlocks);

        private static bool HasSignOfLife(long lastHeight, long height, long window) => lastHeight > 0 && height - lastHeight <= window;

        /// <summary>Whether blocks carried no sign of life of a seat for so long that the change point at <paramref name="height"/> may suspend it.</summary>
        internal static bool QuietAt(ValidatorSeatRow row, long height) => !HasSignOfLife(row.LastSignOfLifeHeight, height, Globals.SeatSuspendBlocks);

        /// <summary>
        /// Whether blocks carried no sign of life of a seat for so long before the change point at <paramref name="height"/> that it can
        /// be found silent there for the keys it holds (<see cref="SilentForTheirKeys"/>): as long as a validator stays in the
        /// registry without a heartbeat (two of its regular ones). Never below Globals.KeyHoldersBySeatHeight.
        /// </summary>
        internal static bool QuietForItsKeysAt(ValidatorSeatRow row, long height) =>
            height >= Globals.KeyHoldersBySeatHeight && !HasSignOfLife(row.LastSignOfLifeHeight, height, VBTCValidatorRegistry.SCAN_WINDOW);

        /// <summary>
        /// The seats the keys they hold do not count after the change point at <paramref name="height"/>, until a sign of life of
        /// theirs is in a block: those blocks carried none of (<see cref="QuietForItsKeysAt"/>) that
        /// <list type="bullet">
        /// <item>more than half of the reference named in the roll call, or</item>
        /// <item>were found silent at the change point before and have shown none since: a term whose roll calls blocks left out
        /// does not bring back one that is away, or</item>
        /// <item>come into P at this change point: nobody can name one that was not in the set before, and one last heard that long
        /// ago counted for no key until now, or</item>
        /// <item>more than a third of the reference named, when blocks show no more than half of it alive (<see cref="FewShowLife"/>):
        /// as few cannot be more than half. A block committee can bring that about by leaving messages out, so blocks alone
        /// never decide: dishonest seats, less than a third, cannot name anybody by themselves. With two thirds of the seats
        /// away nobody is named.</item>
        /// </list>
        /// They stay seats: this suspends nobody.
        /// </summary>
        private static List<string> SilentForTheirKeys(List<ValidatorSeatRow> rows, SeatRollCall.Named named, SeatSetRow? previous, long height)
        {
            var seats = rows.Where(r => r.State == SeatState.Seat).ToList();
            var names = previous != null && FewShowLife(previous, seats, height) ? named.SilentToMoreThanAThird : named.Silent;
            bool SilentSince(ValidatorSeatRow row) => previous?.SilentMembers?.Contains(row.Address) == true && row.LastSignOfLifeHeight < previous.ChangePointHeight;
            bool ComesIn(ValidatorSeatRow row) => previous != null && previous.Members.BinarySearch(row.Address, StringComparer.Ordinal) < 0;
            return seats.Where(r => QuietForItsKeysAt(r, height) && (names.Contains(r.Address) || SilentSince(r) || ComesIn(r))).Select(r => r.Address).ToList();
        }

        /// <summary>
        /// Whether the members of <paramref name="set"/> among <paramref name="seats"/> with a sign of life in the last 1,000 blocks
        /// before <paramref name="height"/> are no more than half of its reference: too few to name anybody by themselves, as far as
        /// blocks show.
        /// </summary>
        internal static bool FewShowLife(SeatSetRow set, IEnumerable<ValidatorSeatRow> seats, long height) =>
            seats.Count(r => HasSignOfLife(r.LastSignOfLifeHeight, height, VBTCValidatorRegistry.SCAN_WINDOW)
                && set.Members.BinarySearch(r.Address, StringComparer.Ordinal) >= 0) * 2 <= set.Reference;

        /// <summary>
        /// A bond that still holds a seat or a place in the queue at the change point <paramref name="height"/>: funded,
        /// unexited, public, and (from Globals.SlashBurnHeight) not slashed by a block below it.
        /// </summary>
        private static bool Holds(ValidatorBondRow? bond, ValidatorSeatRow row, long height) =>
            bond != null && !bond.Released && bond.ExitHeight == 0 && bond.FundedSinceHeight != 0 && !row.IsS3C && !Ejected(bond, height);

        /// <summary>Whether a row's bond still holds its seat or place in the queue at the change point <paramref name="height"/>, and is the one it was taken with.</summary>
        private static bool HoldsItsSeat(ValidatorSeatRow row, ValidatorBondRow? bond, long height) =>
            Holds(bond, row, height) && bond!.FundedSinceHeight == row.BondFundedSinceHeight;

        /// <summary>
        /// Whether the bond was slashed by a block below the change point <paramref name="height"/>, read from
        /// Globals.SlashBurnHeight: the address is ejected for good, never a seat or queued again.
        /// </summary>
        private static bool Ejected(ValidatorBondRow? bond, long height) =>
            ValidatorBond.BurnActive(height) && ValidatorBond.SlashedBefore(bond, height);

        /// <summary>
        /// Whether an address still has its seat, in P or not: a seat, a suspended seat, or one queued on its return. The reference
        /// counts these (<see cref="CountsInReference"/>).
        /// </summary>
        internal static bool InReference(ValidatorSeatRow row) =>
            row.State == SeatState.Seat || row.State == SeatState.Suspended || (row.State == SeatState.Queued && row.Returning);

        /// <summary>Whether an address lost its seat while it was suspended, not at its own request, and has shown no life since the suspension.</summary>
        internal static bool LostBySilence(ValidatorSeatRow row) =>
            row.State == SeatState.Out && row.SuspendedAtHeight > row.ExitPointHeight && row.LastSignOfLifeHeight < row.SuspendedAtHeight;

        /// <summary>
        /// Whether a row, as the change point <paramref name="height"/> leaves it, is in the count the ceremony stop compares P with
        /// (<see cref="SeatSetRow.Reference"/>): <see cref="InReference"/>, but from Globals.ExitClockTimeAwayHeight not a seat outside P
        /// that is past its exit clock, from the change point after its suspension: a seat the exit clock put out before that height.
        /// </summary>
        internal static bool CountsInReference(ValidatorSeatRow row, long height) =>
            InReference(row) && (row.State == SeatState.Seat || !CountsTimeAway(height) || !ExitClockPassed(row, height)
                // Suspended from P here, not in the queue: it entered no earlier than it last queued.
                || (row.State == SeatState.Suspended && row.SuspendedAtHeight == height && row.EnteredAtHeight >= row.QueuedAtHeight));

        /// <summary>
        /// The latest change point at which one of <paramref name="rows"/>, all of them seats (<see cref="InReference"/>), first became one with the
        /// bond it has. A return from a suspension is not the first time, though <see cref="ValidatorSeatRow.EnteredAtHeight"/> moves on with it: for a
        /// seat that was ever suspended the stored sets are read, from the first change point its stake was aged at. Each set is read once at the most.
        /// </summary>
        internal static long NewestFirstEntry(IReadOnlyCollection<ValidatorSeatRow> rows, LiteDatabase? db = null)
        {
            var newest = rows.Where(r => r.SuspendedAtHeight == 0).Select(r => r.EnteredAtHeight).DefaultIfEmpty(0).Max();
            static long Earliest(ValidatorSeatRow r) => ChangePointAtOrBelow(Math.Max(r.AgedAtHeight, Globals.SeatPopulationHeight) + Globals.SeatChangePointBlocks - 1);
            var returned = rows.Where(r => r.SuspendedAtHeight > 0 && r.EnteredAtHeight > newest).ToList();
            for (var at = 0L; returned.Count > 0; at += Globals.SeatChangePointBlocks)
            {
                at = Math.Max(at, returned.Min(Earliest));
                var set = SetAt(at, db) ?? throw new NodeStateFaultException($"this node does not have the seats of the change point {at}");
                if (returned.RemoveAll(r => at >= r.EnteredAtHeight || (at >= Earliest(r) && set.Members.BinarySearch(r.Address, StringComparer.Ordinal) >= 0)) > 0) newest = Math.Max(newest, at);
            }
            return newest;
        }

        /// <summary>A bond that may take a seat at <paramref name="height"/>: as <see cref="Holds"/>, and aged.</summary>
        private static bool Qualifies(ValidatorBondRow? bond, ValidatorSeatRow row, long height) =>
            Holds(bond, row, height) && height >= AgedAt(bond!, height, row);

        /// <summary>Whether an address has a seat it has not asked to leave, or may have one by <paramref name="height"/>: its bond holds and is aged by then.</summary>
        internal static bool MaySitBy(string address, long height) =>
            Row(address) is { LeaveRequestedAtHeight: 0 } row && Qualifies(ValidatorBond.Row(address), row, height);

        /// <summary>The block from which a bond's stake is aged for a seat, counting from a return to public if that is later.</summary>
        private static long AgedAt(ValidatorBondRow bond, long height, ValidatorSeatRow? row = null)
        {
            // The anchor credits only the current bond. A return from S3C still needs the full public wait. An anchor that is not
            // before the first seats credits nobody: every bond funded up to it would have a seat without waiting.
            var byAnchor = height >= Globals.SeatAnchorAgeHeight && Globals.SeatAnchorHeight < Globals.SeatPopulationHeight
                && bond.FundedSinceHeight <= Globals.SeatAnchorHeight;
            var aged = byAnchor ? bond.FundedSinceHeight : bond.FundedSinceHeight + Globals.SeatAgeBlocks;
            if (row is { PublicSinceHeight: > 0 }) return Math.Max(aged, row.PublicSinceHeight + Globals.SeatAgeBlocks);

            // Keep the old queue's floor on replay. A credited funding height can predate block zero.
            return row == null || byAnchor ? aged : Math.Max(0, aged);
        }

        // ── Node start ──────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// At node start: why these tables cannot be the ones the present settings build, or null. Past the start they must
        /// have been seeded at it; below it they must be empty (a release with an earlier start left them).
        /// </summary>
        public static string? BuiltUnderOtherSettings(long tipHeight, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return null;
            var marker = Rows(d).FindById(SeededMarker);
            if (tipHeight >= Globals.SeatPopulationHeight)
            {
                if (marker == null) return $"the seats start at block {Globals.SeatPopulationHeight} and this node's state (tip {tipHeight}) has none";
                if (marker.EnteredAtHeight != Globals.SeatPopulationHeight) return $"this node's seats were started at block {marker.EnteredAtHeight}; this release starts them at {Globals.SeatPopulationHeight}";
            }
            else if (marker != null || Sets(d).Count() > 0)
                return $"this node holds seats from block {marker?.EnteredAtHeight}, but this release starts them at {Globals.SeatPopulationHeight}";
            return null;
        }
    }
}
