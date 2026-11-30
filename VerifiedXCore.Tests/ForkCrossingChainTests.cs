using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Fork choice refuses a reorg that would cross a ratified election this node's branch is under. It read that from the
    /// newest record this node held, so two honest nodes with the same blocks and different held records made opposite
    /// choices: one holding an election no block carried refused a reorg its peers took, and one without a carried election
    /// took a reorg its peers refused. From the membership chain's start the records are the ones the branch's blocks carry;
    /// before it, this node's records decide as before. Through ForkDetectionService.CrossingRefusalAt, which the fork
    /// resolution calls.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ForkCrossingChainTests : MembershipChainTestBase
    {
        private readonly long _priorVree = Globals.VreeActivationHeight;
        private CasterMembershipRecord _anchor = null!;
        private CasterMembershipRecord _election = null!;

        public override void Dispose()
        {
            Globals.VreeActivationHeight = _priorVree;
            base.Dispose();
        }

        /// <summary>The chain starts with the anchor, one more block follows, and an election takes effect at that block.</summary>
        private async Task StartTheChain()
        {
            await Start();
            _anchor = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { _anchor })), false));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(Casters.Take(3), null)), false)); // certified by the anchor's committee
            Globals.VreeActivationHeight = 1; // elections count from here: the blocks above are judged without them
            _election = Record(_anchor.RecordSeq + 1, Tip, _anchor.RecordHash, Casters.Skip(1), VreeElection.EmergencyElectionChangeType);
        }

        /// <summary>The block at the tip carries the election: its row, as MembershipChain.WriteRow notes a valid carried record.</summary>
        private void TheChainCarriesTheElection()
        {
            DbContext.DB!.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain").Upsert(new MembershipChain.ChainRow
            {
                Id = Tip, BlockHash = Globals.LastBlock.Hash, IsRun = false, Records = new List<CasterMembershipRecord> { _election },
            });
            MembershipChain.ResetForTests();
            Assert.Equal(_election.RecordHash, MembershipChain.RecordFor(Tip + 1)!.RecordHash);
        }

        private static void Drop(CasterMembershipRecord r)
        {
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(r.RecordSeq);
            CasterMembershipStore.InvalidateCache();
        }

        /// <summary>A block of the other branch at the divergence, without a record that could outrank anything.</summary>
        private Block OtherBranch() => NextBlock(null, null);

        [Fact]
        public async Task AnElectionOnlyHeldHere_DoesNotRefuseAReorgThatNodesWithoutItTake()
        {
            await StartTheChain();
            var divergence = Tip;
            var remote = OtherBranch();

            Hold(_election);   // held, and no block carries it
            Assert.NotNull(VreeElection.CrossingRefusal(CasterMembershipStore.GetCurrent(), divergence, Tip, remote, CasterMembershipStore.GetBySeq)); // what was read before
            var holding = ForkDetectionService.CrossingRefusalAt(divergence, Tip, remote);

            Drop(_election);
            var without = ForkDetectionService.CrossingRefusalAt(divergence, Tip, remote);

            Assert.Null(holding);
            Assert.Null(without);
        }

        [Fact]
        public async Task AnElectionTheChainCarries_RefusesTheReorg_WhetherOrNotThisNodeHoldsIt()
        {
            await StartTheChain();
            TheChainCarriesTheElection();
            var divergence = Tip;
            var remote = OtherBranch();

            Drop(_election);   // this node never adopted it
            Assert.Null(VreeElection.CrossingRefusal(CasterMembershipStore.GetCurrent(), divergence, Tip, remote, CasterMembershipStore.GetBySeq)); // what was read before
            var without = ForkDetectionService.CrossingRefusalAt(divergence, Tip, remote);

            Hold(_election);
            var holding = ForkDetectionService.CrossingRefusalAt(divergence, Tip, remote);

            Assert.NotNull(without);
            Assert.NotNull(holding);
            Assert.Null(ForkDetectionService.CrossingRefusalAt(Tip + 1, Tip + 1, remote)); // a fork above the election is an ordinary one
        }

        // ── Below the chain's anchor ───────────────────────────────────────────────────────────

        /// <summary>
        /// An election this node held before the chain started (seq 2, at the height <see cref="StartBelow"/> returns), and an
        /// anchor that names <paramref name="anchorNames"/> as its predecessor. The chain starts with the anchor.
        /// </summary>
        private async Task<(CasterMembershipRecord Election, long Divergence)> StartBelow(Func<CasterMembershipRecord, string> anchorNames, bool holdTheElection = true)
        {
            await Start();
            var election = Record(2, Tip, "p1", Casters.Skip(1), VreeElection.EmergencyElectionChangeType);
            if (holdTheElection) Hold(election);
            _anchor = Record(3, Tip, anchorNames(election), Casters.Take(4), "Promotion", Casters[3].Address);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { _anchor })), false));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(Casters.Take(3), null)), false));
            Globals.VreeActivationHeight = 1;
            return (election, election.EffectiveFromHeight);
        }

        [Fact]
        public async Task AnElectionBelowTheAnchor_ThatTheAnchorNames_RefusesTheReorg()
        {
            var (_, divergence) = await StartBelow(e => e.RecordHash);
            Assert.NotNull(ForkDetectionService.CrossingRefusalAt(divergence, Tip, OtherBranch()));
        }

        [Fact]
        public async Task AHeldRecordBelowTheAnchor_OfAnotherHistory_IsNotRead()
        {
            var (_, divergence) = await StartBelow(_ => "a-record-of-another-history");
            Assert.Null(ForkDetectionService.CrossingRefusalAt(divergence, Tip, OtherBranch()));
        }

        [Fact]
        public async Task NoHeldRecordBelowTheAnchor_EndsTheWalk()
        {
            var (_, divergence) = await StartBelow(e => e.RecordHash, holdTheElection: false);
            Assert.Null(ForkDetectionService.CrossingRefusalAt(divergence, Tip, OtherBranch()));
        }

        [Fact]
        public async Task BeforeTheChainStarts_TheRecordsThisNodeHoldsDecide_AsBefore()
        {
            Globals.VreeActivationHeight = 1;
            await Start();
            var anchor = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
            Hold(anchor);
            var election = Record(anchor.RecordSeq + 1, Tip, anchor.RecordHash, Casters.Skip(1), VreeElection.EmergencyElectionChangeType);
            Hold(election);

            Assert.False(MembershipChain.ActiveAt(Tip + 1));
            Assert.NotNull(ForkDetectionService.CrossingRefusalAt(Tip, Tip, NextBlock(null, null)));
        }
    }
}
