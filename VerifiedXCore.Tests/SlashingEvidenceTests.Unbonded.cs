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
    /// From SlashBurnHeight an address no bond held a stake for (no bond row, or a released one) holds no committee role,
    /// as one slashed or exited: evidence could not burn it, so a double signature would cost it nothing. No record newly
    /// seats it; as a member its attestations count for nothing while the quorum stays the record's, and the seat proposer
    /// removes it with no grace. An exited member's signature on a membership record counts toward no majority, which stays
    /// that of the whole previous set. Below the gate none of this is read. For committees of three to five.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private static void Unbond(V v, bool released)
        {
            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
            if (released) bonds.Upsert(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1, Released = true });
            else bonds.Delete(v.Address);
        }

        [Theory]
        [InlineData(3, false)]
        [InlineData(4, true)]
        [InlineData(5, false)]
        public async Task AnUnbondedAddress_IsSeatedByNoRecord_AndAsAMemberCountsForNothing(int size, bool released)
        {
            await StartTheChain(size);
            await Advance(3);
            var need = ConsensusQuorum.Required(size);
            Globals.SlashBurnHeight = Tip;

            // A newcomer without a bond: no record seats it.
            var newcomer = size < Casters.Count ? Casters[size] : Signers[0];
            Unbond(newcomer, released);
            var promotion = Record(_anchor.RecordSeq + 1, Tip + 1, _anchor.RecordHash, _members.Append(newcomer), "Promotion", newcomer.Address);
            Signed(promotion, _members.Take(size / 2 + 1));
            Assert.False(CasterMembershipStore.ValidateSuccessor(_anchor, promotion, out var seatWhy, atHeight: Tip));
            Assert.Contains($"held no validator bond before block {Tip + 1}", seatWhy);

            // A member without a bond: its attestations count for nothing, the quorum stays, and it is removed with no grace.
            var culprit = _members[^1];
            var others = _members.Take(size - 1).ToList();
            Unbond(culprit, released);
            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.False(await Take(NextBy(new[] { culprit }.Concat(others.Take(need - 1)), null)));
            Assert.Contains(CertStep, StepsSince(since));
            Assert.True(await Take(NextBy(others.Take(need), null)));
            Assert.Contains(culprit.Address, CasterSeatService.Departed(CasterMembershipStore.GetForHeight(Tip + 1)!));
            Assert.Contains(culprit.Address, NetworkStallSurvey.CommitteeGate(CasterMembershipStore.GetForHeight(Tip + 1), Tip).Uncountable);

            // Below the gate a bond is not asked for.
            Globals.SlashBurnHeight = long.MaxValue;
            if (size < CasterDiscoveryService.MaxCasters)
                Assert.True(CasterMembershipStore.ValidateSuccessor(_anchor, promotion, out var belowWhy, atHeight: Tip), belowWhy);
            Assert.Empty(CasterSeatService.Departed(CasterMembershipStore.GetForHeight(Tip + 1)!));
            Assert.True(await Take(NextBy(new[] { culprit }.Concat(others.Take(need - 1)), null)));
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task AnExitedMembersSignature_CountsTowardNoRecordsMajority_WhichStaysTheWholeSets(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var need = size / 2 + 1;
            Globals.SlashBurnHeight = Tip - 1;
            var signer = _members[0];
            ExitedAt(signer, Tip);                                     // recorded by the tip's block
            var demotion = Record(_anchor.RecordSeq + 1, Tip, _anchor.RecordHash, _members.Take(size - 1), "Demotion", _members[^1].Address);
            Signed(demotion, _members.Take(need));

            // Carried by the tip's own block (judged at it, the exit not yet below it) its signature counts; by the next, not.
            Assert.True(CasterMembershipStore.ValidateSuccessor(_anchor, demotion, out var atTip, atHeight: Tip - 1), atTip);
            Assert.False(CasterMembershipStore.ValidateSuccessor(_anchor, demotion, out var after, atHeight: Tip));
            Assert.Contains($"signatures {need - 1}/{need}", after);
            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.False(await Take(NextBy(_members.Skip(1), new List<CasterMembershipRecord> { demotion })));
            Assert.Contains(RunStep, StepsSince(since));

            // Signed by a majority of the whole previous set without it: taken.
            if (size - 1 >= need)
            {
                Signed(demotion, _members.Skip(1).Take(need));
                Assert.True(CasterMembershipStore.ValidateSuccessor(_anchor, demotion, out var without, atHeight: Tip), without);
            }

            // Below the gate the exit is not read.
            Signed(demotion, _members.Take(need));
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.True(CasterMembershipStore.ValidateSuccessor(_anchor, demotion, out var below, atHeight: Tip), below);
        }
    }
}
