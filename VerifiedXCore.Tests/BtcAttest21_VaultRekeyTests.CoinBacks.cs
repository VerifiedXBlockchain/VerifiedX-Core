using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CoinBacksHeight a coin backs its vault's vBTC only when the vault can spend it (BtcVaultKeys.Backs): a payment to
    /// a key already replaced backs nothing until its sweep brings it to the current key, a payment worth no more than its
    /// input at the sweep rate backs nothing, and such a coin under a stranded key no longer stops the vault's bridge locks.
    /// Coins the vault made (change, sweeps) back as before. Below the height nothing changes.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private static NBitcoin.Script ScriptOf(VaultDepositScriptRow key) => NBitcoin.Script.FromHex(key.ScriptHex);

        private async Task ConfirmEverySweep(string vault)
        {
            foreach (var sweep in BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned).Where(w => w.IsSweep).ToList())
                await SignAndConfirm(sweep.Pins.Last(p => !p.Dead));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APaymentToAReplacedKey_BacksNothingUntilItsSweep_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.CoinBacksHeight;
            try
            {
                Globals.CoinBacksHeight = fromTheHeight ? 1 : long.MaxValue;
                var (vault, old, _) = await ReKeyedWithCoinsUnderTheOldKey();
                Assert.Equal(200_000, BtcVaultKeys.BackingSats(vault));

                await Deposit(ScriptOf(old), 100_000);
                Assert.Equal(300_000, BtcAttestStore.Total(vault).HeldSats);
                Assert.Equal(fromTheHeight ? 200_000 : 300_000, BtcVaultKeys.BackingSats(vault));
                Assert.Equal(fromTheHeight ? 100_000 : 0, BtcVaultKeys.UnbackedSats(vault));

                // Once swept to the current key it backs: what the vault holds and what backs its vBTC agree again.
                await ConfirmEverySweep(vault);
                Assert.Equal(0, BtcVaultKeys.UnbackedSats(vault));
                Assert.Equal(BtcAttestStore.Total(vault).HeldSats, BtcVaultKeys.BackingSats(vault));
                Assert.True(BtcVaultKeys.BackingSats(vault) > 290_000);
            }
            finally { Globals.CoinBacksHeight = prior; }
        }

        /// <summary>
        /// A coin that backed nothing does not come to back by being spent: the replaced key's holders paying it back to their
        /// own key make a coin of the vault (its transaction spent one), still under a key the current one cannot sign for.
        /// </summary>
        [Fact]
        public async Task APaymentToAReplacedKey_SpentBackToThatKey_StillBacksNothing()
        {
            var prior = Globals.CoinBacksHeight;
            try
            {
                Globals.CoinBacksHeight = 1;
                var (vault, old, _) = await ReKeyedWithCoinsUnderTheOldKey();
                var paid = await Deposit(ScriptOf(old), 100_000);
                var again = Pay(new[] { new NBitcoin.OutPoint(paid.GetHash(), 0) }, (ScriptOf(old), 99_000));
                await Report(_btc.Mine(again));

                var coin = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(again.GetHash().ToString(), 0))!;
                Assert.True(coin.VaultMade);
                Assert.True(coin.BacksNothing);
                Assert.Equal(200_000 + 99_000, BtcAttestStore.Total(vault).HeldSats);
                Assert.Equal(200_000, BtcVaultKeys.BackingSats(vault));
                Assert.Equal(99_000, BtcVaultKeys.UnbackedSats(vault));
            }
            finally { Globals.CoinBacksHeight = prior; }
        }

        /// <summary>
        /// Two payments of one vault in the same Bitcoin block, each with several outputs: what one of them spent decides for
        /// its own outputs only, whichever comes first.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PaymentsOfOneBlock_EachBackByWhatTheySpentThemselves(bool backingFirst)
        {
            var prior = Globals.CoinBacksHeight;
            try
            {
                Globals.CoinBacksHeight = 1;
                var (vault, old, _) = await ReKeyedWithCoinsUnderTheOldKey();
                var backing = BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().Single(c => c.SmartContractUID == vault);
                Assert.Equal((200_000, false), (backing.ValueSats, backing.BacksNothing));
                var paid = await Deposit(ScriptOf(old), 100_000);

                var ofBacking = Pay(new[] { new NBitcoin.OutPoint(NBitcoin.uint256.Parse(backing.Outpoint[..64]), uint.Parse(backing.Outpoint[65..])) },
                    (ScriptOf(old), 70_000), (ScriptOf(old), 60_000), (ScriptOf(old), 50_000));
                var ofNone = Pay(new[] { new NBitcoin.OutPoint(paid.GetHash(), 0) }, (ScriptOf(old), 48_000), (ScriptOf(old), 47_000));
                await Report(_btc.Mine(backingFirst ? new[] { ofBacking, ofNone } : new[] { ofNone, ofBacking }));

                VaultCoinRow Made(NBitcoin.Transaction by, int output) => BtcAttestStore.Coin(BtcAttestStore.OutpointKey(by.GetHash().ToString(), output))!;
                Assert.All(Enumerable.Range(0, 3), i => Assert.Equal((true, false), (Made(ofBacking, i).VaultMade, Made(ofBacking, i).BacksNothing)));
                Assert.All(Enumerable.Range(0, 2), i => Assert.Equal((true, true), (Made(ofNone, i).VaultMade, Made(ofNone, i).BacksNothing)));
                Assert.Equal((180_000, 95_000), (BtcVaultKeys.BackingSats(vault), BtcVaultKeys.UnbackedSats(vault)));
            }
            finally { Globals.CoinBacksHeight = prior; }
        }

        /// <summary>One payment spends coins of two vaults and pays both: what it spent of one vault decides for that vault's outputs only.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OnePaymentOfTwoVaults_BacksEachByWhatItSpentOfThatVault(bool backingFirst)
        {
            var prior = Globals.CoinBacksHeight;
            try
            {
                Globals.CoinBacksHeight = 1;
                var (vault, old, stillHere) = await ReKeyedWithCoinsUnderTheOldKey();
                var other = await CreateVault(Tip + 1, keyHolders: stillHere);
                var backing = await Deposit(other.Script, 100_000);
                var none = await Deposit(ScriptOf(old), 100_000);

                var toOther = new[] { (other.Script, 49_000L), (other.Script, 48_000L) };
                var toOld = new[] { (ScriptOf(old), 47_000L), (ScriptOf(old), 46_000L) };
                var payment = Pay(new[] { new NBitcoin.OutPoint(backing.GetHash(), 0), new NBitcoin.OutPoint(none.GetHash(), 0) },
                    (backingFirst ? toOther.Concat(toOld) : toOld.Concat(toOther)).ToArray());
                await Report(_btc.Mine(payment));

                var made = Enumerable.Range(0, 4).Select(i => BtcAttestStore.Coin(BtcAttestStore.OutpointKey(payment.GetHash().ToString(), i))!).ToList();
                Assert.All(made, coin => Assert.True(coin.VaultMade));
                Assert.Equal(2, made.Count(coin => coin.SmartContractUID == other.Uid));
                Assert.All(made, coin => Assert.Equal(coin.SmartContractUID == vault, coin.BacksNothing));
                Assert.Equal((97_000, 0), (BtcVaultKeys.BackingSats(other.Uid), BtcVaultKeys.UnbackedSats(other.Uid)));
                Assert.Equal((200_000, 93_000), (BtcVaultKeys.BackingSats(vault), BtcVaultKeys.UnbackedSats(vault)));
            }
            finally { Globals.CoinBacksHeight = prior; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ADustCoinUnderAStrandedKey_DoesNotStopTheVaultsLocks_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.CoinBacksHeight, Globals.RetiredKeyHealthHeight);
            try
            {
                Globals.CoinBacksHeight = fromTheHeight ? 1 : long.MaxValue;
                var (vault, old, stillHere) = await ReKeyedWithCoinsUnderTheOldKey();
                await ConfirmEverySweep(vault);
                Assert.Equal(0, BtcVaultKeys.HeldUnder(BtcAttestStore.ScriptRow(old.ScriptHex)!));
                Globals.RetiredKeyHealthHeight = Tip + 1;

                await Deposit(ScriptOf(old), 330);                       // the smallest standard Taproot output
                await ToNextEpoch(stillHere.Take(2), leaving: stillHere.Skip(2));
                Assert.True(BtcAttestStore.ScriptRow(old.ScriptHex)!.StrandedSinceVfxHeight > 0);
                Assert.Equal(330, BtcVaultKeys.StrandedSats(vault));

                if (fromTheHeight)
                    Assert.Null(BtcVaultKeys.StrandedLockRefusal(vault, Tip + 1));
                else
                {
                    Assert.Contains("retired key", BtcVaultKeys.StrandedLockRefusal(vault, Tip + 1) ?? "");
                    // Credited before the rule, it stops no lock judged from the rule on: no sweep takes it, so it would for good.
                    Globals.CoinBacksHeight = Tip + 1;
                    Assert.Null(BtcVaultKeys.StrandedLockRefusal(vault, Tip + 1));
                }
                Assert.Equal(BtcAttestStore.Total(vault).HeldSats - 330, BtcVaultKeys.BackingSats(vault));
            }
            finally { (Globals.CoinBacksHeight, Globals.RetiredKeyHealthHeight) = prior; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ADepositWorthNoMoreThanItsInput_BacksNothing_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.CoinBacksHeight;
            try
            {
                Globals.CoinBacksHeight = fromTheHeight ? 1 : long.MaxValue;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                await Deposit(vault.Script, 575);                        // 57.5 vB at the sweep rate of 10 sat/vB
                await Deposit(vault.Script, 576);
                Assert.Equal(200_000 + 575 + 576, BtcAttestStore.Total(vault.Uid).HeldSats);
                Assert.Equal(fromTheHeight ? 200_576 : 201_151, BtcVaultKeys.BackingSats(vault.Uid));
                Assert.Equal((fromTheHeight ? 200_576 : 201_151) / 100_000_000M, BtcAttestBalance.DepositBtc(vault.Uid));
            }
            finally { Globals.CoinBacksHeight = prior; }
        }
    }
}
