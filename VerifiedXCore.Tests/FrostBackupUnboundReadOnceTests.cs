using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A store of a backup under an id that names no vault looks the owner's other such backups up on chain, to find any
    /// whose vault has been minted since. Each id is read from chain once while the chain stays at the same tip, however
    /// many stores follow; a read that failed is read again, and a backup whose id names a vault by a later tip is bound
    /// to it and kept. Requests go through the node's real route.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostBackupUnboundReadOnceTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly Block? _priorLastBlock = Globals.LastBlock;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly long _priorAppliedThrough = StateData.StateAppliedThrough;
        private readonly PrivateKey _ownerKey = new("secp256k1");
        private readonly string _ownerPub;
        private readonly string _owner;
        private const string Me = "xThisNodeValidator000000000000000";
        private static readonly string GroupKey = "02" + new string('b', 64);

        /// <summary>Contracts on chain that are no vault, by their body, and how many times each body has run.</summary>
        private readonly Dictionary<string, string> _uidOfBody = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _runsOf = new(StringComparer.Ordinal);
        private Func<string, bool>? _failRead;
        private int _readDelayMs;
        private long _timestamp;

        public FrostBackupUnboundReadOnceTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"unboundreadonce_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FrostFFIAvailable = true;
            _ownerPub = "04" + Convert.ToHexString(_ownerKey.publicKey().toString()).ToLowerInvariant();
            _owner = AccountData.GetHumanAddress(_ownerPub);
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = Me;
            MoveTipTo(40);
            _timestamp = TimeUtil.GetTime() - 30;

            SmartContractMain.DecompileForTests = body =>
            {
                if (!_uidOfBody.TryGetValue(body, out var uid)) return;
                _runsOf.AddOrUpdate(uid, 1, (_, n) => n + 1);
                if (_readDelayMs > 0) System.Threading.Thread.Sleep(_readDelayMs);
                if (_failRead?.Invoke(uid) == true) throw new IOException("the contract store could not be read");
            };
            FrostPeerKeyBackup.ForgetStoreRequests();
        }

        public void Dispose()
        {
            SmartContractMain.DecompileForTests = null;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.IsChainSynced = _priorSynced;
            Globals.LastBlock = _priorLastBlock!;
            Globals.ValidatorAddress = _priorValidator!;
            StateData.NoteStateAppliedThrough(-1);
            StateData.NoteStateAppliedThrough(_priorAppliedThrough);
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>
        /// A new block on top, its state applied unless <paramref name="applied"/> says otherwise: the owner is an active
        /// validator, its REGISTER in the block.
        /// </summary>
        private void MoveTipTo(long height, bool applied = true)
        {
            var tip = new Block
            {
                Height = height, Hash = $"h{height}-" + Guid.NewGuid().ToString("N"),
                Transactions = new List<VfxTx> { new VfxTx
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = _owner, ToAddress = _owner, Hash = "reg-owner-" + height,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = _owner, IPAddress = "10.0.7.1", FrostPublicKey = _ownerPub, IsS3C = false }),
                } },
            };
            BlockchainData.GetBlocks().InsertSafe(tip);
            Globals.LastBlock = tip;
            if (applied) StateData.NoteStateAppliedThrough(height);
            VBTCValidatorRegistry.InvalidateCache();
        }

        /// <summary>
        /// One backup of the owner for each of more ceremony leaders than have room of their own, each filed under the
        /// id of a contract on chain that is no vault: every store then looks each of them up on chain.
        /// </summary>
        private List<string> SeedUnboundBackupsUnderContracts(string prefix, int count = FrostPeerKeyBackup.MaxReservedLeaders + 1)
        {
            var uids = new List<string>();
            for (var i = 0; i < count; i++)
            {
                var uid = $"{prefix}:{i}";
                var body = VbtcTestContracts.BuildContractData(uid, _owner, features: null);
                _uidOfBody[body] = uid;
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body });
                SaveUnbound(uid, "xLeader" + prefix + i);
                uids.Add(uid);
            }
            return uids;
        }

        private void SaveUnbound(string uid, string leader) => Assert.True(FrostPeerKeyBackup.SaveBackup(new FrostPeerKeyBackup
        {
            OwnerAddress = _owner, SmartContractUID = uid, EncryptedBlob = "blob", PlaintextHash = new string('a', 64), GroupPublicKey = GroupKey,
            Unbound = true, StoredTimestamp = TimeUtil.GetTime(), CeremonyLeader = leader,
        }));

        /// <summary>A store request its owner signed, for an id that names no contract (a ceremony whose vault is not minted yet).</summary>
        private async Task<HttpStatusCode> StoreAsync(string uid)
        {
            var (code, text) = await AnswerToAsync(StoreRequest(uid));
            Assert.True(code == HttpStatusCode.OK, $"{uid}: {(int)code} {text}");
            return code;
        }

        private string StoreRequest(string uid)
        {
            var timestamp = System.Threading.Interlocked.Increment(ref _timestamp);
            var blob = FrostKeyBackupService.RandomNonceBlobPrefix + Convert.ToBase64String(new byte[200]);
            var hash = new string('a', 64);
            var message = FrostKeyBackupService.BuildStoreSignMessage(_owner, uid, timestamp, 1, GroupKey, hash, blob);
            return JsonConvert.SerializeObject(new
            {
                OwnerAddress = _owner, SmartContractUID = uid, EncryptedBlob = blob, PlaintextHash = hash, GroupPublicKey = GroupKey,
                Version = 1, Timestamp = timestamp, Signature = SignatureService.CreateSignature(message, _ownerKey, _ownerPub),
            });
        }

        private static async Task<(HttpStatusCode Code, string Text)> AnswerToAsync(string body)
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var answer = await server.CreateClient().PostAsync("/frost/backup/store", new StringContent(body, Encoding.UTF8, "application/json"));
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        private int RunsOf(string uid) => _runsOf.TryGetValue(uid, out var n) ? n : 0;

        /// <summary>While the disk does not keep up no backup is taken. The very same request is, once it does: the refusal used nothing of it up.</summary>
        [Fact]
        public async Task While_the_disk_is_far_behind_no_backup_is_taken_and_the_same_request_is_taken_later()
        {
            var request = StoreRequest("ceremony-awaiting-its-vault:1");
            var prior = StoreCheckpoint.MostPages;
            try
            {
                StoreCheckpoint.MostPages = 0;                       // any log is too long
                var (code, text) = await AnswerToAsync(request);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, code);
                Assert.Contains(StoreCheckpoint.FarBehind, text);
                Assert.Empty(FrostPeerKeyBackup.GetBackupsForOwner(_owner));
            }
            finally { StoreCheckpoint.MostPages = prior; }
            Assert.Equal(HttpStatusCode.OK, (await AnswerToAsync(request)).Code);
            Assert.Single(FrostPeerKeyBackup.GetBackupsForOwner(_owner));
        }

        [Fact]
        public async Task Stores_at_one_tip_read_each_unbound_id_from_chain_once()
        {
            var uids = SeedUnboundBackupsUnderContracts("not-a-vault");

            await StoreAsync("ceremony-awaiting-its-vault:1");
            // Every id is looked up, each once.
            Assert.All(uids, uid => Assert.Equal(1, RunsOf(uid)));

            // More stores at the same tip read none of them again.
            await StoreAsync("ceremony-awaiting-its-vault:2");
            await StoreAsync("ceremony-awaiting-its-vault:3");
            Assert.All(uids, uid => Assert.Equal(1, RunsOf(uid)));

            // A new block: each is read once again, at the new tip.
            MoveTipTo(41);
            await StoreAsync("ceremony-awaiting-its-vault:4");
            await StoreAsync("ceremony-awaiting-its-vault:5");
            Assert.All(uids, uid => Assert.Equal(2, RunsOf(uid)));

            // The backups are all kept: none of the ids names a vault, and each leader's newest has room.
            var held = FrostPeerKeyBackup.GetBackupsForOwner(_owner);
            Assert.All(uids, uid => Assert.True(Assert.Single(held, b => b.SmartContractUID == uid).Unbound));
        }

        [Fact]
        public async Task Overlapping_stores_at_one_tip_share_each_ids_read()
        {
            var uids = SeedUnboundBackupsUnderContracts("not-a-vault");
            // Each contract takes a while to read, so the stores below look the same ids up at the same time.
            _readDelayMs = 40;

            await Task.WhenAll(Enumerable.Range(1, 4).Select(i => StoreAsync("ceremony-awaiting-its-vault:" + i)));

            Assert.All(uids, uid => Assert.Equal(1, RunsOf(uid)));
        }

        [Fact]
        public async Task A_read_that_failed_while_others_waited_on_it_is_not_held()
        {
            var uids = SeedUnboundBackupsUnderContracts("not-a-vault");
            var unreadable = uids[0];
            var failures = 1;
            _failRead = uid => uid == unreadable && System.Threading.Interlocked.Decrement(ref failures) >= 0;
            _readDelayMs = 40;

            await Task.WhenAll(Enumerable.Range(1, 3).Select(i => StoreAsync("ceremony-awaiting-its-vault:" + i)));

            // The failed read was given to nobody as an answer: those that waited on it read it again, and the first
            // clean read is held.
            var afterOverlap = RunsOf(unreadable);
            Assert.True(afterOverlap >= 2, $"read {afterOverlap} time(s)");
            _readDelayMs = 0;
            await StoreAsync("ceremony-awaiting-its-vault:4");
            Assert.True(RunsOf(unreadable) <= afterOverlap + 1);
            await StoreAsync("ceremony-awaiting-its-vault:5");
            var settled = RunsOf(unreadable);
            await StoreAsync("ceremony-awaiting-its-vault:6");
            Assert.Equal(settled, RunsOf(unreadable));
        }

        [Fact]
        public async Task A_read_that_failed_is_read_again_at_the_same_tip()
        {
            var uids = SeedUnboundBackupsUnderContracts("not-a-vault");
            var unreadable = uids[3];
            var failures = 1;
            _failRead = uid => uid == unreadable && failures-- > 0;

            await StoreAsync("ceremony-awaiting-its-vault:1");
            Assert.Equal(1, RunsOf(unreadable));

            // Its answer was not held: the next store reads it again, and only it.
            await StoreAsync("ceremony-awaiting-its-vault:2");
            Assert.Equal(2, RunsOf(unreadable));
            Assert.All(uids.Where(u => u != unreadable), uid => Assert.Equal(1, RunsOf(uid)));

            // Read cleanly the second time, it is now held.
            await StoreAsync("ceremony-awaiting-its-vault:3");
            Assert.Equal(2, RunsOf(unreadable));
            Assert.True(Assert.Single(FrostPeerKeyBackup.GetBackupsForOwner(_owner), b => b.SmartContractUID == unreadable).Unbound);
        }

        [Fact]
        public async Task A_backup_whose_id_names_a_vault_at_a_later_tip_is_bound_to_it_and_kept()
        {
            var uids = SeedUnboundBackupsUnderContracts("not-a-vault");
            const string Ceremony = "vault-minted-later:1";
            SaveUnbound(Ceremony, "xLeaderOfTheVault");

            // No vault yet: the backup awaits its contract.
            await StoreAsync("ceremony-awaiting-its-vault:1");
            Assert.True(FrostPeerKeyBackup.GetBackup(_owner, Ceremony)!.Unbound);

            // The vault is minted, its snapshot holding the owner and this node, and lands in the next block.
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Ceremony,
                ContractData = VbtcTestContracts.VaultContractData(Ceremony, _owner, "bc1qfixture", GroupKey, snapshot: new[] { _owner, Me }),
            });
            MoveTipTo(41);

            await StoreAsync("ceremony-awaiting-its-vault:2");
            var bound = FrostPeerKeyBackup.GetBackup(_owner, Ceremony);
            Assert.NotNull(bound);
            Assert.False(bound!.Unbound);

            // And the ids that name no vault are still each read once at this tip.
            Assert.All(uids, uid => Assert.Equal(2, RunsOf(uid)));
        }

        [Fact]
        public async Task Reads_made_while_the_state_is_not_applied_through_the_tip_are_not_held()
        {
            var uids = SeedUnboundBackupsUnderContracts("not-a-vault");

            // A block stored whose state is not applied yet (or was applied in part): every store reads from chain.
            MoveTipTo(41, applied: false);
            await StoreAsync("ceremony-awaiting-its-vault:1");
            await StoreAsync("ceremony-awaiting-its-vault:2");
            Assert.All(uids, uid => Assert.Equal(2, RunsOf(uid)));

            // Once it is applied, a read is held at that tip.
            StateData.NoteStateAppliedThrough(41);
            await StoreAsync("ceremony-awaiting-its-vault:3");
            await StoreAsync("ceremony-awaiting-its-vault:4");
            Assert.All(uids, uid => Assert.Equal(3, RunsOf(uid)));
        }

        [Fact]
        public async Task A_store_for_a_vault_this_node_holds_a_share_of_is_stored_bound()
        {
            SeedUnboundBackupsUnderContracts("not-a-vault");
            const string Vault = "vault-on-chain:1";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Vault,
                ContractData = VbtcTestContracts.VaultContractData(Vault, _owner, "bc1qfixture", GroupKey, snapshot: new[] { _owner, Me }),
            });

            await StoreAsync(Vault);
            var stored = FrostPeerKeyBackup.GetBackup(_owner, Vault);
            Assert.NotNull(stored);
            Assert.False(stored!.Unbound);
        }
    }
}
