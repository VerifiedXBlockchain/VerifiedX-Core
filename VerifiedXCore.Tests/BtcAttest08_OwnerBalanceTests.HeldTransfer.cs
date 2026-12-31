using System;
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
    public partial class BtcAttest08_OwnerBalanceTests
    {
        [Fact]
        public async Task ATransfersWaitForDepositsSurvivesASlotAndTheRecoveryTakesTheVault()
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height, Globals.BlockWriteLimitHeight,
                Globals.ReserveSettlementHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.ValidatorBondHeight);
            try
            {
                Globals.DepositMaturityHeight = Globals.DepthAtCreditHeight = Globals.VaultAccountingV3Height = 1;
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Report(_btc.Mine(Pay(vault.Script, 20 * Btc)));
                Assert.NotNull(LedgerIntegrityRules.YoungCoinsHoldBackAChangeOfHands(vault.Uid));
                const string reserve = "xRBXreserveAfterASlot", recovery = "RrecoveryAfterASlot", recipient = "RrecipientAfterASlot";
                SmartContractStateTrei Vault() => SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                using (StateWriteContext.WritingAt(Tip))
                {
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 3M, RecoveryAccount = recovery });
                    var contract = Vault();
                    contract.OwnerAddress = reserve;
                    SmartContractStateTrei.UpdateSmartContract(contract);
                }
                Globals.CsReportV3RulesHeight = Globals.RecoveryOverflowStaysHeight = Globals.ReserveRecoverReadsEveryRowHeight =
                    Globals.BlockWriteLimitHeight = Globals.ReserveSettlementHeight = Tip + 1;
                Globals.ValidatorBondHeight = long.MaxValue;
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
                long now = Globals.LastBlock.Timestamp;
                async Task Mine(params Transaction[] txs)
                {
                    await Apply(Tip + 1, txs);
                    Globals.LastBlock.Timestamp = now += 12;
                    BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
                    Assert.True(await ReserveService.SettleDue(Globals.LastBlock));
                    StateTreiStatusService.SetSynced(Tip);
                    await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
                }

                var send = new Transaction
                {
                    Hash = new string('a', 64), TransactionType = TransactionType.NFT_TX, FromAddress = reserve, ToAddress = recipient,
                    Fee = 0.0001M, Timestamp = now, Height = Tip + 1, UnlockTime = now + 42, Signature = "s",
                    Data = Newtonsoft.Json.JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = vault.Uid, ToAddress = recipient, Data = "x" } })
                };
                ReserveTransactions Row() => ReserveTransactions.GetReserveTransactionsDb()!.FindOne(r => r.Hash == send.Hash);
                await Mine(send);
                await Mine();
                await Mine();
                Assert.False(Row().WaitedForCoins);
                var before = Tip;
                await Mine();
                Assert.True(Row().WaitedForCoins);
                Assert.Contains("turn above", BlockRollbackUtility.WhyNotIncremental(new[] { Globals.LastBlock }, before) ?? "");
                for (int i = 0; i < 4; i++) await Mine();
                Assert.Equal(Tip, StateSnapshotService.PickVerifiedSlotForRestore(Tip)?.Height);
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(Tip), "The slot at the tip did not restore.");
                Assert.True(Row().WaitedForCoins, "The restored transfer lost its wait for deposits.");
                Assert.Equal(ReserveTransactionStatus.Pending, Row().ReserveTransactionStatus);

                await Mine(new Transaction
                {
                    Hash = new string('e', 64), TransactionType = TransactionType.RESERVE, FromAddress = reserve, ToAddress = "Reserve_Base",
                    Fee = 0.0001M, Timestamp = now, Height = Tip + 1, Signature = "s",
                    Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = recovery, RecoverySigScript = "s" })
                });
                await Mine();
                Assert.Equal(ReserveTransactionStatus.Recovered, Row().ReserveTransactionStatus);
                Assert.Equal(recovery, Vault().NextOwner);
                _btc.MineEmpty(BtcDepositMaturity.MostRequired);
                await Report(_btc.Mine(Pay(vault.Script, 100_000)));
                Globals.LastBlock.Timestamp = now + 12;
                Assert.True(await ReserveService.SettleDue(Globals.LastBlock));
                Assert.Equal(recovery, Vault().OwnerAddress);
            }
            finally
            {
                (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height, Globals.BlockWriteLimitHeight,
                    Globals.ReserveSettlementHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.ValidatorBondHeight) = prior;
                SnapshotRestoreUtility.ClearStateDestroyed();
            }
        }
    }
}
