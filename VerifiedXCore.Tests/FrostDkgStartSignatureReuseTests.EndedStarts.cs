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
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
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
            steps.Hold("past-open-check", 2); // the first is the start above
            var onItsWay = Task.Run(() => TryStart(server, ForwardedFrom, start));
            await steps.Reached("past-open-check", 2);
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(start, sign, 0, withTheOwnersWord: webWallet))).Status);
            steps.Release("past-open-check", 2);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await onItsWay).Status);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
            await Taken(server, Next().Start);
        }

        /// <summary>The same for a Reserve account that leads its own creation, and for its coordinator.</summary>
        [Fact]
        public async Task AReserveAccountsStart_EndedBeforeItWasKnownHere_IsNotTakenLater()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            V reserve;
            do
            {
                var key = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                reserve = new V(key, pub, ReserveAccount.GetHumanAddress(pub));
            }
            while (!reserve.Address.StartsWith("xRBX", StringComparison.Ordinal));
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve.Address, Balance = 2_000M, Nonce = 0 });
            using var room = new FewPlaces(reserve.Address);
            var (theirs, coordinator) = StartOfANamedCoordinator(reserve);
            var own = NetworkStart(FrostDkgAttestation.NewContractUid(reserve.Address), reserve);
            foreach (var (start, sign) in new (FrostDKGStartRequest, Func<string, string>)[] { (own, m => SignedBy(reserve, m)), (theirs, coordinator.Sign) })
            {
                Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(start, sign, 0, withTheOwnersWord: start == theirs))).Status);
                Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, ForwardedFrom, start)).Body);
            }
            await Taken(server, NetworkStart(FrostDkgAttestation.NewContractUid(reserve.Address), reserve));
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
            // More of them in the minutes after it, until there are more than its leader's room holds.
            for (var ended = limit; ended <= FrostSessionStorage.MaxDkgStartsAskedForFeePerLeader; ended++)
            {
                if (ended % limit == 0) checks.Now += 61_000;
                Assert.Equal(HttpStatusCode.OK, (await EndAnother()).Status);
            }
            Assert.Equal(FrostSessionStorage.MaxDkgStartsAskedForFeePerLeader, FrostSessionStorage.DkgStartsAskedForFeeCount);
            Assert.Single(FrostSessionStorage.SignersOfDkgStartAskedForFee(refused.SessionId, owner.Address));
        }

        /// <summary>
        /// Two coordinators of one owner use one plain id, and the one that goes on with the creation, or the former one, gives its refused start up. It is
        /// accepted from either, whichever start was refused first, and no start under that id is taken after it: a former coordinator's took the
        /// place that is paid for, and the owner had to pay again. The next start gets that place for the one fee.
        /// </summary>
        [Theory]
        [InlineData("the former's, then the coordinator's", false)]
        [InlineData("the coordinator's, then the former's", false)]
        [InlineData("the coordinator's", false)]
        [InlineData("the former's, then the coordinator's", true)]
        [InlineData("the coordinator's, then the former's", true)]
        public async Task TwoCoordinatorsStartsUnderOneId_AreEndedByEither_AndTheNextTakesThePaidPlace(string refused, bool formerGivesUp)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var (start, coordinator) = PlainIdStart(owner);
            var (its, former) = AFormersStart(start, owner);
            foreach (var who in refused.Split(", then ")) await RefusedForTheFee(server, who == "the former's" ? its : start);

            var (given, by) = formerGivesUp ? (its, former) : (start, coordinator);
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(given, by.Sign, 0))).Status);
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            foreach (var each in new[] { its, start })
            {
                var (status, body) = await TryStart(server, ForwardedFrom, each);
                Assert.Equal(HttpStatusCode.TooManyRequests, status);
                Assert.Contains(FrostSessionStorage.DkgStartUsedReason, body);
            }
            // The other's message is taken too, whichever came first.
            var (other, otherBy) = formerGivesUp ? (start, coordinator) : (its, former);
            if (refused.Contains(", then ")) Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(other, otherBy.Sign, 0))).Status);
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

        /// <summary>
        /// Whose key a signature carries is read as its check reads it, also of a key that begins with a zero byte and of a Reserve account's; and a text that carries
        /// no key, however long, names nobody.
        /// </summary>
        [Fact]
        public void TheSignerASignatureNames_IsTheOneItVerifiesFor()
        {
            V With(Func<string, bool> pubs, Func<string, string> address)
            {
                while (true)
                {
                    var key = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1");
                    var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                    if (pubs(pub)) return new V(key, pub, address(pub));
                }
            }
            foreach (var v in new[] { NewKey(), With(pub => pub.StartsWith("0400"), AccountData.GetHumanAddress), With(pub => ReserveAccount.GetHumanAddress(pub).StartsWith("xRBX"), ReserveAccount.GetHumanAddress) })
            {
                var signature = SignedBy(v, "a message");
                Assert.True(VerifiedXCore.Services.SignatureService.VerifySignature(v.Address, "a message", signature));
                Assert.Equal(v.Address, VerifiedXCore.Services.SignatureService.ClaimedSigner(signature, orOf: v.Address));
                Assert.NotEqual(v.Address, VerifiedXCore.Services.SignatureService.ClaimedSigner(SignedBy(NewKey(), "a message"), orOf: v.Address));
            }
            foreach (var none in new[] { null, "", ".", "a.", "a.0OIl", "a.abc", "a." + new string('z', 100_000), "a." + new string('1', 100_000) })
                Assert.Null(VerifiedXCore.Services.SignatureService.ClaimedSigner(none));
        }

        /// <summary>
        /// The starts taken are remembered up to a limit for all leaders together. At the limit the leader with the most of them has its older half
        /// forgotten, and nothing that it signed up to then is taken: neither it nor anybody else has a start taken twice, and every other
        /// leader's next start is taken, as is its own.
        /// </summary>
        [Fact]
        public async Task TheStartsTakenOfAllLeaders_HaveALimit_AndNoneIsTakenTwiceForIt()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (often, owner) = (FundedKey(), Signers[3]);
            using var room = new FewPlaces(owner.Address);
            var prior = FrostSessionStorage.MaxSeenDkgStarts;
            FrostSessionStorage.MaxSeenDkgStarts = 9;
            FrostSessionStorage.ForgetDkgStarts();
            try
            {
                FrostDKGStartRequest At(V leader, int secondsAgo)
                {
                    var start = UnsignedStart(FrostDkgLeaderAuth.NewSessionId(leader.Address), FrostDkgAttestation.NewContractUid(leader.Address), leader, timestamp: TimeUtil.GetTime() - secondsAgo);
                    start.Network = VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName;
                    start.BodySignature = SignedBy(leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                    return start;
                }
                async Task TakenAndEnded(FrostDKGStartRequest start, V leader)
                {
                    await Taken(server, start);
                    Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(start, m => SignedBy(leader, m), 0))).Status);
                    Assert.True(FrostSessionStorage.SeenDkgStartCount <= FrostSessionStorage.MaxSeenDkgStarts, $"{FrostSessionStorage.SeenDkgStartCount} are remembered");
                }
                async Task NoneIsTakenAgain(IEnumerable<FrostDKGStartRequest> starts)
                {
                    foreach (var start in starts) Assert.Equal(HttpStatusCode.TooManyRequests, (await TryStart(server, ForwardedFrom, start)).Status);
                }
                // One leader has all but one of them; a start may name a time ahead of this validator's clock.
                var (oftens, owners) = (new List<FrostDKGStartRequest>(), new List<FrostDKGStartRequest>());
                for (var i = 0; i < 8; i++)
                {
                    oftens.Add(At(often, i == 2 ? -20 : 60 - i));
                    await TakenAndEnded(oftens[^1], often);
                }
                owners.Add(At(owner, 0));
                await TakenAndEnded(owners[^1], owner);
                Assert.Equal(9, FrostSessionStorage.SeenDkgStartCount);
                owners.Add(At(owner, 0));
                await TakenAndEnded(owners[^1], owner);
                Assert.True(FrostSessionStorage.SeenDkgStartCount < 9);
                await NoneIsTakenAgain(oftens.Concat(owners));

                // On and on, each of them, its next signed later than its last: at the limit, and nothing twice.
                for (var i = 0; i < 12; i++)
                {
                    var (start, leader) = i % 3 == 0 ? (At(owner, -21 - i), owner) : (At(often, -21 - i), often);
                    (leader == owner ? owners : oftens).Add(start);
                    await TakenAndEnded(start, leader);
                }
                await NoneIsTakenAgain(oftens.Concat(owners));

                // One it signed before those forgotten, and never sent here, cannot be told from them: refused, and its next is taken.
                var (status, why) = await TryStart(server, ForwardedFrom, At(often, 60));
                Assert.Equal(HttpStatusCode.TooManyRequests, status);
                Assert.Contains(FrostSessionStorage.DkgStartsOfLeaderFullReason, why);
                await TakenAndEnded(At(often, -60), often);
            }
            finally
            {
                FrostSessionStorage.MaxSeenDkgStarts = prior;
                FrostSessionStorage.ForgetDkgStarts();
            }
        }

        /// <summary>
        /// As many leaders as the limit have one start each here, all ended: every other leader's start is taken all the same, and so is each of theirs, once.
        /// One party with many accounts would keep everybody out otherwise.
        /// </summary>
        [Fact]
        public async Task WhereEveryLeaderHasOneStart_TheNextLeadersIsTaken_AndNoneTwice()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var prior = FrostSessionStorage.MaxSeenDkgStarts;
            FrostSessionStorage.ForgetDkgStarts();
            FrostSessionStorage.MaxSeenDkgStarts = 5;
            try
            {
                var starts = new List<FrostDKGStartRequest>();
                async Task OneMore(V leader)
                {
                    starts.Add(NetworkStart(FrostDkgAttestation.NewContractUid(leader.Address), leader));
                    await Taken(server, starts[^1]);
                    Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(starts[^1], m => SignedBy(leader, m), 0))).Status);
                    Assert.InRange(FrostSessionStorage.SeenDkgStartCount, 1, 5);
                }
                for (var i = 0; i < 5; i++) await OneMore(FundedKey(1M));
                await OneMore(owner);
                for (var i = 0; i < 4; i++) await OneMore(FundedKey(1M));
                Assert.Equal(5, FrostSessionStorage.SeenDkgStartCount);
                foreach (var start in starts) Assert.Equal(HttpStatusCode.TooManyRequests, (await TryStart(server, ForwardedFrom, start)).Status);
            }
            finally
            {
                FrostSessionStorage.MaxSeenDkgStarts = prior;
                FrostSessionStorage.ForgetDkgStarts();
            }
        }

        /// <summary>
        /// A copy without the coordinator's signature opened the ceremony, and its record was forgotten at the limit. The coordinator's start, which names a later
        /// time, takes the copy's place and is ended: it is not taken again. Also where its leader has as many starts kept as it may by then.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AStartThatReplacedACopy_WhoseRecordWasForgotten_IsNotTakenTwice(bool itsLeaderHasAsManyAsItMay)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var (prior, priorOfOne) = (FrostSessionStorage.MaxSeenDkgStarts, FrostSessionStorage.MaxSeenDkgStartsPerLeader);
            FrostSessionStorage.ForgetDkgStarts();
            FrostSessionStorage.MaxSeenDkgStarts = 5;
            try
            {
                var (start, coordinator) = PlainIdStart(owner);
                var signedAt = start.Timestamp - 40;
                (start.OwnerTimestamp, start.LeaderSignature) = (signedAt, SignedBy(owner, $"{start.SessionId}.{owner.Address}.{signedAt}"));
                start.BodySignature = coordinator.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                await Taken(server, UnsignedStart(start.SessionId, FrostDkgAttestation.NewContractUid(owner.Address), owner, start.LeaderSignature, signedAt));
                Assert.True(FrostSessionStorage.NoteDkgStart("the-owners-next", TimeUtil.GetTime() + 60, owner.Address));
                for (var i = 0; i < 4; i++) Assert.True(FrostSessionStorage.NoteDkgStart("others" + i, TimeUtil.GetTime(), "xOther" + i));
                Assert.False(FrostSessionStorage.DkgStartWasSeen(start.SessionId));
                if (itsLeaderHasAsManyAsItMay) FrostSessionStorage.MaxSeenDkgStartsPerLeader = 1;

                await Taken(server, start);
                FrostSessionStorage.MaxSeenDkgStartsPerLeader = priorOfOne;
                Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(start, coordinator.Sign, 0))).Status);
                Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
                Assert.Equal(HttpStatusCode.TooManyRequests, (await TryStart(server, ForwardedFrom, start)).Status);
            }
            finally
            {
                (FrostSessionStorage.MaxSeenDkgStarts, FrostSessionStorage.MaxSeenDkgStartsPerLeader) = (prior, priorOfOne);
                FrostSessionStorage.ForgetDkgStarts();
            }
        }

        /// <summary>
        /// The coordinator's own loop, and this validator's routes in the place of one validator: it takes the start, and its answer is lost on the
        /// way; or it refuses the start for a reason that passes. The attempt fails, and the start is ended here all the same, without the next
        /// attempt waiting for it. So is every start of an attempt that fails unexpectedly.
        /// </summary>
        [Theory]
        [InlineData("its answer is lost")]
        [InlineData("it refuses it")]
        [InlineData("the attempt fails unexpectedly")]
        public async Task AnAttemptThatFails_IsEndedWhereverItsStartWasSent(string why)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var (key, first) = StartOfANamedCoordinator(owner) is var made ? (made.Coordinator, made.Start) : default;
            var signed = Enumerable.Range(0, 3).Select(i =>
            {
                var from = i == 0 ? first : DelegatedStart(FrostDkgAttestation.NewContractUid(owner.Address), owner, key, sessionId: FrostDkgLeaderAuth.NewSessionId(owner.Address, key.Address));
                return new PreSignedLeaderAuth { Coordinator = key, SessionId = from.SessionId, ContractUid = from.SmartContractUID, StartTimestamp = from.Timestamp, StartSignature = from.LeaderSignature, DelegationSignature = from.DelegationSignature };
            }).ToList();
            var (prior, priorLibrary) = (FrostMPCService.SigningHttpForTests, Globals.FrostFFIAvailable);
            var way = new OneAnswerIsLost(server, Signers.Single(s => s.Address == Globals.ValidatorAddress), why);
            try
            {
                Globals.FrostFFIAvailable = true;
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                FrostMPCService.SigningHttpForTests = new HttpClient(way) { Timeout = TimeSpan.FromSeconds(10) };
                var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = s.Address == Globals.ValidatorAddress ? "45.33.0.7" : $"45.33.1.{i + 1}", IsActive = true }).ToList();
                var run = await FrostMPCService.CoordinateDKGCeremony(signed[0].ContractUid!, owner.Address, validators, 51, preSignedAuths: signed, participantShortfall: k => k >= Signers.Count ? null : $"Only {k}",
                    progressCallback: (round, percent) => { if (why == "the attempt fails unexpectedly" && percent == 10) throw new InvalidOperationException("the wallet's page is gone"); });
                Assert.Null(run.Result);
                Assert.True(SpinWait.SpinUntil(() => way.Ends >= way.Starts, TimeSpan.FromSeconds(8)), $"{way.Starts} starts here, {way.Ends} ends");
                Assert.DoesNotContain(FrostSessionStorage.DKGSessions.Values, s => s.LeaderAddress == owner.Address);
                foreach (var start in way.Sent)
                    Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, ForwardedFrom, start)).Body);
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, Globals.FrostFFIAvailable) = (prior, priorLibrary);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        /// <summary>The network of <see cref="AnAttemptThatFails_IsEndedWhereverItsStartWasSent"/>: this validator is at 45.33.0.7, and the others take every start.</summary>
        private sealed class OneAnswerIsLost : HttpMessageHandler
        {
            private readonly HttpMessageInvoker _here;
            private readonly V _me;
            private readonly string _why;
            public readonly System.Collections.Concurrent.ConcurrentQueue<FrostDKGStartRequest> Sent = new();
            public int Starts, Ends;
            public OneAnswerIsLost(Microsoft.AspNetCore.TestHost.TestServer server, V me, string why) => (_here, _me, _why) = (new HttpMessageInvoker(server.CreateHandler()), me, why);
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var (here, step) = (request.RequestUri!.Host == "45.33.0.7", request.RequestUri.AbsolutePath.Split('/')[3]);
                HttpResponseMessage Says(HttpStatusCode status) => new(status) { Content = new StringContent(JsonConvert.SerializeObject(new { Success = status == HttpStatusCode.OK })) };
                if (!here || step is not ("start" or "abort")) return Says(HttpStatusCode.OK);
                if (step == "abort")
                {
                    var ended = await _here.SendAsync(request, cancel);
                    Interlocked.Increment(ref Ends);
                    return ended;
                }
                var start = JsonConvert.DeserializeObject<FrostDKGStartRequest>(await request.Content!.ReadAsStringAsync(cancel))!;
                if (Sent.All(s => s.SessionId != start.SessionId)) { Sent.Enqueue(start); Interlocked.Increment(ref Starts); }
                if (_why == "it refuses it") return Says(HttpStatusCode.Forbidden);
                var answer = await _here.SendAsync(request, cancel);
                Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                return _why == "its answer is lost" ? throw new System.IO.IOException("lost on the way") : answer;
            }
        }
    }
}
