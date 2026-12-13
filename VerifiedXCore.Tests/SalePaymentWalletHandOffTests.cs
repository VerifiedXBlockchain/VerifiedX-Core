using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A wallet paid by a sale completion in a block it takes is handed the payment entry as a transaction of its own, at
    /// every height, only when that entry is a sale payment. An entry of another type (one the chain does not yet refuse
    /// below Globals.SaleEntriesPaymentsOnlyHeight) is not acted on by the wallet; an honest payment is recorded as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SalePaymentWalletHandOffTests : MembershipChainTestBase
    {
        private const decimal Price = 20M;
        private readonly V _buyer = NewKey();
        private readonly V _seller = NewKey();
        private readonly List<string> _ran = new();
        private readonly bool _priorIgnoreNfts = Globals.IgnoreIncomingNFTs;
        private readonly int _priorTimeout = Globals.NFTTimeout;

        public SalePaymentWalletHandOffTests()
        {
            Globals.IgnoreIncomingNFTs = false; // the config default
            Globals.NFTTimeout = 15;           // the config default
            SmartContractMain.SmartContractData.CreateForTests = text => { lock (_ran) _ran.Add(text); };
        }

        public override void Dispose()
        {
            SmartContractMain.SmartContractData.CreateForTests = null;
            Globals.IgnoreIncomingNFTs = _priorIgnoreNfts;
            Globals.NFTTimeout = _priorTimeout;
            base.Dispose();
        }

        private async Task<string> Listed()
        {
            await Start();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _buyer.Address, Balance = 100M, Nonce = 0 });
            // The seller's wallet runs on this node.
            AccountData.GetAccounts().InsertSafe(new Account { Address = _seller.Address, PublicKey = _seller.Pub, PrivateKey = _seller.Key.secret.ToString("x") });
            var uid = Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = VbtcTestContracts.PlainNftContractData, MinterAddress = _seller.Address,
                OwnerAddress = _seller.Address, NextOwner = _buyer.Address, IsLocked = true, PurchaseAmount = Price, Nonce = 0,
            });
            return uid;
        }

        private VfxTx Signed(VfxTx tx)
        {
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _buyer.Key, _buyer.Pub);
            return tx;
        }

        private VfxTx Entry(TransactionType type, string data) => Signed(new VfxTx
        {
            FromAddress = _buyer.Address, ToAddress = _seller.Address, Amount = Price, Fee = 0.00000100M, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = type, Data = data,
        });

        private VfxTx SaleComplete(string uid, VfxTx entry) => Signed(new VfxTx
        {
            FromAddress = _buyer.Address, ToAddress = _seller.Address, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_SALE,
            Data = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = uid, Royalty = false, Transactions = new List<VfxTx> { entry }, KeySign = Guid.NewGuid().ToString("N") }),
        });

        [Fact]
        public async Task AnEntryThatIsAnNftTransfer_IsNotActedOnByThePaidWallet()
        {
            var uid = await Listed();
            var otherUid = Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
            var entry = Entry(TransactionType.NFT_TX, JsonConvert.SerializeObject(new[]
            {
                new { Function = "Transfer()", ContractUID = otherUid, Locators = "NA", MD5List = "", Data = VbtcTestContracts.BuildContractData(otherUid, Minter.Address, null) },
            }));
            Assert.True(Globals.SaleEntriesPaymentsOnlyHeight > Tip + 1); // the chain still takes such an entry here

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, SaleComplete(uid, entry))), false));
            await Task.Delay(500);

            Assert.Empty(_ran);
            Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(otherUid));
            Assert.Null(TransactionData.GetTxByHash(entry.Hash));
            Assert.Equal(_buyer.Address, SmartContractStateTrei.GetSmartContractState(uid)!.OwnerAddress); // the sale itself went through
        }

        [Fact]
        public async Task AnHonestSalePayment_IsStillRecordedByThePaidWallet()
        {
            var uid = await Listed();
            var entry = Entry(TransactionType.NFT_SALE, JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = uid }));

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, SaleComplete(uid, entry))), false));

            Assert.NotNull(TransactionData.GetTxByHash(entry.Hash));
            Assert.Equal(_buyer.Address, SmartContractStateTrei.GetSmartContractState(uid)!.OwnerAddress);
        }
    }
}
