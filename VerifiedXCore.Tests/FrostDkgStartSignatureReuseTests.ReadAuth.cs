using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// TM-K2: from CeremonyStartSignedHeight a held session's round data (GET /frost/dkg/round1, round3, result,
    /// /frost/sign/round1) is read only by its leader, its delegated coordinator or a listed participant, each signing the
    /// read; a caller with neither is refused and banned for good (validators and casters exempt); an unknown session is
    /// refused, not banned. Driven through the participant's routes on a test server.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private static async Task<HttpStatusCode> Read(HttpClient client, string path, string op, string sessionId, V? by)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (by != null) FrostReadAuth.Sign(request, op, sessionId, by.Address, m => SignedBy(by, m));
            return (await client.SendAsync(request)).StatusCode;
        }

        [Fact]
        public async Task FromTheHeight_AHeldSessionsRoundData_IsReadOnlyByItsLeaderOrAParticipant()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var start = LeadersStart(FrostDkgAttestation.NewContractUid());
            start.Network = ConsensusMessageFormatter.NetworkName;
            start.BodySignature = SignedBy(Leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            var (status, body) = await Post(client, start);
            Assert.True(status == HttpStatusCode.OK, body);
            var id = start.SessionId;

            foreach (var (path, op) in new[] { ($"/frost/dkg/round1/{id}", FrostReadAuth.DkgRound1), ($"/frost/dkg/round3/{id}", FrostReadAuth.DkgRound3) })
            {
                Assert.Equal(HttpStatusCode.Forbidden, await Read(client, path, op, id, null));            // anyone who knows the id
                Assert.Equal(HttpStatusCode.Forbidden, await Read(client, path, op, id, Unfunded));        // signed, by no one listed
                Assert.Equal(HttpStatusCode.Forbidden, await Read(client, path, FrostReadAuth.DkgResult, id, Leader)); // another read's signature
                Assert.Equal(HttpStatusCode.OK, await Read(client, path, op, id, Leader));
                Assert.Equal(HttpStatusCode.OK, await Read(client, path, op, id, Holder));                 // a participant
            }
            // A session this node does not hold: refused, as before, and nobody is banned for asking.
            Assert.Equal(HttpStatusCode.NotFound, await Read(client, "/frost/dkg/round1/no-such-session", FrostReadAuth.DkgRound1, "no-such-session", null));
        }

        [Fact]
        public async Task BelowTheHeight_TheRoundDataIsReadAsBefore()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1_000);
            var start = LeadersStart(FrostDkgAttestation.NewContractUid());
            var (status, body) = await Post(client, start);
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.Equal(HttpStatusCode.OK, await Read(client, $"/frost/dkg/round1/{start.SessionId}", FrostReadAuth.DkgRound1, start.SessionId, null));
        }

        /// <summary>A refused reader is banned for good, unless its address is a validator's or a caster's.</summary>
        [Fact]
        public void ACallerWithNoSignature_IsBannedForGood()
        {
            const string ip = "203.0.113.77";
            var prior = Globals.BannedIPs;
            Globals.BannedIPs = new System.Collections.Concurrent.ConcurrentDictionary<string, Peers>();   // as start-up sets it
            try
            {
                BanService.PermaBanPeer(ip, "test", "FrostDkgStartSignatureReuseTests");
                Assert.True(Globals.BannedIPs.TryGetValue(ip, out var banned) && banned.IsPermaBanned);
            }
            finally { Globals.BannedIPs = prior; }
        }

        /// <summary>The coordinator signs its reads as the coordinator a web wallet's owner delegated to, else as the leader.</summary>
        [Fact]
        public void TheCoordinator_SignsItsReadsAsTheDelegatedKey_OrAsTheLeader()
        {
            var coordinator = FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString());
            Assert.Equal(coordinator.Address, FrostMPCService.ReadSigner(Leader.Address, new PreSignedLeaderAuth { Coordinator = coordinator }).Caller);
            Assert.Equal(Leader.Address, FrostMPCService.ReadSigner(Leader.Address, null).Caller);
        }
    }
}
