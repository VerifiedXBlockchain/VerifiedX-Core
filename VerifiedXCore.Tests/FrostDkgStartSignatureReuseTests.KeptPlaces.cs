using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A creation pays the priority fee once, and it counts for fifty blocks. A validator that fails at the last step costs the creation an
    /// attempt of five minutes, so two of them outlasted the fee, and every full validator refused the creation's next start for want of it:
    /// a creation that had paid ended with 16 of 162 failing slowly, all of which the participation floor can spare. A place taken while the
    /// fee counts is kept for the same leader's next start now. The fee counts no longer for that: a leader that pays takes the place.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private const int SlowAttemptSeconds = 302, FeeCountsSeconds = FrostSessionStorage.DkgTicketBlocks * 12;

        private static IEnumerable<KeptDkgPlace> KeptPlaces() => FrostSessionStorage.DkgPlaceHolders().OfType<KeptDkgPlace>();

        private static int PlacesTaken() => FrostSessionStorage.DkgPlaceHolders().Count(s => FrostSessionStorage.DkgIsUnderWay(s, TimeUtil.GetTime()) && string.IsNullOrEmpty(s.RekeyOf));

        /// <summary>Others, who pay nothing, start in every place that is free.</summary>
        private void OthersTakeEveryFreePlace()
        {
            for (var i = 0; PlacesTaken() < FrostSessionStorage.DkgPlaces(rekey: false); i++) UnderWayFrom($"203.0.{i % 200}.5");
        }

        /// <summary>Time goes by for everything that waits here, and others start in the places that come free by it.</summary>
        private void TimePasses(int seconds)
        {
            foreach (var s in FrostSessionStorage.DKGSessions.Values)
            {
                s.StartTimestamp -= seconds;
                s.LastProgressTimestamp -= seconds;
            }
            foreach (var place in KeptPlaces()) place.TakenAt -= seconds;
            OthersTakeEveryFreePlace();
        }

        private async Task Taken(TestServer server, FrostDKGStartRequest start)
        {
            var (status, body) = await TryStart(server, StartedFrom, start);
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.True(PlacesTaken() <= FrostSessionStorage.DkgPlaces(rekey: false), $"{PlacesTaken()} places are taken");
        }

        private async Task RefusedForTheFee(TestServer server, FrostDKGStartRequest start)
        {
            var (status, body) = await TryStart(server, StartedFrom, start);
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.Contains(DkgPriorityFee.Marker, body);
        }

        /// <summary>
        /// The coordinator's own loop, and this validator's own start route in the place of every validator that does not fail: all are full,
        /// the fee is paid once, and as many validators as the floor can spare fail at the last step, one attempt after another.
        /// </summary>
        [Theory]
        [InlineData(40, true)]
        [InlineData(162, true)]
        [InlineData(162, false)] // the owner's own node, not a web wallet's coordinator
        [InlineData(512, true)]
        public async Task ACreationThatPaid_CompletesWithAsManySlowFailingValidatorsAsTheFloorCanSpare(int n, bool webWallet)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            FrostSessionStorage.CeremonyValidatorsForTests = () => n;
            OthersTakeEveryFreePlace();
            var needed = FrostDkgAttestation.RequiredParticipants(n, FrostDkgAttestation.PublicParticipationShare);
            var all = Enumerable.Range(0, n).Select(i => new VBTCValidator { ValidatorAddress = $"xK{i:D3}", IPAddress = "127.0.0.1" }).ToList();
            var failing = all.Skip(needed).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            var (now, paidAt, paid) = (0, 0, 0);
            void Passes(int seconds)
            {
                now += seconds;
                TimePasses(seconds);
                if (paid > 0 && now - paidAt >= FeeCountsSeconds) room.Paid = 0M;
            }

            FrostMPCService.AttemptRunnerForTests = async (_, _, participants, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                checks.Now += 60_000;
                var (start, sign) = NextStart(webWallet, owner);
                var (status, body) = await TryStart(server, StartedFrom, start);
                Assert.True(PlacesTaken() <= FrostSessionStorage.DkgPlaces(rekey: false));
                if (status != HttpStatusCode.OK)
                {
                    Assert.Contains(DkgPriorityFee.Marker, body);
                    foreach (var a in here.Where(a => !failing.Contains(a)))
                    {
                        attempt.Failed[a] = FrostMPCService.PriorityFeeNeededFailure;
                        attempt.Busy.Add(a);
                    }
                }
                else if (here.FirstOrDefault(failing.Contains) is { } slow) attempt.Failed[slow] = "did not finish the key ceremony";
                else
                {
                    attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q", ParticipantAddresses = here };
                    return attempt;
                }
                await Abort(server, AbortOf(start, sign));
                OthersTakeEveryFreePlace();                                         // whatever the abort left free
                Passes(status == HttpStatusCode.OK ? SlowAttemptSeconds : 5);
                return attempt;
            };
            FrostMPCService.FrostDkgRun run;
            var priorLibrary = Globals.FrostFFIAvailable;
            try
            {
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                Globals.FrostFFIAvailable = true;
                run = await FrostMPCService.CoordinateDKGCeremony("c", owner.Address, all, 51, participantShortfall: k => k >= needed ? null : $"Only {k} of the {needed} needed",
                    payPriorityFee: () =>
                    {
                        (paid, paidAt, room.Paid) = (paid + 1, now, FrostSessionStorage.DkgPriorityFeePerPlace);
                        return Task.FromResult(true);
                    });
            }
            finally
            {
                FrostMPCService.AttemptRunnerForTests = null;
                Globals.FrostFFIAvailable = priorLibrary;
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }

            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((needed, 1, n - needed), (run.Result!.ParticipantAddresses.Count, paid, run.Excluded.Count));
            Assert.True(now - paidAt >= FeeCountsSeconds, "the fee counted to the end");
        }

        public enum Ended { GivenUp, FinishedHere, WentNoFurther }

        /// <summary>However the start that had the place ended here, the leader's next start has it once the fee counts no more; and the one after that.</summary>
        [Theory]
        [InlineData(true, Ended.GivenUp)]
        [InlineData(false, Ended.GivenUp)]
        [InlineData(true, Ended.FinishedHere)]
        [InlineData(true, Ended.WentNoFurther)]
        public async Task APlaceTakenWithAPaidFee_IsTheSameLeadersNextStarts(bool webWallet, Ended ended)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, other) = (Signers[3], FundedKey());
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(webWallet, owner);
            await Taken(server, start);
            room.Paid = 0M;                                                         // it counts no more
            for (var again = 0; again < 3; again++)
            {
                if (ended == Ended.GivenUp) Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
                if (ended == Ended.FinishedHere) FrostSessionStorage.DKGSessions[start.SessionId].IsCompleted = true;
                TimePasses(SlowAttemptSeconds);                                     // past the time a ceremony without progress has its place
                Assert.Single(KeptPlaces());
                checks.Now += 60_000;
                await RefusedForTheFee(server, NextStart(webWallet, other).Start);  // it is nobody else's
                (start, sign) = NextStart(webWallet, owner);
                await Taken(server, start);
            }
            // Its own: a second ceremony beside the one that has it has none.
            await RefusedForTheFee(server, NextStart(webWallet, owner).Start);
        }

        /// <summary>One fee keeps one place: a leader that ran two ceremonies while it counted, there being room, has a place for one of them later.</summary>
        [Fact]
        public async Task OneFee_KeepsOnePlace()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var starts = new[] { NextStart(true, owner), NextStart(true, owner) };
            foreach (var (start, _) in starts) await Taken(server, start);
            foreach (var (start, sign) in starts) Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
            Assert.Single(KeptPlaces());
            // Nor do more starts with the same fee, one after another.
            for (var i = 0; i < 3; i++)
            {
                var (start, sign) = NextStart(true, owner);
                await Taken(server, start);
                await Abort(server, AbortOf(start, sign));
                Assert.Single(KeptPlaces());
            }
            room.Paid = 0M;
            OthersTakeEveryFreePlace();
            await Taken(server, NextStart(true, owner).Start);
            await RefusedForTheFee(server, NextStart(true, owner).Start);
        }

        /// <summary>It is kept for the time a failing attempt may take, and for as many starts as a ceremony has attempts; a fee paid again keeps it anew.</summary>
        [Fact]
        public async Task AKeptPlace_ComesFreeAfterItsTime_AndAfterItsStarts()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            async Task HasAPlaceKept()
            {
                room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
                var (start, sign) = NextStart(true, owner);
                await Taken(server, start);
                await Abort(server, AbortOf(start, sign));
                OthersTakeEveryFreePlace();
                room.Paid = 0M;
                checks.Now += 60_000;
            }
            await HasAPlaceKept();
            TimePasses(FrostSessionStorage.DKG_PLACE_KEPT_SECONDS - 5);
            var (inTime, signInTime) = NextStart(true, owner);
            await Taken(server, inTime);
            await Abort(server, AbortOf(inTime, signInTime));

            await HasAPlaceKept();
            TimePasses(FrostSessionStorage.DKG_PLACE_KEPT_SECONDS + 1);
            await RefusedForTheFee(server, NextStart(true, owner).Start);

            await HasAPlaceKept();
            Assert.Single(KeptPlaces()).Starts = FrostMPCService.MaxDkgAttempts - 1;
            var (last, signLast) = NextStart(true, owner);
            await Taken(server, last);
            await Abort(server, AbortOf(last, signLast));
            OthersTakeEveryFreePlace();
            await RefusedForTheFee(server, NextStart(true, owner).Start);
        }

        /// <summary>
        /// The fee counts no longer than before: a leader whose fee counts now takes a place kept for one whose does not, and nothing is kept
        /// for that one then. Those that nothing was paid for go first, whatever their leaders hold.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ALeaderWhoseFeeCountsNow_TakesAKeptPlace_AfterThoseNothingWasPaidFor(bool whileItRuns)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, payer, next) = (FundedKey(100M), FundedKey(5_000M), FundedKey(5_000M));
            var paid = new Dictionary<string, decimal> { [owner.Address] = FrostSessionStorage.DkgPriorityFeePerPlace };
            using var room = new FewPlaces(owner.Address);
            FrostSessionStorage.TicketFeesForTests = a => paid.TryGetValue(a, out var fee) ? fee : 0M;
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            paid.Clear();
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
            OthersTakeEveryFreePlace();
            foreach (var s in FrostSessionStorage.DKGSessions.Values.Where(s => s.SessionId != start.SessionId)) s.LeaderAddress = FundedKey(1_000_000M).Address;

            // Others that paid nothing have the other places: one of theirs goes, not the owner's, whether it waits or runs.
            paid[payer.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, payer).Start);
            Assert.Equal(2, KeptPlaces().Count());
            (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            paid[next.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, next).Start);
            Assert.False(FrostSessionStorage.DKGSessions[start.SessionId].IsAborted);
            if (!whileItRuns) Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);

            // None of those left (all others have their shares by now): the owner's goes to the one that pays.
            foreach (var s in FrostSessionStorage.DKGSessions.Values.Where(s => s.SessionId != start.SessionId)) s.Stage = FrostSessionStorage.DkgStage.SharesIn;
            var last = FundedKey();
            paid[last.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, last).Start);
            await RefusedForTheFee(server, NextStart(true, owner).Start);
            Assert.DoesNotContain(KeptPlaces(), p => p.KeptFor == owner.Address && !p.IsAborted);
            Assert.True(PlacesTaken() <= FrostSessionStorage.DkgPlaces(rekey: false), $"{PlacesTaken()} places are taken");
        }

        /// <summary>
        /// Of two places whose fees count no more, the one paid for longest ago goes to the one that pays now, though its leader holds more:
        /// what a leader holds is not spent, and kept another's paid creation out of its place for free.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task OfTwoPlacesPaidForBefore_TheOlderOneGivesWay(bool olderRuns, bool newerRuns)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (rich, owner, payer) = (FundedKey(1_000_000M), FundedKey(100M), FundedKey());
            var paid = new Dictionary<string, decimal>();
            using var room = new FewPlaces(owner.Address);
            FrostSessionStorage.TicketFeesForTests = a => paid.TryGetValue(a, out var fee) ? fee : 0M;
            OthersTakeEveryFreePlace();
            foreach (var s in FrostSessionStorage.DKGSessions.Values) s.Stage = FrostSessionStorage.DkgStage.SharesIn;
            foreach (var s in FrostSessionStorage.DKGSessions.Values.Take(2)) FrostSessionStorage.DKGSessions.TryRemove(s.SessionId, out _);
            foreach (var leader in new[] { rich, owner })
            {
                paid[leader.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
                var (start, sign) = NextStart(true, leader);
                await Taken(server, start);
                paid.Clear();
                if (!(leader == rich ? olderRuns : newerRuns)) await Abort(server, AbortOf(start, sign));
                foreach (var place in KeptPlaces()) (place.TakenAt, place.PaidAt) = (place.TakenAt - 60, place.PaidAt - 60);
            }

            paid[payer.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, payer).Start);
            Assert.Equal(new[] { owner.Address, payer.Address }.OrderBy(a => a), KeptPlaces().Where(p => !p.IsAborted).Select(p => p.KeptFor).OrderBy(a => a));
        }

        /// <summary>
        /// Among leaders whose fees count now, all as much for each place, the one that holds least gives way to one that holds more, as before:
        /// which of them paid first says nothing there.
        /// </summary>
        [Fact]
        public async Task AmongThoseWhoseFeesCountNow_TheOneThatHoldsLeastGivesWay()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (rich, poor, between) = (FundedKey(1_000_000M), FundedKey(100M), FundedKey(5_000M));
            using var room = new FewPlaces(rich.Address);
            FrostSessionStorage.TicketFeesForTests = _ => FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, rich).Start);
            foreach (var place in KeptPlaces()) place.PaidAt -= 60;
            await Taken(server, NextStart(true, poor).Start);
            OthersTakeEveryFreePlace();
            foreach (var s in FrostSessionStorage.DKGSessions.Values.Where(s => s.LeaderAddress != rich.Address && s.LeaderAddress != poor.Address)) s.Stage = FrostSessionStorage.DkgStage.SharesIn;
            await Taken(server, NextStart(true, between).Start);
            Assert.Equal(new[] { rich.Address, between.Address }.OrderBy(a => a), KeptPlaces().Where(p => !p.IsAborted).Select(p => p.KeptFor).OrderBy(a => a));
        }

        /// <summary>A place is kept for a creation its leader signed in full: nobody else can start in it, nor is it a re-key's.</summary>
        [Fact]
        public async Task AKeptPlace_IsForItsLeadersOwnCreation()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            var now = TimeUtil.GetTime();
            Assert.Null(FrostSessionStorage.KeptPlaceFor(owner.Address, true, null, now)); // its start has it
            await Abort(server, AbortOf(start, sign));
            Assert.NotNull(FrostSessionStorage.KeptPlaceFor(owner.Address, true, null, now));
            Assert.Null(FrostSessionStorage.KeptPlaceFor(owner.Address, false, null, now));
            Assert.Null(FrostSessionStorage.KeptPlaceFor(owner.Address, true, "vault", now));
            Assert.Null(FrostSessionStorage.KeptPlaceFor(Holder.Address, true, null, now));
            Assert.Null(FrostSessionStorage.KeptPlaceFor(null, true, null, now));
            Assert.All(KeptPlaces(), p => Assert.True(p.LeaderAddress == null && p.SourceIp == null)); // it counts for no leader and no network
        }

        /// <summary>A start refused after it was given the kept place leaves the place as it was, for the one after it.</summary>
        [Fact]
        public async Task AStartThatIsRefusedAfterAll_LeavesThePlaceKept()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            await Abort(server, AbortOf(start, sign));
            room.Paid = 0M;
            var place = Assert.Single(KeptPlaces());
            var before = (place.TakenBy, place.TakenAt, place.Starts);

            // Its leader has as many ceremonies under way as one may by the time it is kept.
            var now = TimeUtil.GetTime();
            DKGSession Of(V leader) => new()
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = FrostDkgAttestation.NewContractUid(leader.Address), LeaderAddress = leader.Address, LeaderSigned = true,
                ParticipantAddresses = start.ParticipantAddresses, RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
            };
            var running = Enumerable.Range(0, FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER).Select(_ => Of(owner)).ToList();
            foreach (var s in running) FrostSessionStorage.DKGSessions[s.SessionId] = s;
            Assert.Equal(FrostSessionStorage.DkgKeep.LeaderPlacesFull, FrostSessionStorage.KeepDkgStart(Of(owner), _ => true, now, out _));
            Assert.Equal(before, (place.TakenBy, place.TakenAt, place.Starts));
            foreach (var s in running) FrostSessionStorage.DKGSessions.TryRemove(s.SessionId, out _);

            await Taken(server, NextStart(true, owner).Start);
        }

        /// <summary>A ceremony that went no step further for a while, and then does, goes on in the place kept since its own start, in a full room.</summary>
        [Fact]
        public async Task ACeremonyThatGoesOn_HasThePlaceKeptSinceItsOwnStart()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var (start, _) = NextStart(true, owner);
            await Taken(server, start);
            room.Paid = 0M;
            TimePasses(FrostSessionStorage.DKG_UNPROGRESSED_SECONDS + 5);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            Assert.False(FrostSessionStorage.DkgIsUnderWay(session, TimeUtil.GetTime()));
            Assert.Null(FrostSessionStorage.MakeRoomForDkgState(session, 0, TimeUtil.GetTime(), out var taken));
            Assert.True(PlacesTaken() <= FrostSessionStorage.DkgPlaces(rekey: false));
            taken!.Dispose();
        }

        /// <summary>Where nobody paid, nothing is kept: a place its ceremony leaves is anybody's, as before.</summary>
        [Fact]
        public async Task WithoutAFee_NoPlaceIsKept()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            await Abort(server, AbortOf(start, sign));
            Assert.Empty(KeptPlaces());
            OthersTakeEveryFreePlace();
            await RefusedForTheFee(server, NextStart(true, owner).Start);
        }

        private sealed class ToTheServer : HttpMessageHandler
        {
            private readonly HttpMessageInvoker _server;
            private readonly bool _older;
            public ToTheServer(TestServer server, bool older) => (_server, _older) = (new HttpMessageInvoker(server.CreateHandler()), older);
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var answer = await _server.SendAsync(request, cancel);
                if (_older) answer.Headers.Remove(KeptDkgPlace.Header);
                return answer;
            }
        }

        /// <summary>The coordinator's own start, sent to this validator's own route: the answer says that it keeps places, a repeated start's too.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheCoordinator_IsToldThatPlacesAreKept(bool older)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var uid = FrostDkgAttestation.NewContractUid(Signers[3].Address);
            var signed = new PreSignedLeaderAuth { Coordinator = FrostCoordinatorKeys.NewFor(uid) };
            var from = DelegatedStart(uid, Signers[3], signed.Coordinator!, sessionId: FrostDkgLeaderAuth.NewSessionId(Signers[3].Address));
            (signed.SessionId, signed.ContractUid, signed.StartTimestamp, signed.StartSignature, signed.DelegationSignature) = (from.SessionId, uid, from.Timestamp, from.LeaderSignature, from.DelegationSignature);
            var validators = Signers.Select(s => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = "45.33.0.7" }).ToList();
            var prior = FrostMPCService.SigningHttpForTests;
            try
            {
                FrostMPCService.SigningHttpForTests = new HttpClient(new ToTheServer(server, older));
                for (var sent = 0; sent < 2; sent++)
                {
                    var (failed, attempt) = (new Dictionary<string, string>(), new FrostMPCService.DkgAttempt());
                    await FrostMPCService.BroadcastDKGStart(from.SessionId, uid, Signers[3].Address, validators, 51, signed, failed, attempt: attempt);
                    _opened.Add(from.SessionId);
                    Assert.Empty(failed);
                    Assert.Equal(older ? 0 : validators.Count, attempt.KeepPlaces.Count);
                }
            }
            finally { FrostMPCService.SigningHttpForTests = prior; }
        }
    }
}
