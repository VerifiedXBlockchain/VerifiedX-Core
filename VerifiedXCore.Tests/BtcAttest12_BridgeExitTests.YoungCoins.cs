using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest12_BridgeExitTests
    {
        private const long OneBtc = 100_000_000L;

        /// <summary>
        /// A block too large for one report comes in parts. From DepthAtCreditHeight its coins' depth is fixed from the whole
        /// block: 60 BTC in each of two parts is 120 BTC, which asks 36 blocks. The first part's coin, fixed at 12 alone, is
        /// raised when the second part comes (it is not spendable before the block's last part is applied). Below the height
        /// no depth is fixed, and the block's whole credit is read.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABlockReportedInParts_FixesItsCoinsDepthFromTheWholeBlock(bool fromTheHeight)
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, fromTheHeight ? 1 : long.MaxValue);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var (one, two) = (Bulky(null, vault.Script, 60 * OneBtc), Bulky(null, vault.Script, 60 * OneBtc));
                var at = _btc.Mine(one, two);
                _btc.MineEmpty(BtcAttestRules.Depth);
                var meta = BtcAttestStore.GetMeta()!;
                var parts = BtcBlockScanner.BuildForward(_btc.Block(at), at, _btc.HeaderHexes(meta.TipHeight + 1, at + BtcAttestRules.Depth), BtcAttestRules.EpochOf(Tip + 1));
                Assert.Equal(2, parts.Count);
                VaultCoinRow CoinOf(NBitcoin.Transaction tx) => BtcAttestStore.Coin(BtcAttestStore.OutpointKey(tx.GetHash().ToString(), 0))!;

                await Apply(Tip + 1, Signed(parts[0]));
                Assert.Equal(fromTheHeight ? 12 : 0, CoinOf(one).RequiredDepthAtCredit);
                Assert.False(BtcDepositMaturity.Mature(CoinOf(one), BtcAttestStore.GetMeta()));    // not before its block's last part

                await Apply(Tip + 1, Signed(parts[1]));
                Assert.Equal(fromTheHeight ? 36 : 0, CoinOf(one).RequiredDepthAtCredit);
                Assert.Equal(fromTheHeight ? 36 : 0, CoinOf(two).RequiredDepthAtCredit);
                Assert.Equal(36, BtcDepositMaturity.RequiredDepth(CoinOf(one)));
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = prior; }
        }

        /// <summary>
        /// From DepthAtCreditHeight an exit part whose vault has only a young coin free waits; the coin matures with Bitcoin's
        /// height, with no coin of that vault moving, and the next look of the rule fixes the part on it.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AnExitPartWaitingOnAYoungCoin_IsFixedOnceItMatures()
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var other = await CreateVault(H1 + 2);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                var young = await Deposit(vault.Script, 50 * OneBtc);                    // 12 blocks deep before its owner or a payment may use it
                var youngCoin = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(young.GetHash().ToString(), 0))!;
                Assert.False(BtcDepositMaturity.Mature(youngCoin, BtcAttestStore.GetMeta()));
                var request = await Mine(Request(vault.Uid, 0.005M));                     // holds the vault's only mature coin
                Assert.Equal(VaultWithdrawalState.Pinned, WithdrawalRow(request, vault.Uid).State);

                var burn = NewBurn();
                await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault.Uid).State);

                while (!BtcDepositMaturity.Mature(BtcAttestStore.Coin(youngCoin.Outpoint)!, BtcAttestStore.GetMeta()))
                    await Deposit(other.Script, 1_000);                                   // Bitcoin moves on; this vault's coins do not
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault.Uid).State);
                long Looks(long from) => from % BtcAttestRules.TakeRetryBlocks == 0 ? from : from + BtcAttestRules.TakeRetryBlocks - from % BtcAttestRules.TakeRetryBlocks;
                await AdvanceTo(Looks(Tip + 1));
                var part = Part(burn, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, part.State);
                Assert.Contains(youngCoin.Outpoint, part.Pins.Last(p => !p.Dead).Inputs);
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = prior; }
        }
    }
}
