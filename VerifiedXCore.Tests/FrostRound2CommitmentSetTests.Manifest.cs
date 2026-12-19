using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A signing Round 2 set sent as a manifest (FrostRound2Delivery): the signer pulls each other signer's nonce
    /// commitment from that signer, takes it only when it matches the leader's hash, and gives its share only once the set
    /// is whole; what it cannot get it names, and its nonce stays unused.
    /// </summary>
    public partial class FrostRound2CommitmentSetTests
    {
        private static void ServeNonces(IReadOnlyDictionary<string, string> served)
        {
            var names = served.Keys.OrderBy(a => a, StringComparer.Ordinal).ToList(); // a URL's host is lower-cased: reached by index
            FrostRound2Delivery.OriginIpForTests = a => "origin-" + names.IndexOf(a);
            FrostRound2Delivery.PullHttpForTests = new HttpClient(new Answers(request =>
            {
                var origin = names[int.Parse(request.RequestUri!.Host.Substring("origin-".Length))];
                if (!request.RequestUri.Query.Contains(FrostRound2Delivery.OwnOnlyQuery + "=1") || !served.TryGetValue(origin, out var nonce))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                var session = request.RequestUri.AbsolutePath.Split('/').Last();
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, SessionId = session, Nonces = new Dictionary<string, string> { [origin] = nonce } })) };
            }));
        }

        private static void StopServing()
        {
            FrostRound2Delivery.OriginIpForTests = null;
            FrostRound2Delivery.PullHttpForTests = null;
        }

        [Fact]
        public async Task AManifest_IsSignedOnceEachNonceIsPulledFromItsSigner()
        {
            var signers = new List<string> { "xAlpha", "xBravo", "xCharlie" };
            ServeNonces(_commitments);
            try
            {
                var manifest = FrostRound2Delivery.Build(signers.ToDictionary(s => s, s => _commitments[s]), Array.Empty<string>());
                var (code, body, session) = await Round2(signers, manifest, asManifest: true);

                Assert.True(code == HttpStatusCode.OK, body);
                Assert.True(session.NonceConsumed);
                Assert.False(string.IsNullOrEmpty((string?)JObject.Parse(body)["SignatureShare"]));
            }
            finally { StopServing(); }
        }

        [Fact]
        public async Task ANonceASignerServesWrongly_IsNeededOfTheLeader_AndTheNonceStaysUnused()
        {
            var signers = new List<string> { "xAlpha", "xBravo", "xCharlie" };
            var served = new Dictionary<string, string>(_commitments) { ["xCharlie"] = _commitments["xDelta"] };
            ServeNonces(served);
            try
            {
                var manifest = FrostRound2Delivery.Build(signers.ToDictionary(s => s, s => _commitments[s]), Array.Empty<string>());
                var (code, body, session) = await Round2(signers, manifest, asManifest: true);

                Assert.Equal(HttpStatusCode.Conflict, code);
                Assert.Equal(new[] { "xCharlie" }, JObject.Parse(body)[FrostRound2Delivery.NeedField]!.ToObject<string[]>());
                Assert.False(session.NonceConsumed);
                Assert.Equal(_nonceSecrets[Me], session.NonceSecret);
            }
            finally { StopServing(); }
        }

        private sealed class Answers : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;
            public Answers(Func<HttpRequestMessage, HttpResponseMessage> answer) => _answer = answer;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(_answer(request));
        }
    }
}
