using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The fee counts for fifty blocks, and a validator that takes a start by then keeps the place for the starts after it. One that sat
    /// out just then took none, and was asked for the fee again when the floor needed it an hour later: a creation that had paid ended for
    /// one validator that was a block behind, or busy for a moment, or remembered for an earlier failure. A place is held for the creation at
    /// each of them now, beside the attempts they sit out.
    /// </summary>
    public partial class FrostDkgSittingOutTests
    {
        /// <summary>
        /// Validators that are all full and see the fee for as long as it counts; as many as the floor can spare fail slowly, one after
        /// another. The chain's height is the time: an attempt that fails at its last step takes twenty-six blocks, one that is refused five seconds.
        /// </summary>
        private sealed class Timed : IDisposable
        {
            private readonly Block _prior = Globals.LastBlock;
            private readonly Func<TimeSpan, Task> _priorWait = FrostMPCService.WaitBetweenAttempts;
            private readonly Dictionary<string, long> _place = new(StringComparer.Ordinal);
            private long _paidAt = long.MinValue / 2;
            public readonly List<VBTCValidator> All;
            public readonly List<string> Slow;
            /// <summary>The blocks a validator is behind.</summary>
            public readonly Dictionary<string, int> Behind = new(StringComparer.Ordinal);
            /// <summary>The attempts a validator has no room in, for a reason no fee answers.</summary>
            public readonly Dictionary<string, int[]> NoRoomIn = new(StringComparer.Ordinal);
            /// <summary>For so many blocks after the fee, a validator has no room for it either: others hold its places that paid more.</summary>
            public readonly Dictionary<string, int> FullFor = new(StringComparer.Ordinal);
            /// <summary>The fee a validator without room says would win a place.</summary>
            public readonly Dictionary<string, decimal> Names = new(StringComparer.Ordinal);
            /// <summary>These keep no place, as validators of an older version do not.</summary>
            public readonly HashSet<string> Older = new(StringComparer.Ordinal);
            /// <summary>These have places free, and need no fee.</summary>
            public readonly HashSet<string> Roomy = new(StringComparer.Ordinal);
            /// <summary>These answer nothing.</summary>
            public readonly HashSet<string> Silent = new(StringComparer.Ordinal);
            /// <summary>These take the start, and have no room for the ceremony minutes after it: so many times.</summary>
            public readonly Dictionary<string, int> NoRoomAfterTheStart = new(StringComparer.Ordinal);
            /// <summary>Those of them that gave the creation's place to another.</summary>
            public readonly HashSet<string> GivesItsPlaceAway = new(StringComparer.Ordinal);
            /// <summary>These fail once the start is taken, together with those that have no room then.</summary>
            public readonly HashSet<string> FailsAfterTheStart = new(StringComparer.Ordinal);
            public readonly List<HashSet<string>> Asked = new();
            /// <summary>For each attempt: whether nobody is left out for the upload budget.</summary>
            public readonly List<bool> WholeSet = new();
            /// <summary>The validators a place is held at, for each attempt.</summary>
            public readonly List<HashSet<string>> Held = new();
            public int Paid;
            public bool CanPay = true;
            /// <summary>What the owner's other transactions pay, once the priority fee was.</summary>
            public decimal OtherFees;
            /// <summary>The fee the owner chose.</summary>
            public decimal? Chosen;
            /// <summary>The blocks that passed since the fee, as each attempt with it started.</summary>
            public readonly List<long> AskedAt = new();
            /// <summary>Of <see cref="FullFor"/>: those where this node's network has as many ceremonies as it may.</summary>
            public readonly HashSet<string> AtTheirMost = new(StringComparer.Ordinal);
            /// <summary>The blocks waited for between two attempts, each time.</summary>
            public readonly List<long> Waited = new();
            /// <summary>The blocks after the fee from which the floor needs one more; and the attempts that had too few for it then.</summary>
            public int? OneMoreAfter;
            public int Short;
            private int NeededNow => Needed + (Paid > 0 && Globals.LastBlock.Height >= _paidAt + OneMoreAfter ? 1 : 0);
            /// <summary>For how long yet the starts signed beforehand are good, in seconds.</summary>
            public int SignedFor = FrostSessionStorage.DKG_START_MAX_AGE_SECONDS;
            /// <summary>Called as an attempt starts, with its number.</summary>
            public Action<int>? Starts;

            public Timed(int n, int? slow = null)
            {
                All = Validators(n);
                Needed = Needed(n);
                Slow = All.TakeLast(slow ?? n - Needed).Select(v => v.ValidatorAddress).ToList();
                Globals.LastBlock = new Block { Height = 1_000 };
                FrostSessionStorage.TicketFeesForTests = _ => Globals.LastBlock.Height >= _paidAt && Globals.LastBlock.Height < _paidAt + FrostSessionStorage.DkgTicketBlocks ? (Chosen ?? FrostSessionStorage.DkgPriorityFeePerPlace) + OtherFees : Paid > 0 ? OtherFees : 0M;
                FrostSessionStorage.BlocksAFeeStillCountsForTests = (_, _) => Math.Max(-1, _paidAt + FrostSessionStorage.DkgTicketBlocks - 1 - Globals.LastBlock.Height);
                FrostMPCService.BlocksPassForTests = count => { Waited.Add(count); BlocksPass((int)count); return Task.CompletedTask; };
                FrostMPCService.WaitBetweenAttempts = time => { SecondsPass((int)Math.Ceiling(time.TotalSeconds)); return Task.CompletedTask; };
            }

            public int Needed { get; }
            public void Dispose()
            {
                (Globals.LastBlock, FrostMPCService.PlacesHeldForTests, FrostMPCService.BlocksPassForTests) = (_prior, null, null);
                (FrostSessionStorage.TicketFeesForTests, FrostSessionStorage.BlocksAFeeStillCountsForTests) = (null, null);
                FrostMPCService.WaitBetweenAttempts = _priorWait;
            }
            private void BlocksPass(int count) => (_seconds, Globals.LastBlock) = (0, new Block { Height = Globals.LastBlock.Height + count });
            private int _seconds;                                                                // since the last block
            public void SecondsPass(int count)
            {
                if ((_seconds += count) < 12) return;
                var rest = _seconds - 12;
                BlocksPass(1);
                _seconds = rest;
            }

            /// <summary>What a validator says to a start, or null once it takes it: it has the creation's place from then on, unless it is of an older version.</summary>
            private string? Refuses(string a, long height, bool busy = true)
            {
                var paidAt = _paidAt + (Behind.TryGetValue(a, out var behind) ? behind : 0);
                var counts = height >= paidAt && height < paidAt + FrostSessionStorage.DkgTicketBlocks;
                var kept = HasPlace(a, height);
                if (busy && NoRoomIn.TryGetValue(a, out var attempts) && attempts.Contains(Asked.Count)) return "refused the DKG start (HTTP 429)";
                if (Paid > 0 && FullFor.TryGetValue(a, out var blocks) && height < _paidAt + blocks) return "refused the DKG start (HTTP 429)";
                if (!counts && !kept && !Roomy.Contains(a)) return FrostMPCService.PriorityFeeNeededFailure;
                _place[a] = height;
                return null;
            }

            private bool HasPlace(string a, long height) => !Older.Contains(a) && _place.TryGetValue(a, out var since) && height - since <= FrostSessionStorage.DKG_PLACE_KEPT_SECONDS / 12;

            private Task<FrostMPCService.DkgAttempt> Run(string uid, string session, List<VBTCValidator> participants, PreSignedLeaderAuth? auth, bool wholeSet)
            {
                var (height, attempt, here) = (Globals.LastBlock.Height, new FrostMPCService.DkgAttempt { Error = "failed" }, participants.Select(p => p.ValidatorAddress).ToList());
                Asked.Add(here.ToHashSet(StringComparer.Ordinal));
                if (here.Count < NeededNow) Short++;
                if (Paid > 0) AskedAt.Add(height - _paidAt);
                Starts?.Invoke(Asked.Count);
                WholeSet.Add(wholeSet);
                attempt.KeepPlaces.UnionWith(here.Where(a => !Older.Contains(a)));
                foreach (var a in here.Where(Silent.Contains)) attempt.Failed[a] = "did not answer";
                foreach (var a in here.Where(a => !Slow.Contains(a) && !Silent.Contains(a)))
                    if (Refuses(a, height) is { } why)
                    {
                        attempt.Failed[a] = why;
                        attempt.Busy.Add(a);
                        if (why != FrostMPCService.PriorityFeeNeededFailure && AtTheirMost.Contains(a)) attempt.AtItsMost.Add(a);
                        if (why == FrostMPCService.PriorityFeeNeededFailure) { if (!Older.Contains(a)) attempt.FeeThatWins[a] = FrostSessionStorage.DkgPriorityFeePerPlace; }
                        else if (Names.TryGetValue(a, out var wins)) attempt.FeeThatWins[a] = wins;
                    }
                // Asked once the others have answered: for a few seconds after a refusal, else for half a minute. Later in the attempt a start
                // refused for want of a place is not taken any more (FrostSessionStorage.DKG_FEE_ASKED_SECONDS): only one that has the
                // creation's place, and was too busy to look at the start, takes it then.
                foreach (var a in Held[^1])
                    if (Refuses(a, height) != null && attempt.Failed.Count == 0) Refuses(a, height + 2, busy: !HasPlace(a, height + 2));
                if (attempt.Failed.Count > 0)
                {
                    SecondsPass(5);
                    return Task.FromResult(attempt);
                }
                attempt.Began = true;
                foreach (var a in here.Where(a => NoRoomAfterTheStart.TryGetValue(a, out var times) && times > 0))
                {
                    NoRoomAfterTheStart[a]--;
                    attempt.Failed[a] = "did not provide a Round 1 commitment (it had no room left for the ceremony)";
                    attempt.Busy.Add(a);
                    if (GivesItsPlaceAway.Contains(a) && _place.Remove(a)) attempt.LostPlace.Add(a);
                }
                foreach (var a in here.Where(FailsAfterTheStart.Contains)) attempt.Failed[a] = "did not hand out its Round 2 shares";
                if (attempt.Failed.Count > 0) BlocksPass(16);
                else if (here.FirstOrDefault(Slow.Contains) is { } slow)
                {
                    attempt.Failed[slow] = "did not finish the key ceremony";
                    BlocksPass(26);
                }
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                return Task.FromResult(attempt);
            }

            /// <summary>Runs the creation; <paramref name="signed"/>: with as many attempts as a web wallet's owner signed.</summary>
            public Task<FrostMPCService.FrostDkgRun> Create(int? signed = null)
            {
                FrostMPCService.AttemptRunnerForTests = Run;
                FrostMPCService.PlacesHeldForTests = held => Held.Add(held.Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal));
                var starts = signed is { } count ? Delegated(count) : null;
                starts?.ForEach(start => start.StartTimestamp += SignedFor - FrostSessionStorage.DKG_START_MAX_AGE_SECONDS);
                return FrostMPCService.CoordinateDKGCeremony("c", "xOwner", All, 51, preSignedAuths: starts, participantShortfall: k => k >= NeededNow ? null : $"Only {k} of the {NeededNow} needed",
                    priorityFee: Chosen, payPriorityFee: Pays);
            }

            public Task<bool> Pays()
            {
                if (!CanPay) return Task.FromResult(false);
                Paid++;
                BlocksPass(2);
                _paidAt = Globals.LastBlock.Height;
                return Task.FromResult(true);
            }
        }

        /// <summary>
        /// Validators that the creation needs stay full though the fee is paid, and each has a place again some blocks later: whenever that is while
        /// the fee counts, the creation completes with them. An attempt that is refused is over in seconds: made one after another, all
        /// of them were made in the first half of that time.
        /// </summary>
        [Theory]
        [InlineData(5, null)]
        [InlineData(40, null)]
        [InlineData(512, null)]
        [InlineData(5, 3)]    // one is asked for the fee, and two are left
        [InlineData(40, 6)]
        [InlineData(40, 20)]
        [InlineData(162, 40)]
        public async Task ValidatorsThatStayFull_AreAskedForAsLongAsTheFeeCounts(int n, int? signed)
        {
            for (var blocks = 1; blocks < FrostSessionStorage.DkgTicketBlocks - 1; blocks++)
            {
                using var network = new Timed(n, slow: 0);
                foreach (var v in network.All.Take(n - network.Needed + 1)) network.FullFor[v.ValidatorAddress] = blocks;
                var run = await network.Create(signed);
                Assert.True(run.Result != null, $"full for {blocks} blocks: {run.Error} after {run.Attempts} attempts, asked at {string.Join(" ", network.AskedAt)}");
                Assert.Equal((1, 0), (network.Paid, run.Excluded.Count));
                // One a block at the most, so what is left of them is there for those that fail later.
                Assert.Equal(network.AskedAt.Distinct(), network.AskedAt);
                if (signed == null) Assert.All(network.Waited, wait => Assert.Equal(1, wait));    // more attempts than blocks: 216 of them at 512
            }
        }

        /// <summary>
        /// Once the fee is paid, one where this node's network has as many ceremonies as it may is waited for in its own way as well, for up to 150
        /// seconds at a time. The creation completes with it, and with those that are full for anything else, unless the place comes free in the
        /// last blocks the fee counts in: one of those waits may go past them.
        /// </summary>
        [Theory]
        [InlineData(5, null, 0)]
        [InlineData(5, 6, 0)]
        [InlineData(5, 20, 0)]
        [InlineData(40, null, 0)]
        [InlineData(40, null, 2)]
        [InlineData(40, 20, 2)]
        [InlineData(162, 40, 5)]
        public async Task OneAtItsNetworksMost_AndOneThatStaysFull_AreAskedForAsLongAsTheFeeCounts(int n, int? signed, int stayFull)
        {
            for (var blocks = 1; blocks <= FrostSessionStorage.DkgTicketBlocks - 14; blocks++)
            {
                using var network = new Timed(n, slow: 0);
                foreach (var (v, i) in network.All.Take(n - network.Needed + 1).Select((v, i) => (v.ValidatorAddress, i)))
                {
                    network.FullFor[v] = blocks;
                    if (i >= stayFull) network.AtTheirMost.Add(v);
                }
                var run = await network.Create(signed);
                Assert.True(run.Result != null, $"full for {blocks} blocks: {run.Error} after {run.Attempts} attempts, asked at {string.Join(" ", network.AskedAt)}");
                Assert.Equal(1, network.Paid);
            }
        }

        /// <summary>The floor goes by the tip, which moves on while a place is waited for: no start is sent with too few for it then.</summary>
        [Fact]
        public async Task TheFloorThatRisesDuringTheWait_IsMetByTheNextAttempt()
        {
            using var network = new Timed(40, slow: 0) { OneMoreAfter = 1 };
            network.FullFor[network.All[0].ValidatorAddress] = 1;
            foreach (var v in network.All.TakeLast(40 - network.Needed)) FrostMPCService.RecentDkgFailures[v.ValidatorAddress] = (long.MaxValue, "did not finish the key ceremony");
            var run = await network.Create();
            Assert.True(run.Result != null, run.Error);
            Assert.Equal((3, 1, 0), (run.Attempts, network.Paid, network.Short));
            Assert.InRange(run.Result!.ParticipantAddresses.Count, network.Needed + 1, 40);
        }

        /// <summary>
        /// The starts a web wallet's owner signed may lapse before the fee counts no more: the attempts left are made by then, and none is kept for a
        /// time in which no validator would take it.
        /// </summary>
        [Theory]
        [InlineData(330, 25)]
        [InlineData(FrostSessionStorage.DKG_START_MAX_AGE_SECONDS, 48)]
        public async Task TheLastSignedStart_IsSentWhileItIsGood(int signedFor, int lastWaitAtMost)
        {
            using var network = new Timed(5, slow: 0) { SignedFor = signedFor };
            foreach (var v in network.All) network.FullFor[v.ValidatorAddress] = 64;
            var run = await network.Create(signed: 3);
            Assert.Null(run.Result);
            Assert.Equal((1, 3), (network.Paid, run.Attempts));
            Assert.InRange(Assert.Single(network.Waited), lastWaitAtMost - 2, lastWaitAtMost);
        }

        public enum SatOut { ABlockBehindTheFee, ThreeBlocksBehindTheFee, RememberedForAnEarlierFailure, BusyForAMoment, BusyWhenItHadItsPlace, BusyAtTwoMoments, FullTwiceBeforeTheFee, OutbidBeforeTheFee }

        /// <summary>Whatever kept a few validators out while the fee counted, the creation completes with all the slow failing ones the floor can spare.</summary>
        [Theory]
        [InlineData(40, SatOut.ABlockBehindTheFee)]
        [InlineData(162, SatOut.ABlockBehindTheFee)]
        [InlineData(512, SatOut.ABlockBehindTheFee)]
        [InlineData(162, SatOut.ThreeBlocksBehindTheFee)]
        [InlineData(512, SatOut.ThreeBlocksBehindTheFee)]
        [InlineData(40, SatOut.RememberedForAnEarlierFailure)]
        [InlineData(162, SatOut.RememberedForAnEarlierFailure)]
        [InlineData(512, SatOut.RememberedForAnEarlierFailure)]
        [InlineData(162, SatOut.BusyForAMoment)]
        [InlineData(40, SatOut.BusyWhenItHadItsPlace)]
        [InlineData(162, SatOut.BusyWhenItHadItsPlace)]
        [InlineData(512, SatOut.BusyWhenItHadItsPlace)]
        [InlineData(162, SatOut.BusyAtTwoMoments)]
        [InlineData(40, SatOut.FullTwiceBeforeTheFee)]
        [InlineData(162, SatOut.FullTwiceBeforeTheFee)]
        [InlineData(512, SatOut.FullTwiceBeforeTheFee)]
        [InlineData(40, SatOut.OutbidBeforeTheFee)]
        [InlineData(162, SatOut.OutbidBeforeTheFee)]
        [InlineData(512, SatOut.OutbidBeforeTheFee)]
        public async Task ValidatorsThatSatOut_TakeTheirPlacesWhileTheFeeCounts(int n, SatOut why)
        {
            using var network = new Timed(n);
            foreach (var a in network.All.Take(3).Select(v => v.ValidatorAddress))
            {
                if (why == SatOut.ABlockBehindTheFee) network.Behind[a] = 1;
                if (why == SatOut.ThreeBlocksBehindTheFee) network.Behind[a] = 3;
                if (why == SatOut.RememberedForAnEarlierFailure) FrostMPCService.RecentDkgFailures[a] = (long.MaxValue, "did not finish the key ceremony");
                if (why == SatOut.BusyForAMoment) network.NoRoomIn[a] = new[] { 2 };        // the attempt after the fee
                if (why == SatOut.BusyWhenItHadItsPlace) network.NoRoomIn[a] = new[] { 6 }; // when the fee counts no more
                if (why == SatOut.BusyAtTwoMoments) network.NoRoomIn[a] = new[] { 3, 6 };
                if (why is SatOut.FullTwiceBeforeTheFee or SatOut.OutbidBeforeTheFee) network.NoRoomIn[a] = new[] { 1, 2 };
                if (why == SatOut.OutbidBeforeTheFee) network.Names[a] = 1.01M; // more than the fee
            }
            var run = await network.Create();
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((network.Needed, 1), (run.Result!.ParticipantAddresses.Count, network.Paid));
            Assert.Equal(network.Slow.OrderBy(a => a, StringComparer.Ordinal), run.Excluded.Keys.OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// Once the fee is paid, one that is needed and has no room is asked again with the next block, and is never dropped for that: it may get a place for as long
        /// as the fee counts. That holds as well where the floor cannot be met by those that keep places.
        /// </summary>
        [Theory]
        [InlineData(5, 1, 0, true, 3)]    // every validator is needed
        [InlineData(5, 49, 0, true, 51)]
        [InlineData(5, 56, 0, false, 64)] // by then the fee counts no more
        [InlineData(20, 20, 0, true, 22)]
        [InlineData(5, 1, 1, true, 3)]
        [InlineData(5, 2, 1, true, 4)]
        [InlineData(40, 2, 4, true, 4)]   // as many of an older version as the floor can spare
        [InlineData(40, 2, 5, true, 4)]
        public async Task OneThatIsNeededAndHasNoRoom_IsAskedAgain_OnceTheFeeIsPaid(int n, int refusals, int older, bool done, int attempts)
        {
            using var network = new Timed(n);
            foreach (var v in network.All.TakeLast(older)) network.Older.Add(v.ValidatorAddress);
            foreach (var a in network.All.Take(n - network.Needed + 1).Select(v => v.ValidatorAddress)) network.NoRoomIn[a] = Enumerable.Range(2, refusals).ToArray();
            network.Slow.Clear();
            var run = await network.Create();
            Assert.True(done == (run.Result != null), $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal(attempts, run.Attempts);
        }

        /// <summary>
        /// One dropped for want of room before the fee comes back after all the others that sit out, those that failed a ceremony lately among
        /// them: still full, it would only use up the time that the fee counts. One dropped for a failure stays dropped.
        /// </summary>
        [Fact]
        public async Task OneThatWasFullBeforeTheFee_ComesBackAfterTheOthers()
        {
            using var network = new Timed(40, slow: 2);
            var (full, silent) = (network.All[0].ValidatorAddress, network.All[3].ValidatorAddress);
            network.NoRoomIn[full] = Enumerable.Range(1, 64).ToArray();
            network.Silent.Add(silent);
            foreach (var v in network.All.Skip(1).Take(2)) FrostMPCService.RecentDkgFailures[v.ValidatorAddress] = (long.MaxValue, "did not finish the key ceremony");
            var run = await network.Create();
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((5, 1), (run.Attempts, network.Paid));
            Assert.Equal(new[] { 0, 1 }, Enumerable.Range(0, run.Attempts).Where(i => network.Asked[i].Contains(full)));
            Assert.Equal(new[] { 0 }, Enumerable.Range(0, run.Attempts).Where(i => network.Asked[i].Contains(silent)));
            Assert.All(network.Held.Skip(2), held => Assert.Equal((true, false), (held.Contains(full), held.Contains(silent))));
        }

        /// <summary>
        /// One that stays full though the fee is paid, whatever it says, is asked first in twelve attempts. It is not dropped then: the one that failed
        /// a ceremony lately comes first, a place is held at the other meanwhile, and it takes part once the ceremony would end without it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneThatStaysFull_ComesBackAfterTheOthers_OnceTheFeeIsPaid(bool names)
        {
            using var network = new Timed(40, slow: 0);
            var (full, known) = (network.All[0].ValidatorAddress, network.All[1].ValidatorAddress);
            network.NoRoomIn[full] = Enumerable.Range(2, 14).ToArray();
            if (names) network.Names[full] = 1.01M;
            FrostMPCService.RecentDkgFailures[known] = (long.MaxValue, "did not finish the key ceremony");
            network.Slow.Add(known);
            foreach (var v in network.All.Skip(2).Take(3)) network.Silent.Add(v.ValidatorAddress);
            var run = await network.Create();
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((16, 1, true), (run.Attempts, network.Paid, run.Result!.ParticipantAddresses.Contains(full)));
            Assert.Equal(new[] { 14 }, Enumerable.Range(0, run.Attempts).Where(i => network.Asked[i].Contains(known)));
            Assert.Equal((false, true), (network.Asked[14].Contains(full), network.Held[14].Contains(full)));
        }

        /// <summary>
        /// Where the attempts are few, no more of those that stayed full come back than the floor needs: each in its turn. One of them is full for good,
        /// and asked alone it would take all the attempts that the other completes the creation in.
        /// </summary>
        [Theory]
        [InlineData(20, 6)]
        [InlineData(40, 7)]
        [InlineData(40, 8)]
        [InlineData(162, 18)]
        [InlineData(512, 54)]
        public async Task WhereTheAttemptsAreFew_ThoseThatStayFull_TakeTurns(int n, int signed)
        {
            using var network = new Timed(n, slow: 0);
            var spare = n - network.Needed;
            network.NoRoomIn[network.All[0].ValidatorAddress] = new[] { 1, 2 };                       // dropped by the time the fee is paid
            network.NoRoomIn[network.All[1].ValidatorAddress] = new[] { 1 };                          // the fee waits for it
            network.NoRoomIn[network.All[2].ValidatorAddress] = Enumerable.Range(3, 64).ToArray();
            foreach (var v in network.All.TakeLast(spare)) network.Silent.Add(v.ValidatorAddress);
            network.Silent.Remove(network.All[^1].ValidatorAddress);
            var run = await network.Create(signed);
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((network.Needed, 1), (run.Result!.ParticipantAddresses.Count, network.Paid));
        }

        /// <summary>
        /// One that has no room minutes after it took the start is asked once more, as before the fee, and dropped then: asked in every attempt there is, as
        /// one that refuses the start in seconds is, it held a creation that cannot complete for hours.
        /// </summary>
        [Theory]
        [InlineData(5)]
        [InlineData(40)]
        [InlineData(512)]
        public async Task OneWithoutRoomAfterItTookTheStart_IsAskedOnceMoreOnly(int n)
        {
            using var network = new Timed(n, slow: 0);
            foreach (var v in network.All.Take(n - network.Needed + 1)) network.NoRoomAfterTheStart[v.ValidatorAddress] = 64;
            var run = await network.Create();
            Assert.Null(run.Result);
            Assert.Equal((3, 1, n - network.Needed + 1), (run.Attempts, network.Paid, run.Excluded.Count));
        }

        /// <summary>
        /// A start it refused before does not count for that: one that saw the fee's block late, and then had no room once after it took the start, is
        /// asked once more like any other.
        /// </summary>
        [Theory]
        [InlineData(5, null)]
        [InlineData(5, 8)]
        [InlineData(40, null)]
        [InlineData(40, 8)]
        [InlineData(162, null)]
        [InlineData(512, null)]
        public async Task OneWithoutRoomAfterItTookTheStart_IsAskedOnceMore_ThoughItRefusedAStartBefore(int n, int? signed)
        {
            using var network = new Timed(n, slow: 0);
            foreach (var a in network.All.Take(n - network.Needed + 1).Select(v => v.ValidatorAddress)) (network.Behind[a], network.NoRoomAfterTheStart[a]) = (1, 1);
            var run = await network.Create(signed);
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((4, 1, 0), (run.Attempts, network.Paid, run.Excluded.Count));
        }

        /// <summary>Nor does what happened before the fee: its place went to others then, and that is what the fee was paid for.</summary>
        [Fact]
        public async Task OneThatGaveItsPlaceAwayBeforeTheFee_IsAskedOnceMore_AfterItTookTheStartAgain()
        {
            var (all, attempts, paid) = (Validators(5), 0, 0);
            var one = all[0].ValidatorAddress;
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                attempt.KeepPlaces.UnionWith(participants.Select(p => p.ValidatorAddress));
                switch (++attempts)
                {
                    case 1 or 2: (attempt.Began, attempt.Failed[one]) = (true, "did not provide a Round 1 commitment (it had no room left for the ceremony)"); attempt.LostPlace.Add(one); break;
                    case 3: attempt.Failed[one] = FrostMPCService.PriorityFeeNeededFailure; break;        // it sees the fee's block late
                    case 4: (attempt.Began, attempt.Failed[one]) = (true, "did not hand out its Round 2 shares (it was busy)"); break;
                    default: attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() }; break;
                }
                attempt.Busy.UnionWith(attempt.Failed.Keys);
                return Task.FromResult(attempt);
            };
            var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, participantShortfall: k => k >= 5 ? null : $"Only {k}", payPriorityFee: () => { paid++; return Task.FromResult(true); });
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((5, 1), (run.Attempts, paid));
        }

        /// <summary>
        /// The fee the owner is told is one the creation completes with: one that stays full and names none is not counted among those that take part.
        /// </summary>
        [Theory]
        [InlineData(5, 1, 1, false)]   // every validator is needed: the one that names none is still missing
        [InlineData(5, 0, 2, true)]
        [InlineData(40, 4, 1, true)]
        [InlineData(40, 4, 2, true)]
        [InlineData(40, 5, 1, false)]
        public async Task TheFeeToldInTheEnd_CountsNoneThatStaysFullAndNamesNone(int n, int nameNone, int name, bool told)
        {
            using var network = new Timed(n, slow: 0);
            foreach (var (v, i) in network.All.Take(nameNone + name).Select((v, i) => (v.ValidatorAddress, i)))
            {
                network.NoRoomIn[v] = Enumerable.Range(2, 63).ToArray();
                if (i >= nameNone) network.Names[v] = 1.01M;
            }
            var run = await network.Create();
            Assert.Null(run.Result);
            Assert.Equal((told ? 1.01M : null, 1), (run.PriorityFeeThatWins, network.Paid));
        }

        /// <summary>
        /// The fee counts no more after those that fail slowly, and one of an older version asks for it again. It names no amount, and may have refused
        /// while the fee counted: the owner is told no less than what another names, and no amount where that one alone is needed.
        /// </summary>
        [Theory]
        [InlineData(20, true, false)]
        [InlineData(40, true, false)]
        [InlineData(162, true, false)]
        [InlineData(40, false, false)]
        [InlineData(20, false, true)]
        [InlineData(40, false, true)]
        [InlineData(162, false, true)]
        public async Task TheFeeToldInTheEnd_IsNoneThatOneOfAnOlderVersionMayRefuse(int n, bool anotherNames, bool refusedWhileItCounted)
        {
            using var network = new Timed(n, slow: 2);
            var (full, older) = (network.All[0].ValidatorAddress, network.All[1].ValidatorAddress);
            if (anotherNames) (network.NoRoomIn[full], network.Names[full]) = (Enumerable.Range(2, FrostMPCService.MaxCreationAttempts(n) - 1).ToArray(), 1.01M);
            network.Older.Add(older);
            if (refusedWhileItCounted) network.NoRoomIn[older] = new[] { 2 };
            foreach (var v in network.All.Skip(2).Take(n - network.Needed - 2)) network.Silent.Add(v.ValidatorAddress);
            var run = await network.Create();
            Assert.Null(run.Result);
            Assert.Equal((anotherNames ? 1.01M : null, 1), (run.PriorityFeeThatWins, network.Paid));
            Assert.Contains(anotherNames ? "a priority fee of at least 1.01 VFX would have won it places" : "A priority fee may keep them.", run.Error);
        }

        public enum InTheEnd { AsksForAFee, IsBusy, NamesAFee, AnswersNothing }

        /// <summary>
        /// That one asked for a fee again is known whatever else the owner paid for meanwhile, and where it is only busy in the last attempt. Not once
        /// it names a fee, or fails for another reason: that is what the owner is told of then.
        /// </summary>
        [Theory]
        [InlineData(20, true, 0.0001, InTheEnd.AsksForAFee, "a priority fee of at least 1.01 VFX would")]
        [InlineData(162, true, 0.0001, InTheEnd.AsksForAFee, "a priority fee of at least 1.01 VFX would")]
        [InlineData(40, false, 0.0001, InTheEnd.AsksForAFee, "A priority fee may keep them.")] // no more than the usual one
        [InlineData(20, true, 0, InTheEnd.IsBusy, "a priority fee of at least 1.01 VFX would")]
        [InlineData(162, true, 0.0001, InTheEnd.IsBusy, "a priority fee of at least 1.01 VFX would")]
        [InlineData(40, false, 0, InTheEnd.IsBusy, "A priority fee may keep them.")]
        [InlineData(40, true, 0, InTheEnd.NamesAFee, "a priority fee of 1.5 VFX would")]
        [InlineData(40, false, 0, InTheEnd.AnswersNothing, null)]
        public async Task TheFeeToldInTheEnd_KnowsThatOneAskedForItAgain(int n, bool anotherNames, double otherFees, InTheEnd does, string? told)
        {
            using var network = new Timed(n, slow: 2) { OtherFees = (decimal)otherFees };
            var (full, older, last) = (network.All[0].ValidatorAddress, network.All[1].ValidatorAddress, FrostMPCService.MaxCreationAttempts(n));
            if (anotherNames) (network.NoRoomIn[full], network.Names[full]) = (Enumerable.Range(2, last - 1).ToArray(), 1.01M);
            network.Older.Add(older);
            foreach (var v in network.All.Skip(2).Take(n - network.Needed - 2)) network.Silent.Add(v.ValidatorAddress);
            network.Starts = attempt =>
            {
                if (attempt < last) return;
                Assert.Contains(older, network.Asked[^1]);
                if (does == InTheEnd.AnswersNothing) network.Silent.Add(older);
                else if (does != InTheEnd.AsksForAFee) network.NoRoomIn[older] = new[] { attempt };
                if (does == InTheEnd.NamesAFee) network.Names[older] = 1.5M;
            };
            var run = await network.Create();
            Assert.Equal((null, last, 1), (run.Result, run.Attempts, network.Paid));
            if (told != null) Assert.Contains(told, run.Error);
            else Assert.Equal("failed", run.Error);
        }

        /// <summary>
        /// One that does not see the fee yet: the owner is told the one another names. As the least where it is of an older version, and names no amount.
        /// </summary>
        [Theory]
        [InlineData(6, true)]
        [InlineData(20, true)]
        [InlineData(6, false)]
        public async Task TheFeeToldInTheEnd_IsTheLeast_WhereOneOfAnOlderVersionDoesNotSeeTheFee(int signed, bool isOlder)
        {
            using var network = new Timed(5, slow: 0);
            var (full, late) = (network.All[0].ValidatorAddress, network.All[1].ValidatorAddress);
            (network.NoRoomIn[full], network.Names[full], network.Behind[late]) = (Enumerable.Range(2, 63).ToArray(), 1.51M, 100);
            if (isOlder) network.Older.Add(late);
            var run = await network.Create(signed);
            Assert.Equal((null, signed, 1, 1.51M), (run.Result, run.Attempts, network.Paid, run.PriorityFeeThatWins));
            Assert.Contains($"a priority fee of {(isOlder ? "at least " : "")}1.51 VFX would have won it places there; 1 VFX of it is paid and still counts.", run.Error);
        }

        /// <summary>
        /// A web wallet's owner signed few starts, and the fee is paid. As many validators as the floor can spare stay full, and another is at its network's most until some blocks
        /// after the fee: asked in turns without a wait between them, they used up the starts in seconds, as the fee counted for forty blocks more.
        /// </summary>
        [Theory]
        [InlineData(4, 40)]
        [InlineData(5, 28)]
        [InlineData(6, 40)]
        public async Task FewSignedStarts_AreSpreadOverTheBlocksTheFeeCountsIn(int signed, int atLeast)
        {
            var completed = 0;
            for (var blocks = 1; blocks <= 47; blocks++)
            {
                using var network = new Timed(20, slow: 0);
                var most = network.All[^1].ValidatorAddress;
                foreach (var full in network.All.Take(20 - network.Needed)) network.NoRoomIn[full.ValidatorAddress] = Enumerable.Range(1, 80).ToArray();
                network.FullFor[most] = blocks;
                network.AtTheirMost.Add(most);
                var run = await network.Create(signed);
                Assert.Equal(1, network.Paid);
                if (run.Result != null) completed++;
            }
            Assert.True(completed >= atLeast, $"{completed} of 47 complete with {signed} starts");
        }

        /// <summary>What was said while the fee counted is looked at in the end, when it counts no more: those that asked for it then are not taken for ones with room.</summary>
        [Theory]
        [InlineData(40)]
        [InlineData(162)]
        public async Task TheFeeToldInTheEnd_KnowsOfThoseThatAskedForItAsItCounted(int n)
        {
            using var network = new Timed(n, slow: 2);
            var (all, spare) = (network.All.Select(v => v.ValidatorAddress).ToList(), n - network.Needed);
            foreach (var late in all.Take(spare - 2)) network.Behind[late] = 1;
            network.Older.UnionWith(all.Take(spare - 2).Append(all[spare]));
            var run = await network.Create(signed: 6);
            Assert.Equal((null, 6, 1, null), (run.Result, run.Attempts, network.Paid, run.PriorityFeeThatWins));
            Assert.Contains("A priority fee may keep them.", run.Error);
        }

        /// <summary>However much was paid: a fee that counts no more is not what one of an older version refused.</summary>
        [Theory]
        [InlineData(3)]
        [InlineData(20)] // the most an owner can choose
        public async Task AnotherFeeIsSpokenOf_WhereTheChosenOneCountsNoMore(int chosen)
        {
            using var network = new Timed(20, slow: 2) { Chosen = chosen };
            network.Older.Add(network.All[0].ValidatorAddress);
            var run = await network.Create();
            Assert.Equal((null, 1, null), (run.Result, network.Paid, run.PriorityFeeThatWins));
            Assert.Contains("A priority fee may keep them.", run.Error);
        }

        /// <summary>
        /// Where one that asks for a fee again would do, the owner is not told the higher one of another that is not needed then: neither as the price,
        /// nor as more than can be chosen.
        /// </summary>
        [Theory]
        [InlineData(40, 19.01, 3, "A priority fee may keep them.")]
        [InlineData(162, 25.01, 3, "A priority fee may keep them.")]
        [InlineData(40, 19.01, 2, "a priority fee of at least 19.01 VFX would")] // both are needed
        public async Task TheFeeToldInTheEnd_IsNotThatOfOneItDoesNotNeed(int n, double names, int room, string told)
        {
            using var network = new Timed(n, slow: 2);
            var (full, older) = (network.All[0].ValidatorAddress, network.All[1].ValidatorAddress);
            (network.NoRoomIn[full], network.Names[full]) = (Enumerable.Range(2, 63).ToArray(), (decimal)names);
            network.Older.Add(older);
            foreach (var v in network.All.Skip(2).Take(n - network.Needed - room)) network.Silent.Add(v.ValidatorAddress);
            var run = await network.Create();
            Assert.Equal((null, 1, room == 3 ? null : (decimal?)names), (run.Result, network.Paid, run.PriorityFeeThatWins));
            Assert.Contains(told, run.Error);
        }

        /// <summary>
        /// One that gave its place away is spoken of only where the creation needs it. Not where the fee counts and those it needs do not see it yet, and
        /// not for one whose last word is that it asks for a fee, as the most was paid.
        /// </summary>
        [Theory]
        [InlineData(20, false, null)]
        [InlineData(40, false, null)]
        [InlineData(40, true, "A priority fee may keep them.")]
        [InlineData(162, true, "A priority fee may keep them.")]
        public async Task OneThatGaveItsPlaceAway_IsSpokenOfOnlyWhereItIsNeeded(int n, bool lapsed, string? told)
        {
            using var network = new Timed(n, slow: lapsed ? 2 : 0) { Chosen = lapsed ? 20 : null };
            var (all, spare) = (network.All.Select(v => v.ValidatorAddress).ToList(), n - network.Needed);
            network.GivesItsPlaceAway.Add(all[0]);
            network.NoRoomAfterTheStart[all[0]] = lapsed ? 1 : 2;
            network.Older.UnionWith(all.Skip(1).Take(lapsed ? 5 : spare));
            if (lapsed) network.Silent.UnionWith(all.Skip(6).Take(spare - 3));
            else foreach (var late in network.Older) network.Behind[late] = 100;
            var run = await network.Create(signed: lapsed ? null : 6);
            Assert.Equal((null, 1, null), (run.Result, network.Paid, run.PriorityFeeThatWins));
            if (told != null) Assert.Contains(told, run.Error);
            else Assert.Equal("failed", run.Error);
        }

        /// <summary>
        /// Of several that would do, the owner is told the least. One that asks without an amount may cost less than one that names a high fee. One that gave
        /// the place away wants more than was paid: the fee another names is what is known to do.
        /// </summary>
        [Theory]
        [InlineData(true, "a priority fee of at least 1.51 VFX would")]
        [InlineData(false, "a priority fee of 1.51 VFX would")]
        public async Task TheFeeToldInTheEnd_IsTheLeastOfThoseThatWouldDo(bool oneAsks, string told)
        {
            using var network = new Timed(20, slow: 0);
            var all = network.All.Select(v => v.ValidatorAddress).ToList();
            foreach (var (i, names) in oneAsks ? new[] { (0, 1.51M), (1, 19.01M) } : new[] { (0, 1.51M) }) (network.NoRoomIn[all[i]], network.Names[all[i]]) = (Enumerable.Range(2, 63).ToArray(), names);
            if (oneAsks)
            {
                network.Older.Add(all[2]);  // it, and one of the two, would do
                network.Behind[all[2]] = 100;
                network.Silent.Add(all[3]);
            }
            else
            {
                network.GivesItsPlaceAway.Add(all[2]); // it, or the other, would do
                network.NoRoomAfterTheStart[all[2]] = 2;
                network.Silent.UnionWith(all.Skip(3).Take(1));
            }
            var run = await network.Create(signed: 8);
            Assert.Equal((null, 1, 1.51M), (run.Result, network.Paid, run.PriorityFeeThatWins));
            Assert.Contains(told, run.Error);
        }

        /// <summary>
        /// The most was paid and counts no more; some ask for a fee again, others gave their place away in the last attempt. That the most was paid is not
        /// said where one that asks would do; where such a one is needed as well, that a fee may help is said too. Of no fee where neither is needed.
        /// </summary>
        [Theory]
        [InlineData(1, 2, 0, "hold more. A priority fee may keep them.")]  // any of them would do
        [InlineData(2, 2, 1, "As much as an owner can choose was paid, and does not count in full once another fee is mined. A priority fee may keep them. Places cost less")]  // three are needed: the two that ask, and one that gave it away
        [InlineData(1, 3, 1, "As much as an owner can choose was paid.")] // the one that asks is not enough, and not needed
        [InlineData(0, 3, 0, "As much as an owner can choose was paid.")]
        [InlineData(1, 1, 0, null)]
        public async Task ThatTheMostWasPaid_IsSaidOnlyWhereItWasRefused(int ask, int giveAway, int fail, string? told)
        {
            using var network = new Timed(40, slow: 2) { Chosen = 20 };
            var (all, last) = (network.All.Select(v => v.ValidatorAddress).ToList(), ask > 0 ? 5 : 4); // the first asks for the fee, two fail slowly, some ask again
            network.Older.UnionWith(all.Take(ask));
            network.Starts = attempt =>
            {
                if (attempt < last) return;
                network.GivesItsPlaceAway.UnionWith(all.Skip(ask).Take(giveAway));
                foreach (var a in network.GivesItsPlaceAway) network.NoRoomAfterTheStart[a] = 1;
                network.FailsAfterTheStart.UnionWith(all.Skip(ask + giveAway).Take(fail));
            };
            var run = await network.Create(signed: last);
            Assert.Equal((null, last, 1, null), (run.Result, run.Attempts, network.Paid, run.PriorityFeeThatWins));
            if (told != null) Assert.Contains(told, run.Error);
            else Assert.Equal("failed", run.Error);
        }

        /// <summary>The last word of one that gave its place away, and asks for a fee once the most that was paid counts no more.</summary>
        [Fact]
        public async Task AnotherFeeIsSpokenOf_WhereOneThatGaveItsPlaceAwayAsksForItAgain()
        {
            using var network = new Timed(20, slow: 2) { Chosen = 20 };
            var older = network.All[0].ValidatorAddress;
            network.Older.Add(older);
            network.GivesItsPlaceAway.Add(older);
            network.NoRoomAfterTheStart[older] = 1;
            var run = await network.Create();
            Assert.Equal((null, 1, null), (run.Result, network.Paid, run.PriorityFeeThatWins));
            Assert.Contains("A priority fee may keep them.", run.Error);
        }

        /// <summary>One that gave the place away, and is only busy after that while the fee counts, has no room for another reason: no fee is spoken of.</summary>
        [Fact]
        public async Task NoHigherFeeIsSpokenOf_WhereOneThatGaveItsPlaceAwayIsBusyWhileTheFeeCounts()
        {
            var (all, attempts, paid) = (Validators(5), 0, 0);
            var one = all[0].ValidatorAddress;
            FrostMPCService.AttemptRunnerForTests = (_, _, _, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed", Began = ++attempts == 2 };
                attempt.Failed[one] = attempts switch { 1 => FrostMPCService.PriorityFeeNeededFailure, 2 => "did not provide a Round 1 commitment (it had no room left for the ceremony)", _ => "refused the DKG start (HTTP 429)" };
                attempt.Busy.Add(one);
                if (attempts == 2) attempt.LostPlace.Add(one);
                return Task.FromResult(attempt);
            };
            FrostSessionStorage.TicketFeesForTests = _ => paid;
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, preSignedAuths: Delegated(3), participantShortfall: k => k >= 5 ? null : $"Only {k}", payPriorityFee: () => { paid++; return Task.FromResult(true); });
                Assert.Equal((null, 3, 1, "failed"), (run.Result, run.Attempts, paid, run.Error));
            }
            finally { FrostSessionStorage.TicketFeesForTests = null; }
        }

        /// <summary>One that asks for the fee as it was not paid, or as it sees the block with it late, asks for no other one: the owner is told of none.</summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task NoHigherFeeIsSpokenOf_WhereOneAsksForTheFeeThatIsPaid(bool older, bool paid)
        {
            using var network = new Timed(5) { CanPay = paid };
            var late = network.All[0].ValidatorAddress;
            network.Behind[late] = 1;
            if (older) network.Older.UnionWith(network.All.Select(v => v.ValidatorAddress));
            var run = await network.Create(signed: 2);
            Assert.Null(run.Result);
            Assert.Equal((2, paid ? 1 : 0, (decimal?)null), (run.Attempts, network.Paid, run.PriorityFeeThatWins));
            Assert.DoesNotContain("gave its places away", run.Error);
        }

        /// <summary>
        /// Until they come back, those dropped before the fee count as lost, as they did. For the attempts there are to spare: these last until
        /// another that has no room has some. For the validators that keep places: where the others need one that keeps none, and its place is the creation's only
        /// while the fee counts, one without room is not asked before the others that sit out.
        /// </summary>
        [Theory]
        [InlineData(512, 51, 0, 40, 43)] // all that the floor can spare were dropped: every attempt is there for the one without room
        [InlineData(40, 4, 1, 20, 5)]    // 35 that keep places and one that does not, of 36: those dropped had no room less often, and come back before the one without room
        public async Task ThoseFullBeforeTheFee_CountAsLost_UntilTheyComeBack(int n, int full, int older, int refusals, int attempts)
        {
            using var network = new Timed(n, slow: 0);
            foreach (var v in network.All.Take(full)) network.NoRoomIn[v.ValidatorAddress] = older > 0 ? new[] { 1, 2 } : Enumerable.Range(1, 64).ToArray();
            network.NoRoomIn[network.All[full].ValidatorAddress] = Enumerable.Range(3, refusals).ToArray();
            foreach (var v in network.All.TakeLast(older)) network.Older.Add(v.ValidatorAddress);
            var run = await network.Create();
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((attempts, 1), (run.Attempts, network.Paid));
            Assert.DoesNotContain(true, network.WholeSet); // there are attempts to spare to the end
        }

        /// <summary>
        /// One that has no room after the fee, and names a higher one, is asked again like any other: others' ceremonies end there. Where none does while
        /// the fee counts, no second one is paid, and the owner is told the one that was named.
        /// </summary>
        [Theory]
        [InlineData(30, null)]
        [InlineData(49, null)]
        [InlineData(56, 1.0)]  // by then the fee counts no more, and it asks for that again
        [InlineData(63, 1.01)]
        public async Task OneThatNamesAHigherFeeThanWasPaid_IsAskedAgain_AndItsFeeToldInTheEnd(int refusals, double? told)
        {
            using var network = new Timed(5);
            var a = network.All[0].ValidatorAddress;
            (network.NoRoomIn[a], network.Names[a]) = (Enumerable.Range(2, refusals).ToArray(), 1.01M);
            var run = await network.Create();
            Assert.True(told == null == (run.Result != null), $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((told == null ? refusals + 2 : 64, 1, (decimal?)told), (run.Attempts, network.Paid, run.PriorityFeeThatWins));
        }

        /// <summary>Where every validator is needed, one that sees the fee's block many blocks after the coordinator is asked until it does.</summary>
        [Fact]
        public async Task WhereEveryValidatorIsNeeded_OneThatSeesTheFeeLate_IsWaitedFor()
        {
            using var network = new Timed(5);
            Assert.Equal(5, network.Needed);
            network.Behind[network.All[0].ValidatorAddress] = 8;
            var run = await network.Create();
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((5, 1), (run.Result!.ParticipantAddresses.Count, network.Paid));
        }

        /// <summary>
        /// Those that sit out cost a creation nothing: with one validator failing slowly, it is done in the attempt after that, whatever the
        /// others would do in it, and whether validators keep places or are of an older version. A place is held at them in each attempt, from the
        /// one after the fee.
        /// </summary>
        [Theory]
        [InlineData(40, 0)]
        [InlineData(162, 0)]
        [InlineData(162, 1)]
        [InlineData(162, 162)]
        public async Task ThoseThatSitOut_CostNoAttempt(int n, int older)
        {
            using var network = new Timed(n);
            var (slow, known) = (network.Slow[0], network.Slow.Skip(1).ToHashSet());
            foreach (var a in known) FrostMPCService.RecentDkgFailures[a] = (long.MaxValue, "did not finish the key ceremony");
            foreach (var v in network.All.Take(older)) network.Older.Add(v.ValidatorAddress);
            var run = await network.Create();
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((network.Needed, 3, 1), (run.Result!.ParticipantAddresses.Count, run.Attempts, network.Paid));
            Assert.DoesNotContain(network.Asked, asked => asked.Overlaps(known));
            Assert.Equal(new[] { 0, known.Count, known.Count }, network.Held.Select(held => held.Count(known.Contains)));
        }

        /// <summary>
        /// One more validator is needed than the floor can lose. Two take every start beside an attempt and refuse their own in turn; the third is full for a
        /// while. They do not keep it from being asked: holding a place brings none of them back before it.
        /// </summary>
        [Theory]
        [InlineData(false, 10)]
        [InlineData(false, 30)]
        [InlineData(true, 10)]
        [InlineData(true, 20)]
        public async Task TwoThatHoldPlacesAndRefuseInTurn_KeepNoOtherFromBeingAsked(bool rekey, int freeAfter)
        {
            using var network = new Timed(20, slow: 0);
            var (refuse, full, since, held) = (network.All.Take(2).Select(v => v.ValidatorAddress).ToList(), network.All[2].ValidatorAddress, Globals.LastBlock.Height, new List<string>());
            FrostMPCService.PlacesHeldForTests = at => held = at.Select(v => v.ValidatorAddress).ToList();
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
            {
                var (attempt, here) = (new FrostMPCService.DkgAttempt { Error = "failed" }, participants.Select(p => p.ValidatorAddress).ToList());
                void Refuses(string address, string why) { attempt.Failed[address] = why; attempt.Busy.Add(address); }
                var hasRoom = Globals.LastBlock.Height >= since + freeAfter;
                if (!rekey && network.Paid == 0) here.ForEach(address => Refuses(address, FrostMPCService.PriorityFeeNeededFailure));
                else if (here.Contains(full)) { if (!hasRoom) Refuses(full, "refused the DKG start (HTTP 429)"); }
                else if (here.FirstOrDefault(refuse.Contains) is { } one) Refuses(one, "refused the DKG start (HTTP 429)");
                foreach (var address in held.Where(address => refuse.Contains(address) || (address == full && hasRoom))) { attempt.HadRoom.Add(address); attempt.TookPlace.Add(address); }
                attempt.KeepPlaces.UnionWith(here);
                network.SecondsPass(5);
                if (attempt.Failed.Count == 0) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                return Task.FromResult(attempt);
            };
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", network.All, 51, participantShortfall: n => n >= network.Needed ? null : $"Only {n} of {network.Needed}",
                    rekeyOf: rekey ? "vault" : null, payPriorityFee: rekey ? null : () => { since = Globals.LastBlock.Height; return network.Pays(); });
                Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts and {Globals.LastBlock.Height - since} blocks");
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>No fee, no place: a creation that found room holds none at those that sit out, however long it takes.</summary>
        [Fact]
        public async Task ACreationThatPaidNothing_HoldsNoPlaces()
        {
            using var network = new Timed(162, 4);
            var known = network.All[0].ValidatorAddress;
            FrostMPCService.RecentDkgFailures[known] = (long.MaxValue, "did not finish the key ceremony");
            network.Roomy.UnionWith(network.All.Select(v => v.ValidatorAddress));
            var run = await network.Create();
            Assert.Equal((157, 5, 0), (run.Result!.ParticipantAddresses.Count, run.Attempts, network.Paid));
            Assert.DoesNotContain(network.Asked, asked => asked.Contains(known));
            Assert.All(network.Held, held => Assert.Empty(held));
        }
    }
}
