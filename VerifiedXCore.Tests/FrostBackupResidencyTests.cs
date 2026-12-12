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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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
    /// A key share's backup stays with the validators its vault's key ceremony took. A ceremony finishes, and its
    /// backups are sent, before the vault is on chain and its snapshot can be read: the owner's node then sends only to
    /// the key's own holders, and a peer that took a copy while nothing said who may hold it drops it, and does not
    /// send it back, once the vault's snapshot leaves that peer out. A share kept without its holders, a vault on
    /// chain (with a snapshot or, an older one, without), and a peer inside the snapshot are served as before. The owner's node sends through the key store's save
    /// and its broadcasts; the peer is the node's real routes.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostBackupResidencyTests : IDisposable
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
        private const string HolderA = "xS3CHolderA00000000000000000000000";
        private const string HolderB = "xS3CHolderB00000000000000000000000";
        private const string PublicA = "xPublicValidatorA00000000000000000";
        private const string PublicB = "xPublicValidatorB00000000000000000";
        private static readonly string GroupKey = "02" + new string('d', 64);
        private readonly Dictionary<string, string> _addressOfIp = new();
        private readonly Peers _peers;

        /// <summary>The other validators' store routes: who was sent a backup, each answering that it kept it.</summary>
        private sealed class Peers : HttpMessageHandler
        {
            private readonly Dictionary<string, string> _addressOfIp;
            public readonly List<string> Stored = new();
            public Peers(Dictionary<string, string> addressOfIp) => _addressOfIp = addressOfIp;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                if (request.RequestUri!.AbsolutePath == "/frost/backup/store")
                    lock (Stored) Stored.Add(_addressOfIp[request.RequestUri.Host]);
                var answer = JsonConvert.SerializeObject(new { Success = true, StoredHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JObject.Parse(body)["EncryptedBlob"]!.ToString()))).ToLower() });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
            }

            public string[] SentTo() { lock (Stored) return Stored.OrderBy(a => a, StringComparer.Ordinal).ToArray(); }
        }

        public FrostBackupResidencyTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"backupresidency_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FrostFFIAvailable = true;
            _pub = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            _me = AccountData.GetHumanAddress(_pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = _me, PublicKey = _pub, PrivateKey = _key.secret.ToString("x") });

            // Five active validators: this owner and two more of a private pool, and two public ones.
            var registered = new[] { (_me, true), (HolderA, true), (HolderB, true), (PublicA, false), (PublicB, false) };
            var tip = new Block { Height = 60, Hash = "h60-" + Guid.NewGuid().ToString("N"), Transactions = new List<VfxTx>() };
            for (var i = 0; i < registered.Length; i++)
            {
                var (address, isS3C) = registered[i];
                var ip = $"10.0.8.{i + 1}";
                _addressOfIp[ip] = address;
                tip.Transactions.Add(new VfxTx
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = address, ToAddress = address, Hash = "reg-" + i,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = address, IPAddress = ip, FrostPublicKey = _pub, IsS3C = isS3C }),
                });
            }
            BlockchainData.GetBlocks().InsertSafe(tip);
            Globals.LastBlock = tip;
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = _me;
            VBTCValidatorRegistry.InvalidateCache();

            _peers = new Peers(_addressOfIp);
            FrostKeyBackupService.BackupHttpForTests = new HttpClient(_peers);
        }

        public void Dispose()
        {
            FrostKeyBackupService.BackupHttpForTests = _priorHttp;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.IsChainSynced = _priorSynced;
            Globals.LastBlock = _priorLastBlock!;
            Globals.ValidatorAddress = _priorValidator!;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private FrostValidatorKeyStore Share(string contract, params string[] holders) => new()
        {
            SmartContractUID = contract, ValidatorAddress = _me, KeyPackage = "share-of-" + contract, PubkeyPackage = "pkp-" + contract,
            GroupPublicKey = GroupKey, ParticipantOrderJson = holders.Length == 0 ? "" : JsonConvert.SerializeObject(holders),
        };

        /// <summary>The vault is on chain, with the validators its key ceremony took.</summary>
        private void Mint(string contract, params string[] snapshot) => SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
        {
            SmartContractUID = contract,
            ContractData = VbtcTestContracts.VaultContractData(contract, _me, "bc1qfixture", GroupKey, isS3C: true, snapshot: snapshot),
        });

        private static async Task Until(Func<bool> condition)
        {
            for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        }

        // ---- the owner's node ----

        [Fact]
        public async Task A_backup_sent_when_a_ceremony_finishes_before_its_vault_is_on_chain_goes_only_to_the_keys_holders()
        {
            var share = Share("vault-private-pool:1", _me, HolderA, HolderB);
            Assert.Empty(VBTCService.ResolveContractSnapshot(share.SmartContractUID)); // nothing on chain yet

            // The ceremony's end: the share is saved, and the save sends its backup.
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(share));
            await Until(() => _peers.SentTo().Length >= 2);
            await Task.Delay(300); // anything sent to others would have arrived with these

            Assert.Equal(new[] { HolderA, HolderB }, _peers.SentTo());

            // The periodic re-broadcast, still before the vault is on chain, goes to the same two.
            lock (_peers.Stored) _peers.Stored.Clear();
            var (resent, _, refailed) = await FrostKeyBackupService.SmartBroadcastBackupToValidators(_me, share.SmartContractUID, share, VBTCValidatorRegistry.GetActiveValidators());
            Assert.Equal((2, 0), (resent, refailed));
            Assert.Equal(new[] { HolderA, HolderB }, _peers.SentTo());
        }

        [Fact]
        public async Task A_share_kept_without_its_holders_and_a_vault_on_chain_are_backed_up_as_before()
        {
            // An older ceremony's share has no holder list: with no snapshot either, every active validator is sent it.
            var older = Share("vault-older-ceremony:1");
            var (sent, failed) = await FrostKeyBackupService.BroadcastBackupToValidators(_me, older.SmartContractUID, older, VBTCValidatorRegistry.GetActiveValidators());
            Assert.Equal((4, 0), (sent, failed));
            Assert.Equal(new[] { PublicA, PublicB, HolderA, HolderB }.OrderBy(a => a, StringComparer.Ordinal), _peers.SentTo());

            // A vault on chain is sent to its snapshot, whatever holders the share lists.
            lock (_peers.Stored) _peers.Stored.Clear();
            var minted = Share("vault-on-chain:1", _me, HolderA);
            Mint(minted.SmartContractUID, _me, HolderA, HolderB);
            (sent, failed) = await FrostKeyBackupService.BroadcastBackupToValidators(_me, minted.SmartContractUID, minted, VBTCValidatorRegistry.GetActiveValidators());
            Assert.Equal((2, 0), (sent, failed));
            Assert.Equal(new[] { HolderA, HolderB }, _peers.SentTo());

            // An older vault on chain has no snapshot: every active validator is sent its backup, as before.
            lock (_peers.Stored) _peers.Stored.Clear();
            var legacy = Share("vault-on-chain-no-snapshot:1", _me, HolderA);
            Mint(legacy.SmartContractUID);
            Assert.Empty(VBTCService.ResolveContractSnapshot(legacy.SmartContractUID));
            (sent, failed) = await FrostKeyBackupService.BroadcastBackupToValidators(_me, legacy.SmartContractUID, legacy, VBTCValidatorRegistry.GetActiveValidators());
            Assert.Equal((4, 0), (sent, failed));
        }

        /// <summary>
        /// A backup sent before its vault is on chain is held by peers as unbound, where junk ceremonies of the same owner
        /// can push it out. The owner's node sends it again as soon as the vault is on chain, when peers hold it as the
        /// vault's, not at the next six-hourly re-broadcast. Driven through the look the node's loop runs.
        /// </summary>
        [Fact]
        public async Task A_share_saved_before_its_vault_is_on_chain_is_sent_again_as_soon_as_the_vault_is_minted()
        {
            var priorFrost = Globals.IsFrostValidator;
            Globals.IsFrostValidator = true;
            FrostKeyBackupService.ResetAwaitingVaultForTests();
            try
            {
                var share = Share("vault-minted-later:1", _me, HolderA, HolderB);
                Assert.True(FrostValidatorKeyStore.SaveKeyPackage(share));
                await Until(() => _peers.SentTo().Length >= 2);
                await Task.Delay(300);
                lock (_peers.Stored) _peers.Stored.Clear();

                // Not on chain yet: nothing is sent again.
                Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
                Assert.Empty(_peers.SentTo());

                // Minted: the next look sends it to the vault's snapshot, once.
                Mint(share.SmartContractUID, _me, HolderA, HolderB);
                Assert.Equal(1, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
                Assert.Equal(new[] { HolderA, HolderB }, _peers.SentTo());

                lock (_peers.Stored) _peers.Stored.Clear();
                Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
                Assert.Empty(_peers.SentTo());
            }
            finally
            {
                Globals.IsFrostValidator = priorFrost;
                FrostKeyBackupService.ResetAwaitingVaultForTests();
            }
        }

        /// <summary>
        /// A share saved and its vault minted between two looks was never seen without its vault: it is sent again at the
        /// next look all the same, since it was saved after the look before, and once only.
        /// </summary>
        [Fact]
        public async Task A_share_saved_and_minted_between_two_looks_is_sent_again_at_the_next_one()
        {
            var priorFrost = Globals.IsFrostValidator;
            Globals.IsFrostValidator = true;
            FrostKeyBackupService.ResetAwaitingVaultForTests();
            try
            {
                Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
                var share = Share("vault-minted-fast:1", _me, HolderA, HolderB);
                share.CreatedTimestamp = TimeUtil.GetTime();
                Assert.True(FrostValidatorKeyStore.SaveKeyPackage(share));
                await Until(() => _peers.SentTo().Length >= 2);
                await Task.Delay(300);
                Mint(share.SmartContractUID, _me, HolderA, HolderB);
                lock (_peers.Stored) _peers.Stored.Clear();

                Assert.Equal(1, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
                Assert.Equal(new[] { HolderA, HolderB }, _peers.SentTo());

                lock (_peers.Stored) _peers.Stored.Clear();
                Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
                Assert.Empty(_peers.SentTo());
            }
            finally
            {
                Globals.IsFrostValidator = priorFrost;
                FrostKeyBackupService.ResetAwaitingVaultForTests();
            }
        }

        /// <summary>
        /// A look that reaches none of the vault's other holders (none of them active) sends nothing, and the share stays
        /// owed: once a holder is back, the next look sends it there.
        /// </summary>
        [Fact]
        public async Task A_share_whose_holders_are_all_away_when_its_vault_is_minted_is_sent_when_one_is_back()
        {
            const string HolderC = "xS3CHolderC00000000000000000000000";
            var priorFrost = Globals.IsFrostValidator;
            Globals.IsFrostValidator = true;
            FrostKeyBackupService.ResetAwaitingVaultForTests();
            try
            {
                var share = Share("vault-holders-away:1", _me, HolderC);
                Assert.True(FrostValidatorKeyStore.SaveKeyPackage(share));
                await Task.Delay(300);
                Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
                Mint(share.SmartContractUID, _me, HolderC);
                lock (_peers.Stored) _peers.Stored.Clear();

                Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
                Assert.Empty(_peers.SentTo());

                // Holder C registers: the next look sends it the backup.
                var ip = "10.0.8.9";
                _addressOfIp[ip] = HolderC;
                var next = new Block { Height = 61, Hash = "h61-" + Guid.NewGuid().ToString("N"), Transactions = new List<VfxTx>
                {
                    new()
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = HolderC, ToAddress = HolderC, Hash = "reg-c",
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = HolderC, IPAddress = ip, FrostPublicKey = _pub, IsS3C = true }),
                    },
                } };
                BlockchainData.GetBlocks().InsertSafe(next);
                Globals.LastBlock = next;
                VBTCValidatorRegistry.InvalidateCache();

                Assert.Equal(1, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
                Assert.Equal(new[] { HolderC }, _peers.SentTo());
            }
            finally
            {
                Globals.IsFrostValidator = priorFrost;
                FrostKeyBackupService.ResetAwaitingVaultForTests();
            }
        }

        // ---- a peer ----

        /// <summary>A store request from the owner for <paramref name="contract"/>, at the real route of this node, which is <paramref name="peer"/>.</summary>
        private int _stores;

        private async Task<HttpStatusCode> StoreAt(string peer, string contract)
        {
            Globals.ValidatorAddress = peer;
            var timestamp = TimeUtil.GetTime();
            // Each call is a new request, as each of the owner's sends is (a node takes one request once).
            var blob = FrostKeyBackupService.RandomNonceBlobPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes($"backup of {contract} #{++_stores}"));
            var hash = new string('a', 64);
            var message = FrostKeyBackupService.BuildStoreSignMessage(_me, contract, timestamp, 1, GroupKey, hash, blob);
            var body = JsonConvert.SerializeObject(new
            {
                OwnerAddress = _me, SmartContractUID = contract, EncryptedBlob = blob, PlaintextHash = hash, GroupPublicKey = GroupKey,
                Version = 1, Timestamp = timestamp, Signature = SignatureService.CreateSignature(message, _key, _pub),
            });
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            return (await server.CreateClient().PostAsync("/frost/backup/store", new StringContent(body, Encoding.UTF8, "application/json"))).StatusCode;
        }

        /// <summary>The contracts whose backups this node, which is <paramref name="peer"/>, sends the owner on a recovery request.</summary>
        private async Task<string[]> RecoveredFrom(string peer)
        {
            Globals.ValidatorAddress = peer;
            var timestamp = TimeUtil.GetTime();
            var nonce = FrostKeyBackupService.NewRecoveryNonce();
            var request = JsonConvert.SerializeObject(new
            {
                RequesterAddress = _me, PeerAddress = peer, Timestamp = timestamp, Nonce = nonce,
                Signature = SignatureService.CreateSignature(FrostKeyBackupService.BuildRecoverySignMessage(_me, peer, timestamp, nonce), _key, _pub),
            });
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            using var answer = await server.CreateClient().PostAsync("/frost/backup/recover", new StringContent(request, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            var backups = (JArray)JObject.Parse(await answer.Content.ReadAsStringAsync())["Backups"]!;
            return backups.Select(b => (string)b["SmartContractUID"]!).OrderBy(u => u, StringComparer.Ordinal).ToArray();
        }

        [Fact]
        public async Task A_copy_a_peer_took_before_the_vault_was_on_chain_is_dropped_and_not_sent_back_once_the_snapshot_leaves_the_peer_out()
        {
            const string vault = "vault-private-pool:2";
            // Before the vault is on chain nothing says who may hold its backup: a public validator sent one takes it.
            Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, vault));
            Assert.True(FrostPeerKeyBackup.GetBackup(_me, vault)!.Unbound);
            Assert.Equal(new[] { vault }, await RecoveredFrom(PublicA));

            // The vault is minted for the private pool. The public validator no longer sends the copy back, and has dropped it.
            Mint(vault, _me, HolderA, HolderB);

            Assert.Empty(await RecoveredFrom(PublicA));
            Assert.Null(FrostPeerKeyBackup.GetBackup(_me, vault));
            // A new copy is refused, as it was.
            Assert.Equal(HttpStatusCode.Forbidden, await StoreAt(PublicA, vault));
        }

        [Fact]
        public async Task A_copy_a_holder_took_before_the_vault_was_on_chain_is_kept_and_sent_back_after()
        {
            const string vault = "vault-private-pool:3";
            Assert.Equal(HttpStatusCode.OK, await StoreAt(HolderA, vault));
            Mint(vault, _me, HolderA, HolderB);

            Assert.Equal(new[] { vault }, await RecoveredFrom(HolderA));
            Assert.Equal(0, FrostPeerKeyBackup.DeleteBackupsOutsideSnapshot());
            Assert.NotNull(FrostPeerKeyBackup.GetBackup(_me, vault));
        }

        [Fact]
        public void The_periodic_sweep_drops_copies_held_outside_the_snapshot_however_they_were_filed_and_keeps_the_rest()
        {
            Globals.ValidatorAddress = PublicA;
            FrostPeerKeyBackup Row(string contract, bool unbound) => new()
            {
                OwnerAddress = _me, SmartContractUID = contract, EncryptedBlob = "blob", PlaintextHash = new string('a', 64), GroupPublicKey = GroupKey, Unbound = unbound,
            };
            // One still filed as taken before its vault, and one an earlier build has since filed as its vault's.
            Assert.True(FrostPeerKeyBackup.SaveBackup(Row("vault-swept:unbound", unbound: true)));
            Assert.True(FrostPeerKeyBackup.SaveBackup(Row("vault-swept:bound", unbound: false)));
            Mint("vault-swept:unbound", _me, HolderA, HolderB);
            Mint("vault-swept:bound", _me, HolderA, HolderB);
            // Kept: a vault whose snapshot this node is in, and an id that names no contract yet.
            Assert.True(FrostPeerKeyBackup.SaveBackup(Row("vault-kept:member", unbound: false)));
            Mint("vault-kept:member", _me, PublicA);
            Assert.True(FrostPeerKeyBackup.SaveBackup(Row("vault-kept:no-contract-yet", unbound: true)));

            // A node with no validator address set cannot tell, and drops nothing.
            Globals.ValidatorAddress = "";
            Assert.Equal(0, FrostPeerKeyBackup.DeleteBackupsOutsideSnapshot());

            Globals.ValidatorAddress = PublicA;
            Assert.Equal(2, FrostPeerKeyBackup.DeleteBackupsOutsideSnapshot());

            Assert.Equal(new[] { "vault-kept:member", "vault-kept:no-contract-yet" },
                FrostPeerKeyBackup.GetBackupsForOwner(_me).Select(b => b.SmartContractUID).OrderBy(u => u, StringComparer.Ordinal));
        }

        [Fact]
        public async Task A_copy_held_outside_the_snapshot_is_dropped_not_filed_as_the_vaults_when_the_owner_stores_more_than_the_cap()
        {
            const string vault = "vault-private-pool:4";
            Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, vault));
            var first = FrostPeerKeyBackup.GetBackup(_me, vault)!;
            first.StoredTimestamp -= 3600; // the oldest of the owner's
            Assert.True(FrostPeerKeyBackup.SaveBackup(first));
            Mint(vault, _me, HolderA, HolderB);

            // The owner's later ceremonies fill the cap: the oldest is past it, and its id now names a contract.
            for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsPerOwner; i++)
                Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "ceremony-under-way:" + i));

            Assert.Null(FrostPeerKeyBackup.GetBackup(_me, vault));
            Assert.Equal(FrostPeerKeyBackup.MaxUnboundBackupsPerOwner, FrostPeerKeyBackup.GetBackupsForOwner(_me).Count);
        }

        // ── Backups awaiting a contract: what later ones can and cannot push out ─────────────

        /// <summary>Makes every backup this node holds for the owner look stored <paramref name="seconds"/> ago.</summary>
        private void Age(long seconds)
        {
            foreach (var row in FrostPeerKeyBackup.GetBackupsForOwner(_me))
            {
                row.StoredTimestamp -= seconds;
                Assert.True(FrostPeerKeyBackup.SaveBackup(row));
            }
        }

        [Fact]
        public async Task A_ceremonys_backup_is_not_pushed_out_by_the_backups_stored_after_it_while_it_awaits_its_vault()
        {
            const string ceremony = "ceremony-awaiting-its-vault:1";
            Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, ceremony));

            // More later backups of the same owner than the cap holds, as ceremonies anyone leads with it leave behind.
            for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsPerOwner + 4; i++)
                Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "later-ceremony:" + i));

            Assert.NotNull(FrostPeerKeyBackup.GetBackup(_me, ceremony));
            Assert.Contains(ceremony, await RecoveredFrom(PublicA));
        }

        [Fact]
        public async Task Past_the_most_kept_within_the_grace_time_the_newcomer_is_refused_and_none_already_held_is_removed()
        {
            for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace; i++)
                Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "ceremony:" + i));

            Assert.Equal((HttpStatusCode)429, await StoreAt(PublicA, "one-too-many:1"));

            var held = FrostPeerKeyBackup.GetBackupsForOwner(_me).Select(b => b.SmartContractUID).ToList();
            Assert.Equal(FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace, held.Count);
            Assert.DoesNotContain("one-too-many:1", held);
            Assert.Contains("ceremony:0", held);

            // A backup already held can still be stored again.
            Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "ceremony:0"));
        }

        [Fact]
        public async Task Backups_past_the_grace_time_give_way_oldest_first_down_to_the_cap()
        {
            for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsPerOwner + 4; i++)
            {
                Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "old-ceremony:" + i));
                Age(10); // each older than the next
            }
            Age(FrostPeerKeyBackup.UnboundGraceSeconds);

            Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "new-ceremony:1"));

            var held = FrostPeerKeyBackup.GetBackupsForOwner(_me).Select(b => b.SmartContractUID).ToList();
            Assert.Equal(FrostPeerKeyBackup.MaxUnboundBackupsPerOwner, held.Count);
            Assert.Contains("new-ceremony:1", held);
            Assert.DoesNotContain("old-ceremony:0", held);
            Assert.DoesNotContain("old-ceremony:4", held);
            Assert.Contains("old-ceremony:5", held);
        }

        [Fact]
        public async Task A_backup_past_the_grace_time_whose_vault_was_minted_meanwhile_is_kept_as_the_vaults()
        {
            const string vault = "vault-minted-meanwhile:1";
            Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, vault));
            Age(FrostPeerKeyBackup.UnboundGraceSeconds);
            Mint(vault, _me, PublicA, HolderA);

            for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsPerOwner + 4; i++)
                Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "later-ceremony:" + i));

            var kept = FrostPeerKeyBackup.GetBackup(_me, vault);
            Assert.NotNull(kept);
            Assert.False(kept!.Unbound);
        }
    }
}
