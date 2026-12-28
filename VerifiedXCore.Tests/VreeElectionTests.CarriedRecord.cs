using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An emergency election is made on the record the membership chain carries, and its rung 0 is collected for as long as
    /// its members answer.
    /// </summary>
    public partial class VreeElectionTests
    {
        /// <summary>
        /// From the membership chain's start a committee that signed a demotion no block carries yet (a block carries it only
        /// from its effective height), then stalled, is replaced by an election on the chain's record. Every node takes the
        /// block that carries it, and a member of the elected set holds it in place of the demotion. Built on the demotion,
        /// as the newest record this node holds, the election was refused on every node.
        /// </summary>
        [Fact]
        public void AStalledCommittee_WithARecordNoBlockCarries_IsReplacedByAnElectionOnTheChainsRecord()
        {
            var priorHeight = Globals.MembershipChainHeight;
            var priorAnchor = Globals.MembershipAnchorRecordHash;
            var priorValidator = Globals.ValidatorAddress;
            var priorReplace = Globals.VreeRungReplaceHeight;
            try
            {
                StallAt(H - 10, 400);
                TheChainStartedAt(H - 10);
                StallAt(H, 400);

                // The committee demoted its absent fifth member, in force at H + 5: signed and held, carried by no block yet.
                var demotion = new CasterMembershipRecord
                {
                    RecordSeq = HeadSeq + 1, EffectiveFromHeight = H + 5, PrevRecordHash = _head.RecordHash, ChangeType = "Demotion", ChangedAddress = _committee[4].Address,
                    Casters = _committee.Take(4).Select(m => new CasterInfo { Address = m.Address, PeerIP = m.Ip, PublicKey = m.Pub }).OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
                };
                demotion.RecordHash = CasterMembershipStore.ComputeRecordHash(demotion);
                Store(Signed(demotion, _committee.Take(4)));
                Assert.Equal(demotion.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                Assert.Equal(_head.RecordHash, CasterMembershipStore.HeadToExtend()!.RecordHash);

                // On the held demotion: the block that would carry the election is refused.
                var onHeld = View();
                Assert.Equal(demotion.RecordHash, onHeld.Prev.RecordHash);
                var refusedElection = Signed(onHeld.Build(0), onHeld.Epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal).Take(onHeld.Epoch.RatifyNeeded).Select(Of));
                VreeElection.ClearCachesForTests();
                Assert.NotEqual(VreeElection.CarriedVerdict.Valid,
                    VreeElection.JudgeCarried(BlockAt(H + 1, Globals.LastBlock.Hash, 0, Members(refusedElection).Take(3), refusedElection)));

                // On the chain's record: the view every elector takes now, and the block carrying it is valid.
                var view = VreeService.CurrentView()!;
                Assert.Equal(_head.RecordHash, view.Prev.RecordHash);
                var election = Signed(view.Build(0), view.Epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal).Take(view.Epoch.RatifyNeeded).Select(Of));
                VreeElection.ClearCachesForTests();
                Assert.Equal(VreeElection.CarriedVerdict.Valid,
                    VreeElection.JudgeCarried(BlockAt(H + 1, Globals.LastBlock.Hash, 0, Members(election).Take(3), election)));

                // A member of the elected set holds it in place of the demotion, so it can make the election's first block.
                Globals.ValidatorAddress = election.Casters[0].Address;
                Assert.True(CasterMembershipStore.TryAppend(election, out var why), why);
                Assert.Equal(election.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                Assert.Equal(election.RecordHash, CasterMembershipStore.GetBySeq(HeadSeq + 1)!.RecordHash);

                // A later rung that replaces a member is not undone by a late announce of rung 0: the rules for rungs decide.
                Globals.VreeRungReplaceHeight = 1;                                                     // scheme 2: rung 1 replaces one member of rung 0
                StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
                var later = VreeService.CurrentView()!;
                var rung0 = VreeElection.Composition(later.Epoch.Ranked, null);
                var rung1 = Signed(later.Build(1, new[] { rung0[0] }), later.Epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal).Take(later.Epoch.RatifyNeeded).Select(Of));
                var lateRung0 = Signed(later.Build(0), later.Epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal).Take(later.Epoch.RatifyNeeded).Select(Of));
                var both = rung1.Casters.Select(c => c.Address).Intersect(lateRung0.Casters.Select(c => c.Address)).First();
                Store(rung1);
                Globals.ValidatorAddress = both;
                CasterMembershipStore.TryAppend(lateRung0, out _);
                Assert.Equal(rung1.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);

                // A node the election does not seat holds it too: it waits for that committee, and finds it down when it never begins.
                Store(Signed(demotion, _committee.Take(4)));
                Globals.ValidatorAddress = _electors.First(e => lateRung0.Casters.All(c => c.Address != e.Address)).Address;
                Assert.True(CasterMembershipStore.TryAppend(lateRung0, out why), why);
                Assert.Equal(lateRung0.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
            }
            finally
            {
                Globals.MembershipChainHeight = priorHeight;
                Globals.MembershipAnchorRecordHash = priorAnchor;
                Globals.ValidatorAddress = priorValidator;
                Globals.VreeRungReplaceHeight = priorReplace;
                MembershipChain.ResetForTests();
            }
        }

        /// <summary>
        /// Rung 0 is collected for as long as its members answer, not only in the two minutes after it opens. After a stall that
        /// outlasted them (a maintenance hold of fifteen minutes), with every member of rung 0 answering, no later rung exists
        /// under scheme 2 and every elector still signs rung 0: the collector takes it up. With one of its members found down
        /// it does not (a later rung replaces that member), nor without a fresh survey.
        /// </summary>
        [Fact]
        public void AfterALongStall_RungZeroIsStillCollected_WhileItsMembersAnswer()
        {
            var prior = Globals.VreeRungReplaceHeight;
            try
            {
                Globals.VreeRungReplaceHeight = 1;
                StallAt(H, 900);
                var view = View();
                Assert.True(view.ClockRung > 1);
                Assert.Null(VreeElection.SignRefusal(view, 0, Allowed()));                       // every elector still signs it

                var answering = new VreeElection.SignFacts { IsElector = true, CommitteeUnreachable = true, SurveyFresh = true };
                Assert.Contains(0, VreeService.RungsToCollect(view, answering));
                var rung0 = VreeElection.Composition(view.Epoch.Ranked, null);
                var oneDown = new VreeElection.SignFacts { IsElector = true, CommitteeUnreachable = true, SurveyFresh = true, Down = new HashSet<string>(new[] { rung0[2] }, StringComparer.Ordinal) };
                Assert.DoesNotContain(0, VreeService.RungsToCollect(view, oneDown));
                var stale = new VreeElection.SignFacts { IsElector = true, CommitteeUnreachable = true, SurveyFresh = false };
                Assert.DoesNotContain(0, VreeService.RungsToCollect(view, stale));
                Assert.Equal(new[] { view.ClockRung, view.ClockRung - 1 }, VreeService.RungsToCollect(view, stale));

                // In its first two minutes rung 0 is collected as before, and only once.
                StallAt(H, VreeElection.ElectSeconds + 5);
                Assert.Equal(new[] { 0 }, VreeService.RungsToCollect(View(), answering));
            }
            finally { Globals.VreeRungReplaceHeight = prior; }
        }
    }
}
