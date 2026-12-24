using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CoinsInValueOrderHeight an exit tried on its own (in the block that records it, at the end of its window, before a part
    /// of it is refunded) counts for the block's budget as one tried again does, and is neither failed nor refunded while that
    /// holds it back. And a block carries only so many withdrawals, exits and requests together.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>
        /// Exits recorded in one block on a vault of coins too young to pay them: each looks through the coins, and what it looks at is
        /// counted, so once the budget is spent the rest wait for the next blocks and read nothing.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ExitsRecordedInOneBlock_ReadWhatTheBudgetAllows_AndTheNextBlocksTryTheRest()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight, Globals.VaultFiguresHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = Globals.DepthAtCreditHeight = Globals.VaultFiguresHeight = 1;
                await Start();
                const int young = 400, exits = 12;
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 2_000_000);
                var locks = new List<string>();
                for (var i = 0; i < exits; i++) locks.Add(await Lock(vault.Uid, 0.0003M));
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                         // holds the only large coin
                var through = BtcAttestStore.GetMeta()!.EventsThroughHeight;
                BtcAttest19_EscapeTests.SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, young, _ => 50_000,
                    (c, _) => (c.CreatedInHeight, c.RequiredDepthAtCredit) = (through, 144));
                while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3)) await Apply(Tip + 1);

                BtcWithdrawals.PinCoinReadBudgetForTests = 3 * young;
                var burns = locks.Select(_ => NewBurn()).ToArray();
                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1, locks.Select((l, i) => Exit(burns[i], BtcDest, (l, vault.Uid, 0.0003M))).ToArray());
                var held = burns.Count(b => Part(b, vault.Uid).WaitingReason == BtcWithdrawals.PinBudgetWaitingReason);
                Assert.All(burns, b => Assert.Equal(VaultWithdrawalState.Waiting, Part(b, vault.Uid).State));
                Assert.InRange(held, 1, exits - 1);                                                             // some tried, the rest not
                Assert.InRange(BtcWithdrawals.PinBudgetUsedForTests, 3 * young, 5 * young);
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), young, 8 * young);                        // of the twelve looks at them, each in batches

                await Apply(Tip + 1);                                                                          // read once for all of them
                Assert.DoesNotContain(burns, b => Part(b, vault.Uid).WaitingReason == BtcWithdrawals.PinBudgetWaitingReason);
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight, Globals.VaultFiguresHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }

        /// <summary>
        /// The part of a paid exit that its vault cannot pay is tried once more before it is refunded. It is not refunded while the
        /// block's budget leaves it untried; and what the block's other tries have spent does not hold it back, so its burner is
        /// not kept waiting by them.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(0)]
        public async Task FromTheHeight_APartItsVaultCannotPay_IsRefundedOnceTried_WhateverTheBlockHasSpent(int budget)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = Globals.DepthAtCreditHeight = 1;
                Globals.ExitPartRefundHeight = H1 + 1;
                var (burn, vault, lockId, _) = await ASplitExitWhoseSecondVaultCannotPay();
                for (var i = 0; i < BtcAttestRules.ExitReopenBurialBlocks + BtcAttestRules.ExitPartRefundBlocks + 1; i++) await Deposit(_paidVault, 10_000);
                await AdvanceTo(Looks(Tip + 1) - 1);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault).State);

                BtcWithdrawals.PinCoinReadBudgetForTests = budget;                                             // spent by the block's first try, or before it
                await Apply(Tip + 1);
                if (budget == 0)
                {
                    Assert.Equal((VaultWithdrawalState.Waiting, BtcWithdrawals.PinBudgetWaitingReason), (Part(burn, vault).State, Part(burn, vault).WaitingReason));
                    Assert.Empty(VBTCBridgeRefundState.GetCollection().FindAll());
                    Assert.True(VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked);
                    BtcWithdrawals.PinCoinReadBudgetForTests = null;
                    await AdvanceTo(Looks(Tip + 1));
                }
                else Assert.True(BtcWithdrawals.PinBudgetUsedForTests >= 2 * BtcWithdrawals.PinTryCharge);      // the retry's try, and this one
                Assert.Equal(VaultWithdrawalState.Void, Part(burn, vault).State);
                Assert.Equal(400_000, VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(burn, vault))!.AmountSats);
                Assert.Equal(400_000, VBTCBridgeLockState.GetByLockId(lockId)!.RemainingAmountSats);
                Assert.True(Record(burn).IsComplete);
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.DepthAtCreditHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior;
                ResetPartRefundGlobals();
            }
        }

        private VfxTx RequestOfVaults(IReadOnlyCollection<string> vaults, decimal amount) =>
            SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, new
            {
                Function = VBTCService.MultiWithdrawalFunction, BTCAddress = BtcDest, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N"),
                TotalAmount = amount * vaults.Count, Inputs = vaults.Select(v => new { SCUID = v, Amount = amount }).ToList(),
            });

        /// <summary>
        /// Block validation refuses a block of more withdrawals than one may carry, counted by the vaults its requests draw on, from
        /// the height; the producer's choice from the same transactions is not refused for it, nor the same block below the height.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ABlockOfMoreWithdrawalsThanItMayCarry_IsRefused_AndTheProducerMakesNone()
        {
            var prior = Globals.CoinsInValueOrderHeight;
            try
            {
                await Start();
                var vaults = Enumerable.Range(0, VBTCService.MaxMultiWithdrawalInputs).Select(v => $"{Guid.NewGuid():N}:{v}").ToList();
                var requests = Enumerable.Range(0, BlockWithdrawalCap.MaxWithdrawalsPerBlock / vaults.Count + 1).Select(_ => RequestOfVaults(vaults, 0.0001M)).ToArray();

                async Task<bool> RefusedForTheCap(IEnumerable<VfxTx> transactions)
                {
                    BlockDiagnostics.Clear();
                    var (taken, _) = await InABlock(transactions.ToArray());
                    Assert.False(taken);                                                                       // of vaults there are none of, so none of these blocks is taken
                    return BlockDiagnostics.RollbackSnapshot().Any(r => r.Location.EndsWith("-transactionCap", StringComparison.Ordinal));
                }
                Globals.CoinsInValueOrderHeight = Tip + 1;
                Assert.True(await RefusedForTheCap(requests));
                var chosen = LedgerIntegrityRules.WithinTransactionCap(requests.ToList(), 1, Tip + 1);
                Assert.Equal(requests.Length - 1, chosen.Count);
                Assert.False(await RefusedForTheCap(chosen));

                Globals.CoinsInValueOrderHeight = Tip + 2;
                Assert.False(await RefusedForTheCap(requests));
            }
            finally { Globals.CoinsInValueOrderHeight = prior; }
        }
    }
}
