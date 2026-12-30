using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A commit is in a store's log once the engine took it. The move of the log into the data file after it can fail (a full or
    /// failing disk): that takes nothing back, so the write is not reported failed, and says what it did. A block whose writes met
    /// such a move is taken, and its state is not marked for repair.
    /// </summary>
    [Collection("DbContextSequential")]
    public class StoreLogMoveFailureTests : MembershipChainTestBase
    {
        private readonly V _receiver = NewKey();
        private readonly List<Stream> _streams = new();

        public override void Dispose()
        {
            StoreRoom.TransactionEndedForTests = null;
            base.Dispose();
            _streams.ForEach(s => s.Dispose());
        }

        /// <summary>A store's file (its data file or its log) whose next writes fail, as a full disk fails them, once armed.</summary>
        private sealed class DataFile : FileStream
        {
            private int _fail;
            public int Failed;
            public DataFile(string path) : base(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite) { }
            public void FailNext(int writes) => Volatile.Write(ref _fail, writes);
            public override void Write(byte[] buffer, int offset, int count)
            {
                if (Volatile.Read(ref _fail) > 0 && Interlocked.Decrement(ref _fail) >= 0)
                {
                    Interlocked.Increment(ref Failed);
                    throw new IOException("There is not enough space on the disk.");
                }
                base.Write(buffer, offset, count);
            }
        }

        /// <summary>A store opened as the node opens it (in a <see cref="StoreRoom"/>) on a data file that fails when armed, its log moved after each commit.</summary>
        private (LiteDatabase Db, DataFile Data) Open(string path, BsonMapper? mapper = null) => OpenWithLog(path, mapper) is var (db, data, _) ? (db, data) : default;

        private (LiteDatabase Db, DataFile Data, DataFile Log) OpenWithLog(string path, BsonMapper? mapper = null)
        {
            var data = new DataFile(path);
            var log = new DataFile(Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "-log" + Path.GetExtension(path)));
            _streams.Add(data);
            _streams.Add(log);
            var db = new LiteDatabase(new StoreRoom(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log })), mapper);
            db.Pragma("CHECKPOINT", 1);
            return (db, data, log);
        }

        private DataFile Reopen(string file)
        {
            var path = GetPathUtility.GetDatabasePath() + file;
            var open = file == DbContext.RSRV_DB_NAME ? DbContext.DB : DbContext.DB_AccountStateTrei;
            var mapper = open.Mapper;
            using (DbBackgroundWork.BeginClose()) open.Dispose();
            var (db, data) = Open(path, mapper);
            if (file == DbContext.RSRV_DB_NAME) DbContext.DB = db;
            else DbContext.DB_AccountStateTrei = db;
            return data;
        }

        private VfxTx Transfer()
        {
            var sender = Casters[0];
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = _receiver.Address, Amount = 1.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.TX, Data = "[\"memo\"]",
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        private decimal Received() => StateData.GetAccountStateTrei().FindOne(x => x.Key == _receiver.Address)?.Balance ?? 0M;

        /// <summary>The block's own insert (the block store), or its state's writes (the account store), meets a move that fails.</summary>
        [Theory]
        [InlineData(DbContext.RSRV_DB_NAME)]
        [InlineData(DbContext.RSRV_DB_ASTATE_TREI)]
        public async Task ABlockWhoseWriteMeetsAMoveOfTheLogThatFails_IsTaken_AndTheStateIsNotMarked(string file)
        {
            await Start();
            var data = Reopen(file);
            var block = NextBlock(null, null, Transfer());
            data.FailNext(1);

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.Equal(1, data.Failed);
            Assert.Equal(block.Height, Tip);
            Assert.Equal(block.Height, StateData.StateAppliedThrough);
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(1M, Received());
            Assert.Equal(block.Hash, BlockchainData.GetBlockByHeight(block.Height)?.Hash);

            // The next block too, with the data file taking writes again.
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            Assert.Equal(block.Height + 1, Tip);
            Assert.False(StateTreiStatusService.NeedsRepair());
        }

        [Fact]
        public async Task ABlockWithoutAFailingMove_IsTakenAsBefore()
        {
            await Start();
            var data = Reopen(DbContext.RSRV_DB_ASTATE_TREI);
            var block = NextBlock(null, null, Transfer());
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.Equal(0, data.Failed);
            Assert.Equal(block.Height, Tip);
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(1M, Received());
        }

        /// <summary>
        /// Each kind of write, outside a transaction and in one, meets a move that fails: it returns what it did, and what it wrote is
        /// there, also after the store is opened again. A write that fails itself still throws, with nothing of it written.
        /// </summary>
        [Fact]
        public void EachWriteThatMeetsAMoveThatFails_SaysWhatItDid_AndKeepsIt()
        {
            var path = Path.Combine(GetPathUtility.GetDatabasePath(), $"moves_{Guid.NewGuid():N}.db");
            var (db, data) = Open(path);
            var rows = db.GetCollection("rows");
            var room = Assert.IsType<StoreRoom>(StoreRoom.EngineAtExit(db));
            BsonDocument Row(int id, string text = "") => new() { ["_id"] = id, ["text"] = text + new string('a', 20_000) };
            rows.Insert(Enumerable.Range(1, 3).Select(i => Row(i)));
            var failed = 0;
            void Fails(Action write)
            {
                data.FailNext(1);
                write();
                Assert.Equal(++failed, data.Failed);
            }

            Fails(() => Assert.Equal(2, rows.Insert(new[] { Row(4), Row(5) })));
            Fails(() => Assert.True(rows.Update(Row(1, "changed"))));
            Fails(() => Assert.True(rows.Upsert(Row(6))));
            Fails(() => Assert.False(rows.Upsert(Row(2, "changed"))));
            Fails(() => Assert.True(rows.Delete(3)));
            Fails(() => Assert.Equal(1, rows.UpdateMany("{ _id: $._id, text: 'many' }", "_id = 4")));
            Fails(() => Assert.Equal(1, rows.DeleteMany("_id = 5")));
            Fails(() =>
            {
                Assert.True(db.BeginTrans());
                rows.Insert(Row(7));
                Assert.True(db.Commit());
            });
            Assert.False(room.HasUncommittedWrite);
            Assert.False(rows.Update(Row(99)));

            Assert.Throws<LiteException>(() => rows.Insert(Row(1)));                          // fails itself
            var expected = new[] { (1, "changed"), (2, "changed"), (4, "many"), (6, ""), (7, "") };
            (int, string)[] Rows(LiteDatabase of) => of.GetCollection("rows").FindAll().OrderBy(d => d["_id"].AsInt32)
                .Select(d => (d["_id"].AsInt32, d["text"].AsString.TrimEnd('a'))).ToArray();
            Assert.Equal(expected, Rows(db));

            db.Dispose();
            using var reopened = new LiteDatabase(path);
            Assert.Equal(expected, Rows(reopened));
        }

        /// <summary>
        /// A commit whose pages the log writer could not write is not stored, though the move after it is what reports it: the write
        /// throws, as before, and is not there once the store is opened again.
        /// </summary>
        [Fact]
        public void AWriteWhoseLogWriteFails_StillThrows()
        {
            var path = Path.Combine(GetPathUtility.GetDatabasePath(), $"logfails_{Guid.NewGuid():N}.db");
            var (db, _, log) = OpenWithLog(path);
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["text"] = new string('a', 20_000) });
            log.FailNext(1);
            Assert.ThrowsAny<IOException>(() => rows.Insert(new BsonDocument { ["_id"] = 2, ["text"] = new string('a', 20_000) }));
            Assert.Equal(1, log.Failed);
            try { db.Dispose(); } catch (IOException) { } // the writer's failure is reported again at the close
            using var reopened = new LiteDatabase(path);
            Assert.Equal(new[] { 1 }, reopened.GetCollection("rows").FindAll().Select(d => d["_id"].AsInt32).ToArray());
        }

        /// <summary>A block whose state write was not written to the log is applied incompletely, as before.</summary>
        [Fact]
        public async Task ABlockWhoseStateWriteTheLogDoesNotTake_IsNotCountedApplied()
        {
            await Start();
            var path = GetPathUtility.GetDatabasePath() + DbContext.RSRV_DB_ASTATE_TREI;
            var open = DbContext.DB_AccountStateTrei;
            var mapper = open.Mapper;
            using (DbBackgroundWork.BeginClose()) open.Dispose();
            var (db, _, log) = OpenWithLog(path, mapper);
            DbContext.DB_AccountStateTrei = db;
            var block = NextBlock(null, null, Transfer());
            log.FailNext(1);
            try
            {
                await BlockValidatorService.ValidateBlock(Relayed(block), false);
                Assert.Equal(1, log.Failed);
                Assert.True(StateData.StateAppliedThrough < block.Height);
            }
            finally
            {
                // The writer's failure stays with that engine: the test's own close gets a store that works.
                using (DbBackgroundWork.BeginClose()) try { db.Dispose(); } catch (IOException) { }
                DbContext.DB_AccountStateTrei = new LiteDatabase(new StoreRoom(DbContext.OpenEngine(path)), mapper);
            }
        }

        /// <summary>
        /// A rollback that throws once it has ended the transaction (its write to the log failed, say) leaves no write of the thread
        /// counted as uncommitted: an exit would wait for that one to its limit.
        /// </summary>
        [Fact]
        public void ARollbackThatThrowsAfterItEnded_LeavesNoLaterWriteCountedAsUncommitted()
        {
            var (db, _) = Open(Path.Combine(GetPathUtility.GetDatabasePath(), $"rollback_{Guid.NewGuid():N}.db"));
            var rows = db.GetCollection("rows");
            var room = Assert.IsType<StoreRoom>(StoreRoom.EngineAtExit(db));
            rows.Insert(new BsonDocument { ["_id"] = 1 });

            Assert.True(db.BeginTrans());
            Assert.Equal(1, rows.Count());
            StoreRoom.TransactionEndedForTests = () => throw new IOException("the log could not be written");
            Assert.Throws<IOException>(() => db.Rollback());
            StoreRoom.TransactionEndedForTests = null;

            rows.Insert(new BsonDocument { ["_id"] = 2 });
            Assert.False(room.HasUncommittedWrite);
            Assert.Equal(2, rows.Count());

            // A transaction that writes is counted until it ends, as before.
            Assert.True(db.BeginTrans());
            rows.Insert(new BsonDocument { ["_id"] = 3 });
            Assert.True(room.HasUncommittedWrite);
            Assert.True(db.Commit());
            Assert.False(room.HasUncommittedWrite);
            db.Dispose();
        }
    }
}
