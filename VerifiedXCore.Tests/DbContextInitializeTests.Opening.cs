using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class DbContextInitializeTests
    {
        private async Task<string[]> StartupErrors()
        {
            var log = Path.Combine(_tempRoot, Globals.IsTestNet ? "RBXTest" : "RBX",
                Globals.IsTestNet ? "DatabasesTestNet" : "Databases", "errorlog.txt");
            await LogFile.AppendAsync(log, Environment.NewLine, source: null);
            return File.ReadAllLines(log);
        }

        public class OpeningFault : DispatchProxy
        {
            internal ILiteEngine Store = null!;
            internal Exception? CheckpointError;
            internal Exception? IndexError;
            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                if (method!.Name == nameof(ILiteEngine.Checkpoint) && CheckpointError != null) throw CheckpointError;
                if (method.Name == nameof(ILiteEngine.EnsureIndex) && args![0] is "s1_astate" && IndexError != null) throw IndexError;
                return method.Invoke(Store, BindingFlags.DoNotWrapExceptions, null, args, null);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnUnreadableSnapshotTableDoesNotStopTheOtherStartupIndexes(bool header)
        {
            var path = Path.Combine(_tempRoot, DbContext.RSRV_DB_SNAPSHOT);
            var engine = DispatchProxy.Create<ILiteEngine, OpeningFault>();
            var fault = (OpeningFault)(object)engine;
            fault.Store = DbContext.OpenEngine(path, reportedHeadForTests: header ? 0 : 2);
            using var db = new LiteDatabase(engine);
            db.GetCollection("s1_astate").Insert(new BsonDocument { ["_id"] = 1, ["Key"] = "kept" });
            // Substitute the allocation error of an old free list that names the
            // header or a page containing rows. Leave the stored pages intact.
            fault.IndexError = header ? new InvalidDataException("header on free list") : new InvalidCastException("occupied page on free list");
            StateSnapshotService.EnsureDeletionIndexes(db);
            var warning = Assert.Single((await StartupErrors()).Where(line => line.Contains("s1_astate")));
            Assert.Contains("snapshot store holds copies only", warning);
            Assert.Contains(fault.IndexError.Message, warning);
            Assert.Equal("kept", db.GetCollection("s1_astate").FindById(1)["Key"].AsString);
            Assert.Equal("SmartContractUID", db.GetCollection("s1_scstate").Query().Where(DbQuery.EQ("$.SmartContractUID", "c")).GetPlan()["index"]["name"].AsString);
            Assert.Equal("Key", db.GetCollection("s2_astate").Query().Where(DbQuery.EQ("$.Key", "a")).GetPlan()["index"]["name"].AsString);
        }

        [Fact]
        public async Task AFailedOpeningCheckpointNamesTheStoreAndReturns()
        {
            var file = Path.Combine(_tempRoot, DbContext.RSRV_DB_VBTC);
            var engine = DispatchProxy.Create<ILiteEngine, OpeningFault>();
            var fault = (OpeningFault)(object)engine;
            fault.CheckpointError = new IOException("startup checkpoint unavailable");
            DbContext.CheckpointAtOpen(engine, file);
            var warning = Assert.Single((await StartupErrors()).Where(line => line.Contains(fault.CheckpointError.Message)));
            Assert.Contains(DbContext.RSRV_DB_VBTC, warning);
            Assert.DoesNotContain(_tempRoot, warning);
        }

        [Theory]
        [InlineData(DbContext.RSRV_DB_SNAPSHOT)]
        [InlineData(DbContext.RSRV_DB_VBTC)]
        public void AnOpeningCheckpointKeepsTheLastCompleteWriteBeforeTheFirstIndex(string file)
        {
            var path = Path.Combine(_tempRoot, file);
            var log = Path.Combine(_tempRoot, Path.GetFileNameWithoutExtension(file) + "-log.db");
            using (var data = new MemoryStream())
            using (var journal = new MemoryStream())
            using (var original = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = journal })))
            {
                original.CheckpointSize = 0;
                var rows = original.GetCollection("kept");
                rows.Insert(new BsonDocument { ["_id"] = 1 });
                original.Checkpoint();
                rows.Insert(new BsonDocument { ["_id"] = 2 });
                original.WaitForLog();
                var complete = journal.Length;
                rows.Insert(new BsonDocument { ["_id"] = 3, ["payload"] = new byte[64 * 1024] });
                original.WaitForLog();
                // Capture the store after just the first page of the next write reached disk.
                Assert.True(complete > 0 && complete + 8192 < journal.Length);
                File.WriteAllBytes(path, data.ToArray());
                File.WriteAllBytes(log, journal.ToArray()[..(int)(complete + 8192)]);
            }
            using (var db = new LiteDatabase(DbContext.OpenEngine(path)))
            {
                Assert.Equal(0L, new FileInfo(log).Length);
                if (file == DbContext.RSRV_DB_SNAPSHOT) StateSnapshotService.EnsureDeletionIndexes(db);
                else BridgeLockRecord.EnsureIndexes(db);
                db.GetCollection("kept").Insert(new BsonDocument { ["_id"] = 4 });
                db.Checkpoint();
            }
            using var reopened = new LiteDatabase(path);
            Assert.Equal(new[] { 1, 2, 4 }, reopened.GetCollection("kept").FindAll().Select(r => r["_id"].AsInt32).OrderBy(id => id));
        }
    }
}
