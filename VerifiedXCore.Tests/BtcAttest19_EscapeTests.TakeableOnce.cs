using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The coins a withdrawal paying more may take from one that stopped moving are read once per vault for every fee
    /// rate the block's requests ask at: a block's requests are judged in one pass, and a vault's pinned withdrawals are
    /// read again only once something was written. Read per rate, requests at many rates each read them all.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public async Task ABlocksRequestsAtManyRates_ReadTheVaultsPinnedWithdrawalsOncePerChange()
        {
            var (vault, deposit, slow) = await VaultHeldByASlowWithdrawal();
            var slowPin = Row(slow, vault.Uid).Pins[0];
            await AdvanceTo(slowPin.PinnedAtVfxHeight + Stuck - 1);

            var requests = new[] { 10, 20, 30, 40 }.Select(rate => Request(vault.Uid, 0.0001M, feeRate: rate)).ToArray();
            var height = Tip + 1;
            foreach (var tx in requests)
            {
                var (ok, why) = await Verify(tx, height);
                Assert.True(ok, why);
            }
            var before = BtcWithdrawals.PinnedSetReads;
            await Apply(height, requests);
            // The highest rate is fixed on the stuck one's coin; the other three, now facing a coin held by one still moving,
            // use what was read, less that coin: one read in all.
            Assert.Equal(1, BtcWithdrawals.PinnedSetReads - before);

            var taker = Row(requests[3], vault.Uid);
            Assert.Equal(VaultWithdrawalState.Pinned, taker.State);
            Assert.Equal(new[] { Outpoint(deposit, 0) }, Assert.Single(taker.Pins).Inputs);
            Assert.All(requests.Take(3), r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
            Assert.Equal(new[] { taker.Ref }, Coin(deposit, 0).AlsoPinnedTo);
            await AssertBacked(vault.Uid, _holder);
        }
    }
}
