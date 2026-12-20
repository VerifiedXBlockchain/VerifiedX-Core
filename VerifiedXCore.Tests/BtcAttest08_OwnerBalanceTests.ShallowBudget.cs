using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From ReportV3RemainderRulesHeight each Bitcoin block has a shallow budget of the usual tier (10 BTC): its coins, smallest
    /// first, take the usual depth while what they hold stays within it, so a 1,000 BTC deposit to one vault no longer makes the
    /// ordinary deposits beside it wait a day. What does not fit waits by the block's credits, as before, and a later part of the
    /// block's report does not raise a coin that took the budget. No more than 10 BTC of a block is spendable at the usual depth,
    /// as for an ordinary block, so splitting a deposit gains nothing. Below the height every coin waits by the block.
    /// </summary>
    public partial class BtcAttest08_OwnerBalanceTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_OrdinaryDepositsBesideALargeOne_TakeTheUsualDepth_WithinTheBlocksShallowBudget(bool rule)
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultFiguresHeight, Globals.ReportV3RemainderRulesHeight);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultFiguresHeight) = (1, 1, 1);
            try
            {
                await Start();
                Globals.ReportV3RemainderRulesHeight = rule ? 1 : long.MaxValue;
                var whale = await CreateVault(H1 + 1);
                var ordinary = await CreateVault(Tip + 1);
                var other = await CreateVault(Tip + 1);
                VaultFigures.OnBlockStart(Tip + 1);
                var h = _btc.Mine(
                    Pay(whale.Script, 1_000 * Btc),
                    Pay(ordinary.Script, Btc / 2),
                    Pay(ordinary.Script, 3 * Btc),
                    Pay(other.Script, 8 * Btc));                                 // 3.5 BTC taken: 8 no longer fits the 10
                await Report(h);

                VaultCoinRow CoinOf(int tx) => BtcAttestStore.Coin(BtcAttestStore.OutpointKey(_btc.Block(h).Transactions[tx].GetHash().ToString(), 0))!;
                var (big, half, three, eight) = (CoinOf(1), CoinOf(2), CoinOf(3), CoinOf(4));
                var byBlock = BtcDepositMaturity.MostRequired;                    // over 1,000 BTC in the block
                Assert.Equal(byBlock, big.RequiredDepthAtCredit);
                Assert.Equal(byBlock, eight.RequiredDepthAtCredit);
                Assert.Equal(rule ? BtcAttestRules.Depth : byBlock, half.RequiredDepthAtCredit);
                Assert.Equal(rule ? BtcAttestRules.Depth : byBlock, three.RequiredDepthAtCredit);
                Assert.Equal(rule, half.ShallowBudget == true && three.ShallowBudget == true);
                Assert.Null(big.ShallowBudget);                                   // not written: a row reads as before the height
                Assert.Null(eight.ShallowBudget);
                Assert.Equal(rule ? 3 * Btc + Btc / 2 : 0, VaultFigures.ShallowSats(h) ?? 0);

                // A rewind that orphans a coin gives its share of the budget back, and the coin confirmed again takes it again.
                if (rule)
                {
                    var orphaned = BtcAttestStore.Coin(three.Outpoint)!;
                    var copy = BtcAttestStore.Coin(three.Outpoint)!;
                    copy.Status = VaultCoinStatus.Orphaned;
                    BtcAttestStore.SaveCoin(copy, orphaned);
                    Assert.Equal(Btc / 2, VaultFigures.ShallowSats(h));
                    var back = BtcAttestStore.Coin(three.Outpoint)!;
                    var again = BtcAttestStore.Coin(three.Outpoint)!;
                    again.Status = VaultCoinStatus.Unspent;
                    BtcAttestStore.SaveCoin(again, back);
                    Assert.Equal(3 * Btc + Btc / 2, VaultFigures.ShallowSats(h));
                }
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultFiguresHeight, Globals.ReportV3RemainderRulesHeight) = prior; }
        }
    }
}
