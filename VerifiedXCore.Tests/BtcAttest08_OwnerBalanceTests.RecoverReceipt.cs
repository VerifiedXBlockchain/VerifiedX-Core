using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>A vault with young deposits waits to change hands after a recovery: its owner is told so before, and after, until it has.</summary>
    public partial class BtcAttest08_OwnerBalanceTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AReceipt_SaysThatAYoungVaultWaits_UntilItIsHandedOver(bool severalBlocks)
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height, Globals.BlockWriteLimitHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.ValidatorBondHeight);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height) = (1, 1, 1);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Report(_btc.Mine(Pay(vault.Script, 20 * Btc)));
                var (reserve, recovery) = ("xRBX" + Guid.NewGuid().ToString("N")[..20], "xRecovery" + Guid.NewGuid().ToString("N")[..8]);
                StateWriteContext.SetHeight(Tip);
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 3M, Nonce = 0, RecoveryAccount = recovery });
                var contract = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                contract.OwnerAddress = reserve;
                SmartContractStateTrei.UpdateSmartContract(contract);
                StateWriteContext.Clear();
                Globals.CsReportV3RulesHeight = Globals.RecoveryOverflowStaysHeight = Globals.ReserveRecoverReadsEveryRowHeight = Tip + 1;
                Globals.BlockWriteLimitHeight = severalBlocks ? Tip + 1 : long.MaxValue;
                Globals.ValidatorBondHeight = long.MaxValue;
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);

                async Task Mine(params Transaction[] txs)
                {
                    foreach (var tx in txs) tx.Height = Tip + 1;
                    await Apply(Tip + 1, txs);
                    BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
                    await ReserveService.Run();
                }
                static async Task<JObject> Asked(Func<RSV1Controller, Task<string>> route)
                {
                    var answer = JObject.Parse(await route(new RSV1Controller()));
                    Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
                    return answer;
                }
                void Waits(JObject answer)
                {
                    var item = Assert.Single(answer["NotMoved"]!);
                    Assert.Equal(("Vault", vault.Uid, "WaitsForHandover"), ((string?)item["Kind"], (string?)item["Id"], (string?)item["Outcome"]));
                    Assert.Empty(answer["NextSteps"]!);                                                                                  // it goes by itself
                }

                Waits(await Asked(r => r.GetRecoveryPreview(reserve)));
                var recover = new Transaction
                {
                    Hash = new string('e', 64), TransactionType = TransactionType.RESERVE, FromAddress = reserve, ToAddress = "Reserve_Base", Amount = 0M, Fee = 0.0001M, Nonce = 0, Timestamp = TimeUtil.GetTime(), Signature = "s",
                    Data = "{\"Function\":\"Recover()\",\"RecoveryAddress\":\"" + recovery + "\",\"RecoverySigScript\":\"s\"}",
                };
                RecoveryReceipts.Sent(recover, 0);
                await Mine(recover);
                for (var i = 0; ReserveRecovery.OpenOf(reserve) != null; i++) { Assert.InRange(i, 0, 5); await Mine(); }
                var receipt = await Asked(r => r.GetRecoveryReceipt(recover.Hash));
                Assert.Equal(("WaitingForHandover", true, false), ((string?)receipt["Status"], (bool)receipt["IsListComplete"]!, (bool)receipt["IsReserveFrozen"]!));
                Waits(receipt);

                _btc.MineEmpty(BtcDepositMaturity.MostRequired);
                await Report(_btc.Mine(Pay(vault.Script, 100_000)));
                BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
                await ReserveService.Run();
                Assert.Equal(recovery, SmartContractStateTrei.GetSmartContractState(vault.Uid)!.OwnerAddress);
                receipt = await Asked(r => r.GetRecoveryReceipt(recover.Hash));
                Assert.Equal("Complete", (string?)receipt["Status"]);
                Assert.Empty(receipt["NotMoved"]!);
                Assert.Contains(receipt["Moved"]!, i => (string?)i["Kind"] == "Vault" && (string?)i["Id"] == vault.Uid);
            }
            finally
            {
                (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height, Globals.BlockWriteLimitHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.ValidatorBondHeight) = prior;
            }
        }
    }
}
