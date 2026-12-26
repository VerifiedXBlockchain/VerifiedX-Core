using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The rules that decide who is paid when a held exit's cancel is resolved (from WithdrawalMatchBudgetHeight): on large vaults it waits
    /// for each part's vault's turn, so a part a kept payment pays is settled, never cancelled; an exit Bitcoin has paid for once is never
    /// cancelled as a whole; and no part is closed by rule while its voiding spend can still be dropped.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private async Task<(List<(string Uid, Script Script, string Lock)> Vaults, string Burn)> HeldExitWithItsCancelTaken(int over, bool large, Func<List<(string Uid, Script Script, string Lock)>, Task>? beforeTheExit = null)
        {
            BtcWithdrawalSigner.SettleBlocksOverride = 10;
            await Start();
            if (VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0) == null)
                VerifiedXCore.Data.BlockData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new List<VfxTx>() });
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;
            var vaults = new List<(string Uid, Script Script, string Lock)>();
            for (var v = 0; v < over; v++)
            {
                var created = await CreateVault(Tip + 1);
                await Deposit(created.Script, 1_000_000); await Deposit(created.Script, 1_000_000);
                vaults.Add((created.Uid, created.Script, await Lock(created.Uid, 0.001M)));
            }
            (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitCancelBeforePinHeight, Globals.VreeActivationHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1, 1, 1);
            if (large)
            {
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                foreach (var v in vaults)
                {
                    // A kept payment of nothing open on each: the vault large.
                    var coin = BtcAttestStore.FreeCoinsOf(v.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).Last();
                    var at = coin.Outpoint.LastIndexOf(':');
                    await Report(_btc.Mine(Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint[..at]), uint.Parse(coin.Outpoint[(at + 1)..])) }, (new Key().PubKey.WitHash.ScriptPubKey, 5_000L), (v.Script, coin.ValueSats - 6_000))));
                    Assert.True(BtcWithdrawals.IsLargeVault(v.Uid, Tip + 1, null));
                }
            }
            if (beforeTheExit != null) await beforeTheExit(vaults);
            var burn = NewBurn();
            AttestHoldersBurn(burn);
            Globals.ExitHolderControlHeight = Tip + 1;
            while (Enumerable.Range(1, 8).Any(i => IsLook(Tip + i))) await Apply(Tip + 1);
            BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000; // held
            // The exit and its holder's cancel in one block, the exit held: the cancel is taken before any vault's turn could match it.
            await Apply(Tip + 1, HoldersExit(burn, vaults.Select(v => (v.Lock, v.Uid, 0.001M)).ToArray()), Control(burn, BtcWithdrawals.CancelAction));
            Assert.True(vaults.All(v => Part(burn, v.Uid).CancelRequestedAtVfxHeight != null),
                string.Join("; ", vaults.Select(v => Part(burn, v.Uid)).Select(p => $"{p.State} held {p.HeldSinceVfxHeight} {p.WaitingReason} mark {p.MatchMark?.Height}")));
            BtcWithdrawals.PinBudgetStartsUsedForTests = null;
            return (vaults, burn);
        }

        /// <summary>A payment of the part on <paramref name="vault"/>, kept before the exit: 100,000 sats less 1,000 to the exit's address.</summary>
        private async Task<string> PayThePart((string Uid, Script Script, string Lock) vault)
        {
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).First();
            var at = coin.Outpoint.LastIndexOf(':');
            var pay = Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint[..at]), uint.Parse(coin.Outpoint[(at + 1)..])) },
                (BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey, 99_000L), (vault.Script, coin.ValueSats - 100_000));
            await Report(_btc.Mine(pay));
            return pay.GetHash().ToString();
        }

        private (long, long, long, long, long, long, int?) CancelRuleHeights() => (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight,
            Globals.VreeActivationHeight, Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride);

        private static void RestoreCancelRuleHeights((long, long, long, long, long, long, int?) p) => (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight,
            Globals.VreeActivationHeight, Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride) = p;

        [Fact]
        public async Task HeldExitCancellationsOnOneVault_ShareTheKeysReadForMatching()
        {
            var prior = CancelRuleHeights();
            var marigold = MarigoldExitRulesFromOne();
            try
            {
                const int count = 10;
                var locks = new List<string>();
                var (vaults, first) = await HeldExitWithItsCancelTaken(1, large: false, async vs =>
                {
                    for (var i = 1; i < count; i++) locks.Add(await Lock(vs.Single().Uid, 0.001M));
                });
                var vault = vaults.Single().Uid;
                var burns = new List<string> { first };
                var together = new List<VfxTx>();
                foreach (var id in locks)
                {
                    var burn = NewBurn();
                    burns.Add(burn);
                    AttestHoldersBurn(burn, 100_000);
                    together.Add(HoldersExit(burn, (id, vault, 0.001M)));
                    together.Add(Control(burn, BtcWithdrawals.CancelAction));
                }

                // Keep the first cancellation pending until the others are in the same pass.
                BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance;
                BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                await Apply(Tip + 1, together.ToArray());
                (BtcWithdrawals.ClosesStartUsedForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null);
                Assert.All(burns, burn => Assert.NotNull(Part(burn, vault).CancelRequestedAtVfxHeight));
                var keys = BtcAttestStore.ScriptRowsForVault(vault).Count;
                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1);
                var reads = counts.Documents(BtcAttestStore.Scripts);
                Assert.All(burns, burn => Assert.Equal(VaultWithdrawalState.Cancelled, Part(burn, vault).State));
                Assert.True(reads <= 4 * keys, $"{reads} key documents for {count} exit cancellations");
            }
            finally
            {
                (BtcWithdrawals.ClosesStartUsedForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null);
                RestoreCancelRuleHeights(prior);
                marigold();
            }
        }

        [Fact]
        public async Task AHeldExitOverThreeLargeVaults_ItsCancelWaitsForEachVaultsTurn_SoThePaidPartIsSettled()
        {
            var prior = CancelRuleHeights();
            var marigold = MarigoldExitRulesFromOne();
            string? paid = null;
            try
            {
                // The paid part on the vault whose turn comes last (the turns of rows held as long go by their tags, in order): the exit's
                // cancel is resolved at the first vault's turn, and must wait for the paid part's. Every part is paid before the exit;
                // once the parts' places are known, the payments of the other two are dropped (as by a rewind of their Bitcoin block).
                var payments = new Dictionary<string, string>(StringComparer.Ordinal);
                var (vaults, burn) = await HeldExitWithItsCancelTaken(3, large: true, async vs => { foreach (var v in vs) payments[v.Uid] = await PayThePart(v); });
                var last = vaults.OrderBy(v => BtcAttestStore.OrderTagOf(Part(burn, v.Uid).Ref), StringComparer.Ordinal).Last();
                paid = payments[last.Uid];
                VerifiedXCore.Data.StateWriteContext.SetHeight(Tip);
                foreach (var v in vaults.Where(v => v.Uid != last.Uid))
                {
                    var payment = BtcAttestStore.Payment(payments[v.Uid], v.Uid)!;
                    payment.Dropped = true;
                    BtcAttestStore.SavePayment(payment);
                }
                VerifiedXCore.Data.StateWriteContext.Clear();
                BtcWithdrawals.LargeTurnsForTests = new();
                for (var i = 0; i < 6; i++) await Apply(Tip + 1);
                Assert.Equal(last.Uid, BtcWithdrawals.LargeTurnsForTests.Select(t => t.Vault).Distinct().Last());
                Assert.Equal(VaultWithdrawalState.Settled, Part(burn, last.Uid).State);
                Assert.Equal(paid, Part(burn, last.Uid).SettledTxid);
                // The exit is paying: never cancelled; its other parts fixed (the cancel spent with the settlement) or refunded by rule.
                Assert.All(vaults.Where(v => v.Uid != last.Uid), v =>
                    Assert.True(Part(burn, v.Uid).State == VaultWithdrawalState.Pinned || Part(burn, v.Uid).ExitRefundedAtVfxHeight > 0, $"{Part(burn, v.Uid).State} {Part(burn, v.Uid).WaitingReason}"));
                Assert.False(Record(burn).BtcTxHash?.Contains("cancelled") == true, "cancelled as a whole");
                Assert.False((await Verify(Refund(burn, 300_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason), Tip + 1)).Ok); // not the whole burn
            }
            finally { (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null); RestoreCancelRuleHeights(prior); marigold(); }
        }

        [Fact]
        public async Task AHeldExitWhoseBurnIsConsumed_IsNeverCancelledAsAWhole_ItsPartsAreClosedByRule()
        {
            var prior = CancelRuleHeights();
            var marigold = MarigoldExitRulesFromOne();
            try
            {
                var (vaults, burn) = await HeldExitWithItsCancelTaken(2, large: false);
                // Bitcoin has paid for it once (a settlement a rewind took back): its burn consumed, though no part is settled now.
                Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(burn, "BTC_EXIT_COMPLETE", "", Tip));
                await Apply(Tip + 1); await Apply(Tip + 1);
                Assert.All(vaults, v => Assert.Equal(VaultWithdrawalState.Void, Part(burn, v.Uid).State));
                Assert.All(vaults, v => Assert.True(Part(burn, v.Uid).ExitRefundedAtVfxHeight > 0, "a part is not refunded by rule"));
                Assert.False(Record(burn).BtcTxHash?.Contains("cancelled") == true, "cancelled as a whole with its burn consumed");
            }
            finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; RestoreCancelRuleHeights(prior); marigold(); }
        }

        [Fact]
        public async Task AHeldExitsCancel_ClosesNoPartByRule_WhileItsVoidingSpendIsNotBuried()
        {
            var prior = CancelRuleHeights();
            var marigold = MarigoldExitRulesFromOne();
            string? paid = null;
            try
            {
                BtcAttestRules.ExitReopenBurialBlocksOverride = 3;
                var (vaults, burn) = await HeldExitWithItsCancelTaken(2, large: false, async vs => paid = await PayThePart(vs[0]));
                // Part B reopened after a void whose spend is not buried yet (written directly: the shape a rewind and a spend leave).
                var b = Part(burn, vaults[1].Uid);
                b.ReopenedAtBitcoinHeight = BtcAttestStore.GetMeta()!.EventsThroughHeight;
                BtcAttestStore.SaveWithdrawal(b);
                await Apply(Tip + 1); await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vaults[0].Uid).State);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vaults[1].Uid).State); // held while the spend may still be dropped
                for (var i = 0; i < 4; i++) await Deposit(vaults[1].Script, 10_000); // Bitcoin buries it
                for (var i = 0; i < 2; i++) await Apply(Tip + 1);
                // The cancel was spent with A's settlement: B is fixed again on its vault's coins once the spend is buried (or refunded by
                // rule), once, never refunded while the spend could still be dropped.
                var after = Part(burn, vaults[1].Uid);
                Assert.True(after.State == VaultWithdrawalState.Pinned || after.ExitRefundedAtVfxHeight > 0, $"part B {after.State} ({after.WaitingReason})");
            }
            finally { BtcAttestRules.ExitReopenBurialBlocksOverride = null; BtcWithdrawals.PinBudgetStartsUsedForTests = null; RestoreCancelRuleHeights(prior); marigold(); }
        }
    }
}
