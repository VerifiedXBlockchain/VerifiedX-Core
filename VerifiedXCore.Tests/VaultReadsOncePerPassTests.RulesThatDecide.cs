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
    /// From WithdrawalMatchBudgetHeight, rules that decide who is paid: a row whose cancel is taken is never fixed on coins; a held row
    /// past its window is not fixed on coins at its vault's turn; what a block reads of kept payments, and what is kept from block to
    /// block, is what a read of the store gives, after claims, drops and payments confirmed again, for scripts of every form; and a read
    /// of kept payments counts both the transaction size and the number of outputs and coins, taking the larger.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>A vault with no free coin, a held request of Signers[1]'s on it, its cancel taken.</summary>
        private async Task<(string Vault, VfxTx Mine, NBitcoin.Script Script)> ARequestWhoseCancelIsTaken()
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[1]));
            BudgetFrom(true);
            BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000; // held in its block
            var mine = RequestBy(Signers[1], vault.Uid, 10_000, 2);
            try
            {
                await ValidThenApply(Next(retry: false), mine);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(mine, vault.Uid).WaitingReason);
                // A payment to another address keeps the cancel pending until the next match.
                KeptAtHeight(vault.Uid, 1, Tip, "51", 1_000);
                // Its cancel taken in a block whose start had no room to try it.
                await ValidThenApply(Next(retry: false), Cancel(Signers[1], vault.Uid, mine.Hash));
            }
            finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; }
            Assert.NotNull(Row(mine, vault.Uid).CancelRequestedAtVfxHeight);
            return (vault.Uid, mine, vault.Script);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FromTheHeight_ARowWhoseCancelIsTaken_IsNeverFixedOnCoins_ThoughCoinsComeAndItIsTried(bool afterAReport)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                var (vault, mine, script) = await ARequestWhoseCancelIsTaken();
                // The closes' allowance spent in every block from here: the row is tried (after a report, at a 30th block) and not closed.
                BtcWithdrawals.ClosesStartUsedForTests = BtcWithdrawals.CloseAllowance;
                await MineAndReport(Pay(script, 500_000)); // coins that would cover it
                if (!afterAReport)
                {
                    var height = Next(retry: true);
                    while (Tip + 1 <= height) await Apply(Tip + 1);
                }
                var row = Row(mine, vault);
                Assert.NotEqual(VaultWithdrawalState.Pinned, row.State);
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                // And once the allowance has room, it is cancelled, not fixed.
                BtcWithdrawals.ClosesStartUsedForTests = null;
                for (var blocks = 0; blocks < 3 && Row(mine, vault).State == VaultWithdrawalState.Waiting; blocks++) await Apply(Next(retry: false));
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(mine, vault).State);
            }
            finally { BtcWithdrawals.ClosesStartUsedForTests = null; RestoreBudgetHeights(prior); }
        }

        /// <summary>At an ordinary block's start (not a 30th): the held row past its window is matched, not fixed, and expires.</summary>
        [Fact]
        public async Task FromTheHeight_AHeldRowPastItsWindow_IsNotFixedOnCoinsAtItsTurn_ButExpires()
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[1]));
                BudgetFrom(true);
                var mine = RequestBy(Signers[1], vault.Uid, 10_000, 2);
                // Held in its block and at every block's start until its window has passed.
                BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                await ValidThenApply(Next(retry: false), mine);
                var row = Row(mine, vault.Uid);
                while (Tip + 1 <= row.RequestVfxHeight + VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS) await Apply(Tip + 1);
                await MineAndReport(Pay(vault.Script, 500_000)); // coins that would cover it, as its window is over
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(mine, vault.Uid).WaitingReason);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                // Its vault's turn: matched first (nothing pays it), not fixed on coins; then closed as any row past its window.
                for (var blocks = 0; blocks < 3 && Row(mine, vault.Uid).State == VaultWithdrawalState.Waiting; blocks++)
                {
                    await Apply(Next(retry: false));
                    Assert.NotEqual(VaultWithdrawalState.Pinned, Row(mine, vault.Uid).State);
                }
                Assert.Equal(VaultWithdrawalState.Expired, Row(mine, vault.Uid).State);
            }
            finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; RestoreBudgetHeights(prior); }
        }

        /// <summary>
        /// At a 30th block, with coins that cover it free: the held row past its window has one last try with every waiting row, and is
        /// fixed on them (to be paid) or expires and is refunded, never both: fixed, it is not closed after; closed, it holds no coin.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AHeldRowPastItsWindow_AtAThirtiethBlock_IsFixedOnceOrRefunded_NeverBoth()
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[1]));
                BudgetFrom(true);
                var mine = RequestBy(Signers[1], vault.Uid, 10_000, 2);
                // Asked for in a block whose window ends just before a 30th block; held (the budgets spent) until then, coins that cover
                // it free meanwhile.
                while ((Tip + 1 + VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                await ValidThenApply(Tip + 1, mine);
                var row = Row(mine, vault.Uid);
                await MineAndReport(Pay(vault.Script, 500_000));
                while (Tip + 1 <= row.RequestVfxHeight + VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS) await Apply(Tip + 1);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, Row(mine, vault.Uid).WaitingReason);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                Assert.Equal(0, (Tip + 1) % BtcAttestRules.TakeRetryBlocks);
                await Apply(Tip + 1); // the first block past its window is a 30th: every waiting row tried
                var tried = Row(mine, vault.Uid);
                Assert.True(tried.State is VaultWithdrawalState.Pinned or VaultWithdrawalState.Expired, $"{tried.State} ({tried.WaitingReason})");
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "overdue-held.log"), $"at the 30th block: {tried.State} ({tried.WaitingReason})\n");
                for (var b = 0; b < 5; b++) await Apply(Tip + 1);
                var after = Row(mine, vault.Uid);
                if (tried.State == VaultWithdrawalState.Pinned)
                {
                    // Fixed: paid by its transaction, never closed and refunded as well.
                    Assert.Equal(VaultWithdrawalState.Pinned, after.State);
                    Assert.Single(after.Pins, p => !p.Dead);
                }
                else Assert.Empty(after.Pins.Where(p => !p.Dead)); // refunded: no transaction fixed for it
            }
            finally { BtcWithdrawals.PinBudgetStartsUsedForTests = null; RestoreBudgetHeights(prior); }
        }

        private static string PaymentsText(IEnumerable<VaultPaymentRow> rows) => string.Join("\n", rows.Select(p =>
            $"{p.Id}|{p.Txid}|{p.SmartContractUID}|{string.Join(",", p.Inputs)}|{p.InputSats}|{p.BitcoinHeight}|{p.SeenAtVfxHeight}|{p.ReportHash}|{p.ReportTimestamp}|{p.ClaimedByRef}|{p.Dropped}|{p.WholeOutputCount}|"
            + string.Join(",", p.Outputs.Select(o => $"{o.Sats}:{(string.IsNullOrEmpty(o.ScriptHex) ? "EMPTY" : o.ScriptHex.Length > 200 ? o.ScriptHex.Length + "#" + o.ScriptHex.GetHashCode() : o.ScriptHex)}"))));

        [Fact]
        public async Task KeptPaymentsReadInABlockOrKept_AreWhatTheStoreGives_AfterClaimsDropsAndConfirmationsAgain_ForScriptsOfEveryForm()
        {
            await Start();
            var rng = new Random(1006);
            string Hex(int bytes) { var b = new byte[bytes]; rng.NextBytes(b); return Convert.ToHexString(b).ToLowerInvariant(); }
            // Scripts as the store may hold them: empty, of odd length, upper case, not hex, padded, very long, null.
            string[] odd = { "", "0", "00", "6A", "6a", "ABcd", "zz", new string('a', 65535 * 2), new string('c', 70_000 * 2 + 1), Hex(25), " 76a9", "76a9 ", null! };
            long[] sats = { 0, 1, 545, 546, 547, 1_000, long.MaxValue / 4, 100_000_000 };
            string[] vaults = { "keptvaultA:1", "keptVaultA:1", "keptvaultB:1", "keptvaultC:1" };
            var from = Tip + 1 - BtcAttestRules.RememberedPaymentBlocks;
            for (var n = 0; n < 24; n++)
            {
                var txid = Hex(32);
                var outputs = Enumerable.Range(0, 1 + rng.Next(40)).Select(_ => new BtcTxOutput { ScriptHex = rng.Next(3) == 0 ? odd[rng.Next(odd.Length)] : Hex(22 + rng.Next(12)), Sats = sats[rng.Next(sats.Length)] }).ToList();
                foreach (var v in vaults.Where(_ => rng.Next(3) > 0))
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = txid, SmartContractUID = v, TxHex = "00", InputSats = sats[rng.Next(sats.Length)],
                        Inputs = Enumerable.Range(0, rng.Next(4)).Select(i => rng.Next(4) == 0 ? new[] { Hex(32).ToUpperInvariant() + ":1", Hex(32) + ":01", Hex(32) + ":4294967296", "x" }[rng.Next(4)] : Hex(32) + ":" + (i == 0 ? "4294967295" : i.ToString())).ToList(),
                        Outputs = outputs.Select(o => new BtcTxOutput { ScriptHex = o.ScriptHex, Sats = o.Sats }).ToList(),
                        BitcoinHeight = 100 + rng.Next(5), SeenAtVfxHeight = Tip - rng.Next(3), ReportHash = rng.Next(3) == 0 ? null : Hex(32), ReportTimestamp = n,
                    });
            }
            var different = new List<string>();
            void Check(string v, long height, string when)
            {
                var got = PaymentsText(KeptPaymentsCache.SeenSince(v, from, height, null));
                var fresh = PaymentsText(BtcAttestStore.PaymentsOfSeenSince(v, from).Select(KeptPaymentsCache.ViewOf));
                if (got != fresh) different.Add($"{v}, {when}");
            }
            var h = Tip + 1;
            foreach (var limit in new long?[] { null, 400_000, 1 })
            {
                KeptPaymentsCache.ClearForTests();
                KeptPaymentsCache.MaxBytesForTests = limit;
                for (var block = 0; block < 12; block++, h++)
                {
                    foreach (var v in vaults.OrderBy(_ => rng.Next())) Check(v, h, $"block {block}, limit {limit}");
                    // One vault's payment claimed, dropped, freed, or confirmed again, written where it is kept and in the block's read.
                    var of = vaults[rng.Next(vaults.Length)];
                    if (BtcAttestStore.PaymentsOfSeenSince(of, from) is { Count: > 0 } all)
                    {
                        var p = all[rng.Next(all.Count)];
                        switch (block % 4) { case 0: p.ClaimedByRef = "ref" + block; break; case 1: p.Dropped = !p.Dropped; break; case 2: p.ClaimedByRef = null; break; default: p.BitcoinHeight++; p.SeenAtVfxHeight = Tip; break; }
                        BtcAttestStore.SavePayment(p);
                    }
                    foreach (var v in vaults) Check(v, h, $"block {block} after a write, limit {limit}");
                    if (block % 5 == 4) BtcAttestStore.NoteScriptsWritten();
                }
            }
            Assert.True(different.Count == 0, $"{different.Count} different: " + string.Join("\n", different.Take(6).Select(d => d.Length > 40 ? d[40..] : d)));
        }

        [Theory]
        [InlineData(5, false, 110, 110)]
        [InlineData(5, true, 100, 102)]
        [InlineData(6, true, 100, 102)] // 612 items take 39 units. By bytes alone, 600 chunks would take 38.
        public async Task AReadOfKeptPayments_CountsAUnitAPayment_AndOneForEvery16Items(int payments, bool shortScripts, int chunks, int items)
        {
            const int outputsEach = 100;
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await AVaultWithKeptPaymentsOf(payments, outputsEach, shortScripts);
                // The 100 outputs take 34 or 31 bytes each. Change and one input bring the totals to
                // 3,494 or 3,194 bytes. The latter costs less by bytes than by its 101 outputs and one coin.
                foreach (var payment in BtcAttestStore.PaymentsOf(vault.Uid))
                {
                    Assert.Single(payment.Inputs);
                    Assert.Equal(outputsEach + 1, payment.Outputs.Count);
                    Assert.Equal(chunks, (payment.TxHex.Length + 63) / 64);
                }
                BudgetFrom(true);
                await ValidThenApply(Next(retry: false), Request(vault.Uid, 10_000, 5));
                var units = payments + (payments * items + 15) / 16;
                Assert.Equal(units + BtcWithdrawals.PinMatchCharge, BtcWithdrawals.VaultMatchUsedForTests(vault.Uid));
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task TheViewsOfOneDestination_GiveWhatWholeViewsGive_ItsAmountsFeeWhatLeftTheVaultAndThePayingOutput()
        {
            await Start();
            var rng = new Random(2026);
            string Hex(int bytes) { var b = new byte[bytes]; rng.NextBytes(b); return Convert.ToHexString(b).ToLowerInvariant(); }
            var own = new[] { Hex(34), Hex(22) };
            var destinations = new[] { Hex(22), Hex(25), Hex(34).ToUpperInvariant(), "6a", "ABcd", own[0] };
            string[] scripts = destinations.Concat(own).Concat(new[] { "", "0", "zz", Hex(25), Hex(23) }).ToArray();
            long[] sats = { 0, 1, 545, 546, 547, 1_000, 9_300, 10_000, 100_000 };
            const string vault = "viewsvault:1";
            for (var n = 0; n < 60; n++)
            {
                var outputs = Enumerable.Range(0, 1 + rng.Next(30)).Select(_ => new BtcTxOutput { ScriptHex = scripts[rng.Next(scripts.Length)], Sats = sats[rng.Next(sats.Length)] }).ToList();
                BtcAttestStore.SavePayment(new VaultPaymentRow
                {
                    Txid = Hex(32), SmartContractUID = vault, TxHex = "00", InputSats = outputs.Sum(o => o.Sats) + rng.Next(0, 3) * 700 - (rng.Next(6) == 0 ? 5_000 : 0),
                    Inputs = Enumerable.Range(0, rng.Next(3)).Select(i => Hex(32) + ":" + i).ToList(), Outputs = outputs,
                    BitcoinHeight = 100 + rng.Next(5), SeenAtVfxHeight = Tip, ClaimedByRef = rng.Next(5) == 0 ? "someone" : null,
                });
            }
            var ownSet = own.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var from = Tip + 1 - BtcAttestRules.RememberedPaymentBlocks;
            var whole = BtcAttestStore.PaymentsOfSeenSince(vault, from).Select(KeptPaymentsCache.ViewOf).ToList();
            KeptPaymentsCache.OffForTests = true;
            var set = KeptPaymentsCache.PackedSeenSince(vault, from, Tip + 1, null);
            KeptPaymentsCache.OffForTests = false;
            var different = new List<string>();
            foreach (var destination in destinations)
            {
                var reduced = KeptPaymentsCache.Reduced(set, destination, ownSet);
                // Views of the open payments that pay the destination at least dust, and of the last open payment of all: no other (a claimed
                // or dropped payment is never matched).
                var lastOpen = whole.Where(p => p.ClaimedByRef == null && !p.Dropped).OrderBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal).LastOrDefault();
                var expected = whole.Where(p => p.ClaimedByRef == null && !p.Dropped && (BtcWithdrawals.PaymentOutputs.Of(p.Outputs, p.InputSats).AmountsTo(destination).Any() || p.Outputs.Any(o => o.Sats >= 546 && string.Equals(o.ScriptHex, destination, StringComparison.OrdinalIgnoreCase))) || ReferenceEquals(p, lastOpen)).ToList();
                Assert.Equal(expected.Select(p => p.Txid), reduced.Select(p => p.Txid));
                for (var i = 0; i < expected.Count; i++)
                {
                    var (w, r) = (expected[i], reduced[i]);
                    var (wf, rf) = (BtcWithdrawals.PaymentOutputs.Of(w.Outputs, w.InputSats), BtcWithdrawals.PaymentOutputs.Of(r.Outputs, r.InputSats));
                    var row = new VaultWithdrawalRow { Ref = "r", SmartContractUID = vault, DestinationScriptHex = destination, AmountSats = 10_000, State = VaultWithdrawalState.Waiting };
                    string Of(BtcWithdrawals.PaymentOutputs f, VaultPaymentRow v) =>
                        $"{f.CouldPay(row)}|{string.Join(",", f.AmountsTo(destination).Select(a => a.Amount))}|{f.LeftTheVault(v.Outputs, ownSet)}|{(f.Paid(row, v.Outputs, Tip + 1, null, ownSet) is { } paid ? KeptPaymentsCache.WholeOutputOf(v, BtcAttestStore.Payment(v.Txid, vault)!, paid).Sats : -1)}";
                    var (a, b) = (Of(wf, w), Of(rf, r));
                    if (a != b) different.Add($"{destination} payment {i}: whole {a}, views {b}");
                }
            }
            Assert.True(different.Count == 0, $"{different.Count} different: " + string.Join("\n", different.Take(6).Select(d => d.Length > 40 ? d[40..] : d)));
        }
    }
}
