using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A waiting transaction that every block refuses for what the state now says (its name or shop was registered by another, the sale
    /// it completes was cancelled) counts for nothing against its sender's next one, on the raw route as at a peer. The Recover() past
    /// its time is in ReserveRecoverGivesWayTests.
    /// </summary>
    public partial class RawSendWaitingOverspendTests
    {
        private Transaction Register(string name, long nonce) => Signed(TransactionType.ADNR, Globals.ADNRRequiredRBX, nonce, new { Function = "AdnrCreate()", Name = name }, "Adnr_Base");

        /// <summary>The same by the other account, for a block this node did not see waiting.</summary>
        private Transaction ByOther(TransactionType type, object data, decimal amount, string to)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _other.Address, ToAddress = to, Amount = amount, Fee = 0.0001M, Nonce = 0,
                TransactionType = type, Data = JsonConvert.SerializeObject(data),
            };
            tx.Build();
            return tx;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWaitingNameRegistration_WhoseNameAnotherRegistered_KeepsNeitherAPaymentNorAnotherNameOut(bool nextIsAName)
        {
            await Waits(Register("foo", 0));
            BalanceIsNow(7M);
            var next = nextIsAName ? Register("bar", 1) : Pay(4M, 1);
            Assert.False(await APeerTakes(next)); // while the registration can still be mined

            await Mined(ByOther(TransactionType.ADNR, new { Function = "AdnrCreate()", Name = "foo" }, Globals.ADNRRequiredRBX, "Adnr_Base"));

            await IsSentAndAPeerTakesIt(next);
        }

        /// <summary>What still can be mined counts as before: a second registration of an address waits for the first.</summary>
        [Fact]
        public async Task AWaitingNameRegistration_WhoseNameIsFree_StillKeepsAnotherOut()
        {
            await Waits(Register("foo", 0));
            await Mined(ByOther(TransactionType.ADNR, new { Function = "AdnrCreate()", Name = "baz" }, Globals.ADNRRequiredRBX, "Adnr_Base"));

            Assert.False(await APeerTakes(Register("bar", 1)));
            Assert.True(await APeerTakes(Pay(4M, 1)));
        }

        [Fact]
        public async Task AWaitingShopRegistration_WhoseUrlAnotherTook_KeepsNoPaymentOut()
        {
            var waiting = Signed(TransactionType.DSTR, Globals.DecShopRequiredRBX, 0,
                new { Function = "DecShopCreate()", DecShop = new { DecShopURL = "vfx://foo", Name = "foo" } }, "DecShop_Base");
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(waiting, TransactionData.GetPool(), out var why), why);
            BalanceIsNow(12M);
            var next = Pay(4M, 1);
            Assert.False(await APeerTakes(next));

            DecShop.DecShopTreiDb()!.InsertSafe(new DecShop { DecShopURL = "vfx://foo", OwnerAddress = _other.Address, Name = "foo", UniqueId = "u1" });
            await Mined();

            await IsSentAndAPeerTakesIt(next);
        }

        private const string Listed = "8f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f:1790500004";

        /// <summary>The purchase of <see cref="Listed"/> for 80, as the wallet builds one without royalties.</summary>
        private Transaction Purchase(long nonce, string key = "key-1")
        {
            var payment = Signed(TransactionType.NFT_SALE, 80M, nonce, new { Function = "M_Sale_Complete()", ContractUID = Listed, Royalty = false, TXNum = "1/1" });
            return Signed(TransactionType.NFT_SALE, 0M, nonce,
                new { Function = "M_Sale_Complete()", ContractUID = Listed, Royalty = false, Transactions = new List<Transaction> { payment }, KeySign = key });
        }

        private void List(string to, string? key = null)
        {
            SmartContractStateTrei.DeleteSmartContract(new SmartContractStateTrei { SmartContractUID = Listed });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Listed, ContractData = VbtcTestContracts.PlainNftContractData, MinterAddress = _other.Address, OwnerAddress = _other.Address,
                NextOwner = to, IsLocked = true, PurchaseAmount = 80M, SaleKey = key,
            });
        }

        [Fact]
        public async Task AWaitingPurchase_WhoseSaleWasCancelled_KeepsNoPaymentOut()
        {
            List(_sender.Address);
            var purchase = Purchase(0);
            var (ok, why) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(purchase);
            Assert.True(ok, why);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(purchase, TransactionData.GetPool(), out why), why); // as it comes from a peer
            var next = Pay(50M, 1); // of 120
            Assert.False(await APeerTakes(next));
            Assert.Contains("already a TX for this smart contract", (await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(Purchase(2))).Item2);

            await Mined(ByOther(TransactionType.NFT_SALE, new { Function = "Sale_Cancel()", ContractUID = Listed, KeySign = "key-1" }, 0M, _other.Address));

            await IsSentAndAPeerTakesIt(next);
        }

        /// <summary>Listed to the same buyer again, under a new key: the purchase of the cancelled listing is no reason against the new one.</summary>
        [Fact]
        public async Task AWaitingPurchaseOfACancelledListing_DoesNotKeepThePurchaseOfTheNextListingOut()
        {
            var prior = Globals.SaleListingKeyHeight;
            Globals.SaleListingKeyHeight = 1;
            try
            {
                List(_sender.Address, "key-1");
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Purchase(0), TransactionData.GetPool(), out var why), why);
                Assert.False(await APeerTakes(Purchase(1)));

                List(_sender.Address, "key-2");
                await Mined();

                Assert.True(await APeerTakes(Purchase(1, "key-2")));
            }
            finally { Globals.SaleListingKeyHeight = prior; }
        }
    }
}
