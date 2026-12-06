using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node reads another validator's answer to a FROST request only up to the length an honest answer can have: a
    /// longer one fails its request before any of it is parsed, and counts against the validator that sent it alone.
    /// Driven through FrostMPCService.CoordinateSigningCeremony and FrostKeyBackupService's broadcasts against
    /// validators answering over HTTP, through clients that read as much as the node's own do.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostPeerAnswerLimitTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly HttpClient _priorSigning = FrostMPCService.SigningHttpForTests;
        private readonly HttpClient _priorBackup = FrostKeyBackupService.BackupHttpForTests;
        private readonly HttpClient _priorPins = FrostMPCService.PinsHttpForTests;
        private readonly bool _priorFfi = Globals.FrostFFIAvailable;
        private readonly string _address;

        public FrostPeerAnswerLimitTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"answer_limit_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            _address = AccountData.GetHumanAddress(pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = _address, PublicKey = pub, PrivateKey = "0" + key.secret.ToString("x") });
        }

        public void Dispose()
        {
            FrostMPCService.SigningHttpForTests = _priorSigning;
            FrostKeyBackupService.BackupHttpForTests = _priorBackup;
            FrostMPCService.PinsHttpForTests = _priorPins;
            Globals.FrostFFIAvailable = _priorFfi;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>A client over <paramref name="handler"/> that reads as long an answer as the node's own client does.</summary>
        private static HttpClient ReadingAs(HttpClient own, HttpMessageHandler handler) =>
            new(handler) { MaxResponseContentBufferSize = own.MaxResponseContentBufferSize };

        /// <summary>A valid answer with one more member: a list of numbers that makes it <paramref name="bytes"/> long.</summary>
        private static string Padded(object answer, int bytes)
        {
            var o = JObject.FromObject(answer);
            o["Padding"] = new JArray(Enumerable.Repeat(1, bytes / 2));
            return o.ToString(Formatting.None);
        }

        /// <summary>Three holders at 10.0.0.1-3 that answer every signing round; the ones in <see cref="Pads"/> pad every answer.</summary>
        private sealed class Holders : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC" };
            public readonly HashSet<string> Pads = new();
            public int PadBytes;
            /// <summary>Padded answers are sent as a stream that states no length, and this counts what was read of them.</summary>
            public Streamed? Stream;
            public readonly List<string> Round2Bodies = new();
            private readonly Dictionary<string, string> _commitments = new();

            public Holders()
            {
                foreach (var address in AddressOf.Values) _commitments[address] = FrostSigningMalformedCommitmentTests.Commitment();
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                var session = path.Split('/').Last();
                object body = new { Success = true };
                if (path.StartsWith("/frost/sign/round1/"))
                    body = new { Success = true, SessionId = session, Nonces = new Dictionary<string, string> { [me] = _commitments[me] } };
                else if (path.StartsWith("/frost/sign/round2/"))
                {
                    var set = await request.Content!.ReadAsStringAsync(ct);
                    lock (Round2Bodies) Round2Bodies.Add(set);
                    body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                }
                else if (path.StartsWith("/frost/sign/share/"))
                    body = new { Success = true, SessionId = session, Shares = new Dictionary<string, string> { [me] = FrostTestShares.Of(me) } };
                var text = Pads.Contains(me) ? Padded(body, PadBytes) : JsonConvert.SerializeObject(body);
                if (Stream != null && Pads.Contains(me)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = Stream.Content(text) };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
            }
        }

        /// <summary>Answers sent in pieces with no length stated; <see cref="MostRead"/> is the most that was read of any one.</summary>
        private sealed class Streamed
        {
            public const int Piece = 16 * 1024;
            private long _mostRead;
            public long MostRead => Interlocked.Read(ref _mostRead);

            public HttpContent Content(string text) => new Pieces(this, Encoding.UTF8.GetBytes(text));

            private sealed class Pieces : HttpContent
            {
                private readonly Streamed _owner;
                private readonly byte[] _bytes;
                public Pieces(Streamed owner, byte[] bytes) { _owner = owner; _bytes = bytes; }

                protected override bool TryComputeLength(out long length) { length = 0; return false; }

                protected override async Task SerializeToStreamAsync(System.IO.Stream stream, TransportContext? context)
                {
                    for (var at = 0; at < _bytes.Length; at += Piece)
                    {
                        await stream.WriteAsync(_bytes.AsMemory(at, Math.Min(Piece, _bytes.Length - at)));
                        long read = at + Piece, most;
                        while (read > (most = Interlocked.Read(ref _owner._mostRead)) && Interlocked.CompareExchange(ref _owner._mostRead, read, most) != most) { }
                    }
                }
            }
        }

        private static async Task<string[]> SignersSentRound2(Holders holders)
        {
            var validators = holders.AddressOf.Select(kv => new VBTCValidator { ValidatorAddress = kv.Value, IPAddress = kv.Key, IsActive = true }).ToList();
            FrostMPCService.SigningHttpForTests = ReadingAs(FrostMPCService.SigningHttpForTests, holders);
            Globals.FrostFFIAvailable = true;
            await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), "vault:1", validators, 51);
            var set = JsonConvert.DeserializeObject<Dictionary<string, string>>(Assert.Single(holders.Round2Bodies.Distinct()))!;
            return set.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        }

        [Fact]
        public async Task ASigningAnswerLongerThanAnyHonestOne_IsNotRead_AndTheOthersSignWithoutItsSender()
        {
            var holders = new Holders { PadBytes = 4 * 1024 * 1024 };
            holders.Pads.Add("xB");

            Assert.Equal(new[] { "xA", "xC" }, await SignersSentRound2(holders));
        }

        [Fact]
        public async Task ASigningAnswerThatStatesNoLength_IsReadOnlyToTheLimit()
        {
            var holders = new Holders { PadBytes = 4 * 1024 * 1024, Stream = new Streamed() };
            holders.Pads.Add("xB");

            Assert.Equal(new[] { "xA", "xC" }, await SignersSentRound2(holders));
            // Reading stopped at the limit: at most one more piece was taken than the limit holds.
            Assert.InRange(holders.Stream.MostRead, 1, FrostPeerHttp.AnswerBytes + Streamed.Piece);
        }

        [Fact]
        public async Task SigningAnswersOfHonestLength_AreAllRead()
        {
            // An answer padded to a quarter of the limit is longer than any honest one, and still read.
            var holders = new Holders { PadBytes = FrostPeerHttp.AnswerBytes / 4 };
            holders.Pads.Add("xB");

            Assert.Equal(new[] { "xA", "xB", "xC" }, await SignersSentRound2(holders));
        }

        /// <summary>Peers at 10.0.1.1-2 that store a backup and answer with its hash; the ones in <see cref="Pads"/> pad the answer.</summary>
        private sealed class BackupPeers : HttpMessageHandler
        {
            public readonly HashSet<string> Pads = new();
            public int PadBytes;
            public int Stores;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var path = request.RequestUri!.AbsolutePath;
                object body;
                if (path == "/frost/backup/check")
                    body = new { Success = true, HasBackup = false, HashMatch = false };
                else
                {
                    Interlocked.Increment(ref Stores);
                    var blob = JObject.Parse(await request.Content!.ReadAsStringAsync(ct))["EncryptedBlob"]!.Value<string>()!;
                    body = new { Success = true, StoredHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blob))).ToLower() };
                }
                var text = Pads.Contains(request.RequestUri.Host) ? Padded(body, PadBytes) : JsonConvert.SerializeObject(body);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
            }
        }

        private static readonly FrostValidatorKeyStore Share = new()
        {
            KeyPackage = "{\"signing_share\":\"" + new string('1', 64) + "\"}", PubkeyPackage = "{\"verifying_key\":\"02" + new string('a', 64) + "\"}",
            GroupPublicKey = "02" + new string('a', 64), ParticipantOrderJson = "[\"xP1\",\"xP2\"]", // the peers are the key's other holders
        };

        private static List<VBTCValidator> Peers() => new()
        {
            new VBTCValidator { ValidatorAddress = "xP1", IPAddress = "10.0.1.1", IsActive = true },
            new VBTCValidator { ValidatorAddress = "xP2", IPAddress = "10.0.1.2", IsActive = true },
        };

        [Fact]
        public async Task ABackupAnswerLongerThanAnyHonestOne_IsNotRead_AndItsSenderIsNotCountedAsHoldingTheBackup()
        {
            var peers = new BackupPeers { PadBytes = 16 * 1024 * 1024 };
            peers.Pads.Add("10.0.1.2");
            FrostKeyBackupService.BackupHttpForTests = ReadingAs(FrostKeyBackupService.BackupHttpForTests, peers);

            Assert.Equal((1, 1), await FrostKeyBackupService.BroadcastBackupToValidators(_address, "sc-1", Share, Peers()));
            // The periodic re-broadcast asks first whether the peer holds the backup: neither that answer nor the
            // store's is read from the peer that pads them.
            Assert.Equal((1, 0, 1), await FrostKeyBackupService.SmartBroadcastBackupToValidators(_address, "sc-1", Share, Peers()));
        }

        /// <summary>Validators at 45.33.1.1-2 that answer for a vault's pins; the ones in <see cref="Pads"/> pad the answer.</summary>
        private sealed class PinPeers : HttpMessageHandler
        {
            public readonly Dictionary<string, object> PinsOf = new();
            public readonly HashSet<string> Pads = new();
            public int PadBytes;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var host = request.RequestUri!.Host;
                var body = new { Success = true, ValidatorAddress = host, ConcurrencyMode = true, Pins = PinsOf[host] };
                var text = Pads.Contains(host) ? Padded(body, PadBytes) : JsonConvert.SerializeObject(body);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") });
            }
        }

        private static object[] PinsOver(int withdrawals, int coinsEach, string tag) => Enumerable.Range(0, withdrawals).Select(w => (object)new
        {
            WithdrawalRequestHash = $"{tag}-{w}", BtcTxId = new string('b', 64),
            Outpoints = Enumerable.Range(0, coinsEach).Select(c => $"{w:x8}{c:x8}{new string('a', 48)}:{c}").ToList(),
            PinnedAt = 1_790_000_000L, Reclaimable = w % 2 == 0, ReclaimReason = "open withdrawal",
        }).ToArray();

        private static List<VBTCValidator> PinValidators() => new()
        {
            new VBTCValidator { ValidatorAddress = "xV1", IPAddress = "45.33.1.1", IsActive = true },
            new VBTCValidator { ValidatorAddress = "xV2", IPAddress = "45.33.1.2", IsActive = true },
        };

        [Fact]
        public async Task AVaultsPins_AreReadWhenThereAreManyOfThem_AndWhateverElseTheAnswerHoldsIsPassedOver()
        {
            // 200 signed withdrawals of 100 coins each: over a megabyte of pins. The second validator's answer, the same
            // pins with as much padding again, is still within the limit and read for its pins alone.
            var peers = new PinPeers { PadBytes = 2 * 1024 * 1024 };
            peers.PinsOf["45.33.1.1"] = PinsOver(200, 100, "w");
            peers.PinsOf["45.33.1.2"] = PinsOver(200, 100, "w");
            peers.Pads.Add("45.33.1.2");
            Assert.True(JsonConvert.SerializeObject(peers.PinsOf["45.33.1.1"]).Length > FrostPeerHttp.AnswerBytes);
            FrostMPCService.PinsHttpForTests = ReadingAs(FrostMPCService.PinsHttpForTests, peers);

            var (answered, pins) = await FrostMPCService.FetchContractPins("vault:1", PinValidators());

            Assert.True(answered);
            Assert.Equal(200, pins.Count);
            Assert.All(pins, p => Assert.Equal(100, p.Outpoints.Count));
            Assert.Equal(100, pins.Count(p => p.Reclaimable));
        }

        [Fact]
        public async Task APinsAnswerLongerThanTheLimit_IsNotRead_AndTheOtherValidatorsPinsAre()
        {
            var peers = new PinPeers { PadBytes = 2 * FrostPeerHttp.PinsAnswerBytes };
            peers.PinsOf["45.33.1.1"] = PinsOver(2, 3, "held");
            peers.PinsOf["45.33.1.2"] = PinsOver(2, 3, "padded");
            peers.Pads.Add("45.33.1.2");
            FrostMPCService.PinsHttpForTests = ReadingAs(FrostMPCService.PinsHttpForTests, peers);

            var (answered, pins) = await FrostMPCService.FetchContractPins("vault:1", PinValidators());

            Assert.True(answered);
            Assert.Equal(new[] { "held-0", "held-1" }, pins.Select(p => p.WithdrawalRequestHash).OrderBy(h => h, StringComparer.Ordinal).ToArray());
        }

        [Fact]
        public async Task BackupAnswersOfHonestLength_AreAllRead()
        {
            var peers = new BackupPeers { PadBytes = FrostPeerHttp.ShortAnswerBytes / 4 };
            peers.Pads.Add("10.0.1.2");
            FrostKeyBackupService.BackupHttpForTests = ReadingAs(FrostKeyBackupService.BackupHttpForTests, peers);

            Assert.Equal((2, 0), await FrostKeyBackupService.BroadcastBackupToValidators(_address, "sc-1", Share, Peers()));
            Assert.Equal((2, 0, 0), await FrostKeyBackupService.SmartBroadcastBackupToValidators(_address, "sc-1", Share, Peers()));
            Assert.Equal(4, peers.Stores);
        }
    }
}
