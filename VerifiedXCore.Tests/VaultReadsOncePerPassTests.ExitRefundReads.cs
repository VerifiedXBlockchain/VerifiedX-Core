using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A 30th block's refund of exit parts their vaults cannot pay reads the waiting exit parts alone from WithdrawalMatchBudgetHeight, not
    /// every waiting row: below the height it read them all (2.7 s of the block at 360,000).
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A30thBlocksRefundOfUnpaidExitParts_ReadsTheWaitingExitPartsAlone_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.WithdrawalMatchBudgetHeight);
            try
            {
                await Start();
                (Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight) = (1, 1);
                Globals.WithdrawalMatchBudgetHeight = fromTheHeight ? 1 : long.MaxValue;
                const int requests = 500;
                foreach (var i in Enumerable.Range(0, requests))
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = $"{i:x8}|v", SmartContractUID = "v", RequestHash = $"{i:x8}", AmountSats = 50_000, FeeRate = 5, RequestVfxHeight = 1 + i % 30,
                        State = VaultWithdrawalState.Waiting, WaitingReason = "coins", DestinationScriptHex = "0014" + new string('a', 40),
                    });
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = "exit|v|0", SmartContractUID = "v", RequestHash = "exit", AmountSats = 50_000, FeeRate = 5, RequestVfxHeight = 3, IsBridgeExit = true,
                    ExitBurnHash = "0xburn", State = VaultWithdrawalState.Waiting, WaitingReason = "coins", DestinationScriptHex = "0014" + new string('b', 40),
                });
                var refund = typeof(BtcWithdrawals).GetMethod("RefundUnpaidExitParts", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                var counts = CountedAttestStore.Install();
                refund.Invoke(null, new object?[] { 3_000L, null });
                var read = counts.Documents(BtcAttestStore.Withdrawals);
                if (fromTheHeight) Assert.True(read < 10, $"{read} withdrawal rows read for one waiting exit part among {requests} waiting requests");
                else Assert.True(read > requests, $"{read} read below the height, as every waiting row was");
            }
            finally { (Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.WithdrawalMatchBudgetHeight) = prior; }
        }
    }
}
