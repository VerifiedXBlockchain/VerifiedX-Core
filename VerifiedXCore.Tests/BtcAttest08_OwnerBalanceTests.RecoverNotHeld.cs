using System;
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
    /// A reserve's recovery is not held by young deposits, at or above VaultAccountingV3Height as below it: the vault goes to
    /// the registered recovery address in the recovery's block. Only that address's own key signs a recovery, at a moment it
    /// chooses, so young coins never reach it unasked; and holding the recovery would let any depositor delay taking a vault
    /// back from a lost key, up to the block where a delayed transfer waiting on the same coins also takes effect.
    /// </summary>
    public partial class BtcAttest08_OwnerBalanceTests
    {
        [Fact]
        public async Task FromTheHeight_AReservesRecovery_TakesBackAVaultWithYoungDeposits()
        {
            var prior = (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height);
            (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight) = (1, 1);
            try
            {
                await Start();
                Globals.VaultAccountingV3Height = 1;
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
                var recover = typeof(StateData).GetMethod("RecoverReserveAccountTx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                await (Task)recover.Invoke(null, new object?[] { recovery, reserve, "root", false, Tip + 1, TimeUtil.GetTime() })!;

                Assert.Equal(recovery, SmartContractStateTrei.GetSmartContractState(vault.Uid)!.OwnerAddress);
            }
            finally { (Globals.DepositMaturityHeight, Globals.DepthAtCreditHeight, Globals.VaultAccountingV3Height) = prior; }
        }
    }
}
