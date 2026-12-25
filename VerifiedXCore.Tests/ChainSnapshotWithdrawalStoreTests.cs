using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A chain snapshot carries the withdrawal store (requests, and the bridge locks and exits kept in the same file) but
    /// not the vBTC file the cancellations and votes are kept in (it holds key shares). The snapshot's copy of the
    /// withdrawal store is marked as holding an unfinished rebuild, so a node booted from it rebuilds requests,
    /// cancellations and votes from the chain before it judges anything against them.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ChainSnapshotWithdrawalStoreTests : IDisposable
    {
        private const string Vault = "snapshot:1";
        private readonly string _nodeA;
        private readonly string _nodeB;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public ChainSnapshotWithdrawalStoreTests()
        {
            _nodeA = Path.Combine(Path.GetTempPath(), $"snapA_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            _nodeB = Path.Combine(Path.GetTempPath(), $"snapB_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_nodeA);
            Directory.CreateDirectory(_nodeB);
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            foreach (var d in new[] { _nodeA, _nodeB }) try { Directory.Delete(d, recursive: true); } catch { }
        }

        private static Transaction Tx(string hash, TransactionType type, long height, string data) => new()
        {
            Hash = hash, FromAddress = "xRequestorS", ToAddress = "TW_Base", TransactionType = type, Timestamp = 1_755_000_000L + height, Height = height, Data = data,
        };

        private static void InsertBlock(long height, params Transaction[] txs) =>
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = height, Hash = $"block-{height}", PrevHash = $"block-{height - 1}", Timestamp = 1_755_000_000L + height, Transactions = txs.ToList(), NumOfTx = txs.Length,
            });

        private static void ARequestAndItsCancellation()
        {
            InsertBlock(600, Tx("snap-req", TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, 600,
                $"{{\"Function\":\"VBTCWithdrawalRequest()\",\"ContractUID\":\"{Vault}\",\"BTCAddress\":\"tb1q066af78la3rqmnchc396keujllva6turs52749\",\"Amount\":0.2,\"FeeRate\":10}}"));
            InsertBlock(601, Tx("snap-cancel", TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, 601,
                $"{{\"Function\":\"VBTCWithdrawalCancel()\",\"ContractUID\":\"{Vault}\",\"WithdrawalRequestHash\":\"snap-req\",\"FailureProof\":\"\"}}"));
        }

        /// <summary>
        /// A rebuild's marker is in the store of the requests, the cancellations are in another. A node that ends while either of
        /// them still owes a write comes back with the store unfinished, never with one marked whole that lacks a cancellation.
        /// </summary>
        [Theory]
        [InlineData("the cancellations")]
        [InlineData("the requests")]
        [InlineData("that it finished")]
        public async Task ARebuildWhoseLastWritesAreNotOnDisk_StaysUnfinished(string owed)
        {
            Globals.CustomPath = _nodeA;
            DbContext.Initialize();
            ARequestAndItsCancellation();
            var prior = StoreCheckpoint.RepairWait;
            StoreCheckpoint.RepairWait = TimeSpan.FromMilliseconds(300);
            Action? release = null;
            var markers = 0;
            if (owed == "that it finished")
                WatchedStore.Over(DbContext.DB_VBTCWithdrawalRequests, (call, collection) =>
                {
                    if (call == "Upsert" && collection == "rsrv_vbtcwd_rebuild_meta" && ++markers == 2) release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_VBTCWithdrawalRequests);
                });
            else VBTCWithdrawalStoreRebuildService.BlockScannedForTests = height =>
            {
                if (height == 601) release = NodeShutdownTests.HoldTheLogWriter(owed == "the cancellations" ? DbContext.DB_vBTC : DbContext.DB_VBTCWithdrawalRequests);
            };
            try
            {
                var result = await VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("test");
                Assert.NotNull(release);
                Assert.False(result.Success);
                Assert.Equal(1, result.CancellationsCreated);
                Assert.True(VBTCWithdrawalStoreRebuildService.IsUnfinished);
                if (owed == "the cancellations") Assert.Null(StoreCheckpoint.OnDisk(DbContext.DB_VBTCWithdrawalRequests));

                var files = NodeShutdownTests.CopyOfTheFiles();                          // a process that ends here
                try
                {
                    Assert.True(NodeShutdownTests.FromFiles(files, DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS, db => db.GetCollection("rsrv_vbtcwd_rebuild_meta").FindById(1)["Unfinished"].AsBoolean));
                    Assert.Equal(owed != "the cancellations", NodeShutdownTests.FromFiles(files, DbContext.RSRV_DB_VBTC, db => db.GetCollection(DbContext.RSRV_VBTC_V2_CANCELLATIONS).Count() == 1));
                }
                finally { Directory.Delete(files, true); }
            }
            finally
            {
                VBTCWithdrawalStoreRebuildService.BlockScannedForTests = null;
                StoreCheckpoint.RepairWait = prior;
                release?.Invoke();
            }
            Assert.True((await VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("test, again")).Success);
            Assert.False(VBTCWithdrawalStoreRebuildService.IsUnfinished);
        }

        /// <summary>Its start is on disk before the first row is written: when that is not known, nothing is, and the store is as it was.</summary>
        [Fact]
        public async Task ARebuildWhoseStartIsNotOnDisk_WritesNothing()
        {
            Globals.CustomPath = _nodeA;
            DbContext.Initialize();
            ARequestAndItsCancellation();
            var prior = StoreCheckpoint.RepairWait;
            StoreCheckpoint.RepairWait = TimeSpan.FromMilliseconds(300);
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_VBTCWithdrawalRequests);
            try
            {
                Assert.Contains("nothing was changed", (await VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("test")).Message);
                Assert.False(VBTCWithdrawalStoreRebuildService.IsUnfinished);
                Assert.Null(VBTCWithdrawalStoreRebuildService.GetMeta());
                Assert.Null(VBTCWithdrawalRequest.GetByTransactionHash("snap-req", Vault));
            }
            finally
            {
                StoreCheckpoint.RepairWait = prior;
                release();
            }
        }

        /// <summary>A disk that takes longer over the marker than other writes are waited for does not keep the store from being rebuilt.</summary>
        [Fact]
        public async Task ARebuildWhoseStartIsLongInReachingTheDisk_Runs()
        {
            Globals.CustomPath = _nodeA;
            DbContext.Initialize();
            ARequestAndItsCancellation();
            var prior = StoreCheckpoint.DurableWait;
            StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(200);
            var release = NodeShutdownTests.HoldTheLogWriter(DbContext.DB_VBTCWithdrawalRequests);
            var late = Task.Run(async () => { await Task.Delay(1_500); release(); });
            try
            {
                var result = await VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("test");
                Assert.True(result.Success, result.Message);
                Assert.NotNull(VBTCWithdrawalRequest.GetByTransactionHash("snap-req", Vault));
            }
            finally
            {
                await late;
                StoreCheckpoint.DurableWait = prior;
            }
        }

        [Fact]
        public async Task ANodeBootedFromAChainSnapshot_RebuildsItsCancellationsFromTheChain()
        {
            // Node A: a request and its cancellation on chain, the store and the cancellation table written.
            Globals.CustomPath = _nodeA;
            DbContext.Initialize();
            ARequestAndItsCancellation();
            Assert.True((await VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("node A")).Success);
            Assert.NotNull(VBTCWithdrawalCancellation.GetCancellationByWithdrawalHash("snap-req", Vault));
            Assert.False(VBTCWithdrawalStoreRebuildService.IsUnfinished);
            var dbA = GetPathUtility.GetDatabasePath();
            DbContext.CloseDB();

            await LocalDbSnapshotService.CreateChainSnapshotAsync();
            var snapshot = Directory.GetDirectories(Path.Combine(dbA, "snapshots")).Single();
            Assert.True(File.Exists(Path.Combine(snapshot, DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS)));   // locks and exits travel with it
            Assert.False(File.Exists(Path.Combine(snapshot, DbContext.RSRV_DB_VBTC)));                     // key shares do not

            // Node B boots from the snapshot: no cancellation table yet, and the store reads as being rebuilt.
            Globals.CustomPath = _nodeB;
            var dbB = GetPathUtility.GetDatabasePath();
            foreach (var file in Directory.GetFiles(snapshot))
                File.Copy(file, Path.Combine(dbB, Path.GetFileName(file)), overwrite: true);
            DbContext.Initialize();
            Assert.Null(VBTCWithdrawalCancellation.GetCancellationByWithdrawalHash("snap-req", Vault));
            Assert.True(VBTCWithdrawalStoreRebuildService.IsUnfinished);
            Assert.NotNull(VBTCWithdrawalRequest.GetByTransactionHash("snap-req", Vault));

            await VBTCWithdrawalStoreRebuildService.MaybeAutoRebuildOnStartupAsync();
            Assert.False(VBTCWithdrawalStoreRebuildService.IsUnfinished);
            Assert.NotNull(VBTCWithdrawalCancellation.GetCancellationByWithdrawalHash("snap-req", Vault));
        }
    }
}
