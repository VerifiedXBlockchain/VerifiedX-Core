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
    /// one validator that was a block behind, or busy for a moment, or remembered for an earlier failure. They come back while the fee counts now.
    /// </summary>
    public partial class FrostDkgSittingOutTests
    {
        /// <summary>
        /// Validators that are all full and see the fee for as long as it counts; as many as the floor can spare fail slowly, one after
        /// another. The chain's height is the time: a refused start takes a block, an attempt that fails at its last step twenty-six.
        /// </summary>
        private sealed class Timed : IDisposable
        {
            private readonly Block _prior = Globals.LastBlock;
            private readonly Dictionary<string, long> _place = new(StringComparer.Ordinal);
            private long _paidAt = long.MinValue / 2;
            public readonly List<VBTCValidator> All;
            public readonly List<string> Slow;
            /// <summary>The blocks a validator is behind.</summary>
            public readonly Dictionary<string, int> Behind = new(StringComparer.Ordinal);
            /// <summary>The attempts a validator has no room in, for a reason no fee answers.</summary>
            public readonly Dictionary<string, int[]> NoRoomIn = new(StringComparer.Ordinal);
            /// <summary>These keep no place, as validators of an older version do not.</summary>
            public readonly HashSet<string> Older = new(StringComparer.Ordinal);
            /// <summary>The slow ones say that they keep places, as every validator of this version does; not where they mean harm.</summary>
            public bool SlowSaySo;
            /// <summary>These have places free, and need no fee.</summary>
            public readonly HashSet<string> Roomy = new(StringComparer.Ordinal);
            public readonly List<HashSet<string>> Asked = new();
            public int Paid;

            public Timed(int n, int? slow = null)
            {
                All = Validators(n);
                Needed = Needed(n);
                Slow = All.TakeLast(slow ?? n - Needed).Select(v => v.ValidatorAddress).ToList();
                Globals.LastBlock = new Block { Height = 1_000 };
            }

            public int Needed { get; }
            public void Dispose() => Globals.LastBlock = _prior;
            private static void BlocksPass(int count) => Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + count };

            private Task<FrostMPCService.DkgAttempt> Run(string uid, string session, List<VBTCValidator> participants, PreSignedLeaderAuth? auth, bool wholeSet)
            {
                var (height, attempt, here) = (Globals.LastBlock.Height, new FrostMPCService.DkgAttempt { Error = "failed" }, participants.Select(p => p.ValidatorAddress).ToList());
                Asked.Add(here.ToHashSet(StringComparer.Ordinal));
                attempt.KeepPlaces.UnionWith(here.Where(a => !Older.Contains(a) && (SlowSaySo || !Slow.Contains(a)))); // in a refusal too
                foreach (var a in here.Where(a => !Slow.Contains(a)))
                {
                    var paidAt = _paidAt + (Behind.TryGetValue(a, out var behind) ? behind : 0);
                    var counts = height >= paidAt && height < paidAt + FrostSessionStorage.DkgTicketBlocks;
                    var kept = !Older.Contains(a) && _place.TryGetValue(a, out var since) && height - since <= FrostSessionStorage.DKG_PLACE_KEPT_SECONDS / 12;
                    if (NoRoomIn.TryGetValue(a, out var attempts) && attempts.Contains(Asked.Count)) attempt.Failed[a] = "refused the DKG start (HTTP 429)";
                    else if (!counts && !kept && !Roomy.Contains(a)) attempt.Failed[a] = FrostMPCService.PriorityFeeNeededFailure;
                    else
                    {
                        _place[a] = height;
                        continue;
                    }
                    attempt.Busy.Add(a);
                }
                if (attempt.Failed.Count > 0) BlocksPass(1);
                else if (here.FirstOrDefault(Slow.Contains) is { } slow)
                {
                    attempt.Failed[slow] = "did not finish the key ceremony";
                    BlocksPass(26);
                }
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                return Task.FromResult(attempt);
            }

            public Task<FrostMPCService.FrostDkgRun> Create()
            {
                FrostMPCService.AttemptRunnerForTests = Run;
                return FrostMPCService.CoordinateDKGCeremony("c", "xOwner", All, 51, participantShortfall: k => k >= Needed ? null : $"Only {k} of the {Needed} needed",
                    payPriorityFee: () =>
                    {
                        Paid++;
                        BlocksPass(2);
                        _paidAt = Globals.LastBlock.Height;
                        return Task.FromResult(true);
                    });
            }
        }

        public enum SatOut { ABlockBehindTheFee, ThreeBlocksBehindTheFee, RememberedForAnEarlierFailure, BusyForAMoment, BusyWhenItHadItsPlace, BusyAtTwoMoments }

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
        public async Task ValidatorsThatSatOut_TakeTheirPlacesWhileTheFeeCounts(int n, SatOut why)
        {
            using var network = new Timed(n) { SlowSaySo = why == SatOut.RememberedForAnEarlierFailure };
            foreach (var a in network.All.Take(3).Select(v => v.ValidatorAddress))
            {
                if (why == SatOut.ABlockBehindTheFee) network.Behind[a] = 1;
                if (why == SatOut.ThreeBlocksBehindTheFee) network.Behind[a] = 3;
                if (why == SatOut.RememberedForAnEarlierFailure) FrostMPCService.RecentDkgFailures[a] = (long.MaxValue, "did not finish the key ceremony");
                if (why == SatOut.BusyForAMoment) network.NoRoomIn[a] = new[] { 2 };        // the attempt after the fee
                if (why == SatOut.BusyWhenItHadItsPlace) network.NoRoomIn[a] = new[] { 6 }; // when the fee counts no more
                if (why == SatOut.BusyAtTwoMoments) network.NoRoomIn[a] = new[] { 3, 6 };
            }
            var run = await network.Create();
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((network.Needed, 1), (run.Result!.ParticipantAddresses.Count, network.Paid));
            Assert.Equal(network.Slow.OrderBy(a => a, StringComparer.Ordinal), run.Excluded.Keys.OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// One asked earlier that has no room then either is asked again: at once while there are attempts to spare for it, else when the floor
        /// needs it. It is not dropped for such a refusal.
        /// </summary>
        [Theory]
        [InlineData(162, 4, true)]
        [InlineData(512, 6, false)] // twelve attempts to spare: after the fifth in a row, half of them, it waits
        public async Task OneWithoutRoomWhenItIsAskedEarlier_IsStillAskedWhenItIsNeeded(int n, int refusals, bool atOnce)
        {
            using var network = new Timed(n);
            var limited = network.All[0].ValidatorAddress;
            network.NoRoomIn[limited] = Enumerable.Range(2, refusals).ToArray();             // from the attempt after the fee
            network.Roomy.Add(limited);
            var run = await network.Create();
            Assert.All(network.Asked.Skip(1).Take(refusals), asked => Assert.Contains(limited, asked));
            Assert.Equal(atOnce, network.Asked[refusals + 1].Contains(limited));
            Assert.True(run.Result != null && run.Result.ParticipantAddresses.Contains(limited), $"{run.Error} after {run.Attempts} attempts");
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
        /// A creation that is done soon after the fee asks nobody earlier than the floor needs it, one that failed a recent ceremony least of all;
        /// nor does one that no fee was paid for, however long it takes.
        /// </summary>
        [Theory]
        [InlineData(false, 0, 2)]
        [InlineData(true, 4, 5)]
        public async Task ACreationThatIsDoneSoon_OrPaidNothing_LeavesThoseThatSitOutAlone(bool roomy, int slow, int attempts)
        {
            using var network = new Timed(162, slow);
            var known = network.All[0].ValidatorAddress;
            FrostMPCService.RecentDkgFailures[known] = (long.MaxValue, "did not finish the key ceremony");
            if (roomy) network.Roomy.UnionWith(network.All.Select(v => v.ValidatorAddress));
            var run = await network.Create();
            Assert.Equal((161 - slow, attempts, roomy ? 0 : 1), (run.Result!.ParticipantAddresses.Count, run.Attempts, network.Paid));
            Assert.DoesNotContain(network.Asked, asked => asked.Contains(known));
        }

        /// <summary>
        /// Where fewer validators than the floor needs say that they keep places (the others are of an older version), a creation has the time
        /// the fee counts and no more: nobody who may cost it an attempt is asked earlier than before. A few of them make no difference.
        /// </summary>
        [Theory]
        [InlineData(0, true)]
        [InlineData(14, true)]  // one failed and one sits out: the floor can spare fourteen more
        [InlineData(15, false)]
        [InlineData(162, false)]
        public async Task ThoseThatSitOut_AreAskedEarlier_OnlyWherePlacesAreKept(int older, bool askedEarlier)
        {
            using var network = new Timed(162);
            var known = network.All[0].ValidatorAddress;
            FrostMPCService.RecentDkgFailures[known] = (long.MaxValue, "did not finish the key ceremony");
            network.Slow.Clear();
            var slow = network.All[1].ValidatorAddress;
            network.Slow.Add(slow);                                                         // one, and it says that it keeps places or not as the others do
            foreach (var v in network.All.Skip(2).Take(older)) network.Older.Add(v.ValidatorAddress);
            var run = await network.Create();
            Assert.True(run.Result != null, run.Error);
            Assert.Equal(new[] { false, false, askedEarlier }, network.Asked.Select(asked => asked.Contains(known)));
        }

        /// <summary>
        /// The same with the ones that sat out failing still: one validator of an older version is needed, and is the creation's only while the
        /// fee counts. Asked earlier, they used that time up and ended a creation that was done in the attempt after the first failure.
        /// </summary>
        [Fact]
        public async Task ThoseThatFailedLately_AreNotAskedEarlier_WhereThatCostsAValidatorTheFloorNeeds()
        {
            using var network = new Timed(40) { SlowSaySo = true };
            network.Older.Add(network.All[0].ValidatorAddress);
            foreach (var a in network.Slow.Skip(1)) FrostMPCService.RecentDkgFailures[a] = (long.MaxValue, "did not finish the key ceremony");
            var run = await network.Create();
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((36, 3), (run.Result!.ParticipantAddresses.Count, run.Attempts));
        }

        /// <summary>
        /// Asking again at once costs an attempt each time, of which the largest network has few to spare: with none left, one that had no room
        /// is asked when the floor needs it and not sooner, where a second refusal would have it dropped.
        /// </summary>
        [Fact]
        public async Task WithNoAttemptToSpare_OneWithoutRoomIsAskedWhenItIsNeeded()
        {
            using var network = new Timed(512);
            var limited = network.All[0].ValidatorAddress;
            network.Roomy.Add(limited);
            for (var i = 1; i <= 10; i++) network.NoRoomIn[network.All[i].ValidatorAddress] = new[] { 2 + i };  // each costs an attempt
            network.NoRoomIn[limited] = new[] { 13, 14 };
            var run = await network.Create();
            Assert.True(run.Result != null && run.Result.ParticipantAddresses.Contains(limited), $"{run.Error} after {run.Attempts} attempts");
        }
    }
}
