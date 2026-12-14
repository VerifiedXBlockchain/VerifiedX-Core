using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The hold keeps the stake for the burn: from SlashBurnHeight an exited bond stays locked for the evidence window and a
    /// hundred blocks more, so evidence of an act at or before the exit, carried at any height the window still takes (past the
    /// old 1,200-block wait, up to its last block), burns the stake. Judged by VerifyTX at the carrying height and applied with
    /// UpdateTreis.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        [Theory]
        [InlineData(ValidatorBond.ExitWaitBlocks)]       // the block the old wait freed the stake at
        [InlineData(ValidatorBond.ExitWaitBlocks + 500)]
        [InlineData(-1)]                                  // the window's last block
        public async Task EvidenceCarriedLateInTheWindow_StillBurnsTheStakeOfAnExitedBond(int carriedAfter)
        {
            await StartTheChain(3);
            await Advance(4);
            var culprit = _members[^1];
            SetBalance(culprit, 7_000M);
            var h = Tip - 2;
            Globals.SlashBurnHeight = h;
            // Its exit was recorded at the act's own height: the act counted, and the stake is held from there.
            Bond(new ValidatorBondRow { Address = culprit.Address, BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = h });
            Assert.Equal(h + ValidatorBond.HoldBlocks, ValidatorBond.UnlockHeight(ValidatorBond.Row(culprit.Address)!));

            var carrying = h + (carriedAfter < 0 ? SlashingEvidence.WindowBlocks : carriedAfter);
            Assert.True(carrying > h + ValidatorBond.ExitWaitBlocks - 1);
            var evidence = Offence(Signers[0], culprit, h);
            var (ok, why) = await Verify(evidence, carrying);
            Assert.True(ok, why);
            await Apply(carrying, evidence);

            Assert.Equal(5_000M, SlashingEvidence.Row(Key(culprit, h))!.Burned);
            Assert.Equal(2_000M, Balance(culprit));
            Assert.Equal(carrying, ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
        }

        /// <summary>Below the gate the same exit frees the stake after 1,200 blocks, as before: a burn then has nothing to take.</summary>
        [Fact]
        public async Task BelowTheBurnHeight_AnExitedBondUnlocksAfterTheOldWait()
        {
            await StartTheChain(3);
            await Advance(4);
            var culprit = _members[^1];
            var h = Tip - 2;
            Bond(new ValidatorBondRow { Address = culprit.Address, BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = h });
            var row = ValidatorBond.Row(culprit.Address)!;
            Assert.Equal(h + ValidatorBond.ExitWaitBlocks, ValidatorBond.UnlockHeight(row));
            Assert.True(ValidatorBond.Holds(row, h + ValidatorBond.ExitWaitBlocks - 1));
            Assert.False(ValidatorBond.Holds(row, h + ValidatorBond.ExitWaitBlocks));
            Assert.Equal(0M, ValidatorBond.StakeHeldAt(culprit.Address, h + ValidatorBond.ExitWaitBlocks, null));

            // The gate set after the old wait ended keeps that bond free.
            Globals.SlashBurnHeight = h + ValidatorBond.ExitWaitBlocks;
            Assert.Equal(h + ValidatorBond.ExitWaitBlocks, ValidatorBond.UnlockHeight(row));
            // One block earlier, and the bond is still locked at the gate: it is held.
            Globals.SlashBurnHeight = h + ValidatorBond.ExitWaitBlocks - 1;
            Assert.Equal(h + ValidatorBond.HoldBlocks, ValidatorBond.UnlockHeight(row));
        }
    }
}
