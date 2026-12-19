using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The leader of a key ceremony asks a participant again when it answers "busy". Each try had the client's whole
    /// limit to itself, so a participant that answered "busy" just inside the limit was waited for three times over
    /// (4.5 minutes of share delivery) and, having answered, was never left out of the next attempt.
    /// </summary>
    public class FrostBusyRetryTests
    {
        private sealed class Peer : HttpMessageHandler
        {
            public int Asked;
            public Func<int, (TimeSpan After, HttpStatusCode Code)> Answer = _ => (TimeSpan.Zero, HttpStatusCode.OK);
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var (after, code) = Answer(Interlocked.Increment(ref Asked));
                await Task.Delay(after, ct);
                return new HttpResponseMessage(code);
            }
        }

        private static HttpRequestMessage Request() => new(HttpMethod.Get, "http://203.0.113.9/frost/dkg/result");

        [Fact]
        public async Task The_tries_for_a_busy_participant_share_one_deadline()
        {
            // Busy, 400 ms into each try, against a limit of 700 ms for one request.
            var peer = new Peer { Answer = _ => (TimeSpan.FromMilliseconds(400), HttpStatusCode.ServiceUnavailable) };
            using var client = new HttpClient(peer) { Timeout = TimeSpan.FromMilliseconds(700) };

            var took = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FrostMPCService.SendRetryingBusy(client, Request));
            Assert.True(took.Elapsed < TimeSpan.FromSeconds(2), $"waited {took.Elapsed.TotalSeconds:F1} s");   // it was 3 x 0.4 + 4 s
            Assert.Equal(1, peer.Asked);
        }

        [Fact]
        public async Task A_participant_that_is_busy_for_a_moment_is_still_asked_again()
        {
            var peer = new Peer { Answer = n => (TimeSpan.Zero, n == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) };
            using var client = new HttpClient(peer) { Timeout = TimeSpan.FromSeconds(30) };

            using var response = await FrostMPCService.SendRetryingBusy(client, Request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, peer.Asked);
        }

        /// <summary>
        /// "Too many" (429: a count of signature checks or of asks full a moment) is asked again as "busy" is: a participant
        /// that answered it once, while junk from elsewhere held a count, was named as failing the ceremony.
        /// </summary>
        [Fact]
        public async Task A_participant_that_answers_too_many_for_a_moment_is_still_asked_again()
        {
            var peer = new Peer { Answer = n => (TimeSpan.Zero, n == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK) };
            using var client = new HttpClient(peer) { Timeout = TimeSpan.FromSeconds(30) };

            using var response = await FrostMPCService.SendRetryingBusy(client, Request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, peer.Asked);
        }

        private sealed class ResetOnce : HttpMessageHandler
        {
            public int Asked;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Interlocked.Increment(ref Asked) == 1 ? throw new HttpRequestException("connection reset") : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }

        /// <summary>A connection reset is asked again, as "busy" is: one lost request named an honest participant as failing.</summary>
        [Fact]
        public async Task A_reset_is_asked_again_within_the_same_deadline()
        {
            var peer = new ResetOnce();
            using var client = new HttpClient(peer) { Timeout = TimeSpan.FromSeconds(30) };
            using var response = await FrostMPCService.SendRetryingBusy(client, Request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, peer.Asked);
        }

        [Fact]
        public async Task A_participant_busy_on_every_try_gives_its_last_answer()
        {
            var peer = new Peer { Answer = _ => (TimeSpan.Zero, HttpStatusCode.ServiceUnavailable) };
            using var client = new HttpClient(peer) { Timeout = TimeSpan.FromSeconds(30) };

            using var response = await FrostMPCService.SendRetryingBusy(client, Request, tries: 2);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(2, peer.Asked);
        }
    }
}
