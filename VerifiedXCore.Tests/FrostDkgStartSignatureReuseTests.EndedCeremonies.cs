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

        /// <summary>
        /// The node's real server, this process its validator. Its sockets have no send buffer: Windows takes an answer of any size into one at
        /// once, the server is done with it, and the one asking still gets it whole long after. Without one an answer goes as fast as it is read.
        /// </summary>
        private static IHost RealServer(int port)
        {
            var limits = new FrostConnectionLimits(() => Array.Empty<string>());
            limits.ReadValidators();
            return new HostBuilder()
                .ConfigureWebHost(web => web.UseKestrel(options => FrostServer.ConfigureKestrel(options, port, limits))
                    .UseSockets(sockets => sockets.CreateBoundListenSocket = at =>
                    {
                        var listener = Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.SocketTransportOptions.CreateDefaultBoundListenSocket(at);
                        listener.SendBufferSize = 0;
                        return listener;
                    }).UseStartup<FrostStartup>())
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
        private static async Task<(long Bytes, bool Whole)> DrainAsync(TcpClient client, long atLeast = 0)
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
                    if (tail == "0\r\n\r\n" && total >= atLeast) return (total, true); // the last piece of the answer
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

        /// <summary>The leader's signed read of the Round 1 commitments, as its node reads it, at once: the commitments answered.</summary>
        private async Task<Dictionary<string, string>> ReadCommitmentsAsync(int port, DKGSession session)
        {
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/frost/dkg/round1/{session.SessionId}");
            FrostReadAuth.Sign(request, FrostReadAuth.DkgRound1, session.SessionId, Leader.Address, m => SignedBy(Leader, m));
            using var answer = await http.SendAsync(request);
            var text = await answer.Content.ReadAsStringAsync();
            Assert.True(answer.StatusCode == HttpStatusCode.OK, text);
            return Newtonsoft.Json.Linq.JObject.Parse(text)["Commitments"]!.ToObject<Dictionary<string, string>>()!;
        }

        /// <summary>
        /// While one reader is sent every Round 1 commitment of a ceremony held here and does not read it, other readers, of that
        /// ceremony or of any other, get this validator's own commitment, the entry a coordinator takes from it; once that answer
        /// ends, the whole set again.
        /// </summary>
        [Fact]
        public async Task WhileOneReaderIsSentAWholeRound1Set_ReadersOfEveryCeremonyGetThisValidatorsOwnCommitment()
        {
            await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var session = WithCommitments(8);
            session.Round1Commitments[Globals.ValidatorAddress] = "this validator's own";
            var another = WithCommitments(2);
            another.Round1Commitments[Globals.ValidatorAddress] = "its own in another";
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = RealServer(port);
            await host.StartAsync();
            try
            {
                var unread = await AskForCommitmentsAsync(port, session);
                Assert.True(SpinWait.SpinUntil(() => FrostSessionStorage.WholeRound1SetAnswers == 1, TimeSpan.FromSeconds(10)), "the whole set was never being sent");

                var meanwhile = await ReadCommitmentsAsync(port, session);
                Assert.Equal(new[] { Globals.ValidatorAddress }, meanwhile.Keys);
                Assert.Equal("this validator's own", meanwhile[Globals.ValidatorAddress]);
                var ofAnother = await ReadCommitmentsAsync(port, another);
                Assert.Equal(new[] { Globals.ValidatorAddress }, ofAnother.Keys);
                Assert.Equal("its own in another", ofAnother[Globals.ValidatorAddress]);

                unread.Dispose();
                Assert.True(SpinWait.SpinUntil(() => FrostSessionStorage.WholeRound1SetAnswers == 0, TimeSpan.FromSeconds(20)), "the unread answer never ended");
                Assert.Equal(9, (await ReadCommitmentsAsync(port, session)).Count);
                Assert.Equal(3, (await ReadCommitmentsAsync(port, another)).Count);
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }

        /// <summary>An unread answer with a ceremony's whole Round 1 set ends when the leader gives the ceremony up.</summary>
        [Fact]
        public async Task AnUnreadRound1Answer_EndsWhenItsCeremonyIsGivenUp()
        {
            await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var session = WithCommitments(8);
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = RealServer(port);
            await host.StartAsync();
            try
            {
                using var unread = await AskForCommitmentsAsync(port, session);
                Assert.True(SpinWait.SpinUntil(() => FrostSessionStorage.WholeRound1SetAnswers == 1, TimeSpan.FromSeconds(10)), "the whole set was never being sent");

                var t = TimeUtil.GetTime();
                var abort = new FrostDKGAbortRequest
                {
                    SessionId = session.SessionId, LeaderAddress = Leader.Address, Timestamp = t,
                    LeaderSignature = SignedBy(Leader, FrostDKGAbortRequest.Message(session.SessionId, Leader.Address, t)),
                };
                using (var http = new HttpClient())
                using (var answer = await http.PostAsync($"http://127.0.0.1:{port}/frost/dkg/abort", new StringContent(JsonConvert.SerializeObject(abort), Encoding.UTF8, "application/json")))
                    Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
                Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(session.SessionId));

                // At the pace asked it would be sent for minutes yet; given up, it ends now.
                Assert.True(SpinWait.SpinUntil(() => FrostSessionStorage.WholeRound1SetAnswers == 0, TimeSpan.FromSeconds(5)), "the answer is still being sent for a ceremony that was given up");
                var (_, whole) = await DrainAsync(unread);
                Assert.False(whole);
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }

        /// <summary>
        /// Answers sent before on the same connection give a ceremony's answer no more time: one not read is closed at its own
        /// hold limit, however many answers went ahead of it.
        /// </summary>
        [Fact]
        public async Task AnUnreadRound1Answer_IsClosedAtItsHoldLimit_WhateverWasSentBeforeOnItsConnection()
        {
            await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var priorPace = FrostPeerKeyBackup.MinAnswerBytesPerSecond;
            FrostPeerKeyBackup.MinAnswerBytesPerSecond = 1024 * 1024;
            var session = WithCommitments(8);
            Assert.True(FrostStartup.CeremonyAnswerHoldLimit(8L * 1024 * 1024 + 4096) < TimeSpan.FromSeconds(25));
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = RealServer(port);
            await host.StartAsync();
            try
            {
                using var signed = new HttpRequestMessage(HttpMethod.Get, "http://frost/");
                FrostReadAuth.Sign(signed, FrostReadAuth.DkgRound1, session.SessionId, Leader.Address, m => SignedBy(Leader, m));
                var headers = string.Concat(signed.Headers.Select(h => $"{h.Key}: {h.Value.Single()}\r\n"));
                using var client = new TcpClient { ReceiveBufferSize = 8 * 1024 };
                await client.ConnectAsync(IPAddress.Loopback, port);
                // Small answers first, each timed at the server's own minimum, then the ceremony's: all on one connection, nothing read.
                var ahead = string.Concat(Enumerable.Repeat("GET /health HTTP/1.1\r\nHost: frost\r\n\r\n", 100));
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(ahead + $"GET /frost/dkg/round1/{session.SessionId} HTTP/1.1\r\nHost: frost\r\n{headers}\r\n"));
                await Task.Delay(TimeSpan.FromSeconds(40));
                var (bytes, whole) = await DrainAsync(client, atLeast: 8L * 1024 * 1024); // the small answers end as it does
                Assert.False(whole, $"an answer nobody read for 40 seconds was still being sent ({bytes} bytes)");
            }
            finally
            {
                FrostPeerKeyBackup.MinAnswerBytesPerSecond = priorPace;
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>A Round 2 waiting for its ceremony (another Round 2 of it is under way) ends when the leader gives the ceremony up.</summary>
        [Fact]
        public async Task ARound2Request_EndsWhenItsCeremonyIsGivenUp()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var session = HeldCeremony(4);
            await session.Gate.WaitAsync(); // another Round 2 of the ceremony is under way
            try
            {
                var request = SendRound(server, "round2", session.SessionId, "{}");
                Assert.False(await Ends(request, TimeSpan.FromSeconds(1)));

                var t = TimeUtil.GetTime();
                var abort = new FrostDKGAbortRequest
                {
                    SessionId = session.SessionId, LeaderAddress = Leader.Address, Timestamp = t,
                    LeaderSignature = SignedBy(Leader, FrostDKGAbortRequest.Message(session.SessionId, Leader.Address, t)),
                };
                var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/abort", body: JsonConvert.SerializeObject(abort));
                Assert.True(status == HttpStatusCode.OK, body);
                Assert.True(await Ends(request, TimeSpan.FromSeconds(5)), "a Round 2 request goes on for a ceremony that was given up");
            }
            finally { session.Gate.Release(); }
        }

        /// <summary>The Round 2 answer, every share made here, that is not read has its connection closed.</summary>
        [Fact]
        public async Task ARound2AnswerThatIsNotRead_HasItsConnectionClosed()
        {
            await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var priorPace = FrostPeerKeyBackup.MinAnswerBytesPerSecond;
            FrostPeerKeyBackup.MinAnswerBytesPerSecond = 1024 * 1024; // closes within seconds; the server's own minimum gives hours
            var session = HeldCeremony(4);
            session.GeneratedSharesJson = new string('s', 8 * 1024 * 1024);
            session.Round2Secret = "made";
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = RealServer(port);
            await host.StartAsync();
            try
            {
                using var client = new TcpClient { ReceiveBufferSize = 8 * 1024 };
                await client.ConnectAsync(IPAddress.Loopback, port);
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                    $"POST /frost/dkg/round2/{session.SessionId} HTTP/1.1\r\nHost: frost\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{{}}"));
                var first = new byte["HTTP/1.1 200".Length];
                using (var answered = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                    for (int read = 0, more = 1; read < first.Length && more > 0; read += more) more = await client.GetStream().ReadAsync(first.AsMemory(read), answered.Token);
                Assert.Equal("HTTP/1.1 200", Encoding.ASCII.GetString(first));
                await Task.Delay(TimeSpan.FromSeconds(30)); // nothing else read meanwhile
                var (bytes, whole) = await DrainAsync(client);
                Assert.False(whole, $"an answer nobody read for 30 seconds was still being sent ({bytes} bytes)");
            }
            finally
            {
                FrostPeerKeyBackup.MinAnswerBytesPerSecond = priorPace;
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>A body being read for a ceremony that the hourly clean-up removes ends with it.</summary>
        [Fact]
        public async Task ABodyBeingRead_EndsWhenTheCleanUpRemovesItsCeremony()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var limits = OneValidator();
            var old = HeldCeremony(160);
            try
            {
                var read = await BeingRead(server, limits, old);
                old.StartTimestamp = TimeUtil.GetTime() - 3700;
                FrostSessionStorage.CleanupOldSessions();
                Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(old.SessionId));
                Assert.True(await Ends(read, TimeSpan.FromSeconds(10)), "a body is still read for a ceremony that was removed");
                Assert.True(SpinWait.SpinUntil(() => FrostSessionStorage.DkgReservedCount == 0, TimeSpan.FromSeconds(5)));
            }
            finally { ServePosts(); }
        }

        /// <summary>
        /// The leader's signed Round 2 set, read in full, waits for its ceremony (another Round 2 of it is under way). When the
        /// leader gives the ceremony up, the server ends the request at once: the body read and the memory taken for it are let
        /// go, not held until the wait for the ceremony runs out.
        /// </summary>
        [Fact]
        public async Task ARound2SetWaitingForItsCeremony_IsLetGoWhenTheCeremonyIsGivenUp()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var limits = OneValidator();
            var session = HeldCeremony(160);
            var path = $"/frost/dkg/round2/{session.SessionId}";
            var set = "{}" + new string(' ', FrostRequestBodyLimits.MaxBytesFor(path) - 2);
            var headers = PostHeaders(FrostCeremonyPostAuth.Round2Step, session.SessionId, Leader);
            headers[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(Leader, FrostDkgLeaderAuth.ContentMessage("ROUND2", session.SessionId, set));
            var place = limits.TryAdmit(IPAddress.Parse(StartedFrom))!;
            await session.Gate.WaitAsync(); // another Round 2 of the ceremony is under way
            try
            {
                var request = server.SendAsync(c =>
                {
                    c.Features.Set(place);
                    c.Request.Method = "POST";
                    c.Request.Path = path;
                    c.Connection.RemoteIpAddress = IPAddress.Parse(StartedFrom);
                    c.Request.ContentLength = set.Length;
                    c.Request.ContentType = "application/json";
                    c.Request.Body = new System.IO.MemoryStream(Encoding.UTF8.GetBytes(set));
                    foreach (var h in headers) c.Request.Headers[h.Key] = h.Value;
                });
                // Read in full, its memory taken, and waiting for the ceremony.
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() >= set.Length, TimeSpan.FromSeconds(10)), "the set was never read");
                Assert.Equal(1, FrostSessionStorage.DkgReservedCount);
                Assert.False(await Ends(request, TimeSpan.FromSeconds(1)));

                var t = TimeUtil.GetTime();
                var abort = new FrostDKGAbortRequest
                {
                    SessionId = session.SessionId, LeaderAddress = Leader.Address, Timestamp = t,
                    LeaderSignature = SignedBy(Leader, FrostDKGAbortRequest.Message(session.SessionId, Leader.Address, t)),
                };
                var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/abort", body: JsonConvert.SerializeObject(abort));
                Assert.True(status == HttpStatusCode.OK, body);

                // The server lets go of the body and its memory, well before the 30 seconds a Round 2 waits for its ceremony.
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() == 0 && FrostSessionStorage.DkgReservedCount == 0, TimeSpan.FromSeconds(5)),
                    $"the set is still held: {limits.Bodies.Counted()} bytes counted, {FrostSessionStorage.DkgReservedCount} rooms taken");
            }
            finally { session.Gate.Release(); place.Dispose(); }
        }
    }
}
