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
    }
}
