using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a key ceremony's requests hold ends with the ceremony. A body being read for a ceremony is counted in the
    /// ceremony's memory; once the ceremony is given up by its leader, or replaced by the leader's new start, it is counted
    /// nowhere, so its request ends then and the body is let go. A body read for another ceremony goes on. An answer carrying
    /// every participant's Round 1 commitment is read at a real pace, or its connection is closed; read at once, it arrives
    /// whole. Driven through the FROST server's body limits and routes (a test server), and the node's real server for the pace.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private static async Task<bool> Ends(Task request, TimeSpan within) => await Task.WhenAny(request, Task.Delay(within)) == request;

        /// <summary>Posts the leader's signed Round 2 set for <paramref name="session"/>, read slowly: the request, once its route reads it.</summary>
        private async Task<Task> BeingRead(TestServer server, FrostConnectionLimits limits, DKGSession session)
        {
            var path = $"/frost/dkg/round2/{session.SessionId}";
            Assert.Null(await Post(server, limits, StartedFrom, path, FrostRequestBodyLimits.MaxBytesFor(path), PostHeaders(FrostCeremonyPostAuth.Round2Step, session.SessionId, Leader)));
            return _postsInProgress[^1];
        }

        [Fact]
        public async Task ABodyBeingRead_EndsWhenItsCeremonyIsGivenUp_AndAnotherCeremonysBodyGoesOn()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var limits = OneValidator();
            var givenUp = HeldCeremony(160);
            var goesOn = HeldCeremony(160);
            try
            {
                var givenUpRead = await BeingRead(server, limits, givenUp);
                var goesOnRead = await BeingRead(server, limits, goesOn);
                Assert.Equal(2, FrostSessionStorage.DkgReservedCount);

                var t = TimeUtil.GetTime();
                var abort = new FrostDKGAbortRequest
                {
                    SessionId = givenUp.SessionId, LeaderAddress = Leader.Address, Timestamp = t,
                    LeaderSignature = SignedBy(Leader, FrostDKGAbortRequest.Message(givenUp.SessionId, Leader.Address, t)),
                };
                var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/abort", body: JsonConvert.SerializeObject(abort));
                Assert.True(status == HttpStatusCode.OK, body);
                Assert.True(givenUp.IsAborted);
                Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(givenUp.SessionId));

                // The given-up ceremony's body ends with it, and what was held for it is given back.
                Assert.True(await Ends(givenUpRead, TimeSpan.FromSeconds(10)), "a body is still read for a ceremony that was given up");
                Assert.True(SpinWait.SpinUntil(() => FrostSessionStorage.DkgReservedCount == 1, TimeSpan.FromSeconds(5)));

                // The other ceremony's body is read on, and to its end once it all arrives.
                Assert.False(goesOnRead.IsCompleted);
                Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(goesOn.SessionId));
            }
            finally { ServePosts(); }
            Assert.True(SpinWait.SpinUntil(() => FrostSessionStorage.DkgReservedCount == 0, TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task ABodyBeingRead_EndsWhenItsLeadersNewStartReplacesTheCeremony()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var limits = OneValidator();
            var replaced = HeldCeremony(160);
            try
            {
                var read = await BeingRead(server, limits, replaced);
                Assert.Equal(1, FrostSessionStorage.DkgReservedCount);

                var start = LeadersStart(replaced.SmartContractUID);
                start.Network = ConsensusMessageFormatter.NetworkName;
                start.BodySignature = SignedBy(Leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                var (status, body) = await Post(server.CreateClient(), start);
                Assert.True(status == HttpStatusCode.OK, body);
                Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(replaced.SessionId));

                Assert.True(await Ends(read, TimeSpan.FromSeconds(10)), "a body is still read for a ceremony that was replaced");
                Assert.True(SpinWait.SpinUntil(() => FrostSessionStorage.DkgReservedCount == 0, TimeSpan.FromSeconds(5)));
            }
            finally { ServePosts(); }
        }

        /// <summary>The node's real server, this process its validator.</summary>
        private static IHost RealServer(int port)
        {
            var limits = new FrostConnectionLimits(() => Array.Empty<string>());
            limits.ReadValidators();
            return new HostBuilder()
                .ConfigureWebHost(web => web.UseKestrel(options => FrostServer.ConfigureKestrel(options, port, limits)).UseStartup<FrostStartup>())
                .Build();
        }

        /// <summary>A ceremony here whose Round 1 commitments come to <paramref name="megabytes"/> MB in an answer.</summary>
        private DKGSession WithCommitments(int megabytes)
        {
            var session = HeldCeremony(4);
            for (var i = 0; i < megabytes; i++) session.Round1Commitments[$"xHeld{i}"] = new string('c', 1024 * 1024);
            return session;
        }

        /// <summary>The leader's signed read of every Round 1 commitment, on a connection that takes in little at a time and reads nothing yet.</summary>
        private async Task<TcpClient> AskForCommitmentsAsync(int port, DKGSession session)
        {
            using var signed = new HttpRequestMessage(HttpMethod.Get, "http://frost/");
            FrostReadAuth.Sign(signed, FrostReadAuth.DkgRound1, session.SessionId, Leader.Address, m => SignedBy(Leader, m));
            var headers = string.Concat(signed.Headers.Select(h => $"{h.Key}: {h.Value.Single()}\r\n"));
            var client = new TcpClient { ReceiveBufferSize = 8 * 1024 };
            await client.ConnectAsync(IPAddress.Loopback, port);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET /frost/dkg/round1/{session.SessionId} HTTP/1.1\r\nHost: frost\r\n{headers}\r\n"));
            return client;
        }

        /// <summary>Reads what is left of an answer: the bytes, and whether it arrived whole (its last piece came).</summary>
        private static async Task<(long Bytes, bool Whole)> DrainAsync(TcpClient client)
        {
            var stream = client.GetStream();
            var buffer = new byte[64 * 1024];
            long total = 0;
            var tail = "";
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                while (true)
                {
                    var n = await stream.ReadAsync(buffer, stop.Token);
                    if (n == 0) break;
                    total += n;
                    tail += Encoding.ASCII.GetString(buffer, Math.Max(0, n - 5), Math.Min(n, 5));
                    if (tail.Length > 5) tail = tail[^5..];
                    if (tail == "0\r\n\r\n") return (total, true); // the last piece of the answer
                }
            }
            catch (Exception) { } // closed by the server
            return (total, false);
        }

        [Fact]
        public async Task AnAnswerWithEveryRound1Commitment_ThatIsNotRead_HasItsConnectionClosed()
        {
            await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var priorPace = FrostPeerKeyBackup.MinAnswerBytesPerSecond;
            // A pace that closes an unread answer of a few megabytes within seconds; the server's own minimum gives it hours.
            FrostPeerKeyBackup.MinAnswerBytesPerSecond = 1024 * 1024;
            var session = WithCommitments(8); // about 16 MB as text
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = RealServer(port);
            await host.StartAsync();
            try
            {
                using var client = await AskForCommitmentsAsync(port, session);
                await Task.Delay(TimeSpan.FromSeconds(30)); // nothing read meanwhile
                var (bytes, whole) = await DrainAsync(client);
                Assert.False(whole, $"an answer nobody read for 30 seconds was still being sent ({bytes} bytes)");
            }
            finally
            {
                FrostPeerKeyBackup.MinAnswerBytesPerSecond = priorPace;
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
        public async Task AnAnswerWithEveryRound1Commitment_ThatIsRead_ArrivesWhole()
        {
            await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var session = WithCommitments(2);
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = RealServer(port);
            await host.StartAsync();
            try
            {
                // As the leader's node reads it, at once.
                using (var http = new HttpClient())
                using (var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/frost/dkg/round1/{session.SessionId}"))
                {
                    FrostReadAuth.Sign(request, FrostReadAuth.DkgRound1, session.SessionId, Leader.Address, m => SignedBy(Leader, m));
                    using var answer = await http.SendAsync(request);
                    var text = await answer.Content.ReadAsStringAsync();
                    Assert.True(answer.StatusCode == HttpStatusCode.OK, text);
                    var commitments = Newtonsoft.Json.Linq.JObject.Parse(text)["Commitments"]!.ToObject<Dictionary<string, string>>()!;
                    Assert.Equal(2, commitments.Count);
                }

                // And on a connection read a piece at a time, as a slower link does: whole.
                using var client = await AskForCommitmentsAsync(port, session);
                var (_, whole) = await DrainAsync(client);
                Assert.True(whole);
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }
    }
}
