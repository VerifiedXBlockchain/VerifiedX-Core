using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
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
    /// From Globals.SaleEntriesPaymentsOnlyHeight every entry a sale completion carries is a sale payment: an NFT_SALE
    /// transaction whose Data names a sale completion, as every wallet writes them. Judged at the block's height, and at
    /// admission at the tip + 1. Below the height the entries' type and Data are judged as before. An honest sale passes
    /// on both sides.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SaleEntriesPaymentsOnlyTests : IDisposable
    {
        private const long Gate = 1000;
        private const decimal Price = 2000M;
        private const string Reason = "Every entry of a sale completion must be a sale payment.";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _priorSaleGate;
        private readonly long _priorPaymentsGate;
        private readonly (PrivateKey Key, string Pub, string Address) _buyer;
        private readonly string _seller;

        public SaleEntriesPaymentsOnlyTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"salepay_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            _priorSaleGate = Globals.SaleCompleteContractRulesHeight;
            _priorPaymentsGate = Globals.SaleEntriesPaymentsOnlyHeight;
            Globals.SaleCompleteContractRulesHeight = 0;
            Globals.SaleEntriesPaymentsOnlyHeight = Gate;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Gate - 2 }; // admission judges at tip + 1, below the gate

            _buyer = NewKey();
            _seller = NewKey().Address;
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _buyer.Address, Balance = 5000M, Nonce = 0 });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.SaleCompleteContractRulesHeight = _priorSaleGate;
            Globals.SaleEntriesPaymentsOnlyHeight = _priorPaymentsGate;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private Transaction Signed(Transaction tx)
        {
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _buyer.Key, _buyer.Pub);
            return tx;
        }

        private string ListedContract()
        {
            var uid = Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = VbtcTestContracts.PlainNftContractData, MinterAddress = _seller,
                OwnerAddress = _seller, NextOwner = _buyer.Address, IsLocked = true, PurchaseAmount = Price, Nonce = 0,
            });
            return uid;
        }

        /// <summary>The payment to the seller as wallets write it.</summary>
        private Transaction Payment(string uid, string function = "Sale_Complete()") => Signed(new Transaction
        {
            FromAddress = _buyer.Address, ToAddress = _seller, Amount = Price, Fee = 0.00000100M, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_SALE,
            Data = JsonConvert.SerializeObject(new { Function = function, ContractUID = uid }),
        });

        /// <summary>A signed entry to the seller that is not a sale payment: an NFT transfer carrying a contract body.</summary>
        private Transaction NftTransferEntry(string uid, decimal amount) => Signed(new Transaction
        {
            FromAddress = _buyer.Address, ToAddress = _seller, Amount = amount, Fee = 0.00000100M, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_TX,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid, Locators = "NA", MD5List = "", Data = VbtcTestContracts.PlainNftContractData } }),
        });

        /// <summary>A royalty-less completion carrying <paramref name="entries"/>.</summary>
        private Transaction SaleComplete(string uid, string function, params Transaction[] entries) => Signed(new Transaction
        {
            FromAddress = _buyer.Address, ToAddress = _seller, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_SALE,
            Data = JsonConvert.SerializeObject(new { Function = function, ContractUID = uid, Royalty = false, Transactions = new List<Transaction>(entries), KeySign = Guid.NewGuid().ToString("N") }),
        });

        private static Task<(bool, string)> InBlock(Transaction tx, long height) =>
            TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, height);

        [Fact]
        public async Task AnEntryThatIsNotASalePayment_IsRefusedFromTheHeight_AndJudgedAsBeforeBelowIt()
        {
            var uid = ListedContract();
            var sale = SaleComplete(uid, "Sale_Complete()", Payment(uid), NftTransferEntry(uid, 0.00000001M));

            var (below, belowMsg) = await InBlock(sale, Gate - 1);
            Assert.True(below, belowMsg); // a block below the height replays as before

            var (at, atMsg) = await InBlock(sale, Gate);
            Assert.False(at);
            Assert.Equal(Reason, atMsg);
            var (above, aboveMsg) = await InBlock(sale, Gate + 1);
            Assert.False(above);
            Assert.Equal(Reason, aboveMsg);
        }

        [Fact]
        public async Task AtAdmission_TheRuleHoldsFromTheTipPlusOne()
        {
            var uid = ListedContract();
            var sale = SaleComplete(uid, "Sale_Complete()", Payment(uid), NftTransferEntry(uid, 0.00000001M));

            var (belowOk, belowMsg) = await TransactionValidatorService.VerifyTX(sale); // tip + 1 = Gate - 1
            Assert.True(belowOk, belowMsg);

            Globals.LastBlock = new Block { Height = Gate - 1 }; // tip + 1 = Gate
            var (atOk, atMsg) = await TransactionValidatorService.VerifyTX(sale);
            Assert.False(atOk);
            Assert.Equal(Reason, atMsg);
        }

        [Fact]
        public async Task APaidEntryThatIsAnNftTransfer_IsRefusedFromTheHeight()
        {
            var uid = ListedContract();
            var sale = SaleComplete(uid, "Sale_Complete()", NftTransferEntry(uid, Price));

            var (below, belowMsg) = await InBlock(sale, Gate - 1);
            Assert.True(below, belowMsg);
            var (at, atMsg) = await InBlock(sale, Gate);
            Assert.False(at);
            Assert.Equal(Reason, atMsg);
        }

        [Fact]
        public async Task AMultiSigCompletion_IsHeldToTheSameRule()
        {
            var uid = ListedContract();
            var sale = SaleComplete(uid, "M_Sale_Complete()", Payment(uid, "M_Sale_Complete()"), NftTransferEntry(uid, 0.00000001M));
            var (at, atMsg) = await InBlock(sale, Gate);
            Assert.False(at);
            Assert.Equal(Reason, atMsg);

            Assert.Null(LedgerIntegrityRules.SaleEntriesArePayments(new[] { Payment(uid, "M_Sale_Complete()") }, Gate));
        }

        [Fact]
        public async Task AnEntryNamingASaleStart_IsRefusedFromTheHeight()
        {
            var uid = ListedContract();
            var sale = SaleComplete(uid, "Sale_Complete()", Payment(uid), Payment(uid, "Sale_Start()"));
            var (at, atMsg) = await InBlock(sale, Gate);
            Assert.False(at);
            Assert.Equal(Reason, atMsg);
        }

        [Fact]
        public async Task AnHonestSale_PassesOnBothSidesOfTheHeight()
        {
            var uid = ListedContract();
            var sale = SaleComplete(uid, "Sale_Complete()", Payment(uid));
            var (below, belowMsg) = await InBlock(sale, Gate - 1);
            Assert.True(below, belowMsg);
            var (at, atMsg) = await InBlock(sale, Gate);
            Assert.True(at, atMsg);

            Globals.LastBlock = new Block { Height = Gate - 1 };
            var (pool, poolMsg) = await TransactionValidatorService.VerifyTX(sale);
            Assert.True(pool, poolMsg);
        }

        [Theory]
        [InlineData(TransactionType.NFT_SALE, "{\"Function\":\"Sale_Complete()\",\"ContractUID\":\"u\",\"Royalty\":true,\"TXNum\":\"1/2\"}", true)]
        [InlineData(TransactionType.NFT_SALE, "{\"Function\":\"M_Sale_Complete()\",\"ContractUID\":\"u\",\"TXNum\":\"2/2\"}", true)]
        [InlineData(TransactionType.NFT_SALE, "{\"Function\":\"Sale_Start()\",\"ContractUID\":\"u\"}", false)]
        [InlineData(TransactionType.NFT_SALE, "{\"Function\":[\"Sale_Complete()\"]}", false)]
        [InlineData(TransactionType.NFT_SALE, "[{\"Function\":\"Sale_Complete()\"}]", false)]
        [InlineData(TransactionType.NFT_SALE, "1/2", false)]
        [InlineData(TransactionType.NFT_SALE, "", false)]
        [InlineData(TransactionType.NFT_TX, "{\"Function\":\"Sale_Complete()\",\"ContractUID\":\"u\"}", false)]
        [InlineData(TransactionType.TX, "{\"Function\":\"Sale_Complete()\",\"ContractUID\":\"u\"}", false)]
        public void ASalePayment_IsAnNftSaleNamingASaleCompletion(TransactionType type, string data, bool expected)
        {
            Assert.Equal(expected, LedgerIntegrityRules.IsSalePayment(new Transaction { TransactionType = type, Data = data }));
        }

        [Fact]
        public void AMissingEntry_IsNotASalePayment()
        {
            Assert.False(LedgerIntegrityRules.IsSalePayment(null));
            Assert.Equal(Reason, LedgerIntegrityRules.SaleEntriesArePayments(new Transaction?[] { null }, Gate));
            Assert.Null(LedgerIntegrityRules.SaleEntriesArePayments(new Transaction?[] { null }, Gate - 1));
        }
    }
}
