using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A signing start, and a held session's Round 2, whose leader's signature is in its headers are judged before a body
    /// over 64 KB is read: one found signed by a leader that may lead for the vault is counted in a slice of the leader's
    /// own, and is read while other callers' bodies fill the count their kind shares; one whose headers do not verify
    /// is refused unread and counted with its network; one without them is counted as before. The leader's node sends the
    /// start with the headers and asks again when it is answered busy. Driven through the FROST server's body limits
    /// (FrostRequestBodyLimits.Bound, the middleware ahead of every route), its signing start route, and the leader's
    /// FrostMPCService.CoordinateSigningCeremony.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostSigningPreAuthTests : IDisposable
    {
        private const int Signing = FrostRequestBodyLimits.SigningBodyBytes;
        private const int Small = FrostRequestBodyLimits.SmallBodyBytes;
        private readonly string _root;
        private readonly string? _priorPath;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly VerifiedXCore.EllipticCurve.PrivateKey _key;
        private readonly string _pub;
        private readonly string _leader;
        private readonly string _vault = "pre-auth-vault-" + Guid.NewGuid().ToString("N");
        private readonly List<Task> _inProgress = new();
        private readonly TaskCompletionSource _served = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FrostSigningPreAuthTests()
        {
            _priorPath = Globals.CustomPath;
            _root = Path.Combine(Path.GetTempPath(), $"sign_preauth_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_root);
            Globals.CustomPath = _root;
            DbContext.Initialize();
            Globals.FrostFFIAvailable = true;
            FrostSignatureChecks.Clear();
            FrostReadAuth.ForgetVerifiedReads();
            FrostSigningPreAuth.ForgetReading();
            _key = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1");
            _pub = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            _leader = AccountData.GetHumanAddress(_pub);
            // The leader asked to withdraw from the vault, and the withdrawal is not completed: it may lead its signing.
            VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!.Insert(new VBTCWithdrawalRequest
            {
                RequestorAddress = _leader, SmartContractUID = _vault, TransactionHash = "pre-auth-request", Amount = 0.1M,
                BTCDestination = "tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx", OriginalUniqueId = "u1", OriginalSignature = "s", Status = VBTCWithdrawalStatus.Requested,
            });
        }

        public void Dispose()
        {
            _served.TrySetResult();
            Task.WhenAll(_inProgress).GetAwaiter().GetResult();
            FrostSignatureChecks.Clear();
            FrostReadAuth.ForgetVerifiedReads();
            FrostSigningPreAuth.ForgetReading();
            Globals.FrostFFIAvailable = _priorLibrary;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorPath;
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private static FrostConnectionLimits Limits()
        {
            var limits = new FrostConnectionLimits(() => new[] { "198.51.100.1" });
            limits.ReadValidators();
            return limits;
        }

        private string Sign(string message, VerifiedXCore.EllipticCurve.PrivateKey? key = null, string? pub = null) =>
            SignatureService.CreateSignature(message, key ?? _key, pub ?? _pub);

        /// <summary>The headers a leader's node sends with a signing start (FrostSigningPreAuth.Add).</summary>
        private Dictionary<string, string> StartHeaders(string sessionId, long? timestamp = null, string? leader = null, string? signature = null, string? vault = null)
        {
            var ts = timestamp ?? TimeUtil.GetTime();
            var who = leader ?? _leader;
            var request = new HttpRequestMessage(HttpMethod.Post, "http://203.0.113.1/frost/sign/start");
            FrostSigningPreAuth.Add(request, new FrostSigningStartRequest
            {
                SessionId = sessionId, LeaderAddress = who, Timestamp = ts, SmartContractUID = vault ?? _vault,
                LeaderSignature = signature ?? Sign($"{sessionId}.{who}.{ts}"),
            });
            return request.Headers.ToDictionary(h => h.Key, h => h.Value.Single());
        }

        /// <summary>
        /// Sends a request with a body of <paramref name="bytes"/> from <paramref name="ip"/>: its status when it was answered
        /// at once, null while its body is being read (its route holds it until the test ends). <paramref name="read"/> says
        /// whether the route read anything of it.
        /// </summary>
        private bool _chunked;

        private int? Request(FrostConnectionLimits limits, string ip, string path, int bytes, IDictionary<string, string>? headers, out bool[] read)
        {
            var context = new DefaultHttpContext();
            var place = limits.TryAdmit(IPAddress.Parse(ip));
            Assert.NotNull(place);
            context.Features.Set(place!);
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            context.Request.Method = "POST";
            context.Request.Path = path;
            // A leader's node sends its start in pieces (its JSON is written as it is sent): no length is announced.
            if (_chunked) context.Request.Headers["Transfer-Encoding"] = "chunked";
            else context.Request.ContentLength = bytes;
            context.Request.Body = new MemoryStream(new byte[bytes]);
            foreach (var h in headers ?? new Dictionary<string, string>()) context.Request.Headers[h.Key] = h.Value;
            var wasRead = read = new bool[1];
            var request = FrostRequestBodyLimits.Bound(context, async () =>
            {
                wasRead[0] = true;
                var buffer = new byte[Small];
                while (await context.Request.Body.ReadAsync(buffer) > 0) { }
                await _served.Task;
            });
            if (request.IsCompleted)
            {
                place!.Dispose(); // the connection closes once answered
                return context.Response.StatusCode;
            }
            _inProgress.Add(request);
            return null;
        }

        private int? Request(FrostConnectionLimits limits, string ip, string path, int bytes, IDictionary<string, string>? headers = null) =>
            Request(limits, ip, path, bytes, headers, out _);

        /// <summary>Signing starts without headers from enough networks to hold all the signing room their kind shares.</summary>
        private static void FillSharedSigningCount(Func<string, string, int, int?> send)
        {
            var networks = (int)(FrostRequestBodyLimits.CountedSigningPerKindBytes / FrostRequestBodyLimits.CountedSigningPerSourceBytes);
            var perNetwork = (int)(FrostRequestBodyLimits.CountedSigningPerSourceBytes / Signing);
            for (var n = 0; n < networks; n++)
                for (var i = 0; i < perNetwork; i++)
                    Assert.Null(send($"203.0.{n}.9", "/frost/sign/start", Signing));
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, send("203.0.250.9", "/frost/sign/start", Signing));
        }

        /// <summary>The address the <paramref name="i"/>th bad signature into a network's count is sent from: one address uses only a few of it.</summary>
        private static string Spread(string ip, int i)
        {
            var bytes = IPAddress.Parse(ip).GetAddressBytes();
            bytes[^1] = (byte)(bytes[^1] + i / FrostSignatureChecks.FailuresPerAddressAMinute);
            return new IPAddress(bytes).ToString();
        }

        private static bool NetworkHasChecksLeft(string ip)
        {
            var source = new FrostSignatureChecks.Source("net:" + RemoteIp.Group(IPAddress.Parse(ip)), Shared: false);
            if (FrostSignatureChecks.TryReserve(source) is not { } place) return false;
            FrostSignatureChecks.Release(place);
            return true;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_flood_of_large_starts_without_headers_does_not_refuse_a_start_its_leader_signed(bool chunked)
        {
            _chunked = chunked;
            var limits = Limits();
            FillSharedSigningCount((ip, path, bytes) => Request(limits, ip, path, bytes));
            const string honest = "192.0.2.7";

            // The leader's node, in a network of its own, sends a large start without the headers: counted with the rest
            // of its kind, as before, and there is no room.
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, Request(limits, honest, "/frost/sign/start", Signing));
            // With them, found signed by a leader that may lead for the vault: read, in the leader's own part.
            Assert.Null(Request(limits, honest, "/frost/sign/start", Signing, StartHeaders("s-" + Guid.NewGuid().ToString("N")), out var read));
            Assert.True(read[0]);
            // Its other sessions too (a transaction's other inputs), from any network.
            for (var i = 0; i < 4; i++)
                Assert.Null(Request(limits, $"198.18.{i}.1", "/frost/sign/start", Signing, StartHeaders("s-" + Guid.NewGuid().ToString("N"))));

            _served.TrySetResult();
            Task.WhenAll(_inProgress).GetAwaiter().GetResult();
            Assert.Equal(0, limits.Bodies.Counted());
            // Once the bodies are read, a start without the headers is taken as before.
            Assert.NotEqual(StatusCodes.Status503ServiceUnavailable, Request(limits, honest, "/frost/sign/start", Signing));
        }

        /// <summary>
        /// The headers name no receiver: a copy of them, sent with a body from another network, has a part of its own and
        /// leaves the leader's; a second from one network while the first is being read, and one for a session open here,
        /// are counted with their kind.
        /// </summary>
        [Fact]
        public void A_copy_of_a_leaders_headers_does_not_take_the_leaders_own_part()
        {
            var limits = Limits();
            FillSharedSigningCount((ip, path, bytes) => Request(limits, ip, path, bytes));
            var first = StartHeaders("s-" + Guid.NewGuid().ToString("N"));
            var second = StartHeaders("s-" + Guid.NewGuid().ToString("N"));
            // Copies of two of the leader's starts, sent from another network before the leader's own arrive.
            Assert.Null(Request(limits, "198.18.0.1", "/frost/sign/start", Signing, first));
            Assert.Null(Request(limits, "198.18.0.1", "/frost/sign/start", Signing, second));
            // A second copy from that network while the first is being read: counted with its kind, and there is no room.
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, Request(limits, "198.18.0.1", "/frost/sign/start", Signing, first));
            // The leader's own, from its network: read.
            Assert.Null(Request(limits, "192.0.2.7", "/frost/sign/start", Signing, first));
            Assert.Null(Request(limits, "192.0.2.7", "/frost/sign/start", Signing, second));

            // A session open here: its start may be the leader's own after a copy opened it, which the route takes.
            // Counted as before.
            var open = "s-" + Guid.NewGuid().ToString("N");
            Assert.True(FrostSessionStorage.SigningSessions.TryAdd(open, new SigningSession { SessionId = open, LeaderAddress = _leader }));
            try { Assert.Equal(StatusCodes.Status503ServiceUnavailable, Request(limits, "192.0.2.7", "/frost/sign/start", Signing, StartHeaders(open))); }
            finally { FrostSessionStorage.DropSigningSession(open); }
        }

        /// <summary>A node without the leader's key signs nothing: it sends no headers, and its start is counted as before.</summary>
        [Theory]
        [InlineData("F")]
        [InlineData("ERROR")]
        [InlineData("")]
        public void A_start_with_no_signature_is_sent_without_the_headers(string signature)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "http://203.0.113.1/frost/sign/start");
            FrostSigningPreAuth.Add(request, new FrostSigningStartRequest { SessionId = "s", LeaderAddress = _leader, Timestamp = 1, SmartContractUID = _vault, LeaderSignature = signature });
            Assert.Empty(request.Headers);
        }

        public static IEnumerable<object[]> BadStarts() => new[]
        {
            new object[] { "a signature that does not verify", StatusCodes.Status403Forbidden, true },
            new object[] { "a leader that may not lead for the vault", StatusCodes.Status403Forbidden, true },
            new object[] { "a session this validator opened before", StatusCodes.Status409Conflict, true },
            new object[] { "a session id of a key ceremony", StatusCodes.Status403Forbidden, true },
            new object[] { "headers that are not all there", StatusCodes.Status400BadRequest, true },
            // An honest node with a wrong clock: refused, as the route refuses it, but not counted.
            new object[] { "a time too far from the validator's clock", StatusCodes.Status400BadRequest, false },
        };

        [Theory]
        [MemberData(nameof(BadStarts))]
        public void A_start_whose_headers_do_not_hold_is_refused_before_its_body_is_read_and_costs_its_networks_checks(string what, int status, bool counted)
        {
            var limits = Limits();
            const string sender = "203.0.113.50";
            var other = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1");
            var otherPub = "04" + Convert.ToHexString(other.publicKey().toString()).ToLowerInvariant();
            var stranger = AccountData.GetHumanAddress(otherPub);

            Dictionary<string, string> Bad()
            {
                var id = "s-" + Guid.NewGuid().ToString("N");
                switch (what)
                {
                    case "a signature that does not verify":
                        return StartHeaders(id, signature: Sign($"{id}.{_leader}.{TimeUtil.GetTime()}", other, otherPub));
                    case "a leader that may not lead for the vault":
                        var ts = TimeUtil.GetTime();
                        return StartHeaders(id, ts, stranger, Sign($"{id}.{stranger}.{ts}", other, otherPub));
                    case "a time too far from the validator's clock":
                        return StartHeaders(id, TimeUtil.GetTime() - FrostSessionStorage.SIGNING_START_MAX_AGE_SECONDS - 60);
                    case "a session this validator opened before":
                        FrostSessionStorage.NoteSigningStart(id);
                        return StartHeaders(id);
                    case "headers that are not all there":
                        var partial = StartHeaders(id);
                        partial.Remove(FrostSigningPreAuth.VaultHeader);
                        return partial;
                    default:
                        return StartHeaders("0123456789abcdef:" + id);
                }
            }

            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
            {
                Assert.Equal(status, Request(limits, Spread(sender, i), "/frost/sign/start", Signing, Bad(), out var read));
                Assert.False(read[0], $"{what}: the body was read");
            }
            // Each one cost the network a check: it has none left this minute. Another network's are its own.
            Assert.Equal(!counted, NetworkHasChecksLeft(sender));
            Assert.True(NetworkHasChecksLeft("203.0.114.50"));
            Assert.Equal(0, limits.Bodies.Counted());
        }

        /// <summary>A start whose body is small is not judged by its headers: nothing of it is counted.</summary>
        [Fact]
        public void A_small_start_is_read_as_before_whatever_its_headers()
        {
            var limits = Limits();
            var bad = StartHeaders("s-" + Guid.NewGuid().ToString("N"), signature: "not-a-signature");
            Assert.Null(Request(limits, "203.0.113.50", "/frost/sign/start", Small, bad, out var read));
            Assert.True(read[0]);
            Assert.True(NetworkHasChecksLeft("203.0.113.50"));
        }

        private SigningSession HeldRound2Session()
        {
            var ts = TimeUtil.GetTime();
            var session = new SigningSession
            {
                SessionId = "r2-" + Guid.NewGuid().ToString("N"), LeaderAddress = _leader, LeaderStartTimestamp = ts, StartTimestamp = ts,
                SmartContractUID = _vault, MessageHash = new string('a', 64), RequiredThreshold = 51,
                // A watched vault's session (its start was signed in full): Round 2 is taken from any address.
                StartContentSignature = "start-content-signature",
                // Signers enough that its nonce set may be several times 64 KB.
                SignerAddresses = Enumerable.Range(0, 200).Select(i => $"xSigner{i:D3}").ToList(),
            };
            session.LeaderStartSignature = Sign($"{session.SessionId}.{_leader}.{ts}");
            Assert.True(FrostSessionStorage.SigningSessions.TryAdd(session.SessionId, session));
            Assert.True(FrostRequestBodyLimits.MaxBytesFor("/frost/sign/round2/" + session.SessionId) > 2 * Small);
            return session;
        }

        private static Dictionary<string, string> Round2Headers(SigningSession session, string? signature = null, string? leader = null) => new()
        {
            [FrostSigningPreAuth.LeaderHeader] = leader ?? session.LeaderAddress,
            [FrostSigningPreAuth.TimestampHeader] = session.LeaderStartTimestamp.ToString(),
            [FrostSigningPreAuth.SignatureHeader] = signature ?? session.LeaderStartSignature!,
        };

        [Fact]
        public void A_held_sessions_round_2_signed_by_its_leader_is_counted_as_the_leaders_and_a_bad_one_is_refused_unread()
        {
            var limits = Limits();
            var session = HeldRound2Session();
            try
            {
                var path = "/frost/sign/round2/" + session.SessionId;
                var size = (int)FrostRequestBodyLimits.MaxBytesFor(path);
                FillSharedSigningCount((ip, p, bytes) => Request(limits, ip, p, bytes));

                // Without the leader's headers: counted with its kind, as before, and there is no room.
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, Request(limits, "192.0.2.7", path, size));
                // Headers that do not hold, refused unread and counted with the network.
                var other = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1");
                var otherPub = "04" + Convert.ToHexString(other.publicKey().toString()).ToLowerInvariant();
                var forged = Round2Headers(session, SignatureService.CreateSignature($"{session.SessionId}.{session.LeaderAddress}.{session.LeaderStartTimestamp}", other, otherPub));
                Assert.Equal(StatusCodes.Status403Forbidden, Request(limits, "203.0.113.50", path, size, forged, out var forgedRead));
                Assert.False(forgedRead[0]);
                Assert.Equal(StatusCodes.Status403Forbidden, Request(limits, "203.0.113.50", path, size, Round2Headers(session, leader: "xNotTheLeader"), out var wrongRead));
                Assert.False(wrongRead[0]);
                for (var i = 2; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(StatusCodes.Status403Forbidden, Request(limits, Spread("203.0.113.50", i), path, size, Round2Headers(session, leader: "xNotTheLeader")));
                Assert.False(NetworkHasChecksLeft("203.0.113.50"));

                // The leader's own: read, in its own part.
                Assert.Null(Request(limits, "192.0.2.7", path, size, Round2Headers(session), out var read));
                Assert.True(read[0]);
            }
            finally { FrostSessionStorage.DropSigningSession(session.SessionId); }
        }

        /// <summary>
        /// Through the FROST server's pipeline, on a connection placed as another caller's: a large start found signed
        /// from its headers reaches the route, which refuses a body that names another session than its headers, and holds
        /// one that names the same to its own checks.
        /// </summary>
        [Fact]
        public async Task The_route_holds_a_start_found_signed_to_what_its_headers_named()
        {
            var limits = Limits();
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            async Task<(int Code, string Body)> Post(string bodySession, string headerSession)
            {
                var ts = TimeUtil.GetTime();
                var start = new FrostSigningStartRequest
                {
                    SessionId = bodySession, MessageHash = new string('a', 64), SmartContractUID = _vault, LeaderAddress = _leader, Timestamp = ts,
                    LeaderSignature = Sign($"{headerSession}.{_leader}.{ts}"), SignerAddresses = new List<string> { "xA", "xB" }, RequiredThreshold = 51,
                    WithdrawalRequestHash = "pre-auth-request", UnsignedTxHex = "00",
                    // A transaction of many inputs: a start well over 64 KB.
                    AllInputSighashes = Enumerable.Range(0, 2000).Select(i => i.ToString("x64")).ToList(),
                };
                var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(start));
                Assert.True(bytes.Length > 2 * Small);
                var headers = StartHeaders(headerSession, ts, signature: start.LeaderSignature);
                var place = limits.TryAdmit(IPAddress.Parse("192.0.2.7"));
                Assert.NotNull(place);
                try
                {
                    var context = await server.SendAsync(c =>
                    {
                        c.Features.Set(place!);
                        c.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.7");
                        c.Request.Method = "POST";
                        c.Request.Path = "/frost/sign/start";
                        c.Request.ContentType = "application/json";
                        c.Request.ContentLength = bytes.Length;
                        c.Request.Body = new MemoryStream(bytes);
                        foreach (var h in headers) c.Request.Headers[h.Key] = h.Value;
                    });
                    return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
                }
                finally { place!.Dispose(); }
            }

            var (differs, differsBody) = await Post("s-body-" + Guid.NewGuid().ToString("N"), "s-headers-" + Guid.NewGuid().ToString("N"));
            Assert.True(differs == StatusCodes.Status400BadRequest, differsBody);
            Assert.Contains("does not name the session", differsBody);

            // The same session in both: past this check, held to the route's own (the payment's transaction here is not one).
            var same = "s-" + Guid.NewGuid().ToString("N");
            var (code, body) = await Post(same, same);
            Assert.DoesNotContain("does not name the session", body);
            Assert.Contains("Unauthorized signing request", body);
            Assert.Equal(StatusCodes.Status403Forbidden, code);
            Assert.Equal(0, limits.Bodies.Counted());
        }

        /// <summary>The leader's node: holders at 10.0.0.1-3, each answering its first signing start "busy".</summary>
        private sealed class BusyOnce : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC" };
            public readonly Dictionary<string, int> Starts = new();
            public readonly List<(Dictionary<string, string> Headers, FrostSigningStartRequest Body)> Sent = new();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var host = request.RequestUri!.Host;
                if (request.RequestUri.AbsolutePath == "/frost/sign/start")
                {
                    var body = JsonConvert.DeserializeObject<FrostSigningStartRequest>(await request.Content!.ReadAsStringAsync(ct))!;
                    int tries;
                    lock (Starts)
                    {
                        Starts[host] = tries = Starts.GetValueOrDefault(host) + 1;
                        Sent.Add((request.Headers.ToDictionary(h => h.Key, h => h.Value.Single()), body));
                    }
                    return tries == 1
                        ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"Success\":false}") }
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Success\":true}") };
                }
                // Every holder took the start; the ceremony ends at Round 1, which is not what is looked at here.
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task The_leader_sends_its_start_with_its_signature_in_the_headers_and_asks_again_when_busy(bool signedByTheWallet)
        {
            var handler = new BusyOnce();
            var validators = handler.AddressOf.Select(kv => new VBTCValidator { ValidatorAddress = kv.Value, IPAddress = kv.Key, IsActive = true }).ToList();
            var priorHttp = FrostMPCService.SigningHttpForTests;
            FrostMPCService.SigningHttpForTests = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            try
            {
                // A node leading with its own key (an account in its wallet), or for a web wallet that signed in advance.
                var bytes = new byte[32];
                new Random(11).NextBytes(bytes);
                bytes[0] = 0x11;
                var leader = signedByTheWallet ? _leader : (await AccountData.RestoreAccount(Convert.ToHexString(bytes).ToLowerInvariant()))!.Address;
                // A web wallet's signing: the owner signed the start's "{session}.{leader}.{timestamp}" in advance.
                var walletSession = "wallet-" + Guid.NewGuid().ToString("N");
                var walletTime = TimeUtil.GetTime() - 120;
                var auth = signedByTheWallet
                    ? new PreSignedLeaderAuth { SessionId = walletSession, StartTimestamp = walletTime, StartSignature = Sign($"{walletSession}.{_leader}.{walletTime}") }
                    : null;
                await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), _vault, validators, 51, coordinatorAddress: leader, preSignedAuth: auth);

                // Each holder was asked twice: busy, then taken.
                Assert.All(handler.AddressOf.Keys, ip => Assert.Equal(2, handler.Starts[ip]));
                Assert.Equal(6, handler.Sent.Count);
                foreach (var (headers, body) in handler.Sent)
                {
                    Assert.Equal(body.SessionId, headers[FrostSigningPreAuth.SessionHeader]);
                    Assert.Equal(body.LeaderAddress, headers[FrostSigningPreAuth.LeaderHeader]);
                    Assert.Equal(body.Timestamp.ToString(), headers[FrostSigningPreAuth.TimestampHeader]);
                    Assert.Equal(body.LeaderSignature, headers[FrostSigningPreAuth.SignatureHeader]);
                    Assert.Equal(_vault, headers[FrostSigningPreAuth.VaultHeader]);
                    if (signedByTheWallet)
                    {
                        Assert.Equal(walletSession, headers[FrostSigningPreAuth.SessionHeader]);
                        Assert.Equal(auth!.StartSignature, headers[FrostSigningPreAuth.SignatureHeader]);
                    }
                    // What a validator checks before it reads the body.
                    Assert.Equal(leader, headers[FrostSigningPreAuth.LeaderHeader]);
                    Assert.True(SignatureService.VerifySignature(leader, $"{body.SessionId}.{leader}.{body.Timestamp}", headers[FrostSigningPreAuth.SignatureHeader]));
                }
            }
            finally { FrostMPCService.SigningHttpForTests = priorHttp; }
        }
    }
}
