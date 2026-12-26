using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Matching rows to many addresses on a vault of many kept payments: the views of each address are made only of the payments that pay it
    /// and the last open one, through an index of the vault's payments by destination built once. The payments and outputs gone through
    /// for a row stay the same for 50 rows and for 500, below the height and from it, and do not grow with the vault's payments.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(50, false)]
        [InlineData(500, false)]
        [InlineData(50, true)]
        [InlineData(500, true)]
        public async Task RowsToManyAddresses_OnAVaultOfManyKeptPayments_GoThroughTheSamePaymentsAndOutputsForEachRow(int rows, bool fromTheHeight)
        {
            const int payments = 2_000;
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = (1, 1);
                Globals.WithdrawalMatchBudgetHeight = fromTheHeight ? 1 : long.MaxValue;
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 1_000)); // too little for any row: they all wait
                for (var i = 0; i < payments; i++)
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|{i}")).ToString(), SmartContractUID = vault.Uid, TxHex = "",
                        Inputs = new List<string> { new string('a', 64) + ":" + i }, InputSats = 2_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                        Outputs = new List<BtcTxOutput> { new() { ScriptHex = Destination.ToHex(), Sats = 546 }, new() { ScriptHex = "0014" + new string('e', 40), Sats = 900 } },
                    });
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
                for (var i = 0; i < rows; i++)
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = $"{Guid.NewGuid():N}|{vault.Uid}", SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                        AmountSats = 10_000, FeeRate = 5, RequestVfxHeight = Tip, State = VaultWithdrawalState.Waiting, WaitingReason = "coins",
                        DestinationScriptHex = "0014" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant(),
                    });
                // The 30th block: every waiting row tried, each matched to the vault's kept payments for its own address.
                var (visited, matched) = (KeptPaymentsCache.ViewsVisitedForTests, BtcWithdrawals.ClaimsMatchedForTests);
                await Apply(Tip + 1);
                var (payersSeen, outputsSeen) = (KeptPaymentsCache.ViewsVisitedForTests.Payments - visited.Payments, KeptPaymentsCache.ViewsVisitedForTests.Outputs - visited.Outputs);
                var rowsMatched = fromTheHeight ? BtcWithdrawals.ClaimsMatchedForTests - matched : rows;
                Assert.True(rowsMatched > 0, "no row was matched");
                // One view a row: the last open payment (nothing pays its address), two outputs of it; never the vault's 2,000.
                Assert.True(payersSeen <= rowsMatched * 2, $"{payersSeen} payments gone through for {rowsMatched} rows");
                Assert.True(outputsSeen <= rowsMatched * 4, $"{outputsSeen} outputs gone through for {rowsMatched} rows");
            }
            finally { RestoreMatchHeights(prior); }
        }
    }
}
