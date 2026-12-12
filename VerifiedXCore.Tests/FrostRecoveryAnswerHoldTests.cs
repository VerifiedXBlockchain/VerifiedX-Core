using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A recovery answer holds one of the node's places for answers only while it is being read at a real pace, and never
    /// past a limit: a requester that does not read its answer, or reads it too slowly, has its connection closed and the
    /// place given back. One validator holds few enough places that a handful of them cannot hold them all. A requester
    /// that reads its answer, also over a modest link, gets all of it. Requests go to the node's real server.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostRecoveryAnswerHoldTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly Block? _priorLastBlock = Globals.LastBlock;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly int _priorPace = FrostPeerKeyBackup.MinAnswerBytesPerSecond;
        private readonly TimeSpan _priorHoldLimit = FrostPeerKeyBackup.AnswerHoldLimit;
        private readonly PrivateKey _key = new("secp256k1");
        private readonly string _pub;
        private readonly string _me;
        private const string Peer = "xPeerThatKeepsBackups0000000000000";

        public FrostRecoveryAnswerHoldTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"recoveryhold_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FrostFFIAvailable = true;
            _pub = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            _me = AccountData.GetHumanAddress(_pub);

            // The requester is an active validator: its REGISTER is in the last block. This process is the peer it asks.
            var tip = new Block
            {
                Height = 50, Hash = "h50-" + Guid.NewGuid().ToString("N"),
                Transactions = new List<VfxTx> { new VfxTx
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = _me, ToAddress = _me, Hash = "reg-me",
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = _me, IPAddress = "10.0.7.2", FrostPublicKey = _pub, IsS3C = false }),
                } },
            };
            BlockchainData.GetBlocks().InsertSafe(tip);
            Globals.LastBlock = tip;
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = Peer;
            VBTCValidatorRegistry.InvalidateCache();
        }

        public void Dispose()
        {
            FrostPeerKeyBackup.MinAnswerBytesPerSecond = _priorPace;
            FrostPeerKeyBackup.AnswerHoldLimit = _priorHoldLimit;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.IsChainSynced = _priorSynced;
            Globals.LastBlock = _priorLastBlock!;
            Globals.ValidatorAddress = _priorValidator!;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>The peer holds this many backups of the longest length for the requester: its answer is that many times 160 KB.</summary>
        private void KeepBackups(int count)
        {
            var blob = new string('e', FrostPeerKeyBackup.MaxBlobChars);
            for (var i = 0; i < count; i++)
                Assert.True(FrostPeerKeyBackup.SaveBackup(new FrostPeerKeyBackup
                {
                    OwnerAddress = _me, SmartContractUID = "vault-held:" + i, EncryptedBlob = blob, PlaintextHash = new string('a', 64), GroupPublicKey = "02" + new string('b', 64),
                }));
        }

        private string SignedRecovery()
        {
            var timestamp = TimeUtil.GetTime();
            return JsonConvert.SerializeObject(new
            {
                RequesterAddress = _me, PeerAddress = Peer, Timestamp = timestamp,
                Signature = SignatureService.CreateSignature(FrostKeyBackupService.BuildRecoverySignMessage(_me, Peer, timestamp), _key, _pub),
            });
        }

        private static IHost Server(int port)
        {
            var limits = new FrostConnectionLimits(() => Array.Empty<string>());
            limits.ReadValidators();
            return new HostBuilder()
                .ConfigureWebHost(web => web.UseKestrel(options => FrostServer.ConfigureKestrel(options, port, limits)).UseStartup<FrostStartup>())
                .Build();
        }

        /// <summary>Sends a signed recovery request on a new connection that takes in little at a time, and reads nothing of the answer.</summary>
        private async Task<TcpClient> AskWithoutReadingAsync(int port)
        {
            var body = SignedRecovery();
            var client = new TcpClient { ReceiveBufferSize = 8 * 1024 };
            await client.ConnectAsync(IPAddress.Loopback, port);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"POST /frost/backup/recover HTTP/1.1\r\nHost: frost\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}"));
            return client;
        }

        private static bool Within(TimeSpan time, Func<bool> holds)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < time)
            {
                if (holds()) return true;
                Thread.Sleep(50);
            }
            return holds();
        }

        [Fact]
        public async Task An_answer_that_is_not_read_gives_its_place_back_long_before_the_hold_limit()
        {
            KeepBackups(FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace);
            var answers = FrostPeerKeyBackup.AnswersInProgress;
            var before = answers.Held;
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = Server(port);
            await host.StartAsync();
            try
            {
                using var client = await AskWithoutReadingAsync(port);
                Assert.True(Within(TimeSpan.FromSeconds(10), () => answers.Held == before + FrostPeerKeyBackup.AnswerBatchBytes), "the answer never took its place");

                // Nothing is read: the answer stands still, and the pace asked of it closes the connection within seconds.
                // The hold limit, two minutes, has no part in it.
                Assert.True(FrostPeerKeyBackup.AnswerHoldLimit >= TimeSpan.FromMinutes(1));
                Assert.True(Within(TimeSpan.FromSeconds(40), () => answers.Held == before), "an answer nobody reads still holds its place");
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }

        [Fact]
        public async Task An_answer_holds_its_place_no_longer_than_the_hold_limit_however_it_is_read()
        {
            KeepBackups(FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace);
            // A reader no pace would close: only the limit on how long a place is held ends its answer.
            FrostPeerKeyBackup.MinAnswerBytesPerSecond = 1;
            FrostPeerKeyBackup.AnswerHoldLimit = TimeSpan.FromSeconds(3);
            var answers = FrostPeerKeyBackup.AnswersInProgress;
            var before = answers.Held;
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = Server(port);
            await host.StartAsync();
            try
            {
                using var client = await AskWithoutReadingAsync(port);
                Assert.True(Within(TimeSpan.FromSeconds(10), () => answers.Held == before + FrostPeerKeyBackup.AnswerBatchBytes), "the answer never took its place");
                Assert.True(Within(TimeSpan.FromSeconds(20), () => answers.Held == before), "the answer held its place past the limit");

                // The requester's next request is answered: its place is its own again.
                using var again = await AskWithoutReadingAsync(port);
                Assert.True(Within(TimeSpan.FromSeconds(10), () => answers.Held == before + FrostPeerKeyBackup.AnswerBatchBytes), "the next answer took no place");
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }

        [Fact]
        public async Task A_requester_that_reads_its_answer_gets_all_of_it_also_over_a_modest_link()
        {
            const int backups = 12;
            KeepBackups(backups);
            var answers = FrostPeerKeyBackup.AnswersInProgress;
            var before = answers.Held;
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = Server(port);
            await host.StartAsync();
            try
            {
                // As the owner's node reads a peer's answer, at once.
                using (var http = new HttpClient())
                using (var answer = await http.PostAsync($"http://127.0.0.1:{port}/frost/backup/recover", new StringContent(SignedRecovery(), Encoding.UTF8, "application/json")))
                {
                    Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                    var read = await FrostKeyBackupService.ReadRecoveryAnswerAsync(await answer.Content.ReadAsStreamAsync(), namesAContract: _ => true);
                    Assert.True(read!.Complete);
                    Assert.Equal(backups, read.Items.Count);
                }

                // And over a link of a few hundred KB a second, with pauses: slower than validators are, faster than the
                // pace asked. The whole answer arrives.
                using var slow = await AskWithoutReadingAsync(port);
                var stream = slow.GetStream();
                var buffer = new byte[64 * 1024];
                long total = 0;
                var tail = new StringBuilder();
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed < TimeSpan.FromSeconds(60))
                {
                    var n = await stream.ReadAsync(buffer);
                    if (n == 0) break;
                    total += n;
                    tail.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    if (tail.Length > 64) tail.Remove(0, tail.Length - 64);
                    if (tail.ToString().EndsWith("0\r\n\r\n", StringComparison.Ordinal)) break; // the last piece of the answer
                    await Task.Delay(200);
                }
                Assert.EndsWith("]}\r\n0\r\n\r\n", tail.ToString());
                Assert.True(total > (long)backups * FrostPeerKeyBackup.MaxBlobChars, $"{total:N0} bytes of the answer arrived");
                Assert.True(Within(TimeSpan.FromSeconds(5), () => answers.Held == before));
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }

        [Fact]
        public void A_handful_of_validators_holding_every_place_they_may_leave_places_for_the_others()
        {
            var answers = FrostPeerKeyBackup.AnswersInProgress;
            var before = answers.Held;
            var held = new List<IDisposable>();
            try
            {
                for (var validator = 0; validator < 5; validator++)
                {
                    var own = 0;
                    while (true)
                    {
                        var place = answers.Hold("xHoldsItsPlaces" + validator, FrostPeerKeyBackup.AnswerBatchBytes, null);
                        if (!place.Granted) break;
                        held.Add(place);
                        own++;
                    }
                    Assert.Equal(FrostPeerKeyBackup.AnswersAtOncePerValidator, own);
                }
                // A validator recovering its shares is still answered.
                var recovering = answers.Hold("xRecoveringValidator", FrostPeerKeyBackup.AnswerBatchBytes, null);
                held.Add(recovering);
                Assert.True(recovering.Granted);
            }
            finally { foreach (var place in held) place.Dispose(); }
            Assert.Equal(before, answers.Held);
        }
    }
}
