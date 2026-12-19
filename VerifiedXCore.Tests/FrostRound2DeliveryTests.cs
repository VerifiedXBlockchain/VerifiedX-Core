using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A key ceremony's Round 2 set sent as a manifest (FrostRound2Delivery): the leader signs a hash for each member's
    /// commitment and carries only what a participant cannot pull; the participant pulls the rest from each origin, takes
    /// only what matches, and names what it could not get, which the leader then sends alone.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostRound2DeliveryTests : IDisposable
    {
        private readonly long _now = TimeUtil.GetTime();
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly TimeSpan _priorWait = FrostRound2Delivery.PerOriginWait;
        private readonly TimeSpan _priorBudget = FrostRound2Delivery.PullBudget;
        private readonly HttpClient _priorCeremonyClient = FrostMPCService.CeremonyHttpForTests;
        private readonly List<string> _sessions = new();

        public FrostRound2DeliveryTests() { Globals.FrostFFIAvailable = true; }

        public void Dispose()
        {
            foreach (var id in _sessions) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.ValidatorAddress = _priorValidator;
            Globals.IsChainSynced = _priorSynced;
            FrostRound2Delivery.PerOriginWait = _priorWait;
            FrostRound2Delivery.PullBudget = _priorBudget;
            FrostRound2Delivery.PullHttpForTests = null;
            FrostRound2Delivery.OriginIpForTests = null;
            FrostMPCService.CeremonyHttpForTests = _priorCeremonyClient;
        }

        private static (EllipticCurve.PrivateKey Key, string Pub, string Address) NewKey()
        {
            var k = new EllipticCurve.PrivateKey("secp256k1");
            var p = "04" + Convert.ToHexString(k.publicKey().toString()).ToLowerInvariant();
            return (k, p, VerifiedXCore.Data.AccountData.GetHumanAddress(p));
        }

        /// <summary>Three validators, this node the first; a session waiting for its Round 2, and the three real commitments.</summary>
        private (DKGSession Session, List<string> Addresses, List<string> Commitments) Ceremony(string? leader = null)
        {
            var keys = Enumerable.Range(0, 3).Select(_ => NewKey()).OrderBy(k => k.Address, StringComparer.Ordinal).ToList();
            var r1 = Enumerable.Range(1, 3).Select(i => FrostNative.DKGRound1Generate((ushort)i, 3, 2)).ToList();
            Assert.All(r1, r => Assert.Equal(FrostNative.SUCCESS, r.Item3));
            Globals.ValidatorAddress = keys[0].Address;
            Globals.IsChainSynced = false;
            var session = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc", LeaderAddress = leader ?? "xLeader", LeaderSigned = leader != null,
                StartTimestamp = _now, LastProgressTimestamp = _now,
                ParticipantAddresses = keys.Select(k => k.Address).ToList(), RequiredThreshold = 67, MyParticipantIndex = 1, Round1SecretPackage = r1[0].Item2,
                ParticipantKeys = new ConcurrentDictionary<string, string>(keys.ToDictionary(k => k.Address, k => k.Pub)),
            };
            session.Round1Commitments.TryAdd(keys[0].Address, r1[0].Item1);
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            _sessions.Add(session.SessionId);
            return (session, keys.Select(k => k.Address).ToList(), r1.Select(r => r.Item1).ToList());
        }

        /// <summary>Origins reached at "origin-i", each answering the read for its own commitment from <paramref name="answer"/>.</summary>
        private static ConcurrentBag<Uri> ServeOrigins(List<string> addresses, string sessionId, Func<string, Task<string?>> answer)
        {
            var asked = new ConcurrentBag<Uri>();
            FrostRound2Delivery.OriginIpForTests = a => addresses.Contains(a) ? $"origin-{addresses.IndexOf(a)}" : null;
            FrostRound2Delivery.PullHttpForTests = new HttpClient(new Handler(async request =>
            {
                asked.Add(request.RequestUri!);
                var origin = addresses[int.Parse(request.RequestUri!.Host.Substring("origin-".Length))];
                var commitment = await answer(origin);
                if (commitment == null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, SessionId = sessionId, Commitments = new Dictionary<string, string> { [origin] = commitment } }))
                };
            }));
            return asked;
        }

        private static async Task<(HttpStatusCode Status, string Text)> PostManifest(DKGSession session, string manifest, string? signature = null, bool asManifest = true)
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/frost/dkg/round2/{session.SessionId}") { Content = new StringContent(manifest, Encoding.UTF8, "application/json") };
            if (asManifest) request.Headers.TryAddWithoutValidation(FrostRound2Delivery.FormHeader, FrostRound2Delivery.ManifestForm);
            if (signature != null) request.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.ContentSignatureHeader, signature);
            var response = await server.CreateClient().SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        private static Dictionary<string, string> SetOf(List<string> addresses, List<string> commitments) =>
            Enumerable.Range(0, addresses.Count).ToDictionary(i => addresses[i], i => commitments[i], StringComparer.Ordinal);

        [Fact]
        public async Task AParticipant_PullsEachOtherCommitmentFromItsOrigin_AndMakesRound2()
        {
            var (session, addresses, commitments) = Ceremony();
            var asked = ServeOrigins(addresses, session.SessionId, o => Task.FromResult<string?>(commitments[addresses.IndexOf(o)]));

            var (status, text) = await PostManifest(session, FrostRound2Delivery.Build(SetOf(addresses, commitments), Array.Empty<string>()));

            Assert.True(status == HttpStatusCode.OK, text);
            Assert.False(string.IsNullOrEmpty(session.Round2Secret));
            for (var i = 0; i < 3; i++) Assert.Equal(commitments[i], session.Round1Commitments[addresses[i]]);
            // Its own is not pulled; each other origin is asked once, for its own commitment alone.
            Assert.Equal(new[] { "origin-1", "origin-2" }, asked.Select(u => u.Host).OrderBy(h => h).ToArray());
            Assert.All(asked, u => Assert.Contains($"{FrostRound2Delivery.OwnOnlyQuery}=1", u.Query));
        }

        [Fact]
        public async Task AnOriginAnsweringWrongly_IsNeededOfTheLeader_NothingIsKept_AndTheCommitmentCarriedThenCompletesIt()
        {
            var (session, addresses, commitments) = Ceremony();
            var other = FrostNative.DKGRound1Generate(3, 3, 2).Item1; // a real commitment, not the one the leader signed
            ServeOrigins(addresses, session.SessionId, o => Task.FromResult<string?>(o == addresses[2] ? other : commitments[addresses.IndexOf(o)]));
            var set = SetOf(addresses, commitments);

            var (status, text) = await PostManifest(session, FrostRound2Delivery.Build(set, Array.Empty<string>()));

            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal(new[] { addresses[2] }, JObject.Parse(text)[FrostRound2Delivery.NeedField]!.ToObject<string[]>());
            Assert.Equal(new[] { addresses[0] }, session.Round1Commitments.Keys.ToArray());
            Assert.True(string.IsNullOrEmpty(session.Round2Secret));
            Assert.Equal(0, FrostSessionStorage.DkgReservedCount);

            (status, text) = await PostManifest(session, FrostRound2Delivery.Build(set, new[] { addresses[2] }));

            Assert.True(status == HttpStatusCode.OK, text);
            Assert.Equal(commitments[2], session.Round1Commitments[addresses[2]]);
        }

        [Fact]
        public async Task AnOriginThatDoesNotAnswerInTime_IsNeededOfTheLeader()
        {
            var (session, addresses, commitments) = Ceremony();
            FrostRound2Delivery.PerOriginWait = TimeSpan.FromMilliseconds(300);
            ServeOrigins(addresses, session.SessionId, async o =>
            {
                if (o == addresses[1]) await Task.Delay(TimeSpan.FromSeconds(5));
                return commitments[addresses.IndexOf(o)];
            });

            var (status, text) = await PostManifest(session, FrostRound2Delivery.Build(SetOf(addresses, commitments), Array.Empty<string>()));

            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal(new[] { addresses[1] }, JObject.Parse(text)[FrostRound2Delivery.NeedField]!.ToObject<string[]>());
        }

        /// <summary>Slow origins together never keep a participant past the pull budget: what is not in by then is needed.</summary>
        [Fact]
        public async Task SlowOrigins_AreNeededOnceThePullBudgetIsSpent_NotWaitedForOneByOne()
        {
            var (session, addresses, commitments) = Ceremony();
            FrostRound2Delivery.PullBudget = TimeSpan.FromMilliseconds(300);
            ServeOrigins(addresses, session.SessionId, async o => { await Task.Delay(TimeSpan.FromSeconds(8)); return commitments[addresses.IndexOf(o)]; });
            var clock = System.Diagnostics.Stopwatch.StartNew();

            var (status, text) = await PostManifest(session, FrostRound2Delivery.Build(SetOf(addresses, commitments), Array.Empty<string>()));

            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal(new[] { addresses[1], addresses[2] }, JObject.Parse(text)[FrostRound2Delivery.NeedField]!.ToObject<string[]>());
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), clock.Elapsed.ToString());
        }

        [Fact]
        public async Task AManifestCarryingACommitmentThatDoesNotMatchItsHash_IsRefused_AndNothingIsPulled()
        {
            var (session, addresses, commitments) = Ceremony();
            var asked = ServeOrigins(addresses, session.SessionId, o => Task.FromResult<string?>(commitments[addresses.IndexOf(o)]));
            var manifest = JObject.Parse(FrostRound2Delivery.Build(SetOf(addresses, commitments), new[] { addresses[1] }));
            manifest["Commitments"]![addresses[1]] = commitments[2];

            var (status, text) = await PostManifest(session, manifest.ToString(Formatting.None));

            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Contains("does not match its hash", text);
            Assert.Empty(asked);
            Assert.True(string.IsNullOrEmpty(session.Round2Secret));
        }

        [Fact]
        public async Task AManifestLeavingOutAParticipant_IsRefused()
        {
            var (session, addresses, commitments) = Ceremony();
            var set = SetOf(addresses, commitments);
            set.Remove(addresses[2]);

            var (status, text) = await PostManifest(session, FrostRound2Delivery.Build(set, Array.Empty<string>()));

            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Contains("every participant", text);
        }

        [Fact]
        public async Task ALeaderSignedSession_TakesAManifestOnlyUnderTheManifestTag_AndTheWholeSetOnlyUnderItsOwn()
        {
            var leader = NewKey();
            var (session, addresses, commitments) = Ceremony(leader.Address);
            ServeOrigins(addresses, session.SessionId, o => Task.FromResult<string?>(commitments[addresses.IndexOf(o)]));
            var manifest = FrostRound2Delivery.Build(SetOf(addresses, commitments), Array.Empty<string>());
            string Sign(string tag, string body) => VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.ContentMessage(tag, session.SessionId, body), leader.Key, leader.Pub);

            // The whole-set tag does not pass for a manifest, nor the manifest tag for a body not marked as one.
            Assert.Equal(HttpStatusCode.Forbidden, (await PostManifest(session, manifest, Sign("ROUND2", manifest))).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostManifest(session, manifest, Sign(FrostRound2Delivery.ManifestTag, manifest), asManifest: false)).Status);
            Assert.True(string.IsNullOrEmpty(session.Round2Secret));

            var (status, text) = await PostManifest(session, manifest, Sign(FrostRound2Delivery.ManifestTag, manifest));
            Assert.True(status == HttpStatusCode.OK, text);
        }

        [Fact]
        public async Task AnOriginsRead_ForItsOwnAlone_GivesNoOtherCommitment_AndEveryReadSaysItPulls()
        {
            var (session, addresses, commitments) = Ceremony();
            for (var i = 1; i < 3; i++) session.Round1Commitments.TryAdd(addresses[i], commitments[i]); // as after its own Round 2
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());

            var own = JObject.Parse(await server.CreateClient().GetStringAsync($"/frost/dkg/round1/{session.SessionId}?{FrostRound2Delivery.OwnOnlyQuery}=1"));
            var all = JObject.Parse(await server.CreateClient().GetStringAsync($"/frost/dkg/round1/{session.SessionId}"));

            Assert.Equal(new[] { addresses[0] }, ((JObject)own["Commitments"]!).Properties().Select(p => p.Name).ToArray());
            Assert.Equal(commitments[0], own["Commitments"]![addresses[0]]!.Value<string>());
            Assert.Equal(3, ((JObject)all["Commitments"]!).Count);
            Assert.True(own[FrostRound2Delivery.CapabilityField]!.Value<bool>());
            Assert.True(all[FrostRound2Delivery.CapabilityField]!.Value<bool>());
        }

        /// <summary>
        /// The leader posts a manifest to each participant that pulls, carrying only the commitments of members that serve
        /// none; the whole set to the rest; and, to a participant that names what it needs, the manifest again with those.
        /// </summary>
        [Fact]
        public async Task TheLeader_SendsAManifestToThoseThatPull_TheWholeSetToTheRest_AndOnlyWhatIsNeededAgain()
        {
            var addresses = Enumerable.Range(0, 4).Select(_ => NewKey().Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var commitments = Enumerable.Range(1, 4).Select(i => FrostNative.DKGRound1Generate((ushort)i, 4, 3).Item1).ToList();
            var set = SetOf(addresses, commitments);
            var validators = addresses.Select((a, i) => new VBTCValidator { ValidatorAddress = a, IPAddress = $"peer-{i}" }).ToList();
            var pulls = new HashSet<string>(new[] { addresses[0], addresses[1] }, StringComparer.Ordinal);
            var sent = new ConcurrentBag<(string Host, bool Manifest, string Body)>();
            var firstToPeer1 = 0;
            FrostMPCService.CeremonyHttpForTests = new HttpClient(new Handler(async request =>
            {
                var body = await request.Content!.ReadAsStringAsync();
                var manifest = request.Headers.TryGetValues(FrostRound2Delivery.FormHeader, out var form) && form.Single() == FrostRound2Delivery.ManifestForm;
                sent.Add((request.RequestUri!.Host, manifest, body));
                if (request.RequestUri.Host == "peer-1" && Interlocked.Exchange(ref firstToPeer1, 1) == 0)
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    { Content = new StringContent(JsonConvert.SerializeObject(new Dictionary<string, object> { ["Success"] = false, [FrostRound2Delivery.NeedField] = new[] { addresses[0], "xNotAMember" } })) };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Success\":true,\"GeneratedShares\":\"shares\"}") }; // ends in shares: no whole set after it
            }));

            await FrostMPCService.CoordinateShareDistribution("sid-" + Guid.NewGuid().ToString("N"), validators, set, "xLeader", new PreSignedLeaderAuth(), // signs nothing while the signed-start gate is off
                new Dictionary<string, string>(), pullsRound2: pulls);

            string[] Carried(string body) => ((JObject)JObject.Parse(body)["Commitments"]!).Properties().Select(p => p.Name).OrderBy(a => a, StringComparer.Ordinal).ToArray();
            var fullSet = JsonConvert.SerializeObject(set);
            foreach (var host in new[] { "peer-2", "peer-3" })
            {
                var to = Assert.Single(sent, s => s.Host == host);
                Assert.False(to.Manifest);
                Assert.Equal(fullSet, to.Body);
            }
            var toPeer0 = Assert.Single(sent, s => s.Host == "peer-0");
            Assert.True(toPeer0.Manifest);
            Assert.Equal(new[] { addresses[2], addresses[3] }, Carried(toPeer0.Body));
            Assert.Equal(4, ((JObject)JObject.Parse(toPeer0.Body)["Hashes"]!).Count);
            var toPeer1 = sent.Where(s => s.Host == "peer-1").Select(s => s.Body).OrderBy(b => b.Length).ToList();
            Assert.Equal(2, toPeer1.Count);
            Assert.Equal(new[] { addresses[2], addresses[3] }, Carried(toPeer1[0]));
            Assert.Equal(new[] { addresses[0], addresses[2], addresses[3] }.OrderBy(a => a, StringComparer.Ordinal).ToArray(), Carried(toPeer1[1])); // a name outside the set is not carried
            // Every body the participant takes is one the leader signed as a whole: the manifest names every member's hash.
            Assert.Null(FrostRound2Delivery.Parse(toPeer1[1], addresses).Refusal);
        }

        /// <summary>
        /// A participant still short after the manifest carrying what it named (another origin failed it this time) is
        /// posted the whole set, as before manifests: it is never failed, nor named, for what its origins did.
        /// </summary>
        [Fact]
        public async Task AParticipantShortTwice_IsPostedTheWholeSet()
        {
            var addresses = Enumerable.Range(0, 3).Select(_ => NewKey().Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var commitments = Enumerable.Range(1, 3).Select(i => FrostNative.DKGRound1Generate((ushort)i, 3, 2).Item1).ToList();
            var set = SetOf(addresses, commitments);
            var validators = addresses.Select((a, i) => new VBTCValidator { ValidatorAddress = a, IPAddress = $"peer-{i}" }).ToList();
            var sent = new ConcurrentQueue<(string Host, bool Manifest, string Body)>();
            FrostMPCService.CeremonyHttpForTests = new HttpClient(new Handler(async request =>
            {
                var body = await request.Content!.ReadAsStringAsync();
                var manifest = request.Headers.TryGetValues(FrostRound2Delivery.FormHeader, out var form) && form.Single() == FrostRound2Delivery.ManifestForm;
                sent.Enqueue((request.RequestUri!.Host, manifest, body));
                // peer-0 always finds another origin missing while it is sent manifests.
                if (request.RequestUri.Host == "peer-0" && manifest)
                {
                    var carried = ((JObject)JObject.Parse(body)["Commitments"]!).Properties().Select(p => p.Name).ToHashSet();
                    var missing = addresses.Skip(1).First(a => !carried.Contains(a));
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    { Content = new StringContent(JsonConvert.SerializeObject(new Dictionary<string, object> { ["Success"] = false, [FrostRound2Delivery.NeedField] = new[] { missing } })) };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Success\":false}") };
            }));

            await FrostMPCService.CoordinateShareDistribution("sid-" + Guid.NewGuid().ToString("N"), validators, set, "xLeader", new PreSignedLeaderAuth(),
                new Dictionary<string, string>(), pullsRound2: new HashSet<string>(addresses, StringComparer.Ordinal));

            var toPeer0 = sent.Where(s => s.Host == "peer-0").ToList();
            Assert.Equal(3, toPeer0.Count);
            Assert.True(toPeer0[0].Manifest && toPeer0[1].Manifest);
            Assert.False(toPeer0[2].Manifest);
            Assert.Equal(JsonConvert.SerializeObject(set), toPeer0[2].Body);
        }

        /// <summary>
        /// However a participant's manifest exchange fails to end in shares (refused, too slow, busy throughout, answered
        /// without shares), it is posted the whole set, and nothing the manifest exchange did is recorded against it: a
        /// participant is judged only by its answer to the whole set, as before manifests.
        /// </summary>
        [Theory]
        [InlineData("refused")]
        [InlineData("slow")]
        [InlineData("busy")]
        [InlineData("noshares")]
        public async Task AManifestExchangeThatDoesNotEndInShares_IsFollowedByTheWholeSet_AndNotHeldAgainstTheParticipant(string how)
        {
            var priorBudget = FrostMPCService.ManifestShareOfDkgRound2;
            FrostMPCService.ManifestShareOfDkgRound2 = TimeSpan.FromMilliseconds(400);
            try
            {
                var addresses = Enumerable.Range(0, 3).Select(_ => NewKey().Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                var commitments = Enumerable.Range(1, 3).Select(i => FrostNative.DKGRound1Generate((ushort)i, 3, 2).Item1).ToList();
                var set = SetOf(addresses, commitments);
                var validators = addresses.Select((a, i) => new VBTCValidator { ValidatorAddress = a, IPAddress = $"peer-{i}" }).ToList();
                var sent = new ConcurrentQueue<(string Host, bool Manifest)>();
                FrostMPCService.CeremonyHttpForTests = new HttpClient(new Handler(async request =>
                {
                    var manifest = request.Headers.TryGetValues(FrostRound2Delivery.FormHeader, out var form) && form.Single() == FrostRound2Delivery.ManifestForm;
                    sent.Enqueue((request.RequestUri!.Host, manifest));
                    if (request.RequestUri.Host == "peer-0" && manifest)
                        switch (how)
                        {
                            case "refused": return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"Success\":false}") };
                            case "slow": await Task.Delay(TimeSpan.FromSeconds(10)); break;
                            case "busy": return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"Success\":false}") };
                            case "noshares": return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Success\":false}") };
                        }
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Success\":false}") };
                }));
                var failed = new Dictionary<string, string>();

                await FrostMPCService.CoordinateShareDistribution("sid-" + Guid.NewGuid().ToString("N"), validators, set, "xLeader", new PreSignedLeaderAuth(),
                    failed, pullsRound2: new HashSet<string>(addresses, StringComparer.Ordinal));

                var toPeer0 = sent.Where(s => s.Host == "peer-0").Select(s => s.Manifest).ToList();
                Assert.True(toPeer0.First());                                 // the manifest first
                Assert.False(toPeer0.Last());                                 // then the whole set
                Assert.Single(toPeer0, m => !m);
                // What is recorded for it, if anything, is its answer to the whole set (here, no shares), never the manifest's.
                Assert.Equal("did not generate Round 2 shares", failed[addresses[0]]);
            }
            finally { FrostMPCService.ManifestShareOfDkgRound2 = priorBudget; }
        }

        /// <summary>
        /// At the ceiling (512 participants, commitments as long as a two-thirds threshold makes them), with every participant
        /// serving its own commitment, every participant is served by its manifest within the manifest's part of Round 2 over
        /// a leader uplink of 20 Mbit/s, where posting the whole set to each (about 6 GB) needs about 570 Mbit/s within the
        /// 90 s client timeout. The uplink is one pipe the leader's posts share; the test runs ten times faster than the real
        /// case (200 Mbit/s against a 2 s part). Each member that serves no commitment of its own is carried in every
        /// manifest (about 25 KB each at this size), so the uplink this needs grows with those members.
        /// </summary>
        [Fact]
        public async Task AtTheCeiling_WithEveryParticipantServingItsOwn_EveryParticipantIsServedByItsManifest_OverAConstrainedLeaderUplink()
        {
            const int n = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants;
            const int t = n * 2 / 3 + 1;
            const double bytesPerSecond = 200_000_000 / 8.0;                     // 20 Mbit/s, ten times faster
            var priorBudget = FrostMPCService.ManifestShareOfDkgRound2;
            FrostMPCService.ManifestShareOfDkgRound2 = TimeSpan.FromSeconds(2);   // the real 20 s, ten times faster
            try
            {
                var addresses = Enumerable.Range(0, n).Select(i => $"xParticipant{i:D22}").ToList();
                var commitment = "{\"c\":\"" + new string('a', t * FrostRequestBodyLimits.CoefficientBytes) + "\"}";
                var set = addresses.ToDictionary(a => a, a => commitment.Replace("aaaa", a.Substring(a.Length - 4)), StringComparer.Ordinal);
                var wholeSetBytes = (long)JsonConvert.SerializeObject(set).Length;
                var validators = addresses.Select((a, i) => new VBTCValidator { ValidatorAddress = a, IPAddress = $"peer-{i}" }).ToList();

                var clock = System.Diagnostics.Stopwatch.StartNew();
                long piped = 0;
                var manifests = new ConcurrentDictionary<string, int>();
                var wholeSets = new ConcurrentDictionary<string, int>();
                var answeredBy = new ConcurrentBag<TimeSpan>();
                FrostMPCService.CeremonyHttpForTests = new HttpClient(new Handler(async request =>
                {
                    var length = (await request.Content!.ReadAsByteArrayAsync()).LongLength;
                    // One pipe: a post is through when every byte posted before it, and its own, have gone at the uplink's rate.
                    var through = TimeSpan.FromSeconds(Interlocked.Add(ref piped, length) / bytesPerSecond);
                    if (through > clock.Elapsed) await Task.Delay(through - clock.Elapsed);
                    var manifest = request.Headers.TryGetValues(FrostRound2Delivery.FormHeader, out var form) && form.Single() == FrostRound2Delivery.ManifestForm;
                    (manifest ? manifests : wholeSets).AddOrUpdate(request.RequestUri!.Host, 1, (_, c) => c + 1);
                    answeredBy.Add(clock.Elapsed);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Success\":true,\"GeneratedShares\":\"shares\"}") };
                }));

                await FrostMPCService.CoordinateShareDistribution("sid-" + Guid.NewGuid().ToString("N"), validators, set, "xLeader", new PreSignedLeaderAuth(),
                    new Dictionary<string, string>(), pullsRound2: new HashSet<string>(addresses, StringComparer.Ordinal));

                Assert.Empty(wholeSets);                                                    // nobody needed the whole set
                Assert.Equal(n, manifests.Count);
                Assert.All(manifests.Values, c => Assert.Equal(1, c));
                Assert.True(answeredBy.Max() < FrostMPCService.ManifestShareOfDkgRound2, answeredBy.Max().ToString());
                // What the leader uploaded is a small part of what the whole set to everyone would have been.
                Assert.True(piped * 100 < wholeSetBytes * n, $"{piped} bytes against {wholeSetBytes * n}");
            }
            finally { FrostMPCService.ManifestShareOfDkgRound2 = priorBudget; }
        }

        /// <summary>A manifest is linear in the participants: at a real ceremony size it is far smaller than the set it stands for.</summary>
        [Fact]
        public void AManifestCarryingNothing_IsSmallerThanTheSetByAboutTheCommitmentSize()
        {
            const int n = 40, t = 27;
            var addresses = Enumerable.Range(0, n).Select(i => $"xParticipant{i:D22}").ToList();
            var commitments = Enumerable.Range(1, n).Select(i => FrostNative.DKGRound1Generate((ushort)i, n, t).Item1).ToList();
            var set = SetOf(addresses, commitments);

            var manifest = FrostRound2Delivery.Build(set, Array.Empty<string>());

            Assert.True(manifest.Length * 10 < JsonConvert.SerializeObject(set).Length, $"{manifest.Length} vs {JsonConvert.SerializeObject(set).Length}");
            Assert.True(manifest.Length < n * 120);
        }

        /// <summary>A manifest carrying a commitment as long as the largest ceremony makes one is read, not refused.</summary>
        [Fact]
        public void AManifestCarryingTheLongestCommitment_IsRead()
        {
            var members = new[] { "xA", "xB" };
            var longest = "{\"c\":\"" + new string('a', FrostRound2Delivery.MaxCommitmentChars - 16) + "\"}";
            Assert.True(longest.Length > VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.MAX_COMMITMENT_DATA_LENGTH);
            var set = new Dictionary<string, string> { ["xA"] = "{}", ["xB"] = longest };

            var (manifest, refusal) = FrostRound2Delivery.Parse(FrostRound2Delivery.Build(set, new[] { "xB" }), members);

            Assert.Null(refusal);
            Assert.Equal(longest, manifest!.Commitments["xB"]);
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _answer;
            public Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) => _answer = answer;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var answer = _answer(request);
                if (await Task.WhenAny(answer, Task.Delay(Timeout.Infinite, cancellationToken)) != answer) throw new OperationCanceledException(cancellationToken);
                return await answer;
            }
        }
    }
}
