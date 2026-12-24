using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CoinsInValueOrderHeight: what a try that looks through the coins of stopped withdrawals costs a node is what the
    /// block's budget counts for it, whatever those coins are worth and however many transactions their withdrawals hold.
    /// Through the node's own block apply.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>Bytes the block's application allocated on this thread (it runs on it from start to end).</summary>
        private static async Task<long> AllocatedBy(Func<Task> work)
        {
            var (thread, before) = (Environment.CurrentManagedThreadId, GC.GetAllocatedBytesForCurrentThread());
            await work();
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        private static void WorthTheirOwn(string uid, int stopped, Func<int, long> sats)
        {
            var i = 0;
            for (var h = 0; h < stopped; h++)
                foreach (var outpoint in BtcAttestStore.Withdrawal($"held-{h}|{uid}")!.Pins[0].Inputs)
                {
                    var (coin, was) = (BtcAttestStore.Coin(outpoint)!, BtcAttestStore.Coin(outpoint)!);
                    coin.ValueSats = sats(i++);
                    BtcAttestStore.SaveCoin(coin, was);
                }
        }

        private static async Task ToTheNextRetryOfEveryRow()
        {
            while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
        }

        /// <summary>
        /// Requests that no stopped withdrawal may give its coins to, on a vault whose stopped withdrawals hold two thousand coins that each
        /// cover them: the retry of every waiting one counts the same and allocates about the same when each coin has a value of its
        /// own as when all have one. Each value was asked for on its own, with lists made for each, and nothing counted for it.
        /// </summary>
        [Fact]
        public async Task RequestsNoStoppedWithdrawalCanPay_CostTheSame_WhateverItsCoinsAreWorth()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                const int stopped = 40, requests = 60;
                async Task<(long Allocated, long Counted)> Retried(int block, bool ofTheirOwn)
                {
                    var vault = await CreateVault(block, keyHolders: Signers);
                    await Deposit(vault.Script, 50_000_000);
                    await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                             // holds the only large coin
                    StoppedWithdrawals(vault.Uid, stopped, sats: 30_000, rate: 10);
                    WorthTheirOwn(vault.Uid, stopped, i => ofTheirOwn ? 30_000 + i : 30_000);
                    await ToTheNextRetryOfEveryRow();
                    await Apply(Tip + 1);                                                              // what the coins are worth is on the rows
                    var asked = Enumerable.Range(0, requests).Select(_ => Request(vault.Uid, 0.0002M, feeRate: 10)).ToArray();
                    await Apply(Tip + 1, asked);
                    await ToTheNextRetryOfEveryRow();
                    var allocated = await AllocatedBy(() => Apply(Tip + 1));
                    Assert.All(asked, a => Assert.Equal(VaultWithdrawalState.Waiting, Row(a, vault.Uid).State));
                    var counted = BtcWithdrawals.PinBudgetUsedForTests;
                    await AdvanceTo(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                    Assert.All(asked, a => Assert.NotEqual(VaultWithdrawalState.Waiting, Row(a, vault.Uid).State));
                    return (allocated, counted);
                }
                var one = await Retried(H1 + 1 > Tip ? (int)(H1 + 1) : (int)(Tip + 1), ofTheirOwn: false);
                var own = await Retried((int)(Tip + 1), ofTheirOwn: true);
                Assert.Equal(one.Counted, own.Counted);
                Assert.True(own.Counted >= requests * (BtcWithdrawals.PinTryCharge + stopped * 50 / BtcWithdrawals.TakeableCoinsPerUnit), $"{own.Counted} counted");
                Assert.True(own.Allocated < one.Allocated * 3 / 2, $"{own.Allocated:N0} bytes for coins of values of their own, {one.Allocated:N0} for coins of one value");
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// A vault's fixed withdrawals count for each transaction they hold: raised eleven times, they are read with all twelve. A
        /// block that has read as many as it may holds back the request of another vault that needs its own read, and the next
        /// block fixes it. With one transaction each the same withdrawals leave room for both.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(12)]
        public async Task FixedWithdrawalsRead_CountForEveryTransactionTheyHold(int transactions)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.HeldRowsBudgetForTests);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                const int stopped = 20;
                var vaults = new List<string>();
                for (var v = 0; v < 2; v++)
                {
                    var vault = await CreateVault(v == 0 ? H1 + 1 : Tip + 1, keyHolders: Signers);
                    await Deposit(vault.Script, 50_000_000);
                    await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                             // holds the only large coin
                    StoppedWithdrawals(vault.Uid, stopped, sats: 2_000);
                    vaults.Add(vault.Uid);
                }
                for (var h = 0; h < stopped; h++)
                {
                    var row = BtcAttestStore.Withdrawal($"held-{h}|{vaults[0]}")!;
                    var last = row.Pins[0];
                    for (var t = 1; t < transactions; t++)                                            // each raise leaves the one before it on the row
                    {
                        row.Pins[^1].Superseded = true;
                        row.Pins.Add(new VaultPin { Txid = $"{h * 100 + t + 50_000:x64}", Inputs = last.Inputs.ToList(), FeeRate = 1, FeeSats = 200 + t, DestinationSats = last.DestinationSats - t, PinnedAtVfxHeight = 1 });
                    }
                    BtcAttestStore.SaveWithdrawal(row);
                }
                while ((Tip + 2) % BtcAttestRules.TakeRetryBlocks < 3) await Apply(Tip + 1);
                do await Apply(Tip + 1);
                while (BtcAttestStore.WithdrawalsWithCoinsToNote(1).Count > 0);

                BtcWithdrawals.HeldRowsBudgetForTests = 100;
                var first = Request(vaults[0], 0.4M, feeRate: 11);                                    // tried first; more than its coins are worth
                var second = Request(vaults[1], 0.0002M, feeRate: 10);
                await Apply(Tip + 1, first, second);
                // Of the first vault: its own withdrawals' transactions, the one on the large coin, and their coins by the hundred.
                var ofTheFirst = stopped * transactions + 1 + (stopped * transactions * 50 + 1) / BtcWithdrawals.HeldCoinsPerUnit;
                var ofTheSecond = stopped + 1 + (stopped * 50 + 1) / BtcWithdrawals.HeldCoinsPerUnit;
                if (transactions == 1)
                {
                    Assert.Equal(ofTheFirst + ofTheSecond, BtcWithdrawals.HeldRowsUsedForTests);
                    Assert.Equal(VaultWithdrawalState.Pinned, Row(second, vaults[1]).State);
                    return;
                }
                Assert.Equal(ofTheFirst, BtcWithdrawals.HeldRowsUsedForTests);
                Assert.Equal((VaultWithdrawalState.Waiting, BtcWithdrawals.PinBudgetWaitingReason), (Row(second, vaults[1]).State, Row(second, vaults[1]).WaitingReason));
                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(second, vaults[1]).State);
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.HeldRowsBudgetForTests) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// Requests past their window at one block's start, more than it may close: the oldest are closed and refunded there, the
        /// others by the blocks after it, each once. Before the height all of them at once.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RequestsPastTheirWindow_AreClosedOverSeveralBlocks_WhenTheyAreMoreThanOneMayClose(bool rule)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.ClosedPerBlockForTests);
            try
            {
                await Start();
                Globals.VaultPinBudgetHeight = 0;
                Globals.CoinsInValueOrderHeight = rule ? 0 : long.MaxValue;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                var fixedOne = await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                          // holds the only coin, and still moves
                var kept = new List<VfxTx>();
                for (var block = 0; block < 4; block++)                                                       // pay more than it, so kept past their window for it
                {
                    var asked = new[] { Request(vault.Uid, 0.002M, feeRate: 101), Request(vault.Uid, 0.003M, feeRate: 101) };
                    await Apply(Tip + 1, asked);
                    kept.AddRange(asked);
                }
                await AdvanceTo(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                VaultWithdrawalState[] States() => kept.Select(k => Row(k, vault.Uid).State).ToArray();
                Assert.All(States(), s => Assert.Equal(VaultWithdrawalState.Waiting, s));

                var moving = Row(fixedOne, vault.Uid);                                                        // it is raised above them: they wait for nothing now
                await Mine(Bump(vault.Uid, moving.RequestHash, 200));
                BtcWithdrawals.ClosedPerBlockForTests = 3;
                foreach (var still in rule ? new[] { 5, 2, 0, 0 } : new[] { 0, 0 })
                {
                    await Apply(Tip + 1);
                    Assert.Equal(still, States().Count(s => s == VaultWithdrawalState.Waiting));
                    Assert.All(kept.Where(k => Row(k, vault.Uid).State == VaultWithdrawalState.Waiting), k => Assert.Equal(Tip + 1, BtcWithdrawals.ExpiresAtVfxHeight(Row(k, vault.Uid)))); // not a block gone by
                    var waitingFrom = kept.Where(k => Row(k, vault.Uid).State == VaultWithdrawalState.Waiting).Select(k => Row(k, vault.Uid).RequestVfxHeight).DefaultIfEmpty(long.MaxValue).Min();
                    Assert.All(kept.Where(k => Row(k, vault.Uid).State == VaultWithdrawalState.Expired), k => Assert.True(Row(k, vault.Uid).RequestVfxHeight <= waitingFrom));
                }
                Assert.All(kept, k => Assert.True(VBTCWithdrawalRequest.GetByTransactionHash(k.Hash, vault.Uid)!.IsCompleted));
                var written = VerifiedXCore.Models.SmartContractStateTrei.GetSmartContractState(vault.Uid)!.SCStateTreiTokenizationTXes!
                    .Where(t => kept.Count > 0 && Math.Abs(t.Amount) is 0.002M or 0.003M).ToList();
                Assert.Equal(0M, written.Sum(t => t.Amount));                                                  // each debit given back, once
                Assert.Equal(2 * kept.Count, written.Count);
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.ClosedPerBlockForTests) = prior; }
        }
    }
}
