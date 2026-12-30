using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class StoreBufferPoolTests
    {
        // ── What a step only notes in the wallet's record of a vault ─────────────────────────────

        /// <summary>
        /// A vault's transfer, in a block or as a reserve's payment that falls due, notes the new owner in the wallet's own record of the
        /// vault, which is only shown. With that record damaged the transfer is applied in full, and the state needs no repair.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task AVaultsTransfer_IsAppliedInFull_WithTheWalletsRecordOfItDamaged(bool settled, bool misshapen)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            const string recipient = "xRecipientOfTheVault";
            var vault = SmartContractStateTrei.GetSmartContractState(Vault)!;
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = Vault, OwnerAddress = vault.OwnerAddress });
            var id = DbContext.DB_vBTC.GetCollection(DbContext.RSRV_VBTC_V2_CONTRACTS).FindAll().Single()["_id"];
            if (misshapen) Misshape(DbContext.DB_vBTC, DbContext.RSRV_VBTC_V2_CONTRACTS, id, nameof(VBTCContractV2.ProofBlockHeight));
            else DamageOnDisk(DbContext.RSRV_DB_VBTC, DbContext.RSRV_VBTC_V2_CONTRACTS, id);
            Assert.ThrowsAny<Exception>(() => VBTCContractV2.GetContract(Vault));
            var data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = Vault, ToAddress = recipient, Data = vault.ContractData, Locators = "NA", MD5List = "NA" } });
            StateData.BlockStartFailedAtHeight = -1;

            bool applied;
            if (!settled)
                applied = await StateData.UpdateTreis(new VfxBlock { Height = 7, StateRoot = "sr", Transactions = new List<VfxTx> { new() { Hash = "t", FromAddress = vault.OwnerAddress!, ToAddress = recipient, TransactionType = TransactionType.NFT_TX, Data = data } } });
            else
            {
                (vault.NextOwner, vault.IsLocked) = (recipient, true);
                SmartContractStateTrei.UpdateSmartContract(vault);
                var due = new ReserveTransactions
                {
                    Id = Guid.NewGuid(), Hash = "due", FromAddress = vault.OwnerAddress!, ToAddress = recipient, Height = 20, ConfirmTimestamp = 1, Signature = "",
                    TransactionType = TransactionType.NFT_TX, Data = data, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                };
                ReserveTransactions.GetReserveTransactionsDb()!.Insert(due);
                applied = await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { due }, new VfxBlock { Height = 21, Timestamp = 100 });
                Assert.Equal(ReserveTransactionStatus.Confirmed, ReserveTransactions.GetReserveTransactionsDb()!.FindById(due.Id)!.ReserveTransactionStatus);
            }

            Assert.Equal(recipient, SmartContractStateTrei.GetSmartContractState(Vault)!.OwnerAddress);
            Assert.True(applied);
            Assert.Equal(-1, StateData.BlockStartFailedAtHeight);
            Assert.False(StateTreiStatusService.NeedsRepair());
        }

        private sealed class RowThatThrows
        {
            public int Id { get; set; }
            public string Of { get => ""; set => throw (value == "memory" ? new OutOfMemoryException() : new FormatException()); }
        }

        /// <summary>A row the node had no memory to read is not a damaged one: it reads the next time, and is not left out.</summary>
        [Theory]
        [InlineData("memory", false)]
        [InlineData("the row", true)]
        public void ALackOfMemory_IsNoDamagedRow(string of, bool damaged)
        {
            using var db = new LiteDB.LiteDatabase(new MemoryStream());
            db.GetCollection("rows").Insert(new LiteDB.BsonDocument { ["_id"] = 1, ["Of"] = of });
            var ex = Xunit.Record.Exception(() => db.GetCollection<RowThatThrows>("rows").FindById(1));
            Assert.True(StateData.IsStoreDecodeFailure(ex!));
            Assert.Equal(damaged, StateData.IsRowUnreadable(ex!));
        }

        /// <summary>A record that is there and in order still follows the vault, and one that cannot be written still counts.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheWalletsRecordOfAVault_FollowsItsTransfer_AndAFailedWriteOfItCounts(bool fails)
        {
            await Start();
            const string recipient = "xRecipientOfTheVault";
            var vault = SmartContractStateTrei.GetSmartContractState(Vault)!;
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = Vault, OwnerAddress = vault.OwnerAddress });
            DbContext.DB_vBTC = WatchedStore.InPlaceOf(DbContext.DB_vBTC, DbContext.RSRV_DB_VBTC, (call, collection) =>
            {
                if (fails && call is ("Update" or "UpdateMany") && collection == DbContext.RSRV_VBTC_V2_CONTRACTS) throw new IOException("There is not enough space on the disk.");
            });
            var data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = Vault, ToAddress = recipient, Data = vault.ContractData, Locators = "NA", MD5List = "NA" } });
            StateData.BlockStartFailedAtHeight = -1;

            var applied = await StateData.UpdateTreis(new VfxBlock { Height = 7, StateRoot = "sr", Transactions = new List<VfxTx> { new() { Hash = "t", FromAddress = vault.OwnerAddress!, ToAddress = recipient, TransactionType = TransactionType.NFT_TX, Data = data } } });

            Assert.Equal(!fails, applied);
            Assert.Equal(fails ? 7 : -1, StateData.BlockStartFailedAtHeight);
            Assert.Equal(fails ? vault.OwnerAddress : recipient, VBTCContractV2.GetContract(Vault)!.OwnerAddress);
        }
    }
}
