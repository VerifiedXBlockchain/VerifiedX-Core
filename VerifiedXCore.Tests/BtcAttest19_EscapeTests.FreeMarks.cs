using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public async Task FreeInputsReadInACallersTransaction_ArePrivateEvenForTheWriter()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var script = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            SeedCoins(uid, script, 3, i => 100_000 + i);
            using var reads = CountedAttestStore.Install(DbContext.OpenAttestation);
            var db = BtcAttestStore.Db;
            VaultFixedRows.ByKey Read() => BtcAttestStore.FreeValues(uid, script, true, db);

            Assert.True(db.BeginTrans());
            try
            {
                Assert.NotSame(Read(), Read());
                var coin = BtcAttestStore.FreeCoinsOf(uid)[0];
                coin.Status = VaultCoinStatus.Pinned;
                coin.PinnedToRef = "held";
                BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(coin.Outpoint), db);
                var written = Read();
                Assert.Equal(2, written.Count);
                Assert.NotSame(written, Read());
            }
            finally { Assert.True(db.Rollback()); }

            var original = Read();
            Assert.Equal(3, original.Count);
            Assert.True(db.BeginTrans());
            try { Assert.Same(original, Read()); }
            finally { Assert.True(db.Rollback()); }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ATradeBetweenTheMarksAndTheCoins_DoesNotReplaceAnOlderReadersFreeInputs(bool caller, bool early)
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var script = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            SeedTrade(uid, early ? null : script);
            var reads = BridgeStoreReads.OpenAttestation();
            var db = BtcAttestStore.Db;
            var limit = TimeSpan.FromSeconds(30);
            VaultFixedRows.ByKey Read() => BtcAttestStore.FreeValues(uid, script, true, db);

            // Keep a reader on the original versions of both collections, without warming the free set.
            Assert.True(db.BeginTrans());
            try
            {
                Assert.Single(db.GetCollection<BtcAttestStore.KeyCoinRow>(BtcAttestStore.KeyCoins).FindAll(), r => r.ScriptHex == script); // beside the vault's mark
                Assert.Equal(2, BtcAttestStore.FreeCoinsOf(uid).Count);
                var marks = 0;
                reads.BeforeQuery = read =>
                {
                    // Both marks use the same collection. Before the second lookup its view is already fixed.
                    if (read.Collection != BtcAttestStore.KeyCoins || ++marks != 2) return;
                    Task.Run(TradeFreeCoins).WaitAsync(limit).GetAwaiter().GetResult();
                };
                var during = Task.Run(() =>
                {
                    if (caller) Assert.True(db.BeginTrans());
                    try { return Read(); }
                    finally { if (caller) Assert.True(db.Rollback()); }
                }).WaitAsync(limit).GetAwaiter().GetResult();
                reads.BeforeQuery = null;
                Assert.Equal(new long[] { 200_000, 200_000 }, ValuesOf(during));
                Assert.Equal(new long[] { 300_000, 100_000 }, ValuesOf(Read()));
                if (!caller) Assert.True(marks >= 6);
            }
            finally
            {
                reads.BeforeQuery = null;
                Assert.True(db.Rollback());
            }
            Assert.Equal(new long[] { 200_000, 200_000 }, ValuesOf(Read()));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task FreeInputsSeenBeforeTheMarks_CannotBeSharedUnderANewerMark(bool early, bool write)
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var script = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            SeedTrade(uid, early ? null : script);
            var db = BtcAttestStore.Db;
            long[] Values() => ValuesOf(BtcAttestStore.FreeValues(uid, script, true, db));

            Assert.True(db.BeginTrans());
            try
            {
                // Pin the view of Coins first. KeyCoins opens only after the other thread has committed.
                Assert.Equal(2, BtcAttestStore.FreeCoinsOf(uid).Count);
                Task.Run(TradeFreeCoins).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                // A later write in this transaction cannot refresh the earlier view of Coins.
                if (write) db.GetCollection<LiteDB.BsonDocument>("another").Insert(new LiteDB.BsonDocument { ["N"] = 1 });
                Assert.Equal(new long[] { 300_000, 100_000 }, Values());
            }
            finally { Assert.True(db.Rollback()); }

            Assert.Equal(new long[] { 200_000, 200_000 }, Values());
        }

        private static long[] ValuesOf(VaultFixedRows.ByKey free) => Enumerable.Range(1, free.Count).Select(free.Value).ToArray();

        private static void SeedTrade(string uid, string? script)
        {
            var amounts = new long[] { 100_000, 300_000, 200_000, 200_000 };
            SeedCoins(uid, script, 4, i => amounts[i], (coin, i) =>
            {
                if (i < 2) return;
                coin.Status = VaultCoinStatus.Pinned;
                coin.PinnedToRef = "held";
                coin.FreeOf = null;
            });
        }

        private static void TradeFreeCoins()
        {
            var db = BtcAttestStore.Db;
            var changes = db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().ToList().Select(coin =>
            {
                var next = BtcAttestStore.Coin(coin.Outpoint)!;
                bool pin = coin.Status == VaultCoinStatus.Unspent;
                next.Status = pin ? VaultCoinStatus.Pinned : VaultCoinStatus.Unspent;
                next.PinnedToRef = pin ? "held" : null;
                return (next, coin);
            }).ToList();
            BtcAttestStore.SaveCoinHolders(changes, db);
        }
    }
}
