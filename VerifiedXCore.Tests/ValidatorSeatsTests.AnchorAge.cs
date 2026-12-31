using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A chain that starts with the seats is younger than the seat age. From Globals.SeatAnchorAgeHeight the bonds funded by the seat
    /// anchor are aged at once, so its first validators are seats from the start; everybody funded later waits the whole age.
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        private const long FullAge = 204_000;

        [Theory]
        [InlineData(1, 500, 1, 600, -13_899, 1)]
        [InlineData(400, 500, 400, 600, -13_899, 2)]
        [InlineData(400, 500, 0, 600, -13_899, 2)]
        [InlineData(400, 500, 1, 600, -13_899, 2)]
        [InlineData(14_300, 14_400, 14_300, 14_500, 1, 2)]
        public async Task AnchorAge_TheFirstTenSitAndRemainEligibleToSign(long grandfather, long bond, long anchor, long seats, long funded, long registered)
        {
            await StartWithBonds(grandfather, bond, anchor, seats, registered);
            await Apply(seats);

            Assert.Equal(_old.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal), Members(seats));
            foreach (var v in _old)
            {
                Assert.Equal(funded, ValidatorBond.Row(v.Address)!.FundedSinceHeight);
                Assert.Equal(funded, ValidatorSeats.Row(v.Address)!.AgedAtHeight);
                Assert.True(ValidatorSeats.MaySitBy(v.Address, seats));
                Assert.True(ValidatorBond.AgedAt(ValidatorBond.Row(v.Address), seats + 1));
            }
            var active = VBTCValidatorRegistry.GetActiveValidatorsAt(seats);
            Assert.Equal(10, ValidatorBond.SignerEligible(active, seats + 1).Count);
            Assert.Equal(10, ValidatorBond.CeremonyEligible(active, seats + 1).Count);
            Assert.Equal(10, ValidatorBond.CeremonyEligibleBefore(active, seats + 1).Count);
        }

        /// <summary>The first validators' bonds and ages are dated before block 0. The feed tells them in the blocks that recorded them, so a reader that asks from block to block gets each once.</summary>
        [Fact]
        public async Task AnchorAge_TheFeedTellsTheFirstValidatorsBondsAndAges_WhenTheyWereRecorded()
        {
            await StartWithBonds(400, 500, 400, 600);
            var first = _old.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            Assert.Empty(SeatNotices.Events(0, 500));
            Assert.Equal(first.Select(a => new SeatNotices.SeatEvent(501, SeatNotices.BondFunded, a, -13_899)), SeatNotices.Events(500, 501));
            Assert.Empty(SeatNotices.Events(501, 599));
            await Apply(600);
            var started = SeatNotices.Events(599, 600);
            Assert.Equal(first, started.Where(e => e.Kind == SeatNotices.SeatAged && e.Height == 600 && e.At == -13_899).Select(e => e.Address));
            Assert.Equal(first, started.Where(e => e.Kind == SeatNotices.EnteredP && e.Height == 600).Select(e => e.Address));
            Assert.Equal(20, started.Count);
            Assert.Equal(30, SeatNotices.Events(0, 600).Count);
        }

        private async Task StartWithBonds(long grandfather, long bond, long anchor, long seats, long registered = 2, V? later = null)
        {
            ResetForFirstSeats();
            Globals.ValidatorBondGrandfatherHeight = grandfather;
            Globals.ValidatorBondHeight = bond;
            Globals.SeatAnchorHeight = anchor;
            Globals.SeatPopulationHeight = Globals.SeatRolesHeight = seats;
            await Apply(0);
            if (registered > 1) await Apply(1);
            await Apply(registered, _old.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER)).ToArray());
            if (grandfather > 3) await Apply(grandfather - 1, Heartbeats(_old));
            if (later != null) await Apply(grandfather + 1, LifecycleTx(later, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            await Apply(bond - 20, Heartbeats(_old));
            await Apply(bond);
            await Apply(bond + 1);
        }

        private static void ResetForFirstSeats()
        {
            BlockchainData.GetBlocks().DeleteAllSafe();
            VBTCValidatorRegistry.InvalidateCache();
            Globals.LastBlock = new Block { Height = -1 };
            Globals.SeatAnchorAgeHeight = 0;                       // as on mainnet
            Globals.SeatAgeBlocks = FullAge;
            Globals.SeatChangePointBlocks = 7_200;
            Globals.SeatJoinWindowBlocks = FullAge;
            Globals.SeatSignOfLifeBlocks = Globals.SeatSuspendBlocks = 21_600;
            Globals.SeatSuspendedExitBlocks = FullAge;
            Globals.SeatLeaveWindowBlocks = 7_200;
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task AnchorAge_StartingBondsAndSeatsBeforeRegistrationGivesNoFirstSeats(long start)
        {
            ResetForFirstSeats();
            Globals.ValidatorBondHeight = Globals.SeatPopulationHeight = Globals.SeatRolesHeight = start;
            Globals.ValidatorBondGrandfatherHeight = Globals.SeatAnchorHeight = start;
            await Apply(0);
            await Apply(1);
            await Apply(2, _old.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER)).ToArray());
            await Apply(100);
            Assert.Empty(Members(start));
            Assert.Equal(100, ValidatorBond.Row(_old[0].Address)!.FundedSinceHeight);
            Assert.False(ValidatorBond.IsAged(_old[0].Address, 600));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task AnchorAge_SeatsAloneDoNotAgeTheSignersRegisteredAtTwo(long grandfather)
        {
            await StartWithBonds(grandfather, 500, 550, 600);
            await Apply(600);
            Assert.Equal(10, Members(600).Count);
            var active = VBTCValidatorRegistry.GetActiveValidatorsAt(600);
            Assert.Equal(10, active.Count);
            Assert.Empty(ValidatorBond.SignerEligible(active, 601));
            Assert.Empty(ValidatorBond.CeremonyEligible(active, 601));
            Assert.Equal(501, ValidatorBond.Row(_old[0].Address)!.FundedSinceHeight);
        }

        [Fact]
        public async Task AnchorAge_OnlyTheGrandfatheredTenEnterTheFirstSeatAndSignerSets()
        {
            var later = _late[0];
            await StartWithBonds(400, 500, 400, 600, later: later);
            Assert.Equal(501, ValidatorBond.Row(later.Address)!.FundedSinceHeight);
            await Apply(600);
            var expected = _old.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            Assert.Equal(expected, Members(600));
            var active = VBTCValidatorRegistry.GetActiveValidatorsAt(600);
            Assert.Contains(active, v => v.ValidatorAddress == later.Address);
            Assert.Equal(expected, FrostDkgAttestation.EligibleSet(false, 601, () => active).OrderBy(a => a, StringComparer.Ordinal));
            Globals.BitcoinAttestationRecordHeight = 601;
            await Apply(601);
            Assert.Equal(expected, BtcAttestStore.SignerSet(BtcAttestRules.EpochOf(601))!.Addresses);
        }

        [Fact]
        public async Task AnchorAge_FundingAt501WaitsAll204000BlocksAndThenTheNextChangePoint()
        {
            var later = _late[0];
            await StartWithBonds(400, 500, 400, 600, later: later);
            await Apply(600);
            Assert.Equal(501, ValidatorBond.Row(later.Address)!.FundedSinceHeight);
            Assert.DoesNotContain(later.Address, Members(600));
            var all = _old.Append(later);
            for (var at = 600L + Globals.SeatChangePointBlocks; at < 501 + FullAge; at += Globals.SeatChangePointBlocks)
            {
                await Apply(at - 1, Heartbeats(all));
                await Apply(at);
                Assert.DoesNotContain(later.Address, Members(at));
            }
            Assert.False(ValidatorSeats.MaySitBy(later.Address, 204_500));
            Assert.True(ValidatorSeats.MaySitBy(later.Address, 204_501));
            await Apply(209_399, Heartbeats(all));
            await Apply(209_400);
            Assert.Contains(later.Address, Members(209_400));
            Assert.Equal(204_501, ValidatorSeats.Row(later.Address)!.AgedAtHeight);
        }

        [Fact]
        public async Task AnchorAge_ZeroIsStillUnfundedAtTheFirstLook()
        {
            await StartWithBonds(14_300, 14_399, 14_300, 14_451);
            Assert.Equal(0, ValidatorBond.Row(_old[0].Address)!.FundedSinceHeight);
            await Apply(14_451);
            Assert.Empty(Members(14_451));
            Assert.Empty(ValidatorBond.SignerEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(14_451), 14_452));
        }

        [Theory]
        [InlineData(399, false)]
        [InlineData(400, true)]
        public async Task AnchorAge_OneBlockMakesTheDifferenceButNeverShortensTheCeremonyWait(long anchor, bool first)
        {
            Globals.SeatAnchorAgeHeight = Seats;
            Globals.SeatAgeBlocks = FullAge;
            Globals.SeatAnchorHeight = anchor;
            await BondEveryone();
            var v = _late[0];
            await Apply(580, Heartbeats(_old.Append(v)));
            await Apply(Seats);
            Assert.Equal(first, Members(Seats).Contains(v.Address));
            Assert.Equal(first, ValidatorSeats.MaySitBy(v.Address, 400 + FullAge - 1));
            Assert.True(ValidatorSeats.MaySitBy(v.Address, 400 + FullAge));
            Assert.False(ValidatorBond.IsAged(v.Address, 400 + ValidatorBond.CeremonyAgeBlocks - 1));
            Assert.True(ValidatorBond.IsAged(v.Address, 400 + ValidatorBond.CeremonyAgeBlocks));
            if (first) Assert.Equal(400, ValidatorSeats.Row(v.Address)!.AgedAtHeight);
            else
            {
                await Apply(204_280, Heartbeats(_old.Append(v)));
                await Apply(204_300);
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(v.Address)!.State);
                await Apply(204_380, Heartbeats(new[] { v }));
                await Apply(204_400);
                Assert.Contains(v.Address, Members(204_400));
                Assert.Equal(204_400, ValidatorSeats.Row(v.Address)!.AgedAtHeight);
            }
        }

        [Fact]
        public async Task AnchorAge_TheSameRowsReplayUntilTheFirstChangePointUnderTheRule()
        {
            Globals.SeatAgeBlocks = FullAge;
            await BondEveryone();
            await Apply(580, Heartbeats(_old));
            var db = DbContext.DB_BtcAttest;
            var rows = db.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
            var sets = db.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
            string Seed()
            {
                ValidatorSeats.OnBlockStart(Seats);
                return JsonConvert.SerializeObject(new { Rows = rows.FindAll().OrderBy(r => r.Address, StringComparer.Ordinal), Set = ValidatorSeats.SetAt(Seats) });
            }

            var original = Seed();
            rows.DeleteAll();
            sets.DeleteAll();
            Globals.SeatAnchorAgeHeight = Seats + 100;
            Assert.Equal(original, Seed());
            Assert.Empty(Members(Seats));
            Assert.False(ValidatorSeats.MaySitBy(_old[0].Address, Seats + 99));
            Assert.True(ValidatorSeats.MaySitBy(_old[0].Address, Seats + 100));
            ValidatorSeats.OnBlockStart(Seats + 100);
            Assert.Single(Members(Seats + 100));
            Assert.All(_old, v => Assert.Equal(201 - ValidatorBond.CeremonyAgeBlocks, ValidatorSeats.Row(v.Address)!.AgedAtHeight));
        }

        [Fact]
        public async Task AnchorAge_AFirstSeatCanReturnFromSuspensionBeforeThirtyDays()
        {
            Globals.SeatAnchorAgeHeight = Seats;
            Globals.SeatAgeBlocks = FullAge;
            await EightSeats();
            var v = _old[7];
            await Apply(850, Heartbeats(_old.Take(7)));
            await Apply(900);
            Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(v.Address)!.State);
            await Apply(950, Heartbeats(new[] { v }));
            await Apply(1_000);
            Assert.Contains(v.Address, Members(1_000));
            var row = ValidatorSeats.Row(v.Address)!;
            Assert.Equal(201 - ValidatorBond.CeremonyAgeBlocks, row.AgedAtHeight);
            Assert.Equal(Seats, ValidatorSeats.NewestFirstEntry(new[] { row }));
        }

        [Fact]
        public async Task AnchorAge_AnExitAndNewBondStartTheWaitAgain()
        {
            Globals.SeatAnchorAgeHeight = Seats;
            Globals.SeatAgeBlocks = FullAge;
            await EightSeats();
            var v = _old[0];
            await Apply(650, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            await Apply(700);
            Assert.Equal(700, ValidatorBond.Row(v.Address)!.ExitHeight);
            var registration = 701 + ValidatorBond.ExitWaitBlocks;
            await Apply(registration, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            var funded = (registration / 100 + 1) * 100;
            await Apply(funded);
            Assert.Equal(funded, ValidatorBond.Row(v.Address)!.FundedSinceHeight);
            Assert.False(ValidatorSeats.MaySitBy(v.Address, funded + FullAge - 1));
            Assert.True(ValidatorSeats.MaySitBy(v.Address, funded + FullAge));

            // The feed still tells the funding of the bond that ended, in the block that recorded it, beside the new one's.
            Assert.Equal(new[]
            {
                new SeatNotices.SeatEvent(BondRule + 1, SeatNotices.BondFunded, v.Address, BondRule + 1 - ValidatorBond.CeremonyAgeBlocks),
                new SeatNotices.SeatEvent(funded, SeatNotices.BondFunded, v.Address, funded),
            }, SeatNotices.Events(0, funded).Where(e => e.Kind == SeatNotices.BondFunded && e.Address == v.Address));
        }

        [Fact]
        public async Task AnchorAge_AnS3CReturnStillNeedsTheFullPublicAge()
        {
            Globals.SeatAnchorAgeHeight = Seats;
            Globals.SeatAgeBlocks = FullAge;
            await EightSeats();
            var v = _old[0];
            await Apply(650, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, isS3C: true));
            await Apply(700);
            Assert.True(ValidatorSeats.Row(v.Address)!.IsS3C);
            await Apply(750, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            await Apply(800);
            Assert.Equal(750, ValidatorSeats.Row(v.Address)!.PublicSinceHeight);
            Assert.Equal(SeatState.Out, ValidatorSeats.Row(v.Address)!.State);
            Assert.False(ValidatorSeats.MaySitBy(v.Address, 750 + FullAge - 1));
            Assert.True(ValidatorSeats.MaySitBy(v.Address, 750 + FullAge));
        }

        /// <summary>
        /// An anchor that is not before the first seats, as one left from another chain, credits nobody: a validator that bonds after the
        /// seats started, and was funded below that anchor, waits the whole age like the first ones.
        /// </summary>
        [Theory]
        [InlineData(599, true)]
        [InlineData(600, false)]
        [InlineData(7_841_361, false)]
        public async Task AnchorAge_AnAnchorNotBeforeTheFirstSeats_CreditsNobody(long anchor, bool credits)
        {
            var later = _late[0];
            await StartWithBonds(400, 500, anchor, 600);
            await Apply(600);
            Assert.Equal(credits ? 10 : 0, Members(600).Count);
            await Apply(650, LifecycleTx(later, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            await Apply(700);
            Assert.Equal(700, ValidatorBond.Row(later.Address)!.FundedSinceHeight);
            await Apply(7_700, Heartbeats(_old.Append(later)));
            await Apply(7_800);
            Assert.Equal(credits ? 10 : 0, Members(7_800).Count);
            Assert.False(ValidatorSeats.MaySitBy(later.Address, 700 + FullAge - 1));
            Assert.True(ValidatorSeats.MaySitBy(later.Address, 700 + FullAge));
        }

        /// <summary>
        /// The first validators of a new chain vote on finality from its first checkpoint, and when the first drawn term ends the seats
        /// outside the committee are enough to elect the next one. Without the rule there are no voters and no electors.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnchorAge_TheFirstSeatsVoteOnFinality_AndElectTheNextCommittee(bool rule)
        {
            var prior = (Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight, Globals.DrawnCommitteeHeight, Globals.TrustModelRepairHeight, Globals.VrfSeedHeight);
            try
            {
                await StartWithBonds(400, 500, 400, 600);
                if (!rule) Globals.SeatAnchorAgeHeight = long.MaxValue;
                Globals.FinalityVoteHeight = Globals.FinalityEnforceHeight = Globals.DrawnCommitteeHeight = 600;
                Globals.TrustModelRepairHeight = 0;
                Globals.VrfSeedHeight = 120;                                                       // the term's anchor is block 20
                await Apply(20);
                Assert.Equal(0, 600 % Globals.FinalityEpochBlocks);
                await Apply(600);
                await Apply(601);
                var first = 600 / Globals.FinalityEpochBlocks;
                Assert.True(Finality.Checkpoint(first)!.Final);
                var voters = Finality.VotersFor(first, first + 1);
                Assert.Equal(rule ? _old.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal) : Enumerable.Empty<string>(), voters);

                // Five of the ten sit on the committee whose term the first change point after the start ends.
                var committee = new CasterMembershipRecord
                {
                    RecordSeq = 0, EffectiveFromHeight = 1, ChangeType = "Genesis",
                    Casters = _old.Take(5).Select(v => new CasterInfo { Address = v.Address }).ToList(),
                };
                var term = VreeElection.TermOf(committee, _ => null)!;
                Assert.Equal(7_800, term.LapseHeight);
                await Apply(VreeElection.RotationOpensAt(term) - 1, Heartbeats(_old));
                await Apply(VreeElection.RotationOpensAt(term));
                VreeElection.ClearCachesForTests();
                var election = VreeElection.EpochForRotation(term, committee)!;
                Assert.Equal(!rule, election.Dark);
                Assert.Equal(rule ? _old.Skip(5).Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal) : Enumerable.Empty<string>(),
                    election.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal));
                if (rule) Assert.Equal(VreeElection.RungSize, VreeElection.RungMembers(election.Ranked, 0).Count);
            }
            finally
            {
                VreeElection.ClearCachesForTests();
                (Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight, Globals.DrawnCommitteeHeight, Globals.TrustModelRepairHeight, Globals.VrfSeedHeight) = prior;
            }
        }

        /// <summary>
        /// One of the first validators that blocks showed no sign of life of when the seats started comes in through the queue once it
        /// shows one, at the pace and without the wait. One funded after the anchor sent the same heartbeats and stays out.
        /// </summary>
        [Fact]
        public async Task AnchorAge_AFirstValidatorAwayAtTheStart_EntersThroughTheQueueWithoutTheWait()
        {
            Globals.SeatAnchorAgeHeight = 0;
            Globals.SeatAgeBlocks = FullAge;
            await EightSeats();
            var away = _old.Skip(8).Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            Assert.All(away, a => Assert.Null(ValidatorSeats.Row(a)));
            await Apply(650, Heartbeats(_old.Concat(_late)));
            await Apply(700);
            Assert.Equal(_old.Take(8).Select(v => v.Address).Append(away[0]).OrderBy(a => a, StringComparer.Ordinal), Members(700));
            Assert.Equal(SeatState.Queued, ValidatorSeats.Row(away[1])!.State);
            await Apply(750, Heartbeats(_old.Concat(_late)));
            await Apply(800);
            Assert.Equal(_old.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal), Members(800));
            Assert.All(_late, v => Assert.Equal(SeatState.Out, ValidatorSeats.Row(v.Address)!.State));
        }

        /// <summary>
        /// A node that goes back to a snapshot from below the height and applies its blocks again across it has the same seats and sets as
        /// the node that applied them once, down to the stored bytes.
        /// </summary>
        [Fact]
        public async Task AnchorAge_ANodeRestoredFromBelowTheHeight_HasTheSameSeatsAcrossIt()
        {
            Globals.SeatAnchorAgeHeight = 700;
            Globals.SeatAgeBlocks = FullAge;
            await BondEveryone();
            await Apply(580, Heartbeats(_old));
            await Apply(Seats);
            Assert.Empty(Members(Seats));                                                            // below the height nobody is aged
            await Apply(690, Heartbeats(_old.Concat(_late)));
            StateTreiStatusService.SetSynced(690);
            await StateSnapshotService.UpdateCycleAsync(690, Globals.LastBlock.Hash);
            for (var h = 691L; h <= 800; h++) await Apply(h, h == 750 ? Heartbeats(_old.Concat(_late)) : Array.Empty<Transaction>());
            Assert.Single(Members(700));
            Assert.Equal(2, Members(800).Count);
            Assert.All(_late, v => Assert.Equal(SeatState.Out, ValidatorSeats.Row(v.Address)!.State));

            var live = SeatTables();
            Assert.True(await Utilities.SnapshotRestoreUtility.TryRestoreAsync(800));
            Assert.Equal(690, StateSnapshotService.GetSlots().Where(s => s.Status == SnapshotSlotStatus.Valid).Max(s => s.Height));
            Assert.Equal(live, SeatTables());
        }

        /// <summary>The seats and their sets as the store keeps them.</summary>
        private static string SeatTables() => string.Join("\n", new[] { ValidatorSeats.Collection, ValidatorSeats.SetsCollection }
            .SelectMany(name => DbContext.DB_BtcAttest.GetCollection(name).FindAll().Select(d => LiteDB.JsonSerializer.Serialize(d)).OrderBy(d => d, StringComparer.Ordinal)));
    }
}
