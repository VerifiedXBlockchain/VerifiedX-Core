using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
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
        // A fork correction approves the certified block's hash for its height (ForkCorrectionService.ApproveCertified); the
        // approved hashes outlive the test, and a later test's block at that height was refused as not the approved one.
        private readonly KeyValuePair<long, string>[] _priorApproved = Globals.CasterApprovedBlockHashDict.ToArray();
        private CasterMembershipRecord _anchor = null!;
        private CasterMembershipRecord _election = null!;

        public override void Dispose()
        {
            Globals.VreeActivationHeight = _priorVree;
            Globals.CasterApprovedBlockHashDict.Clear();
            foreach (var (height, hash) in _priorApproved) Globals.CasterApprovedBlockHashDict[height] = hash;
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

        /// <summary>
        /// A reorg waits for a block validation already under way before it rewinds. A block that validation commits meanwhile
        /// is counted: the reorg rolls back to the divergence from the tip it finds, not the tip it started at, and adopts the
        /// other branch.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task AReorg_CountsABlockCommittedWhileItWaited()
        {
            await StartTheChain();
            var divergence = Tip + 1;
            var mine = NextBlock(null, null);
            await Task.Delay(1_100);   // another second: another block
            var other = NextBlock(Casters.Skip(1).Take(3), null);
            Assert.NotEqual(mine.Hash, other.Hash);
            BlockchainData.GetBlocks().InsertSafe(mine);
            Globals.LastBlock = mine;

            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();   // a validation under way
            Task<bool> reorg;
            try
            {
                reorg = ForkRecoveryUtility.ReorgToBranchAsync(divergence, other.Hash, "127.0.0.1", "ForkCorrection", other);
                await Task.Delay(300);
                Assert.False(reorg.IsCompleted);
                var committed = NextBlock(null, null);                       // what it commits before it lets go
                BlockchainData.GetBlocks().InsertSafe(committed);
                Globals.LastBlock = committed;
            }
            finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }

            await reorg;
            Assert.Equal(other.Hash, BlockchainData.GetBlockByHeight(divergence)?.Hash);
            Assert.Null(BlockchainData.GetBlockByHeight(divergence + 1));
        }

        // ── Self-heal ──────────────────────────────────────────────────────────────────────────

        private static void SetRecoveryFailures(int failures) =>
            typeof(ForkRecoveryUtility).GetField("_consecutiveRecoveryFailures", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, failures);

        /// <summary>
        /// The snapshot restore a self-heal escalates to starts from the newest verified slot at or below its target, which
        /// can lie below an election the chain carries, while the check before it covers only the blocks above the target.
        /// The restore removes only those: the blocks from the slot to the target, the election's among them, are replayed
        /// from this node's own store, not fetched again, so the chain stays under the election and it still refuses a
        /// rewind past it.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task ASelfHealsRestoreFromASlotBelowAnElection_KeepsTheElectionsBlock_AndRemovesOnlyTheBlocksItChecked()
        {
            await StartTheChain();
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var slotAt = Tip;

            // The next block carries an election in force from it; a block above it is the uncertified tip a self-heal rewinds.
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(Casters.Take(3), null)), false));
            _election = Record(_anchor.RecordSeq + 1, Tip, _anchor.RecordHash, Casters.Skip(1), VreeElection.EmergencyElectionChangeType);
            TheChainCarriesTheElection();
            var electionAt = Tip;
            var electionBlock = Globals.LastBlock.Hash;
            var above = NextBlock(null, null);
            BlockchainData.GetBlocks().InsertSafe(above);
            Globals.LastBlock = above;
            Assert.Null(ForkRecoveryUtility.CertifiedTipRefusal(Globals.LastBlock));
            Assert.Null(ForkRecoveryUtility.ElectionCrossingRefusal(Tip, 1));
            Assert.Equal(slotAt, StateSnapshotService.PickVerifiedSlotForRestore(Tip - 1)?.Height);
            Assert.True(slotAt < electionAt);

            try
            {
                SetRecoveryFailures(ForkRecoveryUtility.ESCALATION_THRESHOLD);
                await ForkRecoveryUtility.RecoverAsync(Tip, "DesyncReconcile", 1);   // snapshot restore to the election's block
            }
            finally { ForkRecoveryUtility.ResetEscalation(); }

            Assert.Null(BlockchainData.GetBlockByHeight(electionAt + 1));
            Assert.Equal(electionBlock, BlockchainData.GetBlockByHeight(electionAt)?.Hash);
            Assert.Equal(electionAt, Tip);
            Assert.Equal(_election.RecordHash, MembershipChain.RecordFor(electionAt + 1)?.RecordHash);
            Assert.NotNull(ForkRecoveryUtility.ElectionCrossingRefusal(Tip, 1));
            Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
        }

        /// <summary>
        /// A self-heal rewinds blindly, with no replacement in hand: the shared recovery (a rollback, or a snapshot restore
        /// once rollbacks have failed) and the caster's own. None of them removes the block an election this chain carries
        /// takes effect at, the reorg fork choice refuses. One that stays above the election still rolls back. No tip here
        /// carries a certificate the certified-tip refusal would keep, so the election is all that stops a rewind.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task ASelfHeal_DoesNotRewindPastAnElectionTheChainCarries_AndStillRollsBackAboveIt()
        {
            await StartTheChain();
            TheChainCarriesTheElection();
            var electionAt = Tip;
            var electionBlock = Globals.LastBlock.Hash;
            var above = NextBlock(null, null);   // uncertified, as a self-heal's tip is
            BlockchainData.GetBlocks().InsertSafe(above);
            Globals.LastBlock = above;
            Assert.Null(ForkRecoveryUtility.CertifiedTipRefusal(Globals.LastBlock));
            Assert.NotNull(ForkRecoveryUtility.ElectionCrossingRefusal(Tip, 2));
            Assert.Null(ForkRecoveryUtility.ElectionCrossingRefusal(Tip, 1));

            // A certified correction pushed by a caster reorgs through the shared reorg, not through fork choice: the block it
            // brings at the election's height carries no record, so it outranks nothing and the reorg rolls nothing back.
            var parent = BlockchainData.GetBlockByHeight(electionAt - 1)!;
            Globals.LastBlock = parent;
            var correction = NextBlock(null, null);
            Globals.LastBlock = above;
            Assert.Null(ForkRecoveryUtility.ReplacementRefusal(correction, electionAt, correction.Hash));
            Assert.False(await ForkRecoveryUtility.ReorgToBranchAsync(electionAt, correction.Hash, "127.0.0.1", "ForkCorrection", correction));
            Assert.Equal(above.Hash, Globals.LastBlock.Hash);
            Assert.Equal(electionBlock, BlockchainData.GetBlockByHeight(electionAt)?.Hash);
            Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);

            try
            {
                Assert.False(await ForkRecoveryUtility.RecoverAsync(Tip, "BlockValidatorService.HEIGHT-GAP", 2));   // rollback
                SetRecoveryFailures(ForkRecoveryUtility.ESCALATION_THRESHOLD);
                Assert.False(await ForkRecoveryUtility.RecoverAsync(Tip, "DesyncReconcile", 2));                     // snapshot restore
                Assert.Equal(above.Hash, Globals.LastBlock.Hash);
                Assert.Equal(electionBlock, BlockchainData.GetBlockByHeight(electionAt)?.Hash);
                Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
            }
            finally { ForkRecoveryUtility.ResetEscalation(); }

            // A block validation already under way (it holds the validation lock) may still commit a block: the recovery
            // reads the tip only once it is done, and rewinds nothing if it does not finish in time.
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            var released = false;
            var priorDrain = ForkRecoveryUtility.ValidationDrainTimeoutMs;
            try
            {
                ForkRecoveryUtility.ValidationDrainTimeoutMs = 200;
                Assert.False(await ForkRecoveryUtility.RecoverAsync(Tip, "DesyncReconcile"));
                Assert.Equal(above.Hash, Globals.LastBlock.Hash);
                ForkRecoveryUtility.ValidationDrainTimeoutMs = priorDrain;

                var recovery = ForkRecoveryUtility.RecoverAsync(Tip, "DesyncReconcile");   // one block, above the election
                await Task.Delay(500);
                Assert.False(recovery.IsCompleted);
                Assert.Equal(above.Hash, Globals.LastBlock.Hash);
                BlockValidatorService.ValidateBlockSemaphore.Release();
                released = true;
                await recovery;
            }
            finally
            {
                ForkRecoveryUtility.ValidationDrainTimeoutMs = priorDrain;
                if (!released) BlockValidatorService.ValidateBlockSemaphore.Release();
            }
            Assert.Equal(electionAt, Tip);
            Assert.Equal(electionBlock, Globals.LastBlock.Hash);
            Assert.Null(BlockchainData.GetBlockByHeight(electionAt + 1));

            // The caster's self-heal at the election's block: remove the certificate so the certified-tip refusal is out of the way.
            var stored = BlockchainData.GetBlockByHeight(electionAt)!;
            stored.ConsensusCertificate = null;
            BlockchainData.GetBlocks().UpdateSafe(stored);
            Globals.LastBlock = stored;
            Assert.Null(ForkRecoveryUtility.CertifiedTipRefusal(Globals.LastBlock));
            var selfHeal = typeof(VerifiedXCore.Nodes.BlockcasterNode).GetMethod("ForkRecoveryAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            await (Task)selfHeal.Invoke(null, new object[] { Tip })!;
            Assert.Equal(electionBlock, Globals.LastBlock.Hash);
            Assert.Equal(electionBlock, BlockchainData.GetBlockByHeight(electionAt)?.Hash);
            Assert.False(ForkRecoveryUtility.IsRecoveryInProgress);
        }
    }
}
