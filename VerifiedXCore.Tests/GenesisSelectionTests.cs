using System;
using System.IO;
using System.Linq;
using System.Threading;
using VerifiedXCore.Extensions;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    [Collection("DbContextSequential")]
    public partial class GenesisSelectionTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"genesis_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly string? _path = Globals.CustomPath;
        private readonly string _expected = Globals.ExpectedGenesisHash;
        private readonly string _chain = BlockchainData.ChainRef;
        private readonly Block _tip = Globals.LastBlock;
        private readonly long _applied = StateData.StateAppliedThrough;
        private readonly bool _synced = Globals.IsChainSynced;
        private bool _open;

        public GenesisSelectionTests()
        {
            Directory.CreateDirectory(_root);
            Globals.CustomPath = _root;
            Globals.ExpectedGenesisHash = "";
            Globals.LastBlock = new Block { Height = -1 };
            StartupService.SetBlockchainChainRef();
            Open();
        }

        private void Open()
        {
            DbContext.Initialize();
            _open = true;
        }

        private void Close()
        {
            if (_open) DbContext.CloseDB();
            _open = false;
        }

        public void Dispose()
        {
            Close();
            BlockchainData.ChainRef = _chain;
            Globals.ExpectedGenesisHash = _expected;
            Globals.CustomPath = _path;
            Globals.LastBlock = _tip;
            Globals.IsChainSynced = _synced;
            StateData.NoteStateAppliedThrough(_applied);
            Directory.Delete(_root, recursive: true);
        }

        private static Block Genesis()
        {
            return BlockData.CreateGenesisBlock(new[] { FirstPayment("first account") });
        }

        private static Transaction FirstPayment(string to)
        {
            var payment = new Transaction
            {
                Amount = 10.0M, FromAddress = "rbx_genesis_transaction", ToAddress = to,
                Signature = "COINBASE_TX", Timestamp = 1643932800, TransactionType = TransactionType.TX
            };
            payment.Build();
            return payment;
        }

        /// <summary>
        /// The first block of a chain with the rule from its start carries as many payments as it states, whether the chain names its
        /// genesis or not, and the scan of a stored chain says so where it does not.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AFirstBlockThatCarriesAnotherNumberOfPaymentsThanItStates_IsNotTaken(bool named)
        {
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight);
            try
            {
                (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight) = (0, 0, 0);
                Block First() => BlockData.CreateGenesisBlock(new[] { "a", "b", "c" }.Select(FirstPayment).ToArray());
                var (genesis, other) = (First(), First());
                other.Transactions = other.Transactions.Append(FirstPayment("c")).ToList();
                Assert.Equal((genesis.Hash, genesis.MerkleRoot), (other.GetBlockHash(), other.MerkleRootOf()));
                Globals.ExpectedGenesisHash = named ? genesis.Hash : "";

                Assert.False(await BlockValidatorService.ValidateBlock(other, false));
                Assert.Null(BlockchainData.GetBlockByHeight(0));
                Assert.Empty(StateData.GetAccountStateTrei().FindAll());
                Assert.True(await BlockValidatorService.ValidateBlock(genesis, false));
                Assert.Equal(10M, StateData.GetSpecificAccountStateTrei("c")?.Balance);

                Globals.LastBlock = genesis;
                Assert.DoesNotContain(AuditReplayScanService.ScanChain().Hits, h => h.Rule.Contains("genesis merkle root"));
                var stored = BlockchainData.GetBlockByHeight(0)!;
                stored.Transactions.Add(FirstPayment("c"));
                BlockchainData.GetBlocks().DeleteMany(b => b.Height == 0);
                BlockchainData.GetBlocks().Insert(stored);
                Assert.Contains(AuditReplayScanService.ScanChain().Hits, h => h.Rule.Contains("genesis merkle root"));
            }
            finally { (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight) = prior; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OnlyTheSelectedFirstBlockReachesTheStoreAndState(bool download)
        {
            var right = Genesis();
            var wrong = Genesis();
            wrong.Timestamp++;
            wrong.Hash = wrong.GetBlockHash();
            Globals.ExpectedGenesisHash = right.Hash;
            Assert.False(await BlockValidatorService.ValidateBlockForTask(wrong, false, blockDownloads: download));
            Assert.False(await BlockValidatorService.ValidateBlock(wrong, false, blockDownloads: download));
            Assert.Null(BlockchainData.GetBlockByHeight(0));
            Assert.Empty(StateData.GetAccountStateTrei().FindAll());
            Assert.Equal(-1, Globals.LastBlock.Height);
            Assert.True(await BlockValidatorService.ValidateBlock(right, false, blockDownloads: download));
            Assert.Equal(right.Hash, BlockchainData.GetBlockHashByHeight(0));
            Assert.Equal(10M, StateData.GetSpecificAccountStateTrei("first account")?.Balance);
        }

        /// <summary>
        /// A chain on which blocks commit to their transactions as written from the first one: its genesis is taken, has its root when the store
        /// is read and opened again, and the next block is taken on it.
        /// </summary>
        [Fact]
        public async Task AChainWhoseBlocksCommitToTheirTransactionsAsWrittenFromTheFirst_StartsAndGoesOn()
        {
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight);
            try
            {
                (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight) = (0, 0, 0);
                var genesis = Genesis();
                Globals.ExpectedGenesisHash = genesis.Hash;
                Assert.True(genesis.HasItsRoot());
                var other = Genesis();
                other.Transactions[0].Data = "x";
                Assert.False(other.HasItsRoot());
                Assert.False(await BlockValidatorService.ValidateBlock(other, false));
                Assert.True(await BlockValidatorService.ValidateBlock(genesis, false));
                Close();
                Open();
                var kept = BlockchainData.GetBlockByHeight(0)!;
                Assert.True(kept.HasItsRoot());
                Assert.Equal((genesis.Hash, genesis.Hash), (kept.Hash, kept.GetBlockHash()));
                Assert.Null(kept.Transactions.Single().Signature);

                var key = TestKeys.New();
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                var producer = AccountData.GetHumanAddress(pub);
                Globals.LastBlock = kept;
                Globals.IsChainSynced = true;
                var reward = new Transaction { FromAddress = "Coinbase_BlkRwd", ToAddress = producer, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(), Amount = 0.0M };
                reward.Amount = BlockVersionUtility.GetBlockVersion(1) < 4 ? BlockchainData.GetBlockReward() : 0.0M;
                reward.Build();
                var next = new Block
                {
                    Height = 1, Version = BlockVersionUtility.GetBlockVersion(1), PrevHash = kept.Hash, Timestamp = TimeUtil.GetTime(), NumOfTx = 1, Validator = producer,
                    ValidatorAnswer = ProofUtility.ComputeVrf(pub, 1, VrfSeed.ThirdInput(1, kept.Hash) ?? kept.Hash).ProofHash, ChainRefId = BlockchainData.ChainRef, Transactions = new[] { reward },
                };
                next.MerkleRoot = next.MerkleRootOf();
                next.Hash = next.GetBlockHash();
                next.ValidatorSignature = SignatureService.CreateSignature(next.Hash, key, pub);
                Assert.True(await BlockValidatorService.ValidateBlock(next, false), BlockDiagnostics.MostRecentRollbackTag());
                Assert.True(BlockchainData.GetBlockByHeight(1)!.HasItsRoot());
            }
            finally { (Globals.TransactionsAsWrittenHeight, Globals.BlockHashV2Height, Globals.CanonicalInputHeight) = prior; }
        }

        [Fact]
        public void SelectionFiltersBeforeTakingTheLowestHash_AndGossipChecksTheSameBlock()
        {
            var a = Genesis();
            var b = Genesis();
            b.Timestamp++;
            b.Hash = b.GetBlockHash();
            var (right, wrong) = string.CompareOrdinal(a.Hash, b.Hash) > 0 ? (a, b) : (b, a);
            Assert.Same(wrong, BlockDownloadService.SelectCanonicalBlock(new() { (wrong, "a") }));
            Globals.ExpectedGenesisHash = right.Hash;
            Assert.Null(BlockDownloadService.SelectCanonicalBlock(new() { (wrong, "a") }));
            Assert.Same(right, BlockDownloadService.SelectCanonicalBlock(new() { (wrong, "a"), (right, "b") }));
            Assert.False(BlockStaging.PassesGossipPreChecks(wrong, out var reason));
            Assert.Contains("genesis", reason);
        }

        [Theory]
        [InlineData("header")]
        [InlineData("transaction")]
        [InlineData("root")]
        public async Task TheCarriedHashAloneDoesNotIdentifyTheBlock(string change)
        {
            var block = Genesis();
            Globals.ExpectedGenesisHash = block.Hash;
            if (change == "header") block.Timestamp++;
            if (change == "transaction") block.Transactions[0].Amount++;
            if (change == "root") block.MerkleRoot = new string('a', 64);
            Assert.Null(BlockDownloadService.SelectCanonicalBlock(new() { (block, "a") }));
            Assert.False(BlockStaging.Stage(block, "source"));
            Assert.False(BlockStaging.TryStageGossip(block, "source"));
            Assert.False(await BlockValidatorService.ValidateBlock(block, false));
            await Assert.ThrowsAsync<BlockchainData.BlockNotStoredException>(() => BlockchainData.AddBlock(block));
            Assert.Throws<BlockchainData.BlockNotStoredException>(() => StateData.CreateGenesisWorldTrei(block));
            Assert.False(await StateData.UpdateTreis(block));
            Assert.Empty(StateData.GetAccountStateTrei().FindAll());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CreatingGenesis_CommitsBlockAndBalancesEvenWhenAStateWriteWaits(bool wait)
        {
            var payments = TransactionData.GenesisPayments(GenesisBalanceUtility.GenesisBalances()).ToList();
            Assert.NotEmpty(payments);
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var world = WorldTrei.GetWorldTrei();
            // Hold the collection's write gate, without a database transaction, until the creator yields.
            // A synchronous writer gets the gate at the timeout instead.
            var hold = wait ? Task.Run(() => world.Command(() =>
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(2));
            })) : Task.CompletedTask;
            if (wait) Assert.True(held.Wait(TimeSpan.FromSeconds(10)));

            try
            {
                await Task.Factory.StartNew(() =>
                {
                    try
                    {
                        var writing = BlockchainData.InitializeChain();
                        release.Set();
                        writing.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
                        Assert.True(DbContext.DB.BeginTrans(), "The genesis transaction was left open on its starting thread.");
                    }
                    finally
                    {
                        // Roll back the probe and clean up even when the assertion failed.
                        DbContext.Rollback("After creating genesis");
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            finally
            {
                release.Set();
                await hold;
            }

            var first = Globals.LastBlock;
            Assert.Equal(0, first.Height);
            Close();
            Globals.ExpectedGenesisHash = first.Hash;
            Open();
            Assert.Equal(first.Hash, BlockchainData.GetBlockHashByHeight(0));
            Assert.Equal(first.StateRoot, Assert.Single(WorldTrei.GetWorldTrei().FindAll()).StateRoot);
            foreach (var payment in payments)
                Assert.Equal(payment.Amount, StateData.GetSpecificAccountStateTrei(payment.ToAddress)?.Balance);
            Assert.Empty(TransactionData.GetPool().FindAll());
        }

        [Fact]
        public async Task CreatingGenesis_WritesEveryBalanceAndItsAmountOnReopen()
        {
            var sheet = Enumerable.Range(1, 3_000).ToDictionary(i => $"RHolder{i:D6}xxxxxxxxxxxxxxxxxxxxx", i => i + 0.125M);
            TransactionData.GetPool().Insert(Genesis().Transactions.Single());
            await BlockchainData.InitializeChain(sheet);
            var hash = Globals.LastBlock.Hash;
            Close();
            Globals.ExpectedGenesisHash = hash;
            Open();

            var first = BlockchainData.GetBlockByHeight(0);
            Assert.Equal(hash, first.Hash);
            Assert.Equal(sheet.Count, first.Transactions.Count);
            Assert.Equal(sheet.Values.Sum(), first.Transactions.Sum(t => t.Amount));
            var balances = StateData.GetAccountStateTrei().FindAll().ToDictionary(a => a.Key, a => a.Balance);
            Assert.Equal(sheet.Count, balances.Count);
            foreach (var (address, balance) in sheet) Assert.Equal(balance, balances[address]);
            Assert.Empty(TransactionData.GetPool().FindAll());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AChangedCountOrTotalStopsLocalCreation(bool differentCount)
        {
            var first = Genesis();
            var payment = first.Transactions.Single();
            var sheet = first.Transactions.ToDictionary(t => t.ToAddress, t => t.Amount);
            GenesisRules.RequireBalances(first, sheet);
            if (differentCount)
            {
                sheet[payment.ToAddress] -= 1;
                sheet.Add("another account", 1);
            }
            else sheet[payment.ToAddress] += 1;
            Assert.Throws<BlockchainData.BlockNotStoredException>(() => GenesisRules.RequireBalances(first, sheet));
        }

        [Fact]
        public async Task LocalCreationRefusesBeforeChangingEvenThePool()
        {
            var payment = Genesis().Transactions[0];
            TransactionData.GetPool().Insert(payment);
            Globals.ExpectedGenesisHash = new string('0', 64);
            await Assert.ThrowsAsync<BlockchainData.BlockNotStoredException>(() => BlockchainData.InitializeChain());
            Assert.Equal(payment.Hash, Assert.Single(TransactionData.GetPool().FindAll()).Hash);
            Assert.Null(BlockchainData.GetBlockByHeight(0));
            Assert.Empty(StateData.GetAccountStateTrei().FindAll());
        }

        [Theory]
        [InlineData("missing")]
        [InlineData("different")]
        [InlineData("header")]
        [InlineData("reference")]
        public void AStoreFromAnotherChainOrMissingBlockZero_StopsAndCanStillBeOpened(string reason)
        {
            var stored = Genesis();
            if (reason == "missing") stored.Height = 1;
            if (reason == "header") stored.Timestamp++;
            if (reason == "reference")
            {
                stored.ChainRefId = "other chain";
                stored.Hash = stored.GetBlockHash();
            }
            BlockchainData.GetBlocks().Insert(stored);
            StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = "held", Balance = 42M });
            Close();
            Globals.ExpectedGenesisHash = reason == "different" ? new string('d', 64) : stored.Hash;
            var error = Assert.ThrowsAny<InvalidOperationException>(Open);
            Assert.Contains("block 0", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(Globals.ExpectedGenesisHash, error.Message);
            Globals.ExpectedGenesisHash = reason == "different" ? stored.Hash : "";
            Open();
            Assert.Equal(stored.Hash, BlockchainData.GetBlockHashByHeight(stored.Height));
            Assert.Equal(42M, StateData.GetSpecificAccountStateTrei("held")?.Balance);
        }

        [Fact]
        public void AnEmptyStoreMayStartAndWaitForTheSelectedBlock()
        {
            Close();
            Globals.ExpectedGenesisHash = new string('c', 64);
            Open();
            Assert.Null(BlockchainData.GetBlockByHeight(0));
        }

        [Fact]
        public async Task ASlotCanRestoreOnlyOnTheSelectedChain_WithItsAnchor()
        {
            var block = Genesis();
            Globals.ExpectedGenesisHash = block.Hash;
            BlockchainData.GetBlocks().Insert(block);
            Globals.LastBlock = new Block { Height = 40, Hash = new string('b', 64), Transactions = Array.Empty<Transaction>() };
            BlockchainData.GetBlocks().Insert(Globals.LastBlock);
            Globals.IsChainSynced = true;
            StateTreiStatusService.SetSynced(40);
            var accounts = StateData.GetAccountStateTrei();
            accounts.Insert(new AccountStateTrei { Key = "in slot", Balance = 12M });
            await StateSnapshotService.UpdateCycleAsync(40, Globals.LastBlock.Hash);
            var slot = StateSnapshotService.PickVerifiedSlotForRestore(40);
            Assert.NotNull(slot);
            accounts.DeleteMany(a => a.Key == "in slot");
            Globals.ExpectedGenesisHash = new string('c', 64);
            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(40));
            Assert.False(StateSnapshotService.RestoreSlotToLive(slot!.SlotId));
            Assert.Null(StateData.GetSpecificAccountStateTrei("in slot"));

            Globals.ExpectedGenesisHash = block.Hash;
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Assert.Equal(12M, StateData.GetSpecificAccountStateTrei("in slot")?.Balance);
            slot.BlockHash = null;
            SnapshotManifest.GetManifest()!.Upsert(slot);
            Assert.False(StateSnapshotService.VerifySlotAnchor(slot));
            Assert.False(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Globals.ExpectedGenesisHash = "";
            Assert.True(StateSnapshotService.VerifySlotAnchor(slot));
        }

        [Fact]
        public async Task TheWrongChainCannotReplaceLiveStateFromASlotOrThroughReplay()
        {
            BlockchainData.GetBlocks().Insert(Genesis());
            StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = "held", Balance = 42M });
            Globals.ExpectedGenesisHash = new string('c', 64);
            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(0));
            Assert.False(StateSnapshotService.RestoreSlotToLive(0));
            Assert.False(await BlockRollbackUtility.ResetTreis());
            Assert.Equal(42M, StateData.GetSpecificAccountStateTrei("held")?.Balance);
        }
    }
}
