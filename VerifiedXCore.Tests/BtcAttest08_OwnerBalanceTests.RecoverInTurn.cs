using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A recovery that goes on over several blocks (Globals.BlockWriteLimitHeight) comes to a watched vault with young deposits in a block of
    /// no transaction: it is locked to the recovery address there, and handed over once its deposits are buried, on the live node and
    /// on one that restores a snapshot of before the recovery and applies the blocks again.
    /// </summary>
    public partial class BtcAttest08_OwnerBalanceTests
    {
        /// <summary>
        /// Who holds the reserve's key sent the vault off. Its time is over, but it waits for the vault's young deposits, and they are buried
        /// while the recovery has not come to the vault yet: it goes to the recovery address, not to the thief.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AYoungVaultSentOff_WhoseDepositsAreBuriedDuringTheRecovery_IsRecovered(bool inTurn)
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height, Globals.BlockWriteLimitHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.ValidatorBondHeight, Globals.PathAuditRulesHeight);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height) = (1, 1, 1);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Report(_btc.Mine(Pay(vault.Script, 20 * Btc)));
                var (reserve, recovery, thief) = ("xRBX" + Guid.NewGuid().ToString("N")[..20], "xRecovery" + Guid.NewGuid().ToString("N")[..8], "RThief" + Guid.NewGuid().ToString("N")[..20]);
                StateWriteContext.SetHeight(Tip);
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 3M, Nonce = 0, RecoveryAccount = recovery });
                SmartContractStateTrei.GetSCST()!.InsertBulkSafe(Enumerable.Range(0, 3_000).Select(i => new SmartContractStateTrei { SmartContractUID = $"{i:x32}:1700000000", OwnerAddress = reserve, ContractData = "x", Nonce = 0 }).ToList());
                var contract = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                contract.OwnerAddress = reserve;
                SmartContractStateTrei.UpdateSmartContract(contract);
                StateWriteContext.Clear();
                Globals.CsReportV3RulesHeight = Globals.RecoveryOverflowStaysHeight = Globals.ReserveRecoverReadsEveryRowHeight = Tip + 1;
                Globals.BlockWriteLimitHeight = inTurn ? Tip + 1 : long.MaxValue;
                Globals.ValidatorBondHeight = long.MaxValue;
                Globals.PathAuditRulesHeight = 1;                                                                                      // long in force as it falls due
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = 1, Hash = "b1", Timestamp = TimeUtil.GetTime() - 100_000, Transactions = new List<Transaction>() });
                async Task Mine(TransactionType type, string to, string data, long? unlock = null)
                {
                    await Apply(Tip + 1, new Transaction { Hash = $"{Tip + 1:x64}", TransactionType = type, FromAddress = reserve, ToAddress = to, Amount = 0M, Fee = 0.0001M, Nonce = 0, Height = Tip + 1, Timestamp = TimeUtil.GetTime(), UnlockTime = unlock, Signature = "s", Data = data });
                    await ReserveService.Run();
                }
                SmartContractStateTrei Vault() => SmartContractStateTrei.GetSmartContractState(vault.Uid)!;

                await Mine(TransactionType.NFT_TX, thief, "[{\"Function\":\"Transfer()\",\"ContractUID\":\"" + vault.Uid + "\",\"ToAddress\":\"" + thief + "\",\"Data\":\"x\"}]", unlock: Globals.LastBlock.Timestamp - 7_200);
                Assert.Equal((reserve, thief, true), (Vault().OwnerAddress, Vault().NextOwner, Vault().IsLocked));                      // due, and waiting for its coins
                await Mine(TransactionType.RESERVE, "Reserve_Base", "{\"Function\":\"Recover()\",\"RecoveryAddress\":\"" + recovery + "\",\"RecoverySigScript\":\"s\"}");
                Assert.Equal(inTurn, ReserveRecovery.OpenOf(reserve) != null);

                _btc.MineEmpty(BtcDepositMaturity.MostRequired);
                await Report(_btc.Mine(Pay(vault.Script, 100_000)));
                await ReserveService.Run();
                Assert.Null(LedgerIntegrityRules.YoungCoinsHoldBackAChangeOfHands(vault.Uid));
                Assert.Equal(inTurn, ReserveRecovery.OpenOf(reserve) != null);                                                          // buried on the way
                Assert.NotEqual(thief, Vault().OwnerAddress);
                for (var i = 0; i < 8; i++) { await Apply(Tip + 1); await ReserveService.Run(); }
                Assert.Null(ReserveRecovery.OpenOf(reserve));
                Assert.Equal((recovery, null, false), (Vault().OwnerAddress, Vault().NextOwner, Vault().IsLocked));
            }
            finally
            {
                (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height, Globals.BlockWriteLimitHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.ValidatorBondHeight, Globals.PathAuditRulesHeight) = prior;
            }
        }

        /// <summary>With payments that wait between two signed checkpoints, of which there are none here: the vault does not wait for them, a payment past its time does.</summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ARecoveryThatComesToAYoungVaultLater_HandsItOverOnceBuried_AlsoOnAReplay(bool signedWaits, bool turns)
        {
            var priorWaits = (Globals.SignedReserveWaitHeight, Globals.ReserveSettlementHeight);
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height, Globals.BlockWriteLimitHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.ValidatorBondHeight);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height) = (1, 1, 1);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Report(_btc.Mine(Pay(vault.Script, 20 * Btc)));
                Assert.NotNull(LedgerIntegrityRules.YoungCoinsHoldBackAChangeOfHands(vault.Uid));

                // A reserve with so many contracts that its recovery comes to the vault, the last by its UID, in a later block.
                var (reserve, recovery) = ("xRBX" + Guid.NewGuid().ToString("N")[..20], "xRecovery" + Guid.NewGuid().ToString("N")[..8]);
                StateWriteContext.SetHeight(Tip);
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 3M, Nonce = 0, RecoveryAccount = recovery });
                SmartContractStateTrei.GetSCST()!.InsertBulkSafe(Enumerable.Range(0, 400).Select(i => new SmartContractStateTrei { SmartContractUID = $"{i:x32}:1700000000", OwnerAddress = reserve, ContractData = "x", Nonce = 0 }).ToList());
                var contract = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                contract.OwnerAddress = reserve;
                SmartContractStateTrei.UpdateSmartContract(contract);
                StateWriteContext.Clear();
                Globals.CsReportV3RulesHeight = Globals.RecoveryOverflowStaysHeight = Globals.ReserveRecoverReadsEveryRowHeight = Globals.BlockWriteLimitHeight = Tip + 1;
                Globals.ValidatorBondHeight = long.MaxValue;
                Globals.SignedReserveWaitHeight = signedWaits ? Tip + 1 : long.MaxValue;
                Globals.ReserveSettlementHeight = turns ? Tip + 1 : long.MaxValue;
                var payment = new string('d', 64);
                ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(new ReserveTransactions { Id = Guid.NewGuid(), Hash = payment, FromAddress = "xRBXanother", ToAddress = "RPayee", Amount = 1M, Height = Tip,
                    ConfirmTimestamp = Globals.LastBlock.Timestamp - 3_600, TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending });
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
                StateTreiStatusService.SetSynced(Tip);
                var slot = Tip;
                await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
                Assert.Equal(slot, StateSnapshotService.PickVerifiedSlotForRestore(slot)?.Height);

                async Task Mine(params Transaction[] txs)
                {
                    foreach (var tx in txs) tx.Height = Tip + 1;
                    await Apply(Tip + 1, txs);
                    await ReserveService.Run();
                }
                var recover = Tip + 1;
                await Mine(new Transaction
                {
                    Hash = new string('e', 64), TransactionType = TransactionType.RESERVE, FromAddress = reserve, ToAddress = "Reserve_Base", Amount = 0M, Fee = 0.0001M, Nonce = 0, Timestamp = TimeUtil.GetTime(), Signature = "s",
                    Data = "{\"Function\":\"Recover()\",\"RecoveryAddress\":\"" + recovery + "\",\"RecoverySigScript\":\"s\"}",
                });
                SmartContractStateTrei Vault() => SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                List<ReserveTransactions> Handing() => ReserveTransactions.GetReserveTransactionsDb()!.FindAll().Where(r => r.FromAddress == reserve).ToList();
                Assert.Equal((reserve, null, false), (Vault().OwnerAddress, Vault().NextOwner, Vault().IsLocked));  // not come to yet, and out of the reserve's reach
                Assert.Empty(Handing());
                await Mine();
                Assert.Equal((reserve, recovery, true), (Vault().OwnerAddress, Vault().NextOwner, Vault().IsLocked));
                Assert.Null(ReserveRecovery.OpenOf(reserve));
                var row = Assert.Single(Handing());
                Assert.Equal((ReserveTransactionStatus.Pending, $"recover-handover:{recover}:{reserve}:{vault.Uid}"), (row.ReserveTransactionStatus, row.Hash));

                _btc.MineEmpty(BtcDepositMaturity.MostRequired);
                await Report(_btc.Mine(Pay(vault.Script, 100_000)));
                await ReserveService.Run();
                void HandedOver()
                {
                    Assert.Equal((recovery, null, false), (Vault().OwnerAddress, Vault().NextOwner, Vault().IsLocked));
                    Assert.Equal(ReserveTransactionStatus.Confirmed, Assert.Single(Handing()).ReserveTransactionStatus);
                    Assert.Equal(signedWaits ? ReserveTransactionStatus.Pending : ReserveTransactionStatus.Confirmed, ReserveTransactions.GetTransactions(payment)!.ReserveTransactionStatus);
                    Assert.Equal(400, SmartContractStateTrei.GetSCST()!.FindAll().Count(c => c.OwnerAddress == recovery && c.ContractData == "x"));
                }
                HandedOver();

                foreach (var block in AppliedBlocks.Where(b => b.Height > slot)) BlockchainData.GetBlocks().InsertSafe(block);
                var changedAt = Vault().LastModifiedHeight;
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(Tip));
                HandedOver();
                Assert.Equal(changedAt, Vault().LastModifiedHeight);
            }
            finally
            {
                (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height, Globals.BlockWriteLimitHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.ValidatorBondHeight) = prior;
                (Globals.SignedReserveWaitHeight, Globals.ReserveSettlementHeight) = priorWaits;
                SnapshotRestoreUtility.ClearStateDestroyed();
            }
        }
    }
}
