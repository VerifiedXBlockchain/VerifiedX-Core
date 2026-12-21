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
            FrostPeerKeyBackup.ForgetStoreRequests();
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

        /// <summary>A request as a requester on the build before nonces signs it.</summary>
        private string SignedWithoutNonce(long? at = null)
        {
            var timestamp = at ?? TimeUtil.GetTime();
            return JsonConvert.SerializeObject(new
            {
                RequesterAddress = _me, PeerAddress = Peer, Timestamp = timestamp,
                Signature = SignatureService.CreateSignature(FrostKeyBackupService.BuildRecoverySignMessage(_me, Peer, timestamp), _key, _pub),
            });
        }

        /// <summary>A request as the requester's node signs it now: with a nonce of its own under the signature.</summary>
        private string SignedOnce(long? timestamp = null, string? nonce = null, PrivateKey? signedBy = null)
        {
            var at = timestamp ?? TimeUtil.GetTime();
            nonce ??= FrostKeyBackupService.NewRecoveryNonce();
            var key = signedBy ?? _key;
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return JsonConvert.SerializeObject(new
            {
                RequesterAddress = _me, PeerAddress = Peer, Timestamp = at, Nonce = nonce,
                Signature = SignatureService.CreateSignature(FrostKeyBackupService.BuildRecoverySignMessage(_me, Peer, at, nonce), key, pub),
            });
        }

        private static async Task<(HttpStatusCode Status, string Body)> Post(HttpClient client, string request)
        {
            using var answer = await client.PostAsync("/frost/backup/recover", new StringContent(request, Encoding.UTF8, "application/json"));
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task A_signed_recovery_request_is_answered_once_and_its_copies_use_none_of_the_requesters_count()
        {
            KeepBackups(1);
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            var answers = FrostPeerKeyBackup.AnswersInProgress;
            var before = answers.Held;

            var request = SignedOnce();
            var first = await Post(client, request);
            Assert.Equal(HttpStatusCode.OK, first.Status);
            Assert.Contains("vault-held:0", first.Body);

            // The same request again, more often than the requester may be answered in a window: each refused, with no
            // backup, no place and none of the requester's answers used.
            for (var i = 0; i < 3 * FrostPeerKeyBackup.RecoveryAnswersPerRequesterAWindow; i++)
            {
                var copy = await Post(client, request);
                Assert.Equal(HttpStatusCode.Conflict, copy.Status);
                Assert.DoesNotContain("vault-held", copy.Body);
            }
            Assert.Equal(before, answers.Held);
            Assert.Equal(1, FrostPeerKeyBackup.RecoveryRequestsRemembered(_me));

            // The requester's own next requests are answered, as many as its window still holds.
            for (var i = 1; i < FrostPeerKeyBackup.RecoveryAnswersPerRequesterAWindow; i++)
                Assert.Equal(HttpStatusCode.OK, (await Post(client, SignedOnce())).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(client, SignedOnce())).Status);
        }

        [Fact]
        public async Task Two_requests_signed_in_the_same_second_are_both_answered()
        {
            KeepBackups(1);
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            var second = TimeUtil.GetTime();

            Assert.Equal(HttpStatusCode.OK, (await Post(client, SignedOnce(second))).Status);
            Assert.Equal(HttpStatusCode.OK, (await Post(client, SignedOnce(second))).Status);
        }

        [Fact]
        public async Task A_request_without_a_nonce_from_a_requester_on_an_earlier_build_is_still_answered()
        {
            KeepBackups(1);
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            var answers = FrostPeerKeyBackup.AnswersInProgress;
            var before = answers.Held;
            var now = TimeUtil.GetTime();

            var request = SignedWithoutNonce(now - 2);
            var older = await Post(client, request);
            Assert.Equal(HttpStatusCode.OK, older.Status);
            Assert.Contains("vault-held:0", older.Body);

            // The same request again, more often than the requester may be answered in a window: each refused, with no
            // backup, no place and none of the requester's answers used.
            for (var i = 0; i < 3 * FrostPeerKeyBackup.RecoveryAnswersPerRequesterAWindow; i++)
            {
                var copy = await Post(client, request);
                Assert.Equal(HttpStatusCode.Conflict, copy.Status);
                Assert.DoesNotContain("vault-held", copy.Body);
            }
            Assert.Equal(before, answers.Held);
            Assert.Equal(1, FrostPeerKeyBackup.RecoveryRequestsRemembered(_me));

            // Its own later requests, signed a second or more apart as its rounds are, are answered: as many as its
            // window still holds.
            for (var i = 1; i < FrostPeerKeyBackup.RecoveryAnswersPerRequesterAWindow; i++)
                Assert.Equal(HttpStatusCode.OK, (await Post(client, SignedWithoutNonce(now - 2 + i))).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(client, SignedWithoutNonce(now + 30))).Status);

            // A request signed with a nonce is not one without it: its signature does not hold when the nonce is left out.
            var stripped = Newtonsoft.Json.Linq.JObject.Parse(SignedOnce());
            stripped.Remove("Nonce");
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(client, stripped.ToString())).Status);
        }

        [Fact]
        public async Task A_request_without_a_nonce_is_remembered_only_when_it_is_the_requesters_own()
        {
            KeepBackups(1);
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            var at = TimeUtil.GetTime();

            var unsigned = Newtonsoft.Json.Linq.JObject.Parse(SignedWithoutNonce(at));
            unsigned["Signature"] = "not-a-signature";
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(client, unsigned.ToString())).Status);
            Assert.Equal(0, FrostPeerKeyBackup.RecoveryRequestsRemembered());

            // The requester's own request of that second is answered: nothing above took its place. One with a nonce,
            // signed in the same second, is another request.
            Assert.Equal(HttpStatusCode.OK, (await Post(client, SignedWithoutNonce(at))).Status);
            Assert.Equal(HttpStatusCode.OK, (await Post(client, SignedOnce(at))).Status);
        }

        [Fact]
        public async Task A_request_that_is_not_the_requesters_own_is_not_remembered()
        {
            KeepBackups(1);
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            var nonce = FrostKeyBackupService.NewRecoveryNonce();

            // Signed by another key, signed over another nonce, and not signed at all.
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(client, SignedOnce(nonce: nonce, signedBy: new PrivateKey("secp256k1")))).Status);
            var otherNonce = Newtonsoft.Json.Linq.JObject.Parse(SignedOnce());
            otherNonce["Nonce"] = nonce;
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(client, otherNonce.ToString())).Status);
            var unsigned = Newtonsoft.Json.Linq.JObject.Parse(SignedOnce(nonce: nonce));
            unsigned["Signature"] = "not-a-signature";
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(client, unsigned.ToString())).Status);
            Assert.Equal(0, FrostPeerKeyBackup.RecoveryRequestsRemembered());

            // A nonce in any other form is refused before anything is looked up.
            foreach (var malformed in new[] { new string('A', 32), new string('a', 31), new string('a', 33), new string('g', 32), new string('a', 5000) })
            {
                var bad = Newtonsoft.Json.Linq.JObject.Parse(SignedOnce(nonce: nonce));
                bad["Nonce"] = malformed;
                Assert.Equal(HttpStatusCode.BadRequest, (await Post(client, bad.ToString())).Status);
            }
            Assert.Equal(0, FrostPeerKeyBackup.RecoveryRequestsRemembered());

            // The requester's own request under that nonce is answered: nothing above took its place.
            Assert.Equal(HttpStatusCode.OK, (await Post(client, SignedOnce(nonce: nonce))).Status);
        }

        [Fact]
        public void Requests_are_remembered_while_their_timestamps_are_accepted_and_no_more_than_a_bounded_number_for_each_requester()
        {
            const long now = 3_000_000;
            string Nonce(int i) => i.ToString("x").PadLeft(FrostPeerKeyBackup.RecoveryNonceChars, '0');
            for (var i = 0; i < FrostPeerKeyBackup.RecoveryRequestsRememberedPerRequester; i++)
                Assert.Equal(FrostPeerKeyBackup.RecoveryRequestNote.New, FrostPeerKeyBackup.NoteRecoveryRequest("xAsksOften", Nonce(i), now, now));
            Assert.Equal(FrostPeerKeyBackup.RecoveryRequestNote.SeenBefore, FrostPeerKeyBackup.NoteRecoveryRequest("xAsksOften", Nonce(0), now, now + 300));
            Assert.Equal(FrostPeerKeyBackup.RecoveryRequestNote.TooMany, FrostPeerKeyBackup.NoteRecoveryRequest("xAsksOften", Nonce(1000), now + 1, now + 1));
            Assert.Equal(FrostPeerKeyBackup.RecoveryRequestsRememberedPerRequester, FrostPeerKeyBackup.RecoveryRequestsRemembered("xAsksOften"));
            // Another requester is not held up by it, and the same nonce under another requester is another request.
            Assert.Equal(FrostPeerKeyBackup.RecoveryRequestNote.New, FrostPeerKeyBackup.NoteRecoveryRequest("xAnother", Nonce(0), now, now));

            // Once the remembered requests' timestamps are no longer accepted they make room.
            Assert.Equal(FrostPeerKeyBackup.RecoveryRequestNote.New, FrostPeerKeyBackup.NoteRecoveryRequest("xAsksOften", Nonce(1000), now + 301, now + 301));
            Assert.Equal(1, FrostPeerKeyBackup.RecoveryRequestsRemembered("xAsksOften"));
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
            var body = SignedOnce();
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
                using (var answer = await http.PostAsync($"http://127.0.0.1:{port}/frost/backup/recover", new StringContent(SignedOnce(), Encoding.UTF8, "application/json")))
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

        /// <summary>
        /// Other bonded validators holding every place of the node's room, as many as could fill it, each with its first and
        /// second answer: a validator that holds its stake and holds no place is still answered, and each of the others gets
        /// no third. (Before the bond's height the stake is the validator balance, which the requester holds here.)
        /// </summary>
        [Fact]
        public async Task Validators_that_fill_the_nodes_room_do_not_keep_another_validators_recovery_out()
        {
            KeepBackups(1);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _me, Balance = 5_000M, Nonce = 0 });
            var answers = FrostPeerKeyBackup.AnswersInProgress;
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            var held = new List<IDisposable>();
            try
            {
                // Colluders take places until the room is full: the next colluder's second place is refused.
                for (var i = 0; ; i++)
                {
                    var first = answers.Hold($"xColluder{i}", FrostPeerKeyBackup.AnswerBatchBytes, null, firstPlaceBeyondTotal: true);
                    Assert.True(first.Granted);
                    held.Add(first);
                    var second = answers.Hold($"xColluder{i}", FrostPeerKeyBackup.AnswerBatchBytes, null);
                    if (!second.Granted) break;
                    held.Add(second);
                    Assert.True(i < 1_000, "the room never filled");
                }
                Assert.True(held.Count >= 128L * 1024 * 1024 / FrostPeerKeyBackup.AnswerBatchBytes);

                using var answer = await client.PostAsync("/frost/backup/recover", new StringContent(SignedOnce(), Encoding.UTF8, "application/json"));
                var text = await answer.Content.ReadAsStringAsync();
                Assert.True(answer.StatusCode == HttpStatusCode.OK, text);
                Assert.Contains("vault-held:0", text);
            }
            finally { held.ForEach(place => place.Dispose()); }
        }

        [Fact]
        public async Task A_requester_starts_a_bounded_number_of_answers_in_a_window_and_is_answered_again_in_the_next()
        {
            KeepBackups(1);
            var answers = FrostPeerKeyBackup.AnswersInProgress;
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            async Task<HttpStatusCode> Ask()
            {
                using var answer = await client.PostAsync("/frost/backup/recover", new StringContent(SignedOnce(), Encoding.UTF8, "application/json"));
                var text = await answer.Content.ReadAsStringAsync();
                if (answer.StatusCode == HttpStatusCode.OK) Assert.Contains("vault-held:0", text);
                return answer.StatusCode;
            }

            // A request that finds every place of its validator taken is told to ask again, and uses none of its count.
            var held = Enumerable.Range(0, FrostPeerKeyBackup.AnswersAtOncePerValidator).Select(_ => answers.Hold(_me, FrostPeerKeyBackup.AnswerBatchBytes, null)).ToList();
            try
            {
                for (var i = 0; i < 2 * FrostPeerKeyBackup.RecoveryAnswersPerRequesterAWindow; i++)
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, await Ask());
            }
            finally { held.ForEach(place => place.Dispose()); }

            // As many answers as a recovery and an operator's own ask for in one window: every one is given.
            for (var i = 0; i < FrostPeerKeyBackup.RecoveryAnswersPerRequesterAWindow; i++)
                Assert.Equal(HttpStatusCode.OK, await Ask());

            // More, each signed anew: refused, and no place is kept for them.
            var before = answers.Held;
            for (var i = 0; i < 3; i++)
                Assert.Equal(HttpStatusCode.TooManyRequests, await Ask());
            Assert.Equal(before, answers.Held);
            Assert.True(FrostPeerKeyBackup.TakeRecoveryAnswer("xAnotherRequester", TimeUtil.GetTime()));   // each requester has its own count

            // The next window, when a recovery's next round comes: answered again.
            FrostPeerKeyBackup.AgeCountsForTests(FrostPeerKeyBackup.RecoveryAnswerWindowSeconds);
            Assert.Equal(HttpStatusCode.OK, await Ask());
        }

        /// <summary>
        /// A recovering validator's requests to one peer, as its node sends them: twice in a round, rounds no closer than
        /// the first wait between them, and an operator's own recovery beside a round. None is refused.
        /// </summary>
        [Fact]
        public void A_recovering_validators_own_rounds_are_never_refused()
        {
            Assert.True(FrostPeerKeyBackup.RecoveryAnswerWindowSeconds <= (long)FrostServer.AutoRecoveryFirstRetry.TotalSeconds);
            const long start = 2_000_000;
            long at = start, wait = (long)FrostServer.AutoRecoveryFirstRetry.TotalSeconds;
            for (var round = 0; round < 12; round++)
            {
                Assert.True(FrostPeerKeyBackup.TakeRecoveryAnswer("xRecovering", at));            // the round's request
                Assert.True(FrostPeerKeyBackup.TakeRecoveryAnswer("xRecovering", at + 60));       // asked once more at its end
                Assert.True(FrostPeerKeyBackup.TakeRecoveryAnswer("xRecovering", at + 90));       // the operator's own recovery
                Assert.True(FrostPeerKeyBackup.TakeRecoveryAnswer("xRecovering", at + 150));      // and its second ask
                at += 150 + wait;                                                                 // the wait starts when the round ends
                wait = Math.Min(wait * 2, (long)FrostServer.AutoRecoveryMaxRetry.TotalSeconds);
            }
            Assert.False(FrostPeerKeyBackup.TakeRecoveryAnswer("xSigningWithoutEnd", start) && FrostPeerKeyBackup.TakeRecoveryAnswer("xSigningWithoutEnd", start + 1)
                && FrostPeerKeyBackup.TakeRecoveryAnswer("xSigningWithoutEnd", start + 2) && FrostPeerKeyBackup.TakeRecoveryAnswer("xSigningWithoutEnd", start + 3)
                && FrostPeerKeyBackup.TakeRecoveryAnswer("xSigningWithoutEnd", start + 4));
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
