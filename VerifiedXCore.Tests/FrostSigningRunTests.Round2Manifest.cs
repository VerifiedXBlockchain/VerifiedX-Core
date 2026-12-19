using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A signing Round 2 set large enough goes as a manifest to the signers that take one: no nonce is carried for a signer
    /// that serves its own, and a signer that names one it could not get is sent the manifest again with just that one.
    /// Below the threshold the whole set is posted, as before.
    /// </summary>
    public partial class FrostSigningRunTests
    {
        /// <summary>Four holders that serve their own nonces and take a manifest; the first manifest each gets is answered with a need.</summary>
        private sealed class Pullers : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xD" };
            public readonly ConcurrentQueue<(string Holder, bool Manifest, string Body)> Round2 = new();
            public readonly ConcurrentDictionary<string, string> Needed = new();
            /// <summary>How many manifests in a row each holder answers with a need.</summary>
            public int NeedTimes = 1;
            private readonly ConcurrentDictionary<string, int> _needs = new();
            private readonly Dictionary<string, string> _own;
            public Pullers() => _own = AddressOf.Values.ToDictionary(a => a, _ => FrostSigningMalformedCommitmentTests.Commitment());

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                var session = path.Split('/').Last();
                object body = new Dictionary<string, object> { ["Success"] = true };
                var status = HttpStatusCode.OK;
                if (path.StartsWith("/frost/sign/round1/"))
                    body = new Dictionary<string, object> { ["Success"] = true, ["SessionId"] = session, ["Nonces"] = new Dictionary<string, string> { [me] = _own[me] }, [FrostRound2Delivery.CapabilityField] = true };
                else if (path.StartsWith("/frost/sign/round2/"))
                {
                    var sent = await request.Content!.ReadAsStringAsync(ct);
                    var manifest = request.Headers.TryGetValues(FrostRound2Delivery.FormHeader, out var form) && form.Single() == FrostRound2Delivery.ManifestForm;
                    Round2.Enqueue((me, manifest, sent));
                    var other = manifest ? ((JObject)JObject.Parse(sent)["Hashes"]!).Properties().Select(p => p.Name).First(a => a != me) : null;
                    if (other != null && _needs.AddOrUpdate(me, 1, (_, n) => n + 1) <= NeedTimes)
                    {
                        Needed.TryAdd(me, other);
                        status = HttpStatusCode.Conflict;
                        body = new Dictionary<string, object> { ["Success"] = false, [FrostRound2Delivery.NeedField] = new[] { other } };
                    }
                    else body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                }
                return new HttpResponseMessage(status) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }

        [Fact]
        public async Task ALargeSigningSet_GoesAsAManifest_CarryingOnlyWhatASignerCouldNotGet()
        {
            var prior = FrostRound2Delivery.SigningManifestThresholdBytes;
            FrostRound2Delivery.SigningManifestThresholdBytes = 1; // every set counts as large here
            try
            {
                var handler = new Pullers();
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                var sent = handler.Round2.ToList();
                Assert.Equal(2, handler.Needed.Count);                               // the two picked for Round 2
                Assert.All(sent, s => Assert.True(s.Manifest));
                foreach (var (holder, other) in handler.Needed)
                {
                    var bodies = sent.Where(s => s.Holder == holder).Select(s => (JObject)JObject.Parse(s.Body)["Commitments"]!).ToList();
                    Assert.Equal(2, bodies.Count);
                    Assert.Empty(bodies[0].Properties());                            // every signer serves its own
                    Assert.Equal(new[] { other }, bodies[1].Properties().Select(p => p.Name));
                }
            }
            finally { FrostRound2Delivery.SigningManifestThresholdBytes = prior; }
        }

        [Fact]
        public async Task ASignerShortTwice_IsPostedTheWholeSet()
        {
            var prior = FrostRound2Delivery.SigningManifestThresholdBytes;
            FrostRound2Delivery.SigningManifestThresholdBytes = 1;
            try
            {
                var handler = new Pullers { NeedTimes = 2 };
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                foreach (var holder in handler.Needed.Keys)
                {
                    var sent = handler.Round2.Where(s => s.Holder == holder).ToList();
                    Assert.Equal(3, sent.Count);
                    Assert.True(sent[0].Manifest && sent[1].Manifest);
                    Assert.False(sent[2].Manifest);                                   // the whole set, as before
                }
                Assert.Equal(2, handler.Needed.Count);
            }
            finally { FrostRound2Delivery.SigningManifestThresholdBytes = prior; }
        }

        [Fact]
        public async Task ASmallSigningSet_IsPostedWhole_AsBefore()
        {
            var handler = new Pullers();
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);
            Globals.FrostFFIAvailable = true;
            await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

            Assert.Equal(2, handler.Round2.Count);
            Assert.All(handler.Round2, s => Assert.False(s.Manifest));
            Assert.Empty(handler.Needed);
        }
    }
}
