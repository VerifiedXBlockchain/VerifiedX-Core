using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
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
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a validator sends its peers with a key backup carries no value derived from the backed-up key package: the
    /// hash field holds a hash of the encrypted blob, so peers hold nothing that lets them compare two packages or test a
    /// guess. Peers on older builds still take the backup, and a copy kept with the blob's hash, or with the package's
    /// hash an older build sent, is recovered. The backups go out through the node's own broadcast, after a
    /// key ceremony and in the periodic re-broadcast, to listeners standing in for the peers.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostBackupNoPlaintextHashTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly int _priorPort = Globals.FrostValidatorPort;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly Block? _priorLastBlock = Globals.LastBlock;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly PrivateKey _key = new("secp256k1");
        private readonly string _pub;
        private readonly string _me;
        private readonly HttpListener _peers = new();
        private readonly List<(string Path, string Body)> _received = new();
        private readonly CancellationTokenSource _stop = new();

        public FrostBackupNoPlaintextHashTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"noplainhash_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FrostFFIAvailable = true;
            _pub = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            _me = AccountData.GetHumanAddress(_pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = _me, PublicKey = _pub, PrivateKey = _key.secret.ToString("x") });

            // The peers: whatever reaches them is kept, and a backup is taken as an older peer takes it.
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Globals.FrostValidatorPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            _peers.Prefixes.Add($"http://127.0.0.1:{Globals.FrostValidatorPort}/");
            _peers.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try { context = await _peers.GetContextAsync(); } catch { return; }
                    using var reader = new StreamReader(context.Request.InputStream);
                    var body = await reader.ReadToEndAsync();
                    lock (_received) _received.Add((context.Request.Url!.AbsolutePath, body));
                    var answer = context.Request.Url!.AbsolutePath == "/frost/backup/check"
                        ? JsonConvert.SerializeObject(new { HasBackup = false, HashMatch = false })
                        : JsonConvert.SerializeObject(new { Success = true, StoredHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JObject.Parse(body)["EncryptedBlob"]!.ToString()))).ToLower() });
                    var bytes = Encoding.UTF8.GetBytes(answer);
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            });
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _peers.Stop(); } catch { }
            FrostKeyBackupService.FetchFromPeerForTests = null;
            Globals.FrostValidatorPort = _priorPort;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.IsChainSynced = _priorSynced;
            Globals.LastBlock = _priorLastBlock!;
            Globals.ValidatorAddress = _priorValidator!;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private FrostValidatorKeyStore Share(string contract) => new()
        {
            SmartContractUID = contract, ValidatorAddress = _me, KeyPackage = "secret-share-of-" + contract, PubkeyPackage = "pkp-" + contract,
            GroupPublicKey = "02" + new string('c', 64), ParticipantOrderJson = "[\"xPeerA\",\"xPeerB\"]", // the peers are the key's other holders
        };

        /// <summary>The SHA-256 of the backed-up package as builds before this one sent it.</summary>
        private static string PlaintextHashOf(FrostValidatorKeyStore share) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonConvert.SerializeObject(new { share.KeyPackage, share.PubkeyPackage, share.GroupPublicKey, share.ParticipantOrderJson })))).ToLower();

        private static List<VBTCValidator> TwoPeers() => new()
        {
            new() { ValidatorAddress = "xPeerA", IPAddress = "127.0.0.1" },
            new() { ValidatorAddress = "xPeerB", IPAddress = "127.0.0.1" },
        };

        private List<(string Path, string Body)> Received() { lock (_received) return _received.ToList(); }

        /// <summary>A store request delivered to the real route of a peer ("xPeerA") that sees this owner as active.</summary>
        private async Task<HttpStatusCode> StoreAtPeer(string request)
        {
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
            Globals.ValidatorAddress = "xPeerA";
            VBTCValidatorRegistry.InvalidateCache();
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var answer = await server.CreateClient().PostAsync("/frost/backup/store", new StringContent(request, Encoding.UTF8, "application/json"));
            return answer.StatusCode;
        }

        [Fact]
        public async Task Backups_sent_to_peers_after_a_ceremony_and_in_the_periodic_rebroadcast_carry_no_hash_of_the_key_package()
        {
            var share = Share("vault-nohash:1");
            var secretHash = PlaintextHashOf(share);

            var (sent, failed) = await FrostKeyBackupService.BroadcastBackupToValidators(_me, share.SmartContractUID, share, TwoPeers());
            var (resent, skipped, refailed) = await FrostKeyBackupService.SmartBroadcastBackupToValidators(_me, share.SmartContractUID, share, TwoPeers());

            Assert.Equal((2, 0), (sent, failed));
            Assert.Equal((2, 0, 0), (resent, skipped, refailed));
            var received = Received();
            Assert.Equal(4, received.Count);
            Assert.All(received, r =>
            {
                Assert.Equal("/frost/backup/store", r.Path);
                Assert.DoesNotContain(secretHash, r.Body, StringComparison.OrdinalIgnoreCase);
                var request = JObject.Parse(r.Body);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request["EncryptedBlob"]!.ToString()))).ToLower(), request["PlaintextHash"]!.ToString());
            });
        }

        [Fact]
        public async Task A_backup_sent_with_the_blobs_hash_is_stored_by_a_peer_and_recovered_and_one_an_older_build_sent_still_is()
        {
            var share = Share("vault-nohash:2");
            await FrostKeyBackupService.BroadcastBackupToValidators(_me, share.SmartContractUID, share, TwoPeers());
            var request = Received().First().Body;

            // The peer's real route takes it, as a peer on an older build does: the owner is an active validator, and the
            // hash in the field is one of the size and form it expects.
            Assert.Equal(HttpStatusCode.OK, await StoreAtPeer(request));
            var kept = FrostPeerKeyBackup.GetBackup(_me, share.SmartContractUID)!;
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(kept.EncryptedBlob))).ToLower(), kept.PlaintextHash);

            // Recovered from that copy, and from a copy an older build sent with its hash.
            var older = Share("vault-nohash:3");
            var (olderBlob, _) = FrostKeyBackupService.EncryptKeyPackage(_me, older.SmartContractUID, older);
            FrostKeyBackupService.FetchFromPeerForTests = _ => Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(new()
            {
                new() { SmartContractUID = kept.SmartContractUID, EncryptedBlob = kept.EncryptedBlob, PlaintextHash = kept.PlaintextHash },
                new() { SmartContractUID = older.SmartContractUID, EncryptedBlob = olderBlob!, PlaintextHash = PlaintextHashOf(older) },
            });
            var result = await FrostKeyBackupService.RecoverKeysFromPeersWithRetry(_me, TwoPeers());

            Assert.Equal(2, result.Restored);
            Assert.Equal("secret-share-of-vault-nohash:2", FrostValidatorKeyStore.GetKeyPackage("vault-nohash:2", _me)!.KeyPackage);
            Assert.Equal("secret-share-of-vault-nohash:3", FrostValidatorKeyStore.GetKeyPackage("vault-nohash:3", _me)!.KeyPackage);
        }

        [Fact]
        public async Task The_unsigned_check_route_says_nothing_of_a_kept_copy_and_an_older_owner_still_replaces_it()
        {
            // A copy kept as an older build sent it: with the hash of its key package, which a peer's check compared.
            var share = Share("vault-nohash:5");
            var (blob, _) = FrostKeyBackupService.EncryptKeyPackage(_me, share.SmartContractUID, share);
            var secretHash = PlaintextHashOf(share);
            string StoreRequest(string encryptedBlob)
            {
                var timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime();
                var message = FrostKeyBackupService.BuildStoreSignMessage(_me, share.SmartContractUID, timestamp, 1, share.GroupPublicKey, secretHash, encryptedBlob);
                return JsonConvert.SerializeObject(new
                {
                    OwnerAddress = _me, SmartContractUID = share.SmartContractUID, EncryptedBlob = encryptedBlob, PlaintextHash = secretHash,
                    Version = 1, GroupPublicKey = share.GroupPublicKey, Timestamp = timestamp,
                    Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, _key, _pub),
                });
            }
            Assert.Equal(HttpStatusCode.OK, await StoreAtPeer(StoreRequest(blob!)));
            Assert.Equal(secretHash, FrostPeerKeyBackup.GetBackup(_me, share.SmartContractUID)!.PlaintextHash);

            // Anyone may ask, unsigned, with the owner, the contract and the right hash: the answer is the one a node
            // holding nothing gives, so an older owner's re-broadcast never skips this peer on its word.
            using (var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>()))
            {
                var check = await server.CreateClient().PostAsync("/frost/backup/check", new StringContent(JsonConvert.SerializeObject(new
                {
                    OwnerAddress = _me, SmartContractUID = share.SmartContractUID, PlaintextHash = secretHash,
                }), Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, check.StatusCode);
                var answer = JObject.Parse(await check.Content.ReadAsStringAsync());
                Assert.False(answer["HasBackup"]!.Value<bool>());
                Assert.False(answer["HashMatch"]!.Value<bool>());
            }

            // The older owner then sends the backup itself, which the peer keeps in place of its copy.
            var (fresh, _) = FrostKeyBackupService.EncryptKeyPackage(_me, share.SmartContractUID, share);
            Assert.Equal(HttpStatusCode.OK, await StoreAtPeer(StoreRequest(fresh!)));
            Assert.Equal(fresh, FrostPeerKeyBackup.GetBackup(_me, share.SmartContractUID)!.EncryptedBlob);
        }

        [Fact]
        public async Task A_copy_kept_with_no_hash_is_in_the_peers_answer_and_recovered()
        {
            // A store request with no hash at all, signed so: the peer keeps the copy, and an empty string comes back
            // from its store as null.
            var share = Share("vault-nohash:4");
            var (blob, _) = FrostKeyBackupService.EncryptKeyPackage(_me, share.SmartContractUID, share);
            var timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime();
            var message = FrostKeyBackupService.BuildStoreSignMessage(_me, share.SmartContractUID, timestamp, 1, share.GroupPublicKey, null, blob!);
            var request = JsonConvert.SerializeObject(new
            {
                OwnerAddress = _me, SmartContractUID = share.SmartContractUID, EncryptedBlob = blob, Version = 1, GroupPublicKey = share.GroupPublicKey,
                Timestamp = timestamp, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, _key, _pub),
            });
            Assert.Equal(HttpStatusCode.OK, await StoreAtPeer(request));

            // The peer's answer as its recover route writes it, read as the requester reads it.
            using var answer = new MemoryStream();
            Assert.Equal(1, await FrostPeerKeyBackup.WriteRecoveryAnswerAsync(answer, _me));
            answer.Position = 0;
            var read = await FrostKeyBackupService.ReadRecoveryAnswerAsync(answer, namesAContract: _ => true);
            Assert.NotNull(read);
            Assert.Single(read!.Items);

            FrostKeyBackupService.FetchFromPeerForTests = _ => Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(read.Items);
            var result = await FrostKeyBackupService.RecoverKeysFromPeersWithRetry(_me, TwoPeers());
            Assert.Equal(1, result.Restored);
            Assert.Equal("secret-share-of-vault-nohash:4", FrostValidatorKeyStore.GetKeyPackage("vault-nohash:4", _me)!.KeyPackage);
        }

        [Fact]
        public async Task A_copy_kept_with_no_group_key_is_in_the_peers_answer_with_the_owners_other_copies()
        {
            // Two store requests, signed so: one with a group key, one with none at all. The peer keeps both, and the
            // empty group key comes back from its store as null.
            var withKey = Share("vault-nogroupkey:1");
            var (withKeyBlob, _) = FrostKeyBackupService.EncryptKeyPackage(_me, withKey.SmartContractUID, withKey);
            var withoutKey = Share("vault-nogroupkey:2");
            var (withoutKeyBlob, _) = FrostKeyBackupService.EncryptKeyPackage(_me, withoutKey.SmartContractUID, withoutKey);
            string Request(string contract, string blob, string? groupKey)
            {
                var timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime();
                var message = FrostKeyBackupService.BuildStoreSignMessage(_me, contract, timestamp, 1, groupKey, null, blob);
                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, _key, _pub);
                return groupKey == null
                    ? JsonConvert.SerializeObject(new { OwnerAddress = _me, SmartContractUID = contract, EncryptedBlob = blob, Version = 1, Timestamp = timestamp, Signature = signature })
                    : JsonConvert.SerializeObject(new { OwnerAddress = _me, SmartContractUID = contract, EncryptedBlob = blob, Version = 1, GroupPublicKey = groupKey, Timestamp = timestamp, Signature = signature });
            }
            Assert.Equal(HttpStatusCode.OK, await StoreAtPeer(Request(withKey.SmartContractUID, withKeyBlob!, withKey.GroupPublicKey)));
            Assert.Equal(HttpStatusCode.OK, await StoreAtPeer(Request(withoutKey.SmartContractUID, withoutKeyBlob!, null)));
            Assert.True(string.IsNullOrEmpty(FrostPeerKeyBackup.GetBackup(_me, withoutKey.SmartContractUID)!.GroupPublicKey));

            // The peer's answer as its recover route writes it holds both, and both are recovered from it.
            using var answer = new MemoryStream();
            Assert.Equal(2, await FrostPeerKeyBackup.WriteRecoveryAnswerAsync(answer, _me));
            answer.Position = 0;
            var read = await FrostKeyBackupService.ReadRecoveryAnswerAsync(answer, namesAContract: _ => true);
            Assert.NotNull(read);
            Assert.Equal(2, read!.Items.Count);

            FrostKeyBackupService.FetchFromPeerForTests = _ => Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(read.Items);
            var result = await FrostKeyBackupService.RecoverKeysFromPeersWithRetry(_me, TwoPeers());
            Assert.Equal(2, result.Restored);
            Assert.Equal("secret-share-of-vault-nogroupkey:2", FrostValidatorKeyStore.GetKeyPackage("vault-nogroupkey:2", _me)!.KeyPackage);
        }
    }
}
