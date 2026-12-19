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
    }
}
