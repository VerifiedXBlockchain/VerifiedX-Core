using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// POST /frost/dkg/round2 for a manifest: the set is assembled from the origins before the session's gate is taken, and
    /// the gate is held only to check and keep a set. Every request assembled at the same time shares its origin reads
    /// (FrostRound2Delivery.SessionReads), and a session has at most FrostRound2Delivery.MaxReadsInFlightPerSession of them
    /// in flight. Driven through the real route, with the leader's signatures and real FROST commitments.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class FrostRound2ManifestGateTests : IDisposable
    {
        private readonly ITestOutputHelper _out;
        private readonly long _now = TimeUtil.GetTime();
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly long _priorStartSigned = Globals.CeremonyStartSignedHeight;
        private readonly TimeSpan _priorWait = FrostRound2Delivery.PerOriginWait;
        private readonly TimeSpan _priorBudget = FrostRound2Delivery.PullBudget;
        private readonly List<string> _sessions = new();
        private readonly TaskCompletionSource _stopStalling = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FrostRound2ManifestGateTests(ITestOutputHelper output)
        {
            _out = output;
            Globals.FrostFFIAvailable = true;
            FrostSignatureChecks.Clear();
        }

        public void Dispose()
        {
            _stopStalling.TrySetResult();
            foreach (var id in _sessions) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            Globals.CeremonyStartSignedHeight = _priorStartSigned;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.ValidatorAddress = _priorValidator;
            Globals.IsChainSynced = _priorSynced;
            FrostRound2Delivery.PerOriginWait = _priorWait;
            FrostRound2Delivery.PullBudget = _priorBudget;
            FrostRound2Delivery.PullHttpForTests = null;
            FrostRound2Delivery.OriginIpForTests = null;
            FrostSignatureChecks.Clear();
        }

        private static (EllipticCurve.PrivateKey Key, string Pub, string Address) NewKey()
        {
            var k = new EllipticCurve.PrivateKey("secp256k1");
            var p = "04" + Convert.ToHexString(k.publicKey().toString()).ToLowerInvariant();
            return (k, p, VerifiedXCore.Data.AccountData.GetHumanAddress(p));
        }

        /// <summary>A leader-signed key ceremony of three validators, this node the first, waiting for its Round 2.</summary>
        private sealed class Ceremony
        {
            public (EllipticCurve.PrivateKey Key, string Pub, string Address) Leader;
            public List<string> Addresses = new();
            public List<string> Commitments = new();
            public List<string> Pubs = new();
            public string Round1Secret = "";
            public Dictionary<string, string> Set => Enumerable.Range(0, Addresses.Count).ToDictionary(i => Addresses[i], i => Commitments[i], StringComparer.Ordinal);
        }

        private Ceremony NewCeremony(int n = 3, int threshold = 2)
        {
            var keys = Enumerable.Range(0, n).Select(_ => NewKey()).OrderBy(k => k.Address, StringComparer.Ordinal).ToList();
            var r1 = Enumerable.Range(1, n).Select(i => FrostNative.DKGRound1Generate((ushort)i, (ushort)n, (ushort)threshold)).ToList();
            Assert.All(r1, r => Assert.Equal(FrostNative.SUCCESS, r.Item3));
            return new Ceremony
            {
                Leader = NewKey(), Addresses = keys.Select(k => k.Address).ToList(), Pubs = keys.Select(k => k.Pub).ToList(),
                Commitments = r1.Select(r => r.Item1).ToList(), Round1Secret = r1[0].Item2,
            };
        }

        /// <summary>This node's session of <paramref name="c"/>; twins made from one ceremony hold the same Round 1.</summary>
        private DKGSession Open(Ceremony c)
        {
            Globals.ValidatorAddress = c.Addresses[0];
            Globals.IsChainSynced = false;
            var session = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc", LeaderAddress = c.Leader.Address, LeaderSigned = true,
                StartTimestamp = _now, LastProgressTimestamp = _now,
                ParticipantAddresses = new List<string>(c.Addresses), RequiredThreshold = 67, MyParticipantIndex = 1, Round1SecretPackage = c.Round1Secret,
                ParticipantKeys = new ConcurrentDictionary<string, string>(Enumerable.Range(0, c.Addresses.Count).ToDictionary(i => c.Addresses[i], i => c.Pubs[i])),
            };
            session.Round1Commitments.TryAdd(c.Addresses[0], c.Commitments[0]);
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            _sessions.Add(session.SessionId);
            return session;
        }

        private static string Sign(Ceremony c, DKGSession session, string tag, string body) =>
            VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.ContentMessage(tag, session.SessionId, body), c.Leader.Key, c.Leader.Pub);

        /// <summary>The origins: each read is counted, in flight and in all, and answered by <paramref name="answer"/> (null: 404).</summary>
        private sealed class Origins
        {
            public readonly ConcurrentDictionary<string, int> Asked = new(StringComparer.Ordinal);
            public readonly ConcurrentDictionary<string, int> InFlight = new(StringComparer.Ordinal);
            public readonly ConcurrentDictionary<string, int> PeakPerOrigin = new(StringComparer.Ordinal);
            private int _inFlight;
            public int Peak;
            public int AskedOf(string origin) => Asked.TryGetValue(origin, out var n) ? n : 0;

            public Origins(List<string> addresses, Func<string, string, Task<string?>> answer)
            {
                FrostRound2Delivery.OriginIpForTests = a => addresses.Contains(a) ? $"origin-{addresses.IndexOf(a)}" : null;
                FrostRound2Delivery.PullHttpForTests = new HttpClient(new Handler(async (request, cancel) =>
                {
                    var origin = addresses[int.Parse(request.RequestUri!.Host.Substring("origin-".Length))];
                    var sessionId = request.RequestUri.AbsolutePath.Split('/').Last();
                    Asked.AddOrUpdate(origin, 1, (_, n) => n + 1);
                    var mine = InFlight.AddOrUpdate(origin, 1, (_, n) => n + 1);
                    PeakPerOrigin.AddOrUpdate(origin, mine, (_, n) => Math.Max(n, mine));
                    var all = Interlocked.Increment(ref _inFlight);
                    int seen;
                    while ((seen = Peak) < all && Interlocked.CompareExchange(ref Peak, all, seen) != seen) { }
                    try
                    {
                        var reply = answer(origin, sessionId);
                        if (await Task.WhenAny(reply, Task.Delay(Timeout.Infinite, cancel)) != reply) throw new OperationCanceledException(cancel);
                        var commitment = await reply;
                        if (commitment == null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, SessionId = sessionId, Commitments = new Dictionary<string, string> { [origin] = commitment } })),
                        };
                    }
                    finally
                    {
                        InFlight.AddOrUpdate(origin, 0, (_, n) => n - 1);
                        Interlocked.Decrement(ref _inFlight);
                    }
                }));
            }
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _answer;
            public Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) => _answer = answer;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _answer(request, cancellationToken);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACloseProtectsOnlyTheLocalPartOfAnOriginRead(bool signing)
        {
            Globals.ValidatorAddress = "local";
            Task<string?> Pull() => signing
                ? FrostRound2Delivery.PullSigningNonceAsync("origin", "session", "local", CancellationToken.None)
                : FrostRound2Delivery.PullDkgCommitmentAsync("origin", "session", CancellationToken.None);

            var lookups = new List<int>();
            FrostRound2Delivery.OriginIpForTests = _ =>
            {
                lookups.Add(DbBackgroundWork.InsideForTests);
                return DbBackgroundWork.CloseRequested ? null : "origin";
            };
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = new HttpClient(new Handler(async (_, cancel) =>
            {
                sent.TrySetResult();
                await _stopStalling.Task.WaitAsync(cancel);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            FrostRound2Delivery.PullHttpForTests = client;

            using (DbBackgroundWork.BeginClose())
            {
                Assert.Null(await Pull());
                Assert.Empty(lookups);
                Assert.False(sent.Task.IsCompleted);
            }

            var pull = Pull();
            try
            {
                await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, Assert.Single(lookups));
                using var close = DbBackgroundWork.BeginClose(TimeSpan.Zero, out var left);
                Assert.Equal(0, left);
                Assert.False(pull.IsCompleted);
            }
            finally
            {
                _stopStalling.TrySetResult();
            }
            Assert.Null(await pull);
        }

        private sealed record Answer(HttpStatusCode Status, string Text, long SentAtMs, long Ms);

        private static async Task<Answer> Post(HttpClient client, Stopwatch clock, DKGSession session, string body, string? signature, bool manifest)
        {
            var sentAt = clock.ElapsedMilliseconds;
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/frost/dkg/round2/{session.SessionId}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (signature != null) request.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.ContentSignatureHeader, signature);
            if (manifest) request.Headers.TryAddWithoutValidation(FrostRound2Delivery.FormHeader, FrostRound2Delivery.ManifestForm);
            var response = await client.SendAsync(request);
            return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(), sentAt, clock.ElapsedMilliseconds - sentAt);
        }

        private static string[]? NeedOf(Answer a) => a.Status == HttpStatusCode.Conflict ? JObject.Parse(a.Text)[FrostRound2Delivery.NeedField]?.ToObject<string[]>() : null;
        private static string? SharesOf(Answer a) => a.Status == HttpStatusCode.OK ? (string?)JObject.Parse(a.Text)["GeneratedShares"] : null;

        private TestServer Server(out HttpClient client)
        {
            var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            client = server.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(3);
            return server;
        }

        [Fact]
        public async Task AManifestStillBeingAssembledWhenTheCeremonyFinishes_GetsTheSettledAnswer()
        {
            var c = NewCeremony();
            var session = Open(c);
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = new Origins(c.Addresses, async (_, _) =>
            {
                reading.TrySetResult();
                await _stopStalling.Task;
                return null;
            });
            using var server = Server(out var client);
            var clock = Stopwatch.StartNew();
            var manifest = FrostRound2Delivery.Build(c.Set, Array.Empty<string>());
            var pending = Post(client, clock, session, manifest, Sign(c, session, FrostRound2Delivery.ManifestTag, manifest), manifest: true);
            try
            {
                await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var whole = JsonConvert.SerializeObject(c.Set);
                var made = await Post(client, clock, session, whole, Sign(c, session, "ROUND2", whole), manifest: false);
                Assert.Equal(HttpStatusCode.OK, made.Status);
                Assert.True(FrostSessionStorage.FinishDkg(session));
            }
            finally { _stopStalling.TrySetResult(); }

            var answer = await pending;
            Assert.Equal(HttpStatusCode.Conflict, answer.Status);
            Assert.Equal(FrostCeremonyPostAuth.Settled, (string?)JObject.Parse(answer.Text)["Message"]);
            Assert.Equal(0, session.Round2Reads.HeldForTests);
        }

        /// <summary>
        /// Copies of the leader's shared manifest (no commitment carried) being assembled while one origin does not answer.
        /// Production timings: 10 s an origin, 12 s in all, the route's 30 s for the gate. The leader's whole set, sent while
        /// four copies are being assembled, is taken at once; the copies add no read of the origin that does not answer, and
        /// end with the Round 2 that was made.
        /// </summary>
        [Fact]
        public async Task Copies_of_the_shared_manifest_being_assembled_do_not_keep_the_leaders_whole_set_waiting()
        {
            var c = NewCeremony();
            var session = Open(c);
            var withholder = c.Addresses[2];
            var origins = new Origins(c.Addresses, async (origin, _) =>
            {
                if (origin == withholder) await _stopStalling.Task;
                return c.Commitments[c.Addresses.IndexOf(origin)];
            });
            var shared = FrostRound2Delivery.Build(c.Set, Array.Empty<string>());
            var sharedSignature = Sign(c, session, FrostRound2Delivery.ManifestTag, shared);
            var wholeSet = JsonConvert.SerializeObject(c.Set);
            var wholeSetSignature = Sign(c, session, "ROUND2", wholeSet);

            using var server = Server(out var client);
            var clock = Stopwatch.StartNew();
            var copies = new List<Task<Answer>> { Post(client, clock, session, shared, sharedSignature, manifest: true) };
            await Task.Delay(1_000);
            copies.AddRange(Enumerable.Range(0, 3).Select(_ => Post(client, clock, session, shared, sharedSignature, manifest: true)));
            await Task.Delay(1_000);

            var leaders = await Post(client, clock, session, wholeSet, wholeSetSignature, manifest: false);
            _out.WriteLine($"leader's whole set: HTTP {(int)leaders.Status} after {leaders.Ms} ms");
            Assert.True(leaders.Status == HttpStatusCode.OK, leaders.Text);
            Assert.True(leaders.Ms < 5_000, $"{leaders.Ms} ms");
            Assert.False(string.IsNullOrEmpty(session.Round2Secret));

            var answered = await Task.WhenAll(copies);
            foreach (var a in answered) _out.WriteLine($"copy: HTTP {(int)a.Status} after {a.Ms} ms");
            // Each copy ends as any request after Round 2 does: with the shares that were made, never a second Round 2.
            Assert.All(answered, a => Assert.Equal(session.GeneratedSharesJson, SharesOf(a)));
            Assert.Equal(session.GeneratedSharesJson, SharesOf(leaders));
            Assert.Equal(1, origins.AskedOf(withholder));
        }

        /// <summary>
        /// The leader's honest sequence (the shared manifest; one origin not serving; the manifest again carrying its
        /// commitment; the whole set asked again) gives the same answers, reads and state through the route as through a copy
        /// of the route's manifest steps before this change, which assembled with the session's gate held.
        /// </summary>
        [Fact]
        public async Task The_honest_sequence_ends_as_it_did_when_the_set_was_assembled_under_the_gate()
        {
            var c = NewCeremony();
            var routeSession = Open(c);
            var oldSession = Open(c);
            var notServing = c.Addresses[2];
            var origins = new Origins(c.Addresses, (origin, _) => Task.FromResult(origin == notServing ? null : c.Commitments[c.Addresses.IndexOf(origin)]));
            var shared = FrostRound2Delivery.Build(c.Set, Array.Empty<string>());
            var again = FrostRound2Delivery.Build(c.Set, new[] { notServing });
            var wholeSet = JsonConvert.SerializeObject(c.Set);

            using var server = Server(out var client);
            var clock = Stopwatch.StartNew();

            async Task<(List<(HttpStatusCode, string[]?)> Steps, List<Dictionary<string, int>> Reads)> Run(DKGSession s, Func<string, string, bool, Task<Answer>> send)
            {
                var steps = new List<(HttpStatusCode, string[]?)>();
                var reads = new List<Dictionary<string, int>>();
                foreach (var (body, tag, manifest) in new[] { (shared, FrostRound2Delivery.ManifestTag, true), (again, FrostRound2Delivery.ManifestTag, true), (wholeSet, "ROUND2", false) })
                {
                    var before = new Dictionary<string, int>(origins.Asked);
                    var a = await send(body, Sign(c, s, tag, body), manifest);
                    steps.Add((a.Status, NeedOf(a)));
                    reads.Add(origins.Asked.ToDictionary(kv => kv.Key, kv => kv.Value - (before.TryGetValue(kv.Key, out var n) ? n : 0)));
                }
                return (steps, reads);
            }

            var viaRoute = await Run(routeSession, (body, signature, manifest) => Post(client, clock, routeSession, body, signature, manifest));
            var viaOld = await Run(oldSession, (body, signature, manifest) => OldRound2(client, clock, c, oldSession, body, signature, manifest));

            for (var i = 0; i < viaRoute.Steps.Count; i++)
                _out.WriteLine($"step {i}: route {(int)viaRoute.Steps[i].Item1} {string.Join(",", viaRoute.Steps[i].Item2 ?? Array.Empty<string>())}; old {(int)viaOld.Steps[i].Item1} {string.Join(",", viaOld.Steps[i].Item2 ?? Array.Empty<string>())}");
            Assert.Equal(new[] { HttpStatusCode.Conflict, HttpStatusCode.OK, HttpStatusCode.OK }, viaRoute.Steps.Select(s => s.Item1).ToArray());
            Assert.Equal(new[] { notServing }, viaRoute.Steps[0].Item2);
            Assert.Equal(viaOld.Steps.Select(s => (s.Item1, string.Join(",", s.Item2 ?? Array.Empty<string>()))), viaRoute.Steps.Select(s => (s.Item1, string.Join(",", s.Item2 ?? Array.Empty<string>()))));
            for (var i = 0; i < viaRoute.Reads.Count; i++)
                Assert.Equal(viaOld.Reads[i].Where(kv => kv.Value > 0).OrderBy(kv => kv.Key), viaRoute.Reads[i].Where(kv => kv.Value > 0).OrderBy(kv => kv.Key));

            // The same commitments kept, the same Round 2 (made from the same Round 1 secret and set), the same stage.
            Assert.Equal(oldSession.Round1Commitments.OrderBy(kv => kv.Key), routeSession.Round1Commitments.OrderBy(kv => kv.Key));
            Assert.Equal(c.Set.OrderBy(kv => kv.Key), routeSession.Round1Commitments.OrderBy(kv => kv.Key));
            Assert.False(string.IsNullOrEmpty(routeSession.Round2Secret));
            Assert.Equal(oldSession.Round2Secret, routeSession.Round2Secret);
            Assert.Equal(oldSession.Stage, routeSession.Stage);
            Assert.Equal(ShapeOf(oldSession.GeneratedSharesJson), ShapeOf(routeSession.GeneratedSharesJson));
            Assert.Equal(oldSession.SealEphemerals.Keys.OrderBy(k => k), routeSession.SealEphemerals.Keys.OrderBy(k => k));
        }

        /// <summary>The recipients a dealer's sealed shares are for, as the text gives them.</summary>
        private static string ShapeOf(string? shares)
        {
            if (string.IsNullOrEmpty(shares)) return "";
            var token = JToken.Parse(shares);
            return token is JObject o ? string.Join(",", o.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal)) : $"{token.Type}:{token.Count()}";
        }

        /// <summary>
        /// The route's manifest steps as they were before this change, copied: the session's gate taken first and held while
        /// the set is assembled; its stored answer; this node's Round 1 secret; the manifest read; the set assembled with each
        /// origin read for this request alone; the needed answered with nothing kept. The whole set it assembles is then made
        /// into Round 2 by the route's own whole-set steps, which this change does not touch.
        /// </summary>
        private static async Task<Answer> OldRound2(HttpClient client, Stopwatch clock, Ceremony c, DKGSession session, string body, string signature, bool manifest)
        {
            if (!manifest) return await Post(client, clock, session, body, signature, manifest: false);
            var sentAt = clock.ElapsedMilliseconds;
            Answer Answered(HttpStatusCode status, object answer) => new(status, JsonConvert.SerializeObject(answer), sentAt, clock.ElapsedMilliseconds - sentAt);
            Dictionary<string, string> assembled;
            using (var hold = await FrostStartup.HoldGate(session.Gate, TimeSpan.FromSeconds(30)))
            {
                if (hold == null) return Answered(HttpStatusCode.ServiceUnavailable, new { Success = false, Message = "Busy with this session; ask again." });
                if (!string.IsNullOrEmpty(session.Round2Secret) && !string.IsNullOrEmpty(session.GeneratedSharesJson))
                    return Answered(HttpStatusCode.OK, new { Success = true, GeneratedShares = session.GeneratedSharesJson });
                if (string.IsNullOrEmpty(session.Round1SecretPackage)) return Answered(HttpStatusCode.BadRequest, new { Success = false });
                var (parsed, refusal) = FrostRound2Delivery.Parse(body, session.ParticipantAddresses);
                if (parsed == null) return Answered(HttpStatusCode.BadRequest, new { Success = false, Message = refusal });
                List<string> need;
                (assembled, need) = await FrostRound2Delivery.AssembleAsync(parsed,
                    member => member == Globals.ValidatorAddress && session.Round1Commitments.TryGetValue(member, out var own) ? own : null,
                    (member, cancel) => FrostRound2Delivery.PullDkgCommitmentAsync(member, session.SessionId, cancel));
                if (need.Count > 0)
                    return Answered(HttpStatusCode.Conflict, new Dictionary<string, object> { ["Success"] = false, [FrostRound2Delivery.NeedField] = need });
            }
            var set = JsonConvert.SerializeObject(assembled);
            return await Post(client, clock, session, set, Sign(c, session, "ROUND2", set), manifest: false);
        }

        /// <summary>
        /// While a copy of the shared manifest is being assembled and an origin it needs does not answer, complete sets
        /// arrive at once (the leader's manifest again, carrying that origin's commitment, twice, and its whole set; the two
        /// manifests take the other origin's commitment from the copy's read): all are answered at once, and Round 2 is made
        /// once (the sealing keys are new each time it is made, so a second one would give other shares).
        /// </summary>
        [Fact]
        public async Task Two_complete_sets_arriving_while_a_copy_is_assembled_are_answered_at_once_and_Round2_is_made_once()
        {
            var c = NewCeremony();
            var session = Open(c);
            var withholder = c.Addresses[2];
            var origins = new Origins(c.Addresses, async (origin, _) =>
            {
                if (origin == withholder) await _stopStalling.Task;
                else await Task.Delay(300);
                return c.Commitments[c.Addresses.IndexOf(origin)];
            });
            var shared = FrostRound2Delivery.Build(c.Set, Array.Empty<string>());
            var again = FrostRound2Delivery.Build(c.Set, new[] { withholder });
            var wholeSet = JsonConvert.SerializeObject(c.Set);

            using var server = Server(out var client);
            var clock = Stopwatch.StartNew();
            var copy = Post(client, clock, session, shared, Sign(c, session, FrostRound2Delivery.ManifestTag, shared), manifest: true);
            await Task.Delay(1_000);
            var complete = await Task.WhenAll(
                Post(client, clock, session, again, Sign(c, session, FrostRound2Delivery.ManifestTag, again), manifest: true),
                Post(client, clock, session, again, Sign(c, session, FrostRound2Delivery.ManifestTag, again), manifest: true),
                Post(client, clock, session, wholeSet, Sign(c, session, "ROUND2", wholeSet), manifest: false));

            foreach (var a in complete) _out.WriteLine($"complete set: HTTP {(int)a.Status} after {a.Ms} ms: {JObject.Parse(a.Text)["Message"]}");
            Assert.All(complete, a => Assert.True(a.Status == HttpStatusCode.OK, a.Text));
            Assert.All(complete, a => Assert.True(a.Ms < 3_000, $"{a.Ms} ms"));
            Assert.False(string.IsNullOrEmpty(session.GeneratedSharesJson));
            Assert.All(complete, a => Assert.Equal(session.GeneratedSharesJson, SharesOf(a)));
            Assert.Single(complete, a => (string?)JObject.Parse(a.Text)["Message"] != "Round 2 shares were generated before");
            Assert.Equal(FrostSessionStorage.DkgStage.Round2, session.Stage);

            var copied = await copy;
            Assert.Equal(session.GeneratedSharesJson, SharesOf(copied));
        }

        /// <summary>
        /// Six copies of the shared manifest, sent while the first is being assembled and an origin it needs does not answer,
        /// read neither origin again: each is read once, by the first, and every copy ends when that read does, together, not
        /// one after another.
        /// </summary>
        [Fact]
        public async Task Copies_of_a_manifest_being_assembled_add_no_origin_reads_and_wait_on_none_of_each_other()
        {
            FrostRound2Delivery.PerOriginWait = TimeSpan.FromSeconds(2);
            FrostRound2Delivery.PullBudget = TimeSpan.FromSeconds(3);
            var c = NewCeremony();
            var session = Open(c);
            var withholder = c.Addresses[2];
            var origins = new Origins(c.Addresses, async (origin, _) =>
            {
                if (origin == withholder) await _stopStalling.Task;
                return c.Commitments[c.Addresses.IndexOf(origin)];
            });
            var shared = FrostRound2Delivery.Build(c.Set, Array.Empty<string>());
            var signature = Sign(c, session, FrostRound2Delivery.ManifestTag, shared);

            using var server = Server(out var client);
            var clock = Stopwatch.StartNew();
            var copies = new List<Task<Answer>>();
            for (var i = 0; i < 6; i++)
            {
                copies.Add(Post(client, clock, session, shared, signature, manifest: true));
                await Task.Delay(100);
            }
            var answered = await Task.WhenAll(copies);

            foreach (var a in answered) _out.WriteLine($"copy sent at {a.SentAtMs} ms: HTTP {(int)a.Status} after {a.Ms} ms");
            Assert.All(answered, a => Assert.Equal(new[] { withholder }, NeedOf(a)));
            Assert.Equal(1, origins.AskedOf(withholder));
            Assert.Equal(1, origins.AskedOf(c.Addresses[1]));
            Assert.True(answered.Max(a => a.SentAtMs + a.Ms) < 3_000, $"last answered at {answered.Max(a => a.SentAtMs + a.Ms)} ms");
            Assert.True(string.IsNullOrEmpty(session.Round2Secret));
            Assert.Equal(new[] { c.Addresses[0] }, session.Round1Commitments.Keys.ToArray()); // nothing kept
        }

        /// <summary>
        /// A ceremony of 40 in which no origin answers, and two different manifests assembled at once, which together need
        /// 39 origins read: the session has at most FrostRound2Delivery.MaxReadsInFlightPerSession (32) reads in flight and
        /// never two of one origin, and both are answered within one pull budget.
        /// </summary>
        [Fact]
        public async Task A_session_has_at_most_its_bound_of_origin_reads_in_flight_however_many_manifests_are_assembled()
        {
            Assert.Equal(32, FrostRound2Delivery.MaxReadsInFlightPerSession);
            FrostRound2Delivery.PerOriginWait = TimeSpan.FromMilliseconds(1_500);
            FrostRound2Delivery.PullBudget = TimeSpan.FromSeconds(2);
            var addresses = Enumerable.Range(0, 40).Select(i => $"xMember{i:D2}").ToList();
            var set = addresses.ToDictionary(a => a, a => $"{{\"commitment-of\":\"{a}\"}}", StringComparer.Ordinal);
            Globals.ValidatorAddress = addresses[0];
            Globals.IsChainSynced = false;
            var session = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc", LeaderAddress = "xLeader", StartTimestamp = _now, LastProgressTimestamp = _now,
                ParticipantAddresses = new List<string>(addresses), RequiredThreshold = 67, MyParticipantIndex = 1, Round1SecretPackage = "round1-secret",
            };
            session.Round1Commitments.TryAdd(addresses[0], set[addresses[0]]);
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            _sessions.Add(session.SessionId);
            var origins = new Origins(addresses, async (_, _) => { await _stopStalling.Task; return null; });
            var carriesNone = FrostRound2Delivery.Build(set, Array.Empty<string>());
            var carriesTwenty = FrostRound2Delivery.Build(set, addresses.Skip(1).Take(20));

            using var server = Server(out var client);
            var clock = Stopwatch.StartNew();
            var answered = await Task.WhenAll(
                Post(client, clock, session, carriesNone, null, manifest: true),
                Post(client, clock, session, carriesTwenty, null, manifest: true));

            foreach (var a in answered) _out.WriteLine($"HTTP {(int)a.Status} after {a.Ms} ms, needs {NeedOf(a)?.Length}");
            _out.WriteLine($"reads in flight at most {origins.Peak}; of one origin at most {origins.PeakPerOrigin.Values.Max()}");
            Assert.Equal(39, NeedOf(answered[0])!.Length);
            Assert.Equal(19, NeedOf(answered[1])!.Length);
            Assert.Equal(FrostRound2Delivery.MaxReadsInFlightPerSession, origins.Peak);
            Assert.Equal(1, origins.PeakPerOrigin.Values.Max());
            Assert.All(answered, a => Assert.True(a.Ms < 3_000, $"{a.Ms} ms"));
        }

        /// <summary>
        /// More origins than one request reads at once do not answer: the honest exchange (the shared manifest, then the
        /// manifest again carrying what was needed) ends as it did when each read ended with its request. The reads still
        /// in flight when the first request is answered are stopped, so the manifest sent again reads the origins that do
        /// answer at once instead of waiting for room behind them.
        /// </summary>
        [Fact]
        public async Task Reads_left_in_flight_when_a_request_is_answered_are_stopped_and_hold_no_room_for_the_next()
        {
            FrostRound2Delivery.PerOriginWait = TimeSpan.FromSeconds(3);
            FrostRound2Delivery.PullBudget = TimeSpan.FromMilliseconds(3_500);
            const int n = 70;
            var threshold = FrostDkgAttestation.CeremonyThreshold(n, 67, null);
            var keys = Enumerable.Range(0, n).Select(_ => NewKey()).OrderBy(k => k.Address, StringComparer.Ordinal).ToList();
            var r1 = Enumerable.Range(1, n).Select(i => FrostNative.DKGRound1Generate((ushort)i, (ushort)n, (ushort)threshold)).ToList();
            Assert.All(r1, r => Assert.Equal(FrostNative.SUCCESS, r.Item3));
            var c = new Ceremony
            {
                Leader = NewKey(), Addresses = keys.Select(k => k.Address).ToList(), Pubs = keys.Select(k => k.Pub).ToList(),
                Commitments = r1.Select(r => r.Item1).ToList(), Round1Secret = r1[0].Item2,
            };
            var session = Open(c);
            // The first five others answer; the 64 after them do not, so a second round of 32 reads is in flight when the
            // first request's time runs out.
            var answering = c.Addresses.Skip(1).Take(5).ToHashSet();
            var origins = new Origins(c.Addresses, async (origin, _) =>
            {
                if (!answering.Contains(origin)) await _stopStalling.Task;
                return c.Commitments[c.Addresses.IndexOf(origin)];
            });
            var shared = FrostRound2Delivery.Build(c.Set, Array.Empty<string>());

            using var server = Server(out var client);
            var clock = Stopwatch.StartNew();
            var first = await Post(client, clock, session, shared, Sign(c, session, FrostRound2Delivery.ManifestTag, shared), manifest: true);
            var need = NeedOf(first);
            _out.WriteLine($"shared manifest: HTTP {(int)first.Status} after {first.Ms} ms, needs {need?.Length}");
            Assert.Equal(HttpStatusCode.Conflict, first.Status);
            Assert.Equal(c.Addresses.Skip(6).OrderBy(a => a, StringComparer.Ordinal), need!);

            var again = FrostRound2Delivery.Build(c.Set, need!);
            var second = await Post(client, clock, session, again, Sign(c, session, FrostRound2Delivery.ManifestTag, again), manifest: true);
            _out.WriteLine($"manifest again: HTTP {(int)second.Status} after {second.Ms} ms; reads in flight at most {origins.Peak}");
            Assert.True(second.Status == HttpStatusCode.OK, second.Text);
            Assert.True(second.Ms < 1_500, $"{second.Ms} ms");
            Assert.Equal(c.Set.OrderBy(kv => kv.Key), session.Round1Commitments.OrderBy(kv => kv.Key));
            Assert.True(origins.Peak <= FrostRound2Delivery.MaxReadsInFlightPerSession, $"{origins.Peak}");
        }

        private static readonly string Commitment = "{\"commitment\":1}";
        private static readonly string CommitmentHash = FrostRound2Delivery.Hash(Commitment);

        /// <summary>One caller giving up its wait leaves the read to the caller that still waits for it.</summary>
        [Fact]
        public async Task A_caller_that_stops_waiting_does_not_stop_a_read_another_waits_for()
        {
            var reads = new FrostRound2Delivery.SessionReads();
            var pulls = 0;
            var readCancelled = false;
            async Task<string?> Pull(CancellationToken cancel)
            {
                Interlocked.Increment(ref pulls);
                try { await Task.Delay(300, cancel); } catch (OperationCanceledException) { readCancelled = true; throw; }
                return Commitment;
            }
            using var assembling = reads.Assembling();
            using var leaves = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            var leaving = reads.ReadAsync("xMember", CommitmentHash, Pull, TimeSpan.FromSeconds(10), leaves.Token);
            var staying = reads.ReadAsync("xMember", CommitmentHash, Pull, TimeSpan.FromSeconds(10), CancellationToken.None);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);
            Assert.Equal(Commitment, await staying);
            Assert.Equal(1, pulls);
            Assert.False(readCancelled);
        }

        /// <summary>
        /// A read nobody waits for any more is stopped and gives its room back: with every one of the session's places taken
        /// by reads whose callers left, another origin is read at once.
        /// </summary>
        [Fact]
        public async Task A_read_nobody_waits_for_is_stopped_and_gives_back_its_room()
        {
            var reads = new FrostRound2Delivery.SessionReads();
            var stopped = 0;
            async Task<string?> Stalls(CancellationToken cancel)
            {
                try { await Task.Delay(Timeout.Infinite, cancel); } catch (OperationCanceledException) { Interlocked.Increment(ref stopped); throw; }
                return null;
            }
            using (reads.Assembling())
            {
                using var leave = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                var left = Enumerable.Range(0, FrostRound2Delivery.MaxReadsInFlightPerSession)
                    .Select(i => reads.ReadAsync($"xStalls{i:D2}", CommitmentHash, Stalls, TimeSpan.FromSeconds(30), leave.Token)).ToList();
                foreach (var t in left) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t);

                var clock = Stopwatch.StartNew();
                var read = await reads.ReadAsync("xAnswers", CommitmentHash, _ => Task.FromResult<string?>(Commitment), TimeSpan.FromSeconds(30), CancellationToken.None);
                Assert.Equal(Commitment, read);
                Assert.True(clock.ElapsedMilliseconds < 2_000, $"{clock.ElapsedMilliseconds} ms");
            }
            Assert.Equal(FrostRound2Delivery.MaxReadsInFlightPerSession, stopped);
            Assert.Equal(0, reads.HeldForTests);
        }

        /// <summary>
        /// While requests are being assembled, a commitment read and found to match is used again without another read, and a
        /// read that got nothing (or the wrong text) is read again; once none is being assembled, nothing is held.
        /// </summary>
        [Fact]
        public async Task A_matching_read_is_used_again_while_assembling_a_read_that_got_nothing_is_read_again_and_nothing_is_held_after()
        {
            var reads = new FrostRound2Delivery.SessionReads();
            var answers = new Queue<string?>(new[] { null, "{\"commitment\":2}", Commitment });
            var pulls = 0;
            Task<string?> Pull(CancellationToken _) { pulls++; return Task.FromResult(answers.Dequeue()); }
            var wait = TimeSpan.FromSeconds(10);

            using (reads.Assembling())
            {
                Assert.Null(await reads.ReadAsync("xMember", CommitmentHash, Pull, wait, CancellationToken.None));     // nothing
                Assert.Null(await reads.ReadAsync("xMember", CommitmentHash, Pull, wait, CancellationToken.None));     // the wrong text
                Assert.Equal(Commitment, await reads.ReadAsync("xMember", CommitmentHash, Pull, wait, CancellationToken.None));
                Assert.Equal(Commitment, await reads.ReadAsync("xMember", CommitmentHash, Pull, wait, CancellationToken.None)); // used again
                Assert.Equal(3, pulls);
                Assert.Equal(1, reads.HeldForTests);
            }
            Assert.Equal(0, reads.HeldForTests);
            Assert.Null(await reads.ReadAsync("xMember", CommitmentHash, _ => { pulls++; return Task.FromResult<string?>(null); }, wait, CancellationToken.None));
            Assert.Equal(4, pulls);
            Assert.Equal(0, reads.HeldForTests);
        }
    }
}
