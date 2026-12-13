using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From MembershipUncarriedReplaceHeight, where the membership chain judges it, a record this node holds and no block has
    /// carried governs nothing. A block carrying an election is not refused because this node holds a demotion that took
    /// effect earlier and was never carried; a record the chain did carry still refuses it. A seed that signed such a demotion
    /// releases its mark, while the chain is stalled, for a reset that extends the chain's record. Below the height both were
    /// refused. Blocks committed through BlockValidatorService.ValidateBlock; the carried record goes in through
    /// CasterMembershipStore.AdoptCarried, as block validation hands it over once the block is judged valid.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MembershipUncarriedReplaceTests : MembershipChainTestBase
    {
        private readonly long _priorGate = Globals.MembershipUncarriedReplaceHeight;
        private CasterMembershipRecord _anchor = null!;

        public override void Dispose()
        {
            Globals.MembershipUncarriedReplaceHeight = _priorGate;
            base.Dispose();
        }

        private async Task StartTheChain()
        {
            await Start();
            _anchor = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            await Commit(NextBlock(null, new List<CasterMembershipRecord> { _anchor }));
        }

        private static async Task Commit(Block block) => Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));

        private Block Certified(List<CasterMembershipRecord>? run = null) => NextBlock(Casters.Take(3), run);

        private static string Set(CasterMembershipRecord r) => CasterMembershipStore.ComputeCasterSetHash(r);

        /// <summary>This node proposed and signed a demotion that takes effect at the next block but one; no block carries it.</summary>
        private CasterMembershipRecord HeldDemotion()
        {
            var demotion = Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, Tip + 2);
            Assert.True(CasterMembershipStore.TryMarkSigned(demotion.RecordSeq, demotion.RecordHash, Set(demotion), demotion.EffectiveFromHeight));
            Assert.True(CasterMembershipStore.TryAppend(demotion, out var why), why);
            return demotion;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnElectionsBlock_IsNotRefusedForAHeldRecordNoBlockCarried_FromTheHeight(bool fromTheHeight)
        {
            await StartTheChain();
            Globals.MembershipUncarriedReplaceHeight = fromTheHeight ? 0 : long.MaxValue;
            var demotion = HeldDemotion();
            while (Tip + 1 < demotion.EffectiveFromHeight + 3) await Commit(Certified()); // past its effective height, never carried
            Assert.Equal(demotion.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
            Assert.Equal(_anchor.RecordHash, MembershipChain.RecordFor(Tip + 1)!.RecordHash);

            // The election the stall's next block carries, on the chain's record, at the demotion's sequence.
            var election = Record(_anchor.RecordSeq + 1, Tip + 1, _anchor.RecordHash, Casters.Skip(1), VreeElection.EmergencyElectionChangeType);
            var adopted = CasterMembershipStore.AdoptCarried(election, out var why);

            if (fromTheHeight)
            {
                Assert.True(adopted, why);
                Assert.Equal(election.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
            }
            else
            {
                Assert.False(adopted);
                Assert.Contains("governs blocks below", why);
                Assert.Equal(demotion.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
            }
        }

        [Fact]
        public async Task ARecordTheChainCarried_StillRefusesASiblingInItsPlace_FromTheHeight()
        {
            await StartTheChain();
            Globals.MembershipUncarriedReplaceHeight = 0;
            var demotion = Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, Tip + 1);
            await Commit(Certified(new List<CasterMembershipRecord> { demotion }));
            Assert.Equal(demotion.RecordHash, MembershipChain.RecordFor(Tip + 1)!.RecordHash);
            await Commit(Certified());

            var election = Record(_anchor.RecordSeq + 1, Tip + 1, _anchor.RecordHash, Casters.Skip(1), VreeElection.EmergencyElectionChangeType);
            Assert.False(CasterMembershipStore.AdoptCarried(election, out var why));
            Assert.Contains("governs blocks below", why);
            Assert.Equal(demotion.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASeedsMarkOnARecordNoBlockCarried_IsReleasedForAResetOnTheChainsRecord_WhileStalled_FromTheHeight(bool fromTheHeight)
        {
            await StartTheChain();
            Globals.MembershipUncarriedReplaceHeight = fromTheHeight ? 0 : long.MaxValue;
            var demotion = HeldDemotion();
            var reset = Record(demotion.RecordSeq, Tip + 1, _anchor.RecordHash, Casters.Skip(2), CasterMembershipStore.BootstrapResetChangeType);
            bool Marks(CasterMembershipRecord r) => CasterMembershipStore.TryMarkSigned(r.RecordSeq, r.RecordHash, Set(r), r.EffectiveFromHeight, r.PrevRecordHash);

            Assert.False(Marks(reset)); // not stalled: the mark holds

            var stalled = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(Globals.LastBlock))!;
            stalled.Timestamp = TimeUtil.GetTime() - CasterMembershipStore.BootstrapResetMinStallSeconds - 1;
            Globals.LastBlock = stalled;

            var elsewhere = Record(demotion.RecordSeq, Tip + 1, demotion.RecordHash, Casters.Skip(2), CasterMembershipStore.BootstrapResetChangeType);
            Assert.False(Marks(elsewhere)); // not on the chain's record
            Assert.Equal(fromTheHeight, Marks(reset));
        }
    }
}
