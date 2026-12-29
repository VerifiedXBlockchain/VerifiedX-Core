using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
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
    /// A key share's backup holds the key's public shares and its list of holders, so it grows with every holder. A
    /// backup for a key with as many holders as a ceremony takes is sent, kept by a peer and recovered; one longer than
    /// that is sent by neither broadcast and kept by no peer. The owner's node sends through its own broadcasts and
    /// recovery, to the real routes of a peer.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostBackupLargeKeyTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly Block? _priorLastBlock = Globals.LastBlock;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly HttpClient _priorHttp = FrostKeyBackupService.BackupHttpForTests;
        private readonly PrivateKey _key = new("secp256k1");
        private readonly string _pub;
        private readonly string _me;
        private const string Peer = "xPeerThatKeepsBackups0000000000000";
        private readonly TestServer _peer;
        private readonly Requests _requests;

        /// <summary>Counts what the owner's node sends its peer, by path.</summary>
        private sealed class Requests : DelegatingHandler
        {
            public readonly List<(string Path, HttpStatusCode Status)> Seen = new();
            public Task? WaitForReply;
            public readonly TaskCompletionSource<bool> Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Requests(HttpMessageHandler inner) : base(inner) { }
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (WaitForReply != null)
                {
                    Arrived.TrySetResult(true);
                    await WaitForReply.WaitAsync(ct);
                }
                var answer = await base.SendAsync(request, ct);
                lock (Seen) Seen.Add((request.RequestUri!.AbsolutePath, answer.StatusCode));
                return answer;
            }
        }

        public FrostBackupLargeKeyTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"largekeybackup_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FrostFFIAvailable = true;
            _pub = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            _me = AccountData.GetHumanAddress(_pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = _me, PublicKey = _pub, PrivateKey = _key.secret.ToString("x") });

            // The owner is an active validator: its REGISTER is in the last block. This process is also the peer.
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

            _peer = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            _requests = new Requests(_peer.CreateHandler());
            FrostKeyBackupService.BackupHttpForTests = new HttpClient(_requests);
        }

        public void Dispose()
        {
            FrostKeyBackupService.BackupHttpForTests = _priorHttp;
            _peer.Dispose();
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.IsChainSynced = _priorSynced;
            Globals.LastBlock = _priorLastBlock!;
            Globals.ValidatorAddress = _priorValidator!;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string Hex(int seed, int chars) => string.Concat(Enumerable.Repeat(seed.ToString("x8"), chars / 8 + 1)).Substring(0, chars);

        /// <summary>
        /// This validator's share of a key with <paramref name="holders"/> holders, with the public key package and the
        /// holder list at the lengths a ceremony writes them: an identifier and a public share for each holder, and each
        /// holder's address.
        /// </summary>
        private FrostValidatorKeyStore Share(string contract, int holders)
        {
            // The peer is one of the holders, as the validators a backup goes to are.
            var addresses = Enumerable.Range(0, holders - 1).Select(i => "x" + Hex(i + 1, 33)).Append(Peer).ToList();
            var shares = Enumerable.Range(0, holders).ToDictionary(i => Hex(i + 1, 64), i => "02" + Hex(i + 1000, 64));
            return new FrostValidatorKeyStore
            {
                SmartContractUID = contract, ValidatorAddress = _me,
                KeyPackage = JsonConvert.SerializeObject(new { header = new { version = 0, ciphersuite = "FROST-secp256k1-SHA256-TR-v1" }, identifier = Hex(1, 64),
                    signing_share = Hex(7, 64), verifying_share = "02" + Hex(8, 64), verifying_key = "02" + Hex(9, 64), min_signers = holders * 2 / 3 }),
                PubkeyPackage = JsonConvert.SerializeObject(new { header = new { version = 0, ciphersuite = "FROST-secp256k1-SHA256-TR-v1" }, verifying_shares = shares, verifying_key = "02" + Hex(9, 64) }),
                GroupPublicKey = "02" + Hex(9, 64),
                ParticipantOrderJson = JsonConvert.SerializeObject(addresses),
            };
        }

        private static List<VBTCValidator> ThePeer() => new() { new() { ValidatorAddress = Peer, IPAddress = "10.0.7.9", IsActive = true } };

        private int Sent(string path) { lock (_requests.Seen) return _requests.Seen.Count(r => r.Path == path); }

        /// <summary>A store request for <paramref name="blob"/>, signed by the owner, at the peer's real route.</summary>
        private async Task<(HttpStatusCode Status, string Body)> StoreAtPeer(string contract, string blob)
        {
            var timestamp = TimeUtil.GetTime();
            var groupKey = "02" + Hex(9, 64);
            var hash = new string('a', 64);
            var message = FrostKeyBackupService.BuildStoreSignMessage(_me, contract, timestamp, 1, groupKey, hash, blob);
            var body = JsonConvert.SerializeObject(new
            {
                OwnerAddress = _me, SmartContractUID = contract, EncryptedBlob = blob, PlaintextHash = hash, GroupPublicKey = groupKey,
                Version = 1, Timestamp = timestamp, Signature = SignatureService.CreateSignature(message, _key, _pub),
            });
            var answer = await _peer.CreateClient().PostAsync("/frost/backup/store", new StringContent(body, Encoding.UTF8, "application/json"));
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_close_waits_for_the_registry_read_queued_by_a_save_or_relabel(bool relabel)
        {
            var share = Share("vault-original:1", 3);
            if (relabel)
            {
                Assert.True(FrostValidatorKeyStore.SaveKeyPackage(share));
                using var drained = DbBackgroundWork.BeginClose();
                Assert.Equal(0, DbBackgroundWork.InsideForTests);
            }

            // Hold the actual registry lookup at its cache lock. Neither caller may return with
            // the queued read unaccounted for, even if its worker has not started yet.
            var cache = typeof(VBTCValidatorRegistry).GetField("_cacheLock",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            Task closing;
            bool waited;
            int inside;
            lock (cache)
            {
                Assert.True(relabel
                    ? FrostValidatorKeyStore.UpdateSmartContractUID(share.Id, "vault-relabeled:1")
                    : FrostValidatorKeyStore.SaveKeyPackage(share));
                inside = DbBackgroundWork.InsideForTests;
                closing = Task.Run(() => { using var close = DbBackgroundWork.BeginClose(); });
                waited = SpinWait.SpinUntil(() => DbBackgroundWork.CloseRequested || closing.IsCompleted, TimeSpan.FromSeconds(5))
                    && !closing.IsCompleted && DbBackgroundWork.CloseRequested;
            }
            try { await closing.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { await closing; } // a slow close must still leave its scope before fixture teardown
            Assert.Equal(1, inside);
            Assert.True(waited);
            Assert.Equal(0, DbBackgroundWork.InsideForTests);
            Assert.False(DbBackgroundWork.CloseRequested);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_broadcast_during_close_does_not_start_its_store_reads_or_send(bool periodic)
        {
            var share = Share("vault-closing:1", 3);
            using (DbBackgroundWork.BeginClose())
            {
                if (periodic)
                    Assert.Equal((0, 0, 1), await FrostKeyBackupService.SmartBroadcastBackupToValidators(_me, share.SmartContractUID, share, ThePeer()));
                else
                    Assert.Equal((0, 1), await FrostKeyBackupService.BroadcastBackupToValidators(_me, share.SmartContractUID, share, ThePeer()));
                Assert.Empty(_requests.Seen);
            }

            if (periodic)
                Assert.Equal((1, 0, 0), await FrostKeyBackupService.SmartBroadcastBackupToValidators(_me, share.SmartContractUID, share, ThePeer()));
            else
                Assert.Equal((1, 0), await FrostKeyBackupService.BroadcastBackupToValidators(_me, share.SmartContractUID, share, ThePeer()));
            Assert.Equal(1, Sent("/frost/backup/store"));
        }

        [Fact]
        public async Task A_save_during_close_does_not_queue_a_registry_read()
        {
            var share = Share("vault-close-save:1", 3);
            var reads = 0;
            using (DbBackgroundWork.BeginClose())
                await FrostKeyBackupService.BackupAfterSaveAsync(share, () => { reads++; return ThePeer(); });
            Assert.Equal(0, reads);
            Assert.Empty(_requests.Seen);
        }

        [Fact]
        public async Task A_saved_share_holds_the_stores_for_the_registry_read_and_releases_them_before_the_peer_answers()
        {
            var share = Share("vault-await-peer:1", 3);
            var heldAtRead = 0;
            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _requests.WaitForReply = reply.Task;
            var sent = FrostKeyBackupService.BackupAfterSaveAsync(share, () =>
            {
                heldAtRead = DbBackgroundWork.InsideForTests;
                return ThePeer();
            });
            try
            {
                await _requests.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(heldAtRead > 0);
                Assert.True(SpinWait.SpinUntil(() => DbBackgroundWork.InsideForTests == 0, TimeSpan.FromSeconds(5)));
                Assert.False(sent.IsCompleted);
            }
            finally
            {
                reply.TrySetResult(true);
                await sent;
            }
            Assert.Equal(1, Sent("/frost/backup/store"));
        }

        [Fact]
        public async Task A_backup_for_a_key_with_146_holders_is_sent_kept_by_the_peer_and_recovered()
        {
            // A key whose vault is on chain, so that the copy can be checked. The peer is one of its holders.
            var share = TestVaultKey.Deal("vault-146-holders:1", Enumerable.Range(0, 144).Select(i => "x" + Hex(i + 1, 33)).Append(Peer).Append(_me)).OnChain().Share(_me);

            var (sent, failed) = await FrostKeyBackupService.BroadcastBackupToValidators(_me, share.SmartContractUID, share, ThePeer());

            Assert.Equal((1, 0), (sent, failed));
            var kept = FrostPeerKeyBackup.GetBackup(_me, share.SmartContractUID);
            Assert.NotNull(kept);
            Assert.True(kept!.EncryptedBlob.Length > 32 * 1024, $"the blob is {kept.EncryptedBlob.Length} characters"); // twice what was kept before

            // The periodic re-broadcast sends it too, and the peer keeps that copy in place of the first.
            var (resent, _, refailed) = await FrostKeyBackupService.SmartBroadcastBackupToValidators(_me, share.SmartContractUID, share, ThePeer());
            Assert.Equal((1, 0), (resent, refailed));
            Assert.NotEqual(kept.EncryptedBlob, FrostPeerKeyBackup.GetBackup(_me, share.SmartContractUID)!.EncryptedBlob);

            // The owner's node holds no share of this key, and recovers it from the peer as it was.
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage(share.SmartContractUID, _me));
            var result = await FrostKeyBackupService.RecoverKeysFromPeersWithRetry(_me, ThePeer());

            Assert.Equal(1, result.Restored);
            Assert.Empty(result.PeersIncomplete);
            var restored = FrostValidatorKeyStore.GetKeyPackage(share.SmartContractUID, _me)!;
            Assert.Equal(share.KeyPackage, restored.KeyPackage);
            Assert.Equal(share.PubkeyPackage, restored.PubkeyPackage);
            Assert.Equal(share.ParticipantOrderJson, restored.ParticipantOrderJson);
            Assert.Equal(share.GroupPublicKey, restored.GroupPublicKey);
        }

        [Fact]
        public async Task A_backup_for_a_key_with_as_many_holders_as_a_ceremony_takes_is_within_what_is_sent_and_kept()
        {
            var share = Share("vault-most-holders:1", FrostDkgAttestation.MaxParticipants);

            var (sent, failed) = await FrostKeyBackupService.BroadcastBackupToValidators(_me, share.SmartContractUID, share, ThePeer());

            Assert.Equal((1, 0), (sent, failed));
            Assert.InRange(FrostPeerKeyBackup.GetBackup(_me, share.SmartContractUID)!.EncryptedBlob.Length, 100 * 1024, FrostPeerKeyBackup.MaxBlobChars);
        }

        [Fact]
        public async Task A_backup_longer_than_a_peer_keeps_is_sent_by_neither_broadcast()
        {
            // More holders than any ceremony takes: its blob is longer than a peer keeps.
            var share = Share("vault-too-many-holders:1", 800);
            var (blob, _) = FrostKeyBackupService.EncryptKeyPackage(_me, share.SmartContractUID, share);
            Assert.True(blob!.Length > FrostPeerKeyBackup.MaxBlobChars);

            var (sent, failed) = await FrostKeyBackupService.BroadcastBackupToValidators(_me, share.SmartContractUID, share, ThePeer());
            Assert.Equal((0, 1), (sent, failed));
            Assert.Equal(0, Sent("/frost/backup/store"));

            var (resent, _, refailed) = await FrostKeyBackupService.SmartBroadcastBackupToValidators(_me, share.SmartContractUID, share, ThePeer());
            Assert.Equal((0, 1), (resent, refailed));
            Assert.Equal(0, Sent("/frost/backup/store"));
            Assert.Null(FrostPeerKeyBackup.GetBackup(_me, share.SmartContractUID));
        }

        [Fact]
        public async Task A_peer_keeps_a_blob_of_the_longest_length_and_refuses_a_longer_one()
        {
            var longest = FrostKeyBackupService.RandomNonceBlobPrefix + new string('A', FrostPeerKeyBackup.MaxBlobChars - FrostKeyBackupService.RandomNonceBlobPrefix.Length);
            var (status, body) = await StoreAtPeer("vault-longest-blob:1", longest);
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.Equal(longest.Length, FrostPeerKeyBackup.GetBackup(_me, "vault-longest-blob:1")!.EncryptedBlob.Length);

            (status, body) = await StoreAtPeer("vault-longer-blob:1", longest + "A");
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Contains("EncryptedBlob exceeds", body);
            Assert.Null(FrostPeerKeyBackup.GetBackup(_me, "vault-longer-blob:1"));

            // Far longer, the request is refused before the route reads it.
            (status, body) = await StoreAtPeer("vault-far-longer-blob:1", new string('A', 2 * FrostPeerKeyBackup.MaxBlobChars));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
            Assert.Null(FrostPeerKeyBackup.GetBackup(_me, "vault-far-longer-blob:1"));
        }

        [Fact]
        public async Task An_owner_with_many_backups_of_the_longest_length_recovers_them_all_while_others_recover_too()
        {
            var rows = 3 * FrostPeerKeyBackup.AnswerBatchRows + 5;
            var blob = new string('e', FrostPeerKeyBackup.MaxBlobChars);
            for (var i = 0; i < rows; i++)
                Assert.True(FrostPeerKeyBackup.SaveBackup(new FrostPeerKeyBackup
                {
                    OwnerAddress = _me, SmartContractUID = "vault-many:" + i, EncryptedBlob = blob, PlaintextHash = new string('a', 64), GroupPublicKey = "02" + Hex(9, 64),
                }));

            // Other recoveries of the same validator are being answered: as many as fit beside one more.
            var others = new List<IDisposable>();
            try
            {
                for (var i = 0; i < FrostPeerKeyBackup.AnswersAtOncePerValidator - 1; i++)
                {
                    var place = FrostPeerKeyBackup.AnswersInProgress.Hold(_me, FrostPeerKeyBackup.AnswerBatchBytes, null);
                    Assert.True(place.Granted);
                    others.Add(place);
                }

                var timestamp = TimeUtil.GetTime();
                var nonce = FrostKeyBackupService.NewRecoveryNonce();
                var request = JsonConvert.SerializeObject(new
                {
                    RequesterAddress = _me, PeerAddress = Peer, Timestamp = timestamp, Nonce = nonce,
                    Signature = SignatureService.CreateSignature(FrostKeyBackupService.BuildRecoverySignMessage(_me, Peer, timestamp, nonce), _key, _pub),
                });
                using var answer = await _peer.CreateClient().PostAsync("/frost/backup/recover", new StringContent(request, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, answer.StatusCode);

                // Read as the owner's node reads a peer's answer.
                var read = await FrostKeyBackupService.ReadRecoveryAnswerAsync(await answer.Content.ReadAsStreamAsync(), namesAContract: _ => true);
                Assert.True(read!.Complete);
                Assert.Equal(rows, read.Items.Count);
                Assert.All(read.Items, item => Assert.Equal(FrostPeerKeyBackup.MaxBlobChars, item.EncryptedBlob.Length));
            }
            finally { foreach (var place in others) place.Dispose(); }
        }

        private string SignedRecovery()
        {
            var timestamp = TimeUtil.GetTime();
            var nonce = FrostKeyBackupService.NewRecoveryNonce();
            return JsonConvert.SerializeObject(new
            {
                RequesterAddress = _me, PeerAddress = Peer, Timestamp = timestamp, Nonce = nonce,
                Signature = SignatureService.CreateSignature(FrostKeyBackupService.BuildRecoverySignMessage(_me, Peer, timestamp, nonce), _key, _pub),
            });
        }

        /// <summary>A signed recovery request arriving from an address of the network given.</summary>
        private async Task<int> RecoverFrom(string remoteIp)
        {
            var body = Encoding.UTF8.GetBytes(SignedRecovery());
            var context = await _peer.SendAsync(c =>
            {
                c.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(remoteIp);
                c.Request.Method = "POST";
                c.Request.Path = "/frost/backup/recover";
                c.Request.ContentType = "application/json";
                c.Request.ContentLength = body.Length;
                c.Request.Body = new MemoryStream(body);
            });
            return context.Response.StatusCode;
        }

        /// <summary>
        /// The room for recovery answers is the requesting validator's own. A validator whose answers in progress fill its
        /// room is told to ask again from whatever network it asks, and what it holds leaves the node's room for others.
        /// </summary>
        [Fact]
        public async Task A_validators_recovery_answers_are_bounded_for_that_validator_from_whatever_network_it_asks()
        {
            Assert.True(FrostPeerKeyBackup.SaveBackup(new FrostPeerKeyBackup
            {
                OwnerAddress = _me, SmartContractUID = "vault-one:1", EncryptedBlob = "blob", PlaintextHash = new string('a', 64), GroupPublicKey = "02" + Hex(9, 64),
            }));
            var answers = FrostPeerKeyBackup.AnswersInProgress;
            var before = answers.Held;
            var held = new List<IDisposable>();
            try
            {
                // Every network this validator might ask from already has answers in progress of its own (other
                // validators' recoveries from the same networks): this validator is still answered.
                foreach (var network in new[] { "", "198.51.100.0/24", "203.0.113.0/24" })
                {
                    var place = answers.Hold(network, FrostPeerKeyBackup.AnswerBatchBytes, null);
                    Assert.True(place.Granted);
                    held.Add(place);
                }
                Assert.Equal(200, await RecoverFrom("198.51.100.7"));

                // The validator's own answers in progress, as many as its room holds: the answers it would be holding
                // open by not reading them.
                var own = 0;
                while (true)
                {
                    var place = answers.Hold(_me, FrostPeerKeyBackup.AnswerBatchBytes, null);
                    if (!place.Granted) break;
                    held.Add(place);
                    own++;
                }
                Assert.Equal(FrostPeerKeyBackup.AnswersAtOncePerValidator, own);

                // Its next request is told to ask again, from every network it tries.
                foreach (var ip in new[] { "198.51.100.7", "203.0.113.7", "192.0.2.7", "100.64.3.7", "45.33.1.7" })
                    Assert.Equal(503, await RecoverFrom(ip));

                // What it holds is at most a quarter of the node's room, and another validator is given its place.
                Assert.True(own * FrostPeerKeyBackup.AnswerBatchBytes <= 32L * 1024 * 1024);
                var another = answers.Hold("xAnotherValidator", FrostPeerKeyBackup.AnswerBatchBytes, null);
                held.Add(another);
                Assert.True(another.Granted);
            }
            finally { foreach (var place in held) place.Dispose(); }
            Assert.Equal(before, answers.Held);
            Assert.Equal(200, await RecoverFrom("198.51.100.7")); // its room given back, it is answered again
        }
    }
}
