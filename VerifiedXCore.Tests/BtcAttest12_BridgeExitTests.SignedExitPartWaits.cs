using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An exit on two vaults was signed for on a chain that was left. Back on the new one it waits for coins, and the payment of its first part
    /// confirms. The second part was never fixed here, but its own payment is signed as well: it waits a day for that, not an hour,
    /// before it is refunded to the burner.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>Both parts' transactions as the rewind took them away, each after <paramref name="raises"/> raises by the chain; the exit is back, and waits: the second vault's coin is another withdrawal's.</summary>
        private async Task<(string First, string Second, string Burn, long From, VaultPin One, VaultPin Two)> AnExitBackWithoutCoins(int raises = 0)
        {
            var (vault, second, burn, exit) = await AHoldersBurnOnTwoVaults(0.004M, Signers);
            VaultPin? one = null, two = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                for (var i = 0; i < raises; i++) await AdvanceTo(Looks(Part(burn, vault).Pins.Last().PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
                (one, two) = (Part(burn, vault).Pins.Last(), Part(burn, second.Uid).Pins.Last());
            });
            Assert.Equal((BtcWithdrawals.ExitFeeRate << raises, BtcWithdrawals.ExitFeeRate << raises), (one!.FeeRate, two!.FeeRate));
            await Mine(Request(second.Uid, 0.0058M));
            await Mine(exit);
            Assert.All(new[] { vault, second.Uid }, v => Assert.True(Part(burn, v) is { State: VaultWithdrawalState.Waiting, Pins.Count: 0 }, Told(burn, v)));
            return (vault, second.Uid, burn, Part(burn, vault).RequestVfxHeight, one, two);
        }

        private static VBTCBridgeRefundState? PartRefund(string burn, string vault) => VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(burn, vault));

        /// <summary>The second part waits, was never fixed and is not refunded, and its lock stays drawn.</summary>
        private static void StillWaits(string burn, string vault)
        {
            Assert.True(Part(burn, vault) is { State: VaultWithdrawalState.Waiting, Pins.Count: 0, ExitRefundedAtVfxHeight: 0, CancelRequestedAtVfxHeight: null }, Told(burn, vault));
            Assert.Null(PartRefund(burn, vault));
            Assert.Equal(400_000, DrawnOn(vault));
            Assert.False(Record(burn).IsComplete);
        }

        private static long DrawnOn(string vault) => VBTCBridgeLockState.GetCollection().FindAll().Where(l => l.SmartContractUID == vault).Sum(l => l.UnlockedAmountSats);

        /// <summary>
        /// The second payment confirms hours after the first, at the first rate or after every raise the chain makes, which this chain does not
        /// have. The chain takes it for the part it pays, and nothing is refunded, then or later.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(BtcWithdrawals.MaxPins - 1)]
        public async Task APartNeverFixed_IsPaidByItsOwnPayment_HoursAfterTheOthers(int raises)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (first, second, burn, from, one, two) = await AnExitBackWithoutCoins(raises);
            holders.Signed(first, burn, one);
            holders.Signed(second, burn, two);
            await holders.Answer();
            await SignAndConfirm(one);
            Assert.Equal((VaultWithdrawalState.Settled, one.Txid), (Part(burn, first).State, Part(burn, first).SettledTxid));
            StillWaits(burn, second);
            foreach (var blocks in new[] { 361, 400, 3_600, BtcAttestRules.HeldForBookingBlocks - BtcAttestRules.TakeRetryBlocks })
            {
                await AdvanceTo(Looks(from + blocks));
                StillWaits(burn, second);
            }

            await SignAndConfirm(two);
            Assert.Equal((VaultWithdrawalState.Settled, two.Txid), (Part(burn, second).State, Part(burn, second).SettledTxid));
            Assert.True(Record(burn) is { IsComplete: true, IsFailedRecord: false }, Told(burn, second));
            await NothingMoreToBook();
            await AdvanceTo(Looks(from + BtcAttestRules.HeldForBookingBlocks + 1));
            Assert.Null(PartRefund(burn, second));
            Assert.Equal(400_000, DrawnOn(second));
        }

        /// <summary>That payment never confirms: the part is refunded once, with its lock given back, after a day; below the rule's height after its exit's 360 blocks.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APartNeverFixed_IsRefundedOnceItsWaitIsOver(bool rule)
        {
            using var rules = new ExitRules(rule ? 1 : long.MaxValue);
            using var node = new Carrying(this);
            var (first, second, burn, from, one, _) = await AnExitBackWithoutCoins();
            await SignAndConfirm(one);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, first).State);
            long wait = rule ? BtcAttestRules.HeldForBookingBlocks : VBTCWithdrawalRequest.EXPIRY_BLOCKS;
            var due = Looks(from + wait + 1);
            await AdvanceTo(due - BtcAttestRules.TakeRetryBlocks);
            StillWaits(burn, second);
            await AdvanceTo(due);
            var part = Part(burn, second);
            Assert.Equal((VaultWithdrawalState.Void, due), (part.State, part.ExitRefundedAtVfxHeight));
            Assert.Contains($"within {wait} blocks", part.WaitingReason);
            Assert.Equal(400_000, PartRefund(burn, second)!.AmountSats);
            Assert.Equal(0, DrawnOn(second));
            Assert.True(Record(burn) is { IsComplete: true, IsFailedRecord: false });
            await AdvanceTo(due + 2 * BtcAttestRules.TakeRetryBlocks);
            Assert.Equal(1, VBTCBridgeRefundState.GetCollection().Count(r => r.BaseBurnTxHash == Record(burn).BaseBurnTxHash));
        }

        /// <summary>Bitcoin drops the block of the first payment: the first part is open again, and the second goes on waiting. Both payments confirm after that.</summary>
        [Fact]
        public async Task APartNeverFixed_GoesOnWaiting_WhenBitcoinDropsTheOthersPayment()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (first, second, burn, from, one, two) = await AnExitBackWithoutCoins();
            var before = _btc.Tip;
            await SignAndConfirm(one);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, first).State);
            await Reorganise(before);
            Assert.NotEqual(VaultWithdrawalState.Settled, Part(burn, first).State);
            foreach (var blocks in new[] { 361, 3_600 })
            {
                await AdvanceTo(Looks(from + blocks));
                StillWaits(burn, second);
            }
            await SignAndConfirm(two);
            await SignAndConfirm(one);
            Assert.All(new[] { (first, one), (second, two) }, p => Assert.Equal((VaultWithdrawalState.Settled, p.Item2.Txid), (Part(burn, p.Item1).State, Part(burn, p.Item1).SettledTxid)));
            Assert.True(Record(burn).IsComplete);
            Assert.Null(PartRefund(burn, second));
        }

        /// <summary>
        /// The first payment is there before the exit is back, and the exit comes back in a block whose budget is spent. Its holder's cancel is
        /// mined before its turn, which finds the first part paid. The other part was refunded at that turn, whatever the time; it waits
        /// for its own payment as well, with the cancel spent, and is refunded once, after the same wait, when that does not come.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        public async Task ACancelledExitsPartNeverFixed_WaitsForItsOwnPayment_WhenTheOtherTurnsOutPaid(bool rule, bool itConfirms)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.ExitCancelBeforePinHeight, Globals.WithdrawalMatchBudgetHeight, Globals.ExitHolderControlHeight);
            using var rules = new ExitRules(rule ? 1 : long.MaxValue);
            using var node = new Carrying(this);
            try
            {
                var (first, second, burn, exit) = await AHoldersBurnOnTwoVaults(0.004M, Signers);
                VaultPin? one = null, two = null;
                await ARestoreRemoves(async () =>
                {
                    await Mine(exit);
                    (one, two) = (Part(burn, first).Pins.Last(), Part(burn, second.Uid).Pins.Last());
                });
                (Globals.VaultPinBudgetHeight, Globals.ExitCancelBeforePinHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                await Mine(Request(second.Uid, 0.0058M));
                await SignAndConfirm(one!);
                while (Enumerable.Range(1, 6).Any(i => IsLook(Tip + i))) await Apply(Tip + 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 50_000;
                await Mine(exit);
                await Mine(Control(burn, BtcWithdrawals.CancelAction));                                  // in a block of a node that holds nothing
                Assert.All(new[] { first, second.Uid }, v => Assert.NotNull(Part(burn, v).CancelRequestedAtVfxHeight));
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                await Apply(Tip + 1);
                Assert.Equal((VaultWithdrawalState.Settled, one!.Txid), (Part(burn, first).State, Part(burn, first).SettledTxid));
                if (!rule)
                {
                    Assert.True(Part(burn, second.Uid).ExitRefundedAtVfxHeight > 0, Told(burn, second.Uid));
                    return;
                }
                StillWaits(burn, second.Uid);
                await AdvanceTo(Looks(Tip + 400));
                StillWaits(burn, second.Uid);
                if (!itConfirms)
                {
                    var due = Looks(Part(burn, second.Uid).RequestVfxHeight + BtcAttestRules.HeldForBookingBlocks + 1);
                    await AdvanceTo(due - BtcAttestRules.TakeRetryBlocks);
                    StillWaits(burn, second.Uid);
                    await AdvanceTo(due);
                    Assert.Equal((due, 400_000L, 0L), (Part(burn, second.Uid).ExitRefundedAtVfxHeight, PartRefund(burn, second.Uid)!.AmountSats, DrawnOn(second.Uid)));
                    Assert.True(Record(burn) is { IsComplete: true, IsFailedRecord: false });
                    return;
                }
                await SignAndConfirm(two!);
                Assert.Equal((VaultWithdrawalState.Settled, two!.Txid), (Part(burn, second.Uid).State, Part(burn, second.Uid).SettledTxid));
                Assert.True(Record(burn) is { IsComplete: true, IsFailedRecord: false });
                Assert.Null(PartRefund(burn, second.Uid));
            }
            finally
            {
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                (Globals.VaultPinBudgetHeight, Globals.ExitCancelBeforePinHeight, Globals.WithdrawalMatchBudgetHeight, Globals.ExitHolderControlHeight) = prior;
            }
        }
    }
}
