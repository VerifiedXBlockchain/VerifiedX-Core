using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight the held rows to close (a cancel taken) are closed at a block's start within an allowance that
    /// ends: round the vaults, each vault's longest waiting close first. One vault's many cancels, its kept payments to one address
    /// counted once a block, hold another vault's cancel back by a round at most; what the allowance leaves closes in the next block.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        [InlineData(true, true, true)]
        public async Task ACloseReadsKeysOnlyForAKeptPayment_AndCountsThemBeforeRefund(bool cancel, bool kept, bool retry)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await VaultOfKeys(4);
                await MineAndReport(Pay(vault.Script, 50_000_000));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.1M, Signers[0]));
                if (kept)
                {
                    await MineAndReport(Pay(vault.Script, 20_000));
                    var small = BtcAttestStore.FreeCoinsOf(vault.Uid).Single(c => c.ValueSats == 20_000);
                    await MineAndReport(Spending(small, (Elsewhere(), 5_000L), (vault.Script, 14_000L)));
                    Assert.Single(BtcAttestStore.PaymentsOf(vault.Uid));
                }
                else Assert.Empty(BtcAttestStore.PaymentsOf(vault.Uid));
                BudgetFrom(true);
                var request = RequestBy(Signers[0], vault.Uid, 100_000, 5);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                await ValidThenApply(Next(retry: false), request);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                var row = Row(request, vault.Uid);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, row.WaitingReason);
                if (cancel) row.CancelRequestedAtVfxHeight = Tip;
                BtcAttestStore.SaveWithdrawal(row);
                var height = Next(retry);
                if (!cancel)
                {
                    height = row.RequestVfxHeight + VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1;
                    if (height % BtcAttestRules.TakeRetryBlocks == 0) height++;
                }
                var before = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                await Apply(height);
                var lists = BtcAttestStore.ScriptRowsForVaultCallsForTests - before;
                var after = Row(request, vault.Uid);
                Assert.Equal(cancel ? VaultWithdrawalState.Cancelled : VaultWithdrawalState.Waiting, after.State);
                Assert.Empty(after.Pins);
                if (!cancel) Assert.Null(BtcWithdrawals.HeldSince(after));
                // A retry block also plans sweeps over retired keys. Ordinary starts only need a
                // list for the change across the kept payment's outputs, never for an empty vault.
                if (!retry) Assert.Equal(kept ? 1L : 0L, lists);
                var expected = BtcWithdrawals.PinMatchCharge + (cancel ? BtcWithdrawals.CloseCharge : 0)
                    + (kept ? 2 + 4 / BtcWithdrawals.KeyRowsPerUnit : 0);
                Assert.Equal(expected, BtcWithdrawals.ClosesUsedForTests);
            }
            finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; RestoreBudgetHeights(prior); }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(500)]
        public async Task ManyCancelsOnOneVault_CloseWithinTheAllowance_RoundTheVaults_AnotherVaultsCancelInTheFirstBlock(int keptToTheAddress)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var attacker = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 40).Select(_ => (attacker.Script, 5_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(attacker.Uid, 1M, Signers[0]));
                var honest = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (honest.Script, 5_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(honest.Uid, 0.1M, Signers[1]));
                // The attacker's vault keeps many small payments to the address its requests ask for (546 sats each, its own key's spends).
                if (keptToTheAddress > 0)
                {
                    await MineAndReport(Pay(null, Enumerable.Range(0, keptToTheAddress).Select(_ => (attacker.Script, 20_000L)).ToArray()));
                    var small = BtcAttestStore.FreeCoinsOf(attacker.Uid).Where(c => c.ValueSats == 20_000).ToList();
                    for (var from = 0; from < small.Count; from += 100)
                        await MineAndReport(small.Skip(from).Take(100).Select(c => Spending(c, (Destination, 546L), (attacker.Script, 20_000L - 546 - 1_000))).ToArray());
                    Assert.Equal(keptToTheAddress, BtcAttestStore.PaymentsOf(attacker.Uid).Count(p => p.ClaimedByRef == null));
                }
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                while (Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
                // Keep one payment to a different address on each otherwise empty vault. A cancel
                // without any payment in the window is refunded immediately and never enters the queue.
                if (keptToTheAddress == 0) KeptAtHeight(attacker.Uid, 1, Tip, "51", 1_000);
                KeptAtHeight(honest.Uid, 1, Tip, "51", 1_000);
                // 200 requests on the attacker's vault and one honest one, held (the blocks' budgets spent), then all their cancels taken.
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                var flood = Enumerable.Range(0, 200).Select(_ => RequestBy(Signers[0], attacker.Uid, 100_000, 5)).ToArray();
                await ValidThenApply(Tip + 1, flood);
                var mine = RequestBy(Signers[1], honest.Uid, 100_000, 5);
                await ValidThenApply(Tip + 1, mine);
                await ValidThenApply(Tip + 1, flood.Select(t => Cancel(Signers[0], attacker.Uid, t.Hash)).ToArray());
                // Blocks whose allowance is spent from their start close nothing: the honest cancel is taken a block after the flood's.
                BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance;
                await ValidThenApply(Tip + 1, Cancel(Signers[1], honest.Uid, mine.Hash));
                Assert.All(flood.Append(mine), t => Assert.NotNull(Row(t, t == mine ? honest.Uid : attacker.Uid).CancelRequestedAtVfxHeight));
                int Closed() => flood.Count(t => Row(t, attacker.Uid).State == VaultWithdrawalState.Cancelled);
                await Apply(Tip + 1);
                BtcWithdrawals.ClosesStartUsedForTests = null;
                Assert.Equal(0, Closed());
                Assert.Equal(VaultWithdrawalState.Waiting, Row(mine, honest.Uid).State);

                // The next: the honest cancel in the first round, though its cancel came after all 200; the allowance ends the block's closes.
                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(mine, honest.Uid).State);
                var first = Closed();
                Assert.True(first > 0 && first < 200, $"{first} of 200 closed in one block");
                Assert.True(BtcWithdrawals.ClosesUsedForTests <= BtcWithdrawals.CloseAllowance + BtcWithdrawals.CloseCharge + BtcWithdrawals.PinMatchCharge + keptToTheAddress + 200,
                    $"closes counted {BtcWithdrawals.ClosesUsedForTests}");
                // The kept payments to the address counted once in the block, not once a close: about as many close as with none.
                if (keptToTheAddress > 0) Assert.True(first > 50, $"{first} closed with {keptToTheAddress} kept payments to the address");
                // And the rest in the blocks after.
                for (var b = 0; b < 4 && Closed() < 200; b++) await Apply(Tip + 1);
                Assert.Equal(200, Closed());
            }
            finally { (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests) = (null, null); RestoreMatchHeights(prior); }
        }

        /// <summary>
        /// Even a first close larger than the whole allowance leaves another vault's cancel room in the same block.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneVaultsCostlyCloses_LeaveRoomForAnotherVaultsCancelInTheFirstBlock(bool costlyFirst)
        {
            const int before = 40, kept = 5_000;
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var attacker = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 40).Select(_ => (attacker.Script, 5_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(attacker.Uid, 1M, Signers[0]));
                var honest = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (honest.Script, 5_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(honest.Uid, 0.1M, Signers[1]));
                for (var i = 0; i < kept; i++)
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{attacker.Uid}|{i}")).ToString(), SmartContractUID = attacker.Uid, TxHex = "",
                        Inputs = new List<string> { new string('a', 64) + ":" + i }, InputSats = 2_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                        Outputs = new List<BtcTxOutput> { new() { ScriptHex = Destination.ToHex(), Sats = 546 } },
                    });
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                KeptAtHeight(honest.Uid, 1, Tip, "51", 1_000);
                Assert.False(BtcWithdrawals.IsLargeVault(attacker.Uid, Tip + 1, null));
                while (Tip % BtcAttestRules.TakeRetryBlocks != 1) await Apply(Tip + 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                var flood = Enumerable.Range(0, before).Select(_ => RequestBy(Signers[0], attacker.Uid, 100_000, 5)).ToArray();
                await ValidThenApply(Tip + 1, flood);
                var mine = RequestBy(Signers[1], honest.Uid, 100_000, 5);
                await ValidThenApply(Tip + 1, mine);
                BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance; // the cancels' blocks close nothing
                await ValidThenApply(Tip + 1, flood.Select(t => Cancel(Signers[0], attacker.Uid, t.Hash)).ToArray());
                await ValidThenApply(Tip + 1, Cancel(Signers[1], honest.Uid, mine.Hash));
                (BtcWithdrawals.ClosesStartUsedForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null);
                Assert.Equal(Tip, Row(mine, honest.Uid).CancelRequestedAtVfxHeight);
                var at = Tip + 1;
                while (at - Tip < before && ((string.CompareOrdinal(BtcWithdrawals.TurnOf($"{at}|{honest.Uid}"), BtcWithdrawals.TurnOf($"{at}|{attacker.Uid}")) > 0) != costlyFirst
                    || at % BtcAttestRules.TakeRetryBlocks == 0)) at++;
                Assert.InRange(at - Tip, 1, before - 1);
                await Apply(at);
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(mine, honest.Uid).State);
                Assert.Equal(1, flood.Count(t => Row(t, attacker.Uid).State == VaultWithdrawalState.Cancelled));
                Assert.True(BtcWithdrawals.ClosesUsedForTests > BtcWithdrawals.CloseAllowance);
            }
            finally { (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ClosesStartUsedForTests) = (null, null); RestoreMatchHeights(prior); }
        }

        /// <summary>
        /// On the order itself, with fixed ids: of two vaults with closes waiting, which comes first in a block does not change when rows on
        /// other vaults are cancelled too, and each comes first in about half of the blocks.
        /// </summary>
        [Fact]
        public void TwoVaultsOrderInARound_DoesNotMoveWithTheOtherVaultsWithCloses_AndEachIsFirstInAboutHalfTheBlocks()
        {
            static string Uid(int i) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(i)))[..32].ToLowerInvariant() + ":1766600000";
            static VaultWithdrawalRow Cancelled(string vault, int i) => new()
            {
                Ref = $"{i:x8}|{vault}", SmartContractUID = vault, State = VaultWithdrawalState.Waiting, CancelRequestedAtVfxHeight = 900, RequestVfxHeight = 1,
            };
            var (heavy, honest) = (Uid(1), Uid(2));
            var two = new[] { Cancelled(heavy, 1), Cancelled(heavy, 2), Cancelled(honest, 3) };
            var others = Enumerable.Range(10, 30).Select(i => Cancelled(Uid(i), i)).ToList();
            var honestFirst = 0;
            for (long height = 1_000; height < 1_200; height++)
            {
                bool HonestFirst(IEnumerable<VaultWithdrawalRow> rows) =>
                    BtcWithdrawals.ClosesInTurn(rows, height, null).First(r => r.SmartContractUID == heavy || r.SmartContractUID == honest).SmartContractUID == honest;
                var alone = HonestFirst(two);
                for (var more = 1; more <= others.Count; more += 7)
                    Assert.Equal(alone, HonestFirst(two.Concat(others.Take(more))));
                if (alone) honestFirst++;
            }
            Assert.InRange(honestFirst, 70, 130);
        }
    }
}
