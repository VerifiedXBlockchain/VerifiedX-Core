using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A re-key, and a creation that paid no fee, dropped a validator for good that had no room for a moment twice. It failed nothing, and
    /// used up what the floor can spare: among 512 validators, nearly every re-key ended though enough of them were left. It comes back when
    /// the floor needs it now, as one does once the fee is paid.
    /// </summary>
    public partial class FrostDkgSittingOutTests
    {
        private const string NoRoomNow = "refused the DKG start (HTTP 429)";

        /// <summary>What <see cref="FrostMPCService.WaitBetweenAttempts"/> was asked to wait before each attempt, in seconds.</summary>
        private static List<double> NoteThePauses()
        {
            var pauses = new List<double> { 0 };
            FrostMPCService.WaitBetweenAttempts = time => { pauses[^1] += time.TotalSeconds; return Task.CompletedTask; };
            return pauses;
        }

        /// <summary>
        /// As many as the floor can spare fail slowly, one after another, while each of the others has no room for a moment in one start of a
        /// thousand: a re-key at each of its floors completes, and so does a creation without a fee, with every one of the others.
        /// </summary>
        [Theory]
        [InlineData(350, FrostDkgAttestation.PublicParticipationShare, true)]
        [InlineData(350, FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0, true)]
        [InlineData(350, FrostDkgAttestation.RekeyParticipationShare, true)]
        [InlineData(512, FrostDkgAttestation.PublicParticipationShare, true)]
        [InlineData(512, FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0, true)]
        [InlineData(512, FrostDkgAttestation.RekeyParticipationShare, true)]
        [InlineData(350, FrostDkgAttestation.PublicParticipationShare, false)]
        [InlineData(512, FrostDkgAttestation.PublicParticipationShare, false)]
        public async Task WithoutAFee_ACeremonyCompletesWithTheSlowOnesTheFloorCanSpare_AndOthersThatHaveNoRoomForAMoment(int n, double share, bool rekey)
        {
            var needed = FrostDkgAttestation.RequiredParticipants(n, share);
            var all = Validators(n);
            var slow = all.Skip(needed).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            for (var seed = 1; seed <= 12; seed++)
            {
                ForgetFailures();
                var random = new Random(seed);
                var twice = new Dictionary<string, int>(StringComparer.Ordinal);
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                    var here = participants.Select(p => p.ValidatorAddress).ToList();
                    foreach (var a in here.Where(a => !slow.Contains(a) && random.Next(1_000) == 0))
                    {
                        attempt.Failed[a] = NoRoomNow;
                        attempt.Busy.Add(a);
                        twice[a] = twice.GetValueOrDefault(a) + 1;
                    }
                    if (attempt.Failed.Count > 0) return Task.FromResult(attempt);
                    attempt.Began = true;
                    if (here.FirstOrDefault(slow.Contains) is { } fails) attempt.Failed[fails] = "did not finish the key ceremony";
                    else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                    return Task.FromResult(attempt);
                };
                var run = await FrostMPCService.CoordinateDKGCeremony("k", "xLeader", all, FrostDkgAttestation.RekeyThresholdPercent, participantShortfall: k => k >= needed ? null : $"Only {k} of the {needed} needed",
                    rekeyOf: rekey ? "vault" : null, payPriorityFee: rekey ? null : () => throw new InvalidOperationException("no fee is asked for"));
                Assert.True(run.Result != null, $"seed {seed}: {run.Error} after {run.Attempts} attempts, {twice.Values.Count(times => times > 1)} without room more than once");
                Assert.Equal(needed, run.Result!.ParticipantAddresses.Count);
                Assert.Equal(slow, run.Excluded.Keys.ToHashSet(StringComparer.Ordinal));
            }
        }

        /// <summary>
        /// Before it fails slowly, each of those the floor can spare refuses two starts, one of them at a time: for want of room, or for who takes part,
        /// or once for each. That is three attempts for each, and the starts that others refuse come on top.
        /// </summary>
        [Theory]
        [InlineData(350, FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0, true, 2, 0)]
        [InlineData(512, FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0, true, 2, 0)]
        [InlineData(512, FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0, true, 0, 2)]
        [InlineData(512, FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0, true, 1, 1)]
        [InlineData(512, FrostDkgAttestation.PublicParticipationShare, false, 2, 0)]
        [InlineData(512, FrostDkgAttestation.PublicParticipationShare, false, 0, 2)]
        public async Task WithoutAFee_ACeremonyCompletes_WhereThoseTheFloorCanSpareRefuseTwiceFirst(int n, double share, bool rekey, int noRoom, int forWhoTakesPart)
        {
            var needed = FrostDkgAttestation.RequiredParticipants(n, share);
            var all = Validators(n);
            FrostMPCService.WaitBetweenAttempts = _ => Task.CompletedTask;
            for (var seed = 1; seed <= 6; seed++)
            {
                ForgetFailures();
                var random = new Random(seed);
                var refused = all.Skip(needed).ToDictionary(v => v.ValidatorAddress, _ => 0, StringComparer.Ordinal);
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                    var here = participants.Select(p => p.ValidatorAddress).ToList();
                    void NoRoom(string a) { attempt.Failed[a] = NoRoomNow; attempt.Busy.Add(a); }
                    foreach (var a in here.Where(a => !refused.ContainsKey(a) && random.Next(1_000) == 0)) NoRoom(a);
                    if (here.Where(a => refused.TryGetValue(a, out var times) && times < noRoom + forWhoTakesPart).OrderBy(a => refused[a]).FirstOrDefault() is { } refuses)
                    {
                        if (refused[refuses]++ < noRoom) NoRoom(refuses);
                        else { attempt.Failed[refuses] = "refused the DKG start (HTTP 403)"; attempt.RefusedStart.Add(refuses); attempt.OthersCount.Add(refuses); }
                    }
                    if (attempt.Failed.Count > 0) return Task.FromResult(attempt);
                    attempt.Began = true;
                    if (here.FirstOrDefault(refused.ContainsKey) is { } fails) attempt.Failed[fails] = "did not finish the key ceremony";
                    else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                    return Task.FromResult(attempt);
                };
                var run = await FrostMPCService.CoordinateDKGCeremony("k", "xLeader", all, FrostDkgAttestation.RekeyThresholdPercent, participantShortfall: k => k >= needed ? null : $"Only {k} of the {needed} needed",
                    rekeyOf: rekey ? "vault" : null, payPriorityFee: rekey ? null : () => throw new InvalidOperationException("no fee is asked for"));
                Assert.True(run.Result != null, $"seed {seed}: {run.Error} after {run.Attempts} attempts");
                Assert.Equal(needed, run.Result!.ParticipantAddresses.Count);
            }
        }

        /// <summary>Those that the ceremony cannot do without have no room twice each, one after another: each is waited for by itself, and has room then.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TwelveThatHaveNoRoomForAMoment_OneAfterAnother_DoNotUseUpEachOthersTime(bool rekey)
        {
            var all = Validators(40);
            var (pauses, ran) = (NoteThePauses(), 0);
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var full = ran++ / 2;
                if (full < 12) { attempt.Failed[all[full].ValidatorAddress] = NoRoomNow; attempt.Busy.Add(all[full].ValidatorAddress); }
                else { attempt.Began = true; attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() }; }
                return Task.FromResult(attempt);
            };
            var run = await FrostMPCService.CoordinateDKGCeremony("k", "xLeader", all, 67, participantShortfall: k => k >= 40 ? null : $"Only {k} of the 40 needed",
                rekeyOf: rekey ? "vault" : null, payPriorityFee: rekey ? null : () => throw new InvalidOperationException("no fee is asked for"));
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts and {pauses.Sum()} s");
            Assert.Equal((25, 12 * 5.0), (run.Attempts, pauses.Sum()));
        }

        /// <summary>Seven that the ceremony cannot do without have no room for its first six starts, at the same time: a pause is waited for all of them, and counts once for each.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SevenThatHaveNoRoomAtTheSameTime_AreWaitedForTogether(bool rekey)
        {
            var all = Validators(40);
            var (pauses, ran) = (NoteThePauses(), 0);
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                if (ran++ < 6) foreach (var full in all.Take(7)) { attempt.Failed[full.ValidatorAddress] = NoRoomNow; attempt.Busy.Add(full.ValidatorAddress); }
                else { attempt.Began = true; attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() }; }
                return Task.FromResult(attempt);
            };
            var run = await FrostMPCService.CoordinateDKGCeremony("k", "xLeader", all, 67, participantShortfall: k => k >= 40 ? null : $"Only {k} of the 40 needed",
                rekeyOf: rekey ? "vault" : null, payPriorityFee: rekey ? null : () => throw new InvalidOperationException("no fee is asked for"));
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts and {pauses.Sum()} s");
            Assert.Equal((7, 5.0 + 5 + 10 + 20 + 40), (run.Attempts, pauses.Sum()));
        }

        /// <summary>
        /// One the ceremony cannot do without stays full. It is asked at once the first time, then after longer and longer, two minutes in all:
        /// its owner hears within minutes that it was in vain, and which fee would have won a place, and none is paid that nobody chose.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OneThatStaysFull_IsAskedAgainAfterLongerAndLonger_AndTheCeremonyEndsAfterTwoMinutes(bool rekey)
        {
            var all = Validators(10);
            var full = all[0].ValidatorAddress;
            var pauses = NoteThePauses();
            FrostMPCService.AttemptRunnerForTests = (_, _, _, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                attempt.Failed[full] = rekey ? NoRoomNow : FrostMPCService.PriorityFeeNeededFailure;
                attempt.Busy.Add(full);
                if (!rekey) attempt.FeeThatWins[full] = 5M;
                pauses.Add(0);
                return Task.FromResult(attempt);
            };
            var run = await FrostMPCService.CoordinateDKGCeremony("k", "xLeader", all, 67, participantShortfall: k => k >= 10 ? null : $"Only {k} of the 10 needed",
                rekeyOf: rekey ? "vault" : null, payPriorityFee: rekey ? null : () => throw new InvalidOperationException("the priority fee wins no place here"));
            Assert.Null(run.Result);
            Assert.StartsWith("Only 9 of the 10 needed", run.Error);
            Assert.Equal(new double[] { 0, 0, 5, 5, 10, 20, 40, 40, 0 }, pauses);
            Assert.Equal((8, rekey ? null : 5M), (run.Attempts, run.PriorityFeeThatWins));
            Assert.Equal(new[] { full }, run.Excluded.Keys);
        }

        /// <summary>The two minutes are counted from the last start that everyone took: a validator full now and then through a long ceremony does not use them up.</summary>
        [Fact]
        public async Task AStartThatEveryoneTook_BeginsTheTwoMinutesAgain()
        {
            var all = Validators(20);
            var (full, slow) = (all[0].ValidatorAddress, all.Skip(15).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal));
            var (pauses, refused, failed) = (NoteThePauses(), 0, 0);
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                pauses.Add(0);
                if (here.Contains(full) && refused++ % 6 != 5)                       // five refusals, then it has room for one start
                {
                    attempt.Failed[full] = NoRoomNow;
                    attempt.Busy.Add(full);
                    return Task.FromResult(attempt);
                }
                attempt.Began = true;
                if (here.FirstOrDefault(slow.Contains) is { } fails) { attempt.Failed[fails] = "did not finish the key ceremony"; failed++; }
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                return Task.FromResult(attempt);
            };
            // Every start names the full one: the floor is all of those that have not failed.
            var run = await FrostMPCService.CoordinateDKGCeremony("k", "xLeader", all, 67, participantShortfall: k => k >= 20 - failed ? null : $"Only {k}", rekeyOf: "vault");
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts and {pauses.Sum()} s");
            Assert.Contains(full, run.Result!.ParticipantAddresses);
            Assert.True(pauses.Sum() > 2 * FrostSessionStorage.DKG_UNPROGRESSED_SECONDS, $"{pauses.Sum()} s");
        }

        /// <summary>
        /// One that takes the start and has no room minutes after it costs the ceremony minutes each time: asked once more, and dropped then,
        /// whether or not it refused a start before.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OneThatHasNoRoomAfterItsStart_IsDroppedTheSecondTime_WithoutAFeeToo(bool refusedBefore)
        {
            var all = Validators(10);
            var (loses, slowAttempts, ran) = (all[0].ValidatorAddress, 0, 0);
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                attempt.Began = !(refusedBefore && ran++ == 0);
                if (!here.Contains(loses)) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                else
                {
                    attempt.Failed[loses] = attempt.Began ? "did not provide a Round 1 commitment" : NoRoomNow;
                    attempt.Busy.Add(loses);
                    if (attempt.Began) { attempt.LostPlace.Add(loses); slowAttempts++; }
                }
                return Task.FromResult(attempt);
            };
            var run = await FrostMPCService.CoordinateDKGCeremony("k", "xLeader", all, 67, participantShortfall: k => k >= 10 ? null : $"Only {k} of the 10 needed", rekeyOf: "vault");
            Assert.Null(run.Result);
            Assert.Equal(2, slowAttempts);
        }

        /// <summary>
        /// One asks for the priority fee and another has no room, and the creation needs both: the fee is paid once the other had room, not
        /// while it may be paid for nothing.
        /// </summary>
        [Fact]
        public async Task TheFee_IsNotPaid_WhileOneThatStaysFullForAnotherReasonIsNeededToo()
        {
            var all = Validators(10);
            var (asks, busy, fails) = (all[0].ValidatorAddress, all[1].ValidatorAddress, all[9].ValidatorAddress);
            var (ran, paidBefore) = (0, 0);
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
                ran++;
                if (ran > 1 && here.Contains(asks) && paidBefore == 0) { attempt.Failed[asks] = FrostMPCService.PriorityFeeNeededFailure; attempt.Busy.Add(asks); }
                if (ran is > 1 and < 6 && here.Contains(busy)) { attempt.Failed[busy] = NoRoomNow; attempt.Busy.Add(busy); }
                if (attempt.Failed.Count > 0) return Task.FromResult(attempt);
                attempt.Began = true;
                if (here.Contains(fails)) attempt.Failed[fails] = "did not finish the key ceremony";
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here.ToList() };
                return Task.FromResult(attempt);
            };
            var run = await FrostMPCService.CoordinateDKGCeremony("k", "xLeader", all, 51, participantShortfall: k => k >= 9 ? null : $"Only {k} of the 9 needed",
                payPriorityFee: () => { Assert.Equal(0, paidBefore); paidBefore = ran + 1; return Task.FromResult(true); });
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((7, 7), (paidBefore, run.Attempts));
            Assert.Equal(new[] { fails }, run.Excluded.Keys);
        }
    }
}
