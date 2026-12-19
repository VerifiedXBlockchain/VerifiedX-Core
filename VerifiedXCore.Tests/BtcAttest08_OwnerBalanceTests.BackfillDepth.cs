using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VaultAccountingV3Height a coin a backfill credits, in a Bitcoin block whose credits ask more than the usual depth,
    /// waits the most depth: the blocks after it were fixed without its credit, and the depth at credit looks back only,
    /// so registering the large deposit's vault late let both large deposits wait as one alone would. A backfill of a
    /// block whose credits ask only the usual depth waits as before.
    /// </summary>
    public partial class BtcAttest08_OwnerBalanceTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ALargeBackfilledCredit_WaitsTheMostDepth(bool rule)
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1);
            try
            {
                await Start();
                Globals.VaultAccountingV3Height = rule ? 1 : long.MaxValue;
                var a = await CreateVault(H1 + 1);
                var bAddress = NewTaprootAddress();
                var small = NewTaprootAddress();
                var h = _btc.Mine(Pay(ScriptOf(bAddress), 900 * Btc), Pay(ScriptOf(small), 1 * Btc));   // to addresses no vault has yet: nothing to report
                _btc.MineEmpty(3);
                var later = _btc.Mine(Pay(a.Script, 900 * Btc));                                     // to a watched vault, 4 blocks on
                await Report(later);
                var forward = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(later).Transactions[1].GetHash().ToString(), 0))!;
                Assert.True(forward.RequiredDepthAtCredit < BtcDepositMaturity.MostRequired);         // fixed without the earlier credit

                var b = await CreateVault(Tip + 1, bAddress);
                await Apply(Tip + 1, Signed(Assert.Single(BtcBlockScanner.BuildBackfill(_btc.Block(h), h, b.Uid, 0))));
                var backfilled = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(h).Transactions[1].GetHash().ToString(), 0))!;
                Assert.Equal(rule ? BtcDepositMaturity.MostRequired : forward.RequiredDepthAtCredit, backfilled.RequiredDepthAtCredit);

                // A backfill of a block whose credits ask only the usual depth waits as before.
                var c = await CreateVault(Tip + 1, small);
                var smallBlock = _btc.Mine(Pay(ScriptOf(small), 1 * Btc));
                _btc.MineEmpty(1);
                await Apply(Tip + 1, Signed(Assert.Single(BtcBlockScanner.BuildBackfill(_btc.Block(smallBlock), smallBlock, c.Uid, 0))));
                var plain = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(smallBlock).Transactions[1].GetHash().ToString(), 0));
                if (plain != null) Assert.Equal(BtcDepositMaturity.DepthAtCredit(smallBlock, x => BtcDepositMaturity.BlockCreditSats(x)), plain.RequiredDepthAtCredit);
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height) = prior; }
        }
    }
}
