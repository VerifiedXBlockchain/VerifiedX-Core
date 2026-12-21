using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From ReportV3RemainderRulesHeight a deposit backs its vault's vBTC only when it is worth more than its input at the
    /// most an exit part bears (160 sat/vB: more than 9,200 sats). A coin just above the sweep rate's floor counted at its
    /// face value though it could not pay its own input at the rates exits are raised to, so the vBTC it backed could not all
    /// be redeemed. A smaller deposit is held and backs nothing, and the owner cannot spend it; below the height it backs.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ADepositBacksOnlyWhenItCanPayItsInputAtTheExitCeiling(bool rule)
        {
            var prior = (Globals.CoinBacksHeight, Globals.ReportV3RemainderRulesHeight);
            Globals.CoinBacksHeight = 1;
            Globals.ReportV3RemainderRulesHeight = rule ? 1 : long.MaxValue;
            try
            {
                await Start();
                Assert.Equal(rule ? 160 : BtcWithdrawals.SweepFeeRate, BtcVaultKeys.BackingFeeRate(Tip + 1));
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 9_000);
                await Deposit(vault.Script, 9_300);
                Assert.Equal(18_300, BtcAttestStore.Total(vault.Uid).HeldSats);
                Assert.Equal(rule ? 9_000 : 0, BtcVaultKeys.UnbackedSats(vault.Uid));
                Assert.Equal(rule ? 9_300 : 18_300, BtcVaultKeys.BackingSats(vault.Uid));

                // An owner's transfer of all it holds is refused in a block from the height; of the backing part, taken.
                var holder = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
                Transaction VfxTxOf(decimal amount) => SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                    new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = amount });
                Assert.Equal(!rule, (await Verify(VfxTxOf(0.00018300M), Tip + 1)).Ok);
                var (ok, why) = await Verify(VfxTxOf(0.00009300M), Tip + 1);
                Assert.True(ok, why);
            }
            finally { (Globals.CoinBacksHeight, Globals.ReportV3RemainderRulesHeight) = prior; }
        }

        /// <summary>
        /// From BackingFourInputsHeight a deposit backs only when it is worth its input four times over at the most an exit
        /// part bears (more than 36,800 sats): coins just above the 160 sat/vB floor could pay no exit part's fee. Below the
        /// height both back, as above.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ADepositBacksOnlyWhenWorthItsInputFourTimesOver(bool rule)
        {
            var prior = (Globals.CoinBacksHeight, Globals.ReportV3RemainderRulesHeight, Globals.BackingFourInputsHeight);
            Globals.CoinBacksHeight = 1;
            Globals.ReportV3RemainderRulesHeight = 1;
            Globals.BackingFourInputsHeight = rule ? 1 : long.MaxValue;
            try
            {
                await Start();
                Assert.Equal(rule ? 640 : 160, BtcVaultKeys.BackingFeeRate(Tip + 1));
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 30_000);
                await Deposit(vault.Script, 40_000);
                Assert.Equal(70_000, BtcAttestStore.Total(vault.Uid).HeldSats);
                Assert.Equal(rule ? 30_000 : 0, BtcVaultKeys.UnbackedSats(vault.Uid));
                Assert.Equal(rule ? 40_000 : 70_000, BtcVaultKeys.BackingSats(vault.Uid));
            }
            finally { (Globals.CoinBacksHeight, Globals.ReportV3RemainderRulesHeight, Globals.BackingFourInputsHeight) = prior; }
        }

        /// <summary>
        /// From the same height the change a withdrawal leaves backs only when it too can pay its input at the exit ceiling: a
        /// few hundred sats of change counted at face value, as CS's dust deposits did. Below the height it backs, as before.
        /// Larger change backs either way.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_AWithdrawalsSmallChange_BacksOnlyWhenItCanPayItsInput(bool rule)
        {
            var prior = (Globals.CoinBacksHeight, Globals.ReportV3RemainderRulesHeight);
            Globals.CoinBacksHeight = 1;
            Globals.ReportV3RemainderRulesHeight = rule ? 1 : long.MaxValue;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 30_000);
                Assert.Equal(0, BtcVaultKeys.UnbackedSats(vault.Uid));
                var request = await Mine(Request(vault.Uid, 0.00029M));                  // leaves about a thousand sats of change
                var pin = Assert.Single(Row(request, vault.Uid).Pins);
                Assert.InRange(pin.ChangeSats, 547, 9_199);
                await SignAndConfirm(pin);
                Assert.Equal(rule ? pin.ChangeSats : 0, BtcVaultKeys.UnbackedSats(vault.Uid));

                // A withdrawal leaving large change: it backs either way.
                var big = await CreateVault(Tip + 1, keyHolders: Signers);
                await Deposit(big.Script, 100_000);
                var bigRequest = await Mine(Request(big.Uid, 0.0005M));
                var bigPin = Assert.Single(Row(bigRequest, big.Uid).Pins);
                Assert.True(bigPin.ChangeSats > 9_200);
                await SignAndConfirm(bigPin);
                Assert.Equal(0, BtcVaultKeys.UnbackedSats(big.Uid));
            }
            finally { (Globals.CoinBacksHeight, Globals.ReportV3RemainderRulesHeight) = prior; }
        }
    }
}
