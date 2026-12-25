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
        /// <summary>The most votes for one checkpoint this node passes on, and to how many of the committee it sends each.</summary>
        internal const int MostRelayed = 16;
        internal const int RelayTargets = 2;
        /// <summary>The most turns of the loop, a checkpoint, in which it sends them: the first, and again while members do not take them.</summary>
        internal const int RelayTries = 3;
        /// <summary>Epochs finality trails the tip by before votes are passed on: more than it does while every vote is carried in time.</summary>
        internal const int StalledEpochs = 4;
        /// <summary>A tip that moved more than this many blocks between two looks (seconds apart) was behind: votes sent meanwhile were not heard.</summary>
        internal const int CaughtUpBlocks = 5;

        private sealed record HeardVote(FinalityVote Vote, long AtTip);
        private static readonly ConcurrentDictionary<(string Voter, long Target), HeardVote[]> Votes = new();
        private static readonly ConcurrentDictionary<string, long> LifeSeen = new(StringComparer.Ordinal);
        /// <summary>The checkpoints voted for while this node was behind.</summary>
        private static readonly ConcurrentDictionary<long, bool> Missed = new();
        private static long _listeningFrom = -1, _highestTip = -1, _prunedAtEpoch = -1, _relayTarget = -1, _mempoolReadAt = -1;
        private static int _relayTries;
        /// <summary>The votes for <see cref="_relayTarget"/> still to pass on, each with the members that took it; null before they are chosen.</summary>
        private static List<(FinalityVotePool.Received Vote, HashSet<string> TakenBy)>? _toRelay;

        /// <summary>The validators whose registration or heartbeat waits in this node's mempool. Test seam.</summary>
        internal static Func<IEnumerable<string>> WaitingLife = () => TransactionData.GetPool() is { } pool
            ? TransactionData.WaitingRows(pool, x => x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT || x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER)
                .Select(x => x.FromAddress)
            : Enumerable.Empty<string>();

        // ── Listening ───────────────────────────────────────────────────────────────────────────────────────

        /// <summary>A vote the pool took (its voter's, validly signed, for this chain): kept past the pool's epochs, at most two a voter and target.</summary>
        internal static void NoteVote(FinalityVote vote)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (tip + SeatRollCall.LongestWindowBlocks < Globals.SeatRollCallHeight) return;
            Votes.AddOrUpdate((vote.Voter, vote.TargetEpoch), _ => new[] { new HeardVote(vote, tip) },
                (_, held) => held.Length >= 2 ? held : held.Append(new HeardVote(vote, tip)).ToArray());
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
            if (_listeningFrom < 0 || !Globals.IsChainSynced || _highestTip - tip > Globals.FinalityEpochBlocks) _listeningFrom = _highestTip = tip;
            var newest = FinalityVoteService.TargetEpochAt(tip);
            if (tip - _highestTip > CaughtUpBlocks)
                for (var t = newest; t > newest - Finality.RegularVoteTargets - 3 && HeardInTimeThrough(t) >= _highestTip; t--) Missed[t] = true;
            _highestTip = Math.Max(_highestTip, tip);
            if (tip != _mempoolReadAt && SeatRollCall.ChangePointJudged(tip + 1) != null)
            {
                _mempoolReadAt = tip;
                foreach (var address in WaitingLife()) if (!string.IsNullOrEmpty(address)) LifeSeen[address] = tip;
            }
            var epoch = FinalityVote.EpochOf(tip);
            if (epoch == _prunedAtEpoch) return;
            _prunedAtEpoch = epoch;
            foreach (var key in Votes.Keys.Where(k => k.Target < epoch - Finality.RegularVoteTargets - 3).ToList()) Votes.TryRemove(key, out _);
            foreach (var target in Missed.Keys.Where(t => t < epoch - Finality.RegularVoteTargets - 3).ToList()) Missed.TryRemove(target, out _);
            foreach (var old in LifeSeen.Where(l => l.Value < tip - SeatRollCall.WindowBlocks).ToList()) LifeSeen.TryRemove(old);
        }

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
                    _targets[v.TargetEpoch] = target = (BlockchainData.GetBlockByHeight(height)?.Hash, CheckpointCommitment.At(height)?.Commitment);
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
        private static bool ListenedTo(long target) =>
            _listeningFrom >= 0 && _listeningFrom <= Finality.VotingLook.OpensAt(target) && !Missed.ContainsKey(target);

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
        /// reference, as then it is the one that is cut off. A checkpoint whose votes it missed counts for everyone.
        /// From Globals.KeyHoldersBySeatHeight, when blocks show no more than half of the reference alive either
        /// (ValidatorSeats.FewShowLife), it need not be cut off: it names those it did not hear from that the change point could
        /// take off their keys' count but not suspend. Whom it could suspend is still named only by a node that hears more than half.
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
            var hearsMost = heard.Count * 2 > set.Reference;
            if (!hearsMost && (changePoint < Globals.KeyHoldersBySeatHeight
                || !ValidatorSeats.FewShowLife(set, set.Members.Select(m => ValidatorSeats.Row(m)).OfType<ValidatorSeatRow>().Where(r => r.State == SeatState.Seat), height))) return false;
            var silent = set.Members.Where(m => !heard.Contains(m) && !LifeSeen.ContainsKey(m)
                && ValidatorSeats.Row(m) is { State: SeatState.Seat } row
                && (ValidatorSeats.QuietAt(row, changePoint) ? hearsMost : ValidatorSeats.QuietForItsKeysAt(row, changePoint))).ToHashSet(StringComparer.Ordinal);

            string? notVoting = null;
            var final = Finality.LastFinal();
            if (final != null && Finality.OutageSince(changePoint) != null && FinalityVote.EpochOf(tip) - final.Epoch >= Finality.RegularVoteTargets
                && Finality.LastJustified() is { } justified)
            {
                var countable = new Countable();
                bool Heard(string voter, long t) => HeardInTime(voter, t, look, countable);
                if (set.Members.Count(m => m == self || targets.Count(t => Heard(m, t)) >= Finality.RegularVotesNeeded) * 2 > set.Reference)
                    notVoting = SeatRollCall.Encode(set.Members, Finality.VotersFor(justified.Epoch, null, height)
                        .Where(v => v != self && targets.Count(t => !listened.Contains(t) || Heard(v, t) || look.CarriedInTime(v, t)) < Finality.RegularVotesNeeded).ToHashSet(StringComparer.Ordinal));
                else
                    notVoting = Said(changePoint)?.NotVoting;                                      // it cannot say this part
            }
            var says = new SeatRollCall.Statement(changePoint, SeatRollCall.Encode(set.Members, silent), notVoting);
            statement = says.Silent == null && says.NotVoting == null ? null : says;
            return true;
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
        /// would hold finality up and never be named. Which votes and to whom is drawn at random by each node, a few each, so
        /// together they cover every vote and no member is flooded. A vote too few members took is sent again at the next turns
        /// of the loop, <see cref="RelayTries"/> in all. Returns how many were sent.
        /// </summary>
        internal static async Task<int> RelayOnceAsync()
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (!Globals.IsChainSynced || !SeatRollCall.Active(tip + 1)) return 0;
            var self = Globals.ValidatorAddress;
            if (string.IsNullOrEmpty(self)) return 0;
            var target = NewestHeardTarget(tip);
            if (target > _relayTarget) (_relayTarget, _relayTries, _toRelay) = (target, 0, null);
            else if (target < _relayTarget || _relayTries >= RelayTries || _toRelay?.Count == 0) return 0;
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
                    .Where(r => !Finality.VoteCarried(target, r.Vote.Voter)).OrderBy(_ => Random.Shared.Next()).Take(MostRelayed)
                    .Select(r => (r, new HashSet<string>(StringComparer.Ordinal))).ToList();
            }
            else _toRelay.RemoveAll(v => Finality.VoteCarried(target, v.Vote.Vote.Voter));
            _relayTries++;
            var wanted = Math.Min(RelayTargets, committee.Count);
            var sends = _toRelay.SelectMany(v => committee.Where(ip => !v.TakenBy.Contains(ip)).OrderBy(_ => Random.Shared.Next()).Take(wanted - v.TakenBy.Count)
                .Select(ip => (v.TakenBy, Ip: ip, Answer: FinalityVoteService.Post(ip, Newtonsoft.Json.JsonConvert.SerializeObject(new FinalityVoteMessage { Text = v.Vote.Vote.Text, Signature = v.Vote.Signature }))))).ToList();
            await Task.WhenAll(sends.Select(s => s.Answer));
            foreach (var (takenBy, ip, answer) in sends) if (answer.Result != null) takenBy.Add(ip);
            _toRelay.RemoveAll(v => v.TakenBy.Count >= wanted);
            return sends.Count;
        }

        internal static void ResetForTests()
        {
            Votes.Clear();
            LifeSeen.Clear();
            Missed.Clear();
            _listeningFrom = _highestTip = _prunedAtEpoch = _relayTarget = _mempoolReadAt = -1;
            (_relayTries, _toRelay) = (0, null);
        }
    }
}
