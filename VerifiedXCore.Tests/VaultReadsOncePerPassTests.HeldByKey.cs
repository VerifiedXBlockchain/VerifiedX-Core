using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task HeldAmountsAndLocks_RollBackTogetherWhenAValueCannotBeWritten()
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            const string uid = "one-coin";
            var key = OutputKey(1);
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                SmartContractUID = uid, ScriptHex = key, Generation = 1,
                RetiredAtVfxHeight = 5, StrandedSinceVfxHeight = 7
            });
            var coin = new VaultCoinRow { SmartContractUID = uid, ScriptHex = key, Outpoint = "stored:0",
                Status = VaultCoinStatus.Pinned, ValueSats = 1_600 };
            var writes = 0;
            DbContext.DB_BtcAttest = WatchedStore.InPlaceOf(DbContext.DB_BtcAttest, DbContext.RSRV_DB_BTC_ATTEST, (method, name) =>
            {
                if (name == BtcAttestStore.HeldByKey && method == "Upsert" && ++writes == 2)
                    throw new System.IO.IOException("Could not write the count by value.");
            });
            Assert.Throws<System.IO.IOException>(() => BtcAttestStore.SaveCoin(coin, null));
            Assert.Null(BtcAttestStore.Coin(coin.Outpoint));
            Assert.Equal(0, BtcVaultKeys.StrandedSats(uid));
            BtcAttestStore.SaveCoin(coin, null);
            var prior = (Globals.RetiredKeyHealthHeight, Globals.CoinBacksHeight, Globals.SweepAndStepAgreeHeight);
            try
            {
                (Globals.RetiredKeyHealthHeight, Globals.CoinBacksHeight, Globals.SweepAndStepAgreeHeight) = (10, 40, 20);
                using var scope = VaultFigureReads.Open();
                Assert.Null(BtcVaultKeys.StrandedLockRefusal(uid, 30));
                // Together the two coins pay for the first sweep. Neither alone does.
                BtcAttestStore.SaveCoin(new VaultCoinRow { SmartContractUID = uid, Outpoint = "early:0",
                    Status = VaultCoinStatus.Unspent, ValueSats = 1_600, BacksNothing = true }, null);
                Assert.Equal(3_200, BtcVaultKeys.StrandedSats(uid));
                Assert.NotNull(BtcVaultKeys.StrandedLockRefusal(uid, 30));
                Assert.Null(BtcVaultKeys.StrandedLockRefusal(uid, 40));
            }
            finally { (Globals.RetiredKeyHealthHeight, Globals.CoinBacksHeight, Globals.SweepAndStepAgreeHeight) = prior; }
        }

        [Fact]
        public async Task HeldAmountsAndLocks_FollowCoinsAndTheFirstKey_AfterEveryWriteAndRestore()
        {
            await Start();
            const string uid = "held-key-totals";
            var prior = (Globals.RetiredKeyHealthHeight, Globals.CoinBacksHeight, Globals.SweepAndStepAgreeHeight);
            try
            {
                (Globals.RetiredKeyHealthHeight, Globals.CoinBacksHeight, Globals.SweepAndStepAgreeHeight) = (10, 20, 30);
                using var write = StateWriteContext.WritingAt(Tip);
                void Key(int n, bool stranded) => BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    SmartContractUID = uid, ScriptHex = OutputKey(n), Generation = n, RetiredAtVfxHeight = 5,
                    StrandedSinceVfxHeight = stranded ? 7 + n : 0
                });
                void Put(int n, int key, long sats, VaultCoinStatus status, bool unbacked = false)
                {
                    var id = $"{n + 90000:x64}:0";
                    BtcAttestStore.SaveCoin(new VaultCoinRow
                    {
                        SmartContractUID = uid, Outpoint = id, ScriptHex = key == 0 ? null : OutputKey(key),
                        ValueSats = sats, Status = status, BacksNothing = unbacked,
                        PinnedToRef = status == VaultCoinStatus.Pinned ? "held" : null
                    }, BtcAttestStore.Coin(id));
                }
                void Check()
                {
                    using var scope = VaultFigureReads.Open();
                    // Use the original coin walk, including the key that an unlabelled coin resolves to now.
                    var db = BtcAttestStore.Db;
                    var keys = BtcAttestStore.ScriptRowsForVault(uid).Where(k => k.StrandedSinceVfxHeight > 0).ToList();
                    var held = db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll()
                        .Where(c => c.SmartContractUID == uid && c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned)
                        .DistinctBy(c => c.Outpoint).ToList();
                    var byKey = held.ToLookup(c => BtcAttestStore.ScriptRowOfCoin(c)?.ScriptHex);
                    Assert.Equal(keys.Sum(k => byKey[k.ScriptHex].Sum(c => c.ValueSats)), BtcVaultKeys.StrandedSats(uid));
                    Assert.Equal(held.Where(c => c.BacksNothing).Sum(c => c.ValueSats)
                        - keys.Sum(k => byKey[k.ScriptHex].Where(c => c.BacksNothing).Sum(c => c.ValueSats)), BtcVaultKeys.UnbackedSats(uid));
                    foreach (var height in new long[] { 9, 10, 20, 30 })
                    {
                        IEnumerable<long> Values(VaultDepositScriptRow key) => byKey[key.ScriptHex]
                            .Where(c => height < Globals.CoinBacksHeight || (!c.BacksNothing && BtcCanonicalWithdrawal.WorthItsInput(c.ValueSats, BtcWithdrawals.SweepFeeRate)))
                            .Select(c => c.ValueSats);
                        var first = height < Globals.RetiredKeyHealthHeight ? null
                            : height >= Globals.SweepAndStepAgreeHeight
                                ? keys.FirstOrDefault(k => BtcCanonicalWithdrawal.MovableSweeps(Values(k), BtcWithdrawals.SweepFeeRate).Any())
                                : keys.Sum(k => Values(k).Sum()) > 0 ? keys[0] : null;
                        var expected = first == null ? null : $"Vault {uid} holds Bitcoin under its retired key (generation {first.Generation}) that too few of the key's holders are left to sign out, since block {first.StrandedSinceVfxHeight}; it takes no bridge lock while it does.";
                        Assert.Equal(expected, BtcVaultKeys.StrandedLockRefusal(uid, height));
                    }
                }

                Put(1, 0, 2_085, VaultCoinStatus.Unspent);
                Put(2, 2, 30_000, VaultCoinStatus.Pinned, true);
                Check();
                Key(2, true);
                Check();
                Put(1, 0, 2_086, VaultCoinStatus.Pinned);
                Check();
                Key(1, false);
                Check();
                Key(1, true);
                Key(3, false);
                Put(3, 2, 2_086, VaultCoinStatus.Unspent);
                Check();
                for (int i = 10; i < 80; i++) Put(i, 1, 576, VaultCoinStatus.Pinned);
                Check();
                // Below the backing height both kinds of coin compete for the same first sweep.
                Globals.CoinBacksHeight = 40;
                Check();
                Globals.CoinBacksHeight = 20;
                var rng = new Random(1031);
                var values = new long[] { 575, 576, 2_085, 2_086, 50_000 };
                for (int n = 0; n < 90; n++)
                {
                    Put(rng.Next(1, 80), rng.Next(4), values[rng.Next(values.Length)], (VaultCoinStatus)rng.Next(5), rng.Next(2) == 0);
                    if (n % 7 == 0) Key(rng.Next(1, 4), rng.Next(2) == 0);
                    Check();
                }
                Key(1, true);
                Check();
                await StateSnapshotService.UpdateCycleAsync(Tip);
                var slot = StateSnapshotService.GetSlots().First(s => s.Height == Tip);
                Assert.True(BtcAttestStore.Db.BeginTrans());
                try { Put(1, 1, 11_111, VaultCoinStatus.Unspent); Check(); }
                finally { DbContext.Rollback("test", "undo the held coin"); }
                Check();
                BtcAttestStore.RebuildHeldByKey();
                Check();
                var derived = BtcAttestStore.Db.GetCollection(BtcAttestStore.HeldByKey);
                derived.DeleteAll();
                BtcAttestStore.EnsureHeldByKey(BtcAttestStore.Db);
                Check();
                derived.DeleteAll();
                using var counts = CountedAttestStore.Install();
                Check();
                VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
                Check();
                Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Check();
            }
            finally { (Globals.RetiredKeyHealthHeight, Globals.CoinBacksHeight, Globals.SweepAndStepAgreeHeight) = prior; }
        }
    }
}
