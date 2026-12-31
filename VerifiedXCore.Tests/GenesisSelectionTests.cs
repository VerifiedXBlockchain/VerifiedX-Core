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
        public async Task AnEmptyStoreMayStartAndWaitForTheSelectedBlock()
        {
            Close();
            Globals.ExpectedGenesisHash = new string('c', 64);
            Open();
            await Privacy.PrivacyDbRebuildService.EnsureRebuiltOnceAtStartupAsync(_ => { }); // what a first start writes is no state of a chain
            Close();
            Open();
            Assert.Null(BlockchainData.GetBlockByHeight(0));
        }

        /// <summary>
        /// Balances of blocks that are not stored stop the start: block 0 would be added to them. The message says to keep the folder, nothing in it is
        /// changed, and no config database is made by a start that stops. A new folder starts, and so does this one where no genesis is selected.
        /// </summary>
        [Fact]
        public async Task BalancesWithoutTheirBlocks_StopTheStart_AndTheFolderIsLeftAsItIs()
        {
            var block = Genesis();
            StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = "first account", Balance = 999M });
            Close();
            var config = Path.Combine(GetPathUtility.GetDatabasePath(), ConfigFile);
            File.Delete(config);
            Globals.ExpectedGenesisHash = block.Hash;
            for (var i = 0; i < 2; i++)
            {
                var error = Assert.Throws<GenesisRules.WrongChainException>(Open);
                Assert.Contains("rsrvastatetrei.db", error.Message);
                Assert.Contains(block.Hash, error.Message);
                Assert.Contains("Keep this folder", error.Message);
                Assert.False(File.Exists(config));
            }
            Globals.ExpectedGenesisHash = "";
            Open();
            Assert.Equal(999M, StateData.GetSpecificAccountStateTrei("first account")?.Balance);
            Close();

            Globals.CustomPath = Path.Combine(_root, "new") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(Globals.CustomPath);
            Globals.ExpectedGenesisHash = block.Hash;
            Open();
            Assert.True(await BlockValidatorService.ValidateBlock(block, false, blockDownloads: true));
            Assert.Equal(10M, StateData.GetSpecificAccountStateTrei("first account")?.Balance);
            Close();
            Open(); // with its block stored the same balances are this chain's
            Assert.Equal(10M, StateData.GetSpecificAccountStateTrei("first account")?.Balance);
        }

        public static System.Collections.Generic.IEnumerable<object[]> StateOfTheChain() => StateSnapshotService.Sources.Select(s => new object[] { s.Tag });

        /// <summary>
        /// The same for each other table the blocks make, those outside the state commitment too: with a burned contract's UID, a name or a vote of
        /// another chain the node would refuse what the others take.
        /// </summary>
        [Theory]
        [MemberData(nameof(StateOfTheChain))]
        public void StateWithoutItsBlocks_StopsTheStart(string tag)
        {
            var (_, db, collection) = StateSnapshotService.Sources.Single(s => s.Tag == tag);
            var id = db()!.GetCollection(collection).Insert(new LiteDB.BsonDocument { ["_id"] = tag is "btcscript" or "btccoin" or "btcpay" ? "a row" : 7_000_000 });
            var file = DbContext.FileNameOf(db()!);
            Assert.EndsWith(".db", file); // the message names a file the operator can find
            Close();
            Globals.ExpectedGenesisHash = Here;
            var error = Assert.Throws<GenesisRules.WrongChainException>(Open);
            foreach (var text in new[] { file, collection, Here, "Keep this folder" }) Assert.Contains(text, error.Message);

            Globals.ExpectedGenesisHash = "";
            Open();
            Assert.NotNull(db()!.GetCollection(collection).FindById(id));
        }

        /// <summary>
        /// A folder with keys and old state, and no blocks, stops the start. What the message says to do lets the node go on with its keys: with the block
        /// store of another node in it, one that was stopped short too, the folder is taken, and a rebuild clears the old state and leaves the keys
        /// and what the node signed.
        /// </summary>
        [Theory]
        [InlineData("tokenvote", false)]
        [InlineData("vbtcv2x", false)]
        [InlineData("vbtcv2c", true)]
        [InlineData("privpool", true)]
        [InlineData("astate", true)]
        public async Task KeysBesideOldState_AreUsedAgainAsTheMessageSays(string tag, bool stoppedShort)
        {
            var block = Genesis();
            var (_, db, collection) = StateSnapshotService.Sources.Single(s => s.Tag == tag);
            Func<LiteDB.ILiteCollection<LiteDB.BsonDocument>>[] keys =
            {
                () => DbContext.DB_vBTC.GetCollection("rsrv_frost_validator_keys"), () => DbContext.DB_Privacy.GetCollection(Privacy.PrivacyDbContext.PRIV_WALLETS),
                () => DbContext.DB_HD_Wallet.GetCollection(DbContext.RSRV_HD_WALLET), () => DbContext.DB_Bitcoin.GetCollection(DbContext.RSRV_BITCOIN),
                () => DbContext.DB_Shares.GetCollection(DbContext.RSRV_SHARES), () => DbContext.DB_Keystore.GetCollection(DbContext.RSRV_KEYSTORE),
            };
            Globals.ExpectedGenesisHash = block.Hash;
            Assert.Null(GenesisRules.ConfigRefusal()); // a node of this chain, which signed on it
            Assert.True(CasterMembershipStore.TryMarkSigned(1, "a record", "its casters", 40));
            AccountData.GetAccounts().Insert(new Account { Address = "first account", PublicKey = "public", PrivateKey = "the key" });
            foreach (var key in keys) key().Insert(new LiteDB.BsonDocument { ["_id"] = 7, ["Key"] = "the key" });
            db()!.GetCollection(collection).Insert(new LiteDB.BsonDocument { ["_id"] = 7_000_000 });
            Close();
            var error = Assert.Throws<GenesisRules.WrongChainException>(Open);
            foreach (var text in new[] { collection, "rsrvblkdata.db", "rsrvblkdata-log.db", "rebuildstate" }) Assert.Contains(text, error.Message);
            Assert.DoesNotContain(ConfigFile, error.Message); // it is of this chain: what the node signed goes with its keys

            var (home, folder) = (Globals.CustomPath, GetPathUtility.GetDatabasePath());
            Globals.CustomPath = Path.Combine(_root, "other") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(Globals.CustomPath);
            Open();
            Assert.True(await BlockValidatorService.ValidateBlock(block, false, blockDownloads: true));
            DbContext.DB.WaitForLog();
            if (!stoppedShort) Close();
            foreach (var file in new[] { DbContext.RSRV_DB_NAME, GenesisRules.BlockLog })
            {
                var from = Path.Combine(GetPathUtility.GetDatabasePath(), file);
                if (!File.Exists(from)) continue;
                using var read = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stoppedShort && file == GenesisRules.BlockLog) Assert.NotEqual(0, read.Length); // the block is in the log only
                using var written = new FileStream(Path.Combine(folder, file), FileMode.Create);
                read.CopyTo(written);
            }
            Close();

            Globals.CustomPath = home;
            Open();
            Assert.Equal(block.Hash, BlockchainData.GetBlockByHeight(0)?.Hash);
            Assert.True(await BlockRollbackUtility.ResetTreis()); // rebuildstate
            Assert.Null(db()!.GetCollection(collection).FindById(7_000_000));
            Assert.Equal(10M, StateData.GetSpecificAccountStateTrei("first account")?.Balance);
            var account = AccountData.GetSingleAccount("first account")!;
            Assert.Equal(("the key", 10M), (account.PrivateKey, account.Balance));
            Assert.All(keys, key => Assert.Equal("the key", key().FindById(7)["Key"].AsString));
            Assert.Equal(1, Config(CasterMembershipStore.SIGNED_MARKER_COLLECTION).Count());
        }

        /// <summary>
        /// Where what the node signed in such a folder is of another chain, or nothing says of which, the message says to move the config database out
        /// too: beside the new blocks it would be taken for one of this chain and keep the node silent. Nothing is noted in it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OldStateBesideSignaturesOfAnotherChain_IsToldToLeaveThemOut(bool noted)
        {
            StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = "first account", Balance = 999M });
            if (noted) DbContext.DB_Config.GetCollection<GenesisRules.ConfigChain>(GenesisRules.ConfigChainCollection).Insert(new GenesisRules.ConfigChain { GenesisHash = Elsewhere });
            else DbContext.DB_Config.GetCollection<SigningRecord.SilenceRow>(SigningRecord.COLLECTION_NAME).Upsert(new SigningRecord.SilenceRow { SilencedThrough = 7_500_000 });
            Close();
            Globals.ExpectedGenesisHash = Here;
            for (var i = 0; i < 2; i++) StopsAt("rsrvastatetrei.db", "rebuildstate", $"Move {ConfigFile} out of the database folder");
            Globals.ExpectedGenesisHash = "";
            Open();
            Assert.Equal(noted ? Elsewhere : null, Noted());
        }

        /// <summary>A table that a state rebuild wipes is one the start asks: a new one can't be left out. (Nothing writes the old validator table any more.)</summary>
        [Fact]
        public void EveryTableARebuildWipes_IsAskedAtTheStart()
        {
            var asked = StateSnapshotService.Sources.Select(s => s.Coll);
            var wiped = StateData.StateCollections().Concat(Bitcoin.Services.VBTCWithdrawalStoreRebuildService.StoreCollections).Append(DbContext.RSRV_VBTC_V2_CONTRACTS);
            Assert.Equal(new[] { DbContext.RSRV_VBTC_V2_VALIDATORS }, wiped.Except(asked));
        }

        /// <summary>
        /// A node whose config database is missing makes a new one as the last of its stores. A start that ends before that, on a store it cannot
        /// open or on one that belongs to another chain, leaves none: the next start still counts the record of what was signed as lost.
        /// </summary>
        [Theory]
        [InlineData("rsrvwaldata.db")]
        [InlineData("rsrvpeersdata.db")]
        [InlineData("rsrvdnr.db")]
        [InlineData("rsrvsnapshot.db")]
        public void AStartThatEndsEarly_MakesNoConfigDatabase(string held)
        {
            Close();
            var folder = GetPathUtility.GetDatabasePath();
            File.Delete(Path.Combine(folder, ConfigFile));
            using (new FileStream(Path.Combine(folder, held), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.ThrowsAny<Exception>(Open);
            foreach (var (_, db) in DbContext.Stores()) db.Dispose(); // the process ends
            Assert.False(File.Exists(Path.Combine(folder, ConfigFile)));

            Open();
            Assert.False(DbContext.ConfigExistedAtOpen);
            Close();
            Open();
            Assert.True(DbContext.ConfigExistedAtOpen);
        }

        // ── The config database, which lies beside the block store and names no chain by itself ──────────────────

        private const string ConfigFile = "rsrvconfig.db";
        private static readonly string Here = new('c', 64), Elsewhere = new('d', 64);

        private static LiteDB.ILiteCollection<LiteDB.BsonDocument> Config(string collection) => DbContext.DB_Config.GetCollection(collection);

        private static string? Noted() => DbContext.DB_Config.GetCollection<GenesisRules.ConfigChain>(GenesisRules.ConfigChainCollection).FindById(1)?.GenesisHash;

        private void StopsAt(params string[] said)
        {
            var error = Assert.Throws<GenesisRules.WrongChainException>(Open);
            foreach (var text in said.Append(ConfigFile).Append(Globals.ExpectedGenesisHash)) Assert.Contains(text, error.Message);
        }

        public static System.Collections.Generic.IEnumerable<object[]> WhatANodeSigned() => SigningRecord.SignedRows.Append("silenced").Append("alarm").Select(r => new object[] { r });

        /// <summary>
        /// The block store of another chain was removed and the config database beside it was not: what the node signed there would keep it from
        /// signing here. It does not start, says which file it is, and changes nothing in it. Without that file it starts.
        /// </summary>
        [Theory]
        [MemberData(nameof(WhatANodeSigned))]
        public void SignaturesWithNoBlockThatSaysOnWhichChain_StopTheStart_AndTheFileIsLeftAsItIs(string row)
        {
            var silence = row is "silenced" or "alarm";
            var collection = silence ? SigningRecord.COLLECTION_NAME : row;
            if (silence) DbContext.DB_Config.GetCollection<SigningRecord.SilenceRow>(collection).Upsert(new SigningRecord.SilenceRow { SilencedThrough = row == "silenced" ? 7_000_000 : 0, AlarmThrough = row == "alarm" ? 7_000_000 : 0 });
            else Config(collection).Insert(new LiteDB.BsonDocument { ["_id"] = 7_000_000 });
            Close();
            Globals.ExpectedGenesisHash = Here;

            StopsAt(collection);
            StopsAt(collection); // the next start too: nothing was noted

            Globals.ExpectedGenesisHash = "";
            Open();
            Assert.Null(Noted());
            Assert.Equal(1, Config(collection).Count());
            Close();
            File.Move(Path.Combine(GetPathUtility.GetDatabasePath(), ConfigFile), Path.Combine(_root, ConfigFile));
            Globals.ExpectedGenesisHash = Here;
            Open();
            Assert.Equal(Here, Noted());
        }

        /// <summary>A node that never signed starts, whatever else it holds: committee records it pulled, and the row each node's first start writes.</summary>
        [Fact]
        public void AWalletThatNeverSigned_StartsWithItsOldConfigDatabase()
        {
            DbContext.DB_Config.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Insert(0, new CasterMembershipRecord { RecordSeq = 0, RecordHash = "another chain's" });
            DbContext.DB_Config.GetCollection<SigningRecord.SilenceRow>(SigningRecord.COLLECTION_NAME).Insert(new SigningRecord.SilenceRow { PendingNoRecord = true });
            Close();
            Globals.ExpectedGenesisHash = Here;
            Open();
            Assert.Equal(Here, Noted());
        }

        /// <summary>A node of the selected chain goes on starting with what it signed there, also when its block store is empty again.</summary>
        [Fact]
        public void ANodeOfTheSelectedChain_StartsWithItsSignatures()
        {
            Close();
            Globals.ExpectedGenesisHash = Here;
            Open();
            Assert.Equal(Here, Noted());
            Assert.True(CasterMembershipStore.TryMarkSigned(1, "a record", "its casters", 40));
            Close();
            Open();
            Assert.Equal(1, Config(CasterMembershipStore.SIGNED_MARKER_COLLECTION).Count());
        }

        /// <summary>A node that held the selected chain's blocks before there was a note is taken at its blocks' word.</summary>
        [Fact]
        public void ABlockStoreOfTheSelectedChain_SaysWhereTheSignaturesAreFrom()
        {
            var block = Genesis();
            BlockchainData.GetBlocks().Insert(block);
            Assert.True(CasterMembershipStore.TryMarkSigned(1, "a record", "its casters", 40));
            Close();
            Globals.ExpectedGenesisHash = block.Hash;
            Open();
            Assert.Equal(block.Hash, Noted());
        }

        /// <summary>A config database noted for another chain stops the start, signatures or not, with this chain's blocks beside it or none.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AConfigDatabaseOfAnotherChain_StopsTheStart(bool blocks)
        {
            var block = Genesis();
            Close();
            Globals.ExpectedGenesisHash = Elsewhere;
            Open();
            if (blocks) BlockchainData.GetBlocks().Insert(block);
            Close();
            Globals.ExpectedGenesisHash = block.Hash;
            StopsAt(Elsewhere);
            Globals.ExpectedGenesisHash = "";
            Open();
            Assert.Equal(Elsewhere, Noted());
        }

        [Fact]
        public void AConfigDatabaseThatCannotBeRead_StopsTheStart()
        {
            Config(SigningRecord.COLLECTION_NAME).Insert(new LiteDB.BsonDocument { ["_id"] = 1, ["SilencedThrough"] = "not a height" });
            Close();
            Globals.ExpectedGenesisHash = Here;
            Assert.Contains($"Cannot read which chain {ConfigFile} is of.", Assert.Throws<GenesisRules.WrongChainException>(Open).Message);
        }

        /// <summary>Where the release pins no genesis, as on every network today, the config database is neither asked nor marked.</summary>
        [Fact]
        public void WithNoGenesisSelected_TheConfigDatabaseIsLeftAlone()
        {
            Assert.True(CasterMembershipStore.TryMarkSigned(1, "a record", "its casters", 40));
            Close();
            Open();
            Assert.False(DbContext.DB_Config.CollectionExists(GenesisRules.ConfigChainCollection));
        }

        /// <summary>A new collection of signatures belongs in the list the start goes by (rsrv_frost_*: in the vBTC database, by withdrawal request).</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryCollectionOfSignatures_IsAskedAtTheStart()
        {
            var source = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, "VerifiedXCore");
            var named = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "\"(rsrv_(?!frost_)\\w*signed\\w*)\"")).Select(m => m.Groups[1].Value).Distinct().ToList();
            Assert.Contains("rsrv_vree_signed", named);
            Assert.Empty(named.Except(SigningRecord.SignedRows));
        }

        private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string file = "") => file;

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
