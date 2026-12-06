using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// #642: block validation judged a re-key against the state before the block; apply judged it again after the block's
    /// earlier transactions and skipped it without error when that failed. A producer that put a participant's validator
    /// exit before the re-key in the same block made the re-key mined but skipped, its ceremony wasted, and could do so
    /// again for every retry of a key that is losing holders. From RekeyEligibleBeforeBlockHeight the participants are
    /// judged as the block before left the bonds, at validation and at apply alike.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task AParticipantsExitEarlierInTheBlock_DoesNotUndoTheReKey(bool fromTheHeight, bool andAHeartbeatAfterIt)
        {
            var priorRule = Globals.RekeyEligibleBeforeBlockHeight;
            var priorBond = Globals.ValidatorBondHeight;
            var priorGrandfather = Globals.ValidatorBondGrandfatherHeight;
            Globals.RekeyEligibleBeforeBlockHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);

                // The bonds start, with the validators of the day counted as aged at the first look.
                Globals.ValidatorBondGrandfatherHeight = Tip;
                Globals.ValidatorBondHeight = Tip + 1;
                await Apply(Tip + 1);
                await Apply(Tip + 1);
                Assert.All(stillHere, v => Assert.True(ValidatorBond.IsAged(v.Address, Tip + 1)));
                // At the very block the bonds come of age, the re-key judges the validators as the ceremony picks them:
                // the same set, so a ceremony finished then is not refused for a participant one block too young.
                var active = VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidatorsAt(Tip);
                Assert.Equal(stillHere.Count, ValidatorBond.CeremonyEligible(active, Tip).Count);
                Assert.Equal(ValidatorBond.CeremonyEligible(active, Tip).Select(v => v.ValidatorAddress), ValidatorBond.CeremonyEligibleBefore(active, Tip).Select(v => v.ValidatorAddress));

                var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
                var rekey = RekeyTx(vault.Uid, ceremony.Proof);
                var (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);

                // The producer puts one participant's exit before the re-key in the same block, and maybe a heartbeat of it
                // after the exit, which closes the exited span and starts its age again.
                var block = Tip + 1;
                var exit = Lifecycle(stillHere[2], TransactionType.VBTC_V2_VALIDATOR_EXIT, block);
                if (andAHeartbeatAfterIt)
                {
                    await Apply(block, exit, Lifecycle(stillHere[2], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, block), rekey);
                    var row = ValidatorBond.Row(stillHere[2].Address)!;
                    Assert.Equal(0, row.FundedSinceHeight);
                    Assert.Equal(block, Assert.Single(row.ClosedSpans!).ExitHeight);
                }
                else
                {
                    await Apply(block, exit, rekey);
                    Assert.Equal(block, ValidatorBond.Row(stillHere[2].Address)!.ExitHeight);
                }

                var keys = BtcAttestStore.ScriptRowsForVault(vault.Uid);
                if (fromTheHeight)
                {
                    Assert.Equal(2, keys.Count);                                            // replaced, as validation said
                    Assert.Equal(ceremony.KeyUid, keys[1].KeyUID);
                }
                else
                    Assert.Single(keys);                                                    // mined, then skipped
            }
            finally
            {
                Globals.RekeyEligibleBeforeBlockHeight = priorRule;
                Globals.ValidatorBondHeight = priorBond;
                Globals.ValidatorBondGrandfatherHeight = priorGrandfather;
            }
        }
    }
}
