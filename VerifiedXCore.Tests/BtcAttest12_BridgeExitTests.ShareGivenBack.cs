using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A part of an exit whose share of its vault's shortfall was paid back (refunded to the burner and given back on its
    /// lock), and whose payment a Bitcoin reorganisation deeper than the share's wait then undid, owes only what is left.
    /// From Globals.ExitShareGivenBackHeight its vault pays it that much when it is fixed again, and its refund by rule is
    /// that much; below the height both were its whole amount, the share counted twice. Driven through VerifyTX and
    /// UpdateTreis: Bitcoin reports, the exit, the rewind and the voiding spend.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task APartWhoseShareWasGivenBack_ThenUndoneByBitcoin_OwesOnlyWhatIsLeft_FromTheHeight(bool fromTheHeight, bool itsVaultCanPayAgain)
        {
            var priorShortfall = Globals.VaultShortfallSharedFromStartHeight;
            var priorGivenBack = Globals.ExitShareGivenBackHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            Globals.ExitPartRefundHeight = H1 + 1;                     // the exit names the Base address that burned
            Globals.ExitShareGivenBackHeight = fromTheHeight ? 1 : long.MaxValue;
            BtcAttestRules.ShareReturnBlocksOverride = 6;
            BtcAttestRules.ExitReopenBurialBlocksOverride = 1;
            BtcAttestRules.ExitPartRefundBlocksOverride = 1;
            try
            {
                await Start();
                var paid = await CreateVault(H1 + 1);
                var shortVault = await CreateVault(H1 + 2);
                _paidVault = paid.Script;
                _unpaidVault = shortVault.Script;
                await Deposit(paid.Script, 1_000_000);
                var paidLock = await Lock(paid.Uid, 0.004M);

                // The short vault holds 200,000 sats against 300,000 owed: 200,000 to the holder and 100,000 locked for the bridge.
                var held = await Deposit(shortVault.Script, 200_000);
                var dropped = Pay(shortVault.Script, 100_000);
                var droppedAt = _btc.Mine(dropped);
                await Report(droppedAt);
                await Mine(Transfer(shortVault.Uid, 0.002M));
                var shortLock = await Lock(shortVault.Uid, 0.001M);
                await Reorganise(droppedAt - 1);

                var burn = NewBurn();
                await Mine(ExitWithBurner(burn, (paidLock, paid.Uid, 0.004M), (shortLock, shortVault.Uid, 0.001M)));
                Assert.Equal(33_334, Part(burn, shortVault.Uid).ShortfallShareSats);
                // The vault's view shows the shortfall every payment is cut by its part of; the paid vault has none.
                Assert.Equal(100_000, (long)Newtonsoft.Json.Linq.JObject.FromObject(BtcVaultView.Vault(shortVault.Uid)!)["ShortfallSats"]!);
                Assert.Equal(0, (long)Newtonsoft.Json.Linq.JObject.FromObject(BtcVaultView.Vault(paid.Uid)!)["ShortfallSats"]!);
                await SignAndConfirm(Part(burn, paid.Uid).Pins[0]);
                var settledAt = _btc.Mine(BtcTx.Parse(Part(burn, shortVault.Uid).Pins[0].TxHex, Network.Main));
                await Report(settledAt);
                Assert.Equal(VaultWithdrawalState.Settled, Part(burn, shortVault.Uid).State);
                Assert.Equal(33_334, Part(burn, shortVault.Uid).ShareReturnSats);

                // The dropped deposit confirms again and is buried: the share is refunded to the burner and given back on the lock.
                await Report(_btc.Mine(dropped));
                for (var i = 0; i < 6; i++) await Deposit(paid.Script, 10_000);
                await AdvanceTo(Looks(Tip + 1));
                var part = Part(burn, shortVault.Uid);
                Assert.True(part.ShareReturnedAtVfxHeight > 0);
                Assert.Equal(33_334, VBTCBridgeRefundState.Get(BtcWithdrawals.ShareRefundId(burn, shortVault.Uid))!.AmountSats);
                Assert.Equal(66_666, VBTCBridgeLockState.GetByLockId(shortLock)!.UnlockedAmountSats);
                Assert.Equal(fromTheHeight ? 33_334 : 0, BtcWithdrawals.ShareGivenBackSats(part));

                // Bitcoin drops the block that paid the part, and the coin it spent goes to another transaction.
                await Reorganise(settledAt - 1);
                part = Part(burn, shortVault.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, part.State);
                // Its transaction stays what it was, and so does what a fee raise of it would pay.
                Assert.Equal(66_666, BtcWithdrawals.PayableSats(part));
                Assert.Equal(66_666, part.Pins[0].DestinationSats + part.Pins[0].FeeSats);
                var voidedAt = _btc.Mine(Pay(new[] { new OutPoint(held, 0) }, (Elsewhere(), 199_000)));
                await Report(voidedAt);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, shortVault.Uid).State);

                var owed = fromTheHeight ? 66_666 : 100_000;
                if (itsVaultCanPayAgain)
                {
                    // Enough comes in to pay the part again: its new transaction pays what the part still owes.
                    await Deposit(shortVault.Script, 400_000);
                    await PastTheBurialAndTheWait();
                    part = Part(burn, shortVault.Uid);
                    Assert.Equal(VaultWithdrawalState.Pinned, part.State);
                    Assert.Equal(fromTheHeight ? 33_334 : 0, part.ShortfallShareSats); // the share given back, and none of the vault's now
                    var again = part.Pins[^1];
                    Assert.NotEqual(part.Pins[0].Txid, again.Txid);
                    Assert.Equal(owed, again.DestinationSats + again.FeeSats);
                    Assert.Null(VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(burn, shortVault.Uid)));
                }
                else
                {
                    // Its vault cannot pay it: it is refunded by rule, what it still owes.
                    await PastTheBurialAndTheWait();
                    part = Part(burn, shortVault.Uid);
                    Assert.Equal(VaultWithdrawalState.Void, part.State);
                    Assert.True(part.ExitRefundedAtVfxHeight > 0);
                    Assert.Equal(owed, VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(burn, shortVault.Uid))!.AmountSats);
                    Assert.Equal(0, VBTCBridgeLockState.GetByLockId(shortLock)!.UnlockedAmountSats);
                }
            }
            finally
            {
                Globals.VaultShortfallSharedFromStartHeight = priorShortfall;
                Globals.ExitShareGivenBackHeight = priorGivenBack;
                BtcAttestRules.ShareReturnBlocksOverride = null;
                ResetPartRefundGlobals();
            }
        }
    }
}
