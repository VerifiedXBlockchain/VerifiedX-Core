using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task PinReaders_OnlyTheNextApplyStepCanReuseAnAnswerAfterAThreadChange()
        {
            var limits = BudgetHeights();
            var prior = Globals.SignedPaymentSettlesHeight;
            try
            {
                await Start();
                BudgetFrom(true);
                Globals.SignedPaymentSettlesHeight = 1;
                var height = Tip + 1;
                BtcWithdrawals.OnBlockStart(height);
                const string vault = "vault";
                var first = await Task.Factory.StartNew(() =>
                {
                    using var applying = new BtcWithdrawals.ApplyingPins(height, null);
                    return (Thread: Environment.CurrentManagedThreadId, Answer: BtcWithdrawals.AwaitedPayments(vault, height, null));
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                await Task.Factory.StartNew(() =>
                {
                    Assert.NotEqual(first.Thread, Environment.CurrentManagedThreadId);
                    Assert.NotSame(first.Answer, BtcWithdrawals.AwaitedPayments(vault, height, null));
                    using (new BtcWithdrawals.ApplyingPins(height, null))
                    {
                        using var other = new LiteDB.LiteDatabase(new System.IO.MemoryStream());
                        Assert.NotSame(first.Answer, BtcWithdrawals.AwaitedPayments(vault, height, other));
                        Assert.NotSame(first.Answer, BtcWithdrawals.AwaitedPayments(vault, height + 1, null));
                        Assert.Same(first.Answer, BtcWithdrawals.AwaitedPayments(vault, height, null));
                    }
                    Assert.NotSame(first.Answer, BtcWithdrawals.AwaitedPayments(vault, height, null));
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            finally
            {
                Globals.SignedPaymentSettlesHeight = prior;
                RestoreBudgetHeights(limits);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PinReaders_ABookingAndVaultViewBesideAnApplyUseTheirOwnAnswers(bool withWithdrawal)
        {
            var prior = SettingsNow();
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var uid = vault.Uid;
                await OwnerBalanceHeld(uid, vault.Script);
                await MineAndReport(Pay(vault.Script, 20_000));
                var coin = BtcAttestStore.FreeCoinsOf(uid).Single();
                var request = Request(uid, 15_000, 10);
                var payment = Spending(coin, (Destination, 14_000L), (vault.Script, 5_000L));
                await MineAndReport(payment);
                var txid = payment.GetHash().ToString();
                var message = BtcPaymentBookingAttest.Message(uid, txid, request.Hash);
                var tx = BtcPaymentBooking.Create(request, uid, txid, Signers.Take(3).Select(v => new BtcPaymentBooking.Attestation
                {
                    ValidatorAddress = v.Address,
                    Signature = SignatureService.CreateSignature(message, v.Key, v.Pub),
                }));
                var height = Tip + 1;
                Assert.True(BtcPaymentBooking.TryParse(tx.Data, out var booking, out var reason), reason);
                Assert.Null(BtcPaymentBooking.Refusal(booking!, height, out var first));
                var share = first!.Draft.ShortfallShareSats;
                var shortfall = BtcWithdrawals.ShortfallSatsOf(uid, height);
                // Alone, only the booking can fill the table. With another request, the block also spends pin work.
                var transactions = withWithdrawal ? new[] { tx, Request(uid, 18_000, 3) } : new[] { tx };
                await BeginRecording();
                await ValidThenApply(height, transactions);
                var expected = BtcWithdrawals.PinTablesForTests;
                Assert.Equal(1, expected.Awaited);
                if (withWithdrawal) Assert.True(expected.Used > 0);
                var blocks = RecordedBlocks!;
                RecordedBlocks = null;

                // Pause the synchronous booking step. A child task inherits the execution context
                // of the apply, just as a background reader started by this step would.
                var checks = 0;
                var before = expected;
                var after = expected;
                BtcPaymentBooking.BeforeApplyCheckForTests = () =>
                {
                    before = BtcWithdrawals.PinTablesForTests;
                    var writer = Environment.CurrentManagedThreadId;
                    Task.Factory.StartNew(() =>
                    {
                        Assert.NotEqual(writer, Environment.CurrentManagedThreadId);
                        Assert.Null(BtcPaymentBooking.Refusal(booking!, height, out var other));
                        Assert.Equal(share, other!.Draft.ShortfallShareSats);
                        var view = JObject.FromObject(BtcVaultView.Vault(uid)!);
                        Assert.Equal(uid, (string?)view["SmartContractUID"]);
                        Assert.Equal(shortfall, (long)view["ShortfallSats"]!);
                        Assert.True(BtcWithdrawals.HasPaymentInWindow(uid, height, null));
                        checks++;
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
                    after = BtcWithdrawals.PinTablesForTests;
                };
                var beside = await ApplyAgain(blocks, RecordedTipBefore, () => Task.FromResult(""), null);
                Assert.Equal(1, checks);
                Assert.Equal(0, before.Awaited);
                Assert.Equal(before, after);
                Assert.Equal(expected, BtcWithdrawals.PinTablesForTests);
                Assert.Equal(RecordedStates, beside.States);
            }
            finally
            {
                BtcPaymentBooking.BeforeApplyCheckForTests = null;
                RecordedBlocks = null;
                Use(prior);
                RestoreBudgetHeights(limits);
            }
        }
    }
}
