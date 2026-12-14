using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A correction gives back no seat and no age (slashing design v1 §7.3; B3 review S1). Landing before the change point
    /// that ejects the address, it is still ejected there, the reference lowered at once, and until then the funds paths
    /// still leave it out and it cannot register. Landing after it, the Out row never requalifies on its old age. Either
    /// way the address registers again for a new bond, seen funded afresh, and queues only once that bond is aged. Below the
    /// burn height a correction changes nothing. Blocks are applied with StateData.UpdateTreis; the burn is written as the
    /// evidence leaves it (the row, its amount, the slash and the debit).
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        private const string TestGenesis = "7a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f9";

        /// <summary>What a burning evidence at <paramref name="height"/> leaves: its row (the stake burned), the bond slashed, the balance debited.</summary>
        private static string Burn(V who, long height)
        {
            var key = SlashingEvidence.OffenceKey(who.Address, SlashingEvidence.AttestationKind, height);
            DbContext.DB_BtcAttest.GetCollection<ValidatorEvidenceRow>(SlashingEvidence.Collection).Insert(new ValidatorEvidenceRow
            {
                Key = key, Address = who.Address, Kind = SlashingEvidence.AttestationKind, MessageHeight = height, RecordedAtHeight = height, Burned = Stake,
            });
            ValidatorBond.MarkSlashed(who.Address, height, null);
            var account = StateData.GetSpecificAccountStateTrei(who.Address)!;
            account.Balance -= Stake;
            Assert.True(StateData.GetAccountStateTrei().UpdateSafe(account));
            return key;
        }

        private static decimal BalanceOf(V who) => StateData.GetSpecificAccountStateTrei(who.Address)!.Balance;

        private async Task WithCorrections(long gate, Func<Task> run)
        {
            var (priorGate, priorList) = (Globals.SlashBurnHeight, Globals.SlashCorrections);
            ConsensusMessageFormatter.UseGenesisForTests(TestGenesis);
            try
            {
                Globals.SlashBurnHeight = gate;
                await run();
            }
            finally
            {
                (Globals.SlashBurnHeight, Globals.SlashCorrections) = (priorGate, priorList);
                ConsensusMessageFormatter.ForgetGenesisForTests();
            }
        }

        [Fact]
        public async Task ACorrectionBeforeTheEjectingChangePoint_StillEjectsThere_AndTheAddressRegistersOnlyAfterIt_AgedAfresh()
        {
            await WithCorrections(620, async () =>
            {
                Globals.SeatLeaveWindowBlocks = 100;
                await EightSeats();
                var (leaving, x) = (_old[0], _old[1]);
                await Apply(640, Heartbeats(_old.Take(8).Skip(1)).Append(LifecycleTx(leaving, TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
                await Apply(650);
                var key = Burn(x, 650);
                Globals.SlashCorrections = new[] { new SlashCorrection(x.Address, key, 680, Stake) };

                await Apply(680);
                Assert.Equal(Stake + 10M, BalanceOf(x));
                Assert.Equal(701, ValidatorBond.SlashLiftHeight(ValidatorBond.Row(x.Address)!));
                Assert.Equal(0M, ValidatorBond.LockedAmount(x.Address, 681));            // what was credited is the address's to send
                // Still in the set in force until the change point, and still left out of the funds paths and unable to register.
                Assert.True(ValidatorSeats.IsSeatAt(x.Address, 690));
                Assert.Single(ValidatorBond.SlashedAmong(new[] { x.Address }, 690));
                Assert.NotNull(ValidatorBond.SlashedRefusal(x.Address, 690));

                // Ejected at the change point beside a paced exit, the reference lowered by both at once (8 - 1 - 1), ceremonies carry on.
                await Apply(700, Heartbeats(_old.Take(8).Skip(2)));
                Assert.DoesNotContain(x.Address, Members(700));
                Assert.DoesNotContain(leaving.Address, Members(700));
                Assert.Equal(6, ValidatorSeats.SetAt(700)!.Reference);
                Assert.False(ValidatorSeats.CeremoniesStoppedAt(701));
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(x.Address)!.State);
                Assert.Empty(ValidatorBond.SlashedAmong(new[] { x.Address }, 701));
                Assert.Null(ValidatorBond.SlashedRefusal(x.Address, 701));

                // It registers again: a new bond, seen funded at the next look, queued only once that bond is aged (300 blocks).
                await Apply(720, LifecycleTx(x, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
                var fresh = ValidatorBond.Row(x.Address)!;
                Assert.Equal((720L, 0L), (fresh.BondedAtHeight, fresh.FundedSinceHeight));
                await Apply(800, Heartbeats(_old.Take(8)));
                Assert.Equal(800, ValidatorBond.Row(x.Address)!.FundedSinceHeight);
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(x.Address)!.State);
                await Apply(900, Heartbeats(_old.Take(8)));
                await Apply(1000, Heartbeats(_old.Take(8)));
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(x.Address)!.State);
                await Apply(1050, Heartbeats(_old.Take(8)));
                await Apply(1100);
                var row = ValidatorSeats.Row(x.Address)!;
                Assert.NotEqual(SeatState.Out, row.State);
                Assert.Equal(1100, row.AgedAtHeight);
            });
        }

        [Fact]
        public async Task ACorrectionAfterTheEjection_DoesNotRequeueTheOutRowOnItsOldAge()
        {
            await WithCorrections(620, async () =>
            {
                Globals.SeatLeaveWindowBlocks = 100;
                await EightSeats();
                var x = _old[2];
                var others = _old.Take(8).Where(v => v != x).ToList();
                await Apply(640, Heartbeats(_old.Take(8)));
                await Apply(650);
                var key = Burn(x, 650);
                await Apply(700, Heartbeats(others));
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(x.Address)!.State);

                Globals.SlashCorrections = new[] { new SlashCorrection(x.Address, key, 750, Stake) };
                await Apply(750, Heartbeats(others));
                Assert.Equal(Stake + 10M, BalanceOf(x));
                Assert.Null(ValidatorBond.SlashedRefusal(x.Address, 751));

                // Its old bond holds nothing: a sign of life alone (the heartbeat starts a new bond) queues nothing at its old age.
                await Apply(760, Heartbeats(new[] { x }));
                Assert.Equal((760L, 0L), (ValidatorBond.Row(x.Address)!.BondedAtHeight, ValidatorBond.Row(x.Address)!.FundedSinceHeight));
                await Apply(800, Heartbeats(_old.Take(8)));
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(x.Address)!.State);
                Assert.DoesNotContain(x.Address, Members(800));
                Assert.Equal(800, ValidatorBond.Row(x.Address)!.FundedSinceHeight);
            });
        }

        [Fact]
        public async Task BelowTheBurnHeight_ACorrectionChangesNothing()
        {
            await WithCorrections(long.MaxValue, async () =>
            {
                await EightSeats();
                var x = _old[3];
                var key = SlashingEvidence.OffenceKey(x.Address, SlashingEvidence.AttestationKind, 650);
                Globals.SlashCorrections = new[] { new SlashCorrection(x.Address, key, 680, Stake) };
                var before = Newtonsoft.Json.JsonConvert.SerializeObject(ValidatorBond.Row(x.Address));
                await Apply(680);
                Assert.Equal(before, Newtonsoft.Json.JsonConvert.SerializeObject(ValidatorBond.Row(x.Address)));
                Assert.Equal(Stake + 10M, BalanceOf(x));
                Assert.Empty(SlashDigest.AllEntries());
            });
        }
    }
}
