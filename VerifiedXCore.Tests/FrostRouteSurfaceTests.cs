using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Security regression: the unsuffixed POST /frost/sign/round1 and /frost/sign/round2 routes
    /// accepted nonce commitments and signature shares for any signer address with no signature
    /// check, and first-writer-wins storage let garbage block the real entry (ceremony poisoning).
    /// Nothing called them. They are removed; the authenticated suffixed routes remain.
    /// </summary>
    public class FrostRouteSurfaceTests
    {
        private static TestServer NewServer() => new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());

        private static StringContent Json(string body) => new StringContent(body, Encoding.UTF8, "application/json");

        [Fact]
        public async Task Server_IsUp()
        {
            using var server = NewServer();
            var client = server.CreateClient();
            var r = await client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        [Fact]
        public async Task UnsuffixedRound1_NoLongerExists()
        {
            using var server = NewServer();
            var client = server.CreateClient();
            var r = await client.PostAsync("/frost/sign/round1", Json("{\"SessionId\":\"s\",\"ValidatorAddress\":\"x\",\"NonceCommitment\":\"n\"}"));
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        [Fact]
        public async Task UnsuffixedRound2_NoLongerExists()
        {
            using var server = NewServer();
            var client = server.CreateClient();
            var r = await client.PostAsync("/frost/sign/round2", Json("{\"SessionId\":\"s\",\"ValidatorAddress\":\"x\",\"SignatureShare\":\"z\"}"));
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        [Fact]
        public async Task SuffixedRound2_StillRouted_AndRejectsUnknownSession()
        {
            var priorLibrary = Globals.FrostFFIAvailable;
            Globals.FrostFFIAvailable = true;   // a node whose FROST library passed its check
            try
            {
                using var server = NewServer();
                var client = server.CreateClient();
                var r = await client.PostAsync("/frost/sign/round2/no-such-session", Json("{}"));
                // Routed (not a routing 404 with empty body): the handler answers with its own JSON.
                var body = await r.Content.ReadAsStringAsync();
                Assert.Contains("Signing session not found", body);
            }
            finally { Globals.FrostFFIAvailable = priorLibrary; }
        }

        [Fact]
        public async Task SuffixedRound1Get_StillRouted()
        {
            using var server = NewServer();
            var client = server.CreateClient();
            var r = await client.GetAsync("/frost/sign/round1/no-such-session");
            var body = await r.Content.ReadAsStringAsync();
            Assert.False(string.IsNullOrWhiteSpace(body)); // handler produced a response body
        }

        /// <summary>
        /// GET /frost/sign/result/{sessionId} read a signature off the signing session that nothing stores there, and
        /// nothing called it. It is removed: for a session this node holds it answers as any unknown path does, and
        /// says nothing of the session.
        /// </summary>
        [Fact]
        public async Task SigningResult_NoLongerExists_ForASessionThisNodeHolds()
        {
            var sessionId = "result-" + System.Guid.NewGuid().ToString("N");
            FrostSessionStorage.SigningSessions.TryAdd(sessionId, new SigningSession { SessionId = sessionId, SignerAddresses = { "xA", "xB" }, RequiredThreshold = 51 });
            try
            {
                using var server = NewServer();
                var r = await server.CreateClient().GetAsync("/frost/sign/result/" + sessionId);
                Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
                Assert.Equal("", await r.Content.ReadAsStringAsync());
            }
            finally { FrostSessionStorage.SigningSessions.TryRemove(sessionId, out _); }
        }

        /// <summary>The route a leader collects the shares of a session through is still there, and still asks who is calling.</summary>
        [Fact]
        public async Task SigningShares_StillRouted_ForASessionThisNodeHolds_AndAskForTheLeader()
        {
            var sessionId = "shares-" + System.Guid.NewGuid().ToString("N");
            FrostSessionStorage.SigningSessions.TryAdd(sessionId, new SigningSession { SessionId = sessionId, SignerAddresses = { "xA", "xB" }, RequiredThreshold = 51 });
            try
            {
                using var server = NewServer();
                var r = await server.CreateClient().GetAsync("/frost/sign/share/" + sessionId);
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
                Assert.Contains("Leader auth failed", await r.Content.ReadAsStringAsync());
            }
            finally { FrostSessionStorage.SigningSessions.TryRemove(sessionId, out _); }
        }
    }
}
