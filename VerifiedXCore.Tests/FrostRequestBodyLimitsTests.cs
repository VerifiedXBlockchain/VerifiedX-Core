using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The FROST server bounds how much request body it holds: each route takes a body no longer than its own callers
    /// send, the larger bodies of ceremonies are counted as they are read so that one source and one kind of caller
    /// hold a bounded amount, and a connection carries one request at a time on both listeners. Bodies the ceremonies
    /// send are read as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostRequestBodyLimitsTests : IDisposable
    {
        private const int Mb = 1024 * 1024;
        private const int Small = FrostRequestBodyLimits.SmallBodyBytes;
        private const int Largest = FrostRequestBodyLimits.LargestBodyBytes;
        private const long PerSource = FrostRequestBodyLimits.CountedPerSourceBytes;
        private const long PerKind = FrostRequestBodyLimits.CountedPerKindBytes;
        private static readonly string[] ValidatorIps = { "198.51.100.1", "198.51.100.2", "198.51.100.3", "198.51.100.4", "198.51.100.5" };
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly string _sessionId = $"body-limits-{Guid.NewGuid():N}";
        private readonly string _round2;

        public FrostRequestBodyLimitsTests()
        {
            Globals.FrostFFIAvailable = true; // a node whose FROST library passed its check
            // A key ceremony under way here, started by a leader that signs what it sends.
            FrostSessionStorage.DKGSessions[_sessionId] = new DKGSession
            {
                SessionId = _sessionId, SmartContractUID = "sc-body-limits", LeaderAddress = "xBodyLimitsLeader", LeaderSigned = true,
                // As many participants as a ceremony takes: its commitment set may be as long as the server takes.
                ParticipantAddresses = Enumerable.Range(0, FrostSessionStorage.MAX_PARTICIPANTS).Select(i => $"xParticipant{i:D22}").ToList(), StartTimestamp = TimeUtil.GetTime(),
            };
            _round2 = "/frost/dkg/round2/" + _sessionId;
        }

        public void Dispose()
        {
            FrostSessionStorage.DKGSessions.TryRemove(_sessionId, out _);
            Globals.FrostFFIAvailable = _priorLibrary;
        }

        private static FrostConnectionLimits Limits()
        {
            var limits = new FrostConnectionLimits(() => ValidatorIps);
            limits.ReadValidators();
            return limits;
        }

        private static IHost Server(int port, FrostConnectionLimits limits) => new HostBuilder()
            .ConfigureWebHost(web => web
                .UseKestrel(options => FrostServer.ConfigureKestrel(options, port, limits))
                .UseStartup<FrostStartup>())
            .Build();

        [Theory]
        [InlineData("/frost/backup/store", FrostRequestBodyLimits.BackupStoreBodyBytes)]
        [InlineData("/frost/backup/recover", FrostRequestBodyLimits.SmallBodyBytes)]
        [InlineData("/frost/backup/check", FrostRequestBodyLimits.SmallBodyBytes)]
        [InlineData("/frost/sign/abort", FrostRequestBodyLimits.SmallBodyBytes)]
        [InlineData("/frost/dkg/start", FrostRequestBodyLimits.SmallBodyBytes)]
        [InlineData("/frost/dkg/abort", FrostRequestBodyLimits.SmallBodyBytes)]
        [InlineData("/frost/dkg/round1", FrostRequestBodyLimits.SmallBodyBytes)]
        [InlineData("/frost/dkg/share", FrostRequestBodyLimits.SmallBodyBytes)]
        [InlineData("/frost/no/such/route", FrostRequestBodyLimits.SmallBodyBytes)]
        [InlineData("/frost/sign/start", FrostRequestBodyLimits.SigningBodyBytes)]
        [InlineData("/frost/sign/round2/a-session-not-held-here", FrostRequestBodyLimits.SmallBodyBytes)]
        [InlineData("/FROST/SIGN/START", FrostRequestBodyLimits.SigningBodyBytes)]
        [InlineData("/frost/dkg/round2/a-session-not-held-here", FrostRequestBodyLimits.SmallBodyBytes)]
        [InlineData("/frost/dkg/shares/a-session-not-held-here", FrostRequestBodyLimits.SmallBodyBytes)]
        public void A_route_takes_a_body_no_longer_than_its_callers_send(string path, int bytes)
        {
            Assert.Equal(bytes, FrostRequestBodyLimits.MaxBytesFor(path));
        }

        /// <summary>A ceremony's commitment set is taken as long as its own participants make it, up to what the chain's cap makes it.</summary>
        [Theory]
        [InlineData(3)]
        [InlineData(162)]
        [InlineData(200)]
        [InlineData(420)]
        [InlineData(FrostDkgAttestation.MaxParticipants)]
        public void A_commitment_set_is_taken_as_long_as_its_sessions_participants_make_it(int participants)
        {
            var id = $"body-limits-{Guid.NewGuid():N}";
            FrostSessionStorage.DKGSessions[id] = new DKGSession
            {
                SessionId = id, ParticipantAddresses = Enumerable.Range(0, participants).Select(i => $"xParticipant{i:D22}").ToList(), StartTimestamp = TimeUtil.GetTime(),
            };
            try
            {
                var takes = FrostRequestBodyLimits.MaxBytesFor("/frost/dkg/round2/" + id);
                Assert.Equal(Math.Max(Small, FrostRequestBodyLimits.CommitmentSetBytes(participants)), takes);
                Assert.Equal(takes, FrostRequestBodyLimits.MaxBytesFor("/FROST/DKG/ROUND2/" + id + "/"));
                Assert.True(takes <= Largest);
                Assert.True(takes <= PerSource && takes <= PerKind, "one such body fits what a source and a kind of caller may have in progress");
            }
            finally { FrostSessionStorage.DKGSessions.TryRemove(id, out _); }
        }

        /// <summary>
        /// A share batch is taken as long as its session's dealers make it, not as long as any ceremony could: every body for
        /// any session id took 8 MiB, read in full while it trickled in, and a few such bodies held the room every
        /// non-validator caller shares. A session not held here takes a small body (its route answers without reading one).
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(40)]
        [InlineData(162)]
        [InlineData(FrostDkgAttestation.MaxParticipants)]
        public void A_share_batch_is_taken_as_long_as_its_sessions_dealers_make_it(int participants)
        {
            var id = $"body-limits-{Guid.NewGuid():N}";
            FrostSessionStorage.DKGSessions[id] = new DKGSession
            {
                SessionId = id, ParticipantAddresses = Enumerable.Range(0, participants).Select(i => $"xParticipant{i:D22}").ToList(), StartTimestamp = TimeUtil.GetTime(),
            };
            try
            {
                var takes = FrostRequestBodyLimits.MaxBytesFor("/frost/dkg/shares/" + id);
                Assert.Equal(Math.Max(Small, FrostRequestBodyLimits.ShareBatchBytes(participants)), takes);
                Assert.True(takes <= FrostRequestBodyLimits.ShareBatchBodyBytes);
                if (participants <= 162) Assert.True(takes <= 2 * 1024 * 1024, $"{participants} participants take {takes:N0} bytes");
                // The largest batch the coordinator relays for these participants (each share at the most it relays) fits:
                // one dealer's entry, as the batch quotes it, times the other dealers, with the batch's framing.
                var share = new string('a', VerifiedXCore.Bitcoin.Services.FrostMPCService.MaxSealedShareLength);
                var entry = new Newtonsoft.Json.Linq.JObject { [$"xParticipant{1:D22}"] = new Newtonsoft.Json.Linq.JObject { ["511"] = share }.ToString(Newtonsoft.Json.Formatting.None) }
                    .ToString(Newtonsoft.Json.Formatting.None);
                var batchBytes = 256L + (long)Math.Max(0, participants - 1) * System.Text.Encoding.UTF8.GetByteCount(entry);
                Assert.True(batchBytes <= takes || takes == FrostRequestBodyLimits.ShareBatchBodyBytes, $"a batch of {batchBytes:N0} bytes, {takes:N0} taken");
            }
            finally { FrostSessionStorage.DKGSessions.TryRemove(id, out _); }
        }

        /// <summary>
        /// The set the coordinator sends, made with the library's own packages, for the most participants the chain takes:
        /// at a re-key's threshold, at a creation's majority, and with every participant needed to sign.
        /// </summary>
        [Theory]
        [InlineData(FrostDkgAttestation.MaxParticipants, 51)]
        [InlineData(FrostDkgAttestation.MaxParticipants, 67)]
        [InlineData(FrostDkgAttestation.MaxParticipants, 100)]
        [InlineData(420, 67)]
        [InlineData(480, 51)]
        [InlineData(200, 100)]
        public void The_commitment_set_of_the_largest_ceremony_fits_what_its_route_takes(int participants, int thresholdPercent)
        {
            var signers = FrostDkgAttestation.ThresholdFor(participants, thresholdPercent);
            var (package, _, error) = FrostNative.DKGRound1Generate(1, (ushort)participants, (ushort)signers);
            Assert.Equal(FrostNative.SUCCESS, error);
            // As FrostMPCService.CoordinateShareDistribution writes it: each participant's package under its address.
            var set = Enumerable.Range(0, participants).ToDictionary(i => "x" + i.ToString("D33"), _ => package);
            var text = Newtonsoft.Json.JsonConvert.SerializeObject(set);
            var body = Encoding.UTF8.GetByteCount(text);

            Assert.True(body <= FrostRequestBodyLimits.CommitmentSetBytes(participants), $"{participants} participants, {signers} signers: {body} bytes");
            Assert.True(body <= Largest);
            // And it is of the shape the route reads: the set, and each package in it.
            Assert.Null(BoundedJson.Refusal(text, FrostRequestBodyLimits.CeremonyShape));
            Assert.Null(FrostRequestBodyLimits.CommitmentSetRefusal(new Dictionary<string, string> { ["x"] = package }));
        }

        [Fact]
        public async Task A_request_announcing_a_longer_body_than_its_route_takes_is_refused_before_any_of_it_is_read()
        {
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = Server(port, Limits());
            await host.StartAsync();
            try
            {
                var routes = new[]
                {
                    "/frost/backup/store", "/frost/backup/recover", "/frost/backup/check", "/frost/sign/abort",
                    "/frost/dkg/start", "/frost/dkg/abort", "/frost/sign/start", "/frost/sign/round2/" + _sessionId,
                    _round2, "/frost/dkg/shares/" + _sessionId,
                };
                foreach (var route in routes)
                {
                    using var client = new TcpClient();
                    await client.ConnectAsync(IPAddress.Loopback, port);
                    // The headers only: the body they announce is never sent.
                    await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Headers(route, FrostRequestBodyLimits.MaxBytesFor(route) + 1L)));
                    var answer = await FrostConnectionLimitsTests.ReadAsync(client);
                    Assert.True(answer.StartsWith("HTTP/1.1 413", StringComparison.Ordinal), $"{route}: {FirstLine(answer)}");
                }

            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }

        [Theory]
        [InlineData("")]
        [InlineData("Content-Length: 1\r\n")] // a length written beside the pieces does not make the body shorter
        public async Task A_body_sent_in_pieces_is_read_no_further_than_its_route_takes(string lengthHeader)
        {
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = Server(port, Limits());
            await host.StartAsync();
            try
            {
                // Just under the route's size (the pieces' own framing is part of what the server reads) the body is
                // read whole, and the route judges what it says.
                var answer = await PostInPiecesAsync(port, "/frost/backup/store", Json(FrostRequestBodyLimits.BackupStoreBodyBytes - 1024), lengthHeader);
                Assert.True(answer.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), FirstLine(answer));
                Assert.Contains("Missing required fields", answer);

                // Longer, it is not: the route never comes to judge it, and the caller is told why.
                answer = await PostInPiecesAsync(port, "/frost/backup/store", Json(FrostRequestBodyLimits.BackupStoreBodyBytes + 16 * 1024), lengthHeader);
                Assert.True(answer.StartsWith("HTTP/1.1 413", StringComparison.Ordinal), FirstLine(answer));
                Assert.Contains("longer than this route takes", answer);
                Assert.DoesNotContain("Missing required fields", answer);

                // The same on a route that takes more, past its own size.
                answer = await PostInPiecesAsync(port, "/frost/sign/start", Json(FrostRequestBodyLimits.SigningBodyBytes + 16 * 1024), lengthHeader);
                Assert.True(answer.StartsWith("HTTP/1.1 413", StringComparison.Ordinal), FirstLine(answer));
                Assert.Contains("longer than this route takes", answer);
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }

        [Fact]
        public async Task Bodies_as_long_as_the_routes_callers_send_are_read_and_judged_by_their_routes()
        {
            var port = FrostConnectionLimitsTests.FreePortPair();
            var limits = Limits();
            using var host = Server(port, limits);
            await host.StartAsync();
            try
            {
                // A short route, at the size every route takes: its route reads it and finds it is no request of its kind.
                var answer = await PostAsync(port, "/frost/sign/abort", Small);
                Assert.True(answer.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), FirstLine(answer));
                Assert.Contains("SessionId, LeaderAddress and LeaderSignature required", answer);

                // A signing start as long as the largest transaction's: read, and refused for what it says.
                answer = await PostAsync(port, "/frost/sign/start", FrostRequestBodyLimits.SigningBodyBytes);
                Assert.True(answer.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), FirstLine(answer));
                Assert.Contains("Invalid SessionId", answer);

                // A key ceremony's commitment set, at 2 MB, at 13 MB (a re-key's with the most participants the chain
                // takes, past what the server took before) and at the most the server takes: read whole, then refused
                // because this one is not signed by the session's leader.
                foreach (var bytes in new[] { 2 * Mb, 13 * Mb, Largest })
                {
                    answer = await PostAsync(port, _round2, bytes);
                    Assert.True(answer.StartsWith("HTTP/1.1 403", StringComparison.Ordinal), FirstLine(answer));
                    Assert.Contains("signed by its leader", answer);
                }

                // A session of 200 participants takes its own set and no more.
                var smaller = $"body-limits-{Guid.NewGuid():N}";
                FrostSessionStorage.DKGSessions[smaller] = new DKGSession
                {
                    SessionId = smaller, SmartContractUID = "sc-body-limits-200", LeaderAddress = "xBodyLimitsLeader", LeaderSigned = true,
                    ParticipantAddresses = Enumerable.Range(0, 200).Select(i => $"xParticipant{i:D22}").ToList(), StartTimestamp = TimeUtil.GetTime(),
                };
                try
                {
                    var own = FrostRequestBodyLimits.CommitmentSetBytes(200);
                    answer = await PostAsync(port, "/frost/dkg/round2/" + smaller, own);
                    Assert.True(answer.StartsWith("HTTP/1.1 403", StringComparison.Ordinal), FirstLine(answer));
                    using var longer = new TcpClient();
                    await longer.ConnectAsync(IPAddress.Loopback, port);
                    await longer.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Headers("/frost/dkg/round2/" + smaller, own + 1L)));
                    Assert.StartsWith("HTTP/1.1 413", await FrostConnectionLimitsTests.ReadAsync(longer));
                }
                finally { FrostSessionStorage.DKGSessions.TryRemove(smaller, out _); }

                // Its share batch, the same.
                answer = await PostAsync(port, "/frost/dkg/shares/" + _sessionId, 2 * Mb);
                Assert.True(answer.StartsWith("HTTP/1.1 403", StringComparison.Ordinal), FirstLine(answer));
                Assert.Contains("sent by its leader", answer);

                // A signing start as this node's own client sends it (in pieces, without a length), for the most
                // signers a session has and a transaction of 50 coins, then of 1,500: each is read and judged.
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                foreach (var coins in new[] { 50, 1_500 })
                {
                    var start = new FrostSigningStartRequest
                    {
                        SessionId = new string('s', FrostSessionStorage.MAX_SESSION_ID_LENGTH + 1), // the route's first check refuses it
                        MessageHash = new string('a', 64), SmartContractUID = "sc-body-limits", LeaderAddress = "xBodyLimitsLeader",
                        Timestamp = TimeUtil.GetTime(), LeaderSignature = new string('b', 140), ContentSignature = new string('c', 140),
                        SignerAddresses = Enumerable.Range(0, FrostSessionStorage.MAX_PARTICIPANTS).Select(i => $"xSigner{i:D27}").ToList(),
                        RequiredThreshold = 51, WithdrawalRequestHash = new string('d', 64), InputCount = coins,
                        AllInputSighashes = Enumerable.Range(0, coins).Select(_ => new string('e', 64)).ToList(),
                        TxInputOutpoints = Enumerable.Range(0, coins).Select(i => new string('f', 64) + ":" + i).ToList(),
                        BtcTxId = new string('0', 64), UnsignedTxHex = new string('1', 20 + coins * 82 + 86),
                        Prevouts = Enumerable.Range(0, coins).Select(i => new VerifiedXCore.Bitcoin.Models.PinnedWithdrawalCoin
                            { TxId = new string('f', 64), Vout = (uint)i, ValueSats = 2_100_000_000_000_000, ScriptPubKeyHex = new string('2', 68) }).ToList(),
                    };
                    using var response = await http.PostAsJsonAsync($"http://127.0.0.1:{port}/frost/sign/start", start);
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                    Assert.Contains("Invalid SessionId", await response.Content.ReadAsStringAsync());
                }

                // Nothing stays counted once the requests are served.
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() == 0, TimeSpan.FromSeconds(5)));
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }

        [Fact]
        public async Task One_source_holds_a_bounded_amount_of_large_bodies_in_progress_and_other_requests_are_still_served()
        {
            var port = FrostConnectionLimitsTests.FreePortPair();
            var limits = Limits();
            using var host = Server(port, limits);
            await host.StartAsync();
            var held = new List<TcpClient>();
            try
            {
                // Nothing is counted for a body that is announced and not sent.
                held.Add(await BeginAsync(port, Headers(_round2, Largest)));
                Assert.True(SpinWait.SpinUntil(() => limits.Counts().Serving == 1, TimeSpan.FromSeconds(5)));
                Assert.Equal(0, limits.Bodies.Counted());
                held[0].Dispose();

                // This machine has as many of the largest bodies in progress as one source may: each sent but for its
                // last byte, and counted by what has arrived.
                for (var i = 0; i < PerSource / Largest; i++)
                    held.Add(await BeginAsync(port, Headers(_round2, Largest) + new string(' ', Largest - 1)));
                var full = PerSource - PerSource / Largest;
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() == full, TimeSpan.FromSeconds(10)));

                // One more large body, of a size ceremonies send, is told to ask again before any of it is sent.
                using (var extra = await BeginAsync(port, Headers(_round2, 2 * Mb)))
                {
                    var busy = await FrostConnectionLimitsTests.ReadAsync(extra);
                    Assert.True(busy.StartsWith("HTTP/1.1 503", StringComparison.Ordinal), FirstLine(busy));
                }
                Assert.Equal(full, limits.Bodies.Counted());

                // Requests with short bodies and with none are served meanwhile.
                var small = await PostAsync(port, "/frost/sign/abort", Small);
                Assert.True(small.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), FirstLine(small));
                using (var health = await BeginAsync(port, "GET /health HTTP/1.1\r\nHost: frost\r\n\r\n"))
                    Assert.StartsWith("HTTP/1.1 200", await FrostConnectionLimitsTests.ReadAsync(health));

                // When one of the bodies in progress ends, a ceremony's body is taken again.
                held[1].Dispose();
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() == full - (Largest - 1), TimeSpan.FromSeconds(5)));
                var taken = await PostAsync(port, _round2, 2 * Mb);
                Assert.True(taken.StartsWith("HTTP/1.1 403", StringComparison.Ordinal), FirstLine(taken));
                Assert.Contains("signed by its leader", taken);
            }
            finally
            {
                foreach (var client in held) client.Dispose();
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
        public async Task A_body_announced_long_and_sent_slowly_holds_memory_for_what_has_arrived_not_for_its_announced_length()
        {
            var port = FrostConnectionLimitsTests.FreePortPair();
            var limits = Limits();
            using var host = Server(port, limits);
            await host.StartAsync();
            var held = new List<TcpClient>();
            try
            {
                // Share batches announced at the most their route takes, each with only its first 128 KB sent (past
                // the first 64 KB, what arrives is counted).
                const int connections = 8, sent = 128 * 1024;
                var route = "/frost/dkg/shares/" + _sessionId;
                var announced = FrostRequestBodyLimits.MaxBytesFor(route);
                var opening = Headers(route, announced) + Json(announced)[..sent];
                var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                for (var i = 0; i < connections; i++)
                    held.Add(await BeginAsync(port, opening));
                // Every byte sent has been read by the shape check, which made its room before reading.
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() == connections * sent, TimeSpan.FromSeconds(10)));
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

                // Room for the announced lengths would be 64 MB; room for what arrived is at most about twice it, a few MB.
                Assert.True(allocated < connections * (long)announced / 4, $"{allocated:N0} bytes allocated for {connections * sent:N0} bytes received");
            }
            finally
            {
                foreach (var client in held) client.Dispose();
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Theory]
        [InlineData("")]
        [InlineData("Content-Length: 1\r\n")] // a length written beside the pieces does not make the body shorter
        public async Task A_large_body_sent_in_pieces_is_counted_as_it_is_read_and_read_no_further_than_its_source_has_room(string lengthHeader)
        {
            var port = FrostConnectionLimitsTests.FreePortPair();
            var limits = Limits();
            using var host = Server(port, limits);
            await host.StartAsync();
            var held = new List<TcpClient>();
            try
            {
                // A long signing start sent in pieces is read whole and judged by its route.
                var whole = await PostInPiecesAsync(port, "/frost/sign/start", Json(512 * 1024), lengthHeader);
                Assert.True(whole.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), FirstLine(whole));
                Assert.Contains("Invalid SessionId", whole);
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() == 0, TimeSpan.FromSeconds(5)));

                // One in progress is counted by what has been read of it.
                const int begun = 300_000;
                var growing = await BeginAsync(port, PiecesHeaders("/frost/sign/start", lengthHeader) + Piece(new string(' ', begun)));
                held.Add(growing);
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() == begun, TimeSpan.FromSeconds(5)));

                // The same source then has other bodies in progress, until one more byte is all it has room for.
                held.Add(await BeginAsync(port, Headers(_round2, Largest) + new string(' ', Largest - 1)));
                var second = (int)(PerSource - begun - Largest);
                held.Add(await BeginAsync(port, Headers(_round2, second) + new string(' ', second - 1)));
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() == PerSource - 2, TimeSpan.FromSeconds(10)));

                // More of the body in pieces is not read: its request is answered there, unfinished, as one to ask
                // again, and what was counted for it is given back.
                await growing.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Piece(new string(' ', Small))));
                var cutOff = await FrostConnectionLimitsTests.ReadAsync(growing);
                Assert.True(cutOff.StartsWith("HTTP/1.1 503", StringComparison.Ordinal), FirstLine(cutOff));
                Assert.Contains("ask again", cutOff);
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() == PerSource - 2 - begun, TimeSpan.FromSeconds(5)));

                // This node's own client, sending a body in pieces that the source has no room for, gets that answer
                // (the one its retries wait for), not a failure of the route.
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
                using (var busy = await http.PostAsJsonAsync($"http://127.0.0.1:{port}/frost/sign/start", new { Padding = new string('a', 512 * 1024) }))
                {
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
                    Assert.Contains("ask again", await busy.Content.ReadAsStringAsync());
                }
                Assert.True(SpinWait.SpinUntil(() => limits.Bodies.Counted() == PerSource - 2 - begun, TimeSpan.FromSeconds(5)));

                // A short signing start in pieces, as this node's own client sends one, is still read and judged.
                var served = await PostInPiecesAsync(port, "/frost/sign/start", Json(40 * 1024), lengthHeader);
                Assert.True(served.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), FirstLine(served));
                Assert.Contains("Invalid SessionId", served);
            }
            finally
            {
                foreach (var client in held) client.Dispose();
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// The fixture's ceremony run under a coordinator key of its own, its large posts signed for this validator in headers
        /// (FrostCeremonyPostAuth.Add), at the signed-start height; put back afterwards.
        /// </summary>
        private sealed class CeremonyKey : IDisposable
        {
            private readonly DKGSession _session;
            private readonly string? _priorSigner;
            private readonly string _priorValidator = Globals.ValidatorAddress;
            private readonly long _priorHeight = Globals.CeremonyStartSignedHeight;
            private readonly FrostCoordinatorKey _key;
            private readonly string _sessionId;

            public CeremonyKey(string sessionId)
            {
                _sessionId = sessionId;
                _session = FrostSessionStorage.DKGSessions[sessionId];
                _priorSigner = _session.ContentSigner;
                _key = FrostCoordinatorKeys.NewFor($"sc-body-limits-{Guid.NewGuid():N}")!;
                _session.ContentSigner = _key.Address;
                Globals.ValidatorAddress = "xBodyLimitsValidator";
                Globals.CeremonyStartSignedHeight = (Globals.LastBlock?.Height ?? 0) + 1;
            }

            public void Sign(HttpContext context, int bytes)
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "http://x/");
                FrostCeremonyPostAuth.Add(request, FrostCeremonyPostAuth.Round2Step, _sessionId, Globals.ValidatorAddress, bytes, _key.Sign);
                foreach (var header in request.Headers) context.Request.Headers[header.Key] = header.Value.Single();
            }

            public void Dispose()
            {
                _session.ContentSigner = _priorSigner;
                Globals.ValidatorAddress = _priorValidator;
                Globals.CeremonyStartSignedHeight = _priorHeight;
            }
        }

        /// <summary>
        /// A held ceremony's large bodies are no longer counted in the room their kind of caller shares: each is found signed
        /// by the ceremony's key in headers and read in its ceremony's own room, one at a time for the ceremony, so the bodies
        /// one kind of caller sends for a ceremony can neither fill that kind's room nor take another kind's. From the
        /// signed-start height a body without the headers is refused unread, from any caller. (The rooms kinds share still
        /// bound the signing routes' bodies and a backup's, as the tests of those routes show.)
        /// </summary>
        [Fact]
        public async Task A_held_ceremonys_large_bodies_are_read_in_its_own_room_and_take_no_kinds_room()
        {
            using var key = new CeremonyKey(_sessionId);
            var limits = Limits();
            var served = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var inProgress = new List<Task>();

            // A request from the address whose body the route reads whole and which is then served until the test
            // ends: null while it is being served, or its status when it was answered without the route.
            int? Request(string ip, int bytes, bool signed = true)
            {
                var context = new DefaultHttpContext();
                context.Features.Set(limits.TryAdmit(IPAddress.Parse(ip))!);
                context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                context.Request.Method = "POST";
                context.Request.Path = _round2;
                context.Request.ContentLength = bytes;
                if (signed) key.Sign(context, bytes);
                context.Request.Body = new MemoryStream(new byte[bytes]);
                var request = FrostRequestBodyLimits.Bound(context, async () =>
                {
                    var buffer = new byte[Small];
                    while (await context.Request.Body.ReadAsync(buffer) > 0) { }
                    await served.Task;
                });
                if (request.IsCompleted) return context.Response.StatusCode;
                inProgress.Add(request);
                return null;
            }

            var set = FrostRequestBodyLimits.MaxBytesFor(_round2);
            FrostSessionStorage.DKGSessions[_sessionId].StartRemoteIp = "203.0.0.9";
            Assert.Null(Request("203.0.0.9", set));
            Assert.Equal(0, limits.Bodies.CountedInSharedRooms());
            // A second for the ceremony waits for the first: answered "busy" unread. From any caller, of any kind, the one the
            // ceremony was started from too, a body without the headers is refused unread.
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, Request("203.0.0.9", set));
            Assert.Equal(StatusCodes.Status403Forbidden, Request("203.0.0.9", set, signed: false));
            Assert.Equal(StatusCodes.Status403Forbidden, Request("203.0.1.9", set, signed: false));
            Assert.Equal(StatusCodes.Status403Forbidden, Request(ValidatorIps[0], set, signed: false));
            Assert.Equal(0, limits.Bodies.CountedInSharedRooms());

            served.SetResult();
            await Task.WhenAll(inProgress);
            Assert.Equal(0, limits.Bodies.Counted());
            Assert.Equal(StatusCodes.Status200OK, Request("203.0.0.9", set));
        }

        /// <summary>
        /// A signing session's nonce set is taken as long as its signers make it, up to what a signing route takes; a
        /// session not held here takes a small body (its route answers without reading one).
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(200)]
        [InlineData(FrostSessionStorage.MAX_PARTICIPANTS)]
        public void A_nonce_set_is_taken_as_long_as_its_sessions_signers_make_it(int signers)
        {
            var id = $"body-limits-sign-{Guid.NewGuid():N}";
            var session = new SigningSession { SessionId = id, SignerAddresses = Enumerable.Range(0, signers).Select(i => $"xSigner{i:D26}").ToList() };
            FrostSessionStorage.SigningSessions[id] = session;
            try
            {
                var takes = FrostRequestBodyLimits.MaxBytesFor("/frost/sign/round2/" + id);
                Assert.Equal((int)Math.Clamp(session.MaxRound2BodyChars, Small, FrostRequestBodyLimits.SigningBodyBytes), takes);
                Assert.True(takes >= Math.Min(session.MaxRound2BodyChars, FrostRequestBodyLimits.SigningBodyBytes), "what the route reads fits");
            }
            finally { FrostSessionStorage.SigningSessions.TryRemove(id, out _); }
        }

        /// <summary>
        /// Signing starts are read whole before the route can tell who sent them. Counted with the rest of their kind's
        /// bodies, those sent from a few networks (or a few validators) held the room a key ceremony's commitment set
        /// needs, and the set was refused. They are counted apart, a source holding a few of them at most, and the
        /// commitment set is read. A funded validator's signing bodies have a slice of their own: other validators holding
        /// theirs leave its signing start room.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Signing_starts_from_any_caller_do_not_take_the_room_a_ceremonys_bodies_of_the_same_kind_need(bool fromValidators)
        {
            using var key = new CeremonyKey(_sessionId);
            const int Signing = FrostRequestBodyLimits.SigningBodyBytes;
            var sourcesToFill = (int)(FrostRequestBodyLimits.CountedSigningPerKindBytes / FrostRequestBodyLimits.CountedSigningPerSourceBytes);
            var validators = Enumerable.Range(1, sourcesToFill + 2).Select(i => $"198.51.100.{i}").ToArray();
            var limits = new FrostConnectionLimits(() => validators);
            limits.ReadValidators();
            var served = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var inProgress = new List<Task>();
            var commitmentSet = FrostRequestBodyLimits.MaxBytesFor(_round2);
            Assert.True(commitmentSet > Small);

            int? Request(string ip, string path, int bytes)
            {
                var context = new DefaultHttpContext();
                context.Features.Set(limits.TryAdmit(IPAddress.Parse(ip))!);
                context.Request.Method = "POST";
                context.Request.Path = path;
                context.Request.ContentLength = bytes;
                if (path == _round2) key.Sign(context, bytes); // the leader's set, signed for this validator in headers
                context.Request.Body = new MemoryStream(new byte[bytes]);
                var request = FrostRequestBodyLimits.Bound(context, async () =>
                {
                    var buffer = new byte[Small];
                    while (await context.Request.Body.ReadAsync(buffer) > 0) { }
                    await served.Task;
                });
                if (request.IsCompleted) return context.Response.StatusCode;
                inProgress.Add(request);
                return null;
            }

            try
            {
                string Sender(int i) => fromValidators ? validators[i] : $"203.0.{i}.9";
                var perSource = (int)(FrostRequestBodyLimits.CountedSigningPerSourceBytes / Signing);
                // One source sends signing starts on more connections than its part of the count takes: it holds its part.
                Assert.Null(Request(Sender(0), "/frost/sign/start", Signing));
                for (var i = 1; i < perSource; i++) Assert.Null(Request(Sender(0), "/frost/sign/start", Signing));
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, Request(Sender(0), "/frost/sign/start", Signing));
                // Small signing bodies are not counted, and are taken.
                Assert.Null(Request(Sender(0), "/frost/sign/start", Small));

                // Sources enough to hold the kind's whole signing count, each sending on every connection it may hold:
                // together more than all of the kind's bodies could take, were they counted with the rest.
                var taken = perSource;
                for (var sender = 1; sender < sourcesToFill + 1; sender++)
                    for (var i = 0; i < FrostConnectionLimits.PerOtherSource - 1; i++)
                        if (Request(Sender(sender), "/frost/sign/start", Signing) == null) taken++;
                Assert.Equal(FrostConnectionLimits.PerOtherSource, FrostConnectionLimits.PerValidator);
                Assert.True((long)sourcesToFill * (FrostConnectionLimits.PerOtherSource - 1) * Signing + commitmentSet > PerKind, "enough to fill the kind's whole count");
                // Each holds its part: validators each in a slice of their own, other sources until their shared count is full.
                Assert.Equal(fromValidators ? (sourcesToFill + 1) * perSource : FrostRequestBodyLimits.CountedSigningPerKindBytes / Signing, taken);

                // Another caller of the same kind sends a key ceremony's commitment set: it is read.
                var honest = Sender(sourcesToFill + 1);
                Assert.Null(Request(honest, _round2, commitmentSet));
                // Its own large signing start: a validator's is taken, in its own slice; another caller's waits for room
                // among the signing bodies its kind shares.
                if (fromValidators) Assert.Null(Request(honest, "/frost/sign/start", Signing));
                else Assert.Equal(StatusCodes.Status503ServiceUnavailable, Request(honest, "/frost/sign/start", Signing));
            }
            finally
            {
                served.TrySetResult();
                await Task.WhenAll(inProgress);
            }
            Assert.Equal(0, limits.Bodies.Counted());
        }

        [Fact]
        public async Task The_listener_speaks_http_1_1_only_also_to_a_client_that_offers_http_2()
        {
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = Server(port, Limits());
            await host.StartAsync();
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/health")
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                };
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(HttpVersion.Version11, response.Version);

                // A client offering HTTP/2 over plain HTTP falls back to HTTP/1.1 on its own, so the listener's setting is
                // read as well: one listener, HTTP/1.1 only.
                var kestrel = host.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
                var listenersProperty = typeof(KestrelServerOptions).GetProperty("CodeBackedListenOptions", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.True(listenersProperty != null, "this runtime's Kestrel keeps its listeners elsewhere: read their protocols from there");
                var listeners = (IEnumerable<ListenOptions>)listenersProperty!.GetValue(kestrel)!;
                Assert.Equal(new[] { HttpProtocols.Http1 }, listeners.Select(listener => listener.Protocols));
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }

        /// <summary>
        /// A body sent in pieces is held to its route's shape whatever length is written beside the pieces, a zero
        /// included: the route never comes to build it.
        /// </summary>
        [Theory]
        [InlineData("")]
        [InlineData("Content-Length: 0\r\n")]
        [InlineData("Content-Length: 1\r\n")]
        public async Task A_body_sent_in_pieces_is_held_to_its_routes_shape_whatever_length_is_written_beside_it(string lengthHeader)
        {
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = Server(port, Limits());
            await host.StartAsync();
            try
            {
                // Far more entries than any route's request holds, each an empty object.
                var wide = "{\"Backups\":[" + string.Join(",", Enumerable.Repeat("{}", 20_000)) + "]}";
                foreach (var route in new[] { "/frost/backup/store", "/frost/backup/recover", "/frost/dkg/shares/" + _sessionId })
                {
                    var answer = await PostInPiecesAsync(port, route, wide, lengthHeader);
                    Assert.True(answer.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), route + ": " + FirstLine(answer));
                    Assert.Contains("The request body is refused", answer);
                }

                // A body of the route's shape sent the same way is read, and the route judges what it says.
                var plain = await PostInPiecesAsync(port, "/frost/backup/store", Json(4 * 1024), lengthHeader);
                Assert.True(plain.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), FirstLine(plain));
                Assert.Contains("Missing required fields", plain);
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }

        private static string Headers(string route, long contentLength) =>
            $"POST {route} HTTP/1.1\r\nHost: frost\r\nContent-Type: application/json\r\nContent-Length: {contentLength}\r\n\r\n";

        private static string PiecesHeaders(string route, string lengthHeader) =>
            $"POST {route} HTTP/1.1\r\nHost: frost\r\nContent-Type: application/json\r\n{lengthHeader}Transfer-Encoding: chunked\r\n\r\n";

        private static string Piece(string data) => $"{data.Length:x}\r\n{data}\r\n";

        private const string LastPiece = "0\r\n\r\n";

        /// <summary>
        /// A JSON object of exactly <paramref name="bytes"/>, of a shape routes take: the length is white space, which the
        /// shape check reads past, not one long text value, which it refuses.
        /// </summary>
        private static string Json(int bytes)
        {
            const string open = "{\"Padding\":\"a\"", close = "}";
            return open + new string(' ', bytes - open.Length - close.Length) + close;
        }

        /// <summary>A new connection on which <paramref name="sent"/> has been written.</summary>
        private static async Task<TcpClient> BeginAsync(int port, string sent)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(sent));
            return client;
        }

        /// <summary>Posts a JSON body of exactly <paramref name="bytes"/>, its length announced, on a new connection; the server's answer.</summary>
        private static async Task<string> PostAsync(int port, string route, int bytes)
        {
            using var client = await BeginAsync(port, Headers(route, bytes) + Json(bytes));
            return await FrostConnectionLimitsTests.ReadAsync(client);
        }

        /// <summary>Posts the body whole, in pieces, on a new connection; the server's answer.</summary>
        private static async Task<string> PostInPiecesAsync(int port, string route, string body, string lengthHeader)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            try
            {
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(PiecesHeaders(route, lengthHeader) + Piece(body[..(body.Length / 2)]) + Piece(body[(body.Length / 2)..]) + LastPiece));
            }
            catch (IOException) { } // the server stopped reading
            return await FrostConnectionLimitsTests.ReadAsync(client);
        }

        private static string FirstLine(string answer) => answer.Split("\r\n")[0];
    }
}
