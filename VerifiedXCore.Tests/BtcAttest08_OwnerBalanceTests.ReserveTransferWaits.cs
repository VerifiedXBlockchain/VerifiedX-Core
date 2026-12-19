using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VaultAccountingV3Height a reserve's delayed Transfer() of a watched vault holding more deposits not yet buried as
    /// deep as their value asks than the usual depth covers waits, still pending, until they are buried, then takes effect:
    /// the transfer was checked when the reserve sent it, and deposits since then passed to the recipient young. It is not
    /// called back, so a deposit by anyone else only delays it. Below the height it takes effect at once.
    /// </summary>
    public partial class BtcAttest08_OwnerBalanceTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_AReservesDelayedVaultTransfer_WaitsForYoungDepositsToBeBuried(bool rule)
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1);
            try
            {
                await Start();
                Globals.VaultAccountingV3Height = rule ? 1 : long.MaxValue;
                var vault = await CreateVault(H1 + 1);
                await Report(_btc.Mine(Pay(vault.Script, 20 * Btc)));                       // young: it asks more than the usual depth
                Assert.NotNull(VerifiedXCore.Services.LedgerIntegrityRules.YoungCoinsHoldBackAChangeOfHands(vault.Uid));

                var recipient = "xRecipient" + Guid.NewGuid().ToString("N")[..8];
                var contract = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                contract.NextOwner = recipient;
                contract.IsLocked = true;
                SmartContractStateTrei.UpdateSmartContract(contract);
                var row = new ReserveTransactions
                {
                    Id = Guid.NewGuid(), Hash = "rtx" + Guid.NewGuid().ToString("N"), FromAddress = contract.OwnerAddress!, ToAddress = recipient,
                    TransactionType = TransactionType.NFT_TX, ConfirmTimestamp = 1, Timestamp = 1, Height = Tip, Signature = "",
                    Data = Newtonsoft.Json.JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = vault.Uid, ToAddress = recipient } }),
                    ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                };
                ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(row);

                // The rows settle in the block they fall due at: judged at its height, at the gate or in the block just below it.
                Globals.VaultAccountingV3Height = Globals.LastBlock.Height + (rule ? 0 : 1);
                await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { row }, Globals.LastBlock);
                var owner = SmartContractStateTrei.GetSmartContractState(vault.Uid)!.OwnerAddress;
                if (!rule)
                {
                    Assert.Equal(recipient, owner);                                          // below: at once
                    return;
                }
                Assert.NotEqual(recipient, owner);                                           // waits, still pending
                Assert.Equal(ReserveTransactionStatus.Pending, ReserveTransactions.GetReserveTransactionsDb()!.FindById(row.Id)!.ReserveTransactionStatus);

                // Bitcoin buries the deposit as deep as it asks: the transfer takes effect.
                _btc.MineEmpty(BtcDepositMaturity.MostRequired);
                await Report(_btc.Mine(Pay(vault.Script, 100_000)));                         // a small deposit: the report moves Bitcoin's height on
                Assert.Null(VerifiedXCore.Services.LedgerIntegrityRules.YoungCoinsHoldBackAChangeOfHands(vault.Uid));
                await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { ReserveTransactions.GetReserveTransactionsDb()!.FindById(row.Id)! }, Globals.LastBlock);
                Assert.Equal(recipient, SmartContractStateTrei.GetSmartContractState(vault.Uid)!.OwnerAddress);
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height) = prior; }
        }
    }
}
