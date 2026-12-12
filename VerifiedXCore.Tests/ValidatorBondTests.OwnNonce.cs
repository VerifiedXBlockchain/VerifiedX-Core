using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ValidatorBondTests
    {
        /// <summary>
        /// Once nonces are enforced (Globals.TXHeightRule4) an address has one transaction waiting at a time. The node's exit
        /// was built at the state's nonce beside another waiting transaction of the validator (a caster's bridge
        /// transaction, say), and block building kept only one of the two, while the node had already stopped announcing
        /// itself. It is now not sent until that one is mined, and says so. Before the rule it is sent as before.
        /// </summary>
        [Fact]
        public async Task UnderTheNonceRule_TheNodesExit_WaitsForAnotherWaitingTransactionOfTheValidator()
        {
            var prior = (Globals.ValidatorAddress, Globals.ValidatorExitSent, Globals.TXHeightRule4);
            try
            {
                await StartTheRule();
                var v = _old[5];
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x"), IsValidating = true });
                Globals.ValidatorAddress = v.Address;
                Globals.ValidatorExitSent = false;
                var stateNonce = StateData.GetSpecificAccountStateTrei(v.Address)!.Nonce;
                TransactionData.GetPool().InsertSafe(new Transaction
                {
                    Hash = "waiting-bridge-tx", FromAddress = v.Address, ToAddress = v.Address, Nonce = stateNonce,
                    TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, Data = "{}",
                });

                Globals.TXHeightRule4 = Tip - 1;
                var (sent, why) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.False(sent);
                Assert.Contains("still waiting to be mined", why);
                Assert.False(Globals.ValidatorExitSent);
                Assert.Single(TransactionData.GetPool().FindAll());

                // Mined: the exit goes at the state's nonce.
                TransactionData.GetPool().DeleteManySafe(x => x.Hash == "waiting-bridge-tx");
                (sent, why) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.True(sent, why);
                Assert.True(Globals.ValidatorExitSent);
                Assert.Equal(stateNonce, TransactionData.GetPool().FindOne(x => x.Hash == why)!.Nonce);

                // Before the rule a waiting transaction does not hold the exit back.
                TransactionData.GetPool().DeleteAllSafe();
                Globals.ValidatorExitSent = false;
                Globals.TXHeightRule4 = Tip;
                TransactionData.GetPool().InsertSafe(new Transaction
                {
                    Hash = "waiting-bridge-tx", FromAddress = v.Address, ToAddress = v.Address, Nonce = stateNonce,
                    TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, Data = "{}",
                });
                (sent, why) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.True(sent, why);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.ValidatorExitSent, Globals.TXHeightRule4) = prior;
            }
        }
    }
}
