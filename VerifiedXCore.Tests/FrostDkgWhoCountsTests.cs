using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator may stop counting for a key ceremony while one runs: it asks to leave, falls silent, is slashed or spends what it must
    /// hold. Every other validator refused the next start, which still named it, and was dropped as failing: one that left ended a ceremony of
    /// 512 that needed 461. Who counts is read again before each start now, and one that counts no more takes no further part. Driven through
    /// the coordinator's loop, over the registry and the balances of a chain.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgWhoCountsTests : BtcAttestTestBase
    {
        private readonly long _priorAttested = Globals.VbtcV2DkgAttestationHeight;
        private readonly Func<TimeSpan, Task> _priorWait = FrostMPCService.WaitBetweenAttempts;
        private double _waited;

        public FrostDkgWhoCountsTests() : base(realMainnetRules: false)
        {
            Globals.VbtcV2DkgAttestationHeight = 1;
            FrostMPCService.RecentDkgFailures.Clear();
            FrostMPCService.UnshownDkgFailures.Clear();
            FrostMPCService.WaitBetweenAttempts = time => { _waited += time.TotalSeconds; return Task.CompletedTask; };
        }

        public override void Dispose()
        {
            Globals.VbtcV2DkgAttestationHeight = _priorAttested;
            FrostMPCService.WaitBetweenAttempts = _priorWait;
            FrostMPCService.AttemptRunnerForTests = null;
            FrostMPCService.RecentDkgFailures.Clear();
            FrostMPCService.UnshownDkgFailures.Clear();
            base.Dispose();
        }

        /// <summary>So many validators that count, beside those of the fixture, which are not asked.</summary>
        private static List<VBTCValidator> Registered(int n)
        {
            var names = Enumerable.Range(0, n).Select(i => $"xR{i:D3}").ToList();
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = 40, Hash = $"h40-{Guid.NewGuid():N}",
                Transactions = names.Select(a => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = a, ToAddress = a, Hash = "r" + a,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = a, IPAddress = "10.0.0.1", FrostPublicKey = "04aa", IsS3C = false }),
                }).ToList(),
            });
            foreach (var a in names) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = a, Balance = 5_000M, Nonce = 0 });
            VBTCValidatorRegistry.InvalidateCache();
            return FrostDkgAttestation.EligibleAtTip().Where(v => v.ValidatorAddress.StartsWith("xR", StringComparison.Ordinal)).OrderBy(v => v.ValidatorAddress, StringComparer.Ordinal).ToList();
        }

        /// <summary>It spends what a validator must hold, or has it again.</summary>
        private static void Holds(string address, decimal balance)
        {
            var row = StateData.GetAccountStateTrei().FindOne(a => a.Key == address);
            row.Balance = balance;
            StateData.GetAccountStateTrei().UpdateSafe(row);
        }

        private static HashSet<string> CountNow() => FrostDkgAttestation.EligibleAtTip().Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);

        /// <summary>An attempt as validators answer it whose own list of who counts is <paramref name="counted"/>; then the first of <paramref name="slow"/> fails minutes later.</summary>
        private static FrostMPCService.DkgAttempt Answered(string uid, List<string> here, Func<string, IReadOnlySet<string>> counted, IReadOnlySet<string>? slow = null)
        {
            var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
            foreach (var a in here)
                if (here.Any(p => !counted(a).Contains(p)))
                {
                    attempt.Failed[a] = "refused the DKG start (HTTP 403)";
                    attempt.RefusedStart.Add(a);
                    attempt.OthersCount.Add(a);
                }
            if (attempt.Failed.Count > 0) return attempt;
            attempt.Began = true;
            if (slow != null && here.FirstOrDefault(slow.Contains) is { } fails) attempt.Failed[fails] = "did not finish the key ceremony";
            else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
            return attempt;
        }

        private static async Task<FrostMPCService.FrostDkgRun> Run(List<VBTCValidator> all, int spare, bool rekey, Func<int, string, List<string>, FrostMPCService.DkgAttempt> answers)
        {
            var ran = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) => Task.FromResult(answers(++ran, uid, participants.Select(p => p.ValidatorAddress).ToList()));
            // The floor is so many below those that count now, as nine tenths of them are.
            return await FrostMPCService.CoordinateDKGCeremony("c", "xLeader", all, 51, participantShortfall: k => k >= all.Count - spare ? null : $"Only {k} of the {all.Count - spare} needed",
                rekeyOf: rekey ? "vault" : null, payPriorityFee: rekey ? null : () => throw new InvalidOperationException("no fee is asked for"));
        }

        /// <summary>
        /// One participant after another stops counting between two attempts, as others fail slowly, as many in all as the floor can spare: a
        /// creation and a re-key complete with all of the rest, and none of those that left is remembered as failing.
        /// </summary>
        [Theory]
        [InlineData(40, 1, 0, false)]
        [InlineData(40, 1, 3, true)]
        [InlineData(162, 1, 15, false)]
        [InlineData(162, 16, 0, true)]
        [InlineData(350, 10, 25, true)]
        [InlineData(512, 1, 50, false)]
        [InlineData(512, 25, 26, true)]
        [InlineData(512, 51, 0, false)]
        public async Task ParticipantsThatStopCounting_OneAfterAnother_EndNoCeremony(int n, int leaving, int failing, bool rekey)
        {
            var all = Registered(n);
            Assert.Equal(n, all.Count);
            var (leaves, slow) = (new Queue<string>(all.Skip(3).Take(leaving).Select(v => v.ValidatorAddress)), all.TakeLast(failing).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal));
            var left = leaves.ToHashSet(StringComparer.Ordinal);
            Assert.Equal(n - FrostDkgAttestation.RequiredParticipants(n) >= leaving + failing, true);
            var run = await Run(all, leaving + failing, rekey, (_, uid, here) =>
            {
                if (leaves.TryDequeue(out var next)) Holds(next, 100M);               // as this start is on its way
                var counted = CountNow();
                return Answered(uid, here, _ => counted, slow);
            });
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts, {run.Excluded.Count} left out");
            Assert.Equal(all.Select(v => v.ValidatorAddress).Where(a => !left.Contains(a) && !slow.Contains(a)), run.Result!.ParticipantAddresses);
            Assert.Equal(leaving + failing + 1, run.Attempts);
            Assert.Equal(left.Union(slow).OrderBy(a => a, StringComparer.Ordinal), run.Excluded.Keys.OrderBy(a => a, StringComparer.Ordinal));
            Assert.All(left, a => Assert.Contains("counts for no key ceremony any more", run.Excluded[a]));
            Assert.DoesNotContain(FrostMPCService.UnshownDkgFailures.Keys, a => !slow.Contains(a));
        }

        /// <summary>One more than the floor can spare, and it ends for want of validators, not of attempts.</summary>
        [Fact]
        public async Task MoreThanTheFloorCanSpare_EndTheCeremony()
        {
            var all = Registered(40);
            var leaves = new Queue<string>(all.Take(5).Select(v => v.ValidatorAddress));
            var run = await Run(all, 4, false, (_, uid, here) =>
            {
                if (leaves.TryDequeue(out var next)) Holds(next, 100M);
                var counted = CountNow();
                return Answered(uid, here, _ => counted);
            });
            Assert.Null(run.Result);
            Assert.StartsWith("Only 35 of the 36 needed", run.Error);
            Assert.Equal((5, 5), (run.Attempts, run.Excluded.Count));
        }

        /// <summary>
        /// The validators have the block already in which one stops counting, and refuse a start that names it; the coordinator gets it seconds
        /// later. It waits for that, nobody is dropped, and the next start is taken. Again and again, for as long as the floor holds.
        /// </summary>
        [Theory]
        [InlineData(1, true)]
        [InlineData(1, false)]
        [InlineData(16, true)]
        public async Task ACoordinatorABlockBehind_WaitsForIt_AndDropsNobody(int leaving, bool rekey)
        {
            var all = Registered(162);
            var (leaves, gone) = (new Queue<string>(all.Take(leaving).Select(v => v.ValidatorAddress)), new HashSet<string>(StringComparer.Ordinal));
            var (comesIn, height) = (0, Globals.LastBlock.Height);
            FrostMPCService.WaitBetweenAttempts = time =>
            {
                _waited += time.TotalSeconds;
                if (comesIn > 0 && --comesIn == 0)
                {
                    foreach (var a in gone) Holds(a, 100M);
                    Globals.LastBlock = new Block { Height = ++height };
                }
                return Task.CompletedTask;
            };
            var run = await Run(all, 16, rekey, (_, uid, here) =>
            {
                if (comesIn == 0 && leaves.TryDequeue(out var next)) { gone.Add(next); comesIn = 4; }
                var counted = CountNow().Except(gone).ToHashSet(StringComparer.Ordinal);
                return Answered(uid, here, _ => counted);
            });
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts, {run.Excluded.Count} left out");
            Assert.Equal(all.Count - leaving, run.Result!.ParticipantAddresses.Count);
            Assert.Equal(gone.OrderBy(a => a, StringComparer.Ordinal), run.Excluded.Keys.OrderBy(a => a, StringComparer.Ordinal));
            Assert.True(_waited <= 12 * leaving, $"{_waited} s");
        }

        /// <summary>
        /// A validator a block behind the others counts one of them not yet, and refuses the start though everyone counts here. The floor needs it: it is
        /// asked again after a block, and takes part. One that refuses each start so ends the ceremony within minutes where it is needed, and is
        /// left out where it is not.
        /// </summary>
        [Theory]
        [InlineData(1, 0, true)]
        [InlineData(3, 0, true)]
        [InlineData(int.MaxValue, 0, false)]
        [InlineData(int.MaxValue, 1, true)]
        public async Task OneThatRefusesForWhoTakesPart_IsAskedAgain_WhereItIsNeeded(int times, int spare, bool completes)
        {
            var all = Registered(20);
            var (behind, refused) = (all[7].ValidatorAddress, 0);
            var run = await Run(all, spare, true, (_, uid, here) =>
            {
                var counted = CountNow();
                var refuses = here.Contains(behind) && refused < times;
                if (refuses) refused++;
                return Answered(uid, here, a => a == behind && refuses ? new HashSet<string>() : counted);
            });
            Assert.True(run.Result != null == completes, $"{run.Error} after {run.Attempts} attempts");
            if (completes) Assert.Equal((all.Count - spare, times == int.MaxValue ? 1 : times, spare), (run.Result!.ParticipantAddresses.Count, refused, run.Excluded.Count));
            else Assert.Equal(new[] { behind }, run.Excluded.Keys);
            Assert.True(run.Attempts <= 9 && _waited <= 12 + FrostSessionStorage.DKG_UNPROGRESSED_SECONDS, $"{run.Attempts} attempts, {_waited} s");
            Assert.Empty(FrostMPCService.UnshownDkgFailures);
        }

        /// <summary>One that counts again is asked again where the ceremony would end without it, and not before.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneThatCountsAgain_ComesBackWhereItIsNeeded(bool leavesAgain)
        {
            var all = Registered(20);
            var (comesAndGoes, slow) = (all[0].ValidatorAddress, new HashSet<string>(StringComparer.Ordinal) { all[1].ValidatorAddress });
            var asked = new List<bool>();
            var run = await Run(all, 1, true, (attempt, uid, here) =>
            {
                asked.Add(here.Contains(comesAndGoes));
                if (attempt == 1 || (leavesAgain && attempt == 3)) Holds(comesAndGoes, 100M);
                if (attempt == 2) Holds(comesAndGoes, 5_000M);
                var counted = CountNow();
                return Answered(uid, here, _ => counted, slow);
            });
            // The second attempt goes on without it, and the one that fails there leaves nobody to spare.
            Assert.Equal(new[] { true, false, true }, asked);
            Assert.True(run.Result != null == !leavesAgain, run.Error);
            if (!leavesAgain) Assert.Contains(comesAndGoes, run.Result!.ParticipantAddresses);
            else Assert.StartsWith("Only 18 of the 19 needed", run.Error);
        }

        /// <summary>A node whose own chain knows none of the participants cannot tell who counts: it asks them all, as they were chosen.</summary>
        [Fact]
        public async Task ANodeThatCannotTell_LeavesNobodyOut()
        {
            var all = Enumerable.Range(0, 10).Select(i => new VBTCValidator { ValidatorAddress = $"xUnknown{i}", IPAddress = "127.0.0.1", IsActive = true }).ToList();
            var run = await Run(all, 0, false, (_, uid, here) => Answered(uid, here, _ => here.ToHashSet(StringComparer.Ordinal)));
            Assert.Equal(10, run.Result!.ParticipantAddresses.Count);
        }
    }
}
