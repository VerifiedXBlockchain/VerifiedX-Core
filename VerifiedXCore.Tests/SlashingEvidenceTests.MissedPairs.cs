using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Two election texts of one signer pair however the first came to be held: as a row the store's first count lets go of, beside rows whose
    /// block cannot be read, in a share a rotation's texts of another branch fill, or for the highest rung a stall opened.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private const int Share = EvidenceWatcher.MaxUndecidedTextsPerSigner;

        /// <summary>A node just started on a chain without a stall, so that every lone text is undecided there; the first of the blocks to sign for.</summary>
        private async Task<long> JustStarted()
        {
            await StartTheChain(3);
            var start = Tip;
            await Craft(Ordinary(24));
            ElectionsFrom(start + 10);
            StartupService.SetLastBlock();
            EvidenceWatcher.ForgetForTests();
            return start + 14;
        }

        /// <summary>
        /// An earlier version left two signers their first text for a block, each with a full share of newer ones above it. The first record this
        /// node sees after its start holds the second texts of both: the count takes the first ones out, and both pairs are made.
        /// </summary>
        [Fact]
        public async Task TextsTheFirstCountDrops_StillPairWithTheRecordItIsMadeFor()
        {
            var restore = SchemeTwo();
            try
            {
                var effective = await JustStarted();
                var culprits = new[] { Signers[1], Signers[2] };
                static CasterMembershipRecord SignedByBoth(CasterMembershipRecord r, IEnumerable<V> by)
                {
                    r.Signatures = by.SelectMany(v => SignedBy(r, v).Signatures).ToList();
                    return r;
                }
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedByBoth(Passing(effective, 1, 0), culprits));
                    foreach (var culprit in culprits)
                    {
                        Assert.Equal(1, ElectionTextsOf(culprit));
                        ElectionRows().InsertBulk(Enumerable.Range(0, Share).Select(i => StoredRow(culprit.Address, 0, effective + 1, i, true)));
                    }
                    EvidenceWatcher.ForgetForTests();   // as a restart onto this version
                    await Probe(SignedByBoth(Passing(effective, 1, 1), culprits));
                });
                foreach (var culprit in culprits)
                {
                    PairOf(culprit, effective - 1, 1);
                    Assert.Equal(Share, ElectionTextsOf(culprit));
                }
            }
            finally { restore(); }
        }

        /// <summary>
        /// A signer's share is over its size (an earlier version left it so), or full, and its oldest texts are for a block whose stored copy cannot
        /// be read. They give way, and texts are kept again: another signer's, and its own newer ones, which pair.
        /// </summary>
        [Theory]
        [InlineData(Share + 6)]
        [InlineData(Share)]
        public async Task TextsForABlockThatCannotBeRead_KeepNoOthersOut(int held)
        {
            var (restore, timeAt) = (SchemeTwo(), VreeElection.TimeAt);
            try
            {
                var damaged = await JustStarted();
                var (culprit, other) = (Signers[1], Signers[2]);
                ElectionRows().InsertBulk(Enumerable.Range(0, held).Select(i =>
                {
                    var row = StoredRow(culprit.Address, i < 6 ? 0 : 1, i < 6 ? damaged : damaged + 4, i < 6 ? i : i - 6, true);
                    row["RecordSeq"] = 1L;   // under an older record than the one signed over now
                    return row;
                }));
                EvidenceWatcher.ForgetForTests();   // as a restart onto this version
                await AsValidator(Signers[0], async () =>
                {
                    VreeElection.TimeAt = h => h == damaged ? throw new IOException("unreadable block") : timeAt(h);
                    await Probe(SignedBy(Passing(damaged + 6, 1, 0), other));
                    Assert.Equal(1, ElectionTextsOf(other));
                    await Probe(SignedBy(Passing(damaged + 6, 1, 0), culprit));
                    Assert.Equal(Share, ElectionTextsOf(culprit));
                    await Probe(SignedBy(Passing(damaged + 6, 1, 1), culprit));
                });
                PairOf(culprit, damaged + 5, 1);
            }
            finally { VreeElection.TimeAt = timeAt; restore(); }
        }

        /// <summary>The chain starts under an elected committee whose term ends at <paramref name="lapse"/>.</summary>
        private async Task StartUnderAnElection(long blocksToTheLapse)
        {
            await Start();
            _members = Casters.Take(3).ToList();
            _anchor = Record(3, 50, "prev", _members, VreeElection.EmergencyElectionChangeType);
            _anchor.LapseHeight = Tip + blocksToTheLapse;
            _anchor.RecordHash = CasterMembershipStore.ComputeRecordHash(_anchor);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));
            Globals.SlashableMessageV2Height = Tip + 1;
            foreach (var v in Casters.Concat(Signers))
                Bond(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1 });
        }

        /// <summary>
        /// A signer's share is full of its texts for the rotation of a branch: the block that opened it is not on the chain the node goes over to.
        /// A rotation counts as newer than an emergency election under the same record, but there these texts give way, and the signer's two
        /// for one rung of an emergency election make a pair, as they do when the stored copy of that block cannot be read. Where the rotation is this
        /// chain's, they keep their places.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task ARotationsTextsOfABranchLeft_DoNotKeepOutThoseOfThisChain(bool left, bool unreadable)
        {
            const int toTheLapse = 24;
            var (restore, hashAt, electionsHashAt) = (SchemeTwo(), VrfSeed.BlockHashAt, VreeElection.HashAt);
            try
            {
                VrfSeed.BlockHashAt = h => h == 0 ? Epoch1 : hashAt(h);   // the rotation's seed: this chain's first blocks are not stored
                await StartUnderAnElection(toTheLapse);
                var lapse = _anchor.LapseHeight;
                await Craft(Ordinary((int)(lapse - Tip) + 4));
                ElectionsFrom(lapse - 12);
                StartupService.SetLastBlock();   // as at a start
                EvidenceWatcher.ForgetForTests();
                var (top, effective, culprit) = (Tip, lapse - 4, Signers[1]);
                await AsValidator(Signers[0], async () =>
                {
                    var epoch = VreeElection.EpochOnChainUncached(new CasterMembershipRecord { ChangeType = VreeElection.ScheduledRotationChangeType, EffectiveFromHeight = top })!;
                    Assert.Equal(BlockchainData.GetBlockByHeight(lapse)!.Hash, epoch.EpochHash);
                    for (var rung = 1; rung <= Share; rung++) await Probe(SignedBy(epoch.Build(_anchor, rung, top, new List<string> { epoch.Ranked[0] }), culprit));
                    Assert.Equal(Share, ElectionTexts(culprit).Count(x => x.Rotation && x.IsUndecided));

                    if (left)
                    {
                        Assert.True(await BlockRollbackUtility.RollbackBlocksFast((int)(top - lapse) + 1));
                        _datedAfterParent.Enqueue(2);   // another block than the branch's
                        await Advance((int)(top - lapse) + 1);
                        StartupService.SetLastBlock();
                        Assert.NotEqual(epoch.EpochHash, BlockchainData.GetBlockByHeight(lapse)!.Hash);
                    }
                    if (unreadable) VreeElection.HashAt = h => h == lapse ? throw new IOException("unreadable block") : electionsHashAt(h);
                    await Probe(SignedBy(Passing(effective, 1, 0), culprit));
                    await Probe(SignedBy(Passing(effective, 1, 1), culprit));
                });
                Assert.Equal(left || unreadable ? 1 : 0, EvidenceWatcher.HeldPairs().Count(p => p.Signer == culprit.Address));
                Assert.Equal(left || unreadable ? Share - 1 : Share, ElectionTexts(culprit).Count(x => x.Rotation));
            }
            finally { VrfSeed.BlockHashAt = hashAt; VreeElection.HashAt = electionsHashAt; restore(); }
        }

        /// <summary>
        /// The tip stood 900 s by its own time, which opens rung 10, and rung 11 is signed a minute ahead. This node took the stalled block 50 s after
        /// its time, and the producers after the stall stamped their blocks at its start: two texts for rung 11 pair all the same, and one for
        /// rung 12 is refused.
        /// </summary>
        [Fact]
        public async Task TheHighestRungAStallOpened_IsReadFromTheStalledBlocksOwnTime()
        {
            var restore = SchemeTwo();
            try
            {
                var stall = await ThreeProducersStampTheStallShort();
                var stamp = BlockchainData.GetBlockByHeight(stall)!.Timestamp;
                VreeElection.NoteArrival(stall, stamp + 50);
                VreeElection.NoteArrival(stall + 1, stamp + 900);
                var (culprit, early) = (Signers[1], Signers[2]);
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(Passing(stall + 1, 12, 0), early));
                    Assert.Equal(0, ElectionTextsOf(early));
                    await Probe(SignedBy(Passing(stall + 1, 11, 0), culprit));
                    Assert.False(Assert.Single(ElectionTexts(culprit)).IsUndecided);
                    await Probe(SignedBy(Passing(stall + 1, 11, 1), culprit));
                });
                PairOf(culprit, stall, 11);
            }
            finally { restore(); }
        }
    }
}
