using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// GET /frost/dkg/result/{sessionId} makes its answer with the session's gate held and writes it after giving the gate
    /// back, so a caller that does not read its answer keeps nothing the share batch needs. One network has a few such
    /// requests in flight for a session at most.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgResultGateTests : IDisposable
    {
        private readonly List<string> _opened = new();

        public void Dispose()
        {
            foreach (var id in _opened) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
        }

        private DKGSession Held()
        {
            var now = TimeUtil.GetTime();
            var session = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc", LeaderAddress = "xL", StartTimestamp = now, LastProgressTimestamp = now,
                ParticipantAddresses = new List<string> { "xV1", "xV2", "xV3" }, RequiredThreshold = 67,
            };
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            _opened.Add(session.SessionId);
            return session;
        }

        /// <summary>A response body whose reader never reads: the first write waits until the test lets it go.</summary>
        private sealed class UnreadBody : MemoryStream
        {
            public readonly TaskCompletionSource WriteBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource Read = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                WriteBegan.TrySetResult();
                await Read.Task;
                await base.WriteAsync(buffer, cancellationToken);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        [Fact]
        public async Task ACallerThatDoesNotReadItsAnswer_DoesNotKeepTheSessionsGate()
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var session = Held();
            var body = new UnreadBody();

            var asked = server.SendAsync(context =>
            {
                context.Request.Method = "GET";
                context.Request.Path = $"/frost/dkg/result/{session.SessionId}";
                context.Response.Body = body;
            });
            await body.WriteBegan.Task.WaitAsync(TimeSpan.FromSeconds(10));

            try
            {
                // The answer is being written and nobody reads it: a share batch takes the gate at once.
                Assert.True(await session.Gate.WaitAsync(TimeSpan.FromSeconds(2)), "the gate is held while the answer is written");
                session.Gate.Release();
                Assert.False(asked.IsCompleted);
            }
            finally { body.Read.TrySetResult(); }

            var context = await asked;
            Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
            Assert.Contains("not yet completed", System.Text.Encoding.UTF8.GetString(body.ToArray()));
        }

        [Fact]
        public async Task ARequestWhoseAnswerIsNotRead_KeepsItsPlace_UntilTheAnswerIsWritten()
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            var session = Held();
            var bodies = Enumerable.Range(0, DKGSession.MAX_RESULT_ASKS_PER_SOURCE).Select(_ => new UnreadBody()).ToList();

            var unread = bodies.Select(body => server.SendAsync(context =>
            {
                context.Request.Method = "GET";
                context.Request.Path = $"/frost/dkg/result/{session.SessionId}";
                context.Response.Body = body;
            })).ToList();
            foreach (var body in bodies) await body.WriteBegan.Task.WaitAsync(TimeSpan.FromSeconds(10));

            try
            {
                // Both answers are made and neither is read: the network has no place left, and the gate is free.
                Assert.Equal(DKGSession.MAX_RESULT_ASKS_PER_SOURCE, session.ResultAsksInFlight(null));
                var over = await client.GetAsync($"/frost/dkg/result/{session.SessionId}").WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(HttpStatusCode.TooManyRequests, over.StatusCode);
                Assert.True(await session.Gate.WaitAsync(TimeSpan.FromSeconds(2)));
                session.Gate.Release();
            }
            finally { foreach (var body in bodies) body.Read.TrySetResult(); }

            foreach (var request in unread) Assert.Equal(StatusCodes.Status202Accepted, (await request).Response.StatusCode);
            Assert.True(SpinWait.SpinUntil(() => session.ResultAsksInFlight(null) == 0, TimeSpan.FromSeconds(5)));
            Assert.Equal(HttpStatusCode.Accepted, (await client.GetAsync($"/frost/dkg/result/{session.SessionId}")).StatusCode);
        }

        [Fact]
        public async Task OneNetworksRequestsForASessionsResult_AreAnsweredAFewAtATime()
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            var session = Held();

            await session.Gate.WaitAsync(); // a share batch being taken: every request waits for it
            var waiting = Enumerable.Range(0, DKGSession.MAX_RESULT_ASKS_PER_SOURCE).Select(_ => client.GetAsync($"/frost/dkg/result/{session.SessionId}")).ToList();
            // Both have their places before the next is sent.
            Assert.True(SpinWait.SpinUntil(() => session.ResultAsksInFlight(null) == DKGSession.MAX_RESULT_ASKS_PER_SOURCE, TimeSpan.FromSeconds(10)));
            Assert.All(waiting, w => Assert.False(w.IsCompleted));

            // One more from the same network is refused at once and waits for nothing.
            var over = await client.GetAsync($"/frost/dkg/result/{session.SessionId}").WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.TooManyRequests, over.StatusCode);

            session.Gate.Release();
            foreach (var w in waiting) Assert.Equal(HttpStatusCode.Accepted, (await w).StatusCode);

            // Their places are given back: the next request is answered.
            Assert.True(SpinWait.SpinUntil(() => session.ResultAsksInFlight(null) == 0, TimeSpan.FromSeconds(5)));
            Assert.Equal(HttpStatusCode.Accepted, (await client.GetAsync($"/frost/dkg/result/{session.SessionId}")).StatusCode);
        }

        [Fact]
        public void APlaceAmongTheRequests_IsCountedForEachNetwork_AndGivenBack()
        {
            var session = new DKGSession();
            for (var i = 0; i < DKGSession.MAX_RESULT_ASKS_PER_SOURCE; i++) Assert.True(session.EnterResultAsk("198.51.100.0/24"));
            Assert.False(session.EnterResultAsk("198.51.100.0/24"));
            Assert.True(session.EnterResultAsk("203.0.113.0/24"));   // another network has places of its own
            Assert.True(session.EnterResultAsk(null));                // and a caller whose address is not known
            session.LeaveResultAsk("198.51.100.0/24");
            Assert.True(session.EnterResultAsk("198.51.100.0/24"));
            Assert.False(session.EnterResultAsk("198.51.100.0/24"));  // a refused request took no place
        }

        /// <summary>
        /// A result request signed by the session's leader has places of its own, keyed by the leader, wherever it comes
        /// from: one leaving from another address than its start (a proxy, or a start a participant relayed that arrived
        /// first) was counted with its network, and a host there holding unread requests had it refused and the validator
        /// left out. An unsigned request, or one signed by someone else, is counted with its network as before.
        /// </summary>
        [Fact]
        public void ALeadersSignedResultRequest_HasPlacesOfItsOwn_WhateverNetworkItComesFrom()
        {
            var prior = Globals.CeremonyStartSignedHeight;
            var priorValidator = Globals.ValidatorAddress;
            try
            {
                Globals.CeremonyStartSignedHeight = 0;
                Globals.ValidatorAddress = "xThisValidator";
                var key = new EllipticCurve.PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                var leader = VerifiedXCore.Data.AccountData.GetHumanAddress(pub);
                var other = new EllipticCurve.PrivateKey("secp256k1");
                var otherPub = "04" + Convert.ToHexString(other.publicKey().toString()).ToLowerInvariant();
                var session = Held();
                session.LeaderAddress = leader;
                session.StartRemoteIp = "192.0.2.10";
                IHeaderDictionary Signed(string caller, EllipticCurve.PrivateKey k, string p, string? receiver = "xThisValidator")
                {
                    using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "http://x/");
                    FrostReadAuth.Sign(request, FrostReadAuth.DkgResult, session.SessionId, caller, m => VerifiedXCore.Services.SignatureService.CreateSignature(m, k, p), receiver);
                    var headers = new HeaderDictionary();
                    foreach (var h in request.Headers) headers[h.Key] = h.Value.First();
                    return headers;
                }
                var neighbour = IPAddress.Parse("198.51.100.77");

                var leaderRead = Signed(leader, key, pub);
                var byLeader = FrostStartup.ResultAskSource(session, neighbour, leaderRead, session.SessionId);
                Assert.Equal("leader:" + leader, byLeader);
                // The neighbours' requests are counted with their network, and fill only its places.
                var network = FrostStartup.ResultAskSource(session, neighbour, new HeaderDictionary(), session.SessionId);
                Assert.NotEqual(byLeader, network);
                for (var i = 0; i < DKGSession.MAX_RESULT_ASKS_PER_SOURCE; i++) Assert.True(session.EnterResultAsk(network));
                Assert.False(session.EnterResultAsk(network));
                Assert.True(session.EnterResultAsk(byLeader));
                // Signed by somebody else as the leader: the network's count.
                var otherAddress = VerifiedXCore.Data.AccountData.GetHumanAddress(otherPub);
                Assert.Equal(network, FrostStartup.ResultAskSource(session, neighbour, Signed(otherAddress, other, otherPub), session.SessionId));
                Assert.Equal(network, FrostStartup.ResultAskSource(session, neighbour, Signed(leader, other, otherPub), session.SessionId));
                // Signed by the leader for another validator, or for none: the network's count.
                Assert.Equal(network, FrostStartup.ResultAskSource(session, neighbour, Signed(leader, key, pub, "xAnotherValidator"), session.SessionId));
                Assert.Equal(network, FrostStartup.ResultAskSource(session, neighbour, Signed(leader, key, pub, null), session.SessionId));
                // Named for this validator, but the second signature is another's.
                var forged = Signed(leader, key, pub, "xAnotherValidator");
                forged[FrostReadAuth.ReceiverHeader] = "xThisValidator";
                Assert.Equal(network, FrostStartup.ResultAskSource(session, neighbour, forged, session.SessionId));
                // The leader's own read of this validator, sent again: counted once, the copy with its network.
                Assert.Equal(network, FrostStartup.ResultAskSource(session, neighbour, leaderRead, session.SessionId));
                // Its nonce changed: the second signature does not verify.
                var renonced = Signed(leader, key, pub);
                renonced[FrostReadAuth.NonceHeader] = "00";
                Assert.Equal(network, FrostStartup.ResultAskSource(session, neighbour, renonced, session.SessionId));
            }
            finally { Globals.CeremonyStartSignedHeight = prior; Globals.ValidatorAddress = priorValidator; }
        }

        /// <summary>
        /// The reads remembered by their nonce are kept apart for each caller: one leader signing more reads than its part
        /// holds has only its own further reads counted with their network, and another leader's fresh read still gets the
        /// leader's places.
        /// </summary>
        [Fact]
        public void OneLeaderSigningManyReads_DoesNotTakeAnotherLeadersPlaces()
        {
            var prior = Globals.CeremonyStartSignedHeight;
            var priorValidator = Globals.ValidatorAddress;
            try
            {
                Globals.CeremonyStartSignedHeight = 0;
                Globals.ValidatorAddress = "xThisValidator";
                var neighbour = IPAddress.Parse("198.51.100.77");
                (DKGSession Session, string Leader, Func<IHeaderDictionary> Read) Led()
                {
                    var key = new EllipticCurve.PrivateKey("secp256k1");
                    var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                    var leader = VerifiedXCore.Data.AccountData.GetHumanAddress(pub);
                    var session = Held();
                    session.LeaderAddress = leader;
                    return (session, leader, () =>
                    {
                        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "http://x/");
                        FrostReadAuth.Sign(request, FrostReadAuth.DkgResult, session.SessionId, leader, m => VerifiedXCore.Services.SignatureService.CreateSignature(m, key, pub), "xThisValidator");
                        var headers = new HeaderDictionary();
                        foreach (var h in request.Headers) headers[h.Key] = h.Value.First();
                        return headers;
                    });
                }
                var flooder = Led();
                var other = Led();

                // The flooding leader's distinct reads are counted as its own up to the session's count of its checks (two
                // a read: the read's signature and the one naming this validator), and past it with their network.
                var asLeader = 0;
                while (FrostStartup.ResultAskSource(flooder.Session, neighbour, flooder.Read(), flooder.Session.SessionId) == "leader:" + flooder.Leader)
                    Assert.True(++asLeader <= FrostSignatureChecks.ChecksPerSessionSignerAMinute);
                Assert.True(asLeader >= FrostSignatureChecks.ChecksPerSessionSignerAMinute / 2, $"{asLeader}");
                var network = FrostStartup.ResultAskSource(flooder.Session, neighbour, new HeaderDictionary(), flooder.Session.SessionId);
                Assert.Equal(network, FrostStartup.ResultAskSource(flooder.Session, neighbour, flooder.Read(), flooder.Session.SessionId));

                // Another leader's fresh read has the leader's places.
                Assert.Equal("leader:" + other.Leader, FrostStartup.ResultAskSource(other.Session, neighbour, other.Read(), other.Session.SessionId));
            }
            finally { Globals.CeremonyStartSignedHeight = prior; Globals.ValidatorAddress = priorValidator; }
        }

        /// <summary>
        /// A copy of the leader's own read of this validator, sent again (by a host on the path, say) while the read is in
        /// its time window, is counted with the network it comes from: two such copies whose answers are not read do not
        /// hold the places of the leader's next read, which is answered.
        /// </summary>
        [Fact]
        public async Task CopiesOfTheLeadersOwnReadOfThisValidator_AreCountedOnce_AndDoNotHoldTheLeadersPlaces()
        {
            var prior = Globals.CeremonyStartSignedHeight;
            var priorValidator = Globals.ValidatorAddress;
            Globals.CeremonyStartSignedHeight = 0;
            Globals.ValidatorAddress = "xV2";
            var bodies = new List<UnreadBody>();
            try
            {
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                var key = new EllipticCurve.PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                var leader = VerifiedXCore.Data.AccountData.GetHumanAddress(pub);
                var session = Held();
                session.LeaderAddress = leader;
                Dictionary<string, string> SignedForHere()
                {
                    using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "http://x/");
                    FrostReadAuth.Sign(request, FrostReadAuth.DkgResult, session.SessionId, leader, m => VerifiedXCore.Services.SignatureService.CreateSignature(m, key, pub), "xV2");
                    return request.Headers.ToDictionary(h => h.Key, h => h.Value.First());
                }
                Task<HttpContext> Ask(Dictionary<string, string> headers, Stream? body = null) => server.SendAsync(context =>
                {
                    context.Request.Method = "GET";
                    context.Request.Path = $"/frost/dkg/result/{session.SessionId}";
                    foreach (var h in headers) context.Request.Headers[h.Key] = h.Value;
                    if (body != null) context.Response.Body = body;
                });

                // The leader's read, answered.
                var first = SignedForHere();
                Assert.Equal(StatusCodes.Status202Accepted, (await Ask(first).WaitAsync(TimeSpan.FromSeconds(10))).Response.StatusCode);
                // Two copies of it; neither answer is read.
                var copies = Enumerable.Range(0, DKGSession.MAX_RESULT_ASKS_PER_SOURCE).Select(_ =>
                {
                    var body = new UnreadBody();
                    bodies.Add(body);
                    return Ask(first, body);
                }).ToList();
                foreach (var body in bodies) await body.WriteBegan.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // They hold their network's places, not the leader's: the leader's next read is answered, a third copy is not.
                Assert.Equal(StatusCodes.Status202Accepted, (await Ask(SignedForHere()).WaitAsync(TimeSpan.FromSeconds(10))).Response.StatusCode);
                Assert.Equal(StatusCodes.Status429TooManyRequests, (await Ask(first).WaitAsync(TimeSpan.FromSeconds(10))).Response.StatusCode);

                foreach (var body in bodies) body.Read.TrySetResult();
                foreach (var copy in copies) Assert.Equal(StatusCodes.Status202Accepted, (await copy).Response.StatusCode);
            }
            finally
            {
                foreach (var body in bodies) body.Read.TrySetResult();
                Globals.CeremonyStartSignedHeight = prior;
                Globals.ValidatorAddress = priorValidator;
            }
        }

        /// <summary>
        /// The read a leader sends one participant passes the read check at any other participant too. Copies of it sent to
        /// this validator, their answers left unread, do not hold the places of the leader's own read of this validator:
        /// that one names this validator under a second signature, and is answered.
        /// </summary>
        [Fact]
        public async Task CopiesOfTheReadTheLeaderSentAnotherParticipant_DoNotHoldTheLeadersPlacesHere()
        {
            var prior = Globals.CeremonyStartSignedHeight;
            var priorValidator = Globals.ValidatorAddress;
            Globals.CeremonyStartSignedHeight = 0;
            Globals.ValidatorAddress = "xV2";
            var bodies = new List<UnreadBody>();
            try
            {
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                var key = new EllipticCurve.PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                var leader = VerifiedXCore.Data.AccountData.GetHumanAddress(pub);
                var session = Held();
                session.LeaderAddress = leader;
                void SignAs(HttpContext context, string? receiver)
                {
                    using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "http://x/");
                    FrostReadAuth.Sign(request, FrostReadAuth.DkgResult, session.SessionId, leader, m => VerifiedXCore.Services.SignatureService.CreateSignature(m, key, pub), receiver);
                    foreach (var h in request.Headers) context.Request.Headers[h.Key] = h.Value.First();
                }

                // The read the leader sent participant xV1, sent here twice; neither answer is read.
                var copies = Enumerable.Range(0, DKGSession.MAX_RESULT_ASKS_PER_SOURCE).Select(_ =>
                {
                    var body = new UnreadBody();
                    bodies.Add(body);
                    return server.SendAsync(context =>
                    {
                        context.Request.Method = "GET";
                        context.Request.Path = $"/frost/dkg/result/{session.SessionId}";
                        SignAs(context, "xV1");
                        context.Response.Body = body;
                    });
                }).ToList();
                foreach (var body in bodies) await body.WriteBegan.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // The leader's own read of this validator is answered.
                var own = await server.SendAsync(context =>
                {
                    context.Request.Method = "GET";
                    context.Request.Path = $"/frost/dkg/result/{session.SessionId}";
                    SignAs(context, "xV2");
                }).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(StatusCodes.Status202Accepted, own.Response.StatusCode);

                // A copy past the places its own count has is refused, as any request is.
                var over = await server.SendAsync(context =>
                {
                    context.Request.Method = "GET";
                    context.Request.Path = $"/frost/dkg/result/{session.SessionId}";
                    SignAs(context, "xV1");
                }).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(StatusCodes.Status429TooManyRequests, over.Response.StatusCode);

                foreach (var body in bodies) body.Read.TrySetResult();
                foreach (var copy in copies) Assert.Equal(StatusCodes.Status202Accepted, (await copy).Response.StatusCode);
            }
            finally
            {
                foreach (var body in bodies) body.Read.TrySetResult();
                Globals.CeremonyStartSignedHeight = prior;
                Globals.ValidatorAddress = priorValidator;
            }
        }
    }
}
