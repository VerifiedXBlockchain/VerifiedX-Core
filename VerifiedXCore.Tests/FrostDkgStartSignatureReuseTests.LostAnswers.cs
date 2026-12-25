using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator that took a start whose answer was lost keeps a place its coordinator does not know of. Once the ceremony is over it is told so too,
    /// without freeing a place that another creation of the same leader has by then.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        /// <summary>
        /// This validator, with its own routes, takes the creation's place, and its answer is lost on the way: as one of the attempt, which fails by it, or
        /// with a place held beside the attempt that gives the key. The place is free once the creation has its key, and not before that.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task APlaceWhoseAnswerWasLost_IsFreeOnceTheCreationHasItsKey(bool heldBeside)
        {
            using var server = await ParticipantServer();                                   // the validators' registered keys
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, me, uid) = (Signers[3], Signers.Single(s => s.Address == Globals.ValidatorAddress), FrostDkgAttestation.NewContractUid(Signers[3].Address));
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            using var here = new HttpMessageInvoker(server.CreateHandler());
            var signed = Attempts(owner, uid, 8);
            var (lost, keptAtTheLastStart) = (0, -1);
            var (prior, priorCeremony, priorLibrary, priorNetwork) = (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests, Globals.FrostFFIAvailable, Globals.BTCNetwork);
            try
            {
                var ceremony = new AWholeCeremony(Signers.Where(s => s != me), me, busyAt: "none")
                {
                    Here = async (request, cancel) =>
                    {
                        var answer = await here.SendAsync(request, cancel);
                        if (!request.RequestUri!.AbsolutePath.EndsWith("/start", StringComparison.Ordinal)) return answer;
                        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                        (lost, keptAtTheLastStart) = (lost + 1, KeptPlaces().Count());
                        throw new System.IO.IOException("lost on the way");
                    },
                };
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (true, FrostDkgAttestation.ConsensusNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                if (heldBeside) FrostMPCService.RecentDkgFailures[me.Address] = (long.MaxValue, "did not finish the key ceremony");
                FrostMPCService.SigningHttpForTests = FrostMPCService.CeremonyHttpForTests = new HttpClient(ceremony) { Timeout = TimeSpan.FromSeconds(10) };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, ceremony.Validators(), 51, preSignedAuths: signed, participantShortfall: k => k >= 3 ? null : $"Only {k}", payPriorityFee: () => Task.FromResult(true));
                Assert.True(run.Result != null, $"{run.Error} {string.Join("; ", run.Excluded.Values)}");
                Assert.Equal((heldBeside ? 2 : 3, 3), (run.Attempts, run.Result!.ParticipantAddresses.Count));
                Assert.True(SpinWait.SpinUntil(() => lost > 0 && !KeptPlaces().Any(), TimeSpan.FromSeconds(15)), $"{lost} answers lost; {KeptPlaces().Count()} places kept");
                Assert.Equal(1, keptAtTheLastStart);
                var told = ceremony.Came.Where(c => c.By == me.Address && c.Abort is { Finished: true }).ToList();
                Assert.All(told, c => Assert.Equal(signed[1].SessionId, c.Abort!.SessionId));        // the first was refused for the fee
                Assert.DoesNotContain(FrostSessionStorage.DKGSessions.Values, s => s.LeaderAddress == owner.Address);
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests) = (prior, priorCeremony);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (priorLibrary, priorNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        /// <summary>
        /// A validator took one start and left later ones unanswered. It may have a place for any of them, and for the ones before that a place may be
        /// another creation's of the leader by now: it is told of the newest first, and of none after the one that freed a place. One of an earlier version
        /// does not say which that is. A re-key without its key tells them the same.
        /// </summary>
        [Theory]
        [InlineData(3, false, new[] { 3 })]
        [InlineData(2, false, new[] { 3, 2 })]
        [InlineData(1, false, new[] { 3, 2, 1 })]     // neither later start arrived
        [InlineData(0, false, new[] { 3, 2, 1 })]     // it keeps none any more, or does not say so
        [InlineData(2, true, new[] { 3, 2 })]
        public async Task AValidatorIsToldOfItsNewestStartFirst_UntilAPlaceIsFree(int placeIsOf, bool rekeyWithoutAKey, int[] toldOf)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            var (owner, uid) = (Signers[3], FrostDkgAttestation.NewContractUid(Signers[3].Address));
            var signed = Attempts(owner, uid, 5);
            var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.0.{i + 1}", IsActive = true }).ToList();
            var (it, attempts) = (validators[0], 0);
            var way = new FreesAPlace { Of = placeIsOf == 0 ? null : signed[placeIsOf].SessionId };
            var (prior, priorLibrary, priorSpare) = (FrostMPCService.SigningHttpForTests, Globals.FrostFFIAvailable, FrostSessionStorage.CeremonyValidatorsForTests);
            try
            {
                Globals.FrostFFIAvailable = true;
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                FrostMPCService.SigningHttpForTests = new HttpClient(way);
                FrostMPCService.AttemptRunnerForTests = (contract, session, participants, auth, _) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                    var number = attempts++;
                    if (number == 4)
                    {
                        if (!rekeyWithoutAKey) attempt.Result = new FrostDKGResult { ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList(), TaprootAddress = "bc1p" };
                        return Task.FromResult(attempt);
                    }
                    // Taken and answered at the first two attempts; at the next two the answer was lost, or the start was.
                    (number < 2 ? attempt.TookPlace : attempt.Unanswered).Add(it.ValidatorAddress);
                    attempt.KeepPlaces.Add(it.ValidatorAddress);
                    attempt.Outdated = true;                                                      // nobody failed: it runs again
                    return Task.FromResult(attempt);
                };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, validators, 51, preSignedAuths: signed, rekeyOf: rekeyWithoutAKey ? "vault" : null);
                Assert.Equal((5, rekeyWithoutAKey), (run.Attempts, run.Result == null));
                Assert.True(SpinWait.SpinUntil(() => way.Told.Count >= toldOf.Length, TimeSpan.FromSeconds(10)));
                await Task.Delay(300);
                Assert.Equal(toldOf.Select(i => signed[i].SessionId), way.Told.Select(t => t.SessionId));
                Assert.All(way.Told, t => Assert.True(t.Finished));
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, Globals.FrostFFIAvailable, FrostMPCService.AttemptRunnerForTests) = (prior, priorLibrary, null);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        /// <summary>The validators of <see cref="AValidatorIsToldOfItsNewestStartFirst_UntilAPlaceIsFree"/>: one of them has a place kept for one start.</summary>
        private sealed class FreesAPlace : HttpMessageHandler
        {
            public string? Of;
            public readonly System.Collections.Concurrent.ConcurrentQueue<FrostDKGAbortRequest> Told = new();
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var told = JsonConvert.DeserializeObject<FrostDKGAbortRequest>(await request.Content!.ReadAsStringAsync(cancel))!;
                Told.Enqueue(told);
                var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                if (told.SessionId == Of) answer.Headers.Add(KeptDkgPlace.FreedHeader, "1");
                return answer;
            }
        }

        /// <summary>
        /// Two creations of one owner, each with a place here. The first one's later start takes the place that was the second's, so the place its earlier
        /// start took is the second's by then. This validator says for which start it freed a place, so the coordinator tells it of no other, and the second goes on.
        /// </summary>
        [Fact]
        public async Task ThisValidatorSays_WhichStartsPlaceItFreed()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 2 * FrostSessionStorage.DkgPriorityFeePerPlace };
            async Task<(HttpStatusCode Status, bool Freed)> Tell(FrostDKGStartRequest of, bool finished)
            {
                using var client = server.CreateClient();
                using var answer = await client.PostAsync("/frost/dkg/abort", new StringContent(Told(of, m => SignedBy(owner, m), finished), System.Text.Encoding.UTF8, "application/json"));
                return (answer.StatusCode, answer.Headers.Contains(KeptDkgPlace.FreedHeader));
            }
            var (second, first, firstAgain, secondAgain) = (NextStart(false, owner).Start, NextStart(false, owner).Start, NextStart(false, owner).Start, NextStart(false, owner).Start);
            await Taken(server, second);
            foreach (var place in KeptPlaces()) place.TakenAt -= 5;
            await Taken(server, first);
            Assert.Equal((HttpStatusCode.OK, false), await Tell(second, finished: false));       // given up: their places are kept
            Assert.Equal((HttpStatusCode.OK, false), await Tell(first, finished: false));
            await Taken(server, firstAgain);
            Assert.Equal(new[] { first.SessionId, firstAgain.SessionId }.OrderBy(id => id), KeptPlaces().Select(p => p.TakenBy).OrderBy(id => id));
            Assert.Equal((HttpStatusCode.OK, false), await Tell(NextStart(false, owner).Start, finished: true)); // of a start that did not arrive
            Assert.Equal((HttpStatusCode.OK, true), await Tell(firstAgain, finished: true));
            OthersTakeEveryFreePlace();
            room.Paid = 0M;
            await Taken(server, secondAgain);
            Assert.Equal(secondAgain.SessionId, Assert.Single(KeptPlaces()).TakenBy);
            Assert.Equal((HttpStatusCode.OK, true), await Tell(secondAgain, finished: true));
            Assert.Equal((HttpStatusCode.NotFound, false), await Tell(secondAgain, finished: true)); // nothing is held for it any more
        }
    }
}
