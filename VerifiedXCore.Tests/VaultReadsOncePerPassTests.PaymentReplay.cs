using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PaymentReplay_BothWipesLeaveTheSameTablesAsAFreshBuild(bool replay)
        {
            await Start();
            var db = BtcAttestStore.Db;
            string[] Rows(string name) => db.GetCollection(name).FindAll()
                .Select(row => row.ToString()).OrderBy(text => text, StringComparer.Ordinal).ToArray();

            void AddRows(int n)
            {
                using var write = StateWriteContext.WritingAt(Tip);
                BtcAttestStore.SavePayment(BookingPayment("wipe", n, 10, Tip, (OutputKey(n), 1_000)));
                BtcAttestStore.SaveCoin(new VaultCoinRow
                {
                    SmartContractUID = "wipe", ScriptHex = OutputKey(n), Outpoint = $"{n:x64}:0",
                    ValueSats = 60_000, Status = VaultCoinStatus.Unspent
                }, null);
                Assert.True(Rows(BtcAttestStore.PaymentSizes).Length > 1);
                Assert.True(Rows(BtcAttestStore.HeldByKey).Length > 1);
            }

            void CompareWithRebuild()
            {
                var tables = new[] { BtcAttestStore.PaymentSizes, BtcAttestStore.PaymentHeights,
                    BtcAttestStore.PaymentKeyScripts, BtcAttestStore.HeldByKey };
                var before = tables.ToDictionary(name => name, Rows);
                BtcAttestStore.RebuildPaymentSizes(db);
                BtcAttestStore.RebuildHeldByKey(db);
                foreach (var name in tables) Assert.Equal(Rows(name), before[name]);
            }

            AddRows(1);
            if (replay) BlockRollbackUtility.WipeChainDerivedState();
            else BtcAttestStore.WipeAll(db);

            Assert.Single(Rows(BtcAttestStore.PaymentSizes));
            Assert.Single(Rows(BtcAttestStore.HeldByKey));
            Assert.Empty(Rows(BtcAttestStore.PaymentHeights));
            Assert.Empty(Rows(BtcAttestStore.PaymentKeyScripts));
            CompareWithRebuild();
            AddRows(2);
            CompareWithRebuild();
        }

        [Theory]
        [InlineData(null)]
        [InlineData(BtcAttestStore.PaymentSizes)]
        [InlineData(BtcAttestStore.PaymentHeights)]
        [InlineData(BtcAttestStore.PaymentKeyScripts)]
        [InlineData(BtcAttestStore.HeldByKey)]
        public async Task PaymentReplay_ClearsDerivedRowsBeforeSeedingTheMarker(string? stop)
        {
            await Start();
            const string vault = "replay";
            using (StateWriteContext.WritingAt(Tip))
                BtcAttestStore.SavePayment(BookingPayment(vault, 1, 10, Tip, (OutputKey(1), 1_000)));
            using (StateWriteContext.WritingAt(Tip))
                BtcAttestStore.SaveCoin(new VaultCoinRow { SmartContractUID = vault, ScriptHex = OutputKey(5),
                    Outpoint = $"{5:x64}:0", ValueSats = 60_000, Status = VaultCoinStatus.Unspent }, null);
            Assert.True(BtcAttestStore.Db.GetCollection(BtcAttestStore.HeldByKey).Count() > 1);
            var heldSeed = -1;
            var scans = 0;
            int last = -1;
            var seeded = -1;
            DbContext.DB_BtcAttest = WatchedStore.InPlaceOf(DbContext.DB_BtcAttest, DbContext.RSRV_DB_BTC_ATTEST, (method, name) =>
            {
                if (method == "Query" && name?.StartsWith("$dump", StringComparison.Ordinal) == true)
                {
                    if (scans == 0)
                        last = DbContext.DB_BtcAttest.GetCollection("$database").FindAll().Single()["lastPageID"].AsInt32;
                    Assert.Equal("$dump({pageID:" + scans + "})", name);
                    scans++;
                }
                if (method is "DeleteMany" or "DropCollection" && stop != null && stop == name) throw new IOException("Clear failed."); // a clear empties or makes anew
                if (name == BtcAttestStore.HeldByKey && method == "Insert") heldSeed = scans;
                if (name == BtcAttestStore.PaymentSizes && method == "Insert") seeded = scans;
            });
            if (stop != null)
            {
                var error = Assert.Throws<IOException>(BlockRollbackUtility.WipeChainDerivedState);
                Assert.Contains(stop, error.Message);
                Assert.Equal(-1, seeded);
                Assert.Equal(-1, heldSeed);
                return;
            }
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(last >= 1);
            Assert.Equal(last + 1, scans);
            Assert.Equal(scans, seeded);
            Assert.Equal(scans, heldSeed);
            Assert.Equal("built", Assert.Single(BtcAttestStore.Db.GetCollection(BtcAttestStore.HeldByKey).FindAll())["_id"].AsString);
            Assert.Equal((0L, 0L), BtcAttestStore.PaymentSizeSince(vault, 0));
            Assert.False(BtcAttestStore.HasPaymentsSeenSince(vault, 0));
            Assert.Empty(BtcAttestStore.Db.GetCollection(BtcAttestStore.PaymentKeyScripts).FindAll());
            using (StateWriteContext.WritingAt(Tip))
                BtcAttestStore.SavePayment(BookingPayment(vault, 2, 10, Tip, (OutputKey(2), 1_000)));
            Assert.True(BtcAttestStore.HasPaymentsSeenSince(vault, 0));
            Assert.Single(BtcAttestStore.PaymentsPayingKeyScript(vault, OutputKey(2)));
            Assert.Equal(1, BtcAttestStore.PaymentSizeSince(vault, 0).Payments);
            var sizes = BtcAttestStore.PaymentSizesForTests();
            Assert.Equal(sizes.Counted, sizes.Kept);
        }

        [Theory]
        [InlineData(BtcAttestStore.HeldByKey)]
        [InlineData(BtcAttestStore.PaymentSizes)]
        public async Task PaymentReplay_RestorePassesOnTheFailureAfterBothVersionNotes(string fail)
        {
            await Start();
            await StateSnapshotService.UpdateCycleAsync(Tip);
            var slot = StateSnapshotService.GetSlots().First(s => s.Height == Tip);
            BlockRollbackUtility.WipeChainDerivedState();
            bool payments = false, held = false;
            DbContext.DB_BtcAttest = WatchedStore.InPlaceOf(DbContext.DB_BtcAttest, DbContext.RSRV_DB_BTC_ATTEST, (method, name) =>
            {
                if (method != "Insert") return;
                if (name == BtcAttestStore.HeldByKey) held = true;
                if (name == BtcAttestStore.PaymentSizes) payments = true;
                if (name == fail) throw new IOException("Local rebuild failed.");
            });
            var before = (BtcAttestStore.ScriptsVersion, VBTCBridgeLockState.Changes);
            var error = Assert.Throws<IOException>(() => StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Assert.Equal("Local rebuild failed.", error.Message);
            Assert.True(held && payments);
            Assert.True(BtcAttestStore.ScriptsVersion > before.ScriptsVersion);
            Assert.True(VBTCBridgeLockState.Changes > before.Changes);
        }
    }
}
