using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        private static VaultWithdrawalRow HeldForBooking(string uid, string reference, string destination, long amount) =>
            new() { SmartContractUID = uid, Ref = reference, DestinationScriptHex = destination, AmountSats = amount, State = VaultWithdrawalState.Held };

        [Fact]
        public async Task AwaitedLookup_OverBothCacheLimits_ReadsOnlyThisVaultOnce()
        {
            var previous = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests);
            try
            {
                await Start();
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests) = (1, 1, 1, 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var destination = "0014" + new string('a', 40);
                var other = "0014" + new string('b', 40);
                var held = HeldForBooking(vault.Uid, "held", destination, 51_000);
                using (StateWriteContext.WritingAt(Tip)) BtcAttestStore.SaveWithdrawal(held);
                for (var i = 0; i < 64; i++)
                {
                    KeptAtHeight(vault.Uid, i, Tip, other, 50_000);
                    KeptAtHeight("other-vault", i, Tip, destination, 50_000);
                }
                KeptAtHeight(vault.Uid, 64, Tip, destination, 50_000);
                var payment = BtcAttestStore.PaymentsOfSeenSince(vault.Uid, 0).Single(p => p.Outputs.Single().ScriptHex == destination);
                using var counts = CountedAttestStore.Install();
                using (StateWriteContext.WritingAt(Tip)) BtcWithdrawals.ShareOfVouched(held, payment, Tip, null);
                Assert.Equal(1L, counts.Queries(BtcAttestStore.Payments));
                Assert.Equal(65L, counts.Documents(BtcAttestStore.Payments));
                Assert.Equal(0L, counts.KeyPaymentQueries);
                Assert.Equal(0, counts.OverlappingQueries);
            }
            finally { (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests) = previous; }
        }

        private static VaultPaymentRow BookingPayment(string vault, int number, long bitcoin, long seen, params (string Script, long Sats)[] outputs) =>
            new()
            {
                SmartContractUID = vault, Txid = number.ToString("x64"), BitcoinHeight = bitcoin, SeenAtVfxHeight = seen,
                InputSats = outputs.Sum(x => x.Sats) + 1_000, TxHex = "",
                Outputs = outputs.Select(x => new BtcTxOutput { ScriptHex = x.Script, Sats = x.Sats }).ToList()
            };

        [Fact]
        public async Task AwaitedLookup_SeeksInPaymentOrder_AndRebuildsFromRows()
        {
            await Start();
            const string vault = "vault";
            var script = "0014" + new string('a', 40);
            var payments = BtcAttestStore.Db.GetCollection<VaultPaymentRow>(BtcAttestStore.Payments);
            using (StateWriteContext.WritingAt(Tip + 1))
            {
                foreach (var n in new[] { 4, 3, 2, 1 })
                    BtcAttestStore.SavePayment(BookingPayment(vault, n, n == 1 ? 12 : 9, Tip, (script.ToUpperInvariant(), 40_000), (script, 50_000)));
                BtcAttestStore.SavePayment(BookingPayment("another", 0, 3, Tip, (script, 30_000)));
            }
            void Check()
            {
                var index = payments.Query().Where(BtcAttestStore.PaymentDestinationRange(script, vault)).GetPlan()["index"].AsDocument;
                Assert.Equal(BtcAttestStore.PaymentDestinationIndexName, index["name"].AsString);
                Assert.StartsWith("INDEX RANGE", index["mode"].AsString);
                Assert.Equal(new[] { 2, 3, 4, 1 }.Select(n => n.ToString("x64")), BtcAttestStore.PaymentsTo(vault, script, null).Select(p => p.Txid));
            }
            Check();
            Assert.True(payments.DropIndex(BtcAttestStore.PaymentDestinationIndexName));
            BtcAttestStore.EnsureIndexes(BtcAttestStore.Db);
            Check();
        }

        [Fact]
        public async Task AwaitedLookup_MatchesTheRowFirstWalkAndShares_AcrossClaimAndRollback()
        {
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            try
            {
                await Start();
                (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var uid = vault.Uid;
                await MineAndReport(Pay(vault.Script, 200_000_000));
                await ValidThenApply(Tip + 1, TransferTo(uid, 1.5M, Signers[0]));
                var coin = BtcAttestStore.FreeCoinsOf(uid).Single(c => c.ValueSats == 200_000_000);
                await MineAndReport(Spending(coin, (Elsewhere(), 100_000_000L), (vault.Script, 99_999_000L)));
                var height = Tip + 1;
                using var write = StateWriteContext.WritingAt(height);
                var before = BtcWithdrawals.ShortfallOf(uid, height);
                Assert.True(before.Owner < 0);
                var a = "0014" + new string('a', 40);
                var b = "0014" + new string('b', 40);
                var held = new[] { HeldForBooking(uid, "z", a, 41_000), HeldForBooking(uid, "m", a, 51_000), HeldForBooking(uid, "a", b, 61_000) };
                foreach (var row in held) BtcAttestStore.SaveWithdrawal(row);
                var both = BookingPayment(uid, 3, 3, height, (a, 50_000), (b, 60_000), (vault.Script.ToHex(), 20_000));
                var dropped = BookingPayment(uid, 1, 1, height, (b, 60_000));
                dropped.Dropped = true;
                foreach (var payment in new[] { BookingPayment(uid, 6, 5, height, (b, 60_000)), BookingPayment(uid, 5, 3, height, (a, 50_000)),
                    both, BookingPayment(uid, 2, 2, height, (a, 40_000)), dropped,
                    BookingPayment(uid, 4, 1, height - BtcAttestRules.RememberedPaymentBlocks - 1, (a, 50_000)) })
                    BtcAttestStore.SavePayment(payment);

                void Check(params int[] ids)
                {
                    var own = new HashSet<string>(BtcAttestStore.ScriptRowsForVault(uid).Select(r => r.ScriptHex), StringComparer.OrdinalIgnoreCase);
                    var window = BtcAttestStore.PaymentsOfSeenSince(uid, height - BtcAttestRules.RememberedPaymentBlocks)
                        .Where(p => !p.Dropped && p.ClaimedByRef == null).OrderBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal).ToList();
                    var expected = new Dictionary<string, long>(StringComparer.Ordinal);
                    foreach (var row in held.OrderBy(r => r.Ref, StringComparer.Ordinal))
                    {
                        var payment = window.First(p => !expected.ContainsKey(p.Txid)
                            && BtcWithdrawals.PaidOutput(row, p.Outputs, p.InputSats, height, null, own, atLeastItsOwn: false) != null);
                        expected.Add(payment.Txid, payment.InputSats - payment.Outputs.Where(o => own.Contains(o.ScriptHex)).Sum(o => o.Sats));
                    }
                    Assert.Equal(ids.Select(n => n.ToString("x64")), expected.Keys);
                    Assert.Equal(expected.OrderBy(p => p.Key), BtcWithdrawals.AwaitedPayments(uid, height, null).OrderBy(p => p.Key));
                    var heldSats = expected.Values.Sum();
                    var figure = new BtcWithdrawals.VaultShortfall(before.Owner + heldSats / BtcAttestBalance.SatsPerBtc, before.BackingSats + heldSats);
                    Assert.Equal(figure.Owner, BtcWithdrawals.ShortfallOf(uid, height).Owner);
                    Assert.Equal(figure.BackingSats, BtcWithdrawals.ShortfallOf(uid, height).BackingSats);
                    foreach (var row in held)
                    {
                        var share = BtcWithdrawals.ShareOf(figure, row.AmountSats);
                        Assert.True(share > 0);
                        Assert.Equal(share, BtcWithdrawals.ShortfallShare(uid, row.AmountSats, height));
                        Assert.Equal(share, BtcWithdrawals.ShareOfVouched(row, window.First(p => expected.ContainsKey(p.Txid)), height, null));
                    }
                }

                Check(3, 5, 2);
                Assert.True(BtcAttestStore.Db.BeginTrans());
                try
                {
                    both.ClaimedByRef = "already-paid";
                    BtcAttestStore.SavePayment(both);
                    Check(6, 5, 2);
                }
                finally { DbContext.Rollback("test", "restore the booking payment"); }
                Check(3, 5, 2);
            }
            finally { (Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = prior; }
        }

        [Fact]
        public async Task AwaitedLookup_ChargesTheSameColdWarmAndRebuilt_AndNeverUsesAnIncompleteAnswer()
        {
            var prior = BudgetHeights();
            var signed = Globals.SignedPaymentSettlesHeight;
            try
            {
                await Start();
                Globals.SignedPaymentSettlesHeight = 1;
                BudgetFrom(true, blockBudget: 20);
                var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                var script = "0014" + new string('c', 40);
                var height = Tip + 1;
                using var write = StateWriteContext.WritingAt(height);
                foreach (var reference in new[] { "second", "first" })
                    BtcAttestStore.SaveWithdrawal(HeldForBooking(uid, reference, script, 51_000));
                for (var n = 1; n <= 12; n++)
                    BtcAttestStore.SavePayment(BookingPayment(uid, n, n, height, (script, n == 9 || n == 10 ? 50_000 : 30_000)));
                var waiting = new VaultWithdrawalRow { SmartContractUID = uid, Ref = "retry", DestinationScriptHex = script, State = VaultWithdrawalState.Waiting };

                (long First, long Stopped) Run(bool warm)
                {
                    using var counts = CountedAttestStore.Install();
                    BtcWithdrawals.OnBlockStart(height);
                    counts.Reset();
                    if (warm) Assert.Equal(2, BtcWithdrawals.AwaitedPayments(uid, height, null).Count);
                    Assert.False(BtcWithdrawals.HeldForVaultTurn(waiting, height, null));
                    Assert.Equal(1, counts.Queries(BtcAttestStore.Payments));
                    Assert.Equal(12, counts.Documents(BtcAttestStore.Payments));
                    Assert.Equal(0, counts.KeyPaymentQueries);
                    var first = BtcWithdrawals.VaultMatchUsedForTests(uid);
                    Assert.True(first > 2);
                    if (!warm) BtcAttestStore.NoteWritten();
                    Assert.True(BtcWithdrawals.HeldForVaultTurn(waiting, height, null));
                    var stopped = BtcWithdrawals.VaultMatchUsedForTests(uid) - first;
                    Assert.InRange(stopped, 1, first - 1);
                    Assert.Equal(new[] { 9, 10 }.Select(n => n.ToString("x64")), BtcWithdrawals.AwaitedPayments(uid, height, null).Keys);
                    Assert.Equal(first + stopped, BtcWithdrawals.VaultMatchUsedForTests(uid));
                    return (first, stopped);
                }

                var cold = Run(false);
                Assert.Equal(cold, Run(true));
                Assert.True(BtcAttestStore.Db.GetCollection(BtcAttestStore.Payments).DropIndex(BtcAttestStore.PaymentDestinationIndexName));
                Assert.Equal(cold, Run(false));
            }
            finally { Globals.SignedPaymentSettlesHeight = signed; RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task AwaitedLookup_AnOversizeFirstReadFinishesAndCountsInThePartAndBlock()
        {
            var prior = BudgetHeights();
            var limits = (Globals.SignedPaymentSettlesHeight, BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests);
            try
            {
                await Start();
                var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                BudgetFrom(true, blockBudget: 20);
                (Globals.SignedPaymentSettlesHeight, BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests) = (1, 1, 4);
                var script = "0014" + new string('d', 40);
                var height = Tip + 1;
                using (StateWriteContext.WritingAt(height))
                {
                    for (var n = 1; n <= 12; n++)
                        BtcAttestStore.SavePayment(BookingPayment(uid, n, n, height, (script, n == 10 ? 50_000 : 30_000)));
                    BtcAttestStore.SaveWithdrawal(HeldForBooking(uid, "book", script, 51_000));
                    var retry = new VaultWithdrawalRow
                    {
                        SmartContractUID = uid, Ref = "next", State = VaultWithdrawalState.Waiting, RequestVfxHeight = height,
                        AmountSats = 21_000, DestinationScriptHex = "0014" + new string('e', 40)
                    };
                    retry.TurnKey = BtcAttestStore.TurnKeyOf(height, retry);
                    BtcAttestStore.SaveWithdrawal(retry);
                }

                using var write = StateWriteContext.WritingAt(height + 1);
                using var counts = CountedAttestStore.Install();
                BtcWithdrawals.OnBlockStart(height + 1);
                Assert.Equal(0, counts.KeyPaymentQueries);
                Assert.True(counts.Queries(BtcAttestStore.Payments) > 0);
                Assert.Equal(10.ToString("x64"), BtcWithdrawals.AwaitedPayments(uid, height + 1, null).Single().Key);
                Assert.True(BtcAttestStore.Withdrawal("next")!.MatchMark!.UptoHeight >= height);
                // Twelve stored rows, one unit for their outputs and one held row,
                // then two units for the whole payment advancing the pass.
                Assert.Equal(16, BtcWithdrawals.TurnPartUnitsForTests);
                Assert.Equal(8, BtcWithdrawals.PartCountedForTests);
                Assert.Equal(BtcWithdrawals.PartCountedForTests, BtcWithdrawals.PinBudgetUsedForTests);
            }
            finally
            {
                (Globals.SignedPaymentSettlesHeight, BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests) = limits;
                RestoreBudgetHeights(prior);
            }
        }
    }
}
