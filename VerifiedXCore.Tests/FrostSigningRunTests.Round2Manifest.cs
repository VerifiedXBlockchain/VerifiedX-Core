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
using VerifiedXCore.Bitcoin.FROST.Models;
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

        /// <summary>Signers whose manifest exchange goes wrong (too slow, or refused); the whole set is answered with a share.</summary>
        private sealed class ManifestTrouble : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xD" };
            public readonly ConcurrentQueue<(string Holder, bool Manifest)> Round2 = new();
            private readonly Dictionary<string, string> _own;
            private readonly bool _refuse;
            public ManifestTrouble(bool refuse) { _refuse = refuse; _own = AddressOf.Values.ToDictionary(a => a, _ => FrostSigningMalformedCommitmentTests.Commitment()); }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                var session = path.Split('/').Last();
                object body = new { Success = true };
                if (path.StartsWith("/frost/sign/round1/"))
                    body = new Dictionary<string, object> { ["Success"] = true, ["SessionId"] = session, ["Nonces"] = new Dictionary<string, string> { [me] = _own[me] }, [FrostRound2Delivery.CapabilityField] = true };
                else if (path.StartsWith("/frost/sign/round2/"))
                {
                    var manifest = request.Headers.TryGetValues(FrostRound2Delivery.FormHeader, out var form) && form.Single() == FrostRound2Delivery.ManifestForm;
                    Round2.Enqueue((me, manifest));
                    if (manifest && _refuse) return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"Success\":false}") };
                    if (manifest) await Task.Delay(TimeSpan.FromSeconds(5), ct);       // longer than the manifest's part of the window
                    body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AManifestExchangeThatGoesWrong_IsFollowedByTheWholeSet_AndNoSignerIsNamedForIt(bool refused)
        {
            var prior = (FrostRound2Delivery.SigningManifestThresholdBytes, FrostMPCService.ManifestShareOfRound2);
            FrostRound2Delivery.SigningManifestThresholdBytes = 1;
            FrostMPCService.ManifestShareOfRound2 = TimeSpan.FromMilliseconds(300);
            try
            {
                var handler = new ManifestTrouble(refused);
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                var picked = handler.Round2.Select(r => r.Holder).Distinct().ToList();
                Assert.Equal(2, picked.Count);
                foreach (var holder in picked)
                {
                    var sent = handler.Round2.Where(r => r.Holder == holder).Select(r => r.Manifest).ToList();
                    Assert.Equal(new[] { true, false }, sent);                         // the manifest, then the whole set
                }
                Assert.NotEqual(FrostCeremonyFailureCode.Round2SharesWithheld, outcome.FailureCode);
                Assert.Empty(outcome.Withholders ?? new List<string>());
            }
            finally { (FrostRound2Delivery.SigningManifestThresholdBytes, FrostMPCService.ManifestShareOfRound2) = prior; }
        }

        /// <summary>The first signer answers its manifest at once; the second's manifest hangs. Its whole set must still have time.</summary>
        private sealed class SecondManifestHangs : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xD" };
            public readonly ConcurrentQueue<(string Holder, bool Manifest)> Round2 = new();
            private readonly Dictionary<string, string> _own;
            private int _manifests;
            public SecondManifestHangs() => _own = AddressOf.Values.ToDictionary(a => a, _ => FrostSigningMalformedCommitmentTests.Commitment());

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                var session = path.Split('/').Last();
                object body = new { Success = true };
                if (path.StartsWith("/frost/sign/round1/"))
                    body = new Dictionary<string, object> { ["Success"] = true, ["SessionId"] = session, ["Nonces"] = new Dictionary<string, string> { [me] = _own[me] }, [FrostRound2Delivery.CapabilityField] = true };
                else if (path.StartsWith("/frost/sign/round2/"))
                {
                    var manifest = request.Headers.TryGetValues(FrostRound2Delivery.FormHeader, out var form) && form.Single() == FrostRound2Delivery.ManifestForm;
                    Round2.Enqueue((me, manifest));
                    if (manifest && Interlocked.Increment(ref _manifests) == 2) await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }

        /// <summary>
        /// Once half the signers have answered, the round is cut to its grace; a manifest still hanging is given up at half of
        /// it, so the whole set has the other half: the signer answers it and is not named a withholder.
        /// </summary>
        [Fact]
        public async Task AManifestStillHangingWhenTheRoundIsCut_LeavesTheWholeSetTimeToAnswer()
        {
            var prior = (FrostRound2Delivery.SigningManifestThresholdBytes, FrostMPCService.SigningRound2Grace, FrostMPCService.SigningGrace);
            FrostRound2Delivery.SigningManifestThresholdBytes = 1;
            FrostMPCService.SigningRound2Grace = TimeSpan.FromSeconds(1);
            FrostMPCService.SigningGrace = TimeSpan.FromMilliseconds(200); // shorter than the wait before its whole set
            try
            {
                var handler = new SecondManifestHangs();
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                var hung = handler.Round2.Where(r => r.Manifest).Select(r => r.Holder).Skip(1).First();
                Assert.Contains(handler.Round2, r => r.Holder == hung && !r.Manifest);       // its whole set was posted
                Assert.NotEqual(FrostCeremonyFailureCode.Round2SharesWithheld, outcome.FailureCode);
                Assert.Empty(outcome.Withholders ?? new List<string>());
                // Late only for its own time after its whole set was posted, never for the manifest exchange before it.
                Assert.DoesNotContain(hung, outcome.LateHolders);
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), clock.Elapsed.ToString());
            }
            finally { (FrostRound2Delivery.SigningManifestThresholdBytes, FrostMPCService.SigningRound2Grace, FrostMPCService.SigningGrace) = prior; }
        }

        /// <summary>One signer answers every manifest with a shortfall, each after a stall well past the pull budget, then the whole set at once.</summary>
        private sealed class StallsItsManifests : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xD" };
            public string? Staller;
            private readonly Dictionary<string, string> _own;
            public StallsItsManifests() => _own = AddressOf.Values.ToDictionary(a => a, _ => FrostSigningMalformedCommitmentTests.Commitment());

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                var session = path.Split('/').Last();
                object body = new { Success = true };
                var status = HttpStatusCode.OK;
                if (path.StartsWith("/frost/sign/round1/"))
                    body = new Dictionary<string, object> { ["Success"] = true, ["SessionId"] = session, ["Nonces"] = new Dictionary<string, string> { [me] = _own[me] }, [FrostRound2Delivery.CapabilityField] = true };
                else if (path.StartsWith("/frost/sign/round2/"))
                {
                    var manifest = request.Headers.TryGetValues(FrostRound2Delivery.FormHeader, out var form) && form.Single() == FrostRound2Delivery.ManifestForm;
                    lock (this) Staller ??= me;
                    if (manifest && me == Staller)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(700), ct);                 // far past the pull budget
                        var other = ((JObject)JObject.Parse(await request.Content!.ReadAsStringAsync(ct))["Hashes"]!).Properties().Select(p => p.Name).First(a => a != me);
                        status = HttpStatusCode.Conflict;
                        body = new Dictionary<string, object> { ["Success"] = false, [FrostRound2Delivery.NeedField] = new[] { other } };
                    }
                    else body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                }
                return new HttpResponseMessage(status) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }

        /// <summary>
        /// A signer that stalls its manifest exchanges (each shortfall answered long after its pulls could have taken) and then
        /// answers the whole set at once is still named late: its own delay is counted across the round, while what the
        /// leader took before sending it the whole set is not.
        /// </summary>
        [Fact]
        public async Task ASignerThatStallsItsManifestExchanges_IsStillNamedLate()
        {
            var prior = (FrostRound2Delivery.SigningManifestThresholdBytes, FrostRound2Delivery.SigningPullBudget, FrostMPCService.SigningGrace);
            FrostRound2Delivery.SigningManifestThresholdBytes = 1;
            FrostRound2Delivery.SigningPullBudget = TimeSpan.FromMilliseconds(100);
            FrostMPCService.SigningGrace = TimeSpan.FromMilliseconds(500);
            try
            {
                var handler = new StallsItsManifests();
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                Assert.Contains(handler.Staller!, outcome.LateHolders);                  // two stalls of 0.6 s beyond its pulls
                Assert.Empty(outcome.LateHolders.Where(h => h != handler.Staller));
            }
            finally { (FrostRound2Delivery.SigningManifestThresholdBytes, FrostRound2Delivery.SigningPullBudget, FrostMPCService.SigningGrace) = prior; }
        }

        /// <summary>One signer's manifest post never answers, but its share is there to be polled for.</summary>
        private sealed class PostHangsSharePolled : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xD" };
            public string? Hung;
            private readonly Dictionary<string, string> _own;
            public PostHangsSharePolled() => _own = AddressOf.Values.ToDictionary(a => a, _ => FrostSigningMalformedCommitmentTests.Commitment());

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                var session = path.Split('/').Last();
                object body = new { Success = true };
                if (path.StartsWith("/frost/sign/round1/"))
                    body = new Dictionary<string, object> { ["Success"] = true, ["SessionId"] = session, ["Nonces"] = new Dictionary<string, string> { [me] = _own[me] }, [FrostRound2Delivery.CapabilityField] = true };
                else if (path.StartsWith("/frost/sign/round2/"))
                {
                    lock (this) Hung ??= me;
                    if (me == Hung) await Task.Delay(TimeSpan.FromSeconds(30), ct);   // its post never answers
                    body = new { Success = true, ShareGenerated = false, SessionId = session }; // every share comes by the poll
                }
                else if (path.StartsWith("/frost/sign/share/"))
                    body = new { Success = true, SessionId = session, Shares = new Dictionary<string, string> { [me] = FrostTestShares.Of(me) } };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }

        /// <summary>
        /// A signer whose share the leader collects by polling while its manifest post still waits is not charged for the
        /// wait after its share came: its delay stops when its share is in.
        /// </summary>
        [Fact]
        public async Task ASignerWhoseShareIsPolledWhileItsManifestPostWaits_IsNotChargedPastItsShare()
        {
            var prior = (FrostRound2Delivery.SigningManifestThresholdBytes, FrostRound2Delivery.SigningPullBudget, FrostMPCService.SigningGrace, FrostMPCService.ManifestShareOfRound2);
            FrostRound2Delivery.SigningManifestThresholdBytes = 1;
            // Every share is polled at about 4 s (half the set then): the hung signer's too. Its post is cut at 7 s, more than
            // the pull budget (5 s) after it was sent, but its share was in at 4 s, within it.
            FrostMPCService.SigningGrace = TimeSpan.FromMilliseconds(300);
            FrostMPCService.ManifestShareOfRound2 = TimeSpan.FromSeconds(7);
            try
            {
                var handler = new PostHangsSharePolled();
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                Assert.NotNull(handler.Hung);
                Assert.DoesNotContain(handler.Hung!, outcome.LateHolders);
            }
            finally { (FrostRound2Delivery.SigningManifestThresholdBytes, FrostRound2Delivery.SigningPullBudget, FrostMPCService.SigningGrace, FrostMPCService.ManifestShareOfRound2) = prior; }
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
