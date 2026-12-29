using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Automatic key recovery, as the FROST server starts it: it waits for this validator to be active (its REGISTER in
    /// a block) without asking peers, then restores every share it does not hold, whether or not it holds others, and
    /// asks again, with a growing wait, until a round in which every peer answered restores nothing new. The waits are
    /// shortened here; the peers answer through the recovery's test hook.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostAutoRecoveryTests : IAsyncLifetime
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly Block? _priorLastBlock = Globals.LastBlock;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly bool _priorFrostValidator = Globals.IsFrostValidator;
        private readonly int _priorPort = Globals.FrostValidatorPort;
        private readonly (TimeSpan, TimeSpan, TimeSpan, TimeSpan) _priorWaits =
            (FrostServer.AutoRecoveryFirstDelay, FrostServer.AutoRecoveryInactivePoll, FrostServer.AutoRecoveryFirstRetry, FrostServer.AutoRecoveryMaxRetry);
        private readonly string _me;
        private readonly string _pub;
        private long _height = 70;
        private int _asked;
        private readonly List<Task> _loops = new();

        /// <summary>The recovery as the FROST server starts it; stopped by Dispose if a test ends before it does.</summary>
        private Task StartRecovery()
        {
            var loop = FrostServer.AutoRecoverFrostKeysIfNeeded();
            _loops.Add(loop);
            return loop;
        }

        public FrostAutoRecoveryTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"autorecover_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            var key = new PrivateKey("secp256k1");
            _pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            _me = AccountData.GetHumanAddress(_pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = _me, PublicKey = _pub, PrivateKey = key.secret.ToString("x") });
            Globals.ValidatorAddress = _me;
            Globals.IsFrostValidator = true;
            Globals.IsChainSynced = true;
            FrostServer.AutoRecoveryFirstDelay = TimeSpan.FromMilliseconds(10);
            FrostServer.AutoRecoveryInactivePoll = TimeSpan.FromMilliseconds(20);
            FrostServer.AutoRecoveryFirstRetry = TimeSpan.FromMilliseconds(50);
            FrostServer.AutoRecoveryMaxRetry = TimeSpan.FromMilliseconds(200);
            // Backups sent to the peers at start (for the shares held) reach a closed port and fail at once.
            var closed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            closed.Start();
            Globals.FrostValidatorPort = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            // The peers are active validators.
            AddBlock(Register("xPeerA"), Register("xPeerB"));
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            Globals.IsFrostValidator = false;   // a loop still running ends at its next turn
            var ending = Task.WhenAll(_loops);
            bool inTime;
            try
            {
                inTime = await Within(ending, 5_000);
                await ending; // never close the stores under a delayed loop
            }
            finally
            {
                FrostKeyBackupService.FetchFromPeerForTests = null;
                (FrostServer.AutoRecoveryFirstDelay, FrostServer.AutoRecoveryInactivePoll, FrostServer.AutoRecoveryFirstRetry, FrostServer.AutoRecoveryMaxRetry) = _priorWaits;
                Globals.IsFrostValidator = _priorFrostValidator;
                Globals.FrostValidatorPort = _priorPort;
                Globals.IsChainSynced = _priorSynced;
                Globals.LastBlock = _priorLastBlock!;
                Globals.ValidatorAddress = _priorValidator!;
                VBTCValidatorRegistry.InvalidateCache();
                try { DbContext.CloseDB(); } catch { }
                Globals.CustomPath = _priorCustomPath;
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
            Assert.True(inTime, "auto-recovery did not stop within five seconds");
        }

        private VfxTx Register(string address) => new()
        {
            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = address, ToAddress = address, Hash = "reg-" + address,
            Data = JsonConvert.SerializeObject(new { ValidatorAddress = address, IPAddress = "127.0.0.1", FrostPublicKey = _pub, IsS3C = false }),
        };

        /// <summary>A block on top of the chain with these transactions.</summary>
        private void AddBlock(params VfxTx[] txs)
        {
            var block = new Block { Height = ++_height, Hash = $"h{_height}-{Guid.NewGuid():N}", PrevHash = Globals.LastBlock?.Hash ?? "", Transactions = txs.ToList() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Globals.LastBlock = block;
            VBTCValidatorRegistry.InvalidateCache();
        }

        private readonly Dictionary<string, TestVaultKey> _keys = new();
        private FrostValidatorKeyStore Share(string contract) => TestVaultKey.ShareOnChain(_keys, contract, _me);

        private FrostKeyBackupService.BackupRecoveryItem BackupOf(string contract)
        {
            var (blob, hash) = FrostKeyBackupService.EncryptKeyPackage(_me, contract, Share(contract));
            return new FrostKeyBackupService.BackupRecoveryItem { SmartContractUID = contract, EncryptedBlob = blob!, PlaintextHash = hash ?? "" };
        }

        /// <summary>Each peer holds these backups; a peer listed in <paramref name="silent"/> does not answer.</summary>
        private void PeersHold(IEnumerable<FrostKeyBackupService.BackupRecoveryItem> backups, params string[] silent)
        {
            var held = backups.ToList();
            FrostKeyBackupService.FetchFromPeerForTests = peer =>
            {
                Interlocked.Increment(ref _asked);
                return Task.FromResult(silent.Contains(peer.ValidatorAddress) ? null : new List<FrostKeyBackupService.BackupRecoveryItem>(held));
            };
        }

        private static async Task<bool> Within(Task task, int ms) => await Task.WhenAny(task, Task.Delay(ms)) == task;

        [Fact]
        public async Task A_validator_still_reregistering_at_start_recovers_once_its_REGISTER_lands_and_asks_no_peer_before()
        {
            PeersHold(new[] { BackupOf("vault-a:1"), BackupOf("vault-b:2") });

            var recovery = StartRecovery();
            await Task.Delay(300);
            Assert.False(recovery.IsCompleted);   // still waiting for this validator to be active
            Assert.Equal(0, Volatile.Read(ref _asked));

            AddBlock(Register(_me));               // the REGISTER lands
            Assert.True(await Within(recovery, 10_000));

            Assert.NotNull(FrostValidatorKeyStore.GetKeyPackage("vault-a:1", _me));
            Assert.NotNull(FrostValidatorKeyStore.GetKeyPackage("vault-b:2", _me));
        }

        /// <summary>
        /// A set of seats that cannot be read leaves the recovery without the validators to ask, as it starts and in the rounds after: it goes on, and
        /// recovers the missing share once the set can be read.
        /// </summary>
        [Fact]
        public async Task A_failed_read_of_the_seats_does_not_end_the_recovery()
        {
            var prior = (Globals.KeyHoldersBySeatHeight, Globals.SeatPopulationHeight);
            try
            {
                // Before anything reads the seats: saving a share does, on a thread of its own.
                var sets = DbContext.DB_BtcAttest.GetCollection(ValidatorSeats.SetsCollection);
                sets.Upsert(new LiteDB.BsonDocument { ["_id"] = 1L, ["Members"] = "not a list" });
                (Globals.KeyHoldersBySeatHeight, Globals.SeatPopulationHeight) = (1, 1);
                Assert.Equal(1, ValidatorSeats.ChangePointAtOrBelow(_height));
                Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Share("vault-a:1")));
                AddBlock(Register(_me));
                Assert.ThrowsAny<Exception>(() => UnlistedSeats.WithListed());
                PeersHold(new[] { BackupOf("vault-a:1"), BackupOf("vault-b:2") });

                var recovery = StartRecovery();
                await Task.Delay(300);
                Assert.False(recovery.IsCompleted);
                Assert.Equal(0, Volatile.Read(ref _asked));

                sets.DeleteAll();
                Assert.True(await Within(recovery, 10_000));
                Assert.NotNull(FrostValidatorKeyStore.GetKeyPackage("vault-b:2", _me));
            }
            finally { (Globals.KeyHoldersBySeatHeight, Globals.SeatPopulationHeight) = prior; }
        }

        [Fact]
        public async Task A_validator_that_holds_some_shares_recovers_the_ones_it_does_not_and_leaves_the_others_as_they_are()
        {
            var kept = Share("vault-a:1");
            kept.KeyPackage = "kp-held-here";
            kept.CreatedTimestamp = 12345;
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(kept));
            AddBlock(Register(_me));
            PeersHold(new[] { BackupOf("vault-a:1"), BackupOf("vault-b:2") });

            Assert.True(await Within(StartRecovery(), 10_000));

            Assert.Equal(Share("vault-b:2").KeyPackage, FrostValidatorKeyStore.GetKeyPackage("vault-b:2", _me)!.KeyPackage);
            var held = FrostValidatorKeyStore.GetKeyPackage("vault-a:1", _me)!;
            Assert.Equal("kp-held-here", held.KeyPackage);
            Assert.Equal(12345, held.CreatedTimestamp);
        }

        [Fact]
        public async Task A_validator_that_holds_every_share_asks_each_peer_once_and_a_peer_that_never_answers_is_asked_with_growing_waits_then_no_more()
        {
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Share("vault-a:1")));
            AddBlock(Register(_me));
            PeersHold(new[] { BackupOf("vault-a:1") });

            Assert.True(await Within(StartRecovery(), 10_000));
            Assert.Equal(2, Volatile.Read(ref _asked));   // one round, both peers, then done

            // One peer down: each round asks both peers twice (the recovery's own second try). Rounds are spaced 50, 100,
            // then 200 ms, and after 8 rounds in a row restore nothing it stops: 32 asks, over at least 1.35 s of waits.
            _asked = 0;
            PeersHold(new[] { BackupOf("vault-a:1") }, "xPeerB");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.True(await Within(StartRecovery(), 10_000));
            Assert.Equal(4 * FrostServer.AutoRecoveryRoundsWithoutNews, Volatile.Read(ref _asked));
            Assert.True(clock.ElapsedMilliseconds >= 50 + 100 + 5 * 200, $"rounds came {clock.ElapsedMilliseconds} ms apart in all");
        }
    

        [Fact]
        public async Task A_share_a_peer_returns_only_on_a_later_round_is_recovered_and_that_round_starts_the_count_again()
        {
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Share("vault-a:1")));
            AddBlock(Register(_me));
            var a = BackupOf("vault-a:1");
            var b = BackupOf("vault-b:2");
            int roundsA = 0, callsB = 0;
            // Peer A answers every time with the share held here. Peer B does not answer for five rounds (each round asks
            // it twice), answers once with the share missing here, then does not answer again.
            FrostKeyBackupService.FetchFromPeerForTests = peer =>
            {
                if (peer.ValidatorAddress == "xPeerA")
                {
                    Interlocked.Increment(ref roundsA);
                    return Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(new() { a });
                }
                return Task.FromResult(Interlocked.Increment(ref callsB) == 11 ? new List<FrostKeyBackupService.BackupRecoveryItem> { b } : null);
            };

            Assert.True(await Within(StartRecovery(), 15_000));

            Assert.Equal(Share("vault-b:2").KeyPackage, FrostValidatorKeyStore.GetKeyPackage("vault-b:2", _me)!.KeyPackage);
            // Rounds 1-5 ask A twice, round 6 (B answers) once, then 8 more rounds without news twice each: 5*2 + 1 + 8*2.
            Assert.Equal(5 * 2 + 1 + FrostServer.AutoRecoveryRoundsWithoutNews * 2, Volatile.Read(ref roundsA));
        }

        /// <summary>
        /// A backup whose vault is not on chain yet is not restored, and is asked for again while every peer answers: a round
        /// after the vault is made restores it. One that never can be checked does not keep the node asking for ever.
        /// </summary>
        [Fact]
        public async Task A_share_whose_vault_comes_on_chain_later_is_restored_by_a_later_round()
        {
            AddBlock(Register(_me));
            var vault = TestVaultKey.Deal("vault-a:1", new[] { _me, "xPeerA", "xPeerB" });
            var never = TestVaultKey.Deal("vault-never:2", new[] { _me, "xPeerA", "xPeerB" });
            var copies = new[] { vault, never }.Select(k => (k.Uid, Blob: FrostKeyBackupService.EncryptKeyPackage(_me, k.Uid, k.Share(_me)).Item1!))
                .Select(c => new FrostKeyBackupService.BackupRecoveryItem { SmartContractUID = c.Uid, EncryptedBlob = c.Blob }).ToList();
            PeersHold(copies);

            var recovery = StartRecovery();
            for (var i = 0; i < 200 && Volatile.Read(ref _asked) < 4; i++) await Task.Delay(20);
            Assert.False(recovery.IsCompleted);
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage("vault-a:1", _me));

            vault.OnChain();
            Assert.True(await Within(recovery, 10_000));
            Assert.Equal(vault.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage("vault-a:1", _me)!.KeyPackage);
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage("vault-never:2", _me));
        }

        /// <summary>
        /// A round asks every peer once more when one did not answer. A copy that could not be checked and came only on the first
        /// asking is waited for all the same: the round does not count as one with nothing left to restore.
        /// </summary>
        [Fact]
        public async Task A_share_that_waits_is_not_forgotten_when_the_peers_are_asked_once_more()
        {
            AddBlock(Register(_me));
            var vault = TestVaultKey.Deal("vault-a:1", new[] { _me, "xPeerA", "xPeerB" });
            var copy = new FrostKeyBackupService.BackupRecoveryItem { SmartContractUID = vault.Uid, EncryptedBlob = FrostKeyBackupService.EncryptKeyPackage(_me, vault.Uid, vault.Share(_me)).Item1! };
            int callsA = 0, callsB = 0;
            // The first round: A returns the copy and B does not answer; asked once more, both answer and return nothing.
            FrostKeyBackupService.FetchFromPeerForTests = peer =>
            {
                Interlocked.Increment(ref _asked);
                if (peer.ValidatorAddress == "xPeerB") return Task.FromResult(Interlocked.Increment(ref callsB) == 1 ? null : new List<FrostKeyBackupService.BackupRecoveryItem>());
                return Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(Interlocked.Increment(ref callsA) == 2 ? new() : new() { copy });
            };

            var recovery = StartRecovery();
            for (var i = 0; i < 200 && Volatile.Read(ref _asked) < 4; i++) await Task.Delay(20);
            vault.OnChain();
            Assert.True(await Within(recovery, 10_000));
            Assert.Equal(vault.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(vault.Uid, _me)?.KeyPackage);
        }
    }
}
