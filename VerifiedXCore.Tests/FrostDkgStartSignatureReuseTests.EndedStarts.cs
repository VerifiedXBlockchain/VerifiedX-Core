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
        private static string EndOf(FrostDKGStartRequest start, Func<string, string> sign, int secondsAgo, bool finished = false)
        {
            var t = TimeUtil.GetTime() - secondsAgo;
            return JsonConvert.SerializeObject(new FrostDKGAbortRequest
            {
                SessionId = start.SessionId, LeaderAddress = start.LeaderAddress, Timestamp = t, Finished = finished,
                LeaderSignature = sign(FrostDKGAbortRequest.Message(start.SessionId, start.LeaderAddress, t, finished ? Globals.ValidatorAddress : null)),
            });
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
