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
        private DKGSession HeldCeremony(int participants, V? leader = null, string? alsoParticipating = null)
        {
            leader ??= Leader;
            var id = FrostDkgLeaderAuth.NewSessionId(leader.Address);
            var addresses = Enumerable.Range(0, participants - 1).Select(i => $"xParticipant{i:D4}{Guid.NewGuid():N}").Append(Globals.ValidatorAddress).ToList();
            if (alsoParticipating != null) addresses[0] = alsoParticipating;
            var session = new DKGSession
            {
                SessionId = id, SmartContractUID = FrostDkgAttestation.NewContractUid(leader.Address), LeaderAddress = leader.Address,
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
        /// A request body that sends all but its last byte at once and the last only once <c>release</c> completes, as a
        /// body sent slowly does; <see cref="Started"/> completes when the route first reads from it.
        /// </summary>
        private sealed class SlowBody : Stream
        {
            private readonly int _length;
            private readonly Task _release;
            private int _sent;
            public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool WasRead => Started.Task.IsCompleted;
            public SlowBody(int length, Task release) { _length = length; _release = release; }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Started.TrySetResult();
                if (_sent >= _length) return 0;
                if (_sent == _length - 1) await _release.WaitAsync(cancellationToken);
                var n = Math.Min(buffer.Length, _sent < _length - 1 ? _length - 1 - _sent : 1);
                buffer.Span.Slice(0, n).Fill((byte)' ');
                _sent += n;
                return n;
            }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _length;
            public override long Position { get => _sent; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>
        /// Posts a body of <paramref name="bytes"/> from <paramref name="ip"/> to the FROST server: its status when it was
        /// answered before its route read it to the end, null while the route reads it (its last byte arrives once
        /// <see cref="ServePosts"/> is called, or at once with <paramref name="hold"/> false). <paramref name="read"/> says
        /// whether the route read any of it. The connection's place is set by hand: the test server has no connection middleware.
        /// </summary>
        private async Task<int?> Post(TestServer server, FrostConnectionLimits limits, string ip, string path, int bytes, IDictionary<string, string>? headers, Action<bool>? read = null, bool hold = true)
        {
            var place = limits.TryAdmit(IPAddress.Parse(ip));
            Assert.NotNull(place);
            var body = new SlowBody(bytes, hold ? _postsServed.Task : Task.CompletedTask);
            var sent = server.SendAsync(c =>
            {
                c.Features.Set(place!);
                c.Request.Method = "POST";
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                c.Request.ContentLength = bytes;
                c.Request.ContentType = "application/json";
                c.Request.Body = body;
                foreach (var h in headers ?? new Dictionary<string, string>()) c.Request.Headers[h.Key] = h.Value;
            });
            var first = await Task.WhenAny(sent, body.Started.Task);
            if (first == sent || !hold)
            {
                var context = await sent;
                place!.Dispose();
                read?.Invoke(body.WasRead);
                return context.Response.StatusCode;
            }
            read?.Invoke(true);
            _postsInProgress.Add(sent.ContinueWith(_ => place!.Dispose()));
            return null;
        }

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
        /// A held ceremony of 160 participants (a commitment set of about 2 MB), driven through the FROST server. A body
        /// without headers from another network than the one the ceremony was started from is refused unread. One from the
        /// start endpoint, sent slowly, is read in the ceremony's own room, not in the room callers that are not validators
        /// share, and a second while it is read is refused unread. A body whose headers are signed by another key,
        /// or by the leader for another validator, is refused unread. The leader's own signed body is read meanwhile, and a
        /// copy of its headers is refused unread, while it is read and after. Bodies without headers are taken only while
        /// the ceremony still needs one beside the leader's own: past that they are refused unread, and the leader's next
        /// signed body is still read.
        /// </summary>
        [Theory]
        [InlineData("round2", FrostCeremonyPostAuth.Round2Step, FrostCeremonyPostAuth.Round2BodiesPerSession)]
        [InlineData("shares", FrostCeremonyPostAuth.SharesStep, FrostCeremonyPostAuth.ShareBatchesPerSession)]
        public async Task CeremonyBodiesWithOrWithoutHeaders_AreHeldToTheCeremonysNeedAndRoom_AndTheLeadersSignedBodyIsRead(string route, string step, int need)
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
            var wasRead = false;
            void Read(bool r) => wasRead = r;
            try
            {
                // Without headers, from another network than the one the ceremony was started from: refused unread.
                Assert.Equal(StatusCodes.Status403Forbidden, await Post(server, limits, "203.0.0.1", path, body, null, Read));
                Assert.False(wasRead);
                // From the endpoint it was started from (a leader on an earlier build): read in the ceremony's room, nothing
                // in the room outsiders share; a second while it is read is refused unread.
                Assert.Null(await Post(server, limits, StartedFrom, path, body, null));
                Assert.Equal(0, limits.Bodies.CountedInSharedRooms());
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, await Post(server, limits, StartedFrom, path, body, null, Read));
                Assert.False(wasRead);
                // Signed by another key, or by the leader for another validator: refused unread.
                Assert.Equal(StatusCodes.Status403Forbidden, await Post(server, limits, "203.0.9.1", path, body, PostHeaders(step, session.SessionId, Unfunded), Read));
                Assert.False(wasRead);
                Assert.Equal(StatusCodes.Status403Forbidden, await Post(server, limits, "203.0.10.1", path, body, PostHeaders(step, session.SessionId, Leader, receiver: "xAnotherValidator"), Read));
                Assert.False(wasRead);
                // The leader's own, signed for this validator: read meanwhile; a copy of its headers is refused unread.
                Assert.Null(await Post(server, limits, "192.0.2.7", path, body, leaders));
                Assert.Equal(StatusCodes.Status409Conflict, await Post(server, limits, "198.18.0.1", path, body, leaders, Read));
                Assert.False(wasRead);
            }
            finally { ServePosts(); }
            Assert.Equal(StatusCodes.Status409Conflict, await Post(server, limits, "198.18.0.2", path, body, leaders, Read, hold: false));
            Assert.False(wasRead);

            // Without headers, one after another, until the ceremony has what it needs beside the leader's one: then refused unread.
            for (var i = 2; i < need; i++)
            {
                await Post(server, limits, StartedFrom, path, body, null, Read, hold: false);
                Assert.True(wasRead, $"body {i}");
            }
            Assert.Equal(StatusCodes.Status429TooManyRequests, await Post(server, limits, StartedFrom, path, body, null, Read, hold: false));
            Assert.False(wasRead);
            // The leader's signed bodies are not held to what bodies without headers took.
            await Post(server, limits, StartedFrom, path, body, PostHeaders(step, session.SessionId, Leader), Read, hold: false);
            Assert.True(wasRead);
            Assert.Equal(0, limits.Bodies.Counted());
        }

        /// <summary>
        /// A ceremony takes from its leader as many large bodies of a step as it needs and no more: Round 2's three forms
        /// asked three times each, a share batch asked three times. Past them the leader's own posts, found signed, are
        /// refused unread. One signed body is read at a time for a ceremony, and four at a time over a leader's ceremonies.
        /// </summary>
        [Theory]
        [InlineData("round2", FrostCeremonyPostAuth.Round2Step, FrostCeremonyPostAuth.Round2BodiesPerSession)]
        [InlineData("shares", FrostCeremonyPostAuth.SharesStep, FrostCeremonyPostAuth.ShareBatchesPerSession)]
        public async Task ALeadersOwnBodiesBeyondTheCeremonysNeed_AndPastItsBodiesAtOnce_AreRefusedUnread(string route, string step, int need)
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var limits = OneValidator();
            var session = HeldCeremony(160);
            var path = $"/frost/dkg/{route}/{session.SessionId}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            var wasRead = false;
            void Read(bool r) => wasRead = r;

            var others = Enumerable.Range(0, FrostCeremonyPostAuth.SignedBodiesPerLeaderAtOnce).Select(_ => HeldCeremony(160)).ToList();
            try
            {
                Assert.Null(await Post(server, limits, StartedFrom, path, body, PostHeaders(step, session.SessionId, Leader)));
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, await Post(server, limits, StartedFrom, path, body, PostHeaders(step, session.SessionId, Leader), Read));
                Assert.False(wasRead);
                // The leader's other ceremonies: three more at once, and the next is answered busy, unread.
                for (var i = 0; i < FrostCeremonyPostAuth.SignedBodiesPerLeaderAtOnce - 1; i++)
                    Assert.Null(await Post(server, limits, StartedFrom, $"/frost/dkg/{route}/{others[i].SessionId}", body, PostHeaders(step, others[i].SessionId, Leader)));
                var last = others[^1];
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, await Post(server, limits, StartedFrom, $"/frost/dkg/{route}/{last.SessionId}", body, PostHeaders(step, last.SessionId, Leader), Read));
                Assert.False(wasRead);
            }
            finally { ServePosts(); }

            for (var i = 1; i < need; i++)
            {
                await Post(server, limits, StartedFrom, path, body, PostHeaders(step, session.SessionId, Leader), Read, hold: false);
                Assert.True(wasRead, $"post {i}");
            }
            Assert.Equal(StatusCodes.Status429TooManyRequests, await Post(server, limits, StartedFrom, path, body, PostHeaders(step, session.SessionId, Leader), Read, hold: false));
            Assert.False(wasRead);
            // Nor one without headers, even from where the ceremony was started.
            Assert.Equal(StatusCodes.Status429TooManyRequests, await Post(server, limits, StartedFrom, path, body, null, Read, hold: false));
            Assert.False(wasRead);
        }

        /// <summary>
        /// Once this validator has made its Round 2 the route answers with what it made, but the body's shape is still read
        /// before the route runs: such a body is held as any other, in the ceremony's room and one at a time, and none of it
        /// is counted in the room outsiders share.
        /// </summary>
        [Fact]
        public async Task ARound2PostAfterRound2WasMadeHere_IsHeldAsAnyOther_OutsideTheSharedRoom()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var limits = OneValidator();
            var session = HeldCeremony(160);
            session.Round2Secret = "made";
            session.GeneratedSharesJson = "{}";
            var path = $"/frost/dkg/round2/{session.SessionId}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            var wasRead = true;
            try
            {
                Assert.Null(await Post(server, limits, StartedFrom, path, body, null));
                Assert.Equal(0, limits.Bodies.CountedInSharedRooms());
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, await Post(server, limits, StartedFrom, path, body, null, r => wasRead = r));
                Assert.False(wasRead);
            }
            finally { ServePosts(); }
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
        /// One leader's ceremonies held here together: each session's count lets its reads through up to its own minute's
        /// checks, and over all of them the leader has 240 a minute (FrostSignatureChecks.ChecksPerLeaderAMinute). Past that
        /// its reads of any of its ceremonies are refused unchecked, however many it keeps here; a participant's read of the
        /// same ceremony is still answered.
        /// </summary>
        [Fact]
        public async Task ALeadersChecksOverManyOfItsSessions_AreCappedTogether()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var ids = new List<string>();
            for (var i = 0; i < 3; i++) ids.Add((await StartedCeremony(server)).SessionId);
            var now = TimeUtil.GetTime();
            var t = 0;
            Action<IHeaderDictionary> Read(V reader, string session) => h =>
            {
                var at = now - (t++ % 250);
                var request = new HttpRequestMessage(HttpMethod.Get, "http://x/");
                FrostReadAuth.Sign(request, FrostReadAuth.DkgResult, session, reader.Address, m => SignedBy(reader, m), Globals.ValidatorAddress);
                foreach (var header in request.Headers) h[header.Key] = header.Value.Single();
                h[FrostReadAuth.TimestampHeader] = at.ToString();
                h[FrostReadAuth.SignatureHeader] = SignedBy(reader, FrostReadAuth.Message(FrostReadAuth.DkgResult, session, reader.Address, at));
                h[FrostReadAuth.ReceiverSignatureHeader] = SignedBy(reader, FrostReadAuth.ReceiverMessage(FrostReadAuth.DkgResult, session, reader.Address, at, Globals.ValidatorAddress, h[FrostReadAuth.NonceHeader].ToString()));
            };
            var perSession = FrostSignatureChecks.ChecksPerSessionSignerAMinute / 2;
            var answered = 0;
            foreach (var id in ids)
                for (var i = 0; i < perSession; i++)
                {
                    var (status, _) = await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{id}", Read(Leader, id));
                    if (status != HttpStatusCode.Accepted) { Assert.Equal(HttpStatusCode.TooManyRequests, status); goto capped; }
                    answered++;
                }
            capped:
            Assert.Equal(FrostSignatureChecks.ChecksPerLeaderAMinute / 2, answered);
            Assert.True(answered < ids.Count * perSession);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{ids[0]}", Read(Leader, ids[0]))).Status);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await SendFrom(server, "198.51.100.40", "GET", $"/frost/dkg/result/{ids[2]}", Read(Holder, ids[2]))).Status);
        }

        /// <summary>A leader's read of its ceremony's result, signed afresh (its two signatures over a time of its own).</summary>
        private Action<IHeaderDictionary> FreshResultRead(V reader, string session, long at) => h =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "http://x/");
            FrostReadAuth.Sign(request, FrostReadAuth.DkgResult, session, reader.Address, m => SignedBy(reader, m), Globals.ValidatorAddress);
            foreach (var header in request.Headers) h[header.Key] = header.Value.Single();
            h[FrostReadAuth.TimestampHeader] = at.ToString();
            h[FrostReadAuth.SignatureHeader] = SignedBy(reader, FrostReadAuth.Message(FrostReadAuth.DkgResult, session, reader.Address, at));
            h[FrostReadAuth.ReceiverSignatureHeader] = SignedBy(reader, FrostReadAuth.ReceiverMessage(FrostReadAuth.DkgResult, session, reader.Address, at, Globals.ValidatorAddress, h[FrostReadAuth.NonceHeader].ToString()));
        };

        /// <summary>
        /// Leaders cost nothing to make: many of them, each keeping one ceremony here and reading it afresh from one network,
        /// are capped together by that network's count of checks for held sessions (FrostSignatureChecks.ChecksPerNetworkAMinute),
        /// well below what each leader's own counts allow; another network's reads are still checked.
        /// </summary>
        [Fact]
        public async Task ManyLeadersReadingFromOneNetwork_AreCappedByThatNetwork()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var leaders = Enumerable.Range(0, 8).Select(_ => NewKey()).ToList();
            var sessions = leaders.Select(l => HeldCeremony(4, l)).ToList();
            var now = TimeUtil.GetTime();
            var perSession = FrostSignatureChecks.ChecksPerSessionSignerAMinute / 2;
            Assert.True(leaders.Count * perSession > FrostSignatureChecks.ChecksPerNetworkAMinute / 2);
            var answered = 0;
            for (var l = 0; l < leaders.Count; l++)
                for (var i = 0; i < perSession; i++)
                {
                    var (status, _) = await SendFrom(server, "203.0.113.5", "GET", $"/frost/dkg/result/{sessions[l].SessionId}", FreshResultRead(leaders[l], sessions[l].SessionId, now - i));
                    if (status == HttpStatusCode.Accepted) answered++;
                    else Assert.Equal(HttpStatusCode.TooManyRequests, status);
                }
            Assert.Equal(FrostSignatureChecks.ChecksPerNetworkAMinute / 2, answered);
            // The last leader, from another network: checked and answered.
            Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, "198.18.7.5", "GET", $"/frost/dkg/result/{sessions[^1].SessionId}", FreshResultRead(leaders[^1], sessions[^1].SessionId, now - perSession))).Status);
        }

        /// <summary>
        /// A busy coordinator's node (a web wallet's) running sixteen ceremonies of sixteen owners at once, from the endpoint
        /// it started them from, each read every 2 s for a minute: every read is answered. That is all the network's count;
        /// its next read waits for the minute, and reads from another network than the start endpoint's are counted apart.
        /// </summary>
        [Fact]
        public async Task HonestConcurrentCeremoniesFromOneNetwork_AtTheCaps_AllPass()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var owners = Enumerable.Range(0, 16).Select(_ => NewKey()).ToList();
            var sessions = owners.Select(o => HeldCeremony(4, o)).ToList();
            var now = TimeUtil.GetTime();
            for (var poll = 0; poll < 15; poll++)
                for (var c = 0; c < owners.Count; c++)
                {
                    var (status, body) = await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{sessions[c].SessionId}", FreshResultRead(owners[c], sessions[c].SessionId, now - poll));
                    Assert.True(status == HttpStatusCode.Accepted, $"poll {poll}, ceremony {c}: {status} {body}");
                }
            Assert.Equal(15 * 2 * owners.Count, FrostSignatureChecks.ChecksPerNetworkAMinute);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{sessions[0].SessionId}", FreshResultRead(owners[0], sessions[0].SessionId, now - 20))).Status);
            Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, "198.18.7.5", "GET", $"/frost/dkg/result/{sessions[0].SessionId}", FreshResultRead(owners[0], sessions[0].SessionId, now - 21))).Status);
            checks.Now += 60_000;
            Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{sessions[0].SessionId}", FreshResultRead(owners[0], sessions[0].SessionId, now - 22))).Status);
        }

        /// <summary>
        /// An abort of a delegated ceremony, signed by the coordinator the owner delegated to, is checked once and costs
        /// its sender's network none of its count of signatures that did not verify.
        /// </summary>
        [Fact]
        public async Task ADelegatedAbort_IsNotChargedAFailure()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var session = HeldCeremony(4);
            var coordinator = FrostCoordinatorKeys.NewFor(session.SmartContractUID)!;
            session.ContentSigner = coordinator.Address;
            var t = TimeUtil.GetTime();
            var abort = new FrostDKGAbortRequest
            {
                SessionId = session.SessionId, LeaderAddress = Leader.Address, Timestamp = t,
                LeaderSignature = coordinator.Sign(FrostDKGAbortRequest.Message(session.SessionId, Leader.Address, t)),
            };
            var (status, body) = await SendFrom(server, Junk, "POST", "/frost/dkg/abort", body: JsonConvert.SerializeObject(abort));
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.True(session.IsAborted);
            var network = new FrostSignatureChecks.Source("net:" + RemoteIp.Group(IPAddress.Parse(Junk)), Shared: false);
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++) Assert.NotNull(FrostSignatureChecks.TryReserve(network));
        }

        /// <summary>
        /// Junk ceremonies naming a participant make its node pull from this one once each: more of them in a minute than a
        /// leader's count over its sessions do not use up the participant's own, and its honest pull of a real ceremony is
        /// still checked and answered.
        /// </summary>
        [Fact]
        public async Task JunkSessionsNamingAParticipant_DoNotUseUpItsHonestPulls()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            const string participantIp = "198.51.100.33";
            var limits = new FrostConnectionLimits(() => new[] { participantIp });
            limits.ReadValidators();
            var junk = Enumerable.Range(0, FrostSignatureChecks.ChecksPerLeaderAMinute + 10).Select(_ => HeldCeremony(4, NewKey(), alsoParticipating: Holder.Address)).ToList();
            var honest = HeldCeremony(4, alsoParticipating: Holder.Address);
            async Task<HttpStatusCode> Pull(DKGSession session)
            {
                using var place = limits.TryAdmit(IPAddress.Parse(participantIp));
                var request = new HttpRequestMessage(HttpMethod.Get, "http://x/");
                FrostReadAuth.Sign(request, FrostReadAuth.DkgRound1, session.SessionId, Holder.Address, m => SignedBy(Holder, m));
                var context = await server.SendAsync(c =>
                {
                    c.Features.Set(place!);
                    c.Request.Method = "GET";
                    c.Request.Path = $"/frost/dkg/round1/{session.SessionId}";
                    c.Connection.RemoteIpAddress = IPAddress.Parse(participantIp);
                    foreach (var h in request.Headers) c.Request.Headers[h.Key] = h.Value.Single();
                });
                return (HttpStatusCode)context.Response.StatusCode;
            }
            foreach (var session in junk) Assert.NotEqual(HttpStatusCode.TooManyRequests, await Pull(session));
            var status = await Pull(honest);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, status);
            Assert.NotEqual(HttpStatusCode.Forbidden, status);
        }

        private static async Task<(HttpStatusCode Status, string Body)> SendPlaced(TestServer server, FrostConnectionLimits.Place place, string from, string method, string path,
            Action<IHeaderDictionary>? headers = null, string? body = null)
        {
            var context = await server.SendAsync(c =>
            {
                c.Features.Set(place);
                c.Request.Method = method;
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                headers?.Invoke(c.Request.Headers);
                if (body != null)
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                    c.Request.Body = new MemoryStream(bytes);
                    c.Request.ContentLength = bytes.Length;
                    c.Request.ContentType = "application/json";
                }
            });
            using var reader = new StreamReader(context.Response.Body);
            return ((HttpStatusCode)context.Response.StatusCode, await reader.ReadToEndAsync());
        }

        /// <summary>
        /// Leaders cost nothing to make: many of them, each keeping two ceremonies here and reading them afresh through one
        /// bonded validator's connection, share that validator's count (FrostSignatureChecks.ChecksPerValidatorAMinute), far
        /// below what their own counts allow together. Another bonded validator's reads, as a participant of its ceremonies,
        /// are still checked and answered.
        /// </summary>
        [Fact]
        public async Task ManyLeadersBehindOneBondedValidator_ShareItsCount_AndAnotherValidatorIsStillRead()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            const string bondedIp = "198.51.100.61", otherBondedIp = "198.51.100.62";
            var limits = new FrostConnectionLimits(() => new[] { bondedIp, otherBondedIp });
            limits.ReadValidators();
            using var place = limits.TryAdmit(IPAddress.Parse(bondedIp));
            Assert.Equal(bondedIp, place!.ValidatorAddress);
            var perLeader = 2 * FrostSignatureChecks.ChecksPerSessionSignerAMinute;
            Assert.True(perLeader <= FrostSignatureChecks.ChecksPerLeaderAMinute);
            var leaders = Enumerable.Range(0, FrostSignatureChecks.ChecksPerValidatorAMinute / perLeader + 2).Select(_ => NewKey()).ToList();
            var now = TimeUtil.GetTime();
            var answered = 0;
            var refused = 0;
            foreach (var leader in leaders)
                for (var c = 0; c < 2; c++)
                {
                    var session = HeldCeremony(4, leader);
                    for (var i = 0; i < FrostSignatureChecks.ChecksPerSessionSignerAMinute / 2; i++)
                    {
                        var (status, _) = await SendPlaced(server, place, bondedIp, "GET", $"/frost/dkg/result/{session.SessionId}", FreshResultRead(leader, session.SessionId, now - i));
                        if (status == HttpStatusCode.Accepted) answered++;
                        else { Assert.Equal(HttpStatusCode.TooManyRequests, status); refused++; }
                    }
                }
            Assert.Equal(FrostSignatureChecks.ChecksPerValidatorAMinute / 2, answered);
            Assert.True(refused > 0);

            // Another bonded validator, a participant of its own ceremonies here, pulling from this one: answered.
            using var otherPlace = limits.TryAdmit(IPAddress.Parse(otherBondedIp));
            for (var c = 0; c < 8; c++)
            {
                var session = HeldCeremony(4, NewKey(), alsoParticipating: Holder.Address);
                var request = new HttpRequestMessage(HttpMethod.Get, "http://x/");
                FrostReadAuth.Sign(request, FrostReadAuth.DkgRound1, session.SessionId, Holder.Address, m => SignedBy(Holder, m));
                var (status, body) = await SendPlaced(server, otherPlace!, otherBondedIp, "GET", $"/frost/dkg/round1/{session.SessionId}", h =>
                {
                    foreach (var header in request.Headers) h[header.Key] = header.Value.Single();
                });
                Assert.True(status != HttpStatusCode.TooManyRequests && status != HttpStatusCode.Forbidden, $"{status} {body}");
            }
        }

        /// <summary>
        /// A web wallet's attempt its owner signed alone (below the signed-start height): a copy of its start, sent by
        /// someone that received it, arrives here first. The coordinator's own start is then the same start again, from
        /// another endpoint: its Round 2 set is still taken, and this validator makes its Round 2 from it. From then on the
        /// ceremony's endpoint is the coordinator's, and the copier's share batch is refused.
        /// </summary>
        [Fact]
        public async Task ACopiedStartArrivingFirst_DoesNotKeepTheCoordinatorOfAnOwnerSignedAttemptOut()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1_000);
            const string copier = "198.18.9.9";
            var owner = Signers[3];
            var start = UnsignedStart(Guid.NewGuid().ToString(), FrostDkgAttestation.NewContractUid(owner.Address), owner);
            var (copyStatus, copyBody) = await SendFrom(server, copier, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.True(copyStatus == HttpStatusCode.OK, copyBody);
            _opened.Add(start.SessionId);
            var (ownStatus, ownBody) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.True(ownStatus == HttpStatusCode.OK, ownBody);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            Assert.False(session.LeaderSigned);
            Assert.Equal(copier, session.StartRemoteIp);

            // The coordinator's Round 2 set, without a signature (its owner signed nothing more).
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
            var (round2Status, round2Body) = await SendFrom(server, StartedFrom, "POST", $"/frost/dkg/round2/{start.SessionId}", body: JsonConvert.SerializeObject(set));
            Assert.True(round2Status == HttpStatusCode.OK, round2Body);
            Assert.False(string.IsNullOrEmpty(session.Round2Secret));
            Assert.Equal(StartedFrom, session.StartRemoteIp);

            var (copierStatus, copierBody) = await SendFrom(server, copier, "POST", $"/frost/dkg/shares/{start.SessionId}", body: "{}");
            Assert.True(copierStatus == HttpStatusCode.Forbidden, copierBody);
            Assert.Contains("endpoint that started it", copierBody);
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
