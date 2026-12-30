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
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public async Task TheSweepCeilingNeedsOnlyOneLockThatCanStillPay()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var vault = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var first = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
            ReplaceTheKey(vault);
            SeedCoins(vault, first, 1, _ => 10_000_000, tag: "lock");

            var (db, counts) = CountedStore.InPlaceOf(DbContext.DB_VBTCWithdrawalRequests, DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS);
            DbContext.DB_VBTCWithdrawalRequests = db;
            var locks = VBTCBridgeLockState.GetCollection();
            long Fees(int reads)
            {
                counts.Clear();
                var fees = BtcWithdrawals.ReadSweepFeesAhead(vault, BtcAttestStore.Db, Tip + 1);
                Assert.Equal(reads, counts.Read(VBTCBridgeLockState.CollectionName));
                return fees;
            }

            var lower = Fees(0);
            Assert.True(lower > 0);
            locks.InsertBulk(Enumerable.Range(0, 5_000).Select(i => new VBTCBridgeLockState
            {
                LockId = i.ToString("D5"), SmartContractUID = vault, Amount = 1, UnlockedAmount = 1
            }));
            Assert.Equal(lower, Fees(0));
            var last = locks.FindById("04999");
            last.UnlockedAmount = 0.99999999m;
            last.IsUnlocked = true;
            Assert.True(locks.Update(last));
            Assert.Equal(lower, Fees(0));
            last.IsUnlocked = false;
            last.IsBlacklisted = true;
            Assert.True(locks.Update(last));
            Assert.Equal(lower, Fees(0));
            last.IsBlacklisted = false;
            Assert.True(locks.Update(last));
            var higher = Fees(1);
            Assert.True(higher > lower);
            Assert.True(db.BeginTrans());
            try
            {
                last.UnlockedAmount = 1;
                Assert.True(locks.Update(last));
                Assert.Equal(lower, Fees(0));
            }
            finally { Assert.True(db.Rollback()); }
            Assert.Equal(higher, Fees(1));

            var other = locks.FindById("00000");
            other.UnlockedAmount = 0;
            Assert.True(locks.Update(other));
            Assert.Equal(higher, Fees(1));

            // Take and restore the slot with the node's own store, without the query counter.
            DbContext.CloseDB();
            DbContext.Initialize();
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip);
            var slot = StateSnapshotService.GetSlots().Single(x => x.Height == Tip);
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.Empty(VBTCBridgeLockState.OpenLocksOf(vault));
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Assert.Equal(higher, BtcWithdrawals.ReadSweepFeesAhead(vault, BtcAttestStore.Db, Tip + 1));
            Assert.Equal(2, VBTCBridgeLockState.OpenLocksOf(vault).Count(l => l.RemainingAmount > 0));
        }
    }
}
