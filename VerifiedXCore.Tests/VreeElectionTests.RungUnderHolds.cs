using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From MembershipUncarriedReplaceHeight a later rung of a stall replaces an earlier rung that never started even when the
    /// earlier rung's members signed a maintenance hold over it: the sibling rules judge the record under the holds, and the
    /// holds go with the rung they were signed over. Below it the hold was the head, the later rung was a "stale seq", and no
    /// rung after the first could ever be installed. Through CasterMembershipStore.TryAppend, as VreeService installs a rung.
    /// </summary>
    public partial class VreeElectionTests
    {
        /// <summary>
        /// A valid, ratified election's first block, judged and handed over as block validation does (PrepareBlockRecord, then
        /// VreeService.AdoptFromBlock), while this node holds a demotion that took effect at the tip and no block carried, and
        /// the membership chain judges the height (its last record is the head). From MembershipUncarriedReplaceHeight the block
        /// is taken and the demotion goes; below it the block is refused.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AnElectionsFirstBlock_IsTakenOverAHeldRecordNoBlockCarried_FromTheHeight(bool fromTheHeight)
        {
            var prior = (Globals.MembershipUncarriedReplaceHeight, Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash);
            try
            {
                Globals.MembershipUncarriedReplaceHeight = fromTheHeight ? 0 : long.MaxValue;
                // The membership chain started below the stall with the head as its anchor: it judges H + 1 by the head.
                var start = H - 10;
                var startHash = $"chain-start-{start}";
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = start, Hash = startHash, Transactions = new List<Transaction>() });
                DbContext.DB!.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain")
                    .Upsert(new MembershipChain.ChainRow { Id = start, BlockHash = startHash, IsRun = true, Records = new List<CasterMembershipRecord> { _head } });
                Globals.MembershipChainHeight = start;
                Globals.MembershipAnchorRecordHash = _head.RecordHash;
                MembershipChain.ResetForTests();
                Assert.Equal(_head.RecordHash, MembershipChain.ChainBefore(H + 1)![^1].RecordHash);

                var record = Ratified(0);
                var demotion = Ordinary(HeadSeq + 1, H, _head.RecordHash, _committee.Take(4), "Demotion"); // in force at the tip, never carried
                Store(demotion);
                VreeElection.ClearCachesForTests();

                var block = BlockAt(H + 1, Globals.LastBlock.Hash, 0, Members(record).Take(3), record);
                Assert.Null(VreeElection.PrepareBlockRecord(block));
                var adopted = VreeService.AdoptFromBlock(block, out var why);

                if (fromTheHeight)
                {
                    Assert.True(adopted, why);
                    Assert.Equal(record.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                }
                else
                {
                    Assert.False(adopted);
                    Assert.Contains("governs blocks below", why);
                    Assert.Equal(demotion.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                }
            }
            finally
            {
                (Globals.MembershipUncarriedReplaceHeight, Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash) = prior;
                MembershipChain.ResetForTests();
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AHigherRung_ReplacesAnUnstartedRungUnderAHold_AndTheHoldGoesWithIt_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.MembershipUncarriedReplaceHeight;
            try
            {
                Globals.MembershipUncarriedReplaceHeight = fromTheHeight ? 0 : long.MaxValue;
                var rung0 = Ratified(0);
                Assert.True(CasterMembershipStore.TryAppend(rung0, out _));
                StallAt(H, 700);
                var rung3 = Ratified(3);
                // The first rung's members hold over it; it never produces its first block.
                var hold = Ordinary(rung0.RecordSeq + 1, H + 1, rung0.RecordHash, Members(rung0), VreeElection.MaintenanceHoldChangeType);
                Store(hold);
                Assert.Equal(hold.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);

                Globals.ValidatorAddress = rung3.Casters.First().Address;
                var installed = CasterMembershipStore.TryAppend(rung3, out var why);

                if (fromTheHeight)
                {
                    Assert.True(installed, why);
                    Assert.Equal(rung3.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                    Assert.Null(CasterMembershipStore.GetBySeq(hold.RecordSeq));
                    // And the old rung cannot come back over it.
                    Assert.False(CasterMembershipStore.TryAppend(rung0, out _));
                    Assert.Equal(rung3.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                }
                else
                {
                    Assert.False(installed);
                    Assert.Contains("stale seq", why);
                    Assert.Equal(hold.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                }
            }
            finally { Globals.MembershipUncarriedReplaceHeight = prior; }
        }
    }
}
