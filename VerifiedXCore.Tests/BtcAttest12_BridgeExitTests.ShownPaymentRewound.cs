using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// #654: a voided exit part is fixed again on other coins; a rewind drops the spend that voided it and its earlier
    /// transaction confirms on the new branch, settling it. That settlement did not write the part onto the coin the
    /// transaction spent, and a rewind finds what to open again through those coins. A second rewind dropping that
    /// transaction too brought the coin back as held while the part stayed settled: the vault counted the same Bitcoin as
    /// held and as paid out. From ShownPaymentHoldsItsCoinsHeight the part holds its payment's coins first.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private readonly long _priorShownPaymentHolds = Globals.ShownPaymentHoldsItsCoinsHeight;

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APartSettledByItsEarlierTransaction_IsOpenAgain_WhenASecondRewindDropsThatTransaction(bool fromTheHeight)
        {
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            Globals.ShownPaymentHoldsItsCoinsHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var other = await CreateVault(H1 + 2);
                await Deposit(vault.Script, 1_000_000);
                var otherDeposit = await Deposit(other.Script, 1_000_000);
                await Deposit(other.Script, 1_000_000);                                   // the coin it is fixed again on
                var lockId = await Lock(vault.Uid, 0.004M);
                var otherLock = await Lock(other.Uid, 0.004M);
                var burn = NewBurn();
                await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M), (otherLock, other.Uid, 0.004M)));
                await SignAndConfirm(Part(burn, vault.Uid).Pins[0]);
                var first = Part(burn, other.Uid).Pins[0];

                // 1-2: a foreign spend voids the part, and once it is buried the part is fixed again on another coin.
                var at = _btc.Mine(Pay(new[] { new NBitcoin.OutPoint(otherDeposit, 0) }, (Elsewhere(), 20_000), (Elsewhere(), 979_000)));
                await Report(at);
                await Deposit(other.Script, 50_000);
                Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, other.Uid).State);
                // 3: a rewind drops the foreign spend, and the part's first transaction confirms on the new branch.
                await Reorganise(at - 1);
                var beforeFirst = _btc.Tip;
                await SignAndConfirm(first);
                var part = Part(burn, other.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, part.State);
                Assert.Equal(first.Txid, part.SettledTxid);
                Assert.True(Record(burn).IsComplete);
                Assert.Equal(400_000, BtcAttestStore.Total(other.Uid).SettledExitSats);
                var spent = Assert.Single(first.Inputs);

                // 4: a second rewind drops that transaction too.
                await Reorganise(beforeFirst);
                part = Part(burn, other.Uid);
                if (fromTheHeight)
                {
                    Assert.Equal(VaultWithdrawalState.Pinned, part.State);                 // to be paid again, by the same transaction
                    Assert.Null(part.SettledTxid);
                    Assert.False(Record(burn).IsComplete);
                    Assert.Equal(0, BtcAttestStore.Total(other.Uid).SettledExitSats);
                    var coin = BtcAttestStore.Coin(spent)!;
                    Assert.Equal(VaultCoinStatus.Pinned, coin.Status);                     // held for it, not free for anything else
                    Assert.Equal(part.Ref, coin.PinnedToRef);
                }
                else
                {
                    // The coin is back and counts as held, and the part stays paid: the same Bitcoin counted twice.
                    Assert.Equal(VaultWithdrawalState.Settled, part.State);
                    Assert.Equal(400_000, BtcAttestStore.Total(other.Uid).SettledExitSats);
                    Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin(spent)!.Status);
                }
            }
            finally { Globals.ShownPaymentHoldsItsCoinsHeight = _priorShownPaymentHolds; }
        }
    }
}
