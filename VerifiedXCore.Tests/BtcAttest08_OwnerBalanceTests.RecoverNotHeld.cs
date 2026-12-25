using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VaultAccountingV3Height a reserve's recovery does not hand over a watched vault holding more young deposits than the
    /// usual depth covers, as a Transfer() of it would not: the vault is locked to the recovery address at once, so the reserve's
    /// key (perhaps stolen) can no longer move it or its owner's vBTC, and a delayed transfer row, due already so the reserve
    /// cannot call it back, hands it over once Bitcoin has buried the deposits. Below the height it is handed over at once.
    /// </summary>
    public partial class BtcAttest08_OwnerBalanceTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_AReservesRecovery_LocksAVaultWithYoungDepositsToTheRecoveryAddress_AndHandsItOverOnceBuried(bool rule)
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1);
            try
            {
                await Start();
                Globals.VaultAccountingV3Height = rule ? 1 : long.MaxValue;
                var vault = await CreateVault(H1 + 1);
                await Report(_btc.Mine(Pay(vault.Script, 20 * Btc)));                       // young: it holds back a change of hands
                Assert.NotNull(VerifiedXCore.Services.LedgerIntegrityRules.YoungCoinsHoldBackAChangeOfHands(vault.Uid));

                var reserve = "xRBX" + Guid.NewGuid().ToString("N")[..20];
                var recovery = "xRecovery" + Guid.NewGuid().ToString("N")[..8];
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 0M, Nonce = 0, RecoveryAccount = recovery });
                var contract = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                contract.OwnerAddress = reserve;
                SmartContractStateTrei.UpdateSmartContract(contract);

                // Recover()'s apply (the production call site in UpdateTreis), at a height above the rule's.
                var now = TimeUtil.GetTime();
                var recover = typeof(StateData).GetMethod("RecoverReserveAccountTx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                await (Task)recover.Invoke(null, new object?[] { recovery, reserve, "root", false, Tip + 1, now, null })!;

                var after = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                if (!rule)
                {
                    Assert.Equal(recovery, after.OwnerAddress);                              // below: at once
                    return;
                }
                Assert.Equal(reserve, after.OwnerAddress);                                   // not handed over young
                Assert.Equal(recovery, after.NextOwner);
                Assert.True(after.IsLocked);
                var row = Assert.Single(ReserveTransactions.GetReserveTransactionsDb()!.Find(x => x.FromAddress == reserve && x.ReserveTransactionStatus == ReserveTransactionStatus.Pending));
                Assert.Equal(recovery, row.ToAddress);
                Assert.True(row.ConfirmTimestamp < now);                                     // due already: a call-back of it is refused

                // Settled while the deposits are young: still the reserve's, still locked, still pending.
                var due = ReserveTransactions.DueRows(ReserveTransactions.GetReserveTransactionsDb()!, now + 1);
                await StateData.UpdateTreiFromReserve(due, Globals.LastBlock);
                Assert.Equal(reserve, SmartContractStateTrei.GetSmartContractState(vault.Uid)!.OwnerAddress);
                Assert.Equal(ReserveTransactionStatus.Pending, ReserveTransactions.GetReserveTransactionsDb()!.FindById(row.Id)!.ReserveTransactionStatus);

                // Bitcoin buries the deposit as deep as it asks: the recovery address takes the vault.
                _btc.MineEmpty(BtcDepositMaturity.MostRequired);
                await Report(_btc.Mine(Pay(vault.Script, 100_000)));
                Assert.Null(VerifiedXCore.Services.LedgerIntegrityRules.YoungCoinsHoldBackAChangeOfHands(vault.Uid));
                await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { ReserveTransactions.GetReserveTransactionsDb()!.FindById(row.Id)! }, Globals.LastBlock);
                var handed = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                Assert.Equal(recovery, handed.OwnerAddress);
                Assert.Null(handed.NextOwner);
                Assert.False(handed.IsLocked);
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height) = prior; }
        }

        /// <summary>
        /// A vault the reserve was already transferring (a delayed Transfer() still pending, the vault locked to its recipient) is
        /// taken back by the recovery the same way: locked to the recovery address while its deposits are young, not handed over.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AVaultThatARecoveryTakesBackFromAPendingTransfer_IsLockedToTheRecoveryAddressWhileYoung()
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1);
            try
            {
                await Start();
                Globals.VaultAccountingV3Height = 1;
                var vault = await CreateVault(H1 + 1);
                await Report(_btc.Mine(Pay(vault.Script, 20 * Btc)));

                var reserve = "xRBX" + Guid.NewGuid().ToString("N")[..20];
                var recovery = "xRecovery" + Guid.NewGuid().ToString("N")[..8];
                var thief = "xThief" + Guid.NewGuid().ToString("N")[..8];
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 0M, Nonce = 0, RecoveryAccount = recovery });
                var contract = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                (contract.OwnerAddress, contract.NextOwner, contract.IsLocked) = (reserve, thief, true);
                SmartContractStateTrei.UpdateSmartContract(contract);
                var now = TimeUtil.GetTime();
                ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(new ReserveTransactions
                {
                    Id = Guid.NewGuid(), Hash = "rtx" + Guid.NewGuid().ToString("N"), FromAddress = reserve, ToAddress = thief,
                    TransactionType = TransactionType.NFT_TX, ConfirmTimestamp = now + 86_400, Timestamp = now, Height = Tip, Signature = "",
                    Data = Newtonsoft.Json.JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = vault.Uid, ToAddress = thief } }),
                    ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                });

                var recover = typeof(StateData).GetMethod("RecoverReserveAccountTx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                await (Task)recover.Invoke(null, new object?[] { recovery, reserve, "root", false, Tip + 1, now, null })!;

                var after = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                Assert.Equal(reserve, after.OwnerAddress);
                Assert.Equal(recovery, after.NextOwner);                                     // the thief's transfer is gone
                Assert.True(after.IsLocked);
                Assert.Single(ReserveTransactions.GetReserveTransactionsDb()!.Find(x => x.FromAddress == reserve && x.ToAddress == recovery && x.ReserveTransactionStatus == ReserveTransactionStatus.Pending));
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height) = prior; }
        }
    }
}
