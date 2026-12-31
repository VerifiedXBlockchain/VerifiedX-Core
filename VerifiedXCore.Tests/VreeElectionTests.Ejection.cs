using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SlashBurnHeight a committee member slashed or exited as of the block after the tip has ended its role, whatever it
    /// answers: the election's survey counts it unreachable against the whole record's quorum; the seat proposer removes it
    /// with no grace and signers sign that removal on that alone; it holds no proposer role and is never resumed; and a node
    /// that finds itself so ejected stops casting. An elector slashed at or below the epoch's bond height is no elector. The
    /// seed reset's survey drops slashed members from its committee gate. Below the gate nothing of this is read. For
    /// committees of three to five.
    /// </summary>
    public partial class VreeElectionTests
    {
        private static void BondOf(string address, long? slashedAt = null, long exitHeight = 0) =>
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                .Upsert(new ValidatorBondRow { Address = address, BondedAtHeight = 1, SlashedAtHeight = slashedAt, ExitHeight = exitHeight });

        /// <summary>
        /// Every member and elector holds a bond from block 1: from the gate an address no bond holds a stake for has no
        /// committee role (ValidatorBond.DepartedAmong), so a test of one rule starts with every bond in place.
        /// </summary>
        private void BondEveryone()
        {
            foreach (var m in _committee.Concat(_electors)) BondOf(m.Address);
        }

        private sealed class BurnGate : IDisposable
        {
            private readonly long _prior = Globals.SlashBurnHeight;
            public BurnGate(long height) { Globals.SlashBurnHeight = height; VreeElection.ClearCachesForTests(); }
            public void Set(long height) { Globals.SlashBurnHeight = height; VreeElection.ClearCachesForTests(); }
            public void Dispose() { Globals.SlashBurnHeight = _prior; VreeElection.ClearCachesForTests(); CasterSeatService.ResetForTests(); }
        }

        /// <summary>A sweep in which every node of <paramref name="record"/> answers at the tip and reports that it casts.</summary>
        private static (List<NetworkStallSurvey.Node> Known, List<NetworkStallSurvey.Reply> Replies) AllCasting(CasterMembershipRecord record, long tip)
        {
            var known = record.Casters.Select((c, i) => new NetworkStallSurvey.Node { Ip = $"10.3.0.{i + 1}", Address = c.Address, IsCommittee = true }).ToList();
            return (known, known.Select(k => new NetworkStallSurvey.Reply { Ip = k.Ip, Height = tip, TipHash = "t", Casting = true }).ToList());
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public void TheElectionsSurvey_CountsSlashedAndExitedMembersUnreachable_AgainstTheRecordsQuorum(int size)
        {
            using var gate = new BurnGate(H - 1_000);
            BondEveryone();
            var record = Ordinary(HeadSeq, 500, "prev", _committee.Take(size));
            var members = record.Casters.Select(c => c.Address).ToList();
            var quorum = ConsensusQuorum.Required(size);
            var (known, replies) = AllCasting(record, H);

            for (var k = 0; k <= size; k++)
                Assert.Equal(size - k < quorum, VreeElection.CommitteeUnreachable(known, replies, H, quorum, members.Take(k).ToHashSet(StringComparer.Ordinal)));

            // Read from the bonds as of the block after the tip: one slashed, one whose exit was recorded; one whose exit point
            // is the next block is still a member.
            BondOf(members[0], slashedAt: H - 10);
            BondOf(members[1], exitHeight: H);
            BondOf(members[2], exitHeight: H + 1);
            Assert.Equal(size - 2 < quorum, VreeService.CommitteeUnreachableAt(record, known, replies, H));
            BondOf(members[2], exitHeight: H - 1);
            Assert.True(VreeService.CommitteeUnreachableAt(record, known, replies, H));

            // Below the gate every member that casts is reachable, as before.
            gate.Set(long.MaxValue);
            Assert.False(VreeService.CommitteeUnreachableAt(record, known, replies, H));
        }

        [Fact]
        public void AnElectorSlashedAtOrBelowTheBondHeight_IsNoElector_SeatsOrNot()
        {
            using var gate = new BurnGate(long.MaxValue);
            BondEveryone();
            BondOf(_electors[0].Address, slashedAt: H);          // slashed by the stall height
            BondOf(_electors[1].Address, slashedAt: H + 1);      // slashed after it: an elector of this epoch

            // Below the gate the slash is not read.
            Assert.Contains(_electors[0].Address, VreeElection.EpochForStall(H, "h")!.Electors.Keys);

            gate.Set(H - 1_000);
            var epoch = VreeElection.EpochForStall(H, "h")!;
            Assert.DoesNotContain(_electors[0].Address, epoch.Electors.Keys);
            Assert.DoesNotContain(_electors[0].Address, epoch.Ranked);
            Assert.Contains(_electors[1].Address, epoch.Electors.Keys);

            // From the seats' roles height the electors are the seats: the same filter.
            using var seats = new SeatGates(roles: H);
            SeatsInForceAt(H, _electors.Take(8).Select(m => m.Address));
            VreeElection.ClearCachesForTests();
            var bySeats = VreeElection.EpochForStall(H, "h")!;
            Assert.DoesNotContain(_electors[0].Address, bySeats.Electors.Keys);
            Assert.Contains(_electors[1].Address, bySeats.Electors.Keys);
            Assert.Equal(7, bySeats.Electors.Count);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public void ASlashedOrExitedMember_IsRemovedWithNoGrace_AndHoldsNoProposerRole(int size)
        {
            using var gate = new BurnGate(H - 1_000);
            BondEveryone();
            var head = Ordinary(HeadSeq + 1, 600, _head.RecordHash, _committee.Take(size));
            Store(head);
            var members = head.Casters.Select(c => c.Address).ToList();   // in address order
            var now = TimeUtil.GetTime();
            BondOf(members[0], slashedAt: H - 5);                           // the lowest address: the proposer it would have been
            if (size > 3) BondOf(members[^1], exitHeight: H);

            var departed = CasterSeatService.Departed(head);
            Assert.Equal(size > 3 ? new[] { members[0], members[^1] }.OrderBy(a => a, StringComparer.Ordinal) : new[] { members[0] }, departed.OrderBy(a => a, StringComparer.Ordinal));
            // The proposer's pick: a departed member first, with no absence and no grace.
            Assert.Equal(members[0], CasterSeatService.PickRemoval(members, _ => null, _ => CasterSeatService.GraceSeconds, departed));
            Assert.Null(CasterSeatService.PickRemoval(members, _ => null, _ => CasterSeatService.GraceSeconds));
            // Not present for the proposer role: the next lowest proposes.
            Assert.Equal(members[1], CasterSeatService.SeatProposer(members, a => !departed.Contains(a)));
            // Each signer signs the removal on that alone, while an honest member that casts keeps its seat.
            Assert.Null(CasterSeatService.RemovalRefusal("Demotion", members[0], head, now));
            if (size > 3) Assert.Null(CasterSeatService.RemovalRefusal("Demotion", members[^1], head, now));
            Assert.Contains("casting by our observation", CasterSeatService.RemovalRefusal("Demotion", members[1], head, now)!);

            // A resume asked by a slashed member is refused, whatever else holds.
            var asker = Of(members[0]);
            var request = new CasterResumeRequest { Address = asker.Address, RecordSeq = head.RecordSeq, RecordHash = head.RecordHash, Timestamp = now };
            request.Signature = SignatureService.CreateSignature(CasterSeatService.ResumeRequestMessage(request), asker.Key, asker.Pub);
            Globals.ValidatorAddress = members[1];
            var answer = CasterSeatService.HandleResumeRequest(request);
            Assert.False(answer.Approve);
            Assert.Equal("it is slashed or has exited", answer.Reason);

            // Below the gate none of it is read.
            gate.Set(long.MaxValue);
            Assert.Empty(CasterSeatService.Departed(head));
            Assert.NotNull(CasterSeatService.RemovalRefusal("Demotion", members[0], head, now));
        }

        [Fact]
        public void ANodeThatFindsItselfSlashedOrExited_StopsCasting()
        {
            using var gate = new BurnGate(H - 1_000);
            BondEveryone();
            Store(Ordinary(HeadSeq + 1, 600, _head.RecordHash, _committee));
            var (slashed, exited, honest) = (_committee[0].Address, _committee[1].Address, _committee[2].Address);
            BondOf(slashed, slashedAt: H - 5);
            BondOf(exited, exitHeight: H);
            BondOf(honest);
            Globals.IsBlockCaster = true;
            CasterSeatService.ConfirmCasting("test");

            Globals.ValidatorAddress = honest;
            Assert.Null(CasterSeatService.EjectedReason(H + 1));
            Assert.True(CasterSeatService.CastingNow);

            Globals.ValidatorAddress = slashed;
            Assert.Contains($"slashed at block {H - 5}", CasterSeatService.EjectedReason(H + 1));
            Assert.False(CasterSeatService.CastingNow);
            Assert.Null(CasterSeatService.EjectedReason(H - 5));                   // as of a block at its slash height, not yet

            Globals.ValidatorAddress = exited;
            Assert.Contains($"exit was recorded at block {H}", CasterSeatService.EjectedReason(H + 1));
            Assert.False(CasterSeatService.CastingNow);

            gate.Set(long.MaxValue);
            Globals.ValidatorAddress = slashed;
            Assert.True(CasterSeatService.CastingNow);
        }

        /// <summary>
        /// The seed reset's survey: a slashed member cannot certify, so it leaves the committee gate, and the countable members
        /// that must answer are those that leave too few silent to certify out of sight. With nobody slashed the gate is as before.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public void TheSeedResetSurvey_DropsSlashedMembersFromItsCommitteeGate(int size)
        {
            var quorum = ConsensusQuorum.Required(size);
            Assert.Equal(quorum, NetworkStallSurvey.CommitteeQuorum(size, 0));
            var committee = Enumerable.Range(0, size).Select(i => new NetworkStallSurvey.Node { Ip = $"10.4.0.{i + 1}", Address = $"xMember{i}", IsCommittee = true }).ToList();
            var others = Enumerable.Range(0, 6).Select(i => new NetworkStallSurvey.Node { Ip = $"10.5.0.{i + 1}", Address = $"xOther{i}" }).ToList();
            var known = committee.Concat(others).ToList();
            for (var slashedCount = 0; slashedCount <= size; slashedCount++)
            {
                var slashed = committee.Take(slashedCount).Select(n => n.Address).ToHashSet(StringComparer.Ordinal);
                var countable = size - slashedCount;
                var need = NetworkStallSurvey.CommitteeQuorum(size, slashedCount);
                for (var answering = 0; answering <= countable; answering++)
                {
                    // The others and the slashed members all answer; of the countable members, the first `answering` do.
                    var replies = others.Concat(committee.Take(slashedCount)).Concat(committee.Skip(slashedCount).Take(answering))
                        .Select(n => new NetworkStallSurvey.Reply { Ip = n.Ip, Height = 100, TipHash = "t" }).ToList();
                    var verdict = NetworkStallSurvey.Evaluate(known, replies, 100, "t", need, slashed).Verdict;
                    // Silent countable members are fewer than the record's quorum exactly when the gate passes.
                    Assert.Equal(slashedCount == 0 ? answering < quorum : countable - answering >= quorum,
                        verdict == NetworkStallSurvey.Verdict.CommitteeUnreachable);
                }
            }
        }

        [Fact]
        public void ACarriedRotationIsReadAgainOnceTheParentIsWholeAndOnlyOnceAtThatTip()
        {
            using var gate = new BurnGate(long.MaxValue);
            BondEveryone();
            var interim = InstallInterim();
            var lapse = interim.LapseHeight;
            StallAt(lapse, 5);
            VreeElection.ClearCachesForTests();
            var view = View();
            var rotation = Signed(view.Build(0), view.Epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal)
                .Take(view.Epoch.RatifyNeeded).Select(Of));
            var newcomer = rotation.Casters.First(c => view.Prev.Casters.All(p => p.Address != c.Address)).Address;
            var parent = lapse + VreeElection.HandoverBlocks - 1;
            StallAt(parent, 5);
            var block = BlockAt(parent + 1, Globals.LastBlock.Hash, 0, Members(rotation).Take(3), rotation);
            gate.Set(lapse - 100);
            var before = StateData.StateAppliedThrough;
            var read = VreeElection.HashAt;
            var reads = 0;
            try
            {
                VreeElection.HashAt = h => { if (h == parent) reads++; return read(h); };
                StateData.NoteStateAppliedThrough(parent - 1);
                BondOf(newcomer, slashedAt: lapse + 5);
                Assert.Equal(VreeElection.CarriedVerdict.Invalid, VreeElection.JudgeCarried(block));
                BondOf(newcomer);
                StateData.NoteStateAppliedThrough(parent);
                Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(block));
                var once = reads;
                Assert.True(once >= 2);
                Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(block));
                Assert.Equal(once, reads);

                CacheTip.StateApplied();
                Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(block));
                Assert.True(reads > once);
                StateData.NoteStateAppliedThrough(parent - 1);
                BondOf(newcomer, slashedAt: lapse + 5);
                StateData.NoteStateAppliedThrough(parent);
                Assert.Equal(VreeElection.CarriedVerdict.Invalid, VreeElection.JudgeCarried(block));
            }
            finally
            {
                VreeElection.HashAt = read;
                StateData.NoteStateAppliedThrough(before);
            }
        }

        /// <summary>
        /// A rotation's electorate and ranking are frozen at its lapse: a candidate or elector slashed after it stays in them.
        /// The block that carries the rotation still seats no address slashed below it, and an elector slashed below it signs
        /// for nothing while the two thirds stay the whole electorate's, as for any record. Below the gate the same carry is valid.
        /// </summary>
        [Fact]
        public void ACarriedRotation_SeatsNoAddressSlashedBeforeItsBlock_AndASlashedElectorSignsForNothing()
        {
            using var gate = new BurnGate(long.MaxValue);
            BondEveryone();
            var interim = InstallInterim();
            var L = interim.LapseHeight;
            StallAt(L, 5);
            VreeElection.ClearCachesForTests();
            var view = View();
            Assert.True(view.IsRotation);
            var need = view.Epoch.RatifyNeeded;
            var electors = view.Epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal).ToList();
            var rotation = Signed(view.Build(0), electors.Take(need).Select(Of));
            var sitting = view.Prev.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            var newcomer = rotation.Casters.Select(c => c.Address).First(a => !sitting.Contains(a));
            var signer = rotation.Signatures.Select(sig => sig.SignerAddress).First(a => rotation.Casters.All(c => c.Address != a));
            StallAt(L + VreeElection.HandoverBlocks - 1, 5);
            VreeElection.CarriedVerdict Carried()
            {
                VreeElection.ClearCachesForTests();
                return VreeElection.JudgeCarried(BlockAt(L + VreeElection.HandoverBlocks, Globals.LastBlock.Hash, 0, Members(rotation).Take(3), rotation));
            }
            Assert.Equal(VreeElection.CarriedVerdict.Valid, Carried());

            // A newcomer slashed after the lapse: still ranked by the frozen epoch, and seated by no carried record.
            gate.Set(L - 100);
            BondOf(newcomer, slashedAt: L + 5);
            Assert.Contains(newcomer, VreeElection.EpochForRotation(interim, view.Prev)!.Ranked);
            Assert.Equal(VreeElection.CarriedVerdict.Invalid, Carried());
            Assert.False(CasterMembershipStore.ValidateSuccessor(view.Prev, rotation, out var gossip));
            Assert.Contains("slashed before block", gossip);
            BondOf(newcomer);

            // An elector slashed after the lapse: still an elector, but its signature counts for nothing; the need stays.
            BondOf(signer, slashedAt: L + 5);
            Assert.Contains(signer, VreeElection.EpochForRotation(interim, view.Prev)!.Electors.Keys);
            Assert.Equal(VreeElection.CarriedVerdict.Invalid, Carried());
            Assert.DoesNotContain(signer, VreeElection.SignersCounted(view.Epoch, rotation.EffectiveFromHeight));
            Signed(rotation, electors.Where(a => a != signer).Take(need).Select(Of));
            Assert.Equal(VreeElection.CarriedVerdict.Valid, Carried());

            // Below the gate the slashes are not read.
            Signed(rotation, electors.Take(need).Select(Of));
            BondOf(newcomer, slashedAt: L + 5);
            gate.Set(long.MaxValue);
            Assert.Equal(VreeElection.CarriedVerdict.Valid, Carried());
        }

        /// <summary>
        /// An elector whose bond's exit was recorded after the lapse stays an elector of the frozen epoch, but from the gate its
        /// signature counts for nothing in the carried rotation while two thirds of the whole electorate are still needed, as
        /// a slashed elector's. Its signature counts if the exit is recorded by the carrying block itself, and below the gate.
        /// </summary>
        [Fact]
        public void ACarriedRotation_DoesNotCountAnExitedElectorsSignature_AndTheNeedStays()
        {
            using var gate = new BurnGate(long.MaxValue);
            BondEveryone();
            var interim = InstallInterim();
            var L = interim.LapseHeight;
            StallAt(L, 5);
            VreeElection.ClearCachesForTests();
            var view = View();
            Assert.True(view.IsRotation);
            var need = view.Epoch.RatifyNeeded;
            var electors = view.Epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal).ToList();
            var rotation = Signed(view.Build(0), electors.Take(need).Select(Of));
            var signer = rotation.Signatures.Select(sig => sig.SignerAddress).First(a => rotation.Casters.All(c => c.Address != a));
            var carriedAt = L + VreeElection.HandoverBlocks;
            StallAt(carriedAt - 1, 5);
            VreeElection.CarriedVerdict Carried()
            {
                VreeElection.ClearCachesForTests();
                return VreeElection.JudgeCarried(BlockAt(carriedAt, Globals.LastBlock.Hash, 0, Members(rotation).Take(3), rotation));
            }
            Assert.Equal(VreeElection.CarriedVerdict.Valid, Carried());

            gate.Set(L - 100);
            Assert.Equal(VreeElection.CarriedVerdict.Valid, Carried());
            BondOf(signer, exitHeight: carriedAt);                 // recorded by the carrying block: it still signs for it
            Assert.Equal(VreeElection.CarriedVerdict.Valid, Carried());
            BondOf(signer, exitHeight: carriedAt - 1);             // recorded below it
            Assert.Contains(signer, VreeElection.EpochForRotation(interim, view.Prev)!.Electors.Keys);
            Assert.DoesNotContain(signer, VreeElection.SignersCounted(view.Epoch, rotation.EffectiveFromHeight));
            Assert.Equal(VreeElection.CarriedVerdict.Invalid, Carried());
            Assert.Equal(need, view.Epoch.RatifyNeeded);
            Signed(rotation, electors.Where(a => a != signer).Take(need).Select(Of));
            Assert.Equal(VreeElection.CarriedVerdict.Valid, Carried());

            // Below the gate the exit is not read.
            Signed(rotation, electors.Take(need).Select(Of));
            Assert.Equal(VreeElection.CarriedVerdict.Invalid, Carried());
            gate.Set(long.MaxValue);
            Assert.Equal(VreeElection.CarriedVerdict.Valid, Carried());
        }
    }
}
