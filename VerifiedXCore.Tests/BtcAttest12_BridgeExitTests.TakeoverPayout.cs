using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A withdrawal stuck at a low fee rate has its coin taken by a withdrawal of the same vault to the same Bitcoin address,
    /// for about the same amount, at a far higher rate. When Bitcoin confirms the taker's transaction it pays the address a
    /// sliver and the rest to miners. From Globals.TakeoverPayoutBoundHeight it does not settle the stuck withdrawal (it pays
    /// less than the stuck one's own transaction): the stuck one is refunded in full and the taker is paid by its own
    /// transaction. Below the height the stuck one was settled by it and the taker refunded. VerifyTX and UpdateTreis.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATakersPayoutSpentOnFees_DoesNotSettleTheStuckWithdrawal_FromTheHeight(bool fromTheHeight)
        {
            var priorVree = Globals.VreeActivationHeight;
            var priorBound = Globals.TakeoverPayoutBoundHeight;
            Globals.VreeActivationHeight = 1;                                    // payments are attributed by destination
            Globals.TakeoverPayoutBoundHeight = fromTheHeight ? 1 : long.MaxValue;
            BtcAttestRules.StuckPinBlocksOverride = 40;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                _paidVault = vault.Script;
                await Deposit(vault.Script, 1_000_000);
                await Mine(Transfer(vault.Uid, 0.005M));                                        // the victim's position

                var stuck = await Mine(Request(vault.Uid, 0.005M, _holder, feeRate: 1));
                var victim = WithdrawalRow(stuck, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, victim.State);
                var ownPayout = victim.Pins[0].DestinationSats;
                await AdvanceTo(Looks(victim.Pins[0].PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));

                // The taker: the same address and amount, at 3,000 sat/vB, on the stuck one's coin.
                var take = await Mine(Request(vault.Uid, 0.005M, Minter, feeRate: 3_000));
                var taker = WithdrawalRow(take, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, taker.State);
                Assert.True(taker.Pins[0].DestinationSats < ownPayout / 2, $"the taker pays {taker.Pins[0].DestinationSats} against {ownPayout}");

                var victimBefore = await Spendable(vault.Uid, _holder);
                var takerBefore = await Spendable(vault.Uid, Minter);
                await SignAndConfirm(taker.Pins[0]);
                var victimAfter = WithdrawalRow(stuck, vault.Uid);
                var takerAfter = WithdrawalRow(take, vault.Uid);
                if (fromTheHeight)
                {
                    // Refunded in full, not "paid" a sliver: its transactions died with its coin.
                    Assert.Equal(VaultWithdrawalState.Void, victimAfter.State);
                    Assert.True(victimAfter.Pins.All(p => p.Dead));
                    Assert.Equal(VaultWithdrawalState.Settled, takerAfter.State);               // paid by its own transaction
                    Assert.Equal(taker.Pins[0].Txid, takerAfter.SettledTxid);
                    Assert.Equal(victimBefore + 0.005M, await Spendable(vault.Uid, _holder));   // the whole amount back
                    Assert.Equal(takerBefore, await Spendable(vault.Uid, Minter));              // the taker's stays spent
                }
                else
                {
                    Assert.Equal(VaultWithdrawalState.Settled, victimAfter.State);              // as before: settled by the taker's
                    Assert.Equal(taker.Pins[0].Txid, victimAfter.SettledTxid);
                    Assert.Equal(VaultWithdrawalState.Void, takerAfter.State);                  // and the taker refunded
                    Assert.Equal(victimBefore, await Spendable(vault.Uid, _holder));
                }
            }
            finally
            {
                Globals.VreeActivationHeight = priorVree;
                Globals.TakeoverPayoutBoundHeight = priorBound;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// An exit part's holder set a minimum payout on Base: a transaction the chain did not fix for the part settles it
        /// only if it pays the part's share of that minimum, from the height (a taker's settled a 30,000-sat part at 26,920).
        /// </summary>
        [Fact]
        public void AnExitPartIsNotSettledBelowItsShareOfTheMinimum_FromTheHeight()
        {
            var prior = Globals.TakeoverPayoutBoundHeight;
            try
            {
                const string dest = "0014751e76e8199196d454941c45d1b3a323f1433bd6";
                var part = new VaultWithdrawalRow
                {
                    Ref = "part", SmartContractUID = "vault:1", IsBridgeExit = true, AmountSats = 30_000, MinPayoutShareSats = 28_000,
                    DestinationScriptHex = dest, State = VaultWithdrawalState.Pinned,
                };
                part.Pins.Add(new VaultPin { Txid = new string('a', 64), DestinationSats = 27_000 });   // its own, raised as far as it goes
                // Above the part's own transaction's payout, below its share of the minimum: only the minimum refuses it.
                var outputs = new[] { new BtcTxOutput { ScriptHex = dest, Sats = 27_500 } };
                Globals.TakeoverPayoutBoundHeight = long.MaxValue;
                Assert.NotNull(BtcWithdrawals.PaidOutput(part, outputs, 30_000, 100, null));              // as before
                Globals.TakeoverPayoutBoundHeight = 1;
                Assert.Null(BtcWithdrawals.PaidOutput(part, outputs, 30_000, 100, null));                 // below its share
                Assert.NotNull(BtcWithdrawals.PaidOutput(part, new[] { new BtcTxOutput { ScriptHex = dest, Sats = 28_000 } }, 30_000, 100, null));
            }
            finally { Globals.TakeoverPayoutBoundHeight = prior; }
        }
    }
}
