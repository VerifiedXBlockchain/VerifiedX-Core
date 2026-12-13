using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VaultMadeWithinInputsHeight the outputs a Bitcoin transaction pays to a vault count as made by the vault only up to
    /// the value of the vault's coins it spent. A retired key's holders who spend one of its backing coins together with
    /// Bitcoin of their own, back to that key, no longer have the whole output credited as backing at a vault coin's depth:
    /// the output is past what the vault's coin carried in, so it is judged as a deposit to a retired key and backs nothing.
    /// A spend of the vault's coins worth less than they were (change, a sweep) is made by the vault and backs as before.
    /// Driven through VerifyTX and UpdateTreis (reports applied as blocks).
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private static VaultCoinRow OnlyCoinUnder(string vault, VaultDepositScriptRow key) =>
            Assert.Single(BtcAttestStore.CoinsOf(vault).Where(c => c.ScriptHex == key.ScriptHex
                && c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned));

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OutsideBitcoinMixedIntoARetiredKeysOutput_IsNotCreditedAsBacking_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.CoinBacksHeight, Globals.VaultMadeWithinInputsHeight);
            try
            {
                Globals.CoinBacksHeight = 1;
                Globals.VaultMadeWithinInputsHeight = fromTheHeight ? 1 : long.MaxValue;
                var (vault, old, _) = await ReKeyedWithCoinsUnderTheOldKey();
                var backing = OnlyCoinUnder(vault, old);
                Assert.Equal(200_000, backing.ValueSats);
                Assert.Equal(200_000, BtcVaultKeys.BackingSats(vault));

                // The old key's holders spend its backing coin and 1,000,000 sats of their own into one output to the old key.
                var outside = new NBitcoin.OutPoint(new NBitcoin.uint256(NBitcoin.RandomUtils.GetBytes(32)), 0);
                var (txid, vout) = (backing.Outpoint.Split(':')[0], uint.Parse(backing.Outpoint.Split(':')[1]));
                var mixed = Pay(new[] { new NBitcoin.OutPoint(NBitcoin.uint256.Parse(txid), vout), outside }, (ScriptOf(old), 1_199_000));
                await Report(_btc.Mine(mixed));

                var made = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(mixed.GetHash().ToString(), 0))!;
                Assert.Equal(1_199_000, BtcAttestStore.Total(vault).HeldSats);
                if (fromTheHeight)
                {
                    Assert.False(made.VaultMade);                          // past the 200,000 the vault's coin carried in
                    Assert.True(made.BacksNothing);                        // a deposit to a retired key
                    Assert.Equal(0, BtcVaultKeys.BackingSats(vault));
                }
                else
                {
                    Assert.True(made.VaultMade);
                    Assert.False(made.BacksNothing);
                    Assert.Equal(1_199_000, BtcVaultKeys.BackingSats(vault)); // all of it credited
                }
            }
            finally { (Globals.CoinBacksHeight, Globals.VaultMadeWithinInputsHeight) = prior; }
        }

        /// <summary>
        /// An output past what its vault coins carried is a deposit, and still waits for those coins: a young coin spent with
        /// Bitcoin from outside into an output whose own block credits little does not make the young coin's value spendable
        /// sooner than the coin was.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AYoungCoinSpentWithOutsideBitcoin_WaitsAsLongAsTheYoungCoin(bool fromTheHeight)
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultMadeWithinInputsHeight);
            try
            {
                (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1);
                Globals.VaultMadeWithinInputsHeight = fromTheHeight ? 1 : long.MaxValue;
                await Start();
                var vault = await CreateVault(H1 + 1);
                var other = await CreateVault(H1 + 2);
                const long OneBtc = 100_000_000;
                // 9 BTC to the vault in a block that credits 54 BTC to vaults: it waits 12 blocks.
                var big = Pay(null, (vault.Script, 9 * OneBtc), (other.Script, 45 * OneBtc));
                await Report(_btc.Mine(big));
                var young = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(big.GetHash().ToString(), 0))!;
                var youngFrom = BtcDepositMaturity.SpendableFrom(young);

                // Spent with half a bitcoin from outside into one output to the vault: its own block credits 9.5 BTC.
                var outside = new NBitcoin.OutPoint(new NBitcoin.uint256(NBitcoin.RandomUtils.GetBytes(32)), 0);
                var mixed = Pay(new[] { new NBitcoin.OutPoint(big.GetHash(), 0), outside }, (vault.Script, 9 * OneBtc + OneBtc / 2));
                await Report(_btc.Mine(mixed));
                var made = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(mixed.GetHash().ToString(), 0))!;

                Assert.Equal(!fromTheHeight, made.VaultMade);
                Assert.True(BtcDepositMaturity.SpendableFrom(made) >= youngFrom,
                    $"the output is spendable from {BtcDepositMaturity.SpendableFrom(made)}, the young coin it spent from {youngFrom}");
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultMadeWithinInputsHeight) = prior; }
        }

        [Fact]
        public async Task ARetiredKeysCoinSpentBackForLess_IsMadeByTheVault_AndBacks_FromTheHeight()
        {
            var prior = (Globals.CoinBacksHeight, Globals.VaultMadeWithinInputsHeight);
            try
            {
                Globals.CoinBacksHeight = 1;
                Globals.VaultMadeWithinInputsHeight = 1;
                var (vault, old, _) = await ReKeyedWithCoinsUnderTheOldKey();
                var backing = OnlyCoinUnder(vault, old);
                var (txid, vout) = (backing.Outpoint.Split(':')[0], uint.Parse(backing.Outpoint.Split(':')[1]));

                // Two outputs back to the vault, together less than the coin: both made by the vault, both backing.
                var spent = Pay(new[] { new NBitcoin.OutPoint(NBitcoin.uint256.Parse(txid), vout) }, (ScriptOf(old), 120_000), (ScriptOf(old), 79_000));
                await Report(_btc.Mine(spent));

                foreach (var i in new[] { 0, 1 })
                {
                    var made = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(spent.GetHash().ToString(), i))!;
                    Assert.True(made.VaultMade);
                    Assert.False(made.BacksNothing);
                }
                Assert.Equal(199_000, BtcVaultKeys.BackingSats(vault));
            }
            finally { (Globals.CoinBacksHeight, Globals.VaultMadeWithinInputsHeight) = prior; }
        }
    }
}
