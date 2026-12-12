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
    /// An emergency election is made on the record the membership chain carries.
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

                // A node the election does not seat keeps what it holds until the block that carries the election comes.
                Store(Signed(demotion, _committee.Take(4)));
                Globals.ValidatorAddress = _electors.First(e => election.Casters.All(c => c.Address != e.Address)).Address;
                Assert.False(CasterMembershipStore.TryAppend(election, out _));
                Assert.Equal(demotion.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
            }
            finally
            {
                Globals.MembershipChainHeight = priorHeight;
                Globals.MembershipAnchorRecordHash = priorAnchor;
                Globals.ValidatorAddress = priorValidator;
                MembershipChain.ResetForTests();
            }
        }
    }
}
