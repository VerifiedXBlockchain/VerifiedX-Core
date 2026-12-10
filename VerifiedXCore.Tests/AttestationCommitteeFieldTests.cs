using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The committee field of a V2 attestation (rule D spec 2.2): the record that judges the block, from chain data only.
    /// Every node computes the same value for the same block, whatever records it holds itself: '-' where the membership
    /// chain does not judge the height, else the record the chain has in force for it, or the election or reset the block
    /// itself validly carries.
    /// </summary>
    [Collection("DbContextSequential")]
    public class AttestationCommitteeFieldTests : MembershipChainTestBase
    {
        private CasterMembershipRecord _anchor = null!;

        public AttestationCommitteeFieldTests()
        {
            CasterDiscoveryService.FetchMembershipResponse = (_, _) => Task.FromResult<MembershipRecordResponse?>(null);
        }

        private List<V> Old => Casters.Take(4).ToList();

        private async Task StartTheChain()
        {
            await Start();
            _anchor = Record(3, 50, "prev", Old, "Promotion", Old.Last().Address);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { _anchor })), false));
            Assert.True(MembershipChain.ActiveAt(Tip + 1));
        }

        [Fact]
        public async Task WhereTheChainDoesNotJudgeTheHeight_TheFieldIsADash()
        {
            await Start();
            Assert.False(MembershipChain.ActiveAt(Tip + 1));
            Assert.True(MembershipChain.TryCommitteeField(NextBlock(null, null), out var field));
            Assert.Equal(AttestationV2.None, field);
        }

        [Fact]
        public async Task AnOrdinaryBlock_NamesTheRecordTheChainHasInForce()
        {
            await StartTheChain();
            Assert.True(MembershipChain.TryCommitteeField(NextBlock(Old.Take(3), null), out var field));
            Assert.Equal(_anchor.RecordHash.ToLowerInvariant(), field);
            Assert.True(AttestationV2.IsHash64(field));
        }

        /// <summary>
        /// A record this node holds for the next block, and that the block does not carry, is not the block's committee: a
        /// node without that record computes the same field.
        /// </summary>
        [Fact]
        public async Task ARecordThisNodeHolds_ThatTheBlockDoesNotCarry_IsNotItsCommittee()
        {
            await StartTheChain();
            // An election this node holds for the next block: what this node would cast under, and what a read of the
            // records it holds gives for that height. The chain has not carried it.
            var held = Next(_anchor, Old.Take(3), VreeElection.EmergencyElectionChangeType, "", Tip + 1);
            Hold(held);
            CasterMembershipStore.InvalidateCache();
            Assert.Equal(held.RecordSeq, HeldSeq());
            Assert.Equal(held.RecordHash, CasterMembershipStore.GetForHeight(Tip + 1)?.RecordHash);

            Assert.True(MembershipChain.TryCommitteeField(NextBlock(Old.Take(3), null), out var field));
            Assert.Equal(_anchor.RecordHash.ToLowerInvariant(), field);
        }

        /// <summary>
        /// A block whose parent is not the block this node holds below it has no field here: the records in force before it
        /// depend on its parent, so another node on that parent could compute another field.
        /// </summary>
        [Fact]
        public async Task ABlockOnAnotherParent_HasNoField()
        {
            await StartTheChain();
            var block = NextBlock(Old.Take(3), null);
            block.PrevHash = new string('9', 64);
            Assert.False(MembershipChain.TryCommitteeField(block, out _));
        }

        /// <summary>A block carrying a record that is not a valid carried election or reset is judged by the chain's record.</summary>
        [Fact]
        public async Task ABlockCarryingAnInvalidRecord_NamesTheChainsRecord()
        {
            var priorVree = Globals.VreeActivationHeight;
            Globals.VreeActivationHeight = 1;
            try
            {
                await StartTheChain();
                var block = NextBlock(Old.Take(3), null);
                var reset = new CasterMembershipRecord
                {
                    RecordSeq = _anchor.RecordSeq + 1, EffectiveFromHeight = block.Height, PrevRecordHash = _anchor.RecordHash,
                    ChangeType = CasterMembershipStore.BootstrapResetChangeType, Casters = Old.Select(m => new CasterInfo { Address = m.Address, PeerIP = "", PublicKey = m.Pub }).ToList(),
                };
                reset.RecordHash = CasterMembershipStore.ComputeRecordHash(reset);
                block.MembershipRecord = reset;
                Assert.Equal(VreeElection.CarriedVerdict.Invalid, VreeElection.JudgeCarried(block));

                Assert.True(MembershipChain.TryCommitteeField(block, out var field));
                Assert.Equal(_anchor.RecordHash.ToLowerInvariant(), field);
            }
            finally { Globals.VreeActivationHeight = priorVree; }
        }

        /// <summary>A block whose carried record cannot be judged yet (its parent is not here) has no field: the signer signs nothing.</summary>
        [Fact]
        public async Task ABlockWhoseCarriedRecordCannotBeJudged_HasNoField()
        {
            var priorVree = Globals.VreeActivationHeight;
            Globals.VreeActivationHeight = 1;
            try
            {
                await StartTheChain();
                var block = NextBlock(Old.Take(3), null);
                block.Height += 1;   // a block two above the tip: its parent is not here
                var election = new CasterMembershipRecord
                {
                    RecordSeq = _anchor.RecordSeq + 1, EffectiveFromHeight = block.Height, PrevRecordHash = _anchor.RecordHash,
                    ChangeType = VreeElection.EmergencyElectionChangeType, EpochHash = block.PrevHash,
                    Casters = Old.Select(m => new CasterInfo { Address = m.Address, PeerIP = "", PublicKey = m.Pub }).ToList(),
                };
                election.RecordHash = CasterMembershipStore.ComputeRecordHash(election);
                block.MembershipRecord = election;
                Assert.Equal(VreeElection.CarriedVerdict.CannotJudge, VreeElection.JudgeCarried(block));
                Assert.False(MembershipChain.TryCommitteeField(block, out _));
            }
            finally { Globals.VreeActivationHeight = priorVree; }
        }
    }
}
