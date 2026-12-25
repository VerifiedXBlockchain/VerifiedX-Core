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
    /// A ceremony had 64 attempts whatever its size. Validators that fail one after another cost it one each, so a re-key among 350, whose
    /// floor spares 70, ended for want of attempts while enough validators for the key were left; and a creation among 512, whose floor
    /// spares 51, had 12 left for everything else: a few honest validators that had no room for a moment ended one that had paid its fee.
    /// The attempts follow from what the floor can spare now.
    /// </summary>
    public partial class FrostDkgSittingOutTests
    {
        /// <summary>
        /// A re-key at each of its floors (90%, 80% once its key has been due for three days, 67% before the key floor's height): as many
        /// validators as the floor can spare fail in turn, and it completes with all the others. One more, and it is the floor that ends it.
        /// </summary>
        [Theory]
        [InlineData(40, FrostDkgAttestation.PublicParticipationShare)]
        [InlineData(40, FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0)]
        [InlineData(40, FrostDkgAttestation.RekeyParticipationShare)]
        [InlineData(350, FrostDkgAttestation.PublicParticipationShare)]
        [InlineData(350, FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0)]
        [InlineData(350, FrostDkgAttestation.RekeyParticipationShare)]
        [InlineData(512, FrostDkgAttestation.PublicParticipationShare)]
        [InlineData(512, FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0)]
        [InlineData(512, FrostDkgAttestation.RekeyParticipationShare)]
        public async Task ARekey_CompletesWithAsManyFailingInTurnAsItsFloorCanSpare(int n, double share)
        {
            var needed = FrostDkgAttestation.RequiredParticipants(n, share);
            var (all, spare) = (Validators(n), n - needed);
            foreach (var count in new[] { spare, spare + 1 })
            {
                var failing = all.TakeLast(count).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
                ForgetFailures();
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed", Began = true };
                    var here = participants.Select(p => p.ValidatorAddress).ToList();
                    if (here.FirstOrDefault(failing.Contains) is { } slow) attempt.Failed[slow] = "did not finish the key ceremony";
                    else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                    return Task.FromResult(attempt);
                };
                var run = await FrostMPCService.CoordinateDKGCeremony("k", "xLeader", all, FrostDkgAttestation.RekeyThresholdPercent, participantShortfall: k => k >= needed ? null : $"Only {k} of the {needed} needed", rekeyOf: "vault");
                Assert.True(run.Result != null == (count == spare), $"{count} failing: {run.Error} after {run.Attempts} attempts");
                Assert.Equal(spare + 1, run.Attempts);
                if (count == spare) Assert.Equal((needed, spare), (run.Result!.ParticipantAddresses.Count, run.Excluded.Count));
                else Assert.Contains($"of the {needed} needed", run.Error);
            }
        }

        /// <summary>
        /// Every validator is full, the creation pays the fee, and as many as its floor can spare fail slowly one after another, while each of
        /// the others has no room for a moment in one start of a thousand: it completes, led by the owner's node or by a web wallet's coordinator.
        /// </summary>
        [Theory]
        [InlineData(162, false)]
        [InlineData(162, true)]
        [InlineData(350, true)]
        [InlineData(512, false)]
        [InlineData(512, true)]
        public async Task ACreationThatPaid_CompletesWithTheSlowOnesTheFloorCanSpare_AndOthersThatHaveNoRoomForAMoment(int n, bool webWallet)
        {
            var most = 0;
            for (var seed = 1; seed <= 12; seed++)
            {
                ForgetFailures();
                using var network = new Timed(n);
                var random = new Random(seed);
                foreach (var a in network.All.Select(v => v.ValidatorAddress).Except(network.Slow))
                    network.NoRoomIn[a] = Enumerable.Range(1, 200).Where(_ => random.Next(1_000) == 0).ToArray();
                var run = await network.Create(webWallet ? FrostMPCService.PreSignedAttemptsFor(true, n) : null);
                Assert.True(run.Result != null, $"seed {seed}: {run.Error} after {run.Attempts} attempts");
                Assert.Equal(1, network.Paid);
                Assert.True(run.Result!.ParticipantAddresses.Count >= network.Needed);
                most = Math.Max(most, run.Attempts);
            }
            if (n == 512) Assert.True(most > 64, $"{most} attempts at most");
        }

        /// <summary>
        /// Validators give the creation's place to a leader that paid, one in each attempt and some minutes after its start. The owner of a web
        /// wallet signed the fee beforehand and it is good for an hour: it is sent within that, with some minutes to be mined in, however many
        /// attempts there are and however long each of them takes.
        /// </summary>
        [Theory]
        [InlineData(20, 120)]
        [InlineData(20, 360)]
        [InlineData(40, 120)]
        [InlineData(100, 30)]
        [InlineData(100, 120)]
        [InlineData(100, 360)]
        [InlineData(162, 120)]
        [InlineData(162, 360)]
        [InlineData(350, 120)]
        [InlineData(350, 360)]
        [InlineData(512, 120)]
        [InlineData(512, 360)]
        public async Task AFeeSignedBeforehand_IsAskedForWhileItIsGood_WherePlacesAreGivenAwayOneByOne(int n, int attemptTakes)
        {
            for (var seed = 1; seed <= 12; seed++)
            {
                ForgetFailures();
                var (random, seconds, askedAt, paid) = (new Random(seed), 60, 0, false);
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed", Began = true };
                    var here = participants.Select(p => p.ValidatorAddress).ToList();
                    attempt.KeepPlaces.UnionWith(here);
                    seconds += attemptTakes;
                    if (paid) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                    else
                    {
                        var outbid = here[random.Next(here.Count)];
                        attempt.Failed[outbid] = "did not generate Round 2 shares";
                        attempt.Busy.Add(outbid);
                        attempt.LostPlace.Add(outbid);
                    }
                    return Task.FromResult(attempt);
                };
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", Validators(n), 51, preSignedAuths: Delegated(FrostMPCService.PreSignedAttemptsFor(true, n)),
                    participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed", payPriorityFee: () => Task.FromResult(paid = (askedAt = seconds) <= Globals.MaxTxAgeSeconds),
                    feeGoodFor: () => Globals.MaxTxAgeSeconds - seconds);
                Assert.True(run.Result != null && paid, $"seed {seed}: {run.Error} after {run.Attempts} attempts, the fee asked for after {askedAt} s");
                Assert.InRange(askedAt, 0, Globals.MaxTxAgeSeconds - 300);
            }
        }

        /// <summary>
        /// A fee signed beforehand has little time left, or none, as the creation begins. It is not paid for that alone: some validators ask for it, and the others
        /// are enough. It is once an attempt without those has failed too; and one that has lapsed is asked for when the attempts run low, as ever.
        /// </summary>
        [Theory]
        [InlineData(600, 0, false)]
        [InlineData(600, 1, true)]
        [InlineData(3_000, 1, false)]
        [InlineData(-10, 1, false)]
        public async Task AFeeAboutToLapse_IsPaidOnlyOnceAnAttemptWithoutItHasFailed(int goodFor, int failWithoutIt, bool isPaid)
        {
            const int n = 40;
            var (all, ran, paid) = (Validators(n), 0, false);
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
            {
                ran++;
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                if (!paid) foreach (var full in here.Take(2).Where(a => a is "xS000" or "xS001")) { attempt.Failed[full] = FrostMPCService.PriorityFeeNeededFailure; attempt.Busy.Add(full); }
                if (attempt.Failed.Count == 0 && ran - 2 < failWithoutIt) (attempt.Began, attempt.Failed[here[^1]]) = (true, "did not finish the key ceremony");
                if (attempt.Failed.Count == 0) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                return Task.FromResult(attempt);
            };
            var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, preSignedAuths: Delegated(FrostMPCService.PreSignedAttemptsFor(true, n)),
                participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed", payPriorityFee: () => Task.FromResult(paid = true), feeGoodFor: () => goodFor);
            Assert.True(run.Result != null, run.Error);
            Assert.Equal((isPaid, 2 + failWithoutIt), (paid, run.Attempts));
        }

        /// <summary>
        /// Each of the validators that the floor can spare refuses two starts for want of a place, in turn with the others of them, and then fails one that began; each of
        /// the others has no room for a moment in one start of a thousand. The creation has attempts for all of that.
        /// </summary>
        [Theory]
        [InlineData(162, false)]
        [InlineData(350, true)]
        [InlineData(512, false)]
        [InlineData(512, true)]
        public async Task ACreation_HasAttemptsForAsManyAsTheFloorCanSpare_EachRefusingTwiceAndThenFailing(int n, bool webWallet)
        {
            for (var seed = 1; seed <= 12; seed++)
            {
                ForgetFailures();
                var (all, random, did, paid) = (Validators(n), new Random(seed), new Dictionary<string, int>(), false);
                var failing = all.TakeLast(n - Needed(n)).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
                FrostSessionStorage.TicketFeesForTests = _ => paid ? FrostSessionStorage.DkgPriorityFeePerPlace : 0M;
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                    var here = participants.Select(p => p.ValidatorAddress).ToList();
                    attempt.KeepPlaces.UnionWith(here);
                    void Refuses(string address, string reason) { attempt.Failed[address] = reason; attempt.Busy.Add(address); }
                    if (!paid) here.ForEach(a => Refuses(a, FrostMPCService.PriorityFeeNeededFailure));
                    else foreach (var honest in here.Where(a => !failing.Contains(a) && random.Next(1_000) == 0)) Refuses(honest, "refused the DKG start (HTTP 429)");
                    var next = paid ? here.Where(failing.Contains).OrderBy(a => did.GetValueOrDefault(a)).FirstOrDefault() : null;
                    if (next != null && did.GetValueOrDefault(next) < 2) { did[next] = did.GetValueOrDefault(next) + 1; Refuses(next, "refused the DKG start (HTTP 429)"); }
                    if (attempt.Failed.Count > 0) return Task.FromResult(attempt);
                    attempt.Began = true;
                    if (next != null) attempt.Failed[next] = "did not finish the key ceremony";
                    else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                    return Task.FromResult(attempt);
                };
                try
                {
                    var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, preSignedAuths: webWallet ? Delegated(FrostMPCService.PreSignedAttemptsFor(true, n)) : null,
                        participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed", payPriorityFee: () => Task.FromResult(paid = true));
                    Assert.True(run.Result != null, $"seed {seed}: {run.Error} after {run.Attempts} attempts");
                }
                finally { FrostSessionStorage.TicketFeesForTests = null; }
            }
        }

        /// <summary>
        /// As many validators as the floor can spare say one after another that they have no room, and say so as often as they are asked, while each
        /// of the others has none for a moment in one start of a thousand. One of the others that is needed again comes back before all of those.
        /// </summary>
        [Theory]
        [InlineData(350)]
        [InlineData(512)]
        public async Task ACreationThatPaid_CompletesWithoutThoseThatNeverHaveRoom(int n)
        {
            for (var seed = 1; seed <= 12; seed++)
            {
                ForgetFailures();
                var (all, random, paid) = (Validators(n), new Random(seed), false);
                var never = all.TakeLast(n - Needed(n)).Select(v => v.ValidatorAddress).ToDictionary(a => a, _ => 0, StringComparer.Ordinal);
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                    var here = participants.Select(p => p.ValidatorAddress).ToList();
                    attempt.KeepPlaces.UnionWith(here);
                    var full = !paid ? here : here.Where(a => !never.ContainsKey(a) && random.Next(1_000) == 0).ToList();
                    if (paid && here.Where(never.ContainsKey).OrderBy(a => never[a]).FirstOrDefault() is { } next) { never[next]++; full.Add(next); }
                    foreach (var a in full)
                    {
                        attempt.Failed[a] = paid ? "refused the DKG start (HTTP 429)" : FrostMPCService.PriorityFeeNeededFailure;
                        attempt.Busy.Add(a);
                    }
                    if (full.Count == 0) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                    return Task.FromResult(attempt);
                };
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed", payPriorityFee: () => Task.FromResult(paid = true));
                Assert.True(run.Result != null, $"seed {seed}: {run.Error} after {run.Attempts} attempts");
                Assert.True(run.Result!.ParticipantAddresses.Count >= Needed(n));
            }
        }

        /// <summary>
        /// One validator asks for the fee, and each attempt after that finds another without room for a moment. When 64 attempts would leave none to
        /// spare, the fee is paid, though the floor holds without the one that asked, and though it needs some then that had no room. One left out
        /// for the upload budget meanwhile stays out unless it is needed: there are attempts to spare for that.
        /// </summary>
        [Theory]
        [InlineData(350, true)]
        [InlineData(512, true)]
        [InlineData(350, false)]
        [InlineData(512, false)]
        public async Task TheFeeIsPaidWhenItIsDue_BesideOthersThatHadNoRoom(int n, bool othersNeeded)
        {
            var (all, spare, ran, paidAfter) = (Validators(n).Select(v => v.ValidatorAddress).ToList(), n - Needed(n), 0, 0);
            var due = 64 - 1 - 2 - spare; // one to finish with, two for the fee, one for each the floor can lose
            var (overBudget, sentWhole) = (all[^1], false);
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, wholeSet) =>
            {
                ran++;
                sentWhole |= wholeSet;
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed", Began = ran == 2 };
                var here = participants.Select(p => p.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
                if (ran == 2) attempt.Failed[overBudget] = FrostMPCService.UploadBudgetLeftOutFailure;
                var full = ran == 1 ? all.Take(1) : ran == 2 || ran > due ? Enumerable.Empty<string>() : all.Skip(ran).Take(ran == due && othersNeeded ? spare + 1 : 1);
                foreach (var a in full.Where(here.Contains))
                {
                    attempt.Failed[a] = ran == 1 ? FrostMPCService.PriorityFeeNeededFailure : "refused the DKG start (HTTP 429)";
                    attempt.Busy.Add(a);
                }
                if (attempt.Failed.Count == 0) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here.ToList() };
                return Task.FromResult(attempt);
            };
            var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", Validators(n), 51, preSignedAuths: Delegated(FrostMPCService.PreSignedAttemptsFor(true, n)),
                participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed", payPriorityFee: () => { paidAfter = ran; return Task.FromResult(true); });
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((due, due + 1, othersNeeded ? n : n - (due - 1)), (paidAfter, run.Attempts, run.Result!.ParticipantAddresses.Count));
            Assert.Equal((othersNeeded, othersNeeded), (sentWhole, run.Result.ParticipantAddresses.Contains(overBudget)));
        }

        /// <summary>
        /// One validator gives the place away once, and takes part from then on; nobody asks for the fee. When the fee is due says nothing of the
        /// others: those that have no room for a moment still come back for as long as there are attempts, while others fail one after another.
        /// </summary>
        [Theory]
        [InlineData(350)]
        [InlineData(512)]
        public async Task APlaceGivenAwayOnce_LeavesTheOthersTheirAttempts(int n)
        {
            for (var seed = 1; seed <= 12; seed++)
            {
                ForgetFailures();
                var (all, random, given) = (Validators(n), new Random(seed), false);
                var slow = all.TakeLast(n - Needed(n) - 5).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                    var here = participants.Select(p => p.ValidatorAddress).ToList();
                    foreach (var a in here.Where(a => !slow.Contains(a) && random.Next(1_000) == 0)) { attempt.Failed[a] = "refused the DKG start (HTTP 429)"; attempt.Busy.Add(a); }
                    if (attempt.Failed.Count > 0) return Task.FromResult(attempt);
                    attempt.Began = true;
                    if (!given) { given = true; attempt.Failed[here[3]] = "did not generate Round 2 shares"; attempt.Busy.Add(here[3]); attempt.LostPlace.Add(here[3]); }
                    else if (here.FirstOrDefault(slow.Contains) is { } next) attempt.Failed[next] = "did not finish the key ceremony";
                    else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                    return Task.FromResult(attempt);
                };
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed",
                    payPriorityFee: () => throw new InvalidOperationException("no fee is to be paid"));
                Assert.True(run.Result != null, $"seed {seed}: {run.Error} after {run.Attempts} attempts");
            }
        }

        /// <summary>
        /// The fee is paid, and one validator more than the floor can spare sees its block a few attempts late. As many as the floor can spare have no
        /// room from then on. When each of them has said so, one that saw the fee late has none in a single start: how often it refused before it saw the
        /// fee does not put it behind those that never have room, and the creation completes as soon as it did when all of them came back together.
        /// </summary>
        [Theory]
        [InlineData(40, 12, 27)]
        [InlineData(100, 5, 38)]
        [InlineData(162, 2, 53)]
        [InlineData(162, 8, 59)]
        [InlineData(512, 3, 159)]
        public async Task OneThatSeesTheFeeLate_IsNotPutBehindThoseThatNeverHaveRoom(int n, int late, int attempts)
        {
            var (all, spare, ran, paidBefore) = (Validators(n), n - Needed(n), 0, 0);
            var behind = all.Take(spare + 1).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            var never = all.TakeLast(spare).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            var (said, busyOnce) = (new HashSet<string>(StringComparer.Ordinal), false);
            FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
            {
                ran++;
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                attempt.KeepPlaces.UnionWith(here);
                void Refuses(string address, string reason) { attempt.Failed[address] = reason; attempt.Busy.Add(address); }
                if (paidBefore == 0) here.ForEach(a => Refuses(a, FrostMPCService.PriorityFeeNeededFailure));
                else if (ran <= paidBefore + late) here.Where(behind.Contains).ToList().ForEach(a => Refuses(a, FrostMPCService.PriorityFeeNeededFailure));
                else if (!busyOnce && said.Count == spare && here.Contains(all[0].ValidatorAddress)) { busyOnce = true; Refuses(all[0].ValidatorAddress, "refused the DKG start (HTTP 429)"); }
                else if (here.FirstOrDefault(never.Contains) is { } full) { said.Add(full); Refuses(full, "refused the DKG start (HTTP 429)"); }
                if (attempt.Failed.Count == 0) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                return Task.FromResult(attempt);
            };
            FrostSessionStorage.TicketFeesForTests = _ => paidBefore > 0 ? FrostSessionStorage.DkgPriorityFeePerPlace : 0M;
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed",
                    payPriorityFee: () => { paidBefore = ran; return Task.FromResult(true); });
                Assert.True(run.Result != null && busyOnce, $"{run.Error} after {run.Attempts} attempts");
                Assert.True(run.Attempts <= attempts, $"{run.Attempts} attempts");
            }
            finally { FrostSessionStorage.TicketFeesForTests = null; }
        }

        /// <summary>
        /// The fee is paid. 48 of the 51 validators the floor can spare each give the place away, then say that they have no room, then fail slowly, one
        /// after another; each of the others has no room for a moment in one start of a thousand. Of those that said so as often, the last one comes
        /// back first: with the one that waits longest first, a creation in six used up its attempts. So it is where one of the 48 only says each time
        /// that its network has as many ceremonies as it may: with all of them together for as long as it does, a creation in five did.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OfThoseThatStayFull_TheLastToSaySoComesBackFirst(bool oneAtItsMost)
        {
            const int n = 512;
            var prior = FrostMPCService.WaitBetweenAttempts;
            FrostMPCService.WaitBetweenAttempts = _ => Task.CompletedTask;
            FrostSessionStorage.TicketFeesForTests = _ => FrostSessionStorage.DkgPriorityFeePerPlace; // it counts throughout
            try
            {
                for (var seed = 1; seed <= 24; seed++)
                {
                    ForgetFailures();
                    var (all, random, paid) = (Validators(n), new Random(seed), false);
                    var acts = all.TakeLast(oneAtItsMost ? 47 : 48).Select(v => v.ValidatorAddress).ToDictionary(a => a, _ => 0, StringComparer.Ordinal);
                    var atItsMost = oneAtItsMost ? all[0].ValidatorAddress : "";
                    FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                    {
                        var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                        var here = participants.Select(p => p.ValidatorAddress).ToList();
                        attempt.KeepPlaces.UnionWith(here);
                        void Refuses(string address, string reason) { attempt.Failed[address] = reason; attempt.Busy.Add(address); }
                        if (!paid) here.ForEach(a => Refuses(a, FrostMPCService.PriorityFeeNeededFailure));
                        else here.Where(a => !acts.ContainsKey(a) && a != atItsMost && random.Next(1_000) == 0).ToList().ForEach(a => Refuses(a, "refused the DKG start (HTTP 429)"));
                        var next = paid ? here.Where(acts.ContainsKey).OrderBy(a => acts[a]).FirstOrDefault() : null;
                        var act = next == null ? -1 : acts[next]++;
                        if (paid && here.Contains(atItsMost)) { Refuses(atItsMost, "refused the DKG start (HTTP 429)"); attempt.AtItsMost.Add(atItsMost); }
                        if (act == 1) Refuses(next!, "refused the DKG start (HTTP 429)");
                        if (attempt.Failed.Count > 0) return Task.FromResult(attempt);
                        attempt.Began = true;
                        if (act == 0) { Refuses(next!, "did not generate Round 2 shares"); attempt.LostPlace.Add(next!); }
                        else if (act > 1) attempt.Failed[next!] = "did not finish the key ceremony";
                        else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                        return Task.FromResult(attempt);
                    };
                    var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed", payPriorityFee: () => Task.FromResult(paid = true));
                    Assert.True(run.Result != null, $"seed {seed}: {run.Error} after {run.Attempts} attempts");
                }
            }
            finally { (FrostMPCService.WaitBetweenAttempts, FrostSessionStorage.TicketFeesForTests) = (prior, null); }
        }

        /// <summary>
        /// The fee is paid, and one validator that is needed has as many ceremonies of this network as it may until some time after. As many as the
        /// floor can spare see the fee an attempt late, and are full from then on, one more with each attempt. Asked one by one between two waits
        /// for the first, they used up the attempts before a place came free there.
        /// </summary>
        [Theory]
        [InlineData(162, 600, 2)]
        [InlineData(200, 540, 2)]
        [InlineData(350, 480, 2)]
        [InlineData(350, 600, 5)]
        public async Task WhileOneIsWaitedFor_ThoseThatStayFullComeBackTogether(int n, int freeAfter, int refusedAttempt)
        {
            var prior = FrostMPCService.WaitBetweenAttempts;
            try
            {
                for (var again = 0; again < 4; again++) // the waits are random by a quarter
                {
                    ForgetFailures();
                    var (all, spare, ran, paidBefore, now, paidAt) = (Validators(n), n - Needed(n), 0, 0, 0.0, double.MaxValue);
                    var full = all.TakeLast(spare).Select((v, i) => (v.ValidatorAddress, i)).ToDictionary(v => v.ValidatorAddress, v => v.i, StringComparer.Ordinal);
                    FrostMPCService.WaitBetweenAttempts = time => { now += time.TotalSeconds; return Task.CompletedTask; };
                    FrostSessionStorage.TicketFeesForTests = _ => now >= paidAt && now < paidAt + 600 ? FrostSessionStorage.DkgPriorityFeePerPlace : 0M;
                    FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                    {
                        ran++;
                        var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                        var here = participants.Select(p => p.ValidatorAddress).ToList();
                        attempt.KeepPlaces.UnionWith(here);
                        void Refuses(string address, string reason) { attempt.Failed[address] = reason; attempt.Busy.Add(address); }
                        foreach (var a in here)
                            if (a == all[0].ValidatorAddress) { if (now < paidAt + freeAfter || paidBefore == 0) { Refuses(a, "refused the DKG start (HTTP 429)"); attempt.AtItsMost.Add(a); } }
                            else if (paidBefore == 0 || (ran == paidBefore + 1 && full.ContainsKey(a))) Refuses(a, FrostMPCService.PriorityFeeNeededFailure);
                            else if (full.TryGetValue(a, out var i) && ran > paidBefore + 1 + i) Refuses(a, "refused the DKG start (HTTP 429)");
                        now += refusedAttempt;
                        if (attempt.Failed.Count == 0) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                        return Task.FromResult(attempt);
                    };
                    var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed",
                        payPriorityFee: () => { (paidBefore, now) = (ran, now + 24); paidAt = now; return Task.FromResult(true); });
                    Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts and {now:0} s");
                    Assert.True(paidBefore > 0);
                }
            }
            finally { (FrostMPCService.WaitBetweenAttempts, FrostSessionStorage.TicketFeesForTests) = (prior, null); }
        }

        /// <summary>
        /// One more than the floor can spare stay full, the last to begin so after the place that was waited for came free. From there on they come back
        /// one at a time again, though starts are still refused: with all of them come those that fail next, and each of them costs an attempt.
        /// </summary>
        [Fact]
        public async Task OnceThePlaceWaitedForIsFree_ThoseThatStayFullComeBackOneByOne()
        {
            const int n = 162;
            var prior = FrostMPCService.WaitBetweenAttempts;
            try
            {
                var (all, waited, paidAt, from, ran, asked) = (Validators(n), false, 0, 0, 0, new List<int>());
                var full = all.TakeLast(n - Needed(n) + 1).Select((v, i) => (v.ValidatorAddress, i)).ToDictionary(v => v.ValidatorAddress, v => v.i, StringComparer.Ordinal);
                FrostMPCService.WaitBetweenAttempts = _ => { waited = true; return Task.CompletedTask; };
                FrostSessionStorage.TicketFeesForTests = _ => paidAt > 0 ? FrostSessionStorage.DkgPriorityFeePerPlace : 0M;
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    ran++;
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                    var here = participants.Select(p => p.ValidatorAddress).ToList();
                    attempt.KeepPlaces.UnionWith(here);
                    void Refuses(string address, string reason) { attempt.Failed[address] = reason; attempt.Busy.Add(address); }
                    if (paidAt == 0) here.ForEach(a => Refuses(a, FrostMPCService.PriorityFeeNeededFailure));
                    else if (!waited && here.Contains(all[0].ValidatorAddress)) { Refuses(all[0].ValidatorAddress, "refused the DKG start (HTTP 429)"); attempt.AtItsMost.Add(all[0].ValidatorAddress); }
                    if (paidAt > 0 && here.Count == n) from = ran; // all of them are asked: from here on one more is full with each start
                    if (paidAt > 0 && asked.Count < 8)
                        here.Where(a => full.TryGetValue(a, out var i) && (i == full.Count - 1 ? waited : ran >= from + i)).ToList().ForEach(a => Refuses(a, "refused the DKG start (HTTP 429)"));
                    if (waited) asked.Add(here.Count);
                    if (attempt.Failed.Count == 0) (attempt.Began, attempt.Result) = (true, new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here });
                    return Task.FromResult(attempt);
                };
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed", payPriorityFee: () => { paidAt = ran; return Task.FromResult(true); });
                Assert.True(run.Result != null, run.Error);
                Assert.True(waited);
                Assert.All(asked, count => Assert.Equal(Needed(n), count));
            }
            finally { (FrostMPCService.WaitBetweenAttempts, FrostSessionStorage.TicketFeesForTests) = (prior, null); }
        }

        /// <summary>
        /// Fifteen of a hundred stay full for some starts, then five of them have room and the ceremony begins. Another gives its place away in that start
        /// and stays full for good; the other ten have room from then on. Asked first for as long as it had been full less often than those, it used up
        /// the attempts.
        /// </summary>
        [Theory]
        [InlineData(20)]
        [InlineData(40)]
        public async Task OneThatIsFullLate_IsNotAskedAloneForAllTheTimesTheOthersWereFull(int fullFor)
        {
            const int n = 100;
            var (all, paid, ran, began, refused) = (Validators(n), false, 0, false, 0);
            var (late, full) = (all[0].ValidatorAddress, all.Skip(1).Take(15).Select(v => v.ValidatorAddress).ToList());
            var prior = FrostMPCService.WaitBetweenAttempts;
            try
            {
                FrostMPCService.WaitBetweenAttempts = _ => Task.CompletedTask;
                FrostSessionStorage.TicketFeesForTests = _ => paid ? FrostSessionStorage.DkgPriorityFeePerPlace : 0M;
                FrostMPCService.AttemptRunnerForTests = (uid, _, participants, _, _) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                    var here = participants.Select(p => p.ValidatorAddress).ToList();
                    attempt.KeepPlaces.UnionWith(here);
                    void Refuses(string address, string reason) { attempt.Failed[address] = reason; attempt.Busy.Add(address); }
                    if (paid) ran++;
                    if (!paid) here.ForEach(a => Refuses(a, FrostMPCService.PriorityFeeNeededFailure));
                    else if (began && here.Contains(late)) { Refuses(late, "refused the DKG start (HTTP 429)"); refused++; }
                    else if (!began) full.Skip(ran <= fullFor ? 0 : 5).Where(here.Contains).ToList().ForEach(a => Refuses(a, "refused the DKG start (HTTP 429)"));
                    if (attempt.Failed.Count > 0) return Task.FromResult(attempt);
                    attempt.Began = true;
                    if (!began) { Refuses(late, "did not generate Round 2 shares"); attempt.LostPlace.Add(late); }
                    else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                    began = true;
                    return Task.FromResult(attempt);
                };
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", all, 51, participantShortfall: k => k >= Needed(n) ? null : $"Only {k} of the {Needed(n)} needed", payPriorityFee: () => Task.FromResult(paid = true));
                Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts, {refused} of them refused by the one that was full late");
                Assert.True(refused <= 3, $"it was asked {refused} times");
            }
            finally { (FrostMPCService.WaitBetweenAttempts, FrostSessionStorage.TicketFeesForTests) = (prior, null); }
        }

        /// <summary>The attempts follow what the floor can spare: as many as ever for a small ceremony, enough at every size, and never more than a ceremony of 512 has.</summary>
        [Fact]
        public void TheAttempts_FollowWhatTheFloorCanSpare()
        {
            for (var n = FrostDkgAttestation.MinParticipants; n <= FrostDkgAttestation.MaxParticipants; n++)
                foreach (var share in new[] { FrostDkgAttestation.PublicParticipationShare, FrostDkgAttestation.SteppedRekeyParticipationPercent / 100.0, FrostDkgAttestation.RekeyParticipationShare })
                {
                    var spare = n - FrostDkgAttestation.RequiredParticipants(n, share);
                    Assert.True(FrostMPCService.MaxDkgAttempts(spare) >= Math.Max(64, 2 * spare + 12), $"{n} at {share}");
                }
            Assert.Equal((64, 76, 216), (FrostMPCService.MaxCreationAttempts(4), FrostMPCService.MaxCreationAttempts(162), FrostMPCService.MaxCreationAttempts(512)));
            Assert.Equal(FrostMPCService.MaxCreationAttempts(512), FrostMPCService.MaxDelegatedDkgAttempts);
            Assert.Equal((684, 852), (FrostMPCService.MaxDkgAttempts(int.MaxValue), FrostMPCService.MostAttemptsWithoutAFee(int.MaxValue)));
            Assert.True(FrostMPCService.MostAttemptsWithoutAFee(int.MaxValue) <= FrostSessionStorage.MaxSeenDkgStartsPerLeader, "a validator refuses a leader its last starts");
            Assert.Equal((64, 216, FrostMPCService.MaxPreSignedDkgAttempts), (FrostMPCService.PreSignedAttemptsFor(true, 100), FrostMPCService.PreSignedAttemptsFor(true), FrostMPCService.PreSignedAttemptsFor(false, 512)));
        }
    }
}
