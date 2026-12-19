using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VaultAccountingV3Height the fees a vault's sweeps will pay are kept back from its owner's figure at the most a
    /// sweep can be fixed or raised to (BtcWithdrawals.SweepMaxFeeRate): kept back at the floor, a sweep fixed or raised
    /// above it took the difference from the holders after the owner had spent it. Block validation judges an owner's
    /// transfer by the same figure.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ASweepsFeeIsKeptBackAtTheCeiling(bool rule)
        {
            var prior = (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height);
            Globals.VaultFeesBookedHeight = 1;
            Globals.VaultAccountingV3Height = rule ? 1 : long.MaxValue;
            try
            {
                var (vault, _, _, _) = await DueWithCeremonies(1);
                var kept = BtcCanonicalWithdrawal.VSize(1) * (rule ? BtcWithdrawals.SweepMaxFeeRate : BtcWithdrawals.SweepFeeRate);
                Assert.Equal(kept, BtcWithdrawals.SweepFeesAhead(vault, null, Tip + 1));
                var spendable = 0.002M - kept / 100_000_000M;
                Assert.Equal(spendable, await Spendable(vault, Minter));

                // An owner's transfer of more than that is refused in a block; of that much, taken.
                var holder = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
                VerifiedXCore.Models.Transaction VfxTxOf(decimal amount) => SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                    new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = amount });
                Assert.False((await Verify(VfxTxOf(spendable + 0.00000001M), Tip + 1)).Ok);
                var (ok, why) = await Verify(VfxTxOf(spendable), Tip + 1);
                Assert.True(ok, why);
            }
            finally { (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height) = prior; }
        }
    }
}
