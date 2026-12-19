using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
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
    /// The FROST port's budgets for a ceremony a leader may run for nothing: a held key ceremony's large Round 2 set and
    /// share batch are found signed by their leader in headers before they are read, refused unread from anyone else, and
    /// held to what the ceremony needs; a signer's checks for a held session are counted by the session whether they verify
    /// or not; and the start and backup routes count their checks with their sender's own source. Driven through the FROST
    /// server's body limits (FrostRequestBodyLimits.Bound, ahead of every route), its routes on a test server, and the
    /// leader's FrostMPCService.CoordinateShareDistribution.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private const string ValidatorIp = "198.51.100.1";
        private readonly TaskCompletionSource _postsServed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Task> _postsInProgress = new();

        /// <summary>
        /// A key ceremony held here, its leader's start signed in full, with <paramref name="participants"/> participants (this
        /// validator one of them): its commitment set is as long as they make it.
        /// </summary>
        private DKGSession HeldCeremony(int participants)
        {
            var id = FrostDkgLeaderAuth.NewSessionId(Leader.Address);
            var addresses = Enumerable.Range(0, participants - 1).Select(i => $"xParticipant{i:D4}{Guid.NewGuid():N}").Append(Globals.ValidatorAddress).ToList();
            var session = new DKGSession
            {
                SessionId = id, SmartContractUID = FrostDkgAttestation.NewContractUid(Leader.Address), LeaderAddress = Leader.Address,
                ParticipantAddresses = addresses, RequiredThreshold = 51, LeaderSigned = true, StartRemoteIp = StartedFrom, SourceIp = StartedFrom,
                StartTimestamp = TimeUtil.GetTime(), LastProgressTimestamp = TimeUtil.GetTime(),
            };
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(id, session));
            _opened.Add(id);
            return session;
        }

        /// <summary>The headers the leader's node signs for a post (FrostCeremonyPostAuth.Add, as CoordinateShareDistribution calls it).</summary>
        private static Dictionary<string, string> PostHeaders(string step, string sessionId, V signer, string? receiver = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "http://x/");
            FrostCeremonyPostAuth.Add(request, step, sessionId, receiver ?? Globals.ValidatorAddress, FrostRequestBodyLimits.SmallBodyBytes + 1, m => SignedBy(signer, m));
            return request.Headers.ToDictionary(h => h.Key, h => h.Value.Single());
        }

        /// <summary>
        /// Sends a post with a body of <paramref name="bytes"/> from <paramref name="ip"/>, on a connection placed as the
        /// running server places it: its status when it was answered at once, null while its body is being read (its route
        /// holds it until <see cref="_postsServed"/>, as a body sent slowly is held). <paramref name="read"/> says whether the
        /// route read any of it.
        /// </summary>
        private int? Post(FrostConnectionLimits limits, string ip, string path, int bytes, IDictionary<string, string>? headers, out bool[] read, bool hold = true)
        {
            var context = new DefaultHttpContext();
            var place = limits.TryAdmit(IPAddress.Parse(ip));
            Assert.NotNull(place);
            context.Features.Set(place!);
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            context.Request.Method = "POST";
            context.Request.Path = path;
            context.Request.ContentLength = bytes;
            context.Request.Body = new MemoryStream(new byte[bytes]);
            foreach (var h in headers ?? new Dictionary<string, string>()) context.Request.Headers[h.Key] = h.Value;
            var wasRead = read = new bool[1];
            var request = FrostRequestBodyLimits.Bound(context, async () =>
            {
                wasRead[0] = true;
                var buffer = new byte[FrostRequestBodyLimits.SmallBodyBytes];
                while (await context.Request.Body.ReadAsync(buffer) > 0) { }
                if (hold) await _postsServed.Task;
            });
            if (request.IsCompleted)
            {
                place!.Dispose();
                return context.Response.StatusCode;
            }
            _postsInProgress.Add(request.ContinueWith(_ => place!.Dispose()));
            return null;
        }

        private int? Post(FrostConnectionLimits limits, string ip, string path, int bytes, IDictionary<string, string>? headers = null) =>
            Post(limits, ip, path, bytes, headers, out _);

        private void ServePosts()
        {
            _postsServed.TrySetResult();
            Task.WhenAll(_postsInProgress).GetAwaiter().GetResult();
        }

        private static FrostConnectionLimits OneValidator()
        {
            var limits = new FrostConnectionLimits(() => new[] { ValidatorIp });
            limits.ReadValidators();
            return limits;
        }

        /// <summary>
        /// A held ceremony of 160 participants (a commitment set of about 2 MB). Bodies of that size sent slowly from three
        /// networks, without headers, hold the room every caller that is not a validator shares, as before. A body from anyone
        /// but the leader whose headers are signed by another key, or by the leader for another validator, is refused before
        /// any of it is read and counted with its network; the leader's own set, signed in its headers, is read in its
        /// ceremony's room while that shared room is full. A copy of its headers is refused while the set is read and after.
        /// </summary>
        [Theory]
        [InlineData("round2", FrostCeremonyPostAuth.Round2Step)]
        [InlineData("shares", FrostCeremonyPostAuth.SharesStep)]
        public async Task TrickledCeremonyBodiesFromANonLeader_AreRefusedUnread_AndTheLeadersSignedBodyIsRead(string route, string step)
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var limits = OneValidator();
            var session = HeldCeremony(160);
            var path = $"/frost/dkg/{route}/{session.SessionId}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            Assert.True(body > 4 * FrostRequestBodyLimits.SmallBodyBytes, $"{body}");
            var leaders = PostHeaders(step, session.SessionId, Leader);
            try
            {
                // Without headers, counted in the room callers that are not validators share, as before: full after a few dozen.
                int? last = null;
                for (var n = 0; n < 16 && last != StatusCodes.Status503ServiceUnavailable; n++)
                    for (var i = 0; i < FrostConnectionLimits.PerOtherSource && last != StatusCodes.Status503ServiceUnavailable; i++)
                        last = Post(limits, $"203.0.{n}.{i + 1}", path, body);
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, last);

                // Signed by another key: refused before any of it is read, and counted with the sender's network.
                Assert.Equal(StatusCodes.Status403Forbidden, Post(limits, "203.0.9.1", path, body, PostHeaders(step, session.SessionId, Unfunded), out var junkRead));
                Assert.False(junkRead[0]);
                var junkNetwork = new FrostSignatureChecks.Source("net:" + RemoteIp.Group(IPAddress.Parse("203.0.9.1")), Shared: false);
                for (var i = 1; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(StatusCodes.Status403Forbidden, Post(limits, "203.0.9.2", path, body, PostHeaders(step, session.SessionId, Unfunded)));
                Assert.Null(FrostSignatureChecks.TryReserve(junkNetwork));
                // The leader's own headers for another validator: refused unread as well.
                Assert.Equal(StatusCodes.Status403Forbidden, Post(limits, "203.0.10.1", path, body, PostHeaders(step, session.SessionId, Leader, receiver: "xAnotherValidator"), out var elsewhereRead));
                Assert.False(elsewhereRead[0]);

                // The leader's own set, signed for this validator: read, while the shared room is full.
                Assert.Null(Post(limits, "192.0.2.7", path, body, leaders, out var leaderRead));
                Assert.True(leaderRead[0]);
                // A copy of its headers, from another network, while it is read and after: refused unread.
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, Post(limits, "198.18.0.1", path, body, leaders, out var copyRead));
                Assert.False(copyRead[0]);
            }
            finally { ServePosts(); }
            Assert.Equal(StatusCodes.Status409Conflict, Post(limits, "198.18.0.2", path, body, leaders, out var replayRead, hold: false));
            Assert.False(replayRead[0]);
            Assert.Equal(0, limits.Bodies.Counted());
        }

        /// <summary>
        /// A ceremony takes from its leader as many large bodies of a step as it needs and no more: Round 2's three forms
        /// asked three times each, a share batch asked three times. Past them the leader's own posts, found signed, are
        /// refused before they are read; one at a time is read, and a post sent again with the same nonce is refused.
        /// </summary>
        [Theory]
        [InlineData("round2", FrostCeremonyPostAuth.Round2Step, FrostCeremonyPostAuth.Round2BodiesPerSession)]
        [InlineData("shares", FrostCeremonyPostAuth.SharesStep, FrostCeremonyPostAuth.ShareBatchesPerSession)]
        public async Task ALeadersOwnBodiesBeyondTheCeremonysNeed_AreRefusedUnread(string route, string step, int need)
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var limits = OneValidator();
            var session = HeldCeremony(160);
            var path = $"/frost/dkg/{route}/{session.SessionId}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);

            // One at a time: a second while the first is read is answered busy, unread.
            try
            {
                Assert.Null(Post(limits, StartedFrom, path, body, PostHeaders(step, session.SessionId, Leader)));
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, Post(limits, StartedFrom, path, body, PostHeaders(step, session.SessionId, Leader), out var secondRead));
                Assert.False(secondRead[0]);
            }
            finally { ServePosts(); }

            for (var i = 1; i < need; i++)
            {
                var status = Post(limits, StartedFrom, path, body, PostHeaders(step, session.SessionId, Leader), out var read, hold: false);
                Assert.True(read[0], $"post {i}: {status}");
            }
            Assert.Equal(StatusCodes.Status429TooManyRequests, Post(limits, StartedFrom, path, body, PostHeaders(step, session.SessionId, Leader), out var pastRead, hold: false));
            Assert.False(pastRead[0]);
            // Another ceremony of the same leader has its own.
            var other = HeldCeremony(160);
            Assert.NotEqual(StatusCodes.Status429TooManyRequests, Post(limits, StartedFrom, $"/frost/dkg/{route}/{other.SessionId}", body, PostHeaders(step, other.SessionId, Leader), out var otherRead, hold: false));
            Assert.True(otherRead[0]);
        }

        /// <summary>
        /// A control, not a test of an attack: the leader's real Round 2 set carrying the post headers, on a connection placed
        /// as an outsider's, is taken by the route as before, and this validator makes its Round 2 from it.
        /// </summary>
        [Fact]
        public async Task ARound2SetCarryingThePostHeaders_IsTakenByTheRouteAsBefore()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            var sorted = session.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal).ToList();
            var minSigners = (ushort)FrostDkgAttestation.CeremonyThreshold(sorted.Count, session.RequiredThreshold, session.RekeyOf);
            var set = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < sorted.Count; i++)
            {
                if (sorted[i] == Globals.ValidatorAddress) { set[sorted[i]] = session.Round1Commitments[sorted[i]]; continue; }
                var (commitment, _, error) = FrostNative.DKGRound1Generate((ushort)(i + 1), (ushort)sorted.Count, minSigners);
                Assert.Equal(FrostNative.SUCCESS, error);
                set[sorted[i]] = commitment;
            }
            var round2 = JsonConvert.SerializeObject(set);
            var limits = OneValidator();
            // A ceremony of four sends a short set; held to the length of a large one, its form is the same.
            Assert.True(round2.Length < FrostRequestBodyLimits.SmallBodyBytes);
            var headers = PostHeaders(FrostCeremonyPostAuth.Round2Step, id, Leader);
            headers[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(Leader, FrostDkgLeaderAuth.ContentMessage("ROUND2", id, round2));
            using var place = limits.TryAdmit(IPAddress.Parse("192.0.2.9"));
            var context = await server.SendAsync(c =>
            {
                c.Features.Set(place!);
                c.Request.Method = "POST";
                c.Request.Path = $"/frost/dkg/round2/{id}";
                c.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.9");
                foreach (var h in headers) c.Request.Headers[h.Key] = h.Value;
                var bytes = System.Text.Encoding.UTF8.GetBytes(round2);
                c.Request.Body = new MemoryStream(bytes);
                c.Request.ContentLength = bytes.Length;
                c.Request.ContentType = "application/json";
            });
            using var reader = new StreamReader(context.Response.Body);
            Assert.True(context.Response.StatusCode == 200, await reader.ReadToEndAsync());
            Assert.False(string.IsNullOrEmpty(session.Round2Secret));
        }

        /// <summary>
        /// The leader's node signs each large Round 2 set and share batch for the validator it is sent to, in headers, afresh
        /// for each try, with the key the ceremony's content is signed by (here the coordinator a web wallet's owner
        /// delegated to); a short one carries none.
        /// </summary>
        [Fact]
        public async Task TheLeadersNode_SignsItsLargeCeremonyPostsInHeaders_AfreshForEachTry()
        {
            await Start();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var uid = FrostDkgAttestation.NewContractUid(Holder.Address);
            var coordinator = FrostCoordinatorKeys.NewFor(uid)!;
            var sessionId = "sid-" + Guid.NewGuid().ToString("N");
            var validators = new[] { "peer-0", "peer-1" }.Select((ip, i) => new VBTCValidator { ValidatorAddress = Signers[i + 1].Address, IPAddress = ip }).ToList();
            var large = validators.ToDictionary(v => v.ValidatorAddress, v => new string('a', FrostRequestBodyLimits.SmallBodyBytes), StringComparer.Ordinal);
            var sent = new ConcurrentBag<(string Host, Dictionary<string, string> Headers)>();
            var tries = 0;
            var prior = FrostMPCService.CeremonyHttpForTests;
            FrostMPCService.CeremonyHttpForTests = new HttpClient(new Handler(request =>
            {
                sent.Add((request.RequestUri!.Host, request.Headers.ToDictionary(h => h.Key, h => h.Value.Single())));
                // The first try to peer-0 is answered busy: asked again.
                var status = request.RequestUri.Host == "peer-0" && Interlocked.Increment(ref tries) == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{\"Success\":false}") });
            }));
            try
            {
                await FrostMPCService.CoordinateShareDistribution(sessionId, validators, large, Holder.Address, new PreSignedLeaderAuth { Coordinator = coordinator },
                    new Dictionary<string, string>());
            }
            finally { FrostMPCService.CeremonyHttpForTests = prior; }

            var toPeer0 = sent.Where(s => s.Host == "peer-0").ToList();
            Assert.Equal(2, toPeer0.Count);
            foreach (var (host, headers) in sent)
            {
                var receiver = validators.Single(v => v.IPAddress == host).ValidatorAddress;
                Assert.Equal(receiver, headers[FrostCeremonyPostAuth.ForHeader]);
                var message = FrostCeremonyPostAuth.Message(FrostCeremonyPostAuth.Round2Step, sessionId, receiver, long.Parse(headers[FrostCeremonyPostAuth.TimestampHeader]), headers[FrostCeremonyPostAuth.NonceHeader]);
                Assert.True(VerifiedXCore.Services.SignatureService.VerifySignature(coordinator.Address, message, headers[FrostCeremonyPostAuth.SignatureHeader]));
            }
            Assert.NotEqual(toPeer0[0].Headers[FrostCeremonyPostAuth.NonceHeader], toPeer0[1].Headers[FrostCeremonyPostAuth.NonceHeader]);

            // A short set carries none.
            sent.Clear();
            FrostMPCService.CeremonyHttpForTests = new HttpClient(new Handler(request =>
            {
                sent.Add((request.RequestUri!.Host, request.Headers.ToDictionary(h => h.Key, h => h.Value.Single())));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Success\":false}") });
            }));
            try
            {
                await FrostMPCService.CoordinateShareDistribution(sessionId + "-short", validators, validators.ToDictionary(v => v.ValidatorAddress, _ => "short", StringComparer.Ordinal),
                    Holder.Address, new PreSignedLeaderAuth { Coordinator = coordinator }, new Dictionary<string, string>());
            }
            finally { FrostMPCService.CeremonyHttpForTests = prior; }
            Assert.All(sent, s => Assert.False(s.Headers.ContainsKey(FrostCeremonyPostAuth.SignatureHeader)));
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _answer;
            public Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) => _answer = answer;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) => _answer(request);
        }

        /// <summary>
        /// The session's leader reads its result, each read signed afresh (two signatures each: the read's and the one naming
        /// this validator). Polling every 2 s is 30 reads a minute: they and half again are answered. Past the session's count
        /// of the leader's checks, which keeps those that verify, its next read is refused unchecked; its read of another
        /// ceremony is answered; bad reads naming it from another network use none of that count; and a minute on it is read again.
        /// </summary>
        [Fact]
        public async Task AFundedLeadersVerifiedReadFlood_IsCountedAndCapped_And2SecondPollingWithMarginPasses()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            var otherId = (await StartedCeremony(server)).SessionId;
            Action<IHeaderDictionary> LeadersRead(string session, long at) => h =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, "http://x/");
                FrostReadAuth.Sign(request, FrostReadAuth.DkgResult, session, Leader.Address, m => SignedBy(Leader, m), Globals.ValidatorAddress);
                foreach (var header in request.Headers) h[header.Key] = header.Value.Single();
                // Each read at a time of its own: no two are the same check.
                var t = at;
                h[FrostReadAuth.TimestampHeader] = t.ToString();
                h[FrostReadAuth.SignatureHeader] = SignedBy(Leader, FrostReadAuth.Message(FrostReadAuth.DkgResult, session, Leader.Address, t));
                h[FrostReadAuth.ReceiverSignatureHeader] = SignedBy(Leader, FrostReadAuth.ReceiverMessage(FrostReadAuth.DkgResult, session, Leader.Address, t, Globals.ValidatorAddress, h[FrostReadAuth.NonceHeader].ToString()));
            };
            var now = TimeUtil.GetTime();
            var polls = 60 / 2;
            var answered = FrostSignatureChecks.ChecksPerSessionSignerAMinute / 2;
            Assert.True(answered >= polls * 3 / 2, $"{answered} reads a minute for {polls} polls");
            for (var i = 0; i < answered; i++)
            {
                var (status, body) = await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{id}", LeadersRead(id, now - i));
                Assert.True(status == HttpStatusCode.Accepted, $"read {i}: {status} {body}");
            }
            var past = await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{id}", LeadersRead(id, now - answered));
            Assert.Equal(HttpStatusCode.TooManyRequests, past.Status);
            Assert.Contains(FrostSignatureChecks.Busy, past.Body);
            Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{otherId}", LeadersRead(otherId, now))).Status);

            checks.Now += 60_000;
            // Bad reads naming the leader, from another network: counted there, and none of the leader's count is used.
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Junk, "GET", $"/frost/dkg/result/{id}", h =>
                {
                    var t = now - i;
                    h[FrostReadAuth.CallerHeader] = Leader.Address; h[FrostReadAuth.TimestampHeader] = t.ToString();
                    h[FrostReadAuth.SignatureHeader] = SignedBy(Unfunded, FrostReadAuth.Message(FrostReadAuth.DkgResult, id, Leader.Address, t));
                    h["Sec-Fetch-Site"] = "cross-site";
                })).Status);
            for (var i = 0; i < answered; i++)
                Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{id}", LeadersRead(id, now - answered - 1 - i))).Status);
        }

        /// <summary>
        /// A copy of a signature the leader made, which verifies, sent again and again from another network (a participant
        /// replaying the leader's batch for it to another validator): each copy is taken unchecked once the first verified,
        /// so none uses the leader's count for the session, and the leader's own next post is still checked and taken.
        /// </summary>
        [Fact]
        public async Task CopiesOfTheLeadersVerifiedSignature_DoNotUseItsCountForTheSession()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            var t = TimeUtil.GetTime();
            var forAnother = JsonConvert.SerializeObject(new { LeaderAddress = Leader.Address, Timestamp = t, LeaderSignature = SignedBy(Leader, $"{id}.{Leader.Address}.{t}"), Recipient = Signers[2].Address });
            var signature = SignedBy(Leader, FrostDkgLeaderAuth.ContentMessage("SHARES", id, forAnother));
            for (var i = 0; i < 2 * FrostSignatureChecks.ChecksPerSessionSignerAMinute; i++)
            {
                var (status, body) = await SendFrom(server, Junk, "POST", $"/frost/dkg/shares/{id}", h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = signature, forAnother);
                Assert.True(status == HttpStatusCode.Conflict, $"copy {i}: {status} {body}");
            }
            var own = JsonConvert.SerializeObject(new { LeaderAddress = Leader.Address, Timestamp = t, LeaderSignature = SignedBy(Leader, $"{id}.{Leader.Address}.{t}"), Recipient = Signers[3].Address });
            var (ownStatus, ownBody) = await SendFrom(server, StartedFrom, "POST", $"/frost/dkg/shares/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(Leader, FrostDkgLeaderAuth.ContentMessage("SHARES", id, own)), own);
            Assert.True(ownStatus == HttpStatusCode.Conflict, $"{ownStatus} {ownBody}"); // checked, and past its signature
            Assert.DoesNotContain(FrostSignatureChecks.Busy, ownBody);
        }

        /// <summary>
        /// The start and backup routes count their checks with their sender's own source: bad signatures from one network are
        /// refused unchecked past that network's count, and an honest creation's start, a withdrawal's signing start, an
        /// owner's backup and a recovery request from another network are still checked and pass, with the count every other
        /// network shares used and the junk network refused.
        /// </summary>
        [Fact]
        public async Task TheStartAndBackupRoutes_AreCounted_AndHonestCallersPassWhileJunkFloods()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            FrostPeerKeyBackup.ForgetStoreRequests();
            await SharedCountUsed(server);

            FrostSigningStartRequest SigningStart(V signer)
            {
                var t = TimeUtil.GetTime();
                var id = Guid.NewGuid().ToString();
                return new FrostSigningStartRequest
                {
                    SessionId = id, SmartContractUID = "vault-" + Guid.NewGuid().ToString("N") + ":1", LeaderAddress = Leader.Address, Timestamp = t,
                    LeaderSignature = SignedBy(signer, $"{id}.{Leader.Address}.{t}"),
                    SignerAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51, MessageHash = new string('a', 64),
                };
            }
            FrostDKGStartRequest JunkStart()
            {
                var start = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
                start.BodySignature = SignedBy(Unfunded, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                return start;
            }
            var routes = new (string Path, Func<object> Junk)[]
            {
                ("/frost/dkg/start", JunkStart),
                ("/frost/sign/start", () => SigningStart(Unfunded)),
                ("/frost/backup/store", () => StoreBody(Leader, Unfunded)),
                ("/frost/backup/recover", () => RecoverBody(Leader, Unfunded)),
            };
            for (var r = 0; r < routes.Length; r++)
            {
                var from = $"203.0.{120 + r}.1";
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                {
                    var (status, body) = await SendFrom(server, from, "POST", routes[r].Path, body: JsonConvert.SerializeObject(routes[r].Junk()));
                    Assert.True(status == HttpStatusCode.Forbidden, $"{routes[r].Path} try {i}: {status} {body}");
                }
                var refused = await SendFrom(server, from, "POST", routes[r].Path, body: JsonConvert.SerializeObject(routes[r].Junk()));
                Assert.True(refused.Status == HttpStatusCode.TooManyRequests, $"{routes[r].Path}: {refused.Status} {refused.Body}");
                Assert.Contains(FrostSignatureChecks.Busy, refused.Body);
            }

            // An owner's node's key ceremony start, from a network of its own: taken.
            var start = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
            var (startStatus, startBody) = await SendFrom(server, Shared, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.True(startStatus == HttpStatusCode.OK, startBody);
            _opened.Add(start.SessionId);
            // A withdrawal's signing start: past the leader's signature (refused later, for the spend this fixture has none of).
            var (signStatus, signBody) = await SendFrom(server, Shared, "POST", "/frost/sign/start", body: JsonConvert.SerializeObject(SigningStart(Leader)));
            Assert.NotEqual(HttpStatusCode.TooManyRequests, signStatus);
            Assert.DoesNotContain("Invalid leader signature", signBody);
            foreach (var (path, honest) in new (string, object)[] { ("/frost/backup/store", StoreBody(Leader, Leader)), ("/frost/backup/recover", RecoverBody(Leader, Leader)) })
            {
                var (status, body) = await SendFrom(server, Shared, "POST", path, body: JsonConvert.SerializeObject(honest));
                Assert.NotEqual(HttpStatusCode.TooManyRequests, status);
                Assert.DoesNotContain("Invalid signature", body);
                Assert.DoesNotContain(FrostSignatureChecks.Busy, body);
            }
        }
    }
}
