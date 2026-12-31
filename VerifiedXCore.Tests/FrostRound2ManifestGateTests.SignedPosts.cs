using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class FrostRound2ManifestGateTests
    {
        private readonly FrostConnectionLimits _connections = new(() => Array.Empty<string>());

        private Ceremony LargeCeremony()
        {
            Globals.CeremonyStartSignedHeight = 0;
            FrostRound2Delivery.PerOriginWait = FrostRound2Delivery.PullBudget = TimeSpan.FromMinutes(1);
            const int n = 48;
            return NewCeremony(n, FrostDkgAttestation.CeremonyThreshold(n, 67, null));
        }

        // Attach the connection place the port supplies. A TestServer client alone has no body budget.
        private async Task<Answer> SendPost(TestServer server, Ceremony c, DKGSession session, string body, bool manifest,
            string? receiver, CancellationToken ended = default)
        {
            var ip = IPAddress.Parse("192.0.2.31");
            using var place = _connections.TryAdmit(ip);
            Assert.NotNull(place?.Budget);
            var bytes = Encoding.UTF8.GetBytes(body);
            using var headers = new HttpRequestMessage();
            var tag = manifest ? FrostRound2Delivery.ManifestTag : FrostCeremonyPostAuth.Round2Step;
            headers.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.ContentSignatureHeader, Sign(c, session, tag, body));
            if (manifest) headers.Headers.TryAddWithoutValidation(FrostRound2Delivery.FormHeader, FrostRound2Delivery.ManifestForm);
            FrostCeremonyPostAuth.Add(headers, FrostCeremonyPostAuth.Round2Step, session.SessionId, receiver, bytes.Length,
                text => VerifiedXCore.Services.SignatureService.CreateSignature(text, c.Leader.Key, c.Leader.Pub));
            Assert.Equal(receiver != null && bytes.Length > FrostRequestBodyLimits.SmallBodyBytes,
                headers.Headers.Contains(FrostCeremonyPostAuth.SignatureHeader));

            using var input = new MemoryStream(bytes);
            var result = await server.SendAsync(ctx =>
            {
                ctx.Features.Set(place!);
                ctx.Connection.RemoteIpAddress = ip;
                ctx.Request.Method = "POST";
                ctx.Request.Path = $"/frost/dkg/round2/{session.SessionId}";
                ctx.Request.ContentType = "application/json";
                ctx.Request.ContentLength = bytes.Length;
                ctx.Request.Body = input;
                if (ended.CanBeCanceled) ctx.RequestAborted = ended;
                foreach (var header in headers.Headers) ctx.Request.Headers[header.Key] = header.Value.Single();
            });
            if (result.Response.StatusCode == (int)HttpStatusCode.Forbidden) Assert.Equal(0, input.Position);
            using var reply = new StreamReader(result.Response.Body);
            return new Answer((HttpStatusCode)result.Response.StatusCode, await reply.ReadToEndAsync(), 0, 0);
        }

        private static void ReadingPlaceIsFree(DKGSession session)
        {
            using var reading = FrostCeremonyPostAuth.TakeReading(new DefaultHttpContext(), session);
            Assert.NotNull(reading);
        }

        private async Task WholeSet(TestServer server, Ceremony c, DKGSession session)
        {
            var body = JsonConvert.SerializeObject(c.Set);
            Assert.True(Encoding.UTF8.GetByteCount(body) > FrostRequestBodyLimits.SmallBodyBytes);
            var answer = await SendPost(server, c, session, body, false, c.Addresses[0]);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Text);
            Assert.False(string.IsNullOrEmpty(session.GeneratedSharesJson));
            Assert.Equal(session.GeneratedSharesJson, SharesOf(answer));
        }

        [Fact]
        public async Task SmallManifestsLeaveTheReadingPlaceForTheLeadersSignedWholeSet()
        {
            var c = LargeCeremony();
            var session = Open(c);
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var set = c.Set;
            var waiting = c.Addresses.Skip(1).Take(3).ToDictionary(a => a,
                _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _ = new Origins(c.Addresses, async (origin, _) =>
            {
                if (waiting.TryGetValue(origin, out var started))
                {
                    started.TrySetResult();
                    await _stopStalling.Task;
                }
                return set[origin];
            });

            // Each manifest needs a different outstanding read. All three must reach assembly.
            var posts = waiting.Keys.Select(origin =>
            {
                var body = FrostRound2Delivery.Build(set, waiting.Keys.Where(a => a != origin));
                Assert.True(Encoding.UTF8.GetByteCount(body) <= FrostRequestBodyLimits.SmallBodyBytes);
                return SendPost(server, c, session, body, true, c.Addresses[0]);
            }).ToArray();
            try
            {
                await Task.WhenAll(waiting.Values.Select(s => s.Task)).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.All(posts, task => Assert.False(task.IsCompleted));
                ReadingPlaceIsFree(session);
                await WholeSet(server, c, session);
                Assert.All(posts, task => Assert.False(task.IsCompleted));
            }
            finally { _stopStalling.TrySetResult(); }
            foreach (var answer in await Task.WhenAll(posts))
                Assert.Equal(session.GeneratedSharesJson, SharesOf(answer));
        }

        [Fact]
        public async Task EndingALargeSignedManifestLetsTheWholeSetThrough()
        {
            var c = LargeCeremony();
            var session = Open(c);
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var body = FrostRound2Delivery.Build(c.Set, c.Addresses.Skip(2));
            Assert.True(Encoding.UTF8.GetByteCount(body) > FrostRequestBodyLimits.SmallBodyBytes);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = new Origins(c.Addresses, async (origin, _) =>
            {
                started.TrySetResult();
                await _stopStalling.Task;
                return c.Set[origin];
            });
            using var ended = new CancellationTokenSource();
            var post = SendPost(server, c, session, body, true, c.Addresses[0], ended.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(post.IsCompleted);
            using (var reading = FrostCeremonyPostAuth.TakeReading(new DefaultHttpContext(), session))
                Assert.Null(reading);
            ended.Cancel();
            await post.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(string.IsNullOrEmpty(session.Round2Secret));
            ReadingPlaceIsFree(session);
            await WholeSet(server, c, session);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ALargeManifestNeedsTheLeadersHeadersForThisReceiver(bool anotherReceiver)
        {
            var c = LargeCeremony();
            var session = Open(c);
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var body = FrostRound2Delivery.Build(c.Set, c.Addresses.Skip(2));
            Assert.True(Encoding.UTF8.GetByteCount(body) > FrostRequestBodyLimits.SmallBodyBytes);
            var origins = new Origins(c.Addresses, (origin, _) => Task.FromResult<string?>(c.Set[origin]));
            var answer = await SendPost(server, c, session, body, true, anotherReceiver ? c.Addresses[1] : null);
            Assert.Equal(HttpStatusCode.Forbidden, answer.Status);
            Assert.Empty(origins.Asked);
            ReadingPlaceIsFree(session);
            await WholeSet(server, c, session);
        }
    }
}
