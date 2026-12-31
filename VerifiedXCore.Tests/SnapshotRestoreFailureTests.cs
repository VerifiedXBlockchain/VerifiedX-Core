using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A snapshot restore that fails after it has wiped the state (and deleted the blocks above its target) leaves the
    /// in-memory tip on the block store's tip and stops block validation, instead of reading as "nothing changed".
    /// </summary>
    [Collection("DbContextSequential")]
    public class SnapshotRestoreFailureTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorResyncing = Globals.IsResyncing;
        private readonly bool _priorStopTimers = Globals.StopAllTimers;
        private readonly long _priorBondHeight = Globals.ValidatorBondHeight;

        public SnapshotRestoreFailureTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"restore_fail_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            SnapshotRestoreUtility.ClearStateDestroyed();
            // A test that runs the start sets the signing record's process-wide state (restart floor, missing-record wait, writer lock).
            SigningRecord.ResetForTests();
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.IsResyncing = _priorResyncing;
            Globals.StopAllTimers = _priorStopTimers;
            Globals.ValidatorBondHeight = _priorBondHeight;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Block AddBlock(long height)
        {
            var block = new Block
            {
                Height = height, Hash = $"hash-{height}", PrevHash = $"hash-{height - 1}", StateRoot = $"root-{height}", Timestamp = TimeUtil.GetTime(),
                Transactions = new List<Transaction>(),
            };
            BlockchainData.GetBlocks().InsertSafe(block);
            return block;
        }

        /// <summary>
        /// A chain 1..50 with a verified snapshot slot at 45 and no block 46. The validator bonds are made to start at 46,
        /// so replaying block 47 fails: its block-start step finds no bonds (the block that starts them is missing).
        /// </summary>
        private static async Task ChainWithSlotAt45_ThatFailsToReplay()
        {
            Block tip = null!;
            for (long h = 1; h <= 45; h++) tip = AddBlock(h);
            Globals.LastBlock = tip;
            StateTreiStatusService.SetSynced(45);
            await StateSnapshotService.UpdateCycleAsync(45, tip.Hash);
            Assert.NotNull(StateSnapshotService.PickVerifiedSlotForRestore(48));
            for (long h = 47; h <= 50; h++) tip = AddBlock(h);
            Globals.LastBlock = tip;
            Globals.ValidatorBondHeight = 46;
        }

        [Fact]
        public async Task ADeletionThatCannotBeRecordedLeavesNoUsableSlot()
        {
            for (long h = 1; h <= 60; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(60);
            foreach (var height in new[] { 40, 50, 60 })
                await StateSnapshotService.UpdateCycleAsync(height, $"hash-{height}");
            Assert.All(StateSnapshotService.GetSlots(), slot => Assert.Equal(SnapshotSlotStatus.Valid, slot.Status));
            var writes = 0;
            DbContext.DB_Snapshot = WatchedStore.InPlaceOf(DbContext.DB_Snapshot, DbContext.RSRV_DB_SNAPSHOT, (method, name) =>
            {
                if (name == DbContext.RSRV_STATE_TOMBSTONES && method == "Insert" && ++writes == 1)
                    throw new IOException("The deletion could not be saved.");
            });

            using (StateWriteContext.WritingAt(61))
                StateTombstone.Record(StateTombstone.COLL_SCSTATE, "removed");
            Assert.Equal(1, writes);
            Assert.All(StateSnapshotService.GetSlots(), slot => Assert.Equal(SnapshotSlotStatus.Invalid, slot.Status));
            Assert.Null(StateSnapshotService.PickVerifiedSlotForRestore(61));
            Assert.True(StateTreiStatusService.IsSynced());
        }

        /// <summary>
        /// One index page stands as the checkpoint before left it, chosen so that a clear ends without an error, both ends of
        /// the index read empty, and rows are left that only a search by id finds. The repair must not end as synced over them.
        /// </summary>
        [Theory]
        [InlineData(DbContext.RSRV_DNR, false)]
        [InlineData(DbContext.RSRV_DNR, true)]
        [InlineData(DbContext.RSRV_BITCOIN_ADNR, false)]
        [InlineData(DbContext.RSRV_BITCOIN_ADNR, true)]
        [InlineData(DbContext.RSRV_TOKENIZED_WITHDRAWALS, false)]
        [InlineData(DbContext.RSRV_TOKENIZED_WITHDRAWALS, true)]
        public async Task ARepairOverRowsTheIndexNoLongerReaches_LeavesNone_OrSaysItFailed(string name, bool restore)
        {
            for (long h = 0; h <= 45; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(45);
            if (restore)
            {
                await StateSnapshotService.UpdateCycleAsync(45, Globals.LastBlock.Hash);
                Assert.NotNull(StateSnapshotService.PickVerifiedSlotForRestore(45));
            }
            Globals.LastBlock = AddBlock(46);
            using var copy = new MemoryStream();
            copy.Write(TableThatHidesRowsFromAClear(name));
            using var damaged = new LiteDB.LiteDatabase(copy);
            var previous = (DbContext.DB_DNR, DbContext.DB_TokenizedWithdrawals);
            if (name == DbContext.RSRV_TOKENIZED_WITHDRAWALS) DbContext.DB_TokenizedWithdrawals = damaged;
            else DbContext.DB_DNR = damaged;
            try
            {
                var repaired = restore ? await SnapshotRestoreUtility.TryRestoreAsync(46) : await BlockRollbackUtility.ResetTreis();
                Assert.Equal(repaired, StateTreiStatusService.IsSynced());
                if (repaired) Assert.False(HasDataPages(damaged, name));
            }
            finally { (DbContext.DB_DNR, DbContext.DB_TokenizedWithdrawals) = previous; }
        }

        private static bool HasDataPages(LiteDB.LiteDatabase db, string name) => db.GetCollection("$dump").FindAll()
            .Any(page => page["pageType"].AsString == "Data" && page["collection"].AsString == name);

        // How LiteDB links its index is random, so tables are made until one lost page write has this effect (about one in ten).
        private static byte[] TableThatHidesRowsFromAClear(string name)
        {
            const int size = 8192, indexPage = 3; // LiteDB 5: 8 KiB pages, the page's type at byte four
            for (var attempt = 0; attempt < 300; attempt++)
            {
                using var image = new MemoryStream();
                using var db = new LiteDB.LiteDatabase(image);
                var before = Array.Empty<byte>();
                for (var first = 1; first <= 1000; first += 250)
                {
                    db.GetCollection(name).Insert(Enumerable.Range(first, 250).Select(id => new LiteDB.BsonDocument { ["_id"] = id, ["Height"] = id }));
                    db.Checkpoint();
                    var after = image.ToArray();
                    for (var at = size; at < before.Length; at += size)
                    {
                        if (before[at + 4] != indexPage || before.AsSpan(at, size).SequenceEqual(after.AsSpan(at, size))) continue;
                        var stale = (byte[])after.Clone();
                        Array.Copy(before, at, stale, at, size);
                        try
                        {
                            using var trial = new MemoryStream();
                            trial.Write(stale);
                            using var opened = new LiteDB.LiteDatabase(trial);
                            var rows = opened.GetCollection(name);
                            rows.DeleteAll();
                            if (rows.FindAll().FirstOrDefault() == null && HasDataPages(opened, name)) return stale;
                        }
                        catch (Exception) { } // this damage makes the clear fail, which stops a repair already
                    }
                    before = after;
                }
            }
            throw new InvalidOperationException("No table was found that hides rows from a clear.");
        }

        /// <summary>
        /// One index page stands as the checkpoint before left it, in a table that a clear row by row cannot empty (it fails on the
        /// damaged index). The repair makes the table anew instead, its indexes too, so no old index page is reached: it ends synced,
        /// and the table takes every row back and finds each.
        /// </summary>
        [Theory]
        [InlineData(DbContext.RSRV_DNR, false)]
        [InlineData(DbContext.RSRV_DNR, true)]
        [InlineData(DbContext.RSRV_TOKENIZED_WITHDRAWALS, false)]
        [InlineData(DbContext.RSRV_TOKENIZED_WITHDRAWALS, true)]
        public async Task ARepairOverATableWhoseFileLostAnIndexWrite_MakesItAnew_AndTheTableTakesEveryRow(string name, bool restore)
        {
            for (long h = 0; h <= 45; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(45);
            if (restore)
            {
                await StateSnapshotService.UpdateCycleAsync(45, Globals.LastBlock.Hash);
                Assert.NotNull(StateSnapshotService.PickVerifiedSlotForRestore(45));
            }
            Globals.LastBlock = AddBlock(46);
            using var copy = new MemoryStream();
            copy.Write(TableARowByRowClearCannotEmpty(name));
            using var damaged = new LiteDB.LiteDatabase(copy);
            var previous = (DbContext.DB_DNR, DbContext.DB_TokenizedWithdrawals);
            if (name == DbContext.RSRV_TOKENIZED_WITHDRAWALS) DbContext.DB_TokenizedWithdrawals = damaged;
            else DbContext.DB_DNR = damaged;
            try
            {
                Assert.True(restore ? await SnapshotRestoreUtility.TryRestoreAsync(46) : await BlockRollbackUtility.ResetTreis());
                Assert.True(StateTreiStatusService.IsSynced());
                Assert.True(TakesEveryRow(damaged.GetCollection(name)), "the repaired table refuses or hides a row");
            }
            finally { (DbContext.DB_DNR, DbContext.DB_TokenizedWithdrawals) = previous; }
        }

        /// <summary>
        /// A repair's clear makes each table anew with the indexes it had: names, keys and uniqueness, in every store. (A table with no
        /// index but its id is made again by its first row.)
        /// </summary>
        [Fact]
        public void ARepairMakesEachClearedTableAnew_WithTheIndexesItHad()
        {
            DbContext.DB_DNR.GetCollection(DbContext.RSRV_DNR).Insert(Row(1));
            static List<string> Indexes() => DbContext.Stores().SelectMany(store => store.Db.GetCollection("$indexes").FindAll()
                    .Where(index => index["name"].AsString != "_id")
                    .Select(index => $"{store.Name}|{index["collection"].AsString}|{index["name"].AsString}|{index["expression"].AsString}|{index["unique"].AsBoolean}"))
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            var before = Indexes();
            Assert.Contains(before, index => index.Contains("|" + VerifiedXCore.Privacy.PrivacyDbContext.PRIV_NULLIFIERS + "|", StringComparison.Ordinal));
            BlockRollbackUtility.WipeChainDerivedState();
            var after = Indexes();
            Assert.Empty(before.Except(after));
            Assert.Empty(after.Except(before));
            Assert.Empty(DbContext.DB_DNR.GetCollection(DbContext.RSRV_DNR).FindAll());
        }

        /// <summary>
        /// A table dropped and then stopped before its indexes were all made again (an index that cannot be made, or a stop) keeps their
        /// definitions in its store: the repair fails and says which, and the next repair makes every index, the unique ones too.
        /// </summary>
        [Fact]
        public void AnIndexNotMadeAgain_FailsTheRepair_AndTheNextRepairMakesEveryIndex()
        {
            static List<string> Indexes() => DbContext.DB_Privacy.GetCollection("$indexes").Find(DbQuery.EQ("collection", VerifiedXCore.Privacy.PrivacyDbContext.PRIV_NULLIFIERS))
                .Where(index => index["name"].AsString != "_id").Select(index => $"{index["name"].AsString}|{index["expression"].AsString}|{index["unique"].AsBoolean}")
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            var before = Indexes();
            Assert.Contains(before, index => index.EndsWith("|True", StringComparison.Ordinal));
            var thrown = 0;
            TableRenewal.MakingIndexForTests = (table, _) =>
            {
                if (table == VerifiedXCore.Privacy.PrivacyDbContext.PRIV_NULLIFIERS && thrown++ == 0) throw new InvalidOperationException("The index could not be made.");
            };
            try
            {
                var error = Assert.Throws<IOException>(() => BlockRollbackUtility.WipeChainDerivedState());
                Assert.Contains(VerifiedXCore.Privacy.PrivacyDbContext.PRIV_NULLIFIERS, error.Message);
                Assert.NotEqual(before, Indexes()); // dropped, and not all made again
                BlockRollbackUtility.WipeChainDerivedState();
                Assert.Equal(before, Indexes());
                Assert.Empty(DbContext.DB_Privacy.GetCollection(TableRenewal.PendingIndexes).FindAll());
            }
            finally { TableRenewal.MakingIndexForTests = null; }
        }

        /// <summary>
        /// The contract store's tables are cleared as the store lists them. One dropped, and the repair stopped before it was made again,
        /// is no longer listed: the next repair still makes it, from the definitions kept in its store, with every index.
        /// </summary>
        [Fact]
        public void ATableDroppedAndNotMadeAgain_IsMadeByTheNextRepair_WithEveryIndex()
        {
            var db = DbContext.DB_SmartContractStateTrei;
            static List<string> Indexes(LiteDB.LiteDatabase db) => db.GetCollection("$indexes").FindAll().Where(index => index["name"].AsString != "_id")
                .Select(index => $"{index["collection"].AsString}|{index["name"].AsString}|{index["expression"].AsString}|{index["unique"].AsBoolean}")
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            var table = DbContext.RSRV_SCSTATE_TREI;
            var before = Indexes(db);
            Assert.Contains(before, index => index.StartsWith(table + "|", StringComparison.Ordinal));
            TableRenewal.MakingIndexForTests = (name, _) =>
            {
                if (name == table) throw new InvalidOperationException("The node stopped."); // dropped, nothing made again
            };
            try { Assert.Throws<IOException>(() => BlockRollbackUtility.WipeChainDerivedState()); }
            finally { TableRenewal.MakingIndexForTests = null; }
            Assert.DoesNotContain(table, db.GetCollectionNames());

            BlockRollbackUtility.WipeChainDerivedState();
            Assert.Equal(before, Indexes(db));
            Assert.Contains(table, db.GetCollectionNames());
            Assert.DoesNotContain(TableRenewal.PendingIndexes, db.GetCollectionNames());
        }

        /// <summary>A table that cannot be made anew stops the repair, and says which.</summary>
        [Fact]
        public void ATableThatCannotBeMadeAnew_StopsTheRepair_AndIsNamed()
        {
            DbContext.DB_DNR = WatchedStore.InPlaceOf(DbContext.DB_DNR, DbContext.RSRV_DB_DNR, (method, table) =>
            {
                if (method == "DropCollection" && table == DbContext.RSRV_DNR) throw new IOException("The table could not be dropped.");
            });
            var error = Assert.Throws<IOException>(() => BlockRollbackUtility.WipeChainDerivedState());
            Assert.Equal($"Could not clear chain state in {DbContext.RSRV_DNR}.", error.Message);
        }

        /// <summary>
        /// The wallet's vault records are emptied one at a time, not made anew. A cleared table whose index pages hold more than the first
        /// and last entry of each index stops the repair, and the message says which store's file to remove.
        /// </summary>
        [Fact]
        public void AnIndexEntryLeftInAClearedTable_StopsTheRepair_AndNamesTheFileToRemove()
        {
            var records = DbContext.RSRV_VBTC_V2_CONTRACTS;
            DbContext.DB_vBTC.GetCollection(records).Insert(new LiteDB.BsonDocument { ["_id"] = 1, ["SmartContractUID"] = "a:1" });
            BlockRollbackUtility.WipeChainDerivedState(); // honest: emptied, and its index pages hold their first and last entries only
            var indexes = DbContext.DB_vBTC.GetCollection("$indexes").Count(DbQuery.EQ("collection", records));
            var entries = DbContext.DB_vBTC.GetCollection("$dump").FindAll()
                .Where(page => page["pageType"].AsString == "Index" && page["collection"].AsString == records).Sum(page => page["itemsCount"].AsInt32);
            Assert.True(indexes > 0);
            Assert.Equal(2 * indexes, entries);

            var output = new StringWriter();
            var priorOut = Console.Out;
            DbContext.DB_vBTC = WatchedStore.InPlaceOf(DbContext.DB_vBTC, DbContext.RSRV_DB_VBTC, (_, _) => { },
                onQuery: (name, query) =>
                {
                    if (name == PageQuery(1)) // one page that reads as the table's index page with an entry more
                        query.Select = LiteDB.BsonExpression.Create("{pageID:$.pageID,pageType:'Index',collection:'" + records + "',itemsCount:" + (2 * indexes + 1) + "}");
                });
            try
            {
                Console.SetOut(output);
                var error = Assert.Throws<IOException>(() => BlockRollbackUtility.WipeChainDerivedState());
                Assert.Contains(records, error.Message);
            }
            finally { Console.SetOut(priorOut); }
            Assert.Contains("remove the file ", output.ToString());
            Assert.Equal(DbContext.RSRV_DB_PRIVACY, DbContext.FileNameOf(DbContext.DB_Privacy)); // the file on disk, for a store the node opened
        }

        private const int RowsInTheTable = 1000;

        private static LiteDB.BsonDocument Row(int id) => new() { ["_id"] = id, ["Name"] = $"name-{id}", ["Height"] = id };

        /// <summary>Whether an empty table takes back every row of the table it was made from, and finds each.</summary>
        private static bool TakesEveryRow(LiteDB.ILiteCollection<LiteDB.BsonDocument> rows)
        {
            try
            {
                for (var id = 1; id <= RowsInTheTable; id++) rows.Insert(Row(id));
                return rows.Count() == RowsInTheTable && Enumerable.Range(1, RowsInTheTable).All(id => rows.FindById(id) != null);
            }
            catch (Exception) { return false; }
        }

        // As TableThatHidesRowsFromAClear: a lost page write after which a clear row by row fails, and the table made anew takes every row.
        private static byte[] TableARowByRowClearCannotEmpty(string name)
        {
            const int size = 8192, indexPage = 3;
            for (var attempt = 0; attempt < 50; attempt++)
            {
                using var image = new MemoryStream();
                using var db = new LiteDB.LiteDatabase(image);
                var order = Enumerable.Range(1, RowsInTheTable).OrderBy(_ => Random.Shared.Next()).ToList();
                var before = Array.Empty<byte>();
                for (var first = 0; first < RowsInTheTable; first += 100)
                {
                    db.GetCollection(name).Insert(order.Skip(first).Take(100).Select(Row));
                    db.Checkpoint();
                    var after = image.ToArray();
                    for (var at = size; at < before.Length; at += size)
                    {
                        if (before[at + 4] != indexPage || before.AsSpan(at, size).SequenceEqual(after.AsSpan(at, size))) continue;
                        var stale = (byte[])after.Clone();
                        Array.Copy(before, at, stale, at, size);
                        LiteDB.LiteDatabase Open() { var trial = new MemoryStream(); trial.Write(stale); return new LiteDB.LiteDatabase(trial); }
                        try
                        {
                            using (var rowByRow = Open())
                            {
                                try { rowByRow.GetCollection(name).DeleteAll(); continue; } // emptied: not this damage
                                catch (Exception) { }
                            }
                            using var anew = Open();
                            anew.DropCollection(name);
                            if (TakesEveryRow(anew.GetCollection(name))) return stale;
                        }
                        catch (Exception) { }
                    }
                    before = after;
                }
            }
            throw new InvalidOperationException("No table was found that a clear row by row cannot empty.");
        }

        [Fact]
        public void ARepairReadsThePagesOncePerFileAndLeavesOtherTablesAlone()
        {
            var db = DbContext.DB_BtcAttest;
            var tables = new[] { VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Headers,
                CheckpointAccumulator.ElementsCollection, CheckpointAccumulator.RemovedCollection };
            foreach (var name in tables)
                db.GetCollection(name).Insert(new LiteDB.BsonDocument { ["_id"] = 1 });
            db.GetCollection("local").Insert(new LiteDB.BsonDocument { ["_id"] = 1 });
            var reads = new List<string>();
            int last = -1;
            DbContext.DB_BtcAttest = WatchedStore.InPlaceOf(db, DbContext.RSRV_DB_BTC_ATTEST, (method, name) =>
            {
                if (method != "Query" || name?.StartsWith("$dump", StringComparison.Ordinal) != true) return;
                if (reads.Count == 0) last = DbContext.DB_BtcAttest.GetCollection("$database").FindAll().Single()["lastPageID"].AsInt32;
                reads.Add(name);
            });
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(last > 0);
            Assert.Equal(Enumerable.Range(0, last + 1).Select(PageQuery), reads);
            foreach (var name in tables) Assert.Empty(DbContext.DB_BtcAttest.GetCollection(name).FindAll());
            Assert.Single(DbContext.DB_BtcAttest.GetCollection("local").FindAll());
        }

        private static string PageQuery(int id) => "$dump({pageID:" + id + "})";

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(5)]
        public void ADataPageAtTheLastIdStopsTheRepairEvenIfTheIndexesAreEmpty(int last)
        {
            var db = DbContext.DB_VBTCWithdrawalRequests;
            var table = DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS;
            db.GetCollection(table).Insert(Enumerable.Range(1, 8)
                .Select(n => new LiteDB.BsonDocument { ["_id"] = n, ["payload"] = new byte[5000] }));
            var seen = new List<string>();
            DbContext.DB_VBTCWithdrawalRequests = WatchedStore.InPlaceOf(db, DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS,
                (method, name) => { if (method == "Query" && name?.StartsWith("$dump", StringComparison.Ordinal) == true) seen.Add(name); },
                onQuery: (name, query) =>
                {
                    if (name == "$database") query.Select = LiteDB.BsonExpression.Create("{lastPageID:" + last + "}");
                    if (name == PageQuery(last))
                        query.Select = LiteDB.BsonExpression.Create("{pageID:$.pageID,pageType:'Data',collection:'" + table + "'}");
                });
            var error = Assert.Throws<IOException>(() => BlockRollbackUtility.WipeChainDerivedState());
            Assert.Equal(Enumerable.Range(0, last + 1).Select(PageQuery), seen);
            Assert.Equal($"Could not clear chain state in {table}.", error.Message);
            Assert.False(BlockRollbackUtility.WithdrawalStoreWiped);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AMissingOrWrongPageStopsTheRepair(bool wrongId)
        {
            DbContext.DB_VBTCWithdrawalRequests = WatchedStore.InPlaceOf(DbContext.DB_VBTCWithdrawalRequests,
                DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS, (_, _) => { },
                onQuery: (name, query) =>
                {
                    if (name != PageQuery(0)) return;
                    if (wrongId) query.Select = LiteDB.BsonExpression.Create("{pageID:1,pageType:'Empty'}");
                    else query.Where.Add(LiteDB.BsonExpression.Create("$.pageID < 0"));
                });
            var error = Assert.Throws<IOException>(() => BlockRollbackUtility.WipeChainDerivedState());
            Assert.Contains("Data pages for", error.Message);
            Assert.False(BlockRollbackUtility.WithdrawalStoreWiped);
        }

        [Fact]
        public void TheWalletCanReuseAndAddPagesWhileTheClearedTablesAreChecked()
        {
            var db = DbContext.DB_vBTC;
            var cleared = DbContext.RSRV_VBTC_V2_CANCELLATIONS;
            db.GetCollection(cleared).Insert(new LiteDB.BsonDocument { ["_id"] = 1 });
            var reads = new List<string>();
            int last = -1;
            DbContext.DB_vBTC = WatchedStore.InPlaceOf(db, DbContext.RSRV_DB_VBTC, (method, name) =>
            {
                if (method != "Query" || name?.StartsWith("$dump", StringComparison.Ordinal) != true) return;
                reads.Add(name);
                if (name != PageQuery(1)) return;
                last = DbContext.DB_vBTC.GetCollection("$database").FindAll().Single()["lastPageID"].AsInt32;
                // The file boundary is known. A separate writer now takes the space left by the clear and grows the file.
                var writer = Task.Run(() => DbContext.DB_vBTC.GetCollection("local").Insert(
                    Enumerable.Range(1, 32).Select(n => new LiteDB.BsonDocument { ["_id"] = n, ["value"] = new byte[5000] })));
                Assert.True(writer.Wait(TimeSpan.FromSeconds(15)));
                Assert.Equal(32, writer.Result);
            });
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(last >= 1);
            Assert.Equal(Enumerable.Range(0, last + 1).Select(PageQuery), reads);
            Assert.True(DbContext.DB_vBTC.GetCollection("$database").FindAll().Single()["lastPageID"].AsInt32 > last);
            Assert.Equal(32, DbContext.DB_vBTC.GetCollection("local").Count());
            Assert.Empty(DbContext.DB_vBTC.GetCollection(cleared).FindAll());
        }

        [Fact]
        public void AFailedPageReadStopsTheRepairAndKeepsTheWithdrawalStoreMarkedForRebuild()
        {
            DbContext.DB_VBTCWithdrawalRequests = WatchedStore.InPlaceOf(DbContext.DB_VBTCWithdrawalRequests,
                DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS, (method, name) =>
                {
                    if (method == "Query" && name == PageQuery(0)) throw new IOException("Cannot read data pages.");
                });
            var error = Assert.Throws<IOException>(() => BlockRollbackUtility.WipeChainDerivedState());
            Assert.Contains(DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS, error.Message);
            Assert.False(BlockRollbackUtility.WithdrawalStoreWiped);
        }

        [Fact]
        public void AnEmptyTableIsCheckedAtBothEndsOfEachIndex()
        {
            const string table = VerifiedXCore.Privacy.PrivacyDbContext.PRIV_POOL_STATE;
            var pool = DbContext.DB_Privacy.GetCollection(table);
            pool.EnsureIndex("Height");
            pool.EnsureIndex("ByName", LiteDB.BsonExpression.Create("LOWER($.Name)"));
            pool.Insert(new LiteDB.BsonDocument { ["_id"] = "first", ["Height"] = 1, ["Name"] = "Alice" });
            var reads = new List<(string Key, int Order)>();
            bool cleared = false;
            DbContext.DB_Privacy = WatchedStore.InPlaceOf(DbContext.DB_Privacy, DbContext.RSRV_DB_PRIVACY,
                (method, name) => { if (method is "DeleteMany" or "DropCollection" && name == table) cleared = true; },
                onQuery: (name, query) =>
                {
                    if (cleared && name == table && query.OrderBy != null)
                        reads.Add((query.OrderBy.Source, query.Order));
                });
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(cleared);
            Assert.Empty(DbContext.DB_Privacy.GetCollection(table).FindAll());
            foreach (var key in new[] { "$._id", "$.Height", "LOWER($.Name)" })
            {
                Assert.Contains((key, LiteDB.Query.Ascending), reads);
                Assert.Contains((key, LiteDB.Query.Descending), reads);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATableStillContainingARowAfterClearStopsTheRepairBeforeReplay(bool restore)
        {
            for (long h = 0; h <= 45; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(45);
            if (restore) await StateSnapshotService.UpdateCycleAsync(45, Globals.LastBlock.Hash);
            Globals.LastBlock = AddBlock(46);
            const string name = VerifiedXCore.Privacy.PrivacyDbContext.PRIV_POOL_STATE;
            var pool = DbContext.DB_Privacy.GetCollection(name);
            pool.Insert(new LiteDB.BsonDocument { ["_id"] = "left", ["Height"] = 46 });
            pool.EnsureIndex("Height");
            var clears = 0;
            DbContext.DB_Privacy = WatchedStore.InPlaceOf(DbContext.DB_Privacy, DbContext.RSRV_DB_PRIVACY, (method, table) =>
            {
                if (method is "DeleteMany" or "DropCollection" && table == name) clears++;
            }, keepRowsOnClear: name);
            int replayed = 0;
            StateData.ApplyStepForTests = _ => replayed++;
            try
            {
                var ok = restore ? await SnapshotRestoreUtility.TryRestoreAsync(46) : await BlockRollbackUtility.ResetTreis();
                Assert.Equal(1, clears);
                Assert.False(ok);
                Assert.Equal(0, replayed);
                Assert.NotNull(DbContext.DB_Privacy.GetCollection(name).FindById("left"));
                Assert.False(StateTreiStatusService.IsSynced());
                Assert.Contains(name, StateTreiStatusService.GetStatus()!.LastFailureReason);
            }
            finally { StateData.ApplyStepForTests = null; }
        }

        [Theory]
        [InlineData(false, true, false)]
        [InlineData(false, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        [InlineData(true, true, true)]
        public async Task AFailedClear_StopsBeforeReplay_AndCanBeRetried(bool restore, bool contracts, bool attestations)
        {
            for (long h = 0; h <= 45; h++) Globals.LastBlock = AddBlock(h);
            StateTreiStatusService.SetSynced(45);
            if (restore)
            {
                await StateSnapshotService.UpdateCycleAsync(45, Globals.LastBlock.Hash);
                Assert.NotNull(StateSnapshotService.PickVerifiedSlotForRestore(45));
            }
            Globals.LastBlock = AddBlock(46);
            // The last table group must still be cleared after either earlier failure.
            var pool = DbContext.DB_Privacy.GetCollection(VerifiedXCore.Privacy.PrivacyDbContext.PRIV_POOL_STATE);
            pool.Insert(new LiteDB.BsonDocument { ["_id"] = "before" });
            var prior = (DbContext.DB_SmartContractStateTrei, DbContext.DB_BtcAttest);
            var closed = new LiteDB.LiteDatabase(Path.Combine(_tempRoot, "closed.db"));
            closed.Dispose();
            Task<bool> Run() => restore ? SnapshotRestoreUtility.TryRestoreAsync(46) : BlockRollbackUtility.ResetTreis();
            var replayed = 0;
            StateData.ApplyStepForTests = _ => replayed++;
            try
            {
                if (contracts) DbContext.DB_SmartContractStateTrei = closed;
                if (attestations) DbContext.DB_BtcAttest = closed;
                Assert.False(await Run());
            }
            finally
            {
                StateData.ApplyStepForTests = null;
                (DbContext.DB_SmartContractStateTrei, DbContext.DB_BtcAttest) = prior;
            }
            Assert.Equal(0, replayed);

            Assert.Null(pool.FindById("before"));
            var failed = StateTreiStatusService.GetStatus()!;
            Assert.False(failed.IsSynced);
            Assert.True(restore ? failed.RestoreDestroyed : failed.RebuildInProgress);
            if (contracts) Assert.Contains("SmartContractStateTrei", failed.LastFailureReason);
            if (attestations) Assert.Contains("BtcAttest", failed.LastFailureReason);

            // Reopen the stores and have startup recover the stop from the saved status.
            DbContext.CloseDB();
            SnapshotRestoreUtility.ClearStateDestroyed();
            StartupService.StartupDatabase();
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.False(StateTreiStatusService.IsSynced());
            Assert.True(await Run());
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.Equal(46, Globals.LastBlock.Height);
        }

        [Fact]
        public async Task FailedReplay_LeavesTheTipOnTheStoredChain_AndStopsValidation()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();

            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48));

            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.Equal(BlockchainData.GetLastBlock()!.Height, Globals.LastBlock.Height);
            Assert.Equal(48, Globals.LastBlock.Height);   // blocks 49 and 50 were deleted; the in-memory tip is not left on them
            Assert.False(StateTreiStatusService.IsSynced());

            // The old branch's next block is not accepted over the gap, on the wiped state.
            var next = new Block { Height = 51, Hash = "hash-51", PrevHash = "hash-50", Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() };
            Assert.False(await BlockValidatorService.ValidateBlock(next, true));
            var onStoredTip = new Block { Height = 49, Hash = "hash-49b", PrevHash = "hash-48", Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() };
            Assert.False(await BlockValidatorService.ValidateBlock(onStoredTip, true));
        }

        /// <summary>
        /// A store that is full for a moment while a block is replayed delays the restore, which then succeeds. One that stays full fails
        /// it, as any fault of this node's storage does.
        /// </summary>
        [Theory]
        [InlineData(500, true)]
        [InlineData(4_000, false)]
        public async Task AStoreFullWhileABlockIsReplayed_FailsTheRestore_OnlyWhenItStaysFull(int fullMs, bool good)
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Globals.ValidatorBondHeight = _priorBondHeight;
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > 45);
            for (long h = 46; h <= 48; h++) AddBlock(h);
            var patience = StoreRoom.PatienceMs;
            StoreRoom.PatienceMs = good ? 20_000 : 200;
            var full = 0;
            StateData.ApplyStepForTests = height =>
            {
                if (height != 47) return;
                full++;
                var store = new FullStoreTests.Full(DbContext.DB_WorldStateTrei);
                _ = Task.Run(async () => { await Task.Delay(fullMs); store.Dispose(); });
            };
            try
            {
                Assert.Equal(good, await SnapshotRestoreUtility.TryRestoreAsync(48));
                Assert.Equal(1, full);
                Assert.Equal(good, StateTreiStatusService.IsSynced());
                Assert.Equal(!good, SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            }
            finally
            {
                StateData.ApplyStepForTests = null;
                StoreRoom.PatienceMs = patience;
                if (!good) await Task.Delay(fullMs); // (the store closes with no query open)
            }
        }

        /// <summary>What a restore, a rebuild of the state and one of the withdrawal store read beside the blocks' own apply is waited for too.</summary>
        [Theory]
        [InlineData("restored")]
        [InlineData("rebuilt")]
        [InlineData("withdrawals rebuilt")]
        public async Task WhatReplaysBlocks_WaitsForAStoreThatIsFullForAMoment(string done)
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Globals.ValidatorBondHeight = _priorBondHeight;
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > 45);
            for (long h = 46; h <= 48; h++) AddBlock(h);
            Globals.LastBlock = BlockchainData.GetLastBlock()!;
            var patience = StoreRoom.PatienceMs;
            StoreRoom.PatienceMs = 20_000;
            var ended = Task.CompletedTask;
            void FullForAMoment(LiteDB.LiteDatabase db)
            {
                var store = new FullStoreTests.Full(db);
                ended = Task.Run(async () => { await Task.Delay(400); store.Dispose(); });
            }
            try
            {
                if (done == "restored")
                {
                    StateData.ApplyStepForTests = height => { if (height == 46) FullForAMoment(DbContext.DB_Reserve); }; // asked for what falls due, after the apply
                    Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(48));
                }
                else if (done == "rebuilt")
                {
                    StateData.ApplyStepForTests = height => { if (height == 48) FullForAMoment(DbContext.DB_Wallet); }; // asked for the accounts, after the last block
                    Assert.True(await BlockRollbackUtility.ResetTreis());
                }
                else
                {
                    FullForAMoment(DbContext.DB); // the blocks
                    Assert.True((await VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("test")) is { Success: true, Errors: 0 });
                }
                Assert.True(StateTreiStatusService.IsSynced());
            }
            finally
            {
                StateData.ApplyStepForTests = null;
                StoreRoom.PatienceMs = patience;
                await ended;
            }
        }

        /// <summary>
        /// A restore brings the withdrawal store back as the slot held it: it does not clear a rebuild left unfinished
        /// (blocks stay held until a rebuild finishes).
        /// </summary>
        [Fact]
        public async Task SuccessfulRestore_LeavesAnUnfinishedWithdrawalStoreRebuildUnfinished()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Globals.ValidatorBondHeight = _priorBondHeight;
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > 45);
            for (long h = 46; h <= 48; h++) AddBlock(h);
            VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.SetUnfinishedForTests(true);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(48));
            Assert.True(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsUnfinished);
            VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.SetUnfinishedForTests(false);
        }

        /// <summary>
        /// A store a block's apply lost a write to needs the state rebuilt with it. A restore that wipes both, copies them
        /// back from one slot and replays every block above it lifts that; one whose replay fails does not.
        /// </summary>
        [Fact]
        public async Task SuccessfulRestore_RebuildsAStoreThatNeededTheStateRebuilt_AFailedOneDoesNot()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.MarkNeedsStateRebuild("test");
            try
            {
                Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48));
                Assert.True(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsUnfinished);

                Globals.ValidatorBondHeight = _priorBondHeight;
                BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > 45);
                for (long h = 46; h <= 48; h++) AddBlock(h);
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(48));
                Assert.False(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsUnfinished);
                Assert.False(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.HoldsBlocks());
            }
            finally { VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.ClearNeedsStateRebuildForTests(); }
        }

        /// <summary>
        /// D37: a caster's fork self-heal rolled the tip back on its own flag while a desync reconcile, a readiness recovery
        /// or a fork-correction reorg on the same node held the recovery interlock; two writers that each read the tip
        /// before either removed it reversed its payment twice in state (the sender refunded twice). The self-heal now
        /// takes the same interlock: while another recovery holds it, it stands down and rolls nothing back.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task CasterForkSelfHeal_WhileAnotherRecoveryHoldsTheInterlock_RollsNothingBack()
        {
            const string sender = "xSelfHealSender00000000000000000001";
            const string recipient = "xSelfHealRecipient000000000000000001";
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender, Balance = 100M, Nonce = 1 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = recipient, Balance = 10M });
            AddBlock(4);
            var tip = new Block
            {
                Height = 5, Hash = "hash-5", PrevHash = "hash-4", StateRoot = "root-5", Timestamp = TimeUtil.GetTime(),
                Transactions = new List<Transaction>
                {
                    new Transaction { Hash = "pay-1", FromAddress = sender, ToAddress = recipient, Amount = 10M, Fee = 0.0001M, TransactionType = TransactionType.TX, Height = 5 },
                },
            };
            BlockchainData.GetBlocks().InsertSafe(tip);
            Globals.LastBlock = tip;

            ForkRecoveryUtility.SetRecoveryInProgressForTests(true);   // a RecoverAsync / ReorgToBranch is mid-rollback
            try
            {
                var selfHeal = typeof(VerifiedXCore.Nodes.BlockcasterNode).GetMethod("ForkRecoveryAsync",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                await (Task)selfHeal.Invoke(null, new object[] { 5L })!;
                Assert.True(ForkRecoveryUtility.IsRecoveryInProgress);   // the holder's interlock is left as it was
            }
            finally { ForkRecoveryUtility.SetRecoveryInProgressForTests(false); }

            Assert.Equal(100M, StateData.GetSpecificAccountStateTrei(sender)!.Balance);     // no refund from a second writer
            Assert.Equal(10M, StateData.GetSpecificAccountStateTrei(recipient)!.Balance);
            Assert.NotNull(BlockchainData.GetBlockByHeight(5));                             // the tip is left to the holder
            Assert.Equal(5, Globals.LastBlock.Height);
        }

        /// <summary>
        /// While the withdrawal store is unfinished (blocks are held, so the node falls behind on purpose), fork recovery
        /// waits: rolling back or restoring then would stop the rebuild that makes the store whole. Afterwards it runs.
        /// </summary>
        [Fact]
        public async Task ForkRecovery_WaitsWhileTheWithdrawalStoreIsUnfinished()
        {
            for (long h = 1; h <= 5; h++) AddBlock(h);
            Globals.LastBlock = BlockchainData.GetBlocks().FindOne(x => x.Height == 5);
            VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.SetUnfinishedForTests(true);
            try
            {
                Assert.False(await ForkRecoveryUtility.RecoverAsync(5, "test"));
                Assert.False(await ForkRecoveryUtility.ReorgToBranchAsync(5, "other-5", "127.0.0.1", "test"));
                Assert.False(await ForkRecoveryUtility.DeepReorgAsync(5, "other-5", "127.0.0.1", "test"));
                Assert.Equal(5, Globals.LastBlock.Height);
                Assert.NotNull(BlockchainData.GetBlocks().FindOne(x => x.Height == 5));   // nothing rolled back
                Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
            }
            finally { VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.SetUnfinishedForTests(false); }
        }

        [Fact]
        public async Task ARestoreThatStopsAfterRemovingBlocks_HasAlreadyDroppedTheirDeletionRecords()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            var tombstones = StateTombstone.GetTombstones()!;
            tombstones.Insert(new StateTombstone { SourceColl = StateTombstone.COLL_SCSTATE, Key = "kept", Height = 47 });
            tombstones.Insert(new StateTombstone { SourceColl = StateTombstone.COLL_SCSTATE, Key = "removed-branch", Height = 49 });

            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48)); // ends early, after blocks 49 and 50 are gone

            Assert.Equal(new[] { "kept" }, tombstones.FindAll().Select(x => x.Key).ToArray());
        }

        [Fact]
        public async Task SuccessfulRestore_DoesNotStopValidation_AndClearsAnEarlierFailure()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48));
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);

            // Under the settings the slot was taken with, and with the missing block back, the restore succeeds and lifts the stop.
            Globals.ValidatorBondHeight = _priorBondHeight;
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > 45); // re-added in height order, as a chain is stored
            for (long h = 46; h <= 48; h++) AddBlock(h);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(48));
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.Equal(48, Globals.LastBlock.Height);
            Assert.True(StateTreiStatusService.IsSynced());
        }

        [Fact]
        public async Task TheStop_KeepsTheNodeOutOfProduction_AndOutlivesARestart()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48));
            Assert.False(Globals.ProducerReady);

            // A restart forgets the in-memory flag; the recorded status brings it back.
            SnapshotRestoreUtility.ClearStateDestroyed();
            SnapshotRestoreUtility.RecallStateDestroyed();
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);

            // A later failure reason (an improper shutdown flagged at startup) does not drop it.
            SnapshotRestoreUtility.ClearStateDestroyed();
            StateTreiStatusService.SetFailed("Improper shutdown.");
            SnapshotRestoreUtility.RecallStateDestroyed();
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);

            // A state that is merely unverified (synced once, then flagged) is not stopped.
            SnapshotRestoreUtility.ClearStateDestroyed();
            StateTreiStatusService.SetSynced(48);
            StateTreiStatusService.SetFailed("Improper shutdown.");
            SnapshotRestoreUtility.RecallStateDestroyed();
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        [Fact]
        public void ACrashMidRestore_StillStopsTheNodeAfterTheRestart()
        {
            // The restore marked the state before its wipe, then the process died before it finished.
            StateTreiStatusService.SetFailed("Snapshot restore in progress (slot 1 -> 48).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            StateTreiStatusService.SetFailed("Improper shutdown.");

            SnapshotRestoreUtility.RecallStateDestroyed();

            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        [Fact]
        public async Task AReplayRangeWithAMissingBlock_IsNotARestoredState()
        {
            await ChainWithSlotAt45_ThatFailsToReplay();
            Globals.ValidatorBondHeight = _priorBondHeight; // every block present replays; block 46 is still missing

            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(48));

            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.False(StateTreiStatusService.IsSynced());
        }

        [Fact]
        public async Task ARebuildOverAGappedBlockStore_DoesNotLiftTheStop()
        {
            for (long h = 0; h <= 5; h++) if (h != 3) AddBlock(h);
            StateTreiStatusService.SetFailed("Snapshot restore failed after wiping the state (restore to 5).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            SnapshotRestoreUtility.RecallStateDestroyed();

            Assert.False(await BlockRollbackUtility.ResetTreis());
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.False(StateTreiStatusService.IsSynced());

            // A store missing its first heights (from genesis) does not lift it either.
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height < 3);
            for (long h = 3; h <= 5; h++) if (BlockchainData.GetBlocks().FindOne(x => x.Height == h) == null) AddBlock(h);
            Assert.False(await BlockRollbackUtility.ResetTreis());
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);

            // With every block from genesis, the rebuild succeeds and lifts the stop.
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height >= 0);
            for (long h = 0; h <= 5; h++) AddBlock(h);
            Assert.True(await BlockRollbackUtility.ResetTreis());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.True(StateTreiStatusService.IsSynced());
        }

        /// <summary>
        /// A record that cannot be read may hold a restore's stop: a rebuild over it has to find a block of every height, as one over that stop
        /// has. A failure the chain itself causes strands no node after it either.
        /// </summary>
        [Theory]
        [InlineData("every block", true)]
        [InlineData("a block is missing", false)]
        [InlineData("a transaction fails on every node", false)]
        public async Task ARebuildOverARecordThatCannotBeRead_NeedsABlockOfEveryHeight(string store, bool rebuilt)
        {
            var missing = store == "a block is missing";
            for (long h = 0; h <= 5; h++)
            {
                if (missing && h == 3) continue;
                if (h != 4) { AddBlock(h); continue; }
                BlockchainData.GetBlocks().InsertSafe(new Block
                {
                    Height = 4, Hash = "hash-4", PrevHash = "hash-3", StateRoot = "root-4", Timestamp = TimeUtil.GetTime(),
                    Transactions = new List<Transaction> { new Transaction { Hash = "tx-4", FromAddress = "xA", ToAddress = "xB", Amount = 0M, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime() } },
                });
            }
            StateTreiStatusService.SetFailed("Snapshot restore failed after wiping the state (restore to 5).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            ProbationWhileRunningTests.DamageTheRecord();
            ProbationWhileRunningTests.StartAgain();
            if (store.StartsWith("a transaction"))
                StateData.ApplyStepForTests = h => { if (h == 4) throw new ArgumentException("unreadable field"); }; // what the data causes, on every node
            try { Assert.Equal(rebuilt, await BlockRollbackUtility.ResetTreis()); }
            finally { StateData.ApplyStepForTests = null; }

            Assert.Equal(rebuilt, StateTreiStatusService.IsSynced());
            var status = StateTreiStatusService.GetStatus()!;
            Assert.Equal((missing, missing), (status.RestoreDestroyed == true, status.RebuildInProgress == true));
            SnapshotRestoreUtility.RecallStateDestroyed(); // the next start
            Assert.Equal(missing, SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        /// <summary>A rebuild of a destroyed state that replays every block, with failures the chain itself causes alone, lets the node go on at once.</summary>
        [Fact]
        public async Task ARebuildOfADestroyedState_WithFailuresTheChainCauses_LiftsTheStopAtOnce()
        {
            for (long h = 0; h <= 5; h++) AddBlock(h);
            StateTreiStatusService.SetFailed("Snapshot restore failed after wiping the state (restore to 5).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            SnapshotRestoreUtility.RecallStateDestroyed();
            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            StateData.ApplyStepForTests = h => { if (h == 4) throw new ArgumentException("unreadable field"); };
            try { Assert.False(await BlockRollbackUtility.ResetTreis()); }
            finally { StateData.ApplyStepForTests = null; }

            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            var status = StateTreiStatusService.GetStatus()!;
            Assert.Equal((false, false, false), (status.IsSynced, status.RestoreDestroyed == true, status.RebuildInProgress == true));
        }

        [Fact]
        public async Task ARebuildWhereATransactionHitsAStorageFault_DoesNotLiftTheStop()
        {
            for (long h = 0; h <= 5; h++)
            {
                if (h != 3) { AddBlock(h); continue; }
                BlockchainData.GetBlocks().InsertSafe(new Block
                {
                    Height = 3, Hash = "hash-3", PrevHash = "hash-2", StateRoot = "root-3", Timestamp = TimeUtil.GetTime(),
                    Transactions = new List<Transaction> { new Transaction { Hash = "tx-3", FromAddress = "xA", ToAddress = "xB", Amount = 0M, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime() } },
                });
            }
            StateTreiStatusService.SetFailed("Snapshot restore failed after wiping the state (restore to 5).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            SnapshotRestoreUtility.RecallStateDestroyed();

            var hits = 0;
            StateData.TxApplyForTests = tx => { if (tx.Hash == "tx-3") { hits++; throw new System.IO.IOException("disk read failed"); } };
            try
            {
                Assert.Single(BlockchainData.GetBlocks().FindOne(x => x.Height == 3).Transactions);
                var rebuilt = await BlockRollbackUtility.ResetTreis();
                Assert.Equal(1, hits);
                Assert.False(rebuilt); // the transaction's state is missing: not the network's
                Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            }
            finally { StateData.TxApplyForTests = null; }

            // The same chain without the fault rebuilds and lifts the stop.
            Assert.True(await BlockRollbackUtility.ResetTreis());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        [Fact]
        public void TheStop_IsRecalledWhenTheDatabaseOpens_BeforeAnyBlockCanArrive()
        {
            StateTreiStatusService.SetFailed("Snapshot restore failed after wiping the state (restore to 48).");
            StateTreiStatusService.SetRestoreDestroyed(true);
            DbContext.CloseDB();
            SnapshotRestoreUtility.ClearStateDestroyed(); // a fresh process

            StartupService.StartupDatabase();

            Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
        }

        [Fact]
        public async Task NoUsableSlot_IsNotADestroyedState()
        {
            for (long h = 1; h <= 3; h++) Globals.LastBlock = AddBlock(h);

            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(2)); // nothing wiped, nothing deleted

            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.Equal(3, Globals.LastBlock.Height);
        }
    }
}
