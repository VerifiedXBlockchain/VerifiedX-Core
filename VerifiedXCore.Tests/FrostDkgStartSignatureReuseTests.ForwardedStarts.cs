using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A participant has the coordinator's signed start and can send it on to the other validators. What becomes of such a
    /// copy never keeps the coordinator's own start out: a copy refused for its sender's network leaves nothing behind, and a
    /// copy of an earlier attempt's start does not end the attempt under way. Driven through the start route, each request from
    /// the address it names.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private const string ForwardedFrom = "203.0.113.90";

        /// <summary>A ceremony of another leader under way, started from <paramref name="from"/>'s network.</summary>
        private DKGSession UnderWayFrom(string from)
        {
            var now = TimeUtil.GetTime();
            var session = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = FrostDkgAttestation.NewContractUid(), LeaderAddress = "x" + Guid.NewGuid().ToString("N"), LeaderSigned = true,
                SourceIp = RemoteIp.Group(IPAddress.Parse(from)), ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51,
                StartTimestamp = now, LastProgressTimestamp = now,
            };
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            _opened.Add(session.SessionId);
            return session;
        }

        /// <summary>
        /// A copy of the coordinator's start whose network's places fill while it is read is refused, and the coordinator's own
        /// start, from its own network, is then taken: the copy did not use its session id up. The attempt the leader had under
        /// way for the vault before it is left as it was by the refused copy, and replaced by the coordinator's start.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)] // the leader's own node, not a web wallet's coordinator
        public async Task ACopyRefusedForItsSendersNetwork_LeavesTheCoordinatorsOwnStartTaken(bool webWallet)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var start = webWallet ? WebWalletStart().Start : NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
            var earlier = UnderWayFrom(StartedFrom);
            (earlier.SmartContractUID, earlier.LeaderAddress) = (start.SmartContractUID, start.LeaderAddress);
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1; i++) UnderWayFrom(ForwardedFrom);

            steps.Hold("before-note", 1);
            var copy = SendFrom(server, ForwardedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            await steps.Reached("before-note", 1);
            UnderWayFrom(ForwardedFrom);
            steps.Release("before-note", 1);
            var (copyStatus, copyBody) = await copy;
            Assert.True(copyStatus == HttpStatusCode.TooManyRequests, $"{copyStatus} {copyBody}");
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
            Assert.Same(earlier, FrostSessionStorage.DKGSessions.GetValueOrDefault(earlier.SessionId));

            await SendStart(server, StartedFrom, start);
            Assert.Equal(RemoteIp.Group(IPAddress.Parse(StartedFrom)), FrostSessionStorage.DKGSessions[start.SessionId].SourceIp);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(earlier.SessionId));
            // Taken once: its id is used now.
            Assert.True(FrostSessionStorage.DKGSessions.TryRemove(start.SessionId, out _));
            var (again, _) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.Equal(HttpStatusCode.TooManyRequests, again);
        }
    }
}
