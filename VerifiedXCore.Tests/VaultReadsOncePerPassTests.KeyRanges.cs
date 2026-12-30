using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task TheNewestKey_TakesComparableTimeBesideAFewAndFiftyThousandKeysOfOtherVaults()
        {
            await Start();
            const string uid = "a-target:1";
            var db = BtcAttestStore.Db;
            var keys = db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts);
            var script = "5120" + new string('a', 64);
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { SmartContractUID = uid, Generation = 2, ScriptHex = script });
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { SmartContractUID = uid, Generation = 1, ScriptHex = "5120" + new string('b', 64) });

            void Beside(int first, int count) => Assert.Equal(count, keys.InsertBulk(Enumerable.Range(first, count).Select(i =>
                new VaultDepositScriptRow { SmartContractUID = $"z-other-{i / 100}:1", Generation = i % 100, ScriptHex = $"5120{i:x64}" })));

            double MedianMicroseconds()
            {
                // Query the store directly every time. Counting returned documents alone misses index traversal.
                double Batch()
                {
                    const int reads = 12;
                    var start = Stopwatch.GetTimestamp();
                    for (var i = 0; i < reads; i++)
                    {
                        var end = BtcAttestStore.EndKey(uid, true, db);
                        Assert.Equal(script, end.Key!.ScriptHex);
                        Assert.True(end.Several);
                    }
                    return (Stopwatch.GetTimestamp() - start) * 1_000_000.0 / (Stopwatch.Frequency * reads);
                }
                Batch();
                return Enumerable.Range(0, 5).Select(_ => Batch()).OrderBy(t => t).ElementAt(2);
            }

            Beside(0, 8);
            var few = MedianMicroseconds();
            Beside(8, 50_000 - 8);
            var many = MedianMicroseconds();
            var comparison = $"Newest key beside 8 and 50,000 other keys: {few:F2} and {many:F2} us per read, ratio {many / few:F2}";
            Console.WriteLine(comparison);
            Assert.True(many < 8 * few, comparison);
        }

        [Fact]
        public async Task BothEnds_KeepTheStoreOrderForMissingAndMaximumGenerations_AfterIndexingExistingRows()
        {
            await Start();
            var db = BtcAttestStore.Db;
            var raw = db.GetCollection(BtcAttestStore.Scripts);
            var shortId = new string('a', 198) + ":1";
            var longId = shortId.Insert(10, "\u00ad");
            raw.DropIndex("NewestGeneration");
            raw.DropIndex("StrandedVault");
            raw.Insert(new LiteDB.BsonDocument { ["_id"] = "5120" + new string('1', 64), ["SmartContractUID"] = shortId });
            void Add(string uid, int generation, char digit, bool sibling, bool stranded) =>
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    SmartContractUID = uid, Generation = generation, ScriptHex = "5120" + new string(digit, 64),
                    SiblingOfScriptHex = sibling ? new string('0', 64) : null,
                    StrandedSinceVfxHeight = stranded ? 123 : 0,
                });
            Add(shortId, 0, '2', true, true);
            Add(shortId.ToUpperInvariant(), int.MaxValue, '9', false, false);
            Add(longId, int.MaxValue, 'e', true, true);
            Add(longId, int.MaxValue, 'b', false, true);
            Add(longId, int.MaxValue, 'c', false, true);
            Add(new string('z', 201), int.MaxValue, 'f', false, true);
            BtcAttestStore.EnsureIndexes(db);
            string Expression(string name) => db.GetCollection("$indexes")
                .FindOne(LiteDB.BsonExpression.Create("collection = @0 AND name = @1", BtcAttestStore.Scripts, name))["expression"].AsString;
            foreach (var name in new[] { "VaultGeneration", "NewestGeneration" })
            {
                var expression = Expression(name);
                var range = LiteDB.BsonExpression.Create(expression + " BETWEEN @0 AND @1", shortId + "|0000000000000000000", shortId + "|0000000002147483647");
                var plan = raw.Query().Where(range).OrderBy(LiteDB.BsonExpression.Create(expression)).GetPlan();
                Assert.Equal(name, plan["index"]["name"].AsString);
            }
            var stranded = LiteDB.BsonExpression.Create(Expression("StrandedVault") + " = @0", shortId);
            Assert.Equal("StrandedVault", raw.Query().Where(stranded).GetPlan()["index"]["name"].AsString);
            foreach (var uid in new[] { shortId, longId, shortId.ToUpperInvariant(), new string('z', 201) })
            {
                var rows = BtcAttestStore.ScriptRowsForVault(uid, db);
                Assert.NotEmpty(rows);
                var first = BtcAttestStore.EndKey(uid, false, db);
                Assert.Equal(rows[0].ScriptHex, first.Key!.ScriptHex);
                Assert.Equal(rows.Count > 1, first.Several);
                var (latest, several) = BtcAttestStore.EndKey(uid, true, db);
                Assert.Equal(rows[^1].ScriptHex, latest!.ScriptHex);
                Assert.Equal(rows.Count > 1, several);
                Assert.Equal(rows.Where(k => k.StrandedSinceVfxHeight > 0).Select(k => k.ScriptHex),
                    BtcAttestStore.StrandedKeys(uid, db).Select(k => k.ScriptHex));
            }
        }

        [Fact]
        public async Task AStrandedBalance_ReadsOnlyTheStrandedKeys_AndFollowsChangesOfStatus()
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            const string uid = "mixed-case:1";
            var db = BtcAttestStore.Db;
            var keys = Enumerable.Range(1, 100).Select(i => new VaultDepositScriptRow
            {
                SmartContractUID = uid, Generation = i, ScriptHex = $"5120{i:x64}",
            }).ToArray();
            db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).InsertBulk(keys);
            var counts = CountedAttestStore.Install();
            using var scope = VaultKeyCheckReads.Open();
            Assert.Equal(0, BtcVaultKeys.StrandedSats(uid));
            Assert.Equal(0, counts.Documents(BtcAttestStore.Scripts));
            Assert.Equal(0, counts.Queries(BtcAttestStore.Coins));

            void Mark(int index, long height)
            {
                var key = keys[index];
                key.StrandedSinceVfxHeight = height;
                BtcAttestStore.SaveScript(key);
            }
            var store = BtcAttestStore.Db;
            var coins = store.GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
            void Hold(int index, long amount, bool pinned) => BtcAttestStore.SaveCoin(new VaultCoinRow
            {
                SmartContractUID = uid, ScriptHex = keys[index].ScriptHex, ValueSats = amount, Outpoint = $"{index:x64}:0",
                FreeOf = pinned ? null : uid, Status = pinned ? VaultCoinStatus.Pinned : VaultCoinStatus.Unspent,
            }, null);
            Hold(4, 10_000, false);
            Hold(7, 20_000, true);
            Hold(8, 40_000, false);
            Mark(4, 1);
            Mark(7, 2);
            counts.Reset();
            Assert.Equal(30_000, BtcVaultKeys.StrandedSats(uid));
            Assert.Equal(2, counts.Documents(BtcAttestStore.Scripts));
            Assert.Equal(0, counts.Queries(BtcAttestStore.Coins));
            Assert.Equal(100, VaultKeyCheckReads.Rows(uid).Count);
            Assert.Equal(30_000, BtcVaultKeys.StrandedSats(uid, store));
            using (var separate = new LiteDB.LiteDatabase(new System.IO.MemoryStream()))
            {
                // The same coin on a store where its key can still sign.
                separate.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Insert(new VaultDepositScriptRow
                {
                    SmartContractUID = uid, ScriptHex = keys[4].ScriptHex, Generation = keys[4].Generation,
                });
                separate.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Insert(coins.FindById($"{4:x64}:0"));
                Assert.Equal(0, BtcVaultKeys.StrandedSats(uid, separate));
            }
            var pinned = coins.FindById($"{7:x64}:0");
            pinned.Status = VaultCoinStatus.Spent;
            BtcAttestStore.SaveCoin(pinned, BtcAttestStore.Coin(pinned.Outpoint));
            Assert.Equal(10_000, BtcVaultKeys.StrandedSats(uid));
            pinned.Status = VaultCoinStatus.Pinned;
            BtcAttestStore.SaveCoin(pinned, BtcAttestStore.Coin(pinned.Outpoint));
            Assert.Equal(30_000, BtcVaultKeys.StrandedSats(uid));
            Mark(7, 0);
            Assert.Equal(10_000, BtcVaultKeys.StrandedSats(uid));
            Mark(4, 0);
            Assert.Equal(0, BtcVaultKeys.StrandedSats(uid));
        }
    }
}
