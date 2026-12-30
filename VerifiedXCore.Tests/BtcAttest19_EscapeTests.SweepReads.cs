using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault with replaced keys and many fixed withdrawals: what its owner may spend, and the sweeps it plans, are worked out
    /// from what its withdrawals' rows say of their coins (from CoinsInValueOrderHeight), and those rows are read once for a plan
    /// whatever number of keys it has. The same figure and the same sweeps as when every coin is read.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>
        /// An owner's withdrawal is checked against the fees kept back for the vault's sweeps. With forty withdrawals of fifty coins
        /// fixed on the key that is moving, and thousands of small free coins, the check reads a few coins; the fees are those
        /// worked out when every one was read.
        /// </summary>
        [Fact]
        public async Task TheSweepFeesKeptBackFromAnOwner_AreTheSame_WithoutReadingTheVaultsCoins()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight);
            try
            {
                await Start();
                (Globals.VaultPinBudgetHeight, Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight) = (0, 0, 0, 0);
                Globals.CoinsInValueOrderHeight = long.MaxValue;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                while (Tip % BtcAttestRules.TakeRetryBlocks is > 10 or < 1) await Apply(Tip + 1);
                var script = BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex;
                StoppedWithdrawals(vault.Uid, 40, sats: 700, pinnedAt: Tip, tag: "moving");
                var exit = BtcAttestStore.Withdrawal($"moving-7|{vault.Uid}")!;
                exit.IsBridgeExit = true;
                BtcAttestStore.SaveWithdrawal(exit);
                SeedCoins(vault.Uid, script, 2_000, _ => 330, tag: "dust");
                SeedCoins(vault.Uid, script, 70, i => 900 + 100 * i, tag: "worth");
                SeedCoins(vault.Uid, null, 3, _ => 5_000, tag: "scriptless");
                ReplaceTheKey(vault.Uid);
                StoppedWithdrawals(vault.Uid, 40, sats: 900, pinnedAt: Tip, tag: "current");
                SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, 2_000, _ => 2_000, tag: "staying");
                var stored = BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
                var old = stored.FindAll().Where(c => c.ValueSats < 50_000_000).ToList();
                foreach (var coin in old) coin.CreatedInHeight = 3_000;                                          // long buried: a check of the vault's recent deposits does not read them
                stored.Update(old);
                var counts = CountedAttestStore.Install();
                var fees = BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1);
                Assert.Equal(16_286_814, fees);                                                                          // as when it was worked out from every coin of the vault
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 40 * 50 + 40, 40 * 50 + 200);              // those on the key that moves, and one of each other withdrawal

                Globals.CoinsInValueOrderHeight = 0;
                do await Apply(Tip + 1);
                while (BtcAttestStore.WithdrawalsWithCoinsToNote(1).Count > 0);
                counts.Reset();
                Assert.Equal(fees, BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1));
                Assert.Equal(0, counts.Documents(BtcAttestStore.Coins));                                         // the block already read the free ones worth moving

                var request = Request(vault.Uid, 0.0002M, feeRate: 10);
                counts.Reset();
                await Verify(request, Tip + 1);
                Assert.Equal(0, FixedRowsRead(counts));                                                         // still held from the fee calculation
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 0, 1);

                KeptFixedRows.Forget();
                counts.Reset();
                await Verify(request, Tip + 1);
                Assert.InRange(counts.Documents(BtcAttestStore.Withdrawals), 80, 1_000);
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 0, 1);                                         // forgetting fixed rows leaves free coins alone
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight) = prior;
            }
        }

        /// <summary>
        /// An exit part can be left, by a Bitcoin reorganisation, with transactions on the coins of two keys. Its row then names no one
        /// key for them, and the fees kept back are those worked out from the coins themselves. With both on the coins of one key they
        /// are those of the newest one's coins alone.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheSweepFeesKeptBack_AreTheSame_ForAnExitPartOnTheCoinsOfTwoKeys(bool twoKeys)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight);
            try
            {
                await Start();
                (Globals.VaultPinBudgetHeight, Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight) = (0, 0, 0, 0);
                Globals.CoinsInValueOrderHeight = long.MaxValue;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                while (Tip % BtcAttestRules.TakeRetryBlocks is > 10 or < 1) await Apply(Tip + 1);
                StoppedWithdrawals(vault.Uid, 1, sats: 5_000, pinnedAt: Tip, tag: "part", coins: 5);
                var replaced = BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex;
                ReplaceTheKey(vault.Uid);
                var part = BtcAttestStore.Withdrawal($"part-0|{vault.Uid}")!;
                var again = new List<string>();
                SeedCoins(vault.Uid, twoKeys ? BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex : replaced, 5, _ => 6_000, (c, _) =>
                {
                    (c.Status, c.FreeOf, c.PinnedToRef) = (VaultCoinStatus.Pinned, null, part.Ref);
                    again.Add(c.Outpoint);
                }, "again");
                part.IsBridgeExit = true;
                part.Pins.Add(new VaultPin { Txid = new string('a', 64), Inputs = again, FeeRate = 2, FeeSats = 400, DestinationSats = 29_600, PinnedAtVfxHeight = Tip });
                BtcAttestStore.SaveWithdrawal(part);
                var fees = BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1);
                // Of the vault's free coin, with those the part's newest transaction spends unless they are on the key that stays.
                Assert.Equal(twoKeys ? BtcCanonicalWithdrawal.VSize(1) * BtcWithdrawals.SweepMaxFeeRate : BtcCanonicalWithdrawal.VSize(6) * BtcCanonicalWithdrawal.MaxFeeRate, fees);

                Globals.CoinsInValueOrderHeight = 0;
                await Apply(Tip + 1);
                part = BtcAttestStore.Withdrawal(part.Ref)!;
                Assert.Equal(new long[] { 5_000, 5_000, 5_000, 5_000, 5_000, 6_000, 6_000, 6_000, 6_000, 6_000 }, part.CoinSats);
                Assert.Equal(twoKeys ? null : replaced, part.CoinsKeyScriptHex);
                Assert.Equal(fees, BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1));
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight) = prior;
            }
        }

        /// <summary>
        /// A stuck exit part left with transactions on the coins of two keys: a sweep of the replaced key outbids it when its newest one
        /// is on that key's coins, and not for an earlier one, whatever the rows say of their coins.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task ASweepOutbidsAStuckExitPart_ByTheKeyItsNewestTransactionIsOn(bool newestOnTheReplacedKey, bool rule)
        {
            var prior = (Globals.CoinsInValueOrderHeight, Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight) = (rule ? 0 : long.MaxValue, 0, 0);
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                while (Tip % BtcAttestRules.TakeRetryBlocks is > 15 or < 6) await Apply(Tip + 1);
                var replaced = BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex;
                ReplaceTheKey(vault.Uid);
                var part = new VaultWithdrawalRow
                {
                    Ref = $"part|{vault.Uid}", RequestHash = "part", ExitBurnHash = "part", SmartContractUID = vault.Uid, AmountSats = 50_000, FeeRate = 200, RequestVfxHeight = 1,
                    State = VaultWithdrawalState.Pinned, DestinationScriptHex = ScriptOf(BtcDest).ToHex(), Requester = "", IsBridgeExit = true,
                };
                var scripts = new[] { BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, replaced };
                foreach (var script in newestOnTheReplacedKey ? scripts : scripts.Reverse())
                    SeedCoins(vault.Uid, script, 1, _ => 200_000, (c, _) =>
                    {
                        (c.Status, c.FreeOf, c.PinnedToRef) = (VaultCoinStatus.Pinned, null, part.Ref);
                        part.Pins.Add(new VaultPin { Txid = c.Outpoint[..64], Inputs = new List<string> { c.Outpoint }, FeeRate = 200, FeeSats = 200 * BtcCanonicalWithdrawal.VSize(1), DestinationSats = 10_000, PinnedAtVfxHeight = 1 });
                    }, script);
                BtcAttestStore.SaveWithdrawal(part);

                BtcWithdrawals.PlanSweeps(vault.Uid, Tip + 1);
                var sweeps = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep).ToList();
                Assert.Equal(newestOnTheReplacedKey ? new long[] { 400 } : new long[0], sweeps.Select(s => s.Pins.Single().FeeRate));
            }
            finally
            {
                (Globals.CoinsInValueOrderHeight, Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>The block a waiting exit part is failed at is told from its own row: it waits for no other withdrawal, so none of the vault's is read.</summary>
        [Fact]
        public async Task WhenAWaitingExitPartIsFailed_IsToldWithoutReadingTheVaultsWithdrawals()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            StoppedWithdrawals(vault.Uid, 40, coins: 1);
            var waiting = new VaultWithdrawalRow
            {
                Ref = $"part|{vault.Uid}", RequestHash = "part", SmartContractUID = vault.Uid, AmountSats = 20_000, FeeRate = 10, RequestVfxHeight = Tip,
                State = VaultWithdrawalState.Waiting, DestinationScriptHex = ScriptOf(BtcDest).ToHex(), IsBridgeExit = true,
            };
            var counts = CountedAttestStore.Install();
            Assert.Equal(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1, BtcWithdrawals.ExpiresAtVfxHeight(waiting));
            Assert.Equal(0, counts.Documents(BtcAttestStore.Withdrawals));
        }

        /// <summary>
        /// Twelve replaced keys with a small coin each, two more with a withdrawal that stopped moving, and forty stopped withdrawals of
        /// fifty coins on the current key: the block that plans the sweeps reads the vault's fixed withdrawals a few times, not a
        /// few times for each key, and fixes the two sweeps that reading everything gives.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        public async Task ThePlanOfAVaultOfManyReplacedKeys_ReadsItsWithdrawalsOnce_AndFixesTheSameSweeps(bool rule, bool written)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ReplacedKeyCoinsHeight, BtcWithdrawals.NotedPerBlockForTests);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                Globals.VaultPinBudgetHeight = 0;
                Globals.ReplacedKeyCoinsHeight = 0;
                Globals.CoinsInValueOrderHeight = rule ? 0 : long.MaxValue;
                if (!written) BtcWithdrawals.NotedPerBlockForTests = 1;                                      // a row a block: the first blocks from the height on
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
                while (Tip % BtcAttestRules.TakeRetryBlocks is > 15 or < 6) await Apply(Tip + 1);
                for (var key = 0; key < 14; key++)
                {
                    ReplaceTheKey(vault.Uid);
                    if (key is 4 or 9) StoppedWithdrawals(vault.Uid, 1, sats: 20_000 + key, rate: 12, tag: $"stalled{key}");
                    else SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, 1, _ => 400, tag: $"dust{key}");
                }
                ReplaceTheKey(vault.Uid);
                const int stopped = 40;
                StoppedWithdrawals(vault.Uid, stopped);
                while (Tip % BtcAttestRules.TakeRetryBlocks != BtcAttestRules.TakeRetryBlocks - 1) await Apply(Tip + 1);
                var keys = BtcAttestStore.ScriptRowsForVault(vault.Uid);
                var expected = new[] { 4, 9 }.Select(key => BtcCanonicalWithdrawal.BuildSweep(
                    keys.Single(k => k.ScriptHex == BtcAttestStore.Coin(BtcAttestStore.Withdrawal($"stalled{key}-0|{vault.Uid}")!.Pins[0].Inputs[0])!.ScriptHex), keys[^1], 24, Tip + 1, out var from, out var why)?.Txid ?? why).ToArray();

                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1);
                var sweeps = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep && w.Pins[0].FeeRate == 24).ToList();
                Assert.Equal(expected.OrderBy(t => t), sweeps.Select(s => s.Pins.Single().Txid).OrderBy(t => t));
                var (rows, coins) = (counts.Documents(BtcAttestStore.Withdrawals), counts.Documents(BtcAttestStore.Coins));
                Assert.True(rows < 8 * (stopped + 3), $"{rows} withdrawals read");
                if (rule) Assert.True(coins < 500, $"{coins} coins read");
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ReplacedKeyCoinsHeight, BtcWithdrawals.NotedPerBlockForTests) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }
    }
}
