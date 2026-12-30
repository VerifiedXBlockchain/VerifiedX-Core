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
            var tip = new Block { Height = 60, Hash = "h60-" + Guid.NewGuid().ToString("N"), Timestamp = TimeUtil.GetTime(), Transactions = new List<VfxTx>() };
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
            CreatedTimestamp = TimeUtil.GetTime(), // as a ceremony's end and a restore both write it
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

        // ---- the look for vaults come on chain: what it reads and follows ----

        /// <summary>A key record written as a ceremony's end writes it, without the send that follows the save.</summary>
        private static long Filed(string uid, long created)
        {
            var records = DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys");
            return records.Insert(new FrostValidatorKeyStore { SmartContractUID = uid, ValidatorAddress = "xMe", KeyPackage = "share-of-" + uid, GroupPublicKey = GroupKey, CreatedTimestamp = created }).AsInt64;
        }

        private async Task FollowingShares(Func<Task> test)
        {
            var priorFrost = Globals.IsFrostValidator;
            Globals.IsFrostValidator = true;
            FrostKeyBackupService.ResetAwaitingVaultForTests();
            try { await test(); }
            finally
            {
                Globals.IsFrostValidator = priorFrost;
                FrostKeyBackupService.ResetAwaitingVaultForTests();
            }
        }

        /// <summary>
        /// The six-hourly re-broadcast sends the shares of vaults on chain and of the last day's ceremonies. Records of older
        /// ceremonies never minted stay on disk but are neither opened nor sent, however many of them are held.
        /// </summary>
        [Fact]
        public Task A_rebroadcast_sends_the_shares_of_vaults_on_chain_and_of_the_last_days_ceremonies_only() => FollowingShares(async () =>
        {
            var now = TimeUtil.GetTime();
            for (var i = 0; i < 40; i++) Filed($"never-minted:{i}", now - FrostKeyBackupService.AwaitVaultSeconds - 3600 - i);
            Filed("made-an-hour-ago:1", now - 3600);
            Filed("minted-long-ago:1", now - 30 * 24 * 3600);
            Mint("minted-long-ago:1", _me, HolderA, HolderB);

            Assert.Equal(new[] { "made-an-hour-ago:1", "minted-long-ago:1" }, FrostKeyBackupService.RebroadcastIds(now).OrderBy(u => u, StringComparer.Ordinal));
            Assert.Equal(42, FrostValidatorKeyStore.RecordsAfter(0).Count); // nothing is deleted

            lock (_peers.Stored) _peers.Stored.Clear();
            Assert.Equal(2, await FrostKeyBackupService.RebroadcastOnceAsync(now));
            Assert.Contains(HolderA, _peers.SentTo());
            Assert.Contains(HolderB, _peers.SentTo());
        });

        /// <summary>
        /// The daily cleanup deletes the shares of ceremonies made over a month ago that nothing on chain records: no vault
        /// or key under the share's id, its group key no recorded vault key's. A share under a minted vault, or of a key
        /// recorded under another id (a retired key, a vault re-keyed), and every share of the last month, are kept.
        /// </summary>
        [Fact]
        public async Task The_shares_of_ceremonies_long_abandoned_are_deleted_and_no_share_of_a_recorded_key_is()
        {
            var now = TimeUtil.GetTime();
            var old = now - FrostKeyBackupService.AbandonedShareDays * 24L * 3600 - 3600;
            var records = DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys");
            void File(string uid, string groupKey, long created) =>
                records.Insert(new FrostValidatorKeyStore { SmartContractUID = uid, ValidatorAddress = _me, KeyPackage = "share-of-" + uid, GroupPublicKey = groupKey, CreatedTimestamp = created });
            string Key(char c) => "02" + new string(c, 64);

            File("abandoned:1", Key('1'), old);
            File("abandoned:2", Key('2'), old);
            File("recent:1", Key('3'), now - 3600);
            File("minted-vault:1", GroupKey, old);
            Mint("minted-vault:1", _me, HolderA, HolderB);
            File("retired-key-ceremony:1", Key('4'), old);
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db!.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts)
                .Insert(new VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow { ScriptHex = "5120" + new string('e', 64), SmartContractUID = "another-vault", GroupKeyHex = Key('4'), Generation = 0, RetiredAtVfxHeight = 50 });

            // Not while the node is behind the chain: a vault it has not read yet would look unrecorded.
            Globals.IsChainSynced = false;
            Assert.Equal(0, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(now));
            Globals.IsChainSynced = true;
            // Nor while the last block it has came within a month of them, whatever the clock says: their vaults may be in the blocks after it.
            Globals.LastBlock.Timestamp = old + FrostKeyBackupService.AbandonedShareDays * 24L * 3600;
            Assert.Equal(0, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(now));
            Globals.LastBlock.Timestamp = now;

            Assert.Equal(2, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(now));
            var left = records.FindAll().Select(r => r.SmartContractUID).OrderBy(u => u, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "minted-vault:1", "recent:1", "retired-key-ceremony:1" }, left);
            Assert.Equal(0, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(now));
        }

        /// <summary>
        /// The chain takes a vault by the time its UID ends in, so a share's month counts from that time where it is later than the
        /// ceremony: a share is deleted only once no block takes its vault. A re-key's UID has six digits after its time, which
        /// make it no such time.
        /// </summary>
        [Fact]
        public async Task A_shares_month_counts_from_the_time_its_vaults_uid_names_when_that_is_after_the_ceremony()
        {
            var now = TimeUtil.GetTime();
            const long month = FrostKeyBackupService.AbandonedShareDays * 24L * 3600;
            var old = now - month - 3600;
            var records = DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys");
            string File(string uid, char key)
            {
                records.Insert(new FrostValidatorKeyStore { SmartContractUID = uid, ValidatorAddress = _me, KeyPackage = "share-of-" + uid, GroupPublicKey = "02" + new string(key, 64), CreatedTimestamp = old });
                return uid;
            }
            string[] Left() => records.FindAll().Select(r => r.SmartContractUID).OrderBy(u => u, StringComparer.Ordinal).ToArray();
            string[] Sorted(params string[] uids) => uids.OrderBy(u => u, StringComparer.Ordinal).ToArray();

            File($"{Guid.NewGuid():N}{Guid.NewGuid().ToString("N")[..16]}:{old - 60}", '1');                       // dated when its ceremony ran
            File($"{Guid.NewGuid():N}:{old}123456", '2');                                                           // a re-key's
            var ahead = File($"{Guid.NewGuid():N}{Guid.NewGuid().ToString("N")[..16]}:{now + 5 * 86_400L}", '3');   // its vault can still be created
            var since = File($"{Guid.NewGuid():N}:{now - 10 * 86_400L}", '4');
            // As long as a re-key's, and read by the chain as the times they are.
            var padded = File($"{Guid.NewGuid():N}:000000{now + 5 * 86_400L}", '5');
            var twice = File($"{Guid.NewGuid():N}:x:{now + 5 * 86_400L}", '6');
            Assert.All(new[] { padded, twice }, uid => Assert.True(VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.IsRekeyUidForm(uid)));

            Assert.Equal(2, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(now));
            Assert.Equal(Sorted(ahead, since, padded, twice), Left());

            // A month after the time each names, as the chain's blocks count it.
            Globals.LastBlock.Timestamp = now + 21 * 86_400L;
            Assert.Equal(1, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(Globals.LastBlock.Timestamp));
            Assert.Equal(Sorted(ahead, padded, twice), Left());
            Globals.LastBlock.Timestamp = now + 5 * 86_400L + month + 1;
            Assert.Equal(3, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(Globals.LastBlock.Timestamp));
            Assert.Empty(Left());
        }

        /// <summary>
        /// The cleanup keeps every share whose group key the chain knows a vault by in any spelling, though no recorded vault
        /// key has it: a vault made before keys were recorded (only its contract row carries the key), and a key two
        /// contracts on chain carry (the share left filed under its session id for an operator to bind). A share whose key
        /// nothing carries is deleted once its month is past.
        /// </summary>
        [Fact]
        public async Task The_cleanup_keeps_a_share_of_a_vault_made_before_keys_were_recorded_and_one_left_for_an_operator()
        {
            var now = TimeUtil.GetTime();
            var old = now - FrostKeyBackupService.AbandonedShareDays * 24L * 3600 - 3600;
            var records = DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys");
            void File(string uid, string groupKey) =>
                records.Insert(new FrostValidatorKeyStore { SmartContractUID = uid, ValidatorAddress = _me, KeyPackage = "share-of-" + uid, GroupPublicKey = groupKey, CreatedTimestamp = old });
            var legacyKey = new string('5', 64);
            var sharedKey = new string('6', 64);
            File("session-of-a-legacy-vault", "02" + legacyKey);        // the contract row spells it x-only
            File("session-two-contracts-carry", "0x" + sharedKey.ToUpperInvariant());
            File("abandoned:3", "02" + new string('7', 64));
            DbContext.DB_vBTC.GetCollection<VerifiedXCore.Bitcoin.Models.VBTCContractV2>(DbContext.RSRV_VBTC_V2_CONTRACTS)
                .Insert(new VerifiedXCore.Bitcoin.Models.VBTCContractV2 { SmartContractUID = "legacy-vault:1", OwnerAddress = _me, DepositAddress = "bc1qlegacy", FrostGroupPublicKey = legacyKey, ValidatorAddressesSnapshot = new List<string>(), DKGProof = "" });
            var prior = FrostKeyShareBinding.OnChainVaultKeys;
            FrostKeyShareBinding.OnChainVaultKeys = () => new List<(string, string)> { ("vault-a", sharedKey), ("vault-b", "02" + sharedKey) };
            try
            {
                Assert.Equal(1, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(now));
                var left = records.FindAll().Select(r => r.SmartContractUID).OrderBy(u => u, StringComparer.Ordinal).ToArray();
                Assert.Equal(new[] { "session-of-a-legacy-vault", "session-two-contracts-carry" }, left);

                // Chain state that cannot be read deletes nothing.
                File("abandoned:4", "02" + new string('8', 64));
                FrostKeyShareBinding.OnChainVaultKeys = () => throw new InvalidOperationException("chain state unreadable");
                Assert.Equal(0, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(now));
                Assert.Equal(3, records.Count());
            }
            finally { FrostKeyShareBinding.OnChainVaultKeys = prior; }
        }

        [Fact]
        public void RecordedHolders_FollowAKeyChangeEvenAtTheSameCount()
        {
            FrostHolderIdentity.ForgetForTests();
            using var writing = StateWriteContext.WritingAt(40);
            var key = new VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow
            {
                ScriptHex = "5120" + new string('a', 64), SmartContractUID = "fixture:1", Holders = new() { HolderA }
            };
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.SaveScript(key);
            Assert.Contains(HolderA, FrostHolderIdentity.RecordedHolders());
            key.Holders = new() { HolderB };
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.SaveScript(key);
            var after = FrostHolderIdentity.RecordedHolders();
            Assert.DoesNotContain(HolderA, after);
            Assert.Contains(HolderB, after);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RecordedHolders_SeeAKeyCommittedAfterTheLookup(bool replaces)
        {
            FrostHolderIdentity.ForgetForTests();
            using var writing = StateWriteContext.WritingAt(40);
            var db = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db;
            var key = new VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow
            {
                ScriptHex = "5120" + new string('b', 64), SmartContractUID = "fixture:2", Holders = new() { HolderA }
            };
            if (replaces) VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.SaveScript(key);
            Assert.True(db.BeginTrans());
            try
            {
                key.Holders = new() { HolderB };
                VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.SaveScript(key);
                // The other reader sees the write stamp, but the key is not visible to it yet.
                var before = Task.Factory.StartNew(FrostHolderIdentity.RecordedHolders, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
                Assert.Equal(replaces, before.Contains(HolderA));
                Assert.DoesNotContain(HolderB, before);
                Assert.True(db.Commit());
                VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.NoteCommitted();
                var after = FrostHolderIdentity.RecordedHolders();
                Assert.DoesNotContain(HolderA, after);
                Assert.Contains(HolderB, after);
                VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.NoteCommitted();
                Assert.Same(after, FrostHolderIdentity.RecordedHolders());
            }
            finally { db.Rollback(); }
        }

        /// <summary>
        /// A key holder that has stopped validating is found from its shares' filings without reading all of them on every
        /// use (they are read again once a share is added; BtcAttest21_VaultRekeyTests' exited-holder cases keep what it finds).
        /// </summary>
        [Fact]
        public void A_holder_that_stopped_validating_is_found_without_reading_every_filing_each_time()
        {
            var priorValidator = Globals.ValidatorAddress;
            try
            {
                Globals.ValidatorAddress = "";
                var now = TimeUtil.GetTime();
                for (var i = 0; i < 400; i++) Filed($"never-minted:{i}", now - FrostKeyBackupService.AwaitVaultSeconds - 3600 - i);
                var first = FrostHolderIdentity.Current;
                long PerUse()
                {
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < 20; i++) Assert.Equal(first, FrostHolderIdentity.Current);
                    return (GC.GetAllocatedBytesForCurrentThread() - before) / 20;
                }

                var perUse = PerUse();
                // Counting the vault keys reads the index definitions. Isolate the cost of the
                // fold index in this test's own store and keep the original bound without it.
                var scripts = DbContext.DB_BtcAttest.GetCollection(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts);
                Assert.True(scripts.DropIndex("FoldPlace"));
                var withoutIndex = PerUse();
                var filingsRead = GC.GetAllocatedBytesForCurrentThread();
                FrostValidatorKeyStore.Filings();
                filingsRead = GC.GetAllocatedBytesForCurrentThread() - filingsRead;
                Assert.True(withoutIndex * 4 < filingsRead, $"a use without the fold index allocated {withoutIndex} bytes, reading the filings {filingsRead}");
                Assert.True(perUse <= withoutIndex + 32 * 1024, $"a use allocated {perUse} bytes with the fold index, {withoutIndex} without it");

            }
            finally { Globals.ValidatorAddress = priorValidator!; }
        }

        [Fact]
        public Task A_look_follows_the_shares_of_the_last_days_ceremonies_however_many_older_ones_are_held() => FollowingShares(async () =>
        {
            var now = TimeUtil.GetTime();
            // Ceremonies of earlier days whose vaults were never minted: their records stay for good.
            for (var i = 0; i < 40; i++) Filed($"never-minted:{i}", now - FrostKeyBackupService.AwaitVaultSeconds - 3600 - i);
            Filed("made-an-hour-ago:1", now - 3600);

            Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync(now));
            Assert.Equal(1, FrostKeyBackupService.AwaitingVaultCount);

            // More of them change nothing for the next look, which reads only what was added.
            for (var i = 40; i < 60; i++) Filed($"never-minted:{i}", now - FrostKeyBackupService.AwaitVaultSeconds - 3600 - i);
            Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync(now + 120));
            Assert.Equal(1, FrostKeyBackupService.AwaitingVaultCount);
        });

        [Fact]
        public Task A_look_reads_only_the_records_added_since_the_look_before() => FollowingShares(async () =>
        {
            var now = TimeUtil.GetTime();
            var first = Filed("held-before:1", now - 10 * 24 * 3600);
            var second = Filed("held-before:2", now - 10 * 24 * 3600);
            Assert.Equal(new[] { first, second }, FrostValidatorKeyStore.RecordsAfter(0).Select(r => r.Id));
            Assert.Equal(new[] { second }, FrostValidatorKeyStore.RecordsAfter(first).Select(r => r.Id));
            Assert.Empty(FrostValidatorKeyStore.RecordsAfter(second));

            Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync(now));

            // A record the look has read is not read again: were it, this one would now read as made and minted since.
            var records = DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys");
            var read = records.FindById(first);
            read.SmartContractUID = "vault-read-again:1";
            read.ValidatorAddress = _me;
            read.CreatedTimestamp = now + 60;
            Assert.True(records.Update(read));
            Mint(read.SmartContractUID, _me, HolderA, HolderB);

            Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync(now + 120));
            Assert.Empty(_peers.SentTo());
            Assert.Equal(0, FrostKeyBackupService.AwaitingVaultCount);
        });

        [Fact]
        public Task A_share_whose_vault_is_not_on_chain_is_looked_up_less_often_as_it_ages_and_no_more_after_a_day() => FollowingShares(async () =>
        {
            var now = TimeUtil.GetTime();
            var share = Share("vault-minted-hours-later:1", _me, HolderA, HolderB);
            share.CreatedTimestamp = now - 2 * 3600;
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(share));
            Filed("never-minted:1", now - FrostKeyBackupService.AwaitVaultSeconds + 600);
            await Until(() => _peers.SentTo().Length >= 2);
            await Task.Delay(300);
            lock (_peers.Stored) _peers.Stored.Clear();

            Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync(now));
            Assert.Equal(2, FrostKeyBackupService.AwaitingVaultCount);
            Mint(share.SmartContractUID, _me, HolderA, HolderB);

            // Two hours old, it is looked up again four minutes on, not at the next look.
            Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync(now + 120));
            Assert.Empty(_peers.SentTo());
            Assert.Equal(1, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync(now + 240));
            Assert.Equal(new[] { HolderA, HolderB }, _peers.SentTo());

            // The other, a day old and never minted, is followed no longer; the six-hourly re-broadcast still sends it.
            Assert.Equal(1, FrostKeyBackupService.AwaitingVaultCount);
            Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync(now + 3600));
            Assert.Equal(0, FrostKeyBackupService.AwaitingVaultCount);
        });

        /// <summary>
        /// A vault's later key is filed under an id of its own, which is no contract: its share is sent again once the
        /// chain records the key, as a new vault's is once the vault is minted.
        /// </summary>
        [Fact]
        public Task A_rekeys_share_is_sent_again_as_soon_as_the_chain_records_its_key() => FollowingShares(async () =>
        {
            var keyUid = new string('a', 32) + ":1760000000123456";
            var share = Share(keyUid, _me, HolderA, HolderB);
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(share));
            await Until(() => _peers.SentTo().Length >= 2);
            await Task.Delay(300);
            lock (_peers.Stored) _peers.Stored.Clear();

            Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
            Assert.Empty(_peers.SentTo());

            // The re-key is mined: the vault's second key, under that id, with its holders.
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts)
                .Insert(new VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow
                {
                    ScriptHex = "5120" + new string('b', 64), SmartContractUID = "vault-rekeyed:1", KeyUID = keyUid, Generation = 1,
                    Holders = new List<string> { _me, HolderA, HolderB }, MinSigners = 2, GroupKeyHex = GroupKey,
                });

            Assert.Equal(1, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
            Assert.Equal(new[] { HolderA, HolderB }, _peers.SentTo());

            lock (_peers.Stored) _peers.Stored.Clear();
            Assert.Equal(0, await FrostKeyBackupService.SendBackupsOfVaultsNowOnChainAsync());
            Assert.Empty(_peers.SentTo());
        });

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

        // ── Room kept for a ceremony's leader ─────────────────────────────────────────────────

        private readonly List<DKGSession> _ceremonies = new();

        /// <summary>This node took part in a ceremony under <paramref name="uid"/>, led by <paramref name="leader"/>, with the owner.</summary>
        private void TookPartIn(string uid, string leader, bool finished = true)
        {
            var session = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = uid, LeaderAddress = leader, ParticipantAddresses = new List<string> { _me, PublicA, PublicB },
                StartTimestamp = TimeUtil.GetTime(), LastProgressTimestamp = TimeUtil.GetTime(), IsCompleted = finished, GroupPublicKey = finished ? GroupKey : null,
            };
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            _ceremonies.Add(session);
        }

        private void ForgetCeremonies()
        {
            foreach (var s in _ceremonies) FrostSessionStorage.DKGSessions.TryRemove(s.SessionId, out _);
            _ceremonies.Clear();
        }

        private async Task<HttpStatusCode> StoreAfterCeremony(string uid, string leader)
        {
            TookPartIn(uid, leader);
            return await StoreAt(PublicA, uid);
        }

        private List<string> Held() => FrostPeerKeyBackup.GetBackupsForOwner(_me).Select(b => b.SmartContractUID).ToList();

        [Fact]
        public async Task A_ceremonys_backup_is_kept_for_its_leader_when_another_leaders_ceremonies_fill_the_owners_room()
        {
            try
            {
                // One account leads ceremony after ceremony with this owner: its backups fill what the owner may have awaiting a contract.
                for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + FrostPeerKeyBackup.MaxReservedBackupsPerLeader; i++)
                    Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("junk-ceremony:" + i, "xLeadsJunk"));
                // One more of that leader takes the place of one of its own: the owner's room holds no more than it did.
                Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("junk-ceremony:one-more", "xLeadsJunk"));
                Assert.Equal(FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + FrostPeerKeyBackup.MaxReservedBackupsPerLeader, Held().Count);

                // A vault's creator finishes its ceremony: the backup is stored all the same.
                Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("vault-being-created:1", "xVaultCreator"));
                Assert.Equal("xVaultCreator", FrostPeerKeyBackup.GetBackup(_me, "vault-being-created:1")!.CeremonyLeader);

                // And stays, past the grace time, whatever the other leader's ceremonies store after it.
                Age(FrostPeerKeyBackup.UnboundGraceSeconds);
                for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + FrostPeerKeyBackup.MaxReservedBackupsPerLeader; i++)
                    await StoreAfterCeremony("later-junk-ceremony:" + i, "xLeadsJunk");

                Assert.Contains("vault-being-created:1", Held());
                Assert.Contains("vault-being-created:1", await RecoveredFrom(PublicA));
                // What is held for the owner stays bounded: the shared room and the two leaders' own.
                Assert.True(Held().Count <= FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + 2 * FrostPeerKeyBackup.MaxReservedBackupsPerLeader, Held().Count.ToString());
            }
            finally { ForgetCeremonies(); }
        }

        [Fact]
        public async Task A_leaders_room_holds_its_newest_ceremonies_and_its_earlier_ones_are_kept_as_any_other()
        {
            try
            {
                for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace; i++)
                    Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "ceremony-of-no-known-leader:" + i));
                // The shared room is full. A leader's ceremonies still have its own room, for its newest.
                for (var i = 0; i < FrostPeerKeyBackup.MaxReservedBackupsPerLeader; i++)
                {
                    Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("creators-vault:" + i, "xVaultCreator"));
                    Age(10);
                }
                // One more of the same leader: it is stored, and the leader's earliest goes to the shared room, which has none left for it.
                Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("creators-vault:newest", "xVaultCreator"));

                var held = Held();
                Assert.Contains("creators-vault:newest", held);
                Assert.Contains("creators-vault:1", held);
                Assert.DoesNotContain("creators-vault:0", held);
                Assert.Equal(FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + FrostPeerKeyBackup.MaxReservedBackupsPerLeader, held.Count);
            }
            finally { ForgetCeremonies(); }
        }

        [Fact]
        public async Task When_more_leaders_have_backups_than_have_room_the_room_goes_to_those_holding_most_on_chain()
        {
            try
            {
                var accounts = StateData.GetAccountStateTrei();
                for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace; i++)
                    Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "ceremony-of-no-known-leader:" + i));
                // As many leaders as have room, each holding 5 VFX, each with one ceremony's backup.
                for (var i = 0; i < FrostPeerKeyBackup.MaxReservedLeaders; i++)
                {
                    accounts.InsertSafe(new AccountStateTrei { Key = "xLeader" + i, Balance = 5M, Nonce = 0 });
                    Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("ceremony-of-leader:" + i, "xLeader" + i));
                }

                // One more leader holding less: its backup has no room of its own, and the shared room is full.
                accounts.InsertSafe(new AccountStateTrei { Key = "xHoldsLess", Balance = 1M, Nonce = 0 });
                Assert.Equal((HttpStatusCode)429, await StoreAfterCeremony("ceremony-of-holds-less:1", "xHoldsLess"));
                // One holding the same as those already there: they came first.
                accounts.InsertSafe(new AccountStateTrei { Key = "xHoldsTheSame", Balance = 5M, Nonce = 0 });
                Assert.Equal((HttpStatusCode)429, await StoreAfterCeremony("ceremony-of-holds-the-same:1", "xHoldsTheSame"));
                Assert.All(Enumerable.Range(0, FrostPeerKeyBackup.MaxReservedLeaders), i => Assert.Contains("ceremony-of-leader:" + i, Held()));

                // A vault's creator holding more than they do: its backup is stored, in the place of one of theirs.
                accounts.InsertSafe(new AccountStateTrei { Key = "xVaultCreator", Balance = 6M, Nonce = 0 });
                Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("vault-being-created:2", "xVaultCreator"));

                var held = Held();
                Assert.Contains("vault-being-created:2", held);
                Assert.Equal(FrostPeerKeyBackup.MaxReservedLeaders - 1, held.Count(u => u.StartsWith("ceremony-of-leader:")));
                Assert.Equal(FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + FrostPeerKeyBackup.MaxReservedLeaders, held.Count);
            }
            finally { ForgetCeremonies(); }
        }

        /// <summary>
        /// A peer holding an owner's recent backups and the newest of every leader's ceremonies sends them all on a
        /// recovery request, and the owner's reader keeps them all: it read only as many as the recent ones, so a backup
        /// the peer wrote after them was left out of an answer still taken as complete.
        /// </summary>
        [Fact]
        public async Task A_recovery_reads_every_backup_a_peer_keeps_before_its_vault_exists()
        {
            try
            {
                for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace; i++)
                    Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "ceremony-of-no-known-leader:" + i));
                for (var leader = 0; leader < FrostPeerKeyBackup.MaxReservedLeaders; leader++)
                    for (var i = 0; i < FrostPeerKeyBackup.MaxReservedBackupsPerLeader; i++)
                        Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony($"ceremony-of-leader:{leader}:{i}", "xLeader" + leader));
                var most = FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + FrostPeerKeyBackup.MaxReservedLeaders * FrostPeerKeyBackup.MaxReservedBackupsPerLeader;
                Assert.Equal(most, Held().Count);
                Assert.Equal(most, (await RecoveredFrom(PublicA)).Length);

                // The owner's reader, as recovery reads a peer's answer; none of the ids names a contract yet.
                Globals.ValidatorAddress = PublicA;
                var timestamp = TimeUtil.GetTime();
                var nonce = FrostKeyBackupService.NewRecoveryNonce();
                var request = JsonConvert.SerializeObject(new
                {
                    RequesterAddress = _me, PeerAddress = PublicA, Timestamp = timestamp, Nonce = nonce,
                    Signature = SignatureService.CreateSignature(FrostKeyBackupService.BuildRecoverySignMessage(_me, PublicA, timestamp, nonce), _key, _pub),
                });
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                using var answer = await server.CreateClient().PostAsync("/frost/backup/recover", new StringContent(request, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                var read = (await FrostKeyBackupService.ReadRecoveryAnswerAsync(await answer.Content.ReadAsStreamAsync(), default, _ => false))!;
                Assert.True(read.Complete);
                Assert.Equal(Held().OrderBy(u => u, StringComparer.Ordinal), read.Items.Select(i => i.SmartContractUID).OrderBy(u => u, StringComparer.Ordinal));
                Assert.Contains(read.Items, i => i.SmartContractUID == $"ceremony-of-leader:{FrostPeerKeyBackup.MaxReservedLeaders - 1}:{FrostPeerKeyBackup.MaxReservedBackupsPerLeader - 1}");
            }
            finally { ForgetCeremonies(); }
        }

        /// <summary>
        /// A vault minted after its ceremony whose backup was never sent again still reads here as awaiting a contract.
        /// It does not hold a leader's room against a ceremony that does await one.
        /// </summary>
        [Fact]
        public async Task Backups_of_vaults_minted_since_do_not_hold_the_leaders_room_against_a_new_ceremony()
        {
            try
            {
                var accounts = StateData.GetAccountStateTrei();
                for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace; i++)
                    Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "ceremony-of-no-known-leader:" + i));
                // As many leaders as have room, each holding more than the next one will; then their vaults are minted,
                // and none of the backups is sent again.
                for (var i = 0; i < FrostPeerKeyBackup.MaxReservedLeaders; i++)
                {
                    accounts.InsertSafe(new AccountStateTrei { Key = "xMinted" + i, Balance = 5M, Nonce = 0 });
                    Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("vault-minted-since:" + i, "xMinted" + i));
                }
                for (var i = 0; i < FrostPeerKeyBackup.MaxReservedLeaders; i++) Mint("vault-minted-since:" + i, _me, PublicA, HolderA);
                Assert.All(FrostPeerKeyBackup.GetBackupsForOwner(_me).Where(b => b.SmartContractUID.StartsWith("vault-minted-since:")), b => Assert.True(b.Unbound));

                // A new leader, holding less than they do, finishes a ceremony: its backup is kept.
                accounts.InsertSafe(new AccountStateTrei { Key = "xNewLeader", Balance = 1M, Nonce = 0 });
                Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("vault-being-created:4", "xNewLeader"));

                var held = FrostPeerKeyBackup.GetBackupsForOwner(_me);
                Assert.True(Assert.Single(held, b => b.SmartContractUID == "vault-being-created:4").Unbound);
                var minted = held.Where(b => b.SmartContractUID.StartsWith("vault-minted-since:")).ToList();
                Assert.Equal(FrostPeerKeyBackup.MaxReservedLeaders, minted.Count);   // none was lost
                Assert.All(minted, b => Assert.False(b.Unbound));                     // and none still awaits a contract
                Assert.Equal(FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace, held.Count(b => b.SmartContractUID.StartsWith("ceremony-of-no-known-leader:")));
            }
            finally { ForgetCeremonies(); }
        }

        /// <summary>The chain is asked about a leader's backups only when more leaders have backups than have room.</summary>
        [Fact]
        public void A_store_asks_the_chain_about_leaders_backups_only_when_more_leaders_have_them_than_have_room()
        {
            Globals.ValidatorAddress = PublicA;
            var now = TimeUtil.GetTime();
            void Row(string uid, string leader) => Assert.True(FrostPeerKeyBackup.SaveBackup(new FrostPeerKeyBackup
            {
                OwnerAddress = _me, SmartContractUID = uid, EncryptedBlob = "blob", PlaintextHash = new string('a', 64), GroupPublicKey = GroupKey,
                Unbound = true, StoredTimestamp = now, CeremonyLeader = leader,
            }));
            var asked = new List<string>();
            bool OnChain(string uid) { asked.Add(uid); return false; }

            for (var i = 0; i < FrostPeerKeyBackup.MaxReservedLeaders; i++) Row("ceremony:" + i, "xLeader" + i);
            FrostPeerKeyBackup.TrimUnbound(_me, OnChain, now, _ => 1M);
            Assert.Empty(asked);

            Row("ceremony:one-more", "xOneMoreLeader");
            FrostPeerKeyBackup.TrimUnbound(_me, OnChain, now, _ => 1M);
            Assert.Equal(FrostPeerKeyBackup.MaxReservedLeaders + 1, asked.Count); // each once
            Assert.Equal(asked.Count, asked.Distinct().Count());
        }

        // ── The leader the owner names in its store request ───────────────────────────────────

        private static string NewAddress()
        {
            var key = new PrivateKey("secp256k1");
            return AccountData.GetHumanAddress("04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant());
        }

        /// <summary>
        /// A store request from the owner naming its ceremony's leader, at the real route of this node, which is
        /// <paramref name="peer"/>. <paramref name="sent"/> is the leader the request carries when it is not the one signed.
        /// </summary>
        private async Task<HttpStatusCode> StoreNaming(string peer, string contract, string leader, string? sent = null, bool dropField = false)
        {
            Globals.ValidatorAddress = peer;
            var timestamp = TimeUtil.GetTime();
            var blob = FrostKeyBackupService.RandomNonceBlobPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes($"backup of {contract} #{++_stores}"));
            var hash = new string('a', 64);
            var message = FrostKeyBackupService.BuildStoreSignMessage(_me, contract, timestamp, 1, GroupKey, hash, blob, leader);
            var request = JObject.FromObject(new
            {
                OwnerAddress = _me, SmartContractUID = contract, EncryptedBlob = blob, PlaintextHash = hash, GroupPublicKey = GroupKey,
                CeremonyLeader = sent ?? leader, Version = 1, Timestamp = timestamp, Signature = SignatureService.CreateSignature(message, _key, _pub),
            });
            if (dropField) request.Remove("CeremonyLeader");
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            return (await server.CreateClient().PostAsync("/frost/backup/store", new StringContent(request.ToString(), Encoding.UTF8, "application/json"))).StatusCode;
        }

        [Fact]
        public async Task A_peer_with_no_session_of_the_ceremony_keeps_the_backup_for_the_leader_the_owner_named()
        {
            var creator = NewAddress();
            var junkLeader = NewAddress();
            // Another leader's ceremonies fill what the owner may have awaiting a contract on this peer, which holds no session of any of them.
            for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + FrostPeerKeyBackup.MaxReservedBackupsPerLeader; i++)
                Assert.Equal(HttpStatusCode.OK, await StoreNaming(PublicA, "junk-ceremony:" + i, junkLeader));

            // The vault creator's ceremony: stored, and filed under the leader the owner named.
            Assert.Equal(HttpStatusCode.OK, await StoreNaming(PublicA, "vault-being-created:5", creator));
            Assert.Equal(creator, FrostPeerKeyBackup.GetBackup(_me, "vault-being-created:5")!.CeremonyLeader);

            Age(FrostPeerKeyBackup.UnboundGraceSeconds);
            for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + FrostPeerKeyBackup.MaxReservedBackupsPerLeader; i++)
                await StoreNaming(PublicA, "later-junk-ceremony:" + i, junkLeader);

            Assert.Contains("vault-being-created:5", Held());
            Assert.Contains("vault-being-created:5", await RecoveredFrom(PublicA));
            Assert.True(Held().Count <= FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace + 2 * FrostPeerKeyBackup.MaxReservedBackupsPerLeader, Held().Count.ToString());
        }

        [Fact]
        public async Task A_request_that_names_no_leader_is_stored_and_filed_as_before()
        {
            // No session here: no leader, and the owner's room for such backups is the shared one.
            for (var i = 0; i < FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace; i++)
                Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "ceremony:" + i));
            Assert.Equal("", FrostPeerKeyBackup.GetBackup(_me, "ceremony:0")!.CeremonyLeader ?? "");
            Assert.Equal((HttpStatusCode)429, await StoreAt(PublicA, "one-too-many:2"));

            try
            {
                // With a session of its own, this node's session names the leader.
                Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("ceremony-this-node-took-part-in:1", "xItsLeader"));
                Assert.Equal("xItsLeader", FrostPeerKeyBackup.GetBackup(_me, "ceremony-this-node-took-part-in:1")!.CeremonyLeader);
            }
            finally { ForgetCeremonies(); }
        }

        [Fact]
        public async Task A_request_whose_leader_was_changed_or_removed_after_signing_is_refused()
        {
            var signed = NewAddress();
            Assert.Equal(HttpStatusCode.Forbidden, await StoreNaming(PublicA, "ceremony-changed:1", signed, sent: NewAddress()));
            Assert.Equal(HttpStatusCode.Forbidden, await StoreNaming(PublicA, "ceremony-changed:2", signed, dropField: true));
            // A leader is an address.
            Assert.Equal(HttpStatusCode.BadRequest, await StoreNaming(PublicA, "ceremony-changed:3", "not-an-address"));
            Assert.Equal(HttpStatusCode.BadRequest, await StoreNaming(PublicA, "ceremony-changed:4", new string('x', FrostPeerKeyBackup.MaxIdChars + 1)));
            Assert.Empty(Held());

            // Unchanged, it is stored.
            Assert.Equal(HttpStatusCode.OK, await StoreNaming(PublicA, "ceremony-changed:1", signed));
            Assert.Equal(signed, FrostPeerKeyBackup.GetBackup(_me, "ceremony-changed:1")!.CeremonyLeader);
        }

        [Fact]
        public async Task The_ceremony_this_node_finished_itself_decides_the_leader_before_the_owners_word_and_a_session_not_finished_after_it()
        {
            try
            {
                var named = NewAddress();
                TookPartIn("ceremony-finished-here:1", "xLedItHere");
                Assert.Equal(HttpStatusCode.OK, await StoreNaming(PublicA, "ceremony-finished-here:1", named));
                Assert.Equal("xLedItHere", FrostPeerKeyBackup.GetBackup(_me, "ceremony-finished-here:1")!.CeremonyLeader);

                TookPartIn("ceremony-not-finished-here:1", "xOpenedItHere", finished: false);
                Assert.Equal(HttpStatusCode.OK, await StoreNaming(PublicA, "ceremony-not-finished-here:1", named));
                Assert.Equal(named, FrostPeerKeyBackup.GetBackup(_me, "ceremony-not-finished-here:1")!.CeremonyLeader);
            }
            finally { ForgetCeremonies(); }
        }

        /// <summary>
        /// The other validators as the owner's node reaches them: one answers at this build's real store route, one as a
        /// build that knows only the request without a leader (it checks the signature over that message alone).
        /// </summary>
        private sealed class MixedPeers : HttpMessageHandler
        {
            private readonly HttpClient _thisBuild;
            private readonly string _earlierBuildHost;
            public readonly List<(string Host, JObject Body, HttpStatusCode Answer)> Requests = new();
            public MixedPeers(HttpClient thisBuild, string earlierBuildHost) { _thisBuild = thisBuild; _earlierBuildHost = earlierBuildHost; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var text = await request.Content!.ReadAsStringAsync(ct);
                var body = JObject.Parse(text);
                HttpResponseMessage answer;
                if (request.RequestUri!.Host != _earlierBuildHost)
                    answer = await _thisBuild.PostAsync("/frost/backup/store", new StringContent(text, Encoding.UTF8, "application/json"), ct);
                else
                {
                    var message = FrostKeyBackupService.BuildStoreSignMessage((string)body["OwnerAddress"]!, (string)body["SmartContractUID"]!, (long)body["Timestamp"]!,
                        (int)body["Version"]!, (string?)body["GroupPublicKey"], (string?)body["PlaintextHash"], (string)body["EncryptedBlob"]!);
                    answer = SignatureService.VerifySignature((string)body["OwnerAddress"]!, message, (string)body["Signature"]!)
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(new { Success = true,
                            StoredHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((string)body["EncryptedBlob"]!))).ToLower() }), Encoding.UTF8, "application/json") }
                        : new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"Success\":false,\"Message\":\"Invalid signature\"}", Encoding.UTF8, "application/json") };
                }
                lock (Requests) Requests.Add((request.RequestUri.Host, body, answer.StatusCode));
                return answer;
            }
        }

        [Fact]
        public async Task The_owners_node_names_the_leader_of_its_own_ceremony_and_a_peer_on_an_earlier_build_still_stores_the_backup()
        {
            var leader = NewAddress();
            var share = Share("vault-being-created:6", _me, HolderA, HolderB);
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var earlierBuild = _addressOfIp.Single(a => a.Value == HolderB).Key;
            var thisBuild = _addressOfIp.Single(a => a.Value == HolderA).Key;
            var peers = new MixedPeers(server.CreateClient(), earlierBuild);
            FrostKeyBackupService.BackupHttpForTests = new HttpClient(peers);
            try
            {
                // The owner's node finished the ceremony, under this leader.
                var session = new DKGSession
                {
                    SessionId = Guid.NewGuid().ToString(), SmartContractUID = share.SmartContractUID, LeaderAddress = leader, ParticipantAddresses = new List<string> { _me, HolderA, HolderB },
                    StartTimestamp = TimeUtil.GetTime(), LastProgressTimestamp = TimeUtil.GetTime(), IsCompleted = true, GroupPublicKey = GroupKey,
                };
                Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
                _ceremonies.Add(session);
                Assert.Equal(leader, FrostKeyBackupService.CeremonyLeaderToName(_me, share.SmartContractUID, share));
                Globals.ValidatorAddress = HolderA; // the node answering at the real route

                var (stored, failed) = await FrostKeyBackupService.BroadcastBackupToValidators(_me, share.SmartContractUID, share, VBTCValidatorRegistry.GetActiveValidators());

                Assert.Equal((2, 0), (stored, failed));
                List<(string Host, JObject Body, HttpStatusCode Answer)> requests;
                lock (peers.Requests) requests = peers.Requests.ToList();
                // This build's peer: one request, naming the leader, stored and filed under it.
                var taken = Assert.Single(requests, r => r.Host == thisBuild);
                Assert.Equal(leader, (string?)taken.Body["CeremonyLeader"]);
                Assert.Equal(HttpStatusCode.OK, taken.Answer);
                // The earlier build's peer: the request naming the leader is refused for its signature, and the one without is stored.
                var toEarlier = requests.Where(r => r.Host == earlierBuild).ToList();
                Assert.Equal(2, toEarlier.Count);
                Assert.Equal(leader, (string?)toEarlier[0].Body["CeremonyLeader"]);
                Assert.Equal(HttpStatusCode.Forbidden, toEarlier[0].Answer);
                Assert.Null(toEarlier[1].Body["CeremonyLeader"]);
                Assert.Equal(HttpStatusCode.OK, toEarlier[1].Answer);

                // A session held no longer (the periodic re-broadcast, hours on): the request without a leader, to every peer, once.
                ForgetCeremonies();
                Assert.Null(FrostKeyBackupService.CeremonyLeaderToName(_me, share.SmartContractUID, share));
                lock (peers.Requests) peers.Requests.Clear();
                var (resent, _, refailed) = await FrostKeyBackupService.SmartBroadcastBackupToValidators(_me, share.SmartContractUID, share, VBTCValidatorRegistry.GetActiveValidators());
                Assert.Equal((2, 0), (resent, refailed));
                lock (peers.Requests) requests = peers.Requests.ToList();
                Assert.Equal(2, requests.Count);
                Assert.All(requests, r => Assert.Null(r.Body["CeremonyLeader"]));
                // The peer that filed it under the leader still does.
                Globals.ValidatorAddress = HolderA;
                Assert.Equal(leader, FrostPeerKeyBackup.GetBackup(_me, share.SmartContractUID)!.CeremonyLeader);

                // Once the vault is on chain no leader is named, whatever session is held.
                _ceremonies.Add(session);
                Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
                Mint(share.SmartContractUID, _me, HolderA, HolderB);
                Assert.Null(FrostKeyBackupService.CeremonyLeaderToName(_me, share.SmartContractUID, share));
            }
            finally
            {
                ForgetCeremonies();
                FrostKeyBackupService.BackupHttpForTests = new HttpClient(_peers);
            }
        }

        [Fact]
        public void A_request_naming_a_leader_is_signed_over_a_message_that_is_never_the_one_without()
        {
            var plain = FrostKeyBackupService.BuildStoreSignMessage("xOwner", "sc-1", 42, 1, "G", "PH", "blob");
            Assert.Equal(plain, FrostKeyBackupService.BuildStoreSignMessage("xOwner", "sc-1", 42, 1, "G", "PH", "blob", null));
            Assert.Equal(plain, FrostKeyBackupService.BuildStoreSignMessage("xOwner", "sc-1", 42, 1, "G", "PH", "blob", ""));
            var led = FrostKeyBackupService.BuildStoreSignMessage("xOwner", "sc-1", 42, 1, "G", "PH", "blob", "xLeader");
            Assert.Equal($"{FrostKeyBackupService.StoreWithLeaderPrefix}|xLeader|{plain}", led);
            Assert.NotEqual(led, FrostKeyBackupService.BuildStoreSignMessage("xOwner", "sc-1", 42, 1, "G", "PH", "blob", "xOther"));
            // An address has no bar in it, so no owner's message without a leader begins as this one does.
            Assert.False(VerifiedXCore.Utilities.AddressValidateUtility.ValidateRBXAddress(led.Split('.')[0]));
        }

        [Fact]
        public async Task A_backup_sent_again_after_this_nodes_session_is_gone_keeps_its_leader()
        {
            try
            {
                Assert.Equal(HttpStatusCode.OK, await StoreAfterCeremony("vault-being-created:3", "xVaultCreator"));
                ForgetCeremonies(); // an hour on, the session is no longer held

                // The owner's periodic re-broadcast, still before the vault is on chain.
                Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "vault-being-created:3"));
                Assert.Equal("xVaultCreator", FrostPeerKeyBackup.GetBackup(_me, "vault-being-created:3")!.CeremonyLeader);

                // Once the vault is minted the backup is the vault's, and no leader's.
                Mint("vault-being-created:3", _me, PublicA, HolderA);
                Assert.Equal(HttpStatusCode.OK, await StoreAt(PublicA, "vault-being-created:3"));
                var kept = FrostPeerKeyBackup.GetBackup(_me, "vault-being-created:3")!;
                Assert.False(kept.Unbound);
            }
            finally { ForgetCeremonies(); }
        }

        [Fact]
        public void The_leader_of_a_ceremony_is_the_one_this_node_finished_it_under_or_the_only_one_it_holds_a_session_of()
        {
            try
            {
                Assert.Null(FrostSessionStorage.CeremonyLeaderOf("ceremony-not-taken-part-in:1", _me, GroupKey));

                // Not finished here yet when the owner's backup arrives: the session's leader.
                TookPartIn("ceremony-under-way:1", "xLeaderA", finished: false);
                Assert.Equal("xLeaderA", FrostSessionStorage.CeremonyLeaderOf("ceremony-under-way:1", _me, GroupKey));
                Assert.Null(FrostSessionStorage.CeremonyLeaderOf("ceremony-under-way:1", "xNotAParticipant", GroupKey));

                // Sessions of two leaders under one id: the one finished with the backup's key, else neither.
                TookPartIn("ceremony-under-way:1", "xLeaderB", finished: false);
                Assert.Null(FrostSessionStorage.CeremonyLeaderOf("ceremony-under-way:1", _me, GroupKey));
                TookPartIn("ceremony-under-way:1", "xLeaderB", finished: true);
                Assert.Equal("xLeaderB", FrostSessionStorage.CeremonyLeaderOf("ceremony-under-way:1", _me, "0x" + GroupKey.ToUpperInvariant()));
                Assert.Null(FrostSessionStorage.CeremonyLeaderOf("ceremony-under-way:1", _me, "02" + new string('e', 64)));
            }
            finally { ForgetCeremonies(); }
        }
    }
}
