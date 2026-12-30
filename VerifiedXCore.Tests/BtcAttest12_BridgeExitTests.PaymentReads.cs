using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Several exits waiting on one vault of many kept payments: the 30th block's retry of every waiting row, and the retry after a report
    /// that touches the vault, read the vault's kept payments once for all the exits' parts, not once for each.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task AnAdmittedExitFinishesMatchingWhenItsMarkUsesTheLastVaultUnit(int left)
        {
            var prior = CancelRuleHeights();
            var large = BtcWithdrawals.LargeVaultUnitsForTests;
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var locked = await Lock(vault.Uid, 0.001M);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VreeActivationHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1, 1);
                var paid = await PayThePart((vault.Uid, vault.Script, locked));
                var payment = BtcAttestStore.Payment(paid, vault.Uid)!;
                Assert.Null(payment.ClaimedByRef);
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                var burn = NewBurn();
                await Mine(ExitWithBurner(burn, (locked, vault.Uid, 0.001M)));
                var part = Part(burn, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, part.State);
                var keys = BtcWithdrawals.KeyRowsOf(vault.Uid);
                Assert.Equal(1, keys.Count);
                // Retry a marked part with a payment visible since its last turn.
                var height = Tip + 1;
                VerifiedXCore.Data.StateWriteContext.SetHeight(height);
                try
                {
                    part.TurnKey = null;
                    part.MatchMark = new MatchMark { Height = part.RequestVfxHeight, Since = part.RequestVfxHeight,
                        ShortSats = long.MaxValue, KeyRows = keys.Count, KeyStamp = keys.Stamp };
                    BtcAttestStore.SaveWithdrawal(part, null, reasonOnly: true);
                    BtcAttestStore.SavePayment(payment); // the payment was updated after the mark
                    // Set only the prior work for this vault. The block as a whole has plenty of room.
                    const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
                    typeof(BtcWithdrawals).GetMethod("OpenPinBudget", flags)!.Invoke(null, new object?[] { height, null });
                    using var applying = new BtcWithdrawals.ApplyingPins(height, null);
                    var used = (long)BtcWithdrawals.VaultMatchShare - left;
                    typeof(BtcWithdrawals).GetMethod("ChargeMatch", flags)!.Invoke(null, new object[] { vault.Uid, used });
                    Assert.Equal(used, BtcWithdrawals.VaultMatchUsedForTests(vault.Uid));
                    var matches = BtcWithdrawals.ClaimsMatchedForTests;
                    typeof(BtcWithdrawals).GetMethod("TryPinExitCounted", flags)!.Invoke(null, new object?[] { part, height, null, null });

                    var after = Part(burn, vault.Uid);
                    Assert.True(BtcWithdrawals.PinBudgetUsedForTests < BtcWithdrawals.PinCoinReadBudget);
                    Assert.Equal(matches + (left == 0 ? 0 : 1), BtcWithdrawals.ClaimsMatchedForTests);
                    Assert.Equal(left == 0 ? VaultWithdrawalState.Waiting : VaultWithdrawalState.Settled, after.State);
                    if (left == 0) Assert.Empty(after.Pins);
                    else Assert.Equal(paid, Assert.Single(after.Pins).Txid);
                    Assert.Equal(left == 0 ? null : paid, after.SettledTxid);
                    Assert.Equal(left == 0 ? null : part.Ref, BtcAttestStore.Payment(paid, vault.Uid)!.ClaimedByRef);
                    if (left == 0) Assert.Equal(used, BtcWithdrawals.VaultMatchUsedForTests(vault.Uid));
                    else Assert.True(BtcWithdrawals.VaultMatchUsedForTests(vault.Uid) >= used + 1 + BtcWithdrawals.PinMatchCharge);
                }
                finally { VerifiedXCore.Data.StateWriteContext.Clear(); }
            }
            finally
            {
                BtcWithdrawals.LargeVaultUnitsForTests = large;
                RestoreCancelRuleHeights(prior);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SeveralExitsWaitingOnAVault_ReadItsKeptPaymentsOnceAPass_InThePeriodicAndTheReportRetry(bool fromTheHeight)
        {
            const int exits = 5, kept = 40;
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight);
            var depth = Globals.DepthAtCreditHeight;
            Globals.DepthAtCreditHeight = 1; // the 30th block's retry takes every waiting exit part, as on devnet
            try
            {
                await Start();
                if (VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0) == null)
                    VerifiedXCore.Data.BlockData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new System.Collections.Generic.List<VerifiedXCore.Models.Transaction>() });
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                await Report(_btc.Mine(Pay(null, Enumerable.Range(0, kept).Select(_ => (vault.Script, 50_000L)).ToArray())));
                var locks = new string[exits];
                for (var i = 0; i < exits; i++) locks[i] = await Lock(vault.Uid, 0.001M);
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VreeActivationHeight) = (1, 1, 1);
                Globals.WithdrawalMatchBudgetHeight = fromTheHeight ? 1 : long.MaxValue;
                // The vault's key spends its coins elsewhere: forty kept payments of nothing open, and what is left too little for any exit.
                OutPoint Of(VaultCoinRow c) { var at = c.Outpoint.LastIndexOf(':'); return new OutPoint(uint256.Parse(c.Outpoint[..at]), uint.Parse(c.Outpoint[(at + 1)..])); }
                var elsewhere = new Key().PubKey.WitHash.ScriptPubKey;
                var spends = BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c => c.ValueSats == 50_000
                    ? Pay(new[] { Of(c) }, (elsewhere, 49_000L))
                    : Pay(new[] { Of(c) }, (elsewhere, c.ValueSats - 10_000), (vault.Script, 9_000L))).ToArray();
                await Report(_btc.Mine(spends));
                Assert.Equal(kept + 1, BtcAttestStore.PaymentsOf(vault.Uid).Count);
                var burns = Enumerable.Range(0, exits).Select(_ => NewBurn()).ToArray();
                foreach (var burn in burns) AttestHoldersBurn(burn);
                Globals.ExitHolderControlHeight = Tip + 1;
                // Each exit to an address of its own, so that matching each part makes views of its own (KeptPaymentsCache.ViewsVisitedForTests).
                for (var i = 0; i < exits; i++)
                {
                    var data = Newtonsoft.Json.Linq.JObject.Parse(Exit(burns[i], new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.Main).ToString(), (locks[i], vault.Uid, 0.001M)).Data);
                    data["BaseBurner"] = HolderAddress;
                    await Mine(SignedBy(Caster, Caster.Address, VerifiedXCore.Models.TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true));
                }
                Assert.All(burns, b => Assert.Equal(VaultWithdrawalState.Waiting, Part(b, vault.Uid).State));

                // The 30th block: every waiting row tried again, the exits' parts among them.
                while (!IsLook(Tip + 1)) await Apply(Tip + 1);
                var counts = CountedAttestStore.Install(); // counted from after the store is opened
                var views = KeptPaymentsCache.ViewsVisitedForTests.Payments;
                await Apply(Tip + 1);
                var periodic = counts.Documents(BtcAttestStore.Payments);
                var periodicUnits = BtcWithdrawals.VaultMatchUsedForTests(vault.Uid);
                var periodicParts = KeptPaymentsCache.ViewsVisitedForTests.Payments - views;
                // A report that touches the vault: its waiting rows tried again after it.
                counts.Reset();
                views = KeptPaymentsCache.ViewsVisitedForTests.Payments;
                await Report(_btc.Mine(Pay(vault.Script, 2_000)));
                var afterReport = counts.Documents(BtcAttestStore.Payments);
                var depositUnits = BtcWithdrawals.VaultMatchUsedForTests(vault.Uid);
                if (fromTheHeight)
                {
                    var rows = BtcAttestStore.PaymentsOf(vault.Uid);
                    var units = (rows.Sum(BtcAttestStore.PaymentItems) + BtcWithdrawals.OutputsPerUnit - 1) / BtcWithdrawals.OutputsPerUnit;
                    var matches = exits * BtcWithdrawals.PinMatchCharge;
                    Assert.True(periodicUnits >= Math.Max(periodic, rows.Count) + units + matches, $"periodic units {periodicUnits}");
                    Assert.True(depositUnits >= Math.Max(afterReport, rows.Count) + units + matches + exits, $"deposit units {depositUnits}");
                }
                else Assert.Equal((0L, 0L), (periodicUnits, depositUnits));
                var reportParts = KeptPaymentsCache.ViewsVisitedForTests.Payments - views;
                Assert.All(burns, b => Assert.Equal(VaultWithdrawalState.Waiting, Part(b, vault.Uid).State));
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "exit-payment-reads.log"), $"from {fromTheHeight}: periodic {periodic} rows, {periodicParts} views; report {afterReport} rows, {reportParts} views\n");
                // Every part matched in both passes (one view each: the last open payment, as nothing pays its address)...
                Assert.True(periodicParts >= exits, $"{periodicParts} parts matched in the 30th block's retry of {exits} exits");
                Assert.True(reportParts >= exits, $"{reportParts} parts matched in the report's retry of {exits} exits");
                // ... and the vault's kept payments read once for all of them in each.
                Assert.True(periodic <= kept + 1, $"{periodic} payment rows read in the 30th block's retry of {exits} exits on a vault of {kept + 1}");
                Assert.True(afterReport <= kept + 1, $"{afterReport} payment rows read in the report's retry of {exits} exits on a vault of {kept + 1}");
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                    Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight) = prior;
                Globals.DepthAtCreditHeight = depth;
            }
        }
    }
}
