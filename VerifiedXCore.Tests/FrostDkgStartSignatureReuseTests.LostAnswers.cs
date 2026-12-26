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
        /// with a place held beside the attempt that gives the key. The place is free once the creation has its key, and not before that. So it is where the
        /// start was asked again after the connection was reset, and that was answered "busy".
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task APlaceWhoseAnswerWasLost_IsFreeOnceTheCreationHasItsKey(bool heldBeside, bool busyAfterThat)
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
            var priorRetry = FrostMPCService.AskedAgainAfter;
            try
            {
                // The in-process validator answers from fixture state. Only the pause between retries is simulated.
                FrostMPCService.AskedAgainAfter = TimeSpan.FromMilliseconds(50);
                var ceremony = new AWholeCeremony(Signers.Where(s => s != me), me, busyAt: "none")
                {
                    Here = async (request, cancel) =>
                    {
                        var isStart = request.RequestUri!.AbsolutePath.EndsWith("/start", StringComparison.Ordinal);
                        if (isStart && busyAfterThat && lost > 0) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") };
                        var answer = await here.SendAsync(request, cancel);
                        if (!isStart) return answer;
                        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                        (lost, keptAtTheLastStart) = (lost + 1, KeptPlaces().Count());
                        throw busyAfterThat ? new HttpRequestException("reset") : new System.IO.IOException("lost on the way");
                    },
                };
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (true, FrostDkgAttestation.ConsensusNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                if (heldBeside) FrostMPCService.RecentDkgFailures[me.Address] = (long.MaxValue, "did not finish the key ceremony");
                FrostMPCService.SigningHttpForTests = FrostMPCService.CeremonyHttpForTests = new HttpClient(ceremony) { Timeout = TimeSpan.FromSeconds(10) };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, ceremony.Validators(), 51, preSignedAuths: signed, participantShortfall: k => k >= 3 ? null : $"Only {k}", payPriorityFee: () => Task.FromResult(true));
                Assert.True(run.Result != null, $"{run.Error} {string.Join("; ", run.Excluded.Values)}");
                Assert.Equal((true, 3), (run.Attempts == (heldBeside ? 2 : 3) || busyAfterThat, run.Result!.ParticipantAddresses.Count));
                Assert.True(SpinWait.SpinUntil(() => lost > 0 && !KeptPlaces().Any(), TimeSpan.FromSeconds(20)), $"{lost} answers lost; {KeptPlaces().Count()} places kept");
                Assert.Equal(1, keptAtTheLastStart);
                var told = ceremony.Came.Where(c => c.By == me.Address && c.Abort is { Finished: true }).ToList();
                Assert.All(told, c => Assert.Equal(signed[1].SessionId, c.Abort!.SessionId));        // the first was refused for the fee
                Assert.DoesNotContain(FrostSessionStorage.DKGSessions.Values, s => s.LeaderAddress == owner.Address);
            }
            finally
            {
                FrostMPCService.AskedAgainAfter = priorRetry;
                (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests) = (prior, priorCeremony);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (priorLibrary, priorNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        /// <summary>
        /// A validator took one start and left later ones unanswered. It may have a place for any of them, and one that it frees beside that would be another
        /// creation's of the leader: it is told of the next start only once it says that it freed none. Where it does not say (one of an earlier version), or its answer
        /// is lost, it is told of no other. One that is busy a moment is asked again. A re-key without its key tells them the same.
        /// </summary>
        [Theory]
        [InlineData(1, "", false, new[] { 1 })]       // neither later start arrived
        [InlineData(2, "", false, new[] { 1, 2 })]
        [InlineData(3, "", false, new[] { 1, 2, 3 })]
        [InlineData(0, "", false, new[] { 1, 2, 3 })] // it keeps none any more
        [InlineData(2, "", true, new[] { 1, 2 })]
        [InlineData(1, "older", false, new[] { 1 })]
        [InlineData(2, "older", false, new[] { 1 })]
        [InlineData(1, "lost", false, new[] { 1, 1 })]
        [InlineData(3, "busy", false, new[] { 1, 1, 2, 3 })]
        [InlineData(3, "silent", false, new[] { 1 })]
        public async Task AValidatorIsToldOfTheNextStart_OnlyOnceItSaysThatItFreedNoPlace(int placeIsOf, string how, bool rekeyWithoutAKey, int[] toldOf)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            var (owner, uid) = (Signers[3], FrostDkgAttestation.NewContractUid(Signers[3].Address));
            var signed = Attempts(owner, uid, 5);
            var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.0.{i + 1}", IsActive = true }).ToList();
            var (it, attempts) = (validators[0], 0);
            var way = new FreesAPlace { Of = placeIsOf == 0 ? null : signed[placeIsOf].SessionId, How = how };
            var (prior, priorLibrary, priorAgain) = (FrostMPCService.SigningHttpForTests, Globals.FrostFFIAvailable, FrostMPCService.AskedAgainAfter);
            try
            {
                Globals.FrostFFIAvailable = true;
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                FrostMPCService.SigningHttpForTests = new HttpClient(way) { Timeout = TimeSpan.FromSeconds(how == "silent" ? 1 : 30) };
                FrostMPCService.AskedAgainAfter = TimeSpan.FromMilliseconds(50);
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
                await Task.Delay(how == "silent" ? 2000 : 500);
                Assert.Equal(toldOf.Select(i => signed[i].SessionId), way.Told.Select(t => t.SessionId));
                Assert.All(way.Told, t => Assert.True(t.Finished));
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, Globals.FrostFFIAvailable, FrostMPCService.AttemptRunnerForTests, FrostMPCService.AskedAgainAfter) = (prior, priorLibrary, null, priorAgain);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        /// <summary>The validators of <see cref="AValidatorIsToldOfTheNextStart_OnlyOnceItSaysThatItFreedNoPlace"/>: one of them has a place kept for one start.</summary>
        private sealed class FreesAPlace : HttpMessageHandler
        {
            public string? Of;
            /// <summary>"older": it does not say whether it freed one. "lost", "busy": its first answer is lost, or says that it is busy. "silent": it answers nothing.</summary>
            public string How = "";
            public readonly System.Collections.Concurrent.ConcurrentQueue<FrostDKGAbortRequest> Told = new();
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var told = JsonConvert.DeserializeObject<FrostDKGAbortRequest>(await request.Content!.ReadAsStringAsync(cancel))!;
                Told.Enqueue(told);
                if (How == "silent") await Task.Delay(Timeout.Infinite, cancel);
                if (How == "busy" && Told.Count == 1) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") };
                var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                if (How != "older") answer.Headers.Add(KeptDkgPlace.FreedHeader, told.SessionId == Of ? "1" : "0");
                if (told.SessionId == Of) Of = null;
                if (How == "lost" && Told.Count == 1) throw new HttpRequestException("reset");
                return answer;
            }
        }

        /// <summary>
        /// Two creations of one owner with a paid place each, at this validator's own routes. The first one's second start takes the place that was the second's, and its
        /// answer is lost. Once the first has its key one place is free and one stays, for the second's next start, also where the validator does not say that it freed
        /// one (as an earlier version), or that answer is lost. So it is where the validator was too busy to look at the first message: it freed none by that, and the
        /// place that this one names is there for the second creation.
        /// </summary>
        [Theory]
        [InlineData("")]
        [InlineData("older")]
        [InlineData("lost")]
        [InlineData("busy")]
        public async Task ACreationThatIsOver_LeavesThePlaceOfItsOwnersOtherOne(string how)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, uid, other) = (Signers[3], FrostDkgAttestation.NewContractUid(Signers[3].Address), NextStart(false, Signers[3]).Start);
            using var room = new FewPlaces(owner.Address) { Paid = 2 * FrostSessionStorage.DkgPriorityFeePerPlace };
            var signed = Attempts(owner, uid, 3);
            var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.0.{i + 1}", IsActive = true }).ToList();
            var me = validators.Single(v => v.ValidatorAddress == Globals.ValidatorAddress);
            using var way = new ToThisValidator(server.CreateHandler()) { Address = me.IPAddress, LosesTheAnswerTo = signed[1].SessionId, How = how };
            var (prior, priorLibrary, priorAgain, attempts) = (FrostMPCService.SigningHttpForTests, Globals.FrostFFIAvailable, FrostMPCService.AskedAgainAfter, 0);
            try
            {
                Globals.FrostFFIAvailable = true;
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                FrostMPCService.AskedAgainAfter = TimeSpan.FromMilliseconds(50);
                FrostMPCService.SigningHttpForTests = new HttpClient(way) { Timeout = TimeSpan.FromSeconds(10) };
                await Taken(server, other);
                foreach (var place in KeptPlaces()) place.TakenAt -= 5;
                FrostMPCService.AttemptRunnerForTests = async (contract, session, participants, auth, _) =>
                {
                    var attempt = new FrostMPCService.DkgAttempt { Error = "failed", Outdated = true };
                    if (++attempts == 3)
                    {
                        attempt.Result = new FrostDKGResult { ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList(), TaprootAddress = "bc1p" };
                        return attempt;
                    }
                    await FrostMPCService.BroadcastDKGStart(session, contract, owner.Address, validators, 51, auth, new Dictionary<string, string>(), attempt: attempt, onlyTo: me);
                    await FrostMPCService.AbortDkgAttempt(session, owner.Address, new[] { me }, auth);
                    if (attempts == 1) Assert.True(FrostSessionStorage.AbortDkg(FrostSessionStorage.DKGSessions[other.SessionId])); // the other one's attempt fails too
                    return attempt;
                };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, validators, 51, preSignedAuths: signed);
                Assert.True(run.Result != null, run.Error);
                Assert.True(SpinWait.SpinUntil(() => way.Finished.Count > (how == "busy" ? 3 : how == "lost" ? 1 : 0), TimeSpan.FromSeconds(10)));
                await Task.Delay(500);
                Assert.Single(KeptPlaces());
                Assert.Equal(how == "busy" ? new[] { signed[0].SessionId, signed[1].SessionId } : new[] { signed[0].SessionId }, way.Finished.Distinct());
                OthersTakeEveryFreePlace();
                room.Paid = 0M;                                                                   // the fees count no more
                await Taken(server, NextStart(false, owner).Start);
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, Globals.FrostFFIAvailable, FrostMPCService.AttemptRunnerForTests, FrostMPCService.AskedAgainAfter) = (prior, priorLibrary, null, priorAgain);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        /// <summary>The way to this validator's own routes; the other validators answer yes to everything.</summary>
        private sealed class ToThisValidator : HttpMessageHandler
        {
            private readonly HttpMessageInvoker _here;
            public ToThisValidator(HttpMessageHandler here) => _here = new(here);
            public string Address = "", LosesTheAnswerTo = "", How = "";
            /// <summary>The starts it was told of as those of a creation that is over.</summary>
            public readonly System.Collections.Concurrent.ConcurrentQueue<string> Finished = new();
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                if (request.RequestUri!.Host != Address) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                var (path, body) = (request.RequestUri.AbsolutePath, await request.Content!.ReadAsStringAsync(cancel));
                if (How == "busy" && Finished.Count < 3 && path.EndsWith("/abort", StringComparison.Ordinal) && JsonConvert.DeserializeObject<FrostDKGAbortRequest>(body)! is { Finished: true } refused)
                {
                    Finished.Enqueue(refused.SessionId);
                    var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
                    busy.Headers.Add(KeptDkgPlace.FreedHeader, "0");                                      // as the route answers when its checks are used up
                    return busy;
                }
                var answer = await _here.SendAsync(new HttpRequestMessage(HttpMethod.Post, "http://localhost" + path) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") }, cancel);
                if (path.EndsWith("/start", StringComparison.Ordinal))
                    return body.Contains(LosesTheAnswerTo, StringComparison.Ordinal) ? throw new TaskCanceledException("lost on the way") : answer;
                var end = JsonConvert.DeserializeObject<FrostDKGAbortRequest>(body)!;
                if (!end.Finished) return answer;
                Finished.Enqueue(end.SessionId);
                if (How == "older") answer.Headers.Remove(KeptDkgPlace.FreedHeader);
                return How == "lost" && Finished.Count == 1 ? throw new HttpRequestException("reset") : answer;
            }
            protected override void Dispose(bool disposing) { if (disposing) _here.Dispose(); base.Dispose(disposing); }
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
            async Task<(HttpStatusCode Status, bool? Freed)> Tell(FrostDKGStartRequest of, bool finished)
            {
                using var client = server.CreateClient();
                using var answer = await client.PostAsync("/frost/dkg/abort", new StringContent(Told(of, m => SignedBy(owner, m), finished), System.Text.Encoding.UTF8, "application/json"));
                return (answer.StatusCode, answer.Headers.TryGetValues(KeptDkgPlace.FreedHeader, out var said) ? said.Single() == "1" : null);
            }
            var (second, first, firstAgain, secondAgain) = (NextStart(false, owner).Start, NextStart(false, owner).Start, NextStart(false, owner).Start, NextStart(false, owner).Start);
            await Taken(server, second);
            foreach (var place in KeptPlaces()) place.TakenAt -= 5;
            await Taken(server, first);
            Assert.Equal((HttpStatusCode.OK, null), await Tell(second, finished: false));       // given up: their places are kept
            Assert.Equal((HttpStatusCode.OK, null), await Tell(first, finished: false));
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
