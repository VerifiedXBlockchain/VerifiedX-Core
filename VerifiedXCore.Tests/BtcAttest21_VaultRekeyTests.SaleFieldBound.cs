using System.Threading.Tasks;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From NftSaleFieldBoundHeight a watched vault's sale start names its buyer as a valid address and carries a purchase
    /// key that is not blank, as every NFT's does: a blank key is kept as no key, so the cancel kept the buyer string on
    /// the vault's document for good. Below the height such a start is judged as before.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Fact]
        public async Task FromTheSaleFieldBound_AVaultSaleStartWithABlankKeyOrAnInvalidBuyer_IsRefused_AndAWalletsSaleIsNot()
        {
            var prior = Globals.NftSaleFieldBoundHeight;
            var priorDates = Globals.DataDatesAsTextHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                var buyer = NewKey();
                VfxTx Sell(string key, string nextOwner) => SignedBy(Minter, buyer.Address, TransactionType.NFT_SALE,
                    new { Function = "M_Sale_Start()", ContractUID = vault.Uid, NextOwner = nextOwner, SoldFor = 1M, KeySign = key, BidSignature = "manual" });
                var longBuyer = new string('x', 2_000);

                // Below the height: judged as before.
                Globals.NftSaleFieldBoundHeight = Tip + 2;
                var (ok, why) = await Verify(Sell("", longBuyer), Tip + 1);
                Assert.True(ok, why);
                (ok, why) = await Verify(Sell("", buyer.Address), Tip + 1);
                Assert.True(ok, why);

                // From the height: refused in a block and at admission (tip + 1).
                Globals.NftSaleFieldBoundHeight = Tip + 1;
                await Refused(Sell("", buyer.Address), "purchase key that is not blank");
                await Refused(Sell("AbCdEfGhIj1797120000", longBuyer), "names its buyer as a valid address");
                var (admitted, reason) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(Sell("", buyer.Address));
                Assert.False(admitted);
                Assert.Contains("purchase key that is not blank", reason);

                // A wallet's sale: a valid buyer and a short key.
                (ok, why) = await Verify(Sell("AbCdEfGhIj1797120000", buyer.Address), Tip + 1);
                Assert.True(ok, why);

                // A key that looks like a date: refused below the height as before (read as a date, not text), and text to
                // the bound from it, as the sale's validation and apply read it.
                Globals.DataDatesAsTextHeight = 0;
                Globals.NftSaleFieldBoundHeight = Tip + 2;
                Assert.Contains("its key as text", VerifiedXCore.Bitcoin.Attestation.BtcVaultLedger.SaleRefusal(Sell("2026-12-13T12:00:00Z", buyer.Address), Tip + 1));
                Globals.NftSaleFieldBoundHeight = Tip + 1;
                (ok, why) = await Verify(Sell("2026-12-13T12:00:00Z", buyer.Address), Tip + 1);
                Assert.True(ok, why);
            }
            finally { Globals.NftSaleFieldBoundHeight = prior; Globals.DataDatesAsTextHeight = priorDates; }
        }
    }
}
