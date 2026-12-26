using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Large vaults (from WithdrawalMatchBudgetHeight): matched at their turns, one a block, and between turns on each row's mark. What can
    /// move between a mark and the fix is checked here: a row's share of its vault's shortfall rises with the shortfall and falls with the
    /// backing, for every input that can differ; a payment written after the mark, in the mark's own block too, settles the row; a vault
    /// shorter, or a key more, voids the mark, and the row is settled by the old payment that now pays it, never fixed on coins as well.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public void AShareOfTheShortfall_RisesWithTheShortfall_FallsWithTheBacking_ForEveryAmountGivenBackAndPaidOut()
        {
            var rng = new Random(2026_12_24);
            long Sats(long most) => (long)(rng.NextDouble() * most);
            var failures = new List<string>();
            for (var n = 0; n < 200_000 && failures.Count < 5; n++)
            {
                // Two figures, the second no less short and with no more backing; the same row and payment (its amount, what it left the vault).
                var (shortSats, backing) = (Sats(rng.Next(3) == 0 ? 1_000 : 300_000_000), Sats(rng.Next(3) == 0 ? 1_000 : 300_000_000));
                var (moreShort, lessBacking) = (shortSats + Sats(rng.Next(2) == 0 ? 10 : 50_000_000), Math.Max(0, backing - Sats(rng.Next(2) == 0 ? 10 : 50_000_000)));
                var amount = 1 + Sats(rng.Next(2) == 0 ? 600 : 200_000_000);
                var paidOut = rng.Next(4) == 0 ? 0 : Sats(rng.Next(2) == 0 ? shortSats + 10 : 200_000_000);
                static BtcWithdrawals.VaultShortfall Figure(long s, long b) => new(s == 0 ? null : -(decimal)s / 100_000_000M, b);
                var (at, then) = (BtcWithdrawals.ShareOf(Figure(shortSats, backing), amount, paidOut), BtcWithdrawals.ShareOf(Figure(moreShort, lessBacking), amount, paidOut));
                if (then < at) failures.Add($"short {shortSats}->{moreShort}, backing {backing}->{lessBacking}, amount {amount}, paid out {paidOut}: {at} then {then}");
                // And what is left unpaid for a row given back part of its amount: the same share on what it still owes, plus what was given back.
                var row = new VaultWithdrawalRow { AmountSats = amount + 1_000, ShareGivenBackOnLocks = new List<PoolUnlockAllocation> { new() { LockId = "l", UnlockAmount = 1_000 / 100_000_000M } } };
                if (BtcWithdrawals.ShareLeftUnpaid(row, Figure(moreShort, lessBacking), paidOut) < BtcWithdrawals.ShareLeftUnpaid(row, Figure(shortSats, backing), paidOut))
                    failures.Add($"given back: short {shortSats}->{moreShort}, backing {backing}->{lessBacking}, amount {amount}");
            }
            Assert.Empty(failures);
        }

        [Fact]
        public void APaymentUnderARowsRange_IsInItWithLessBackingAtTheSameShortfall_OrWithMoreGivenBack_SoTheMarkHoldsBoth()
        {
            // A row of 0.1 BTC on a vault short by 0.2 BTC with 1.3 BTC of backing; a payment to its address just under its range.
            static BtcWithdrawals.VaultShortfall Figure(long s, long b) => new(-(decimal)s / 100_000_000M, b);
            const long amount = 10_000_000, fee = 1_000;
            var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "0014" + new string('1', 40) };
            var destination = "0014" + new string('2', 40);
            VaultWithdrawalRow Row() => new() { Ref = "r", SmartContractUID = "v", DestinationScriptHex = destination, AmountSats = amount, State = VaultWithdrawalState.Waiting };
            var atMark = Figure(20_000_000, 130_000_000);
            // Just under its range at the mark: what it pays is worked out with what the payment itself left the vault (paidOut).
            var paid = amount - 546 - fee - 200;
            for (var i = 0; i < 20; i++) paid = amount - BtcWithdrawals.ShareOf(atMark, amount, paid + fee) - 546 - fee - 200;
            var payment = new VaultPaymentRow
            {
                Txid = new string('a', 64), SmartContractUID = "v", InputSats = paid + fee, BitcoinHeight = 1, // what it paid left the vault
                Outputs = new List<BtcTxOutput> { new() { ScriptHex = destination, Sats = paid } },
            };
            var kept = new List<VaultPaymentRow> { payment };
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
            Assert.False(BtcWithdrawals.AnyPays(Row(), kept, atMark, own, 10, null), "the payment pays the row at the mark");
            // The same shortfall, less backing (another row settled, its payout and fee out of the vault): it pays now.
            Assert.True(BtcWithdrawals.AnyPays(Row(), kept, Figure(20_000_000, 100_000_000), own, 10, null), "with less backing the payment still does not pay the row");
            // More given back on the row: its share rises by it, what it owes falls by it, and it pays now.
            var givenBack = Row();
            givenBack.ShareGivenBackOnLocks = new List<PoolUnlockAllocation> { new() { LockId = "l", UnlockAmount = 1_000 / 100_000_000M } };
            Assert.True(BtcWithdrawals.AnyPays(givenBack, kept, atMark, own, 10, null), "with more given back the payment still does not pay the row");
            // So a mark stands only with the same given back, no less backing, no more shortfall and the same key rows.
            var marked = Row();
            marked.MatchMark = new MatchMark { Height = 9, ShortSats = 20_000_000, BackingSats = 130_000_000, KeyRows = 1, KeyStamp = "first", GivenBackSats = 0, Since = 9 };
            Assert.True(BtcWithdrawals.MarkStands(marked, atMark, (1, "first")));
            Assert.True(BtcWithdrawals.MarkStands(marked, Figure(19_000_000, 140_000_000), (1, "first")), "a vault less short does not void it");
            Assert.False(BtcWithdrawals.MarkStands(marked, Figure(20_000_000, 100_000_000), (1, "first")), "less backing");
            Assert.False(BtcWithdrawals.MarkStands(marked, Figure(20_000_001, 130_000_000), (1, "first")), "shorter");
            Assert.False(BtcWithdrawals.MarkStands(marked, atMark, (2, "both")), "a key more");
            Assert.False(BtcWithdrawals.MarkStands(marked, atMark, (1, "second")), "another script at the same count");
            givenBack.MatchMark = marked.MatchMark;
            Assert.False(BtcWithdrawals.MarkStands(givenBack, atMark, (1, "first")), "more given back");
            }
            finally { RestoreMatchHeights(prior); }
        }

        [Theory]
        [InlineData("arrives")]
        [InlineData("arrivesInTheMarksBlock")]
        [InlineData("arrivesInTheMarksBlockThenCancelled")]
        [InlineData("shorter")]
        [InlineData("keys")]
        public async Task OnALargeVault_AMarkedRow_IsSettledByThePaymentThatPaysItWhenItIsTried_NeverFixedOnCoinsToo(string change)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            BtcWithdrawals.CheckFixesAgainstKeptForTests = true;
            BtcWithdrawals.FixMismatchesForTests.Clear();
            BtcWithdrawals.LargeTurnsForTests = new();
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 2; // a vault with two kept payments is large (3 units); one written since a mark (2) is not too many
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 200_000_000));
                await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (vault.Script, 25_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1.5M, Signers[0]));
                var big = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderByDescending(c => c.ValueSats).First();
                await MineAndReport(Spending(big, (Elsewhere(), 170_000_000L), (vault.Script, big.ValueSats - 170_000_000 - 1_000)));
                var small = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderBy(c => c.ValueSats).First();
                await MineAndReport(Spending(small, (Elsewhere(), 10_000L), (vault.Script, small.ValueSats - 11_000)));
                Assert.True(BtcWithdrawals.ShortfallSatsOf(vault.Uid, Tip + 1) > 0, "the vault is not short");
                Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, Tip + 1, null), "the vault is not large");

                // A row of 0.1 BTC; of 0.01 BTC when a payment of it comes after its mark (the payment, out of the vault and settling
                // nothing yet, makes it shorter by as much: within the mark's margin then).
                long amount = change.StartsWith("arrives") ? 1_000_000 : 10_000_000;
                const long fee = 1_000;
                var destination = Destination;
                // The old payment, for "shorter" and "keys": to the row's address, under its range now (2,000 below it), so the turn passes
                // over it; for "keys" it also pays an address that becomes the vault's key, so what it left the vault falls then.
                var keyScript = new Key().PubKey.WitHash.ScriptPubKey;
                string? oldTxid = null;
                if (change is "shorter" or "keys")
                {
                    var share = BtcWithdrawals.ShareOf(BtcWithdrawals.ShortfallOf(vault.Uid, Tip + 1), amount, 0);
                    var under = amount - share - 546 - fee - 2_000;
                    var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Where(c => c.ValueSats >= 20_000_000).OrderBy(c => c.Outpoint, StringComparer.Ordinal).First();
                    var outputs = new List<(Script, long)> { (destination, under) };
                    if (change == "keys") outputs.Add((keyScript, 5_000_000L));
                    outputs.Add((vault.Script, coin.ValueSats - fee - outputs.Sum(o => o.Item2)));
                    var old = Spending(coin, outputs.ToArray());
                    oldTxid = old.GetHash().ToString();
                    await MineAndReport(old);
                }

                // The row: held, as its vault is large and it has no mark (the block's budget spent too, so the blocks below choose when it is tried).
                var request = RequestBy(Signers[0], vault.Uid, amount, 5);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                await ValidThenApply(Tip + 1, request);
                var row = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, row.State);
                Assert.NotNull(BtcWithdrawals.HeldSince(row));
                Assert.Null(row.MatchMark);

                // A payment that pays it, at the upper end of its range (what it owes less the fee): kept, the report over its budget.
                BtcTx Paying()
                {
                    var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Where(c => c.ValueSats >= 20_000_000).OrderByDescending(c => c.Outpoint, StringComparer.Ordinal).First();
                    return Spending(coin, (destination, amount - fee - 100), (vault.Script, coin.ValueSats - amount + 100));
                }
                string expected;
                if (change == "arrives")
                {
                    await Apply(Tip + 1); // its vault's turn: marked; not tried, the budget spent
                    Assert.NotNull(Row(request, vault.Uid).MatchMark);
                    var pay = Paying();
                    BtcWithdrawals.ReportBudgetForTests = 0;
                    await MineAndReport(pay);
                    BtcWithdrawals.ReportBudgetForTests = null;
                    expected = pay.GetHash().ToString();
                }
                else if (change.StartsWith("arrivesInTheMarksBlock"))
                {
                    // Its vault's turn at the start of the block whose report brings the payment.
                    var pay = Paying();
                    BtcWithdrawals.ReportBudgetForTests = 0;
                    await MineAndReport(pay);
                    BtcWithdrawals.ReportBudgetForTests = null;
                    var afterReport = Row(request, vault.Uid);
                    Assert.True(afterReport.State == VaultWithdrawalState.Waiting, $"{afterReport.State} at {afterReport.ClosedAtVfxHeight}, tip {Tip}, turns {string.Join(",", BtcWithdrawals.LargeTurnsForTests)}");
                    var marked = afterReport.MatchMark;
                    Assert.NotNull(marked);
                    Assert.True(BtcWithdrawals.LargeTurnsForTests!.Any(t => t.Vault == vault.Uid), "no turn");
                    expected = pay.GetHash().ToString();
                    if (change.EndsWith("Cancelled"))
                    {
                        // Its requester cancels it: taken (it is held), and closed at its vault's turn, settled by the payment.
                        var cancel = Cancel(Signers[0], vault.Uid, request.Hash);
                        await ValidThenApply(Next(retry: false), cancel); // not a block that tries every waiting row before its transactions
                        var taken = Row(request, vault.Uid);
                        Assert.True(taken.CancelRequestedAtVfxHeight != null, $"{taken.State} {taken.WaitingReason} held {taken.HeldSinceVfxHeight} mark {taken.MatchMark?.Height}");
                    }
                }
                else
                {
                    await Apply(Tip + 1); // its vault's turn: marked, the old payment under its range; not tried, the budget spent
                    var marked = Row(request, vault.Uid);
                    Assert.NotNull(marked.MatchMark);
                    Assert.Null(BtcWithdrawals.KeptPaymentThatPaysForTests(marked, Tip + 1));
                    if (change == "shorter")
                    {
                        // The key holders spend 0.03 BTC of the vault elsewhere: shorter, the row's share up, the old payment in its range.
                        var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).OrderByDescending(c => c.ValueSats).First();
                        await MineAndReport(Spending(coin, (Elsewhere(), 3_000_000L), (vault.Script, coin.ValueSats - 3_000_000 - 1_000)));
                    }
                    else
                    {
                        // The vault has a key more (as a re-key gives it), whose address the old payment paid: it left the vault less.
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow
                        {
                            ScriptHex = keyScript.ToHex(), SmartContractUID = vault.Uid, DepositAddress = keyScript.GetDestinationAddress(Network.Main)!.ToString(),
                            CreatedAtVfxHeight = Tip, Generation = 2, KeyUID = "the-next-key",
                        });
                        BtcAttestStore.NoteScriptsWritten();
                    }
                    Assert.Equal(oldTxid, BtcWithdrawals.KeptPaymentThatPaysForTests(Row(request, vault.Uid), Tip + 1));
                    expected = oldTxid!;
                }
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                for (var b = 0; b < 3 && Row(request, vault.Uid).State == VaultWithdrawalState.Waiting; b++) await Apply(Tip + 1);

                // Settled on its mark when the payment came after it; at its vault's next turn when the mark was void.
                Assert.Equal(change.StartsWith("arrives") ? 1 : 2, BtcWithdrawals.LargeTurnsForTests!.Count(t => t.Vault == vault.Uid));
                var settled = Row(request, vault.Uid);
                Assert.Empty(BtcWithdrawals.FixMismatchesForTests);
                Assert.Equal(VaultWithdrawalState.Settled, settled.State);
                Assert.Equal(expected, settled.SettledTxid);
                Assert.All(settled.Pins, pin => Assert.Equal(expected, pin.Txid)); // the payment settling it; never fixed on coins
                Assert.Equal(row.Ref, BtcAttestStore.PaymentsOf(vault.Uid).Single(p => p.Txid == expected).ClaimedByRef);
            }
            finally
            {
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.CheckFixesAgainstKeptForTests) = (null, false);
                (BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.ReportBudgetForTests) = (null, null);
                RestoreMatchHeights(prior);
            }
        }
    }
}
