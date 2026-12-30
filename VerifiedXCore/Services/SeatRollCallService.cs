using System.Collections.Concurrent;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// This node's side of the seats' roll call (<see cref="SeatRollCall"/>): what it heard from each seat itself, not through
    /// blocks, whom its next heartbeat names, and the votes it heard that no block carries, passed on to the committee. Seats
    /// send each other their finality votes directly, and heartbeats spread through the mempools, so a seat whose messages a
    /// committee leaves out is still heard. Node-local: nothing here decides what a block means.
    /// </summary>
    public static class SeatRollCallService
    {
        /// <summary>
        /// The votes this node begins to pass on in a turn of the loop, more when it takes that to begin all of them within
        /// <see cref="BegunWithinTurns"/> turns, and to how many of the committee it sends each. A vote not sent in time counts for no
        /// proof, so with hundreds of seats a fixed number a turn let a committee hold some back that no node had come to.
        /// </summary>
        internal const int RelayedATurn = 16;
        internal const int BegunWithinTurns = 10;
        internal const int RelayTargets = 2;
        /// <summary>The most turns of the loop in which it sends one: the first, and again while members do not take it.</summary>
        internal const int RelayTries = 3;
        /// <summary>Epochs finality trails the tip by before votes are passed on: more than it does while every vote is carried in time.</summary>
        internal const int StalledEpochs = 4;
        /// <summary>A tip that moved more than this many blocks between two looks (seconds apart) was behind: votes sent meanwhile were not heard.</summary>
        internal const int CaughtUpBlocks = 5;
        /// <summary>
        /// Blocks after a seat's last sign of life by which its next regular heartbeat is mined or waits in the mempools: the interval,
        /// and time for sending it.
        /// </summary>
        internal const long HeartbeatOverdueBlocks = VBTCValidatorHeartbeatService.HEARTBEAT_TX_INTERVAL + 100;
        /// <summary>
        /// Blocks for which this node must have heard nothing from a seat before it names it for the keys it holds: the window, and
        /// some more. Blocks add up what nodes said anywhere in a window. Nodes cut off one after the other would each name the seats
        /// that did not reach them, and be counted together. Nodes that heard nothing for longer than the window were all cut off as it opened,
        /// at the same time: no more than a third with the dishonest seats, which is too few to have anybody found silent.
        /// </summary>
        internal static long SilentForKeysBlocks => SeatRollCall.WindowBlocks + 100;

        private sealed record HeardVote(FinalityVote Vote, long AtTip);
        private static readonly ConcurrentDictionary<(string Voter, long Target), HeardVote[]> Votes = new();
        /// <summary>
        /// The block from which each seat cast the newest vote this node heard of it. Not the tip at which it was heard: a vote passed on late,
        /// or heard by a node that is behind, says no more and no less.
        /// </summary>
        private static readonly ConcurrentDictionary<string, long> VoteSeen = new(StringComparer.Ordinal);
        /// <summary>The seats a heartbeat of which waited in this node's mempool, and at which tip it last did.</summary>
        private static readonly ConcurrentDictionary<string, long> LifeSeen = new(StringComparer.Ordinal);
        /// <summary>
        /// The tip at which a validator's registration or heartbeat was last in this node's mempool: it came from the validator through
        /// other nodes, not in a block. Noted as it comes in, as most are mined before the next look at what waits. Kept over a restart
        /// (<see cref="ArrivedLife"/>): the next one comes <see cref="VBTCValidatorHeartbeatService.HEARTBEAT_TX_INTERVAL"/> blocks later. The votes
        /// heard are not, as a node names nobody before it heard those for enough checkpoints itself (<see cref="TryJudge"/>).
        /// </summary>
        private static readonly ConcurrentDictionary<string, long> LifeArrived = new(StringComparer.Ordinal);
        /// <summary>The validators whose <see cref="LifeArrived"/> changed, or was forgotten, since it was last written.</summary>
        private static readonly ConcurrentDictionary<string, bool> LifeToWrite = new(StringComparer.Ordinal);
        private static bool _lifeRead;

        /// <summary>What <see cref="LifeArrived"/> has of a validator, on disk: the tip here when its last registration or heartbeat came in.</summary>
        public sealed class ArrivedLife
        {
            /// <summary>The validator's address.</summary>
            [LiteDB.BsonId] public string Id { get; set; } = "";
            public long At { get; set; }
        }
        public const string LifeCollection = "rsrv_life_arrived";
        private static LiteDB.ILiteCollection<ArrivedLife>? LifeRows() => DbContext.DB_Config?.GetCollection<ArrivedLife>(LifeCollection);
        /// <summary>The seats any transaction of which waited in this node's mempool, and at which tip: life for the keys they hold only.</summary>
        private static readonly ConcurrentDictionary<string, long> SentSeen = new(StringComparer.Ordinal);
        /// <summary>The checkpoints voted for while this node was behind.</summary>
        private static readonly ConcurrentDictionary<long, bool> Missed = new();
        /// <summary>
        /// The checkpoints whose uncarried votes this node began to pass on to the committee: when, by its own clock, and when it last
        /// saw that blocks could still carry them in time.
        /// </summary>
        private static readonly ConcurrentDictionary<long, (long At, long InTimeUntil)> PassedOn = new();
        /// <summary>The votes it passed on, and when it first sent each.</summary>
        private static readonly ConcurrentDictionary<(string Voter, long Target), long> Offered = new();
        /// <summary>This node's own clock, in seconds: it only goes forward. Test seam.</summary>
        internal static Func<long> Seconds = () => Environment.TickCount64 / 1000;
        private static long _listeningFrom = -1, _highestTip = -1, _prunedAtEpoch = -1, _relayTarget = -1, _mempoolReadAt = -1;
        /// <summary>
        /// Goes up, once it is done, when something a proof may stand on is taken back: a second vote of a voter is heard, or what was
        /// passed on is forgotten. The committee is then judged again, though the tip is the same.
        /// </summary>
        private static long _takenBack;
        /// <summary>How often something a proof may stand on was taken back: who keeps an answer judges again when it moves.</summary>
        internal static long TakenBack => Interlocked.Read(ref _takenBack);
        internal static void NoteTakenBack() => Interlocked.Increment(ref _takenBack);
        /// <summary>The votes for <see cref="_relayTarget"/> still to pass on, those begun first; null before they are chosen.</summary>
        private static List<Passing>? _toRelay;
        /// <summary>How many of them are begun in a turn.</summary>
        private static int _begunATurn;

        /// <summary>A vote being passed on: the members that took it, and the turns it was sent in.</summary>
        private sealed class Passing
        {
            public FinalityVotePool.Received Vote { get; init; } = null!;
            public HashSet<string> TakenBy { get; } = new(StringComparer.Ordinal);
            public int Turns { get; set; }
        }

        /// <summary>The validators whose registration or heartbeat waits in this node's mempool. Test seam.</summary>
        internal static Func<IEnumerable<string>> WaitingLife = () => TransactionData.GetPool() is { } pool
            ? TransactionData.WaitingRows(pool, x => x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT || x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER)
                .Select(x => x.FromAddress)
            : Enumerable.Empty<string>();

        /// <summary>Whether a transaction of <paramref name="address"/>, of any kind, waits in this node's mempool.</summary>
        private static bool HasOneWaiting(string address) => TransactionData.GetPool() is { } pool && TransactionData.WaitingRows(pool, x => x.FromAddress == address).Count > 0;

        // ── Listening ───────────────────────────────────────────────────────────────────────────────────────

        /// <summary>A vote the pool took (its voter's, validly signed, for this chain): kept past the pool's epochs, at most two a voter and target.</summary>
        internal static void NoteVote(FinalityVote vote)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (tip + SeatRollCall.LongestWindowBlocks < Globals.SeatRollCallHeight) return;
            var held = Votes.AddOrUpdate((vote.Voter, vote.TargetEpoch), _ => new[] { new HeardVote(vote, tip) },
                (_, held) => held.Length >= 2 ? held : held.Append(new HeardVote(vote, tip)).ToArray());
            if (held.Length > 1) Interlocked.Increment(ref _takenBack);
            VoteSeen.AddOrUpdate(vote.Voter, Finality.VotingLook.OpensAt(vote.TargetEpoch), (_, seen) => Math.Max(seen, Finality.VotingLook.OpensAt(vote.TargetEpoch)));
        }

        /// <summary>
        /// The change point for which a node looks whose transactions wait in its mempool while it works on the block at <paramref name="height"/>, or
        /// null: the one whose window it is in, and for the keys (Globals.KeyHoldersBySeatHeight) from <see cref="SilentForKeysBlocks"/> before the window on.
        /// </summary>
        private static long? ChangePointListenedFor(long height)
        {
            if (SeatRollCall.ChangePointJudged(height) is long judged) return judged;
            if (!ValidatorSeats.Active(height) || Globals.SeatChangePointBlocks <= 0) return null;
            var next = ValidatorSeats.ChangePointAtOrBelow(height) + Globals.SeatChangePointBlocks;
            return next >= Globals.KeyHoldersBySeatHeight && next - height <= SeatRollCall.WindowBlocks + SilentForKeysBlocks ? next : null;
        }

        /// <summary>A transaction this node's mempool just took, checked before: a registration or heartbeat says its sender reaches this node.</summary>
        internal static void NoteArrived(Transaction tx)
        {
            if (tx.TransactionType is not (TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT or TransactionType.VBTC_V2_VALIDATOR_REGISTER) || string.IsNullOrEmpty(tx.FromAddress)) return;
            var tip = Globals.LastBlock?.Height ?? 0;
            if (tip + SeatRollCall.LongestWindowBlocks < Globals.SeatRollCallHeight) return;
            Arrived(tx.FromAddress, tip);
        }

        private static void Arrived(string address, long tip)
        {
            LifeArrived[address] = tip;
            LifeToWrite[address] = true;
        }

        /// <summary>What <see cref="LifeArrived"/> has from below this height counts for nothing any more.</summary>
        private static long ForgottenBelow(long tip) => tip - Math.Max(SilentForKeysBlocks, HeartbeatOverdueBlocks);

        /// <summary>
        /// Reads once what came in before this node started, and writes what came in since the last look: in the loop, so that no transaction
        /// waits for the disk. A row above the tip is of blocks this node no longer has. What fails is tried again at the next look.
        /// </summary>
        private static void KeepLife(long tip)
        {
            if (tip <= 0) return;                                                                 // the tip is not read yet
            var writing = new List<string>();
            try
            {
                if (LifeRows() is not { } rows) return;
                if (!_lifeRead)
                {
                    foreach (var row in rows.FindAll().ToList())
                        if (row.At > tip || row.At < ForgottenBelow(tip)) rows.Delete(row.Id);
                        else LifeArrived.AddOrUpdate(row.Id, row.At, (_, at) => Math.Max(at, row.At));
                    _lifeRead = true;
                }
                writing.AddRange(LifeToWrite.Keys.Where(address => LifeToWrite.TryRemove(address, out _)));
                foreach (var address in writing)
                    if (LifeArrived.TryGetValue(address, out var at)) rows.Upsert(new ArrivedLife { Id = address, At = at });
                    else rows.Delete(address);
            }
            catch (Exception ex)
            {
                foreach (var address in writing) LifeToWrite[address] = true;
                ErrorLogUtility.LogError($"[RollCall] when heartbeats came in is not kept: {ex.Message}", "SeatRollCallService.KeepLife");
            }
        }

        /// <summary>
        /// One look, every few seconds: since when this node has been listening, which checkpoints' votes it missed meanwhile, and
        /// whose heartbeats wait in its mempool. A short reorganisation misses nothing: the votes heard are kept, and the pool
        /// takes votes for a checkpoint ahead of the tip.
        /// </summary>
        internal static void Listen()
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (tip + SeatRollCall.LongestWindowBlocks < Globals.SeatRollCallHeight) return;
            if (_listeningFrom < 0 || !Globals.IsChainSynced || _highestTip - tip > Globals.FinalityEpochBlocks)
            {
                _listeningFrom = _highestTip = tip;
                PassedOn.Clear();                                                                 // by the tip it had then
                Offered.Clear();
                Interlocked.Increment(ref _takenBack);
            }
            var newest = FinalityVoteService.TargetEpochAt(tip);
            if (tip - _highestTip > CaughtUpBlocks)
                for (var t = newest; t > newest - Finality.RegularVoteTargets - 3 && HeardInTimeThrough(t) >= _highestTip; t--) Missed[t] = true;
            _highestTip = Math.Max(_highestTip, tip);
            foreach (var (target, passed) in PassedOn)
                if (_highestTip < Finality.VotingLook.OpensAt(target + 1)) PassedOn[target] = (passed.At, Seconds());
            if (tip != _mempoolReadAt && ChangePointListenedFor(tip + 1) is long changePoint)
            {
                _mempoolReadAt = tip;
                foreach (var address in WaitingLife().Where(a => !string.IsNullOrEmpty(a)))
                {
                    LifeSeen[address] = tip;
                    Arrived(address, tip);
                }
                // A validator sends no heartbeat while another transaction of its own waits: blocks that leave that one out keep the heartbeat back.
                // Also of a seat heard voting now: its vote may be too old by the time this node speaks, and the transaction gone.
                if (changePoint >= Globals.KeyHoldersBySeatHeight && ValidatorSeats.SetInForceAt(changePoint) is { } set)
                    foreach (var seat in set.Members) if (HasOneWaiting(seat)) SentSeen[seat] = tip;
            }
            KeepLife(tip);
            var epoch = FinalityVote.EpochOf(tip);
            if (epoch == _prunedAtEpoch) return;
            _prunedAtEpoch = epoch;
            foreach (var key in Votes.Keys.Where(k => k.Target < epoch - Finality.RegularVoteTargets - 3).ToList()) Votes.TryRemove(key, out _);
            foreach (var target in Missed.Keys.Where(t => t < epoch - Finality.RegularVoteTargets - 3).ToList()) Missed.TryRemove(target, out _);
            foreach (var target in PassedOn.Keys.Where(t => t < epoch - Finality.RegularVoteTargets - 3).ToList()) PassedOn.TryRemove(target, out _);
            foreach (var key in Offered.Keys.Where(k => k.Target < epoch - Finality.RegularVoteTargets - 3).ToList()) Offered.TryRemove(key, out _);
            foreach (var seen in new[] { VoteSeen, LifeSeen, SentSeen })
                foreach (var old in seen.Where(l => l.Value < tip - SilentForKeysBlocks).ToList()) seen.TryRemove(old);
            foreach (var old in LifeArrived.Where(l => l.Value < ForgottenBelow(tip)).ToList())
                if (LifeArrived.TryRemove(old)) LifeToWrite[old.Key] = true;                      // its row goes at the next look
        }

        /// <summary>Whether <paramref name="seen"/> has something of <paramref name="seat"/> from the block at <paramref name="height"/> or a later one.</summary>
        private static bool Since(ConcurrentDictionary<string, long> seen, string seat, long height) => seen.TryGetValue(seat, out var at) && at >= height;

        /// <summary>
        /// The last block at which a vote for <paramref name="target"/> is heard in time: halfway to the last that can carry it in
        /// time, so one heard then and passed on can still be carried.
        /// </summary>
        internal static long HeardInTimeThrough(long target) =>
            Finality.VotingLook.OpensAt(target) + Globals.FinalityEpochBlocks / 2 - 1;

        /// <summary>The newest checkpoint whose votes should all have been heard at <paramref name="tip"/>.</summary>
        private static long NewestHeardTarget(long tip) =>
            FinalityVote.EpochOf(Math.Max(0, tip - Globals.FinalityVoteDelayBlocks - Globals.FinalityEpochBlocks / 2));

        /// <summary>What a vote has to say to count here: this chain's block and state at the target, and a justified checkpoint of it as the source.</summary>
        private sealed class Countable
        {
            private readonly Dictionary<long, (string? Hash, string? Commitment)> _targets = new();
            private readonly Dictionary<long, string?> _sources = new();

            public bool Counts(FinalityVote v)
            {
                if (!_targets.TryGetValue(v.TargetEpoch, out var target))
                {
                    var height = FinalityVote.HeightOf(v.TargetEpoch);
                    _targets[v.TargetEpoch] = target = (BlockchainData.GetBlockHashByHeight(height), CheckpointCommitment.At(height)?.Commitment);
                }
                if (!_sources.TryGetValue(v.SourceEpoch, out var source))
                    _sources[v.SourceEpoch] = source = Finality.Checkpoint(v.SourceEpoch) is { Justified: true } row ? row.Hash : null;
                return target.Hash != null && target.Commitment != null && source != null
                    && string.Equals(v.TargetHash, target.Hash, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.TargetCommitment, target.Commitment, StringComparison.Ordinal)
                    && string.Equals(v.SourceHash, source, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>Whether this node was there to hear the votes for a checkpoint.</summary>
        private static bool ListenedTo(long target) => ListenedSince(target) && !Missed.ContainsKey(target);

        /// <summary>Whether this node was listening when voting for a checkpoint opened.</summary>
        private static bool ListenedSince(long target) => _listeningFrom >= 0 && _listeningFrom <= Finality.VotingLook.OpensAt(target);

        private static bool HeardInTime(string voter, long target, Finality.VotingLook look, Countable countable) =>
            Votes.TryGetValue((voter, target), out var held)
            && held.Any(h => h.AtTip <= HeardInTimeThrough(target) && look.FromNewestSource(target, h.Vote.SourceEpoch) && countable.Counts(h.Vote));

        // ── The roll call ───────────────────────────────────────────────────────────────────────────────────

        /// <summary>What this seat's last heartbeat on chain said for <paramref name="changePoint"/>, or null when it named nobody.</summary>
        private static SeatRollCall.Statement? Said(long changePoint) =>
            ValidatorSeats.Row(Globals.ValidatorAddress) is { } row && row.RollCallFor == changePoint
                ? new SeatRollCall.Statement(changePoint, row.RollCallSilent, row.RollCallNotVoting) : null;

        /// <summary>
        /// What this node says of the other seats for the change point ahead of <paramref name="height"/>: only seats the change
        /// point could suspend on what is on chain now (from Globals.KeyHoldersBySeatHeight also those it could take off their keys'
        /// count, sooner), and that this node did not hear from itself; null when it names nobody.
        /// False when it cannot say: outside a window, not a seat, not there to hear the votes for at least
        /// <see cref="Finality.RegularVotesNeeded"/> of the checkpoints judged, or not hearing from more than half of the
        /// reference, as then it is the one that is cut off. A checkpoint whose votes it missed counts for everyone, and so does one
        /// that was dated far back as it came: others may have signed it, or not (<see cref="DatedFarBack"/>). A seat that has
        /// no vote yet is heard by its heartbeats (<see cref="HeardWithoutAVote"/>): for a change point from Globals.FinalityLeastVotesHeight.
        /// It cannot help make a checkpoint final, so the voters left once others are suspended may be few, and only from that
        /// height a group under a third is never enough of them (Finality.QuorumFor).
        /// From Globals.KeyHoldersBySeatHeight, when blocks show no more than half of the reference alive either
        /// (ValidatorSeats.FewShowLife), it need not be cut off: it names those it did not hear from that the change point could
        /// take off their keys' count but not suspend. Whom it could suspend is still named only by a node that hears more than half.
        /// While no more than a third are here (<see cref="Here"/>) it names nobody: it is cut off, or one of too few to have anybody
        /// found silent. With more than a third here it cannot tell the two apart, so it does not speak at once: from
        /// Globals.KeyHoldersBySeatHeight it names nobody it heard in the last <see cref="SilentForKeysBlocks"/>. Blocks may carry what nodes
        /// said that were cut off for a part of the window, and not that they took it back, and a few of those together would be enough.
        /// For its keys a seat is named only by a node that was listening for all of that time, or that named it for this change
        /// point before it started again; and only once blocks carried nothing of it for as long, and its next regular heartbeat is overdue
        /// (<see cref="HeartbeatOverdueBlocks"/>): one that cannot vote yet is heard by its heartbeats alone. This node may never have seen the last
        /// wait, and when the next one reaches nobody it is an hour before the seat sends another.
        /// For the keys alone any transaction of a seat that waited in this node's mempool is a sign of life. Never for a suspension:
        /// somebody may still send from the wallet of a validator that is gone.
        /// </summary>
        private static bool TryJudge(long height, out SeatRollCall.Statement? statement)
        {
            statement = null;
            if (SeatRollCall.ChangePointJudged(height) is not long changePoint) return false;
            var self = Globals.ValidatorAddress;
            var set = ValidatorSeats.SetInForceAt(changePoint);
            if (set == null || string.IsNullOrEmpty(self) || set.Members.BinarySearch(self, StringComparer.Ordinal) < 0) return false;
            var tip = height - 1;
            var look = new Finality.VotingLook(NewestHeardTarget(tip));
            var targets = look.Targets.ToList();
            var listened = targets.Where(ListenedTo).ToHashSet();
            if (listened.Count < Finality.RegularVotesNeeded) return false;

            var heard = set.Members.Where(m => m == self || targets.Any(t => Votes.ContainsKey((m, t)))).ToHashSet(StringComparer.Ordinal);
            var withoutVote = changePoint >= Globals.FinalityLeastVotesHeight ? HeardWithoutAVote(set, look.Oldest, height) : new HashSet<string>();
            var hearsMost = heard.Union(withoutVote).Count() * 2 > set.Reference;
            var (forKeys, opened, quietFrom) = (changePoint >= Globals.KeyHoldersBySeatHeight, changePoint - SeatRollCall.WindowBlocks - 1, height - SilentForKeysBlocks);
            if (!hearsMost && (!forKeys || Here(set, heard, look.Oldest, opened, height) * 3 <= set.Reference
                || !ValidatorSeats.FewShowLife(set, set.Members.Select(m => ValidatorSeats.Row(m)).OfType<ValidatorSeatRow>().Where(r => r.State == SeatState.Seat), height))) return false;
            var named = SeatRollCall.Decode(set.Members, forKeys ? Said(changePoint)?.Silent : null);
            var silent = set.Members.Where(m => !heard.Contains(m) && !Since(LifeSeen, m, opened)
                && !(forKeys && (Since(VoteSeen, m, quietFrom) || Since(LifeArrived, m, quietFrom)))
                && ValidatorSeats.Row(m) is { State: SeatState.Seat } row
                && (ValidatorSeats.QuietAt(row, changePoint) ? hearsMost
                    : ValidatorSeats.QuietForItsKeysAt(row, changePoint) && row.LastSignOfLifeHeight < Math.Min(quietFrom, height - HeartbeatOverdueBlocks) && !Since(SentSeen, m, quietFrom)
                        && (_listeningFrom <= quietFrom || named.Contains(m)))).ToHashSet(StringComparer.Ordinal);

            string? notVoting = null;
            var final = Finality.LastFinal();
            if (final != null && Finality.OutageSince(changePoint) != null && FinalityVote.EpochOf(tip) - final.Epoch >= Finality.RegularVoteTargets
                && Finality.LastJustified() is { } justified)
            {
                var countable = new Countable();
                bool Heard(string voter, long t) => HeardInTime(voter, t, look, countable);
                var forAll = targets.Where(t => !listened.Contains(t) || DatedFarBack(FinalityVote.HeightOf(t))).ToHashSet();
                if (set.Members.Count(m => m == self || withoutVote.Contains(m) || targets.Count(t => Heard(m, t)) >= Finality.RegularVotesNeeded) * 2 > set.Reference)
                    notVoting = SeatRollCall.Encode(set.Members, Finality.VotersFor(justified.Epoch, look.Oldest, null, height)
                        .Where(v => v != self && targets.Count(t => forAll.Contains(t) || Heard(v, t) || look.CarriedInTime(v, t)) < Finality.RegularVotesNeeded).ToHashSet(StringComparer.Ordinal));
                else
                    notVoting = Said(changePoint)?.NotVoting;                                      // it cannot say this part
            }
            var says = new SeatRollCall.Statement(changePoint, SeatRollCall.Encode(set.Members, silent), notVoting);
            statement = says.Silent == null && says.NotVoting == null ? null : says;
            return true;
        }

        /// <summary>
        /// Whether this node noted that the checkpoint at <paramref name="height"/> was dated more than an hour before it came. From Globals.SignedReserveWaitHeight a validator does not sign one dated
        /// longer before it came to it than TermEnd.UnsignedSeconds, which one that came to another a moment sooner was not.
        /// </summary>
        private static bool DatedFarBack(long height) => height >= Globals.SignedReserveWaitHeight && VreeElection.DatedBackBy(height, height) > TermEnd.DatedBackSeconds;

        /// <summary>
        /// The members of <paramref name="set"/> that had no vote yet at the <paramref name="oldest"/> checkpoint judged (in P only since the
        /// last final one, so none while finality stands still, but for a whole exit time: Finality.VotersAsOf) and whose heartbeats
        /// reach this node: the last one came in so lately that the next is not overdue. They can name others too, so where this node
        /// counts whom it hears they count with those that vote. One that a block brought does not count: a node that is cut off
        /// from the seats may still get blocks.
        /// </summary>
        private static HashSet<string> HeardWithoutAVote(SeatSetRow set, long oldest, long height)
        {
            var arrived = set.Members.Where(m => LifeArrived.TryGetValue(m, out var at) && height - at <= HeartbeatOverdueBlocks).ToHashSet(StringComparer.Ordinal);
            if (arrived.Count > 0 && Finality.LastJustified() is { } last) arrived.ExceptWith(Finality.VotersFor(last.Epoch, oldest, null, height));
            return arrived;
        }

        /// <summary>
        /// How many members of <paramref name="set"/> are here as far as this node can tell: those whose votes it heard, those whose
        /// heartbeat waited in its mempool since the window <paramref name="opened"/>, and of those that had no vote yet at the
        /// <paramref name="oldest"/> checkpoint judged the ones whose next heartbeat is not overdue by what blocks carry. They can name
        /// others too, so they count with the rest.
        /// </summary>
        private static int Here(SeatSetRow set, HashSet<string> heard, long oldest, long opened, long height)
        {
            var voters = Finality.LastJustified() is { } last ? Finality.VotersFor(last.Epoch, oldest, null, height).ToHashSet(StringComparer.Ordinal) : new HashSet<string>();
            return set.Members.Count(m => heard.Contains(m) || Since(LifeSeen, m, opened)
                || (!voters.Contains(m) && ValidatorSeats.Row(m) is { } row && height - row.LastSignOfLifeHeight <= HeartbeatOverdueBlocks));
        }

        /// <summary>
        /// The roll call of this node's heartbeat for the block at <paramref name="height"/>, or null when it names nobody. While it
        /// cannot say (just started, or cut off) it repeats what its last one said, as a heartbeat without one takes that back.
        /// Never throws: a heartbeat is sent without it.
        /// </summary>
        internal static SeatRollCall.Statement? StatementFor(long height)
        {
            try
            {
                if (SeatRollCall.ChangePointJudged(height) is not long changePoint) return null;
                return TryJudge(height, out var statement) ? statement : Said(changePoint);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[RollCall] not said: {ex.Message}", "SeatRollCallService.StatementFor");
                return null;
            }
        }

        /// <summary>
        /// Whether this validator should send a heartbeat now, before its next regular one, so that the change point ahead reads
        /// what it says today: in the second half of the window, when that differs from what its last heartbeat there said.
        /// <paramref name="lastSentHeight"/> is the block of its last registration or heartbeat: a block takes one every
        /// TransactionValidatorService.ValidatorTxMinBlocks.
        /// </summary>
        internal static bool HeartbeatDue(long tip, long lastSentHeight)
        {
            if (SeatRollCall.ChangePointJudged(tip + 1) is not long changePoint || changePoint - tip > SeatRollCall.WindowBlocks / 2) return false;
            if (tip + 1 - lastSentHeight < TransactionValidatorService.ValidatorTxMinBlocks) return false;
            if (ValidatorSeats.Row(Globals.ValidatorAddress) is not { State: SeatState.Seat }) return false;
            return TryJudge(tip + 1, out var statement) && statement != Said(changePoint);
        }

        // ── Votes no block carries ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// While finality is stalled: for each checkpoint, passes on to the committee votes this node heard in time that no block
        /// carries yet. A seat heard by the others keeps its place, so one that sent its votes to everyone but the committee
        /// would hold finality up and never be named. In which order and to whom is drawn at random by each node, a few each turn of
        /// the loop, so together they cover every vote soon and no member is flooded; those a block carries meanwhile are left
        /// out. A vote too few members took is sent again at the next turns, <see cref="RelayTries"/> in all. Returns how many
        /// were sent.
        /// </summary>
        internal static async Task<int> RelayOnceAsync()
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (!Globals.IsChainSynced || !SeatRollCall.Active(tip + 1)) return 0;
            var self = Globals.ValidatorAddress;
            if (string.IsNullOrEmpty(self)) return 0;
            var target = NewestHeardTarget(tip);
            if (target > _relayTarget) (_relayTarget, _toRelay) = (target, null);
            else if (target < _relayTarget || _toRelay?.Count == 0) return 0;
            if (Finality.LastFinal() is not { } final || FinalityVote.EpochOf(tip) - final.Epoch < StalledEpochs) return 0;
            var committee = (CasterMembershipStore.GetForHeight(tip + 1)?.Casters.Where(c => c.Address != self).Select(c => c.PeerIP)
                    ?? Globals.BlockCasters.Where(c => c.ValidatorAddress != self).Select(c => c.PeerIP))
                .Where(ip => !string.IsNullOrEmpty(ip)).Select(ip => ip!.Replace("::ffff:", "")).Distinct().ToList();
            if (committee.Count == 0) return 0;
            if (_toRelay == null)
            {
                var countable = new Countable();
                var look = new Finality.VotingLook(target);
                _toRelay = FinalityVotePool.ForTarget(target).Where(r => HeardInTime(r.Vote.Voter, target, look, countable) && countable.Counts(r.Vote))
                    .OrderBy(_ => Random.Shared.Next()).Select(r => new Passing { Vote = r }).ToList();
                _begunATurn = Math.Max(RelayedATurn, (_toRelay.Count + BegunWithinTurns - 1) / BegunWithinTurns);
                PassedOn[target] = (Seconds(), Seconds());
            }
            var turn = new List<Passing>();
            for (var begun = 0; turn.Count < _toRelay.Count;)
            {
                var v = _toRelay[turn.Count];
                if (v.Turns == 0 && begun == _begunATurn) break;
                if (Finality.VoteCarried(target, v.Vote.Vote.Voter)) { _toRelay.RemoveAt(turn.Count); continue; }
                if (v.Turns++ == 0) { begun++; Offered[(v.Vote.Vote.Voter, target)] = Seconds(); }
                turn.Add(v);
            }
            var wanted = Math.Min(RelayTargets, committee.Count);
            var sends = turn.SelectMany(v => committee.Where(ip => !v.TakenBy.Contains(ip)).OrderBy(_ => Random.Shared.Next()).Take(wanted - v.TakenBy.Count)
                .Select(ip => (v.TakenBy, Ip: ip, Answer: FinalityVoteService.Post(ip, Newtonsoft.Json.JsonConvert.SerializeObject(new FinalityVoteMessage { Text = v.Vote.Vote.Text, Signature = v.Vote.Signature }))))).ToList();
            await Task.WhenAll(sends.Select(s => s.Answer));
            foreach (var (takenBy, ip, answer) in sends) if (answer.Result != null) takenBy.Add(ip);
            _toRelay.RemoveAll(v => v.TakenBy.Count >= wanted || v.Turns >= RelayTries);
            return sends.Count;
        }

        // ── Votes blocks held back ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// For how many of the last <see cref="Finality.RegularVoteTargets"/> checkpoints a committee must have held votes back. One
        /// that lets checkpoints be justified and none become final does it for about every second one.
        /// </summary>
        internal const int HeldBackNeeded = 3;
        /// <summary>
        /// The seconds a committee is given to carry votes passed on to it: casters gather every five, for one of the next blocks. A node
        /// catching up after it was cut off goes through the rest of the checkpoint faster than that: what it passes on by its
        /// own tip comes too late, and counts for nothing. At ten blocks a checkpoint, the custom testnet's, blocks at the
        /// pace casters keep (Globals.BlockTimeMin) leave that time, and much faster ones do not.
        /// </summary>
        internal static long CarriedWithinSeconds => Math.Max(30, Globals.FinalityEpochBlocks);

        /// <summary>
        /// This node's proof that the committee in office keeps finality standing still while checkpoints go on being justified, or
        /// null. A checkpoint is final once the next one is justified from it, so carrying enough votes for every second
        /// checkpoint only, or enough for some too late for the next, justifies checkpoints without end and makes none final. The proof:
        /// nothing became final for Globals.FinalityCensorshipEpochs epochs, and for <see cref="HeldBackNeeded"/> of the last
        /// checkpoints this node heard in time votes that would have justified it, had blocks not held them back
        /// (<see cref="Finality.HeldBack"/>). An honest committee is not blamed:
        /// <list type="bullet">
        /// <item>In an outage the votes are too few, and those there are get carried: nothing is held back.</item>
        /// <item>Only votes this node set out to pass on to the committee in time count (<see cref="RelayOnceAsync"/>), so votes shown
        /// to everyone but the committee do not count against it, nor what a node that was cut off or behind heard. Whether a
        /// member answered is not asked: one that holds votes back need not say so. Where more than a third of the voters are
        /// uncarried all of them count: so many do not hide theirs, and one node may have no time to send them all.</item>
        /// <item>Only checkpoints voted for in the term of the committee that made the tip count, none of the one before it.</item>
        /// <item>A voter known to have signed two votes for a checkpoint does not count, nor one whose bond is gone by now: the
        /// committee may hold only votes no block can carry.</item>
        /// </list>
        /// Judged at every call: <see cref="Finality.CommitteeCensorsVotes"/>, which asks, keeps the answer and knows when it no longer stands.
        /// </summary>
        internal static string? CommitteeHoldsBackVotes(long tipHeight) => CommitteeHoldsBackVotes(tipHeight, orHurries: false);

        /// <summary>
        /// The same, and with <paramref name="orHurries"/> a checkpoint counts too when the committee made the blocks of its voting too
        /// fast for votes to be heard, passed on and carried (<see cref="Hurried"/>): one that does so leaves no vote that it could
        /// be shown to hold back. Read only for ending a term, which two thirds of the electors must agree on
        /// (Finality.CommitteeStopsFinality).
        /// </summary>
        internal static string? CommitteeHoldsBackVotes(long tipHeight, bool orHurries)
        {
            if (!SeatRollCall.Active(tipHeight + 1) || Finality.LastFinal() is not { } final) return null;
            if (FinalityVote.EpochOf(tipHeight) - final.Epoch < Globals.FinalityCensorshipEpochs) return null;
            if (VreeElection.TermStartAt(tipHeight) is not long term) return null;
            var countable = new Countable();
            var look = new Finality.VotingLook(Finality.NewestDueTarget(tipHeight));
            var voters = new Dictionary<long, Finality.Quorum>();
            var heldBack = new List<long>();
            var hurried = orHurries ? Hurried(Finality.NewestDueTarget(tipHeight), final.Epoch, term) : new List<long>();
            foreach (var target in look.Targets.TakeWhile(t => Finality.VotingLook.OpensAt(t) >= term))
            {
                if (hurried.Contains(target) || !WasPassedOn(target)) continue;
                var heard = Votes.Where(v => v.Key.Target == target && v.Value.Length == 1 && HeardInTime(v.Key.Voter, target, look, countable))
                    .Select(v => v.Value[0].Vote).ToList();
                if (Finality.HeldBack(target, heard, voter => WasPassedOn(voter, target), tipHeight + 1, voters)) heldBack.Add(target);
            }
            if (heldBack.Count + hurried.Count < HeldBackNeeded) return null;
            var why = heldBack.Count == 0 ? "" : $", and blocks held back votes this node heard in time that would have justified epochs {string.Join(", ", heldBack)}";
            return $"nothing became final since epoch {final.Epoch}{why}{(hurried.Count == 0 ? "" : $", and the blocks for the votes on epochs {string.Join(", ", hurried)} came too fast to carry them")}";
        }

        /// <summary>
        /// The least time the blocks of half a checkpoint take at the pace casters keep: seven tenths of Globals.BlockTimeMin each. On
        /// 80,000 blocks of the custom testnet five blocks never took less than 42 seconds by their own times, nor 25 less than 279.
        /// </summary>
        private static long HalfTakesSeconds => Globals.FinalityEpochBlocks / 2 * Globals.BlockTimeMin / 1000 * 7 / 10;

        /// <summary>
        /// The checkpoints after <paramref name="final"/>, of those voted for since <paramref name="term"/>, for whose votes the committee left no
        /// time: the newest first, no more than are needed. Votes are heard in the first half of the blocks between two checkpoints and
        /// passed on and carried in the second; one half that came in less than <see cref="HalfTakesSeconds"/>, and than a committee
        /// needs to carry votes and half a minute, is enough. Read as far back as finality stands still: fast blocks and slow ones may
        /// alternate over more checkpoints than votes are kept for. One that was justified in time, so that the next could make it
        /// final, does not count. By when this node took the blocks and never by their own times, which each producer writes, up to a
        /// minute ahead of the clock and as far behind it as it likes. What this node may have taken while it caught up counts once
        /// (<see cref="WaitedSince"/>, <see cref="FellBehind"/>).
        /// </summary>
        internal static List<long> Hurried(long newest, long final, long term)
        {
            var (found, half) = (new List<long>(), Globals.FinalityEpochBlocks / 2);
            bool Counts(long target) => target > final && Finality.VotingLook.OpensAt(target) >= term;
            bool InTime(long target) => Finality.Checkpoint(target) is { Justified: true } row && row.JustifiedAtHeight <= Finality.VotingLook.OpensAt(target + 1);
            for (var end = Finality.VotingLook.OpensAt(newest + 1); found.Count < HeldBackNeeded && Counts(FinalityVoteService.TargetEpochAt(end - half)); end -= half)
            {
                var (start, fast) = (end, new List<long>());
                for (; Took(start - half, start) is long took && took < HalfTakesSeconds; start -= half)
                {
                    var target = FinalityVoteService.TargetEpochAt(start - half);
                    if (took < CarriedWithinSeconds + 30 && fast.LastOrDefault(-1) != target && Counts(target) && !InTime(target)) fast.Add(target);
                }
                if (start == end) continue;
                var since = fast.Count == 0 ? null : WaitedSince(start, end) ?? (FellBehind(start, end) ? start : null);
                found.AddRange(since == null ? fast : fast.Take(1));
                end = since ?? start;                                                               // and past the half before it, which was not fast
            }
            return found.Take(HeldBackNeeded).ToList();
        }

        /// <summary>When this node took a block, or the nearest before it that it noted: a rollback takes out the time of the block it goes back to.</summary>
        private static long? Taken(long height)
        {
            for (var h = height; h > height - Globals.FinalityEpochBlocks / 2; h--)
                if (VreeElection.ArrivalAt(h) is long at) return at;
            return null;
        }

        /// <summary>The seconds between this node taking one block and a later one, or null when it noted none about there.</summary>
        private static long? Took(long from, long to) => Taken(from) is long before && Taken(to) is long after ? after - before : null;

        /// <summary>Whether a committee can have made the blocks from one to another in so many seconds: at its pace, less a tenth.</summary>
        private static bool Suffices(long seconds, long from, long to) => seconds >= (to - from) * Globals.BlockTimeMin / 1000 * 9 / 10;

        /// <summary>
        /// Where this node began to catch up after nothing reached it, if it took the blocks from <paramref name="start"/> to <paramref name="end"/>,
        /// which came faster than a committee makes them, while it did; or null. It waited so long for a block, or a few, that all since can have
        /// been made meanwhile. A committee that makes them fast has kept nobody waiting: only a wait twice as long as an election needs
        /// to open counts. A node that catches up may pause: that explains too little, and the look goes on to where it went along
        /// with the chain, over no more than <see cref="Finality.RegularVoteTargets"/> pauses.
        /// </summary>
        private static long? WaitedSince(long start, long end)
        {
            var half = Globals.FinalityEpochBlocks / 2;
            var spent = Took(start, end) ?? 0;                                                      // on taking them, and on waits no committee causes
            for (var pauses = 0; pauses < Finality.RegularVoteTargets; start -= half)
            {
                if (Took(start - half, start) is not long took) return null;
                if (took < HalfTakesSeconds) { spent += took; continue; }
                pauses++;
                var (stood, moved, last) = (0L, 0L, Taken(start - half) ?? 0);
                for (var h = start - half + 1; h <= start; h++)
                {
                    if (VreeElection.ArrivalAt(h) is not long at) continue;
                    var one = at - last;
                    last = at;
                    if (one >= 2 * VreeElection.ElectSeconds) stood += one;
                    moved += Math.Min(one, Globals.BlockTimeMin / 1000);
                }
                if (Suffices(spent + stood, start, end)) return start;
                if (moved >= HalfTakesSeconds) return null;
                spent += moved + stood;
            }
            return null;
        }

        /// <summary>
        /// Whether this node may have fallen behind bit by bit, as it took blocks slower than they were made, and then taken the blocks from
        /// <paramref name="start"/> to <paramref name="end"/> as it caught up: with some of those before them they came no faster than a
        /// committee makes blocks. Or it did not note when it took those before, as after a start or several rollbacks. A committee may make
        /// slow blocks first and then fast ones, and all see it alike. So this explains no more than <see cref="Finality.RegularVoteTargets"/>
        /// checkpoints, by what came over the <see cref="Globals.FinalityOutageEpochs"/> before.
        /// </summary>
        private static bool FellBehind(long start, long end)
        {
            if (end - start > Finality.RegularVoteTargets * Globals.FinalityEpochBlocks) return false;
            for (var from = start; from >= start - Globals.FinalityOutageEpochs * Globals.FinalityEpochBlocks; from -= Globals.FinalityEpochBlocks / 2)
                if (Took(from, end) is not long all || Suffices(all, from, end)) return true;
            return false;
        }

        /// <summary>
        /// Whether this node began to pass on to the committee, with time to carry them (<see cref="CarriedWithinSeconds"/>), the votes
        /// for a checkpoint it had heard in time and no block carried. Read from what its loop did and when, not from the tip having
        /// moved past: a few blocks made at once hide nothing, and a node that was behind counts nothing.
        /// </summary>
        internal static bool WasPassedOn(long target) => ListenedSince(target) && PassedOn.TryGetValue(target, out var passed) && passed.InTimeUntil - passed.At >= CarriedWithinSeconds;

        /// <summary>Whether this node passed on <paramref name="voter"/>'s vote for a checkpoint itself, with that time to carry it.</summary>
        internal static bool WasPassedOn(string voter, long target) => WasPassedOn(target)
            && Offered.TryGetValue((voter, target), out var at) && PassedOn.TryGetValue(target, out var passed) && passed.InTimeUntil - at >= CarriedWithinSeconds;

        internal static void ResetForTests()
        {
            NoteTakenBack();
            Votes.Clear();
            VoteSeen.Clear();
            LifeSeen.Clear();
            LifeArrived.Clear();
            LifeToWrite.Clear();
            _lifeRead = false;
            SentSeen.Clear();
            Missed.Clear();
            PassedOn.Clear();
            Offered.Clear();
            Seconds = () => Environment.TickCount64 / 1000;
            _listeningFrom = _highestTip = _prunedAtEpoch = _relayTarget = _mempoolReadAt = -1;
            _toRelay = null;
        }
    }
}
