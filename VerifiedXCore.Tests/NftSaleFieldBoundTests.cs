using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.NftSaleFieldBoundHeight every NFT sale's fields are bounded: a sale start names its buyer as a valid
    /// address and carries a purchase key that is not blank and at most BtcVaultLedger.MaxSaleKeyLength characters, and a
    /// completion or cancellation carries a key of at most that length. Below the height a sale behaves as before.
    /// Transactions are validated by VerifyTX at their block's height (and at admission at tip + 1) and applied by
    /// UpdateTreis, as a block is.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftSaleFieldBoundTests : IDisposable
    {
        private const string Nft = "6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e6e:1790600031";
        private const long ListingKeyGate = 2000;
        private const long Bound = 3000;
        private const decimal Price = 5M;
        /// <summary>The shape of a wallet's purchase key: ten letters and the Unix time.</summary>
        private const string WalletKey = "AbCdEfGhIj1797120000";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _priorListingKeyGate;
        private readonly long _priorBound;
        private readonly (PrivateKey Key, string Pub, string Address) _seller = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _buyer = NewKey();

        public NftSaleFieldBoundTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"nft_sale_bound_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            _priorListingKeyGate = Globals.SaleListingKeyHeight;
            _priorBound = Globals.NftSaleFieldBoundHeight;
            DbContext.Initialize();
            Globals.SaleListingKeyHeight = ListingKeyGate;
            Globals.NftSaleFieldBoundHeight = Bound;
            foreach (var k in new[] { _seller, _buyer })
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = 100M, Nonce = 0 });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Nft, ContractData = VbtcTestContracts.BuildContractData(Nft, _seller.Address, null, name: "Plain"),
                MinterAddress = _seller.Address, OwnerAddress = _seller.Address,
            });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.SaleListingKeyHeight = _priorListingKeyGate;
            Globals.NftSaleFieldBoundHeight = _priorBound;
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey, string, string) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static Transaction Signed((PrivateKey Key, string Pub, string Address) signer, string to, object data)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = to, Amount = 0.0M, Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(signer.Address), TransactionType = TransactionType.NFT_SALE, Data = JsonConvert.SerializeObject(data),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        private Transaction Start(string key, string? nextOwner = null) => Signed(_seller, _buyer.Address,
            new { Function = "M_Sale_Start()", ContractUID = Nft, NextOwner = nextOwner ?? _buyer.Address, SoldFor = Price, KeySign = key, BidSignature = "manual" });

        private Transaction Cancel(string key) => Signed(_seller, _seller.Address,
            new { Function = "Sale_Cancel()", ContractUID = Nft, KeySign = key });

        private Transaction Complete(string key)
        {
            var payment = new Transaction { FromAddress = _buyer.Address, ToAddress = _seller.Address, Amount = Price, Fee = 0.000004M, Timestamp = TimeUtil.GetTime(), Nonce = 0,
                TransactionType = TransactionType.NFT_SALE, Data = JsonConvert.SerializeObject(new { Function = "M_Sale_Complete()", ContractUID = Nft }) };
            payment.Build();
            payment.Signature = SignatureService.CreateSignature(payment.Hash, _buyer.Key, _buyer.Pub);
            return Signed(_buyer, _seller.Address,
                new { Function = "M_Sale_Complete()", ContractUID = Nft, Royalty = false, RoyaltyAmount = 0M, RoyaltyPayTo = "", Transactions = new List<Transaction> { payment }, KeySign = key });
        }

        private static Task<(bool, string)> Verify(Transaction tx, long height) =>
            TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, height);

        private static async Task Mine(Transaction tx, long height)
        {
            var (ok, message) = await Verify(tx, height);
            Assert.True(ok, message);
            await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction> { tx } });
            Globals.LastBlock = new Block { Height = height };
        }

        private static async Task Refused(Transaction tx, long height, string because)
        {
            var (ok, message) = await Verify(tx, height);
            Assert.False(ok, $"accepted; expected: {because}");
            Assert.Contains(because, message);
        }

        private static SmartContractStateTrei State() => SmartContractStateTrei.GetSmartContractState(Nft)!;

        [Fact]
        public async Task BelowTheHeight_ABlankKeyAndAnyBuyerString_StartAndCancelAsBefore()
        {
            Globals.LastBlock = new Block { Height = Bound - 3 };
            var longBuyer = new string('x', 2_000);

            await Mine(Start("", longBuyer), Bound - 2);
            Assert.Null(State().SaleKey); // a blank key is kept as no key
            await Mine(Cancel("any"), Bound - 1);

            // With no key to retire, the cancel kept the buyer string itself.
            Assert.Equal(new List<string> { longBuyer }, State().CancelledSaleBuyers);
        }

        [Fact]
        public async Task FromTheHeight_ASaleStartWithABlankKeyOrAnInvalidBuyer_IsRefused_InABlockAndAtAdmission()
        {
            Globals.LastBlock = new Block { Height = Bound - 1 };

            await Refused(Start(""), Bound, "purchase key that is not blank");
            await Refused(Start("   "), Bound, "purchase key that is not blank");
            await Refused(Start(WalletKey, new string('x', 2_000)), Bound, "names its buyer as a valid address");
            await Refused(Start(WalletKey, _buyer.Address + "x"), Bound, "names its buyer as a valid address");
            await Refused(Start(new string('k', BtcVaultLedger.MaxSaleKeyLength + 1)), Bound, $"a key of at most {BtcVaultLedger.MaxSaleKeyLength} characters");
            // A buyer given as a number, and the bid-signed start: held to the same rule.
            await Refused(Signed(_seller, _buyer.Address, new { Function = "M_Sale_Start()", ContractUID = Nft, NextOwner = 1234567890123456789L, SoldFor = Price, KeySign = WalletKey, BidSignature = "manual" }),
                Bound, "names its buyer as a valid address");
            await Refused(Signed(_seller, _buyer.Address, new { Function = "Sale_Start()", ContractUID = Nft, NextOwner = _buyer.Address, SoldFor = Price, KeySign = "", BidSignature = "sig" }),
                Bound, "purchase key that is not blank");

            // At admission the gate is the height the transaction would be mined into (tip + 1).
            var (admitted, why) = await TransactionValidatorService.VerifyTX(Start(""));
            Assert.False(admitted);
            Assert.Contains("purchase key that is not blank", why);
            (admitted, why) = await TransactionValidatorService.VerifyTX(Start(WalletKey, new string('x', 2_000)));
            Assert.False(admitted);
            Assert.Contains("names its buyer as a valid address", why);

            Assert.False(State().IsLocked);
            Assert.Null(State().NextOwner);
        }

        [Fact]
        public async Task FromTheHeight_ACompletionOrCancelWithALongKey_IsRefused()
        {
            Globals.LastBlock = new Block { Height = Bound - 1 };
            await Mine(Start(WalletKey), Bound);
            var tooLong = new string('k', BtcVaultLedger.MaxSaleKeyLength + 1);

            await Refused(Cancel(tooLong), Bound + 1, $"a key of at most {BtcVaultLedger.MaxSaleKeyLength} characters");
            await Refused(Complete(tooLong), Bound + 1, $"a key of at most {BtcVaultLedger.MaxSaleKeyLength} characters");
        }

        /// <summary>A key that looks like a date is text to the sale's validation and apply (from DataDatesAsTextHeight): the
        /// bound reads it the same way, so a listing started under it before the height completes after it.</summary>
        [Fact]
        public async Task FromTheHeight_ADateShapedKey_IsText_AndAListingStartedUnderItBeforeTheHeightCompletes()
        {
            var priorDates = Globals.DataDatesAsTextHeight;
            try
            {
                Globals.DataDatesAsTextHeight = ListingKeyGate;
                const string dateKey = "2026-12-13T12:00:00Z";
                Globals.LastBlock = new Block { Height = Bound - 2 };

                await Mine(Start(dateKey), Bound - 1);
                Assert.Equal(dateKey, State().SaleKey);
                await Mine(Complete(dateKey), Bound);
                Assert.Equal(_buyer.Address, State().OwnerAddress);
                Assert.Contains(dateKey, State().PurchaseKeys!);
                Assert.Null(BtcVaultLedger.SaleRefusal(Start("2026-12-14T12:00:00Z"), Bound));
            }
            finally { Globals.DataDatesAsTextHeight = priorDates; }
        }

        private static void KeepPurchaseKeys(int count)
        {
            var state = State();
            state.PurchaseKeys = Enumerable.Range(0, count).Select(i => $"Key{i:D7}").ToList();
            SmartContractStateTrei.GetSCST().Update(state);
        }

        /// <summary>From NftPurchaseKeyCapHeight a plain NFT keeping BtcVaultLedger.MaxPurchaseKeys purchase keys takes no new
        /// sale start, as a watched vault does; below the height, and below the cap, its sales go on as before.</summary>
        [Fact]
        public async Task FromThePurchaseKeyCap_APlainNftKeepingTheMostKeys_TakesNoSaleStart_AndBelowItSalesGoOn()
        {
            var priorCap = Globals.NftPurchaseKeyCapHeight;
            try
            {
                const long Cap = Bound + 10;
                Globals.NftPurchaseKeyCapHeight = Cap;
                KeepPurchaseKeys(BtcVaultLedger.MaxPurchaseKeys);

                // Below the height: a sale start at the cap is judged as before.
                Globals.LastBlock = new Block { Height = Cap - 2 };
                var (ok, why) = await Verify(Start(WalletKey), Cap - 1);
                Assert.True(ok, why);

                // From the height: refused in a block and at admission (tip + 1), with the vault's wording.
                await Refused(Start(WalletKey), Cap, "can change hands by Transfer()");
                Assert.Contains("can change hands by Transfer()", BtcVaultLedger.SaleRefusal(Signed(_seller, _buyer.Address,
                    new { Function = "Sale_Start()", ContractUID = Nft, NextOwner = _buyer.Address, SoldFor = Price, KeySign = WalletKey, BidSignature = "sig" }), Cap));
                Globals.LastBlock = new Block { Height = Cap - 1 };
                var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(Start(WalletKey));
                Assert.False(admitted);
                Assert.Contains($"Contract {Nft} has been sold {BtcVaultLedger.MaxPurchaseKeys} times", admittedWhy);
                Assert.False(State().IsLocked);

                // The rule holds even where the sale field bound is not yet active.
                Globals.NftPurchaseKeyCapHeight = Bound - 5;
                Assert.Contains("can change hands by Transfer()", BtcVaultLedger.SaleRefusal(Start(WalletKey), Bound - 5));
                Assert.Null(BtcVaultLedger.SaleRefusal(Start(WalletKey), Bound - 6));
                Globals.NftPurchaseKeyCapHeight = Cap;

                // One place left: a sale starts and completes from the height, and fills the last place.
                KeepPurchaseKeys(BtcVaultLedger.MaxPurchaseKeys - 1);
                Globals.LastBlock = new Block { Height = Cap - 1 };
                await Mine(Start(WalletKey), Cap);
                await Mine(Complete(WalletKey), Cap + 1);
                Assert.Equal(_buyer.Address, State().OwnerAddress);
                Assert.Equal(BtcVaultLedger.MaxPurchaseKeys, State().PurchaseKeys!.Count);
                Assert.Contains("can change hands by Transfer()", BtcVaultLedger.SaleRefusal(Signed(_buyer, _seller.Address,
                    new { Function = "M_Sale_Start()", ContractUID = Nft, NextOwner = _seller.Address, SoldFor = Price, KeySign = "ZyXwVuTsRq1797120000", BidSignature = "manual" }), Cap + 2));
            }
            finally { Globals.NftPurchaseKeyCapHeight = priorCap; }
        }

        [Fact]
        public async Task FromTheHeight_AWalletsSale_StartsCancelsAndCompletes_AndTheCancelKeepsOnlyTheShortKey()
        {
            Globals.LastBlock = new Block { Height = Bound - 1 };

            await Mine(Start(WalletKey), Bound);
            Assert.Equal(WalletKey, State().SaleKey);
            await Mine(Cancel(WalletKey), Bound + 1);
            Assert.Equal(new List<string> { WalletKey }, State().PurchaseKeys);
            Assert.Null(State().CancelledSaleBuyers);

            var longest = new string('k', BtcVaultLedger.MaxSaleKeyLength);
            await Mine(Start(longest), Bound + 2);
            await Mine(Complete(longest), Bound + 3);
            Assert.Equal(_buyer.Address, State().OwnerAddress);
            Assert.Contains(longest, State().PurchaseKeys!);
        }
    }
}
