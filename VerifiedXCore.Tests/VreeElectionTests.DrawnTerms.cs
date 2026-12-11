using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Drawn committees (trust model item 11), from Globals.DrawnCommitteeHeight: every committee's term ends at the next
    /// seat change point, the next committee is drawn from the seats in force with the term's seed (CommitteeSeed) and
    /// ratified by them, and the rotation may be signed from the block the seed is fixed at, so the seats have the whole
    /// deadline to ratify it. Below Globals.TrustModelRepairHeight a term with no seed has no rotation: the committee lapses
    /// and the emergency election replaces it, reachable or not. From it the rotation draws as the emergency election would. Here change points come every 100 blocks, the gate is at H (a change point), so the
    /// first drawn term ends at H + 100, its rotation opens 30 blocks before and takes effect 12 after.
    /// </summary>
    public partial class VreeElectionTests
    {
        private const long DrawnLapse = H + 100;
        private const long DrawnOpens = DrawnLapse - 30;
        private const string DrawnSeed = "5eed5eed5eed5eed5eed5eed5eed5eed5eed5eed5eed5eed5eed5eed5eed5eed";

        private sealed class DrawnGates : IDisposable
        {
            private readonly SeatGates _seats;
            private readonly (long, long, long) _prior = (Globals.DrawnCommitteeHeight, Globals.CommitteeSeedDeadlineBlocks, Globals.TrustModelRepairHeight);
            public DrawnGates(long drawn)
            {
                _seats = new SeatGates(roles: 0);
                Globals.DrawnCommitteeHeight = drawn;
                Globals.CommitteeSeedDeadlineBlocks = 30;
            }
            public void Dispose()
            {
                (Globals.DrawnCommitteeHeight, Globals.CommitteeSeedDeadlineBlocks, Globals.TrustModelRepairHeight) = _prior;
                _seats.Dispose();
            }
        }

        private static void SeedFor(long termStart, string seed) =>
            DbContext.DB_BtcAttest.GetCollection<CommitteeSeedRow>(CommitteeSeed.Collection).Upsert(new CommitteeSeedRow
            {
                TermStartHeight = termStart, CommittedAtHeight = termStart - 100, BitcoinHeight = 1, Seed = seed, SeedFixedAtHeight = termStart - 30,
            });

        /// <summary>The seats in force at the drawn lapse: the electors and the committee.</summary>
        private void SeatsForTheDrawnTerm()
        {
            SeatsInForceAt(DrawnLapse, _electors.Concat(_committee).Select(m => m.Address));
            SeatsInForceAt(DrawnLapse + 50, _electors.Concat(_committee).Select(m => m.Address)); // the set taken at the lapse
        }

        [Fact]
        public void BelowTheGate_AnOrdinaryCommitteeHasNoTerm_FromIt_ItEndsAtTheNextChangePoint()
        {
            using var gates = new DrawnGates(long.MaxValue);
            Assert.Null(VreeElection.TermOf(CasterMembershipStore.GetCurrent(), CasterMembershipStore.GetBySeq));

            Globals.DrawnCommitteeHeight = H;
            var term = VreeElection.TermOf(CasterMembershipStore.GetCurrent(), CasterMembershipStore.GetBySeq)!;
            Assert.Equal(VreeElection.DrawnTermChangeType, term.ChangeType);
            Assert.Equal(DrawnLapse, term.LapseHeight);
            Assert.Equal(DrawnOpens, VreeElection.RotationOpensAt(term));

            // A committee whose term started past a change point ends at the one after it.
            Globals.DrawnCommitteeHeight = H + 40;
            Assert.Equal(DrawnLapse, VreeElection.TermOf(CasterMembershipStore.GetCurrent(), CasterMembershipStore.GetBySeq)!.LapseHeight);
        }

        [Fact]
        public void TheRotation_OpensAtTheSeedsBlock_IsDrawnFromTheSeatsWithTheSeed_AndIsRatifiedByThem()
        {
            using var gates = new DrawnGates(H);
            SeatsForTheDrawnTerm();
            SeedFor(DrawnLapse, DrawnSeed);
            VreeElection.ClearCachesForTests();

            StallAt(DrawnOpens - 1, 5);
            Assert.Null(View()); // not open yet, and the chain is not stalled

            StallAt(DrawnOpens, 5);
            var view = View();
            Assert.True(view.IsRotation);
            Assert.Equal(DrawnOpens, view.OpensAt);
            // Under its own epoch hash, never a block's: an emergency at this very block keys its signatures apart.
            Assert.NotEqual(VrfSeed.BlockHashAt(DrawnOpens), view.Epoch.EpochHash);
            Assert.Equal(VreeElection.RotationEpochHash(VreeElection.TermOf(_head, CasterMembershipStore.GetBySeq)!, VrfSeed.BlockHashAt), view.Epoch.EpochHash);
            Assert.Equal(DrawnLapse + VreeElection.HandoverBlocks, view.EffectiveFor(0));
            Assert.Null(view.RungClosed(0));
            // The candidates are the seats in force less the outgoing committee, in the seed's order.
            Assert.Equal(_electors.Select(m => m.Address).OrderBy(a => a, StringComparer.Ordinal), view.Epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal));
            Assert.Equal(VreeElection.Ranked(DrawnSeed, _electors.Select(m => m.Address)), view.Epoch.Ranked);

            StallAt(DrawnOpens + 10, 5);
            var rotation = Ratified(0);
            Assert.True(CasterMembershipStore.TryAppend(rotation, out var why), why);
            Assert.Equal(DrawnLapse + VreeElection.HandoverBlocks, rotation.EffectiveFromHeight);
            Assert.Equal(VreeElection.Ranked(DrawnSeed, _electors.Select(m => m.Address)).Take(VreeElection.RungSize).OrderBy(a => a, StringComparer.Ordinal),
                rotation.Casters.Select(c => c.Address));

            // The rotation starts the next term, which ends at the change point after.
            Assert.Equal(DrawnLapse + 100, VreeElection.TermOf(rotation, CasterMembershipStore.GetBySeq)!.LapseHeight);
        }

        [Fact]
        public void AnotherSeed_DrawsAnotherCommittee()
        {
            using var gates = new DrawnGates(H);
            SeatsForTheDrawnTerm();
            SeedFor(DrawnLapse, DrawnSeed);
            VreeElection.ClearCachesForTests();
            StallAt(DrawnOpens, 5);
            var first = View().Epoch.Ranked;

            SeedFor(DrawnLapse, new string('c', 64));
            VreeElection.ClearCachesForTests();
            var second = View().Epoch.Ranked;
            Assert.Equal(first.OrderBy(a => a, StringComparer.Ordinal), second.OrderBy(a => a, StringComparer.Ordinal));
            Assert.NotEqual(first, second);
        }

        [Fact]
        public void WhileTheRotationIsRatified_TheOutgoingCommitteeChangesNothing()
        {
            using var gates = new DrawnGates(H);
            SeatsForTheDrawnTerm();
            SeedFor(DrawnLapse, DrawnSeed);
            StallAt(DrawnOpens + 5, 5);
            var promoted = Signed(Ordinary(HeadSeq + 1, DrawnOpens + 6, _head.RecordHash, _committee.Take(4).Append(_electors[0])), _committee.Take(3));
            Assert.False(CasterMembershipStore.TryAppend(promoted, out var why));
            Assert.Contains("term ended", why);
        }

        [Fact]
        public void BelowTheRepairHeight_ATermWithNoSeed_LapsesIntoTheEmergencyElection_ReachableOrNot()
        {
            using var gates = new DrawnGates(H);
            Globals.TrustModelRepairHeight = long.MaxValue;
            SeatsForTheDrawnTerm();
            VreeElection.ClearCachesForTests();

            StallAt(DrawnOpens, 5);
            Assert.Null(View()); // no seed, no rotation

            // The outgoing committee certifies through the handover, and nothing after it.
            var signers = _committee.Take(3).ToList();
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(BlockAt(DrawnLapse + VreeElection.HandoverBlocks, "p", 0, signers)));
            Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(BlockAt(DrawnLapse + VreeElection.HandoverBlocks + 1, "p", 0, signers)));

            // Once the chain stalls on it, the electors may replace it even though it still answers.
            StallAt(DrawnLapse + VreeElection.HandoverBlocks, 400);
            var view = View();
            Assert.False(view.IsRotation);
            Assert.True(view.GoverningLapsed);
            var facts = new VreeElection.SignFacts { IsElector = true, CommitteeUnreachable = false, SurveyFresh = true };
            Assert.Null(VreeElection.SignRefusal(view, 0, facts));
        }

        private static void EmergencySeedFor(long height, string seed) =>
            DbContext.DB_BtcAttest.GetCollection<EmergencySeedRow>(CommitteeSeed.EmergencyCollection).Upsert(new EmergencySeedRow
            {
                Epoch = VrfSeed.Epoch(height), Seed = seed, SeedFixedAtHeight = 1,
            });

        /// <summary>
        /// From the repair height a term with no Bitcoin seed (no vault event moved the attested tip in time) still rotates:
        /// it draws with the emergency seed of its opening block's VRF epoch, the rotation is ratified and appended like any
        /// other, and the committee hands over at the lapse with no stall.
        /// </summary>
        [Fact]
        public void FromTheRepairHeight_ATermWithNoBitcoinSeed_RotatesWithTheEmergencySeed_AndIsRatified()
        {
            using var gates = new DrawnGates(H);
            Globals.TrustModelRepairHeight = H;
            SeatsForTheDrawnTerm();
            const string emergency = "e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3e3";
            EmergencySeedFor(DrawnOpens, emergency);
            VreeElection.ClearCachesForTests();

            var term = VreeElection.TermOf(_head, CasterMembershipStore.GetBySeq)!;
            Assert.Equal((emergency, VreeElection.RotationSeedSource.Emergency), VreeElection.RotationSeed(term));

            StallAt(DrawnOpens, 5);
            var view = View();
            Assert.True(view.IsRotation);
            Assert.Equal(VreeElection.Ranked(emergency, _electors.Select(m => m.Address)), view.Epoch.Ranked);

            StallAt(DrawnOpens + 10, 5);
            var rotation = Ratified(0);
            Assert.True(CasterMembershipStore.TryAppend(rotation, out var why), why);
            Assert.Equal(DrawnLapse + VreeElection.HandoverBlocks, rotation.EffectiveFromHeight);
            Assert.Equal(VreeElection.Ranked(emergency, _electors.Select(m => m.Address)).Take(VreeElection.RungSize).OrderBy(a => a, StringComparer.Ordinal),
                rotation.Casters.Select(c => c.Address));
        }

        /// <summary>
        /// With neither the term's Bitcoin seed nor its epoch's emergency seed, the rotation draws with the VFX anchor material
        /// of its opening block, the last step of the emergency election's order, which every chain has.
        /// </summary>
        [Fact]
        public void FromTheRepairHeight_WithNoBitcoinOrEmergencySeed_TheRotationDrawsWithTheAnchorMaterial()
        {
            using var gates = new DrawnGates(H);
            Globals.TrustModelRepairHeight = H;
            SeatsForTheDrawnTerm();
            EmergencySeedFor(DrawnOpens, "");
            VreeElection.ClearCachesForTests();

            var term = VreeElection.TermOf(_head, CasterMembershipStore.GetBySeq)!;
            var (seed, source) = VreeElection.RotationSeed(term);
            Assert.Equal(VreeElection.RotationSeedSource.Anchor, source);
            Assert.Equal(VrfSeed.SeedMaterialAt(VrfSeed.AnchorHeight(DrawnOpens)), seed);

            StallAt(DrawnOpens, 5);
            Assert.True(View().IsRotation);
            Assert.Equal(VreeElection.Ranked(seed!, _electors.Select(m => m.Address)), View().Epoch.Ranked);
        }

        /// <summary>
        /// The term's own Bitcoin seed, when fixed, comes first whatever the repair height; and the fallback is judged at the
        /// block the rotation opens at, so a rotation that opened below the repair height has none.
        /// </summary>
        [Fact]
        public void TheBitcoinSeedComesFirst_AndTheFallbackIsJudgedAtTheOpeningBlock()
        {
            using var gates = new DrawnGates(H);
            Globals.TrustModelRepairHeight = H;
            SeatsForTheDrawnTerm();
            EmergencySeedFor(DrawnOpens, new string('e', 64));
            SeedFor(DrawnLapse, DrawnSeed);
            VreeElection.ClearCachesForTests();
            var term = VreeElection.TermOf(_head, CasterMembershipStore.GetBySeq)!;
            Assert.Equal((DrawnSeed, VreeElection.RotationSeedSource.Bitcoin), VreeElection.RotationSeed(term));

            DbContext.DB_BtcAttest.GetCollection<CommitteeSeedRow>(CommitteeSeed.Collection).Delete(DrawnLapse);
            Globals.TrustModelRepairHeight = DrawnOpens + 1;
            VreeElection.ClearCachesForTests();
            Assert.Equal(((string?)null, VreeElection.RotationSeedSource.None), VreeElection.RotationSeed(term));
            StallAt(DrawnOpens, 5);
            Assert.Null(View());

            Globals.TrustModelRepairHeight = DrawnOpens;
            VreeElection.ClearCachesForTests();
            Assert.Equal(VreeElection.RotationSeedSource.Emergency, VreeElection.RotationSeed(term).Source);
            Assert.True(View().IsRotation);
        }

        /// <summary>
        /// A stall inside the rotation's signing window, before the lapse, is an emergency: the rotation's later rungs would
        /// take effect at the tip, below the lapse, where no block could carry them.
        /// </summary>
        [Fact]
        public void AStallBeforeTheLapse_IsAnEmergency_AndTheRotationsLaterRungsWaitForTheLapse()
        {
            using var gates = new DrawnGates(H);
            SeatsForTheDrawnTerm();
            SeedFor(DrawnLapse, DrawnSeed);
            VreeElection.ClearCachesForTests();

            StallAt(DrawnOpens + 10, 5);
            var rotation = View();
            Assert.True(rotation.IsRotation);
            Assert.Equal("a rotation's later rungs open at the lapse", rotation.RungClosed(1));
            // The rotation is drawn from what the chain held when it opened, not from the lapse still ahead.
            Assert.Equal(DrawnOpens, rotation.Epoch.BondHeight);

            StallAt(DrawnOpens + 10, 400);
            var stalled = View();
            Assert.False(stalled.IsRotation);
            Assert.Equal(VreeElection.EmergencyElectionChangeType, stalled.Epoch.ChangeType);

            // A stall at the opening block itself: the emergency is keyed apart from the rotation some electors signed.
            StallAt(DrawnOpens, 5);
            var rotationAtOpening = View();
            StallAt(DrawnOpens, 400);
            var emergencyAtOpening = View();
            Assert.True(rotationAtOpening.IsRotation);
            Assert.False(emergencyAtOpening.IsRotation);
            Assert.NotEqual(rotationAtOpening.Epoch.EpochHash, emergencyAtOpening.Epoch.EpochHash);
        }

        /// <summary>
        /// Below the repair height, after a seedless term lapses, a ratified emergency rung not yet in effect does not hide the
        /// lapse: the committee stalled at the tip is still the lapsed one, so the electors may sign the next rung.
        /// </summary>
        [Fact]
        public void APendingEmergencyRung_DoesNotHideTheLapsedCommitteeAtTheTip()
        {
            using var gates = new DrawnGates(H);
            Globals.TrustModelRepairHeight = long.MaxValue;
            SeatsForTheDrawnTerm();
            VreeElection.ClearCachesForTests();
            StallAt(DrawnLapse + VreeElection.HandoverBlocks, 400);
            var rung0 = Ratified(0);
            Assert.True(CasterMembershipStore.TryAppend(rung0, out var why), why);
            Assert.True(rung0.EffectiveFromHeight > Globals.LastBlock.Height);

            StallAt(DrawnLapse + VreeElection.HandoverBlocks, 500);
            var view = View();
            Assert.True(view.GoverningLapsed);
            var facts = new VreeElection.SignFacts { IsElector = true, CommitteeUnreachable = false, SurveyFresh = true };
            Assert.DoesNotContain("rule 3", VreeElection.SignRefusal(view, 1, facts) ?? "");
        }

        [Fact]
        public void FromTheGate_TheEmergencyElection_DrawsWithTheBitcoinSeedFixedAnEpochAhead()
        {
            using var gates = new DrawnGates(H);
            SeatsInForceAt(H, _electors.Concat(_committee).Select(m => m.Address));
            DbContext.DB_BtcAttest.GetCollection<EmergencySeedRow>(CommitteeSeed.EmergencyCollection).Upsert(new EmergencySeedRow
            {
                Epoch = VrfSeed.Epoch(H), Seed = DrawnSeed, SeedFixedAtHeight = 1,
            });
            VreeElection.ClearCachesForTests();
            var drawn = VreeElection.EpochForStall(H, "h")!;
            Assert.Equal(DrawnSeed, drawn.Seed);
            Assert.Equal(VreeElection.Ranked(DrawnSeed, _electors.Select(m => m.Address)), drawn.Ranked);

            // Below the gate the anchor's material, as before.
            Globals.DrawnCommitteeHeight = long.MaxValue;
            VreeElection.ClearCachesForTests();
            var anchorMaterial = VreeElection.EpochForStall(H, "h")!.Seed;
            Assert.NotEqual(DrawnSeed, anchorMaterial);

            // From the gate, an epoch whose Bitcoin seed was not ready at its anchor draws with the anchor's material too.
            Globals.DrawnCommitteeHeight = H;
            DbContext.DB_BtcAttest.GetCollection<EmergencySeedRow>(CommitteeSeed.EmergencyCollection).Upsert(new EmergencySeedRow
            {
                Epoch = VrfSeed.Epoch(H), Seed = "", SeedFixedAtHeight = 1,
            });
            VreeElection.ClearCachesForTests();
            Assert.Equal(anchorMaterial, VreeElection.EpochForStall(H, "h")!.Seed);
        }

        /// <summary>
        /// The first drawn term starts at the gate. Where that is also the seats' first change point, no set is in force at
        /// the term's start (the set taken there governs the blocks after it). From the repair height the fill order reads the
        /// first set there, so a vacant seat in the first term can be filled; below it the term has no fill order.
        /// </summary>
        [Fact]
        public void TheFirstTermFromTheSeatsFirstChangePoint_HasAFillOrder_FromTheRepairHeight()
        {
            using var gates = new DrawnGates(H);
            var prior = Globals.SeatPopulationHeight;
            try
            {
                Globals.SeatPopulationHeight = H;
                var seats = _electors.Concat(_committee).Select(m => m.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow { ChangePointHeight = H, Members = seats });
                VreeElection.ClearCachesForTests();
                var term = VreeElection.TermOf(_head, CasterMembershipStore.GetBySeq)!;
                Assert.Equal(H, term.EffectiveFromHeight);
                Assert.Null(ValidatorSeats.SetInForceAt(H));

                Globals.TrustModelRepairHeight = H;
                var order = VreeElection.FillOrder(term, _head)!;
                Assert.Equal(seats.Count, order.Count);
                Assert.Contains(VreeElection.NextFill(_head, CasterMembershipStore.GetBySeq), seats);

                Globals.TrustModelRepairHeight = H + 1;
                Assert.Null(VreeElection.FillOrder(term, _head));
                Assert.Null(VreeElection.NextFill(_head, CasterMembershipStore.GetBySeq));
            }
            finally { Globals.SeatPopulationHeight = prior; }
        }

        [Fact]
        public void BeforeItsTermEnds_AReachableCommitteeIsNotReplaced()
        {
            using var gates = new DrawnGates(H);
            SeatsForTheDrawnTerm();
            VreeElection.ClearCachesForTests();
            StallAt(H + 50, 400);
            var view = View();
            Assert.False(view.GoverningLapsed);
            var facts = new VreeElection.SignFacts { IsElector = true, CommitteeUnreachable = false, SurveyFresh = true };
            Assert.Equal("rule 3: the committee is reachable", VreeElection.SignRefusal(view, 0, facts));
        }
    }
}
