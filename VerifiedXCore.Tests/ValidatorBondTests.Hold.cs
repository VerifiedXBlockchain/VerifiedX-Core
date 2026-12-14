using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The hold (slashing design 7.2): from SlashBurnHeight a bond's exit wait is max(1,200, SigningRecordBlocks + 100), so the
    /// stake stays burnable for the evidence window after its exit. It applies to every bond still locked at the gate under the
    /// old wait (exit + 1,200 above the gate): a bond freed by the gate stays free, one freed a block after it is held. An exit's
    /// roles end at its exit height for good: a heartbeat in its wait is refused and resumes nothing, and a registration after the
    /// hold starts a new bond, the heights before it still reading the old exit.
    /// Below the gate every wait is 1,200 as before. Driven through VerifyTX at block heights and UpdateTreis.
    /// </summary>
    public partial class ValidatorBondTests
    {
        private sealed class HoldGates : IDisposable
        {
            private readonly (long Burn, long Record, long PathAudit) _prior = (Globals.SlashBurnHeight, Globals.SigningRecordBlocks, Globals.PathAuditRulesHeight);
            public HoldGates(long burn, long record = Globals.SigningRecordStandardBlocks)
            {
                Globals.SlashBurnHeight = burn;
                Globals.SigningRecordBlocks = record;
            }
            public void Dispose() => (Globals.SlashBurnHeight, Globals.SigningRecordBlocks, Globals.PathAuditRulesHeight) = _prior;
        }

        private static Transaction ExitOf(V v) => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT);

        [Fact]
        public void TheHold_IsTheEvidenceWindowAndAHundred_NeverLessThanTheOldWait()
        {
            using var gates = new HoldGates(1_000);
            Assert.Equal(14_500, ValidatorBond.HoldBlocks);                                    // mainnet and testnet
            Assert.Equal(SlashingEvidence.WindowBlocks + ValidatorBond.HoldMarginBlocks, ValidatorBond.HoldBlocks);
            Globals.SigningRecordBlocks = Globals.CustomTestNetSigningRecordBlocks;
            Assert.Equal(600, SlashingEvidence.WindowBlocks);                                  // Marigold's devnet
            Assert.Equal(ValidatorBond.ExitWaitBlocks, ValidatorBond.HoldBlocks);              // 700 would be below today's 1,200
            Assert.True(ValidatorBond.HoldBlocks >= SlashingEvidence.WindowBlocks + ValidatorBond.HoldMarginBlocks);

            // Judged by the old wait: freed by the gate (exit + 1,200 at or below it) keeps 1,200, anything later is held.
            Globals.SigningRecordBlocks = Globals.SigningRecordStandardBlocks;
            Assert.Equal(1_200, ValidatorBond.WaitAfter(1_000 - 1_200));
            Assert.Equal(14_500, ValidatorBond.WaitAfter(1_000 - 1_199));
            Assert.Equal(14_500, ValidatorBond.WaitAfter(1_000 + 5));
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.Equal(1_200, ValidatorBond.WaitAfter(long.MaxValue / 2));                   // unset: as before, whatever the height
        }

        [Fact]
        public async Task FromTheBurnHeight_EveryBondStillLockedThereIsHeld_AndABondFreedBeforeItStaysFree()
        {
            await StartTheRule();
            const long gate = 3_000;
            using var gates = new HoldGates(gate);
            var (freed, held, later, staying) = (_old[0], _old[1], _old[2], _old[3]);

            // Exits mined before the gate: one freed exactly at the gate's own block, one a block after it under the old wait.
            await Apply(gate - 1_200, ExitOf(freed));
            await Apply(gate - 1_199, ExitOf(held));
            Assert.Equal(gate, ValidatorBond.UnlockHeight(ValidatorBond.Row(freed.Address)!));
            Assert.Equal(gate - 1_199 + 14_500, ValidatorBond.UnlockHeight(ValidatorBond.Row(held.Address)!));

            // Sending the stake, judged at each block's height.
            Assert.False((await Verify(Send(freed, _friend, 5_000M), gate - 1)).Ok);
            Assert.True((await Verify(Send(freed, _friend, 5_000M), gate)).Ok);                // stays free
            Assert.False((await Verify(Send(held, _friend, 5_000M), gate)).Ok);
            Assert.False((await Verify(Send(held, _friend, 5_000M), gate + 1)).Ok);            // the old wait freed it here
            var (early, earlyWhy) = await Verify(Send(held, _friend, 5_000M), gate - 1_199 + 14_499);
            Assert.False(early);
            Assert.Contains($"stays bonded until block {gate - 1_199 + 14_500}", earlyWhy);
            Assert.True((await Verify(Send(held, _friend, 5_000M), gate - 1_199 + 14_500)).Ok);

            // The exit transaction itself is judged as before on both sides of the gate; a second one names the hold's end.
            foreach (var at in new[] { gate - 1, gate, gate + 1 })
            {
                var (ok, why) = await Verify(ExitOf(staying), at);
                Assert.True(ok, why);
            }
            var (again, againWhy) = await Verify(ExitOf(held), gate + 1);
            Assert.False(again);
            Assert.Contains($"its stake unlocks at block {gate - 1_199 + 14_500}", againWhy);

            // A bonded validator is told the wait its exit would get there.
            Assert.Contains("it unlocks 1200 blocks after the exit is mined", (await Verify(Send(staying, _friend, 5_000M), gate - 1_200)).Why);
            Assert.Contains("it unlocks 14500 blocks after the exit is mined", (await Verify(Send(staying, _friend, 5_000M), gate - 1_199)).Why);

            // An exit mined after the gate is held, through UpdateTreis.
            await Apply(gate + 5, ExitOf(later));
            var row = ValidatorBond.Row(later.Address)!;
            Assert.Equal(gate + 5, row.ExitHeight);
            Assert.Equal(gate + 5 + 14_500, ValidatorBond.UnlockHeight(row));
            Assert.True(ValidatorBond.Holds(row, gate + 5 + SlashingEvidence.WindowBlocks));   // evidence carried at the window's end burns the stake
            Assert.True(ValidatorBond.HeldAt(row, gate + 5 + 14_499));
            Assert.False(ValidatorBond.HeldAt(row, gate + 5 + 14_500));

            // Below the gate the same rows wait 1,200, as before.
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.Equal(gate - 1_199 + 1_200, ValidatorBond.UnlockHeight(ValidatorBond.Row(held.Address)!));
            Assert.True((await Verify(Send(held, _friend, 5_000M), gate + 1)).Ok);
            Assert.Equal(gate + 5 + 1_200, ValidatorBond.UnlockHeight(row));
            Assert.Contains("it unlocks 1200 blocks after the exit is mined", (await Verify(Send(staying, _friend, 5_000M), gate)).Why);
        }

        /// <summary>
        /// Where seats are off, from the burn height a mined exit ends the address's roles for good: a heartbeat or registration
        /// in its wait is refused at admission and in a block, and one applied anyway (after the exit in the exit's own block)
        /// resumes nothing. The row keeps its exit, so every later height reads it departed, and the hold keeps the stake
        /// until it unlocks; then a registration starts a new bond. Below the gate a heartbeat in the wait resumes the bond,
        /// keeping its start, as before.
        /// </summary>
        [Fact]
        public async Task FromTheBurnHeight_AHeartbeatInTheExitWait_IsRefused_AndResumesNothing()
        {
            await StartTheRule();
            using var gates = new HoldGates(250);
            Globals.PathAuditRulesHeight = 250;
            var (back, sameBlock, before) = (_old[1], _old[2], _old[3]);
            await Apply(300, ExitOf(back));

            foreach (var type in new[] { TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.VBTC_V2_VALIDATOR_REGISTER })
            {
                var (ok, why) = await Verify(LifecycleTx(back, type), 350);
                Assert.False(ok);
                Assert.Contains($"exited at block 300: an exit cannot be withdrawn, and it can register again from block {300 + 14_500}", why);
            }

            // Applied anyway: the exit stands.
            await Apply(350, LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            var row = ValidatorBond.Row(back.Address)!;
            Assert.Equal((Rule, 300L), (row.BondedAtHeight, row.ExitHeight));
            Assert.Empty(row.ClosedSpans);
            foreach (var h in new long[] { 301, 350, 351, 352, 300 + 14_500 })
            {
                Assert.Equal(300, ValidatorBond.ExitAsOf(row, h));
                Assert.Equal(new[] { back.Address }, ValidatorBond.DepartedAmong(new[] { back.Address }, h));
            }
            Assert.Empty(ValidatorBond.DepartedAmong(new[] { back.Address }, 300));             // its exit block still counted it
            Assert.True(ValidatorBond.Holds(row, 351));                                         // the stake stays burnable
            Assert.True(ValidatorBond.HeldAt(row, 300 + 14_499));
            Assert.Equal(300 + 14_500, ValidatorBond.UnlockHeight(row));
            Assert.False((await Verify(Send(back, _friend, 5_000M), 300 + 14_499)).Ok);

            // A heartbeat after the exit in the exit's own block resumes nothing either.
            await Apply(400, ExitOf(sameBlock), LifecycleTx(sameBlock, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            Assert.Equal(400, ValidatorBond.Row(sameBlock.Address)!.ExitHeight);
            Assert.Equal(new[] { sameBlock.Address }, ValidatorBond.DepartedAmong(new[] { sameBlock.Address }, 401));

            // Once its stake unlocks it registers again: a new bond, which holds its roles from the block after.
            Assert.True((await Verify(LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_REGISTER), 300 + 14_500)).Ok);
            await Apply(300 + 14_500, LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            row = ValidatorBond.Row(back.Address)!;
            Assert.Equal((300L + 14_500, 0L), (row.BondedAtHeight, row.ExitHeight));
            Assert.Equal(300, ValidatorBond.ExitAsOf(row, 300 + 14_500));
            Assert.Empty(ValidatorBond.DepartedAmong(new[] { back.Address }, 300 + 14_501));

            // Below the gate a heartbeat in the wait is admitted and resumes the bond, keeping its start, as before.
            Globals.SlashBurnHeight = long.MaxValue;
            await Apply(15_000, ExitOf(before));
            var (belowOk, belowWhy) = await Verify(LifecycleTx(before, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), 15_050);
            Assert.True(belowOk, belowWhy);
            await Apply(15_050, LifecycleTx(before, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            Assert.Equal((Rule, 0L), (ValidatorBond.Row(before.Address)!.BondedAtHeight, ValidatorBond.Row(before.Address)!.ExitHeight));
        }

        /// <summary>An address that waited out its hold and registered again: the gap reads as exited, the new bond as a bond.</summary>
        [Fact]
        public async Task AfterTheHold_ARegistrationStartsANewBond_AndTheHeightsBeforeItStillReadTheOldExit()
        {
            await StartTheRule();
            using var gates = new HoldGates(250);
            var gone = _old[2];
            await Apply(300, ExitOf(gone));
            Assert.False((await Verify(Send(gone, _friend, 5_000M), 300 + 14_499)).Ok);
            Assert.True((await Verify(Send(gone, _friend, 5_000M), 300 + 14_500)).Ok);
            await Apply(15_000, LifecycleTx(gone, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            var row = ValidatorBond.Row(gone.Address)!;
            Assert.Equal(15_000, row.BondedAtHeight);
            Assert.Equal(300, ValidatorBond.ExitAsOf(row, 301));
            Assert.Equal(300, ValidatorBond.ExitAsOf(row, 15_000));
            Assert.Null(ValidatorBond.ExitAsOf(row, 15_001));
            Assert.Null(ValidatorBond.ExitAsOf(row, 300));
        }
    }
}
