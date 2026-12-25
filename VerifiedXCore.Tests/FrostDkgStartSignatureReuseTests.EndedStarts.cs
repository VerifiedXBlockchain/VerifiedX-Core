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
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A key ceremony's start that its leader, or its coordinator, has ended is not taken afterwards, whichever way it was refused or lost
    /// first; the messages that end one cost a validator a check once; and the ids of the starts taken have a limit for all leaders together.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private static string EndOf(FrostDKGStartRequest start, Func<string, string> sign, int secondsAgo, bool finished = false, bool withTheOwnersWord = false)
        {
            var t = TimeUtil.GetTime() - secondsAgo;
            return JsonConvert.SerializeObject(new FrostDKGAbortRequest
            {
                SessionId = start.SessionId, LeaderAddress = start.LeaderAddress, Timestamp = t, Finished = finished,
                LeaderSignature = sign(FrostDKGAbortRequest.Message(start.SessionId, start.LeaderAddress, t, finished ? Globals.ValidatorAddress : null)),
                OwnerSignature = withTheOwnersWord ? start.LeaderSignature : null, OwnerTimestamp = withTheOwnersWord ? start.OwnerTimestamp ?? start.Timestamp : null,
            });
        }

        /// <summary>A web wallet's start under an id that names its coordinator, as the wallets that sign from the height make it.</summary>
        private (FrostDKGStartRequest Start, FrostCoordinatorKey Coordinator) StartOfANamedCoordinator(V owner)
        {
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var coordinator = FrostCoordinatorKeys.NewFor(uid)!;
            return (DelegatedStart(uid, owner, coordinator, sessionId: FrostDkgLeaderAuth.NewSessionId(owner.Address, coordinator.Address)), coordinator);
        }

        /// <summary>
        /// A start this validator knows nothing of is ended: its request was lost, or refused before anything was looked at. A copy of it that comes
        /// later is not taken, nor one that was on its way meanwhile; the leader's next start is. By the leader itself, or by the coordinator its id
        /// names, which shows that the owner signed for that id.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AStartEndedBeforeItWasKnownHere_IsNotTakenLater(bool webWallet)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            (FrostDKGStartRequest Start, Func<string, string> Sign) Next()
            {
                if (!webWallet) return NextStart(false, owner);
                var (its, coordinator) = StartOfANamedCoordinator(owner);
                return (its, coordinator.Sign);
            }
            var (start, sign) = Next();
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(start, sign, 0, withTheOwnersWord: webWallet))).Status);
            var (status, body) = await TryStart(server, ForwardedFrom, start);
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, body);

            (start, sign) = Next();
            steps.Hold("past-open-check", 1);
            var onItsWay = Task.Run(() => TryStart(server, ForwardedFrom, start));
            await steps.Reached("past-open-check", 1);
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(start, sign, 0, withTheOwnersWord: webWallet))).Status);
            steps.Release("past-open-check", 1);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await onItsWay).Status);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
            await Taken(server, Next().Start);
        }

        /// <summary>
        /// Nobody but the leader, or the coordinator its id names with the owner's word for it, ends a start that is not known here; nor does
        /// a leader without an account that may lead one. Nothing is kept for any of them.
        /// </summary>
        [Fact]
        public async Task AStartNotKnownHere_IsEndedByNobodyElse()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, poor) = (Signers[3], NewKey());
            using var room = new FewPlaces(owner.Address);
            var (start, coordinator) = StartOfANamedCoordinator(owner);
            var another = FrostCoordinatorKeys.NewFor(FrostDkgAttestation.NewContractUid(owner.Address))!;
            string With(string end, Action<FrostDKGAbortRequest> change)
            {
                var request = JsonConvert.DeserializeObject<FrostDKGAbortRequest>(end)!;
                change(request);
                return JsonConvert.SerializeObject(request);
            }
            async Task Refused(HttpStatusCode status, string end)
            {
                Assert.Equal(status, (await Abort(server, end)).Status);
                Assert.Equal(0, FrostSessionStorage.DkgStartsAskedForFeeCount);
                checks.Now += 61_000;
            }
            await Refused(HttpStatusCode.NotFound, EndOf(start, m => SignedBy(Holder, m), 0));                                   // neither of them
            await Refused(HttpStatusCode.NotFound, EndOf(start, another.Sign, 0, withTheOwnersWord: true));                      // a coordinator the id does not name
            await Refused(HttpStatusCode.NotFound, EndOf(start, coordinator.Sign, 0));                                           // anybody can make an id that names its own key
            await Refused(HttpStatusCode.Forbidden, With(EndOf(start, coordinator.Sign, 0, withTheOwnersWord: true), r => r.OwnerSignature = SignedBy(Holder, "x")));
            await Refused(HttpStatusCode.Forbidden, With(EndOf(start, coordinator.Sign, 0, withTheOwnersWord: true), r => r.Timestamp--));
            await Refused(HttpStatusCode.Forbidden, With(EndOf(start, m => SignedBy(owner, m), 0), r => r.Timestamp--));
            await Refused(HttpStatusCode.NotFound, EndOf(start, m => SignedBy(owner, m), FrostSessionStorage.DKG_START_MAX_AGE_SECONDS + 60));
            var (others, _) = StartOfANamedCoordinator(Holder);
            others.LeaderAddress = owner.Address;
            await Refused(HttpStatusCode.NotFound, EndOf(others, m => SignedBy(owner, m), 0));                                    // another leader's id
            var unfunded = NetworkStart(FrostDkgAttestation.NewContractUid(poor.Address), poor);
            await Refused(HttpStatusCode.NotFound, EndOf(unfunded, m => SignedBy(poor, m), 0));
            await Taken(server, start);
        }

        /// <summary>
        /// A validator's room for a leader's refused starts is not used up by ends of starts it never knew, which a participant of other attempts can
        /// pass on; and a leader has as many of them checked in a minute as one session's messages, and no more.
        /// </summary>
        [Fact]
        public async Task EndsOfUnknownStarts_PushNoRefusedStartOut_AndAreCheckedSoOftenAMinute()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var (refused, _) = NextStart(false, owner);
            await RefusedForTheFee(server, refused);
            var (sent, limit) = (0, FrostSignatureChecks.ChecksPerSessionSignerAMinute);
            Task<(HttpStatusCode Status, string Body)> EndAnother() => SendFrom(server, ForwardedFrom, "POST", "/frost/dkg/abort", body: EndOf(NextStart(false, owner).Start, m => SignedBy(owner, m), sent++ % 60));
            var (answers, made) = await CountingChecks(async () =>
            {
                var all = new List<HttpStatusCode>();
                for (var i = 0; i < limit + 30; i++) all.Add((await EndAnother()).Status);
                return all;
            });
            Assert.Equal((limit, 30), (answers.Count(a => a == HttpStatusCode.OK), answers.Count(a => a == HttpStatusCode.TooManyRequests)));
            Assert.Equal(limit, made);
            Assert.Equal(FrostSessionStorage.MaxDkgStartsAskedForFeePerLeader, FrostSessionStorage.DkgStartsAskedForFeeCount);
            Assert.Single(FrostSessionStorage.SignersOfDkgStartAskedForFee(refused.SessionId, owner.Address));
            checks.Now += 61_000;
            Assert.Equal(HttpStatusCode.OK, (await EndAnother()).Status);
        }

        /// <summary>
        /// Two coordinators of one owner each have a start refused under one plain id. Each gives its own up, and only its own: the one that
        /// goes on with the creation is not kept from it by the other's, and has its next start in for the one fee.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task TwoCoordinatorsStartsRefusedUnderOneId_AreEachGivenUpByItsOwn(bool formerFirst, bool formerGivesUp)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var (start, coordinator) = PlainIdStart(owner);
            var (its, former) = AFormersStart(start, owner);
            if (formerFirst) await RefusedForTheFee(server, its);
            await RefusedForTheFee(server, start);
            if (!formerFirst) await RefusedForTheFee(server, its);
            Assert.Equal(new[] { coordinator.Address, former.Address }.OrderBy(a => a), FrostSessionStorage.SignersOfDkgStartAskedForFee(start.SessionId, owner.Address).OrderBy(a => a));

            if (formerGivesUp)
            {
                Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(its, former.Sign, 0))).Status);
                Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, ForwardedFrom, its)).Body);
                room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
                await Taken(server, start); // asked again by its own coordinator, it is taken all the same
                return;
            }
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(start, coordinator.Sign, 0))).Status);
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            var (status, body) = await TryStart(server, ForwardedFrom, start);
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, body);
            await Taken(server, PlainIdStart(owner).Start);
        }

        /// <summary>The leader's own word ends every start under the id, whoever signed it, and none is taken under it after that.</summary>
        [Fact]
        public async Task TheLeadersWord_EndsEveryStartUnderTheId()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var (start, _) = PlainIdStart(owner);
            var (its, _) = AFormersStart(start, owner);
            await RefusedForTheFee(server, its);
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(its, m => SignedBy(owner, m), 0))).Status);
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            foreach (var each in new[] { its, start })
                Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, StartedFrom, each)).Body);
        }

        /// <summary>
        /// Whoever has a refused start signs one message after another to give it up. The first does; the others have nothing left to do, and are
        /// answered without a check. Counted, not timed. Another key's message is still checked, and charged to its sender.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]  // the owner's word for its coordinator's start
        public async Task MessagesThatGiveUpAStartGivenUpBefore_AreNotChecked(bool webWallet, bool ownersWord)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var (start, sign) = NextStart(webWallet, owner);
            if (ownersWord) sign = m => SignedBy(owner, m);
            await RefusedForTheFee(server, start);
            async Task<int> ChecksOf(int messages, int from) => (await CountingChecks(async () =>
            {
                for (var i = 0; i < messages; i++)
                    Assert.Equal(HttpStatusCode.OK, (await SendFrom(server, ForwardedFrom, "POST", "/frost/dkg/abort", body: EndOf(start, sign, from + i, finished: i % 2 == 1))).Status);
                return true;
            })).Checks;
            Assert.InRange(await ChecksOf(1, 0), 1, 2);
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, ForwardedFrom, start)).Body);
            Assert.Equal(0, await ChecksOf(300, 1));

            var (status, charged) = await CountingChecks(async () => (await SendFrom(server, ForwardedFrom, "POST", "/frost/dkg/abort", body: EndOf(start, m => SignedBy(Holder, m), 0))).Status);
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.InRange(charged, 1, 2);
            Assert.Equal(1, FrostSignatureChecks.FailedForTests("net:" + RemoteIp.Group(IPAddress.Parse(ForwardedFrom))));
        }
    }
}
