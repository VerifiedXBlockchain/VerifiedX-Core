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
            public HttpStatusCode Refusal = HttpStatusCode.Forbidden, WholeSet = HttpStatusCode.OK;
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
                    if (manifest && _refuse) return new HttpResponseMessage(Refusal) { Content = new StringContent("{\"Success\":false}") };
                    if (WholeSet != HttpStatusCode.OK) return new HttpResponseMessage(WholeSet) { Content = new StringContent("{\"Success\":false}") };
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

        /// <summary>
        /// Signers that could not give their share just now say so to the manifest (503). The whole set that follows is refused in another way,
        /// as their nonce is used up: what they said first is what is noted.
        /// </summary>
        [Fact]
        public async Task ASignerThatSaysToItsManifestThatItCannotSignJustNow_IsNotedForThat()
        {
            var prior = FrostRound2Delivery.SigningManifestThresholdBytes;
            FrostRound2Delivery.SigningManifestThresholdBytes = 1;
            try
            {
                var handler = new ManifestTrouble(refuse: true) { Refusal = HttpStatusCode.ServiceUnavailable, WholeSet = HttpStatusCode.Conflict };
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                var picked = handler.Round2.Select(r => r.Holder).Distinct().OrderBy(h => h, StringComparer.Ordinal).ToList();
                Assert.Equal(2, picked.Count);
                Assert.Equal(FrostCeremonyFailureCode.Round2SharesWithheld, outcome.FailureCode);
                Assert.Equal(picked, outcome.Withholders);
                Assert.Equal(picked, outcome.UnavailableHolders);
            }
            finally { FrostRound2Delivery.SigningManifestThresholdBytes = prior; }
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

        /// <summary>
        /// One signer's manifest post never answers, but its share is there to be polled for. The other signer never gives a
        /// share, so the round runs on (and the hung post with it) well past the pull budget after the polled share came.
        /// </summary>
        private sealed class PostHangsSharePolled : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xD" };
            public string? Hung;
            public readonly ConcurrentDictionary<string, DateTime> Polled = new();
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
                    body = new { Success = true, ShareGenerated = false, SessionId = session };
                }
                else if (path.StartsWith("/frost/sign/share/"))
                {
                    if (me == Hung) Polled.TryAdd(me, DateTime.UtcNow);
                    body = new { Success = true, SessionId = session, Shares = me == Hung ? new Dictionary<string, string> { [me] = FrostTestShares.Of(me) } : new Dictionary<string, string>() };
                }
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
            var prior = (FrostRound2Delivery.SigningManifestThresholdBytes, FrostRound2Delivery.SigningPullBudget, FrostMPCService.SigningGrace,
                FrostMPCService.ManifestShareOfRound2, FrostMPCService.SigningRound2Grace);
            FrostRound2Delivery.SigningManifestThresholdBytes = 1;
            // The hung signer's share is polled at about 4 s (half the set then), within the pull budget (5 s). The round is
            // then cut to its grace (5 s), and the manifest's part of it to half that: its post is given up at about 6.5 s,
            // and the polls go on until the round ends at about 9 s, the other signer never giving a share. Charged until its
            // post was given up (1.5 s past the budget), the hung signer would be named late; charged until its share came, it
            // is not.
            FrostMPCService.SigningGrace = TimeSpan.FromMilliseconds(300);
            FrostMPCService.ManifestShareOfRound2 = TimeSpan.FromSeconds(30);
            FrostMPCService.SigningRound2Grace = TimeSpan.FromSeconds(5);
            FrostRound2Delivery.SigningPullBudget = TimeSpan.FromSeconds(5);
            try
            {
                var handler = new PostHangsSharePolled();
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                var clock = DateTime.UtcNow;
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);
                var took = DateTime.UtcNow - clock;

                Assert.NotNull(handler.Hung);
                Assert.True(handler.Polled.ContainsKey(handler.Hung!));
                Assert.True(took > TimeSpan.FromSeconds(6), took.ToString());              // the round ran on past the budget
                Assert.DoesNotContain(handler.Hung!, outcome.LateHolders);
            }
            finally
            {
                (FrostRound2Delivery.SigningManifestThresholdBytes, FrostRound2Delivery.SigningPullBudget, FrostMPCService.SigningGrace,
                    FrostMPCService.ManifestShareOfRound2, FrostMPCService.SigningRound2Grace) = prior;
            }
        }

        /// <summary>
        /// One signer answers every Round 2 request without its share (a success, no share), or lets its manifest post run
        /// past the per-peer deadline; its share is served to the leader's poll only some time after its first Round 2
        /// request reached it. The other answers its manifest with its share at once.
        /// </summary>
        private sealed class ShareOnlyByPoll : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xD" };
            public readonly ConcurrentQueue<(string Holder, bool Manifest)> Round2 = new();
            public string? Slow;
            public TimeSpan ShareAfter;
            public bool HangManifest;
            private DateTime? _firstAsked;
            private readonly Dictionary<string, string> _own;
            public ShareOnlyByPoll() => _own = AddressOf.Values.ToDictionary(a => a, _ => FrostSigningMalformedCommitmentTests.Commitment());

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
                    lock (this) { Slow ??= me; if (me == Slow) _firstAsked ??= DateTime.UtcNow; }
                    if (me != Slow) body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                    else
                    {
                        if (manifest && HangManifest) await Task.Delay(TimeSpan.FromSeconds(30), ct);
                        body = new { Success = true, ShareGenerated = false, SessionId = session }; // a success that carries no share
                    }
                }
                else if (path.StartsWith("/frost/sign/share/"))
                {
                    var ready = me != Slow || (_firstAsked is { } asked && DateTime.UtcNow - asked >= ShareAfter);
                    body = new { Success = true, SessionId = session, Shares = ready ? new Dictionary<string, string> { [me] = FrostTestShares.Of(me) } : new Dictionary<string, string>() };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }

        /// <summary>
        /// A signer that answers its manifest without its share has not answered it: it is sent the whole set, and a share
        /// that then comes only by the poll, long after, names it late. Before, a manifest answered without a share was taken
        /// as the end of the signer's time, and a share polled any time later was never counted.
        /// </summary>
        [Fact]
        public async Task ASignerThatAnswersItsManifestWithoutItsShare_AndGivesItLateByThePoll_IsNamedLate()
        {
            var prior = (FrostRound2Delivery.SigningManifestThresholdBytes, FrostMPCService.SigningGrace);
            FrostRound2Delivery.SigningManifestThresholdBytes = 1;
            FrostMPCService.SigningGrace = TimeSpan.FromSeconds(1);
            try
            {
                var handler = new ShareOnlyByPoll { ShareAfter = TimeSpan.FromSeconds(3) }; // polled at about 4 s, not at 2 s
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                var slow = handler.Slow!;
                Assert.Equal(new[] { true, false }, handler.Round2.Where(r => r.Holder == slow).Select(r => r.Manifest)); // then the whole set
                Assert.Contains(slow, outcome.LateHolders);
                Assert.Empty(outcome.LateHolders.Where(h => h != slow));
            }
            finally { (FrostRound2Delivery.SigningManifestThresholdBytes, FrostMPCService.SigningGrace) = prior; }
        }

        /// <summary>
        /// The honest fallback by the polling path: a signer whose answers reach the leader without its share (an answer lost
        /// on the way) but whose share is there at the first poll is not named late, nor a withholder.
        /// </summary>
        [Fact]
        public async Task ASignerWhoseShareIsThereAtTheFirstPoll_IsNotNamedLate()
        {
            var prior = FrostRound2Delivery.SigningManifestThresholdBytes;
            FrostRound2Delivery.SigningManifestThresholdBytes = 1;
            try
            {
                var handler = new ShareOnlyByPoll { ShareAfter = TimeSpan.Zero };
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                Assert.NotNull(handler.Slow);
                Assert.Contains(handler.Round2, r => r.Holder == handler.Slow && !r.Manifest);   // the whole set followed
                Assert.NotEqual(FrostCeremonyFailureCode.Round2SharesWithheld, outcome.FailureCode);
                Assert.Empty(outcome.Withholders ?? new List<string>());
                Assert.Empty(outcome.LateHolders);
            }
            finally { FrostRound2Delivery.SigningManifestThresholdBytes = prior; }
        }

        /// <summary>
        /// A manifest post cut off by the per-peer deadline is followed by nothing (its time is up); a share that comes later
        /// by the poll is counted from when the exchange ended, and names the signer late.
        /// </summary>
        [Fact]
        public async Task ASignerWhoseManifestRunsPastItsDeadline_AndGivesItsShareLateByThePoll_IsNamedLate()
        {
            var prior = (FrostRound2Delivery.SigningManifestThresholdBytes, FrostMPCService.SigningGrace, FrostMPCService.SigningPeerDeadline);
            FrostRound2Delivery.SigningManifestThresholdBytes = 1;
            FrostMPCService.SigningGrace = TimeSpan.FromSeconds(1);
            FrostMPCService.SigningPeerDeadline = TimeSpan.FromSeconds(1);
            try
            {
                var handler = new ShareOnlyByPoll { HangManifest = true, ShareAfter = TimeSpan.FromSeconds(4) }; // polled at about 5 s
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                var slow = handler.Slow!;
                Assert.Equal(new[] { true }, handler.Round2.Where(r => r.Holder == slow).Select(r => r.Manifest));
                Assert.Contains(slow, outcome.LateHolders);
            }
            finally { (FrostRound2Delivery.SigningManifestThresholdBytes, FrostMPCService.SigningGrace, FrostMPCService.SigningPeerDeadline) = prior; }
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
