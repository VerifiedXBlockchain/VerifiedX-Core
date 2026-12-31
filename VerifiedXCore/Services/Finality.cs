using LiteDB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>A finality vote carried in a block. The id is "target epoch|voter": one per voter and target.</summary>
    public sealed class FinalityVoteRow
    {
        [BsonId] public string Id { get; set; } = "";
        public string Voter { get; set; } = "";
        public long SourceEpoch { get; set; }
        public string SourceHash { get; set; } = "";
        public long TargetEpoch { get; set; }
        public string TargetHash { get; set; } = "";
        public string Commitment { get; set; } = "";
        public string Text { get; set; } = "";
        public string Signature { get; set; } = "";
        /// <summary>The vote's commitment is this node's state at the target: it counts. Otherwise it is kept, not counted.</summary>
        public bool Counted { get; set; }
        public long IncludedAtHeight { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// A checkpoint a release pins (Globals.PinnedCheckpoints): the canonical chain has <paramref name="Hash"/> at
    /// <paramref name="Height"/>. It is the one path that can supersede a final checkpoint: a node holding another block
    /// there may roll back below its final checkpoint to take the pinned one, and votes with target epochs from
    /// <paramref name="FirstPardonedEpoch"/> to <paramref name="LastPardonedEpoch"/> are never finality evidence.
    /// </summary>
    public sealed record PinnedCheckpoint(long Height, string Hash, long FirstPardonedEpoch, long LastPardonedEpoch);

    /// <summary>
    /// A recent final checkpoint a release carries (Globals.CheckpointPins): the block of the real chain at
    /// <paramref name="Height"/>. A node catching up, rebuilding or restoring cannot tell a fabricated chain with its own
    /// seats from the real one by votes alone; a chain without this block is not this network's.
    /// </summary>
    public sealed record CheckpointPin(long Height, string Hash);

    /// <summary>A checkpoint of this chain that is justified (and perhaps final). The id is its epoch.</summary>
    public sealed class FinalityCheckpointRow
    {
        [BsonId(false)] public long Epoch { get; set; }
        public string Hash { get; set; } = "";
        public bool Justified { get; set; }
        /// <summary>The source epoch of the link that justified it; its own epoch for the first checkpoint.</summary>
        public long JustifiedBySource { get; set; }
        public long JustifiedAtHeight { get; set; }
        public bool Final { get; set; }
        public long FinalAtHeight { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// Casper FFG over the seats (trust model item 10), from Globals.FinalityVoteHeight. A checkpoint is the block at every
    /// multiple of Globals.FinalityEpochBlocks. Seats vote links from a justified checkpoint (the source) to a later one
    /// (the target), signing the target's state commitment (FinalityVote, CheckpointCommitment); votes ride in sender-less
    /// FINALITY_VOTES transactions and are counted in chain state:
    /// <list type="bullet">
    /// <item>The voters of a link are the seats in force at the last final checkpoint at or below its source (at the seats'
    /// first change point, the first set: ValidatorSeats.SetForCheckpoint): the set changes for finality only through a
    /// final checkpoint, or once finality has stood still for a whole exit time (<see cref="VotersAsOf"/>; the new set decides
    /// after a change point interval more, <see cref="MayDecide"/>). A vote counts only
    /// from a voter whose bond holds at the target's height (anything counted can be slashed), and only when its commitment is this node's state at the target;
    /// the count needed stays ceil(2N/3) of all N voters.</item>
    /// <item>A link with that many counted votes justifies its target; when the target is the checkpoint right after the
    /// source, the source is final. The first checkpoint from the gate is justified and final by definition.</item>
    /// <item>A node whose state differs from what two thirds of the voters committed to stops (NodeStateFaultException):
    /// one voter with a wrong commitment costs only its own vote, while a node that diverged cannot go on quietly.</item>
    /// </list>
    /// Recorded only until Globals.FinalityEnforceHeight; <see cref="IsFinal"/> and <see cref="LastFinal"/> are the only
    /// readers of the outcome, and <see cref="SignedDateBefore"/> of the dates the validators signed with it.
    /// </summary>
    public static class Finality
    {
        public const string VotesCollection = "finality_votes";
        public const string CheckpointsCollection = "finality_checkpoints";

        private static ILiteCollection<FinalityVoteRow> Votes(LiteDatabase? db) => (db ?? BtcAttestStore.Db).GetCollection<FinalityVoteRow>(VotesCollection);
        private static ILiteCollection<FinalityCheckpointRow> Checkpoints(LiteDatabase? db) => (db ?? BtcAttestStore.Db).GetCollection<FinalityCheckpointRow>(CheckpointsCollection);

        public static bool Active(long height) => height >= Globals.FinalityVoteHeight;

        /// <summary>The first checkpoint's epoch from the gate.</summary>
        public static long FirstEpoch => Globals.FinalityEpochBlocks <= 0 || Globals.FinalityVoteHeight == long.MaxValue ? long.MaxValue
            : (Globals.FinalityVoteHeight + Globals.FinalityEpochBlocks - 1) / Globals.FinalityEpochBlocks;

        public static int Need(int voters) => Math.Max(1, (2 * voters + 2) / 3);

        /// <summary>The votes that decide from Globals.FinalityLeastVotesHeight (<see cref="QuorumFor"/>): two thirds of the voters, and no fewer than a third of the seats, rounded up.</summary>
        internal static int Need(int voters, int seats) => Math.Max(Need(voters), (seats + 2) / 3);

        public static void EnsureIndexes(LiteDatabase db)
        {
            var votes = db.GetCollection<FinalityVoteRow>(VotesCollection);
            votes.EnsureIndex(x => x.LastModifiedHeight);
            votes.EnsureIndex(x => x.TargetEpoch);
            var checkpoints = db.GetCollection<FinalityCheckpointRow>(CheckpointsCollection);
            checkpoints.EnsureIndex(x => x.LastModifiedHeight);
            // Without it the same query reads every checkpoint and gives the same row.
            try { checkpoints.EnsureIndex(FinalNewestIndexName, FinalNewestIndexExpression); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Final checkpoint index: {ex.Message}", "Finality.EnsureIndexes()"); }
        }

        /// <summary>
        /// The index on the final checkpoints, the newest first: the epoch below zero, null for one that is not final. Read
        /// forward, as the database looks for the start of a backward read from the end of the index, past every newer checkpoint.
        /// </summary>
        internal const string FinalNewestIndexExpression = "IIF($.Final = true, 0 - $._id, null)";
        internal const string FinalNewestIndexName = "FinalNewest";

        /// <summary>The newest final checkpoint in state at or below <paramref name="epoch"/>, or null: one row read, however many there are.</summary>
        private static FinalityCheckpointRow? NewestFinal(long epoch, LiteDatabase? db) =>
            Checkpoints(db).Query().Where(DbQuery.GTE(FinalNewestIndexExpression, -epoch))
                .OrderBy(BsonExpression.Create(FinalNewestIndexExpression)).Limit(1).FirstOrDefault();

        public static bool ChangedAbove(long vfxHeight, LiteDatabase? db = null) =>
            Votes(db).Exists(x => x.LastModifiedHeight > vfxHeight) || Checkpoints(db).Exists(x => x.LastModifiedHeight > vfxHeight);

        public static FinalityCheckpointRow? Checkpoint(long epoch, LiteDatabase? db = null) => Checkpoints(db).FindById(epoch);

        /// <summary>The newest justified checkpoint in state, or null. Read from the newest down, and a row is there only once it is justified.</summary>
        public static FinalityCheckpointRow? LastJustified(LiteDatabase? db = null) =>
            Checkpoints(db).Query().OrderByDescending(x => x.Epoch).ToEnumerable().FirstOrDefault(x => x.Justified);

        /// <summary>
        /// The date of the newest signed checkpoint dated <paramref name="seconds"/> or more before the newest signed one of all, both from Globals.SignedReserveWaitHeight on; null
        /// when there is none. Read from the state and the chain alone, so every node finds the same after a block.
        /// </summary>
        internal static long? SignedDateBefore(long seconds, LiteDatabase? db = null) => NodeStateFaultException.OnRead("the dates of the signed checkpoints", () =>
        {
            if (Globals.FinalityEpochBlocks <= 0 || Globals.SignedReserveWaitHeight == long.MaxValue || LastJustified(db) is not { } newest) return (long?)null;
            // The first checkpoint of all is signed by nobody.
            var first = Math.Max(FirstEpoch + 1, FinalityVote.EpochOf(Globals.SignedReserveWaitHeight + Globals.FinalityEpochBlocks - 1));
            long DateOf(long epoch) => BlockchainData.StoredBlockTimeAt(FinalityVote.HeightOf(epoch))
                ?? throw new NodeStateFaultException($"Checkpoint {FinalityVote.HeightOf(epoch)} of this chain is not held on this node.");
            var until = DateOf(newest.Epoch) - seconds;
            // The dates never fall with the height: from the newest back in doubling steps to one early enough, then the last of those.
            long early = newest.Epoch, late = early;
            for (long step = 1; DateOf(early) > until; step *= 2)
            {
                if (early <= first) return null;
                late = early;
                early = Math.Max(first, early - step);
            }
            while (late - early > 1)
            {
                var middle = early + (late - early) / 2;
                if (DateOf(middle) > until) late = middle;
                else early = middle;
            }
            var signed = Checkpoints(db).Query().Where(DbQuery.Between("_id", first, early)).OrderByDescending(x => x.Epoch).ToEnumerable().FirstOrDefault(x => x.Justified);
            return signed == null ? null : DateOf(signed.Epoch);
        });

        /// <summary>The newest final checkpoint in state, or null.</summary>
        public static FinalityCheckpointRow? LastFinal(LiteDatabase? db = null) => NewestFinal(long.MaxValue, db);

        /// <summary>Whether the block at <paramref name="height"/> of this chain is at or below its last final checkpoint.</summary>
        public static bool IsFinal(long height, LiteDatabase? db = null) =>
            LastFinal(db) is { } f && height <= FinalityVote.HeightOf(f.Epoch);

        /// <summary>
        /// The height through which this node holds its chain final, as <see cref="RollbackRefusal"/> reads it: the higher of
        /// the state's last final checkpoint and the node's mark of the highest it accepted; -1 for none. Null when the mark
        /// cannot be read (it may be the only record of a newer final checkpoint). Nothing rolls this node back below it,
        /// except a release's pinned checkpoint.
        /// </summary>
        public static long? FinalThrough(LiteDatabase? db = null)
        {
            if (AcceptedFinalHeight() is not long accepted) return null;
            var final = LastFinal(db);
            return Math.Max(final == null ? -1 : FinalityVote.HeightOf(final.Epoch), accepted);
        }

        /// <summary>Whether a block carried a vote of <paramref name="voter"/> for <paramref name="targetEpoch"/>.</summary>
        public static bool VoteCarried(long targetEpoch, string voter, LiteDatabase? db = null) =>
            Votes(db).FindById($"{targetEpoch}|{voter}") != null;

        /// <summary>
        /// Whether <paramref name="voter"/> is one of the voters of a link from <paramref name="sourceEpoch"/> to
        /// <paramref name="targetEpoch"/>, as <see cref="VotersFor"/> gives them. Asked of a vote before its signature is checked, so it
        /// reads the row of that one address, not of every voter. A node behind the target by a change point does not have its seats
        /// yet, and takes those it has.
        /// </summary>
        public static bool IsVoterOf(string voter, long sourceEpoch, long targetEpoch, LiteDatabase? db = null)
        {
            if (NewestFinal(sourceEpoch, db) is not { } final) return false;
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            var asOf = VotersAsOf(final.Epoch, targetEpoch);
            var set = ValidatorSeats.SetForCheckpoint(asOf == FinalityVote.HeightOf(final.Epoch) ? asOf : Math.Min(asOf, next), db);
            return set?.Members.BinarySearch(voter, StringComparer.Ordinal) >= 0 && !LeftOut(voter, next, db);
        }

        /// <summary>
        /// The block whose seats in force vote on a link to <paramref name="targetEpoch"/> while <paramref name="finalEpoch"/> is the last
        /// final checkpoint at or below its source: that checkpoint. For a target from Globals.FinalityVotersRenewedHeight on that is a whole
        /// exit time (Globals.SeatSuspendedExitBlocks) above it, the target itself. Seats that joined since, or were suspended then and
        /// are back, get a vote through a final checkpoint alone, so while finality stood still its voters could only get fewer, and with
        /// too few left it stood still for good, however many seats were here.
        /// <para>Read from the target and not from the block that carries the votes: however late a vote is carried, it is judged by the list
        /// of its checkpoint, so none is justified by the votes of both, and none cast under the old list counts under the new. (As ever, a
        /// source that becomes final meanwhile is the last final checkpoint from there, for the votes from it.) A block below the
        /// height carries votes for targets below it only, and is judged as before. Whoever asks who votes on a link, or whose votes
        /// on it are evidence (SlashingEvidence.MayHaveCounted), asks here.</para>
        /// </summary>
        internal static long VotersAsOf(long finalEpoch, long targetEpoch)
        {
            var (final, target) = (FinalityVote.HeightOf(finalEpoch), FinalityVote.HeightOf(targetEpoch));
            return Renewed(final, target) ? target : final;
        }

        private static bool Renewed(long final, long target) =>
            target >= Globals.FinalityVotersRenewedHeight && target - final >= Globals.SeatSuspendedExitBlocks;

        /// <summary>
        /// Whether votes can justify <paramref name="targetEpoch"/> at all: not for the first change point interval (Globals.SeatChangePointBlocks) in
        /// which the seats in force vote (<see cref="VotersAsOf"/>). Their votes are carried and show who votes, and decide nothing yet. The old list
        /// and the new may have no seat in common, so each could make a checkpoint final on a branch of its own with nobody voting twice.
        /// With the interval between them two branches would have to go on side by side that long.
        /// </summary>
        internal static bool MayDecide(long finalEpoch, long targetEpoch)
        {
            var (final, target) = (FinalityVote.HeightOf(finalEpoch), FinalityVote.HeightOf(targetEpoch));
            return !Renewed(final, target) || Renewed(final, target - Globals.SeatChangePointBlocks);
        }

        /// <summary>The seats the voters of a link are among: those in force at <see cref="VotersAsOf"/> (ValidatorSeats.SetForCheckpoint), null when there are none.</summary>
        private static SeatSetRow? SetFor(long sourceEpoch, long targetEpoch, LiteDatabase? db) =>
            NewestFinal(sourceEpoch, db) is { } final ? ValidatorSeats.SetForCheckpoint(VotersAsOf(final.Epoch, targetEpoch), db) : null;

        /// <summary>
        /// Whether one of those seats is no voter at the height being judged (a block's, the same on every node). From the
        /// enforce height: every one that is suspended (for a finality outage or for plain silence) or out (it left, or its bond
        /// went). One that does not vote must not keep the count needed out of reach, and leaving never makes it a voter. Below
        /// it, while finality is only recorded, the voters are the set as it was, so blocks judged then keep their rules.
        /// </summary>
        private static bool LeftOut(string seat, long judged, LiteDatabase? db) =>
            judged >= Globals.FinalityEnforceHeight && ValidatorSeats.Row(seat, db) is { State: SeatState.Suspended or SeatState.Out };

        /// <summary>
        /// The voters of a link from <paramref name="sourceEpoch"/> to <paramref name="targetEpoch"/>, by address: the seats at the last final
        /// checkpoint at or below the source, or at the target once finality has stood still for a whole exit time (<see cref="VotersAsOf"/>).
        /// </summary>
        /// <remarks>
        /// Less the seats suspended (for a finality outage, ValidatorSeats.Step from the enforce height, or for silence) and
        /// those out of P: when finality has stalled, the seats still voting must be able to finalize. This shrinks the set only on a chain whose blocks go
        /// on (a change point must be reached), and only one side of a split network has a committee quorum to make blocks
        /// or the electorate to elect one, so two sides cannot each shrink their voters and finalize apart.
        /// </remarks>
        /// <param name="atHeight">The height being judged (the block carrying or counting the vote; the tip + 1 for a node's
        /// own reads, the default). From the enforce height the suspended and departed members are left out whatever the
        /// source's height, so an outage that began before the gate can still recover after it.</param>
        public static List<string> VotersFor(long sourceEpoch, long targetEpoch, LiteDatabase? db = null, long? atHeight = null) =>
            VotersIn(SetFor(sourceEpoch, targetEpoch, db), atHeight ?? (Globals.LastBlock?.Height ?? 0) + 1, db);

        private static List<string> VotersIn(SeatSetRow? set, long judged, LiteDatabase? db) =>
            set?.Members.Where(a => !LeftOut(a, judged, db)).ToList() ?? new List<string>();

        /// <summary>
        /// The voters of a link, how many of their votes justify its target, and the seats a group is under a third of when it is under a
        /// third of all: below Globals.FinalityLeastVotesHeight the voters.
        /// </summary>
        internal sealed record Quorum(List<string> Voters, int Need, int Seats)
        {
            /// <summary>Whether so many voters are more than a group under a third of the seats has.</summary>
            public bool MoreThanAThird(int votes) => votes * 3 > Math.Max(Voters.Count, Seats);
        }

        /// <summary>
        /// What a link from <paramref name="sourceEpoch"/> to <paramref name="targetEpoch"/> takes in a block at <paramref name="height"/>: two
        /// thirds of its voters, and from Globals.FinalityLeastVotesHeight never fewer votes than a third of the seats, rounded up. Suspended
        /// seats and those that left are no voters, so the voters left can be few, and a group under a third of the seats two thirds of them.
        /// The seats are the reference (suspended seats still count in it) of the set the voters are from or now, whichever is lower: such a
        /// group is under a third of both. While the voters are those of the last final checkpoint, seats that join never raise it above a
        /// third of the seats there, and it falls as the reference falls below that; seats that were not in the set there (joined since, or
        /// suspended then and back since) are no voters before another one is final, or finality has stood still for a whole exit time
        /// (<see cref="VotersAsOf"/>).
        /// Whatever asks how many votes are enough asks here.
        /// </summary>
        internal static Quorum QuorumFor(long sourceEpoch, long targetEpoch, long height, LiteDatabase? db = null) =>
            QuorumOf(SetFor(sourceEpoch, targetEpoch, db), height, db);

        /// <summary>The same for one of several targets: <paramref name="bySet"/> keeps what was read for each set of seats, by its change point.</summary>
        private static Quorum QuorumFor(long sourceEpoch, long targetEpoch, long height, Dictionary<long, Quorum> bySet, LiteDatabase? db)
        {
            var set = SetFor(sourceEpoch, targetEpoch, db);
            var at = set?.ChangePointHeight ?? -1;
            return bySet.TryGetValue(at, out var known) ? known : bySet[at] = QuorumOf(set, height, db);
        }

        private static Quorum QuorumOf(SeatSetRow? set, long height, LiteDatabase? db)
        {
            var voters = VotersIn(set, height, db);
            if (height < Globals.FinalityLeastVotesHeight) return new Quorum(voters, Need(voters.Count), voters.Count);
            var seats = Math.Min(set?.Reference ?? 0, ValidatorSeats.SetInForceAt(height, db)?.Reference ?? 0);
            return new Quorum(voters, Need(voters.Count, seats), seats);
        }

        /// <summary>
        /// From the enforce height, the last final checkpoint's epoch when finality has stalled for
        /// Globals.FinalityOutageEpochs epochs at <paramref name="height"/>; null otherwise.
        /// </summary>
        public static long? OutageSince(long height, LiteDatabase? db = null)
        {
            if (height < Globals.FinalityEnforceHeight) return null;
            var final = LastFinal(db);
            if (final == null) return null;
            return FinalityVote.EpochOf(height) - final.Epoch >= Globals.FinalityOutageEpochs ? final.Epoch : null;
        }

        /// <summary>
        /// The oldest target epoch of a vote some rule can still read after checkpoint <paramref name="checkpoint"/>: one in
        /// the epochs kept for counting, or one after the last final checkpoint (the outage readers, VotedSince and
        /// SomeVoteCountedSince, read those however old). Below it no rule reads a vote. Both bounds only rise.
        /// </summary>
        public static long LiveVoteFloor(long checkpoint, LiteDatabase? db = null)
        {
            var kept = FinalityVote.EpochOf(checkpoint) - Globals.FinalityVoteKeepEpochs;
            var afterFinal = (LastFinal(db)?.Epoch ?? -1) + 1;
            return Math.Min(kept, afterFinal);
        }

        /// <summary>
        /// The oldest target epoch of a vote this node keeps after checkpoint <paramref name="checkpoint"/>: those some rule can
        /// still read, and those of the checkpoints its own proof against a committee looks back on
        /// (SeatRollCallService.CommitteeHoldsBackVotes), also at or below the last final one. To that proof a vote deleted is a
        /// vote no block carried, and an honest committee would be blamed for it.
        /// </summary>
        public static long KeptVoteFloor(long checkpoint, LiteDatabase? db = null) =>
            Math.Min(LiveVoteFloor(checkpoint, db), FinalityVote.EpochOf(checkpoint) - RegularVoteTargets - 3);

        /// <summary>
        /// Deletes the votes nothing reads any more (<see cref="KeptVoteFloor"/>). Not a rule: from CommitmentFormatV3Height the
        /// commitment hashes live votes only, so whether a node still holds the others changes nothing another node sees.
        /// </summary>
        internal static void PruneVotesBelow(long floor, LiteDatabase? db = null) => Votes(db).DeleteMany(x => x.TargetEpoch < floor);

        /// <summary>Whether any counted vote targets a checkpoint after <paramref name="epoch"/>: some seat is voting.</summary>
        public static bool SomeVoteCountedSince(long epoch, LiteDatabase? db = null) =>
            Votes(db).Exists(x => x.TargetEpoch > epoch && x.Counted);

        /// <summary>Whether a counted vote of <paramref name="voter"/> targets a checkpoint after <paramref name="epoch"/>.</summary>
        public static bool VotedSince(string voter, long epoch, LiteDatabase? db = null) =>
            Votes(db).Exists(x => x.Voter == voter && x.TargetEpoch > epoch && x.Counted);

        /// <summary>
        /// The checkpoints a seat's voting is judged over in an outage from Globals.SeatRollCallHeight, the last ones whose votes
        /// were due, and how many of them it must have voted for in time: two thirds. One vote now and then does not keep a
        /// seat: finality needs two thirds of the voters at two checkpoints in a row, so voters who each miss no more than a
        /// third cannot hold it up by that alone unless they are half of all voters. If the committee is theirs too, a little over a
        /// third is enough: votes blocks leave out for a checkpoint or two are no proof (SeatRollCallService.HeldBackNeeded).
        /// </summary>
        public const int RegularVoteTargets = Globals.FinalityOutageEpochs / 2;
        public const int RegularVotesNeeded = RegularVoteTargets * 2 / 3;

        /// <summary>The newest checkpoint whose votes were all due in the blocks before <paramref name="height"/>.</summary>
        public static long NewestDueTarget(long height) => FinalityVote.EpochOf(Math.Max(0, height - 1 - Globals.FinalityVoteDelayBlocks)) - 1;

        /// <summary>
        /// How regularly seats voted over the <see cref="RegularVoteTargets"/> checkpoints up to <paramref name="newest"/>, from chain
        /// state. A vote is in time when a block carried it before seats vote for the next checkpoint, and it helps finality only
        /// from the newest source: one from an older source is on another link, which the others do not vote for. In an outage
        /// every vote read here is still kept (<see cref="LiveVoteFloor"/>).
        /// </summary>
        public sealed class VotingLook
        {
            private readonly LiteDatabase? _db;
            private readonly Dictionary<long, long> _sources = new();

            public VotingLook(long newest, LiteDatabase? db = null)
            {
                _db = db;
                var from = LastFinal(db)?.Epoch ?? 0;
                var justified = Checkpoints(db).Find(x => x.Epoch >= from).Where(x => x.Justified).ToList();
                for (var target = newest; target > newest - RegularVoteTargets; target--)
                    _sources[target] = justified.Where(x => x.Epoch < target && x.JustifiedAtHeight <= OpensAt(target)).Select(x => x.Epoch).DefaultIfEmpty(-1).Max();
            }

            /// <summary>The checkpoints judged, newest first.</summary>
            public IEnumerable<long> Targets => _sources.Keys.OrderByDescending(t => t);

            /// <summary>
            /// The oldest of them. Whether a seat votes regularly says something only of one that had a vote for all of them, so of the voters
            /// of this one: seats may have got theirs since (<see cref="VotersAsOf"/>), and not to have voted before is no fault.
            /// </summary>
            public long Oldest => _sources.Keys.Min();

            /// <summary>The block from which seats vote for a checkpoint.</summary>
            public static long OpensAt(long target) => FinalityVote.HeightOf(target) + Globals.FinalityVoteDelayBlocks;

            /// <summary>Whether a vote for one of the checkpoints is from its newest source: the newest justified when its voting opened, or a newer one.</summary>
            public bool FromNewestSource(long target, long source) => _sources.TryGetValue(target, out var newest) && source >= newest;

            /// <summary>Whether a block carried <paramref name="voter"/>'s vote for one of the checkpoints in time, and it counted.</summary>
            public bool CarriedInTime(string voter, long target) =>
                Votes(_db).FindById($"{target}|{voter}") is { Counted: true } vote && string.Equals(vote.Voter, voter, StringComparison.Ordinal)
                && vote.IncludedAtHeight <= OpensAt(target + 1) && FromNewestSource(target, vote.SourceEpoch);

            /// <summary>Whether blocks carried in time <paramref name="voter"/>'s votes for at least <see cref="RegularVotesNeeded"/> of the checkpoints.</summary>
            public bool VotesRegularly(string voter)
            {
                var voted = 0;
                foreach (var target in _sources.Keys)
                    if (CarriedInTime(voter, target) && ++voted >= RegularVotesNeeded) return true;
                return false;
            }
        }

        /// <summary>Whether a voter's vote for a target counts: it is a voter of the link and its bond holds at the target.</summary>
        internal static bool Countable(string voter, List<string> voters, long targetHeight, LiteDatabase? db) =>
            voters.BinarySearch(voter, StringComparer.Ordinal) >= 0 && ValidatorBond.Holds(ValidatorBond.Row(voter, db), targetHeight, db);

        // ── Nothing below final (Globals.FinalityEnforceHeight) ───────────────────────────────────

        /// <summary>
        /// Why this node may not roll its chain back to <paramref name="targetHeight"/> (keeping blocks up to it), or null.
        /// From the enforce gate nothing goes below the last final checkpoint, by any path (a reorg, a deep reorg, a
        /// snapshot restore, a self-heal): BlockRollbackUtility and SnapshotRestoreUtility ask this before they remove a
        /// block. The one exception is a release's pinned checkpoint naming another block than this node's at a height it
        /// holds: the node may go back below that height to take the pinned branch.
        /// </summary>
        public static string? RollbackRefusal(long targetHeight, LiteDatabase? db = null)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (tip + 1 < Globals.FinalityEnforceHeight) return null;
            var final = LastFinal(db);
            if (final != null) NoteFinal(FinalityVote.HeightOf(final.Epoch), final.Hash);
            // The highest final checkpoint this node has accepted, not only the state's: a snapshot from before the votes
            // that finalized a checkpoint would otherwise make it forgotten, and a later rollback could remove it.
            // A mark that cannot be read may be the only record of a newer final checkpoint: nothing is removed then.
            if (AcceptedFinalHeight() is not long accepted)
                return "the node's mark of the final checkpoint it accepted cannot be read; nothing is rolled back until it can";
            var finalHeight = Math.Max(final == null ? -1 : FinalityVote.HeightOf(final.Epoch), accepted);
            if (finalHeight < 0) return null;
            if (targetHeight >= finalHeight) return null;
            if (PinOrders(targetHeight)) return null;
            return $"block {finalHeight} is final: nothing is rolled back below it (asked to keep blocks up to {targetHeight})";
        }

        /// <summary>This node's mark of the highest final checkpoint it accepted (its config database: outside the state a restore replaces).</summary>
        public sealed class AcceptedFinalRow
        {
            public int Id { get; set; } = 1;
            /// <summary>The chain's name at the checkpoint when it was accepted: a mark from another chain epoch (a chain reset) does not count.</summary>
            public string ChainId { get; set; } = "";
            public long Height { get; set; }
            public string Hash { get; set; } = "";
        }

        private const string AcceptedFinalCollection = "rsrv_finality_accepted";
        private static readonly object AcceptedLock = new();
        /// <summary>When <see cref="NoteFinal"/> first found the mark damaged, by this node's clock or its tip, whichever is later; null while the mark can be read.</summary>
        private static long? _markFoundDamaged;

        /// <summary>
        /// Raises this node's mark of the highest final checkpoint it accepted; never lowers it. Node-local.
        /// A damaged mark is written anew once a checkpoint is final that was made after the damage was found. What the mark held is
        /// lost, but it was accepted before then: no block is taken that is stamped more than
        /// BlockValidatorService.FutureBlockAllowanceSeconds past the clock, or before the block below it, so that checkpoint is higher.
        /// An older one says nothing: the state may have been restored from before what the mark held.
        /// </summary>
        internal static void NoteFinal(long height, string hash)
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            try
            {
                var col = DbContext.DB_Config?.GetCollection<AcceptedFinalRow>(AcceptedFinalCollection);
                if (col == null) return;
                var chainId = ConsensusMessageFormatter.ChainIdAt(height);
                lock (AcceptedLock)
                {
                    AcceptedFinalRow? row = null;
                    try { row = col.FindById(1); _markFoundDamaged = null; }
                    catch (Exception ex) when (StateData.IsRowUnreadable(ex))
                    {
                        _markFoundDamaged ??= Math.Max(TimeUtil.GetTime(), Globals.LastBlock?.Timestamp ?? 0);
                        if (!(BlockchainData.StoredBlockTimeAt(height) > _markFoundDamaged + BlockValidatorService.FutureBlockAllowanceSeconds)) throw;
                    }
                    if (row != null && row.ChainId == chainId && row.Height >= height) return;
                    col.Upsert(new AcceptedFinalRow { ChainId = chainId, Height = height, Hash = hash ?? "" });
                    _markFoundDamaged = null;
                }
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"[Finality] the accepted final checkpoint could not be noted: {ex.Message}", "Finality.NoteFinal"); }
        }

        /// <summary>Test seam: a failing read of the mark.</summary>
        internal static bool AcceptedFinalReadFailsForTests;

        /// <summary>The height of the highest final checkpoint this node accepted on this chain, -1 for none, or null when it cannot be read.</summary>
        internal static long? AcceptedFinalHeight()
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            try
            {
                if (AcceptedFinalReadFailsForTests) throw new IOException("test");
                var db = DbContext.DB_Config;
                if (db == null) return null;
                var row = db.GetCollection<AcceptedFinalRow>(AcceptedFinalCollection).FindById(1);
                if (row == null || row.Height <= 0) return -1;
                return row.ChainId == ConsensusMessageFormatter.ChainIdAt(row.Height) ? row.Height : -1;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[Finality] the accepted final checkpoint cannot be read: {ex.Message}", "Finality.AcceptedFinalHeight");
                return null;
            }
        }

        /// <summary>Whether a pinned checkpoint above <paramref name="targetHeight"/> names another block than this node holds there.</summary>
        private static bool PinOrders(long targetHeight) =>
            Globals.PinnedCheckpoints.Any(p => p.Height > targetHeight
                && BlockchainData.StoredBlockHashAt(p.Height) is { } mine && !string.Equals(mine, p.Hash, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Why a block at <paramref name="height"/> with <paramref name="hash"/> is not this network's, or null: from the
        /// enforce height, a release's checkpoint pin names another block at that height. Block validation asks it of every
        /// block (live, downloaded or fetched in a fork recovery); block application asks it again, so a rebuild from stored
        /// blocks stops where they part from the pinned chain.
        /// </summary>
        public static string? CheckpointPinRefusal(long height, string? hash)
        {
            if (height < Globals.FinalityEnforceHeight) return null;
            var pin = Globals.CheckpointPins.FirstOrDefault(p => p.Height == height);
            return pin == null || string.Equals(pin.Hash, hash, StringComparison.OrdinalIgnoreCase) ? null
                : $"block {height} is pinned by this release as {pin.Hash}, not {hash}: this chain is not this network's";
        }

        /// <summary>
        /// Why this node may not yet act on Bitcoin or Base for a VerifiedX record in the block at <paramref name="vfxHeight"/>
        /// (sign a withdrawal's, an exit's or a sweep's payment, attest a lock's mint or a refund), or null. From the enforce
        /// height the block must be final: a record a later rollback could remove must not be paid where no rollback reaches.
        /// Every such act asks this one rule (a test lists them); a record with no known block (0) is judged by the others.
        /// </summary>
        public static string? BitcoinActRefusal(long vfxHeight, LiteDatabase? db = null)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (vfxHeight <= 0 || tip + 1 < Globals.FinalityEnforceHeight) return null;
            if (IsFinal(vfxHeight, db)) return null;
            var final = LastFinal(db);
            return $"block {vfxHeight} is not final yet (the last final checkpoint is {(final == null ? "none" : FinalityVote.HeightOf(final.Epoch).ToString())}); nothing is paid or attested for it before it is";
        }

        /// <summary>
        /// This node's proof that the committee is keeping finality votes out of blocks, or null. From the enforce height:
        /// no checkpoint has been justified for Globals.FinalityCensorshipEpochs epochs, and this node holds, from the newest
        /// justified source, enough countable votes for a newer checkpoint of this chain to justify it, every one committing
        /// to this node's own state there. Votes exist and agree, and no block carries them. An outage (too few votes) or a
        /// split state (votes for other states) is no proof. With it a validator stops acknowledging the committee, which
        /// then stands down, and the electors may replace it (VreeService, VreeElection rule 3). A committee that lets
        /// checkpoints be justified and none become final is proven by the votes it held back meanwhile
        /// (SeatRollCallService.CommitteeHoldsBackVotes, from Globals.SeatRollCallHeight).
        /// </summary>
        /// <remarks>
        /// Every probe of the tip and every request for an election's signature asks, and judging it reads the rows of all seats and
        /// of the votes held: judged once, by one caller while the others wait, and again when what the answer stands on changes (the
        /// tip, the state applied, the committee's record, a vote or what was passed on taken back). A vote heard meanwhile is not
        /// among these: it can only complete a quorum, whose time to be carried then starts at the next block.
        /// </remarks>
        public static string? CommitteeCensorsVotes(long tipHeight)
        {
            if (tipHeight + 1 < Globals.FinalityEnforceHeight) return null;
            lock (CensorshipLock)
            {
                var on = CensorshipStandsOn(tipHeight);
                if (_censorship is { } known && known.On.Equals(on)) return known.Proof;
                var proof = JudgeCensorship(tipHeight);
                _censorship = new Censorship(on, proof);
                return proof;
            }
        }

        /// <summary>
        /// This node's proof that the committee in office keeps finality standing still, whichever way, or null: the one above, or
        /// checkpoints whose votes it held back or made the blocks for too fast (SeatRollCallService.CommitteeHoldsBackVotes). An elector
        /// signs the early end of the committee's term on it (TermEnd); it takes no acknowledgement away.
        /// </summary>
        internal static string? CommitteeStopsFinality(long tipHeight)
        {
            if (CommitteeCensorsVotes(tipHeight) is { } proof) return proof;
            if (tipHeight + 1 < Globals.FinalityEnforceHeight) return null;
            lock (CensorshipLock)
            {
                var on = CensorshipStandsOn(tipHeight);
                if (_hurry is { } known && known.On.Equals(on)) return known.Proof;
                proof = SeatRollCallService.CommitteeHoldsBackVotes(tipHeight, orHurries: true);
                _hurry = new Censorship(on, proof);
                return proof;
            }
        }

        /// <summary>
        /// What an answer about the committee stands on. Read before the judging: what changes during it makes the next caller judge again. The
        /// record itself and not its hash: one put back after another was judged by is a new one here.
        /// </summary>
        private static (CacheTip Tip, long StateTakenBack, long AppliedThrough, long TipHeight, CasterMembershipRecord? Record, long TakenBack) CensorshipStandsOn(long tipHeight) =>
            (CacheTip.Current(), StateData.TimesTakenBack, StateData.StateAppliedThrough, tipHeight, CasterMembershipStore.GetCurrent(), SeatRollCallService.TakenBack);

        /// <summary>An answer of <see cref="CommitteeCensorsVotes"/>, and what it stands on.</summary>
        private sealed record Censorship((CacheTip Tip, long StateTakenBack, long AppliedThrough, long TipHeight, CasterMembershipRecord? Record, long TakenBack) On, string? Proof);
        private static Censorship? _censorship, _hurry;
        private static readonly object CensorshipLock = new();

        /// <summary><see cref="CommitteeCensorsVotes"/>, judged now.</summary>
        internal static string? JudgeCensorship(long tipHeight)
        {
            var source = LastJustified();
            if (source == null) return null;
            var current = FinalityVote.EpochOf(tipHeight);
            // The quorum is tracked from the first time it is held, before the stall is long enough to count, so the time
            // spent waiting counts towards its grace.
            var stalled = current - source.Epoch >= Globals.FinalityCensorshipEpochs;
            var bySet = new Dictionary<long, Quorum>();
            var final = NewestFinal(source.Epoch, null);
            // Only the targets the pool can hold, newest first; the pool is asked before any stored state is read.
            for (var target = current; target > source.Epoch && target >= current - Globals.FinalityVoteKeepEpochs; target--)
            {
                var held = FinalityVotePool.ForTarget(target).Where(r => r.Vote.SourceEpoch == source.Epoch
                    && string.Equals(r.Vote.SourceHash, source.Hash, StringComparison.OrdinalIgnoreCase)).ToList();
                if (held.Count == 0) { QuorumSeen.TryRemove(target, out _); continue; }
                var quorum = QuorumFor(source.Epoch, target, tipHeight + 1, bySet, null);
                var voters = quorum.Voters;
                var targetHeight = FinalityVote.HeightOf(target);
                var mine = CheckpointCommitment.At(targetHeight)?.Commitment;
                var hash = BlockchainData.GetBlockHashByHeight(targetHeight);
                if (mine == null || hash == null) continue;
                // A held vote counts only while nothing of its voter for this target is carried: a voter whose other vote
                // is in a block can add nothing, and the votes the link already counted are added from state. One known to have
                // signed two votes for the target adds nothing either, nor one whose bond is gone by now: the committee may hold
                // only votes no block can carry.
                var mayCount = held.Where(r => string.Equals(r.Vote.TargetHash, hash, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.Vote.TargetCommitment, mine, StringComparison.Ordinal)
                    && FinalityVotePool.Held(r.Vote.Voter, target).Count == 1
                    && Votes(null).FindById($"{target}|{r.Vote.Voter}") == null
                    && Countable(r.Vote.Voter, voters, targetHeight, null) && BondHoldsNow(r.Vote.Voter, tipHeight, null)).ToList();
                // Once seats pass votes on to the committee, only those passed on count: one shown to everyone but the committee, too
                // late for that, is no proof against it. Unless they are more than a third of the seats': so many do not hide theirs.
                // A node that was cut off or behind, and passed on none for the checkpoint in time, counts none: it can't tell.
                var uncarried = !SeatRollCall.Active(tipHeight + 1) ? mayCount.Count
                    : !SeatRollCallService.WasPassedOn(target) ? 0
                    : quorum.MoreThanAThird(mayCount.Count) ? mayCount.Count
                    : mayCount.Count(r => SeatRollCallService.WasPassedOn(r.Vote.Voter, target));
                var counted = Votes(null).Find(x => x.TargetEpoch == target && x.SourceEpoch == source.Epoch && x.Counted).ToList()
                    .Count(x => Countable(x.Voter, voters, targetHeight, null));
                // Where votes decide nothing yet (MayDecide) and as many as are needed are carried, one more left out holds nothing up.
                var enough = counted >= quorum.Need && final != null && !MayDecide(final.Epoch, target);
                if (uncarried == 0 || enough || uncarried + counted < quorum.Need) { QuorumSeen.TryRemove(target, out _); continue; }
                // The committee is given time to carry a quorum that has just formed (after an outage, say), and a new committee
                // time of its own to carry one the last left out.
                var since = QuorumSeen.GetOrAdd(target, tipHeight);
                if (!stalled || tipHeight - since < CensorshipGraceBlocks) continue;
                if (VreeElection.TermStartAt(tipHeight) is { } term && tipHeight - term < CensorshipGraceBlocks) continue;
                return $"no checkpoint justified since epoch {source.Epoch}, and for {tipHeight - since} blocks this node has held {uncarried} votes that with the {counted} carried would justify epoch {target}, which no block carries";
            }
            return SeatRollCallService.CommitteeHoldsBackVotes(tipHeight);
        }

        /// <summary>
        /// Whether blocks held back votes that would have justified checkpoint <paramref name="target"/>: from one source, those
        /// carried before voting for the next checkpoint began are fewer than needed, and those of <paramref name="heard"/> (votes
        /// that count on this chain) carried later or not at all make up the difference. A voter with another vote carried for the
        /// checkpoint adds nothing: a block takes one of each. Nor does one whose vote was not <paramref name="passedOn"/> to the
        /// committee, unless those left are more than a third of the seats: so many do not hide theirs. Where every vote heard was carried nothing was held back, whatever
        /// the count needed is by now (<paramref name="atHeight"/>): seats suspended since lower it. <paramref name="bySet"/>
        /// keeps the voters of each set of seats read, for the next checkpoint asked about.
        /// </summary>
        internal static bool HeldBack(long target, IEnumerable<FinalityVote> heard, Func<string, bool> passedOn, long atHeight, Dictionary<long, Quorum> bySet, LiteDatabase? db = null)
        {
            var targetHeight = FinalityVote.HeightOf(target);
            var rows = Votes(db).Find(x => x.TargetEpoch == target).ToDictionary(x => x.Voter, StringComparer.Ordinal);
            foreach (var link in heard.GroupBy(v => v.SourceEpoch))
            {
                bool OnLink(FinalityVoteRow r) => r.Counted && r.SourceEpoch == link.Key;
                var inTime = rows.Values.Where(r => OnLink(r) && r.IncludedAtHeight <= VotingLook.OpensAt(target + 1)).Select(r => r.Voter).ToHashSet(StringComparer.Ordinal);
                var others = link.Select(v => v.Voter).Where(a => !inTime.Contains(a) && (!rows.TryGetValue(a, out var row) || OnLink(row))).ToHashSet(StringComparer.Ordinal);
                if (others.Count == 0) continue;                                                  // before any seat is read
                var quorum = QuorumFor(link.Key, target, atHeight, bySet, db);
                var voters = quorum.Voters;
                var carried = inTime.Count(a => Countable(a, voters, targetHeight, db));
                if (carried >= quorum.Need) continue;
                var left = others.Where(a => Countable(a, voters, targetHeight, db) && BondHoldsNow(a, atHeight - 1, db)).ToList();
                if (carried + (quorum.MoreThanAThird(left.Count) ? left.Count : left.Count(passedOn)) >= quorum.Need) return true;
            }
            return false;
        }

        /// <summary>Whether a voter's bond still holds after the block at <paramref name="tipHeight"/>.</summary>
        private static bool BondHoldsNow(string voter, long tipHeight, LiteDatabase? db) => ValidatorBond.Holds(ValidatorBond.Row(voter, db), tipHeight + 1, db);

        /// <summary>Blocks a quorum this node holds is given to be carried before its absence is taken as censorship: two checkpoints.</summary>
        public static long CensorshipGraceBlocks => 2 * Globals.FinalityEpochBlocks;

        /// <summary>Node-local: the tip at which this node first held an includable quorum for a target.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> QuorumSeen = new();

        internal static void ResetCensorshipForTests() { QuorumSeen.Clear(); _censorship = _hurry = null; }

        /// <summary>The longest a node waits for a fresh block to be final: three checkpoints and the vote delay, with room.</summary>
        public static int WaitSeconds =>
            (int)Math.Min(int.MaxValue, (3 * Globals.FinalityEpochBlocks + Globals.FinalityVoteDelayBlocks) * Math.Max(1, Globals.BlockTime / 1000) + 300);

        /// <summary>
        /// Why <paramref name="block"/>, with the chain stored below it, is not this network's, or null: from the enforce
        /// height every checkpoint pin at or below the block must be the block there (the block itself, its parent, or the
        /// stored block). Asked of every block validated and applied, so a rebuild stops at a stored block that parts from a
        /// pin, and a node whose stored chain conflicts with a pin a release added below its tip goes no further.
        /// </summary>
        public static string? PinnedChainRefusal(Block block)
        {
            if (block == null || Globals.CheckpointPins.Count == 0) return null;
            foreach (var pin in Globals.CheckpointPins)
            {
                if (pin.Height < Globals.FinalityEnforceHeight || pin.Height > block.Height) continue;
                var hash = pin.Height == block.Height ? block.Hash
                    : pin.Height == block.Height - 1 ? block.PrevHash
                    : BlockchainData.StoredBlockHashAt(pin.Height);
                if (CheckpointPinRefusal(pin.Height, hash ?? "(not held)") is { } refusal) return refusal;
            }
            return null;
        }

        /// <summary>Whether votes for <paramref name="targetEpoch"/> are pardoned by a pinned checkpoint (never finality evidence).</summary>
        public static bool Pardoned(long targetEpoch) =>
            Globals.PinnedCheckpoints.Any(p => targetEpoch >= p.FirstPardonedEpoch && targetEpoch <= p.LastPardonedEpoch);

        // ── Block start ───────────────────────────────────────────────────────────────────────────

        /// <summary>As the block after the first checkpoint from the gate starts: that checkpoint is justified and final.</summary>
        public static void OnBlockStart(Block block, LiteDatabase? db = null)
        {
            if (block == null) return;
            // A rebuild from stored blocks applies them without validating them again: the pins are checked here too, the
            // block's own hash included, and every pin below it against the stored chain.
            if (PinnedChainRefusal(block) is { } notPinned)
                throw new NodeStateFaultException($"{notPinned}; this node's stored chain must be replaced");
            if (FirstEpoch == long.MaxValue) return;
            var first = FinalityVote.HeightOf(FirstEpoch);
            if (block.Height != first + 1 || Checkpoints(db).FindById(FirstEpoch) != null) return;
            Checkpoints(db).Upsert(new FinalityCheckpointRow
            {
                Epoch = FirstEpoch, Hash = block.PrevHash ?? "", Justified = true, JustifiedBySource = FirstEpoch, JustifiedAtHeight = block.Height,
                Final = true, FinalAtHeight = block.Height, LastModifiedHeight = StateWriteContext.WriteHeight,
            });
        }

        // ── The votes transaction ─────────────────────────────────────────────────────────────────

        /// <summary>The transaction's data: the votes, each its text and signature, by voter then target.</summary>
        public static string ToData(IEnumerable<FinalityVotePool.Received> votes) =>
            JsonConvert.SerializeObject(new
            {
                Votes = votes.OrderBy(v => v.Vote.TargetEpoch).ThenBy(v => v.Vote.Voter, StringComparer.Ordinal)
                    .Select(v => new { v.Vote.Text, v.Signature }).ToList(),
            });

        public sealed record Carried(FinalityVote Vote, string Signature);

        /// <summary>Tests only: how often a votes transaction's data was parsed.</summary>
        internal static long ParsesForTests;

        /// <summary>The votes a transaction's data carries, each field by its exact name; null when it is not that shape.</summary>
        public static List<Carried>? Parse(string? data, long height)
        {
            Interlocked.Increment(ref ParsesForTests);
            if (data == null || data.Length > Globals.FinalityTxMaxChars) return null;
            JObject o;
            try { o = ConsensusData.ParseObjectNoDates(data, height); }
            catch { return null; }
            if (o.Count != 1 || !o.TryGetValue("Votes", StringComparison.Ordinal, out var tok) || tok is not JArray arr) return null;
            if (arr.Count == 0 || arr.Count > Globals.FinalityVotesPerTx) return null;
            var list = new List<Carried>();
            foreach (var item in arr)
            {
                if (item is not JObject v || v.Count != 2) return null;
                if (!v.TryGetValue("Text", StringComparison.Ordinal, out var t) || t.Type != JTokenType.String) return null;
                if (!v.TryGetValue("Signature", StringComparison.Ordinal, out var s) || s.Type != JTokenType.String) return null;
                if (!FinalityVote.TryParse(t.Value<string>(), out var vote, out _)) return null;
                list.Add(new Carried(vote!, s.Value<string>()!));
            }
            return list;
        }

        /// <summary>
        /// Why a votes transaction mined at <paramref name="height"/> is refused, or null. The same answer on every node at a
        /// height: chain state as of the parent and this chain's blocks below it. Every vote must be countable but for its
        /// commitment (which only decides whether it counts here): a seat's validly signed vote for this chain, for a
        /// checkpoint of this chain at least Globals.FinalityVoteDelayBlocks below, inside the epochs kept, from a source
        /// justified in state, from a voter of the link whose bond holds at the target, and the first vote of that voter for
        /// that target. A transaction holds each voter and target once.
        /// </summary>
        /// <param name="admission">Whether this node takes the votes into its pool or a block of its own, and does not judge a block:
        /// then a target above the block's own epoch is refused below Globals.FinalityLeastVotesHeight too.</param>
        public static string? Refusal(List<Carried>? votes, long height, LiteDatabase? db = null, bool admission = false)
        {
            if (!Active(height)) return "finality votes are not taken at this height";
            if (votes == null) return "the data is not a list of finality votes";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var seats = new Dictionary<(long, long), List<string>>();
            foreach (var c in votes)
            {
                var v = c.Vote;
                if (!seen.Add($"{v.TargetEpoch}|{v.Voter}")) return $"two votes of {v.Voter} for epoch {v.TargetEpoch}";
                if (VoteRefusal(c, height, db, seats, admission) is { } why) return $"{v.Voter} for epoch {v.TargetEpoch}: {why}";
            }
            return null;
        }

        private static string? VoteRefusal(Carried c, long height, LiteDatabase? db, Dictionary<(long Source, long Target), List<string>> seatsCache, bool admission)
        {
            var v = c.Vote;
            // By the epoch, before its height is read: the height of an epoch far above the chain's is past what a number holds, and what
            // comes out says nothing of it.
            if ((admission || height >= Globals.FinalityLeastVotesHeight) && v.TargetEpoch > FinalityVote.EpochOf(height)) return "the target is above this block";
            var targetHeight = FinalityVote.HeightOf(v.TargetEpoch);
            if (v.TargetEpoch <= FirstEpoch) return "the target is not a checkpoint after the first";
            if (targetHeight + Globals.FinalityVoteDelayBlocks > height) return "the target is too near this block";
            if (v.TargetEpoch < FinalityVote.EpochOf(height) - Globals.FinalityVoteKeepEpochs) return "the target is older than the epochs kept";
            if (!string.Equals(v.ChainId, ConsensusMessageFormatter.ChainIdAt(targetHeight), StringComparison.Ordinal)) return "the vote names another chain";
            // The target is well below this block, so whoever holds the chain up to here holds it: a node that does not, or that holds a justified
            // checkpoint without its hash, has a fault of its own and says nothing of the vote. An epoch above this block's own gets here only below
            // Globals.FinalityLeastVotesHeight, because its height is past what a number holds: where no block has the height it comes out as, the vote is refused.
            var targetHash = BlockchainData.GetBlockHashByHeight(targetHeight);
            if (targetHash == null && v.TargetEpoch <= FinalityVote.EpochOf(height)) throw new NodeStateFaultException($"Block {targetHeight}, which a vote is for, is not held on this node.");
            if (!string.Equals(targetHash, v.TargetHash, StringComparison.OrdinalIgnoreCase)) return "the target is not this chain's checkpoint";
            var source = Checkpoints(db).FindById(v.SourceEpoch);
            if (source is { Justified: true } && string.IsNullOrEmpty(source.Hash)) throw new NodeStateFaultException($"The justified checkpoint of epoch {v.SourceEpoch} is held without its hash on this node.");
            if (source == null || !source.Justified || !string.Equals(source.Hash, v.SourceHash, StringComparison.OrdinalIgnoreCase)) return "the source is not a justified checkpoint of this chain";
            // The voter's own row, not every voter's: the signature is not checked yet. The seat before the bond: whether the bond
            // of a seat that left long ago still holds can take a walk through every vault key.
            if (!seatsCache.TryGetValue((v.SourceEpoch, v.TargetEpoch), out var seats))
                seatsCache[(v.SourceEpoch, v.TargetEpoch)] = seats = SetFor(v.SourceEpoch, v.TargetEpoch, db)?.Members ?? new List<string>();
            if (LeftOut(v.Voter, height, db) || !Countable(v.Voter, seats, targetHeight, db)) return "not a voter of the link with a bond held at the target";
            if (Votes(db).FindById($"{v.TargetEpoch}|{v.Voter}") != null) return "this voter's vote for this target is already carried";
            if (string.IsNullOrEmpty(c.Signature) || !SignatureService.VerifySignature(v.Voter, v.Text, c.Signature)) return "the signature is not the voter's";
            return null;
        }

        /// <summary>
        /// Applies a votes transaction (already judged by <see cref="Refusal"/>): each vote is kept, counted when its
        /// commitment is this node's, and each link it touches is counted again.
        /// </summary>
        public static void Apply(Transaction tx, long height, LiteDatabase? db = null)
        {
            if (tx.TransactionType != TransactionType.FINALITY_VOTES || !Active(height)) return;
            var votes = Parse(tx.Data, height) ?? throw new InvalidOperationException("a finality votes transaction that does not parse was applied");
            var links = new HashSet<(long, long)>();
            foreach (var c in votes)
            {
                var v = c.Vote;
                var mine = CheckpointCommitment.At(FinalityVote.HeightOf(v.TargetEpoch), db)?.Commitment;
                Votes(db).Upsert(new FinalityVoteRow
                {
                    Id = $"{v.TargetEpoch}|{v.Voter}", Voter = v.Voter, SourceEpoch = v.SourceEpoch, SourceHash = v.SourceHash,
                    TargetEpoch = v.TargetEpoch, TargetHash = v.TargetHash, Commitment = v.TargetCommitment, Text = v.Text, Signature = c.Signature,
                    Counted = mine != null && string.Equals(mine, v.TargetCommitment, StringComparison.Ordinal),
                    IncludedAtHeight = height, LastModifiedHeight = StateWriteContext.WriteHeight,
                });
                links.Add((v.SourceEpoch, v.TargetEpoch));
                // From the enforce height a vote carried is a sign of life for the seat that cast it.
                if (height >= Globals.FinalityEnforceHeight) ValidatorSeats.NoteSignOfLife(v.Voter, height, db);
            }
            foreach (var (source, target) in links.OrderBy(l => l.Item2).ThenBy(l => l.Item1))
                Count(source, target, height, db);
        }

        private static void Count(long source, long target, long height, LiteDatabase? db)
        {
            // From Globals.FinalityLeastVotesHeight a link from before the last final checkpoint counts for nothing: its voters are the seats of
            // back then that are still seats, no longer the seats that decide. A validator votes from its newest justified
            // checkpoint, never from before the last final one.
            if (height >= Globals.FinalityLeastVotesHeight && LastFinal(db) is { } final && source < final.Epoch) return;
            var (voters, need, _) = QuorumFor(source, target, height, db);
            var targetHeight = FinalityVote.HeightOf(target);
            var onLink = Votes(db).Find(x => x.TargetEpoch == target && x.SourceEpoch == source).ToList()
                .Where(r => Countable(r.Voter, voters, targetHeight, db)).ToList();

            // Two thirds committed to a state this node does not have: it stops, loudly, rather than go on alone.
            var mine = CheckpointCommitment.At(targetHeight, db)?.Commitment ?? "";
            var other = onLink.Where(r => !r.Counted).GroupBy(r => r.Commitment).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (other != null && other.Count() >= need)
            {
                // A lasting stop: this node signs nothing slashable (attestations, election records, votes) from state two
                // thirds of the seats rejected, until a rebuild, a restore or a resync makes its commitment here theirs.
                SigningRecord.RequireFinalityRepair(targetHeight, other.Key, $"finality: two thirds of the seats committed to another state at checkpoint {targetHeight}");
                throw new NodeStateFaultException($"{other.Count()} of {voters.Count} seats committed to state {other.Key} at checkpoint {targetHeight}, and this node's state there is {(mine.Length > 0 ? mine : "not committed")}: it has diverged and must be restored or rebuilt");
            }

            if (onLink.Count(r => r.Counted) < need || NewestFinal(source, db) is { } from && !MayDecide(from.Epoch, target)) return;
            var targetRow = Checkpoints(db).FindById(target);
            if (targetRow == null || !targetRow.Justified)
            {
                var hash = onLink.First(r => r.Counted).TargetHash;
                targetRow = targetRow ?? new FinalityCheckpointRow { Epoch = target };
                targetRow.Hash = hash;
                targetRow.Justified = true;
                targetRow.JustifiedBySource = source;
                targetRow.JustifiedAtHeight = height;
                targetRow.LastModifiedHeight = StateWriteContext.WriteHeight;
                Checkpoints(db).Upsert(targetRow);
            }
            if (target == source + 1 && Checkpoints(db).FindById(source) is { Final: false } sourceRow)
            {
                sourceRow.Final = true;
                sourceRow.FinalAtHeight = height;
                sourceRow.LastModifiedHeight = StateWriteContext.WriteHeight;
                Checkpoints(db).Upsert(sourceRow);
                if (db == null) NoteFinal(FinalityVote.HeightOf(sourceRow.Epoch), sourceRow.Hash);
            }
        }

        /// <summary>
        /// The votes this node holds that a block at <paramref name="height"/> could carry now, one a voter and target: of two
        /// different ones the first a block takes, so one no block can carry, sent first, does not keep the other out.
        /// </summary>
        public static List<FinalityVotePool.Received> Includable(long height, LiteDatabase? db = null)
        {
            var current = FinalityVote.EpochOf(height);
            var ready = new List<FinalityVotePool.Received>();
            var cache = new Dictionary<(long, long), List<string>>();
            for (var epoch = current - Globals.FinalityVoteKeepEpochs; epoch <= current; epoch++)
                foreach (var held in FinalityVotePool.HeldFor(epoch))
                    if (held.FirstOrDefault(r => VoteRefusal(new Carried(r.Vote, r.Signature), height, db, cache, admission: true) == null) is { } vote) ready.Add(vote);
            return ready;
        }

        /// <summary>
        /// Pure: votes split into transactions a block accepts: each at most Globals.FinalityVotesPerTx votes and
        /// Globals.FinalityTxMaxChars characters of data. A vote too long to go alone is left out.
        /// </summary>
        public static List<List<FinalityVotePool.Received>> Chunks(IEnumerable<FinalityVotePool.Received> votes)
        {
            var chunks = new List<List<FinalityVotePool.Received>>();
            var current = new List<FinalityVotePool.Received>();
            foreach (var v in votes)
            {
                var next = current.Append(v).ToList();
                if (next.Count <= Globals.FinalityVotesPerTx && ToData(next).Length <= Globals.FinalityTxMaxChars) { current = next; continue; }
                if (current.Count > 0) chunks.Add(current);
                current = ToData(new[] { v }).Length <= Globals.FinalityTxMaxChars ? new List<FinalityVotePool.Received> { v } : new List<FinalityVotePool.Received>();
            }
            if (current.Count > 0) chunks.Add(current);
            return chunks;
        }
    }
}
