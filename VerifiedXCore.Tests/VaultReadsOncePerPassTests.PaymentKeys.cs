using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        private const string KeyLinks = BtcAttestStore.PaymentKeyScripts;
        private static string OutputKey(int n) => "5120" + n.ToString("x64");

        [Theory]
        [InlineData(16, 1)]
        [InlineData(64, 1)]
        [InlineData(16, 40)]
        [InlineData(64, 40)]
        public async Task KeyLinks_AClaimAndADropDoNotRewriteTheOutputs(int outputs, int vaults)
        {
            await Start();
            using var counts = CountedAttestStore.Install();
            using var write = StateWriteContext.WritingAt(Tip);
            var scripts = Enumerable.Range(1, outputs).Select(n => (OutputKey(n), 1_000L)).ToArray();
            for (int n = 0; n < vaults; n++)
                BtcAttestStore.SavePayment(BookingPayment($"vault{n}", 1, 12, Tip, scripts));
            Assert.Equal(outputs, counts.KeyLinksWritten);
            var db = BtcAttestStore.Db;
            var links = db.GetCollection(KeyLinks);
            Assert.Equal(outputs, links.Count());
            var prefix = OutputKey(1) + "|";
            var plan = links.Query().Where(DbQuery.Between("_id", prefix, prefix + "g")).GetPlan();
            Assert.Equal("_id", plan["index"]["name"].AsString);
            Assert.StartsWith("INDEX RANGE", plan["index"]["mode"].AsString);
            Assert.DoesNotContain(db.GetCollection("$indexes").FindAll(), index =>
                index["collection"].AsString == BtcAttestStore.Payments && index["expression"].AsString.Contains("Outputs"));
            var payment = BtcAttestStore.Payment(1.ToString("x64"), "vault0")!;
            counts.Reset();
            payment.ClaimedByRef = "claimed";
            BtcAttestStore.SavePayment(payment);
            payment.Dropped = true;
            BtcAttestStore.SavePayment(payment);
            Assert.Equal(2, counts.Documents(BtcAttestStore.Payments));
            Assert.Equal(0, counts.Queries(KeyLinks));
            Assert.Equal(0, counts.KeyLinksWritten);
            Assert.Equal(outputs, links.Count());
        }

        [Fact]
        public async Task KeyLinks_AStandaloneWriteRollsBackThePaymentIfTheLinkCannotBeWritten()
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            var key = OutputKey(3);
            var payment = BookingPayment("single", 1, 1, Tip, (key, 1_000));
            bool fail = true;
            DbContext.DB_BtcAttest = WatchedStore.InPlaceOf(DbContext.DB_BtcAttest, DbContext.RSRV_DB_BTC_ATTEST, (method, name) =>
            {
                if (fail && name == KeyLinks && method == "Insert") throw new IOException("Link write failed.");
            });
            var before = BtcAttestStore.PaymentSizesForTests();
            Assert.Throws<IOException>(() => BtcAttestStore.SavePayment(payment));
            Assert.Null(BtcAttestStore.Payment(payment.Txid, "single"));
            Assert.Empty(BtcAttestStore.PaymentsPayingKeyScript("single", key));
            Assert.Equal(before, BtcAttestStore.PaymentSizesForTests());
            fail = false;
            BtcAttestStore.SavePayment(payment);
            Assert.Equal(payment.Id, Assert.Single(BtcAttestStore.PaymentsPayingKeyScript("single", key)).Id);
            var sizes = BtcAttestStore.PaymentSizesForTests();
            Assert.Equal(sizes.Counted, sizes.Kept);
        }

        [Fact]
        public async Task KeyLinks_OnlyThisVaultsPaymentsAcrossRestartRollbackAndRestore()
        {
            await Start();
            var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
            var key = OutputKey(12);
            void Add(string vault, int i)
            {
                var p = BookingPayment(vault, i, 100 - i, Tip, (key, 1_000), (key.ToUpperInvariant(), 2_000), (BookingAddress(i), 4_000));
                p.Dropped = i % 7 == 0;
                if (i % 5 == 0) p.ClaimedByRef = "paid";
                BtcAttestStore.SavePayment(p);
            }
            using (StateWriteContext.WritingAt(Tip))
            {
                for (int i = 1; i <= 70; i++) Add(i % 2 == 0 ? uid : "other", i);
                Add(uid, 1);
                BtcAttestStore.SavePayment(BookingPayment(uid, 71, 1, Tip, (OutputKey(3), 5_000)));
            }
            var counts = CountedAttestStore.Install();
            void Check(int links)
            {
                var expected = BtcAttestStore.PaymentsOf(uid)
                    .Where(p => p.Outputs.Any(o => string.Equals(o.ScriptHex, key, StringComparison.OrdinalIgnoreCase)))
                    .Select(p => p.Txid).OrderBy(t => t, StringComparer.Ordinal).ToArray();
                counts.Reset();
                var actual = BtcAttestStore.PaymentsPayingKeyScript(uid, key.ToUpperInvariant()).Select(p => p.Txid).ToArray();
                Assert.Equal(expected, actual);
                Assert.Equal(links, counts.Documents(KeyLinks));
                Assert.Equal(2, counts.KeyPaymentQueries);
                Assert.Equal(key + "|g", counts.LastKeyLinkEnd);
                Assert.Equal(1, counts.DistinctScripts);
                Assert.Equal(expected.Length, counts.Documents(BtcAttestStore.Payments));
                Assert.Equal(0, counts.OpenReaders);
                Assert.Equal(0, counts.OverlappingQueries);
            }
            Check(70);
            await StateSnapshotService.UpdateCycleAsync(Tip);
            var slot = StateSnapshotService.GetSlots().First(x => x.Height == Tip);
            Assert.True(BtcAttestStore.Db.BeginTrans());
            try
            {
                using (StateWriteContext.WritingAt(Tip + 1)) Add(uid, 72);
                Check(71);
            }
            finally { DbContext.Rollback("test", "undo a payment and its key link"); }
            Check(70);
            using (StateWriteContext.WritingAt(Tip + 1)) Add(uid, 73);
            Check(71);
            BtcAttestStore.Db.GetCollection(KeyLinks).DeleteAll();
            counts = CountedAttestStore.Install();
            Check(71);
            VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
            Assert.Equal(0, BtcAttestStore.Db.GetCollection(KeyLinks).Count());
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Check(70);
        }
    }
}
