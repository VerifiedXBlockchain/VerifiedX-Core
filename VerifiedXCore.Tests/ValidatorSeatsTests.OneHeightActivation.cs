using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The trust model turned on the way Marigold turned it on (11 December 2026): the seats, their roles, finality and the
    /// drawn committees all from one block, a checkpoint on the seats' first change point, and no vault events, so no
    /// Bitcoin report moves the attested tip and no term ever has its Bitcoin seed. Blocks are applied with
    /// StateData.UpdateTreis from the bonds to three change points past the gate.
    ///
    /// With the repairs (Globals.TrustModelRepairHeight): the first link has the first set as its voters and finality moves
    /// when the seats vote; P stays whole whether or not anyone can vote; every term's rotation has a seed (the anchor
    /// material) and an electorate, so no change point waits on Bitcoin; and the readout counts every rotation as drawn
    /// without its Bitcoin seed. Without them, as on Marigold: an outage nobody can vote in empties P and no term rotates.
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        private const long Gate = Seats;                 // every trust-model height
        private const long Deadline = 30;                // a rotation opens 30 blocks before its lapse
        private const long VrfStart = 250;               // so a rotation's anchor (VRF epoch start - 100) is block 150, mined

        private Block? ChainBlock(long height) => BlockchainData.GetBlockByHeight(height);

        /// <summary>A block with a block hash's shape (64 hex digits, as a vote names it), applied with StateData.UpdateTreis.</summary>
        private static async Task ApplyHashed(long height, params Transaction[] txs)
        {
            static string HashOf(long h) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("one-height" + h))).ToLowerInvariant();
            var block = new Block { Height = height, Hash = HashOf(height), PrevHash = HashOf(height - 1), StateRoot = "root" + height, Timestamp = Utilities.TimeUtil.GetTime(), Transactions = txs.ToList() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
        }

        private FinalityVotePool.Received SeatVote(V s, long source, long target)
        {
            var targetHeight = target * 10;
            var v = new FinalityVote
            {
                ChainId = ConsensusMessageFormatter.ChainIdAt(targetHeight), SourceEpoch = source, SourceHash = ChainBlock(source * 10)!.Hash,
                TargetEpoch = target, TargetHash = ChainBlock(targetHeight)!.Hash,
                TargetCommitment = CheckpointCommitment.At(targetHeight)!.Commitment, Voter = s.Address,
            };
            return new FinalityVotePool.Received(v, SignatureService.CreateSignature(v.Text, s.Key, s.Pub));
        }

        private Transaction SeatVotes(long source, long target) =>
            BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(_old.Select(s => SeatVote(s, source, target)).ToArray()), Utilities.TimeUtil.GetTime());

        /// <summary>A committee of three non-seat addresses whose term started at <paramref name="from"/>, as a record of that kind.</summary>
        private static CasterMembershipRecord Committee(long seq, long from, string changeType) => new()
        {
            RecordSeq = seq, EffectiveFromHeight = from, ChangeType = changeType,
            Casters = Enumerable.Range(0, 3).Select(i => new CasterInfo { Address = $"xCommitteeNotASeat{i:D16}" }).ToList(),
        };

        [Theory]
        [InlineData(true, true)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task TheTrustModelOnAtOneHeight_WithNoVaultEvents_KeepsPAndTheCommitteeRotating(bool seatsVote, bool repaired)
        {
            var prior = (Globals.SeatRolesHeight, Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks, Globals.DrawnCommitteeHeight,
                Globals.CommitteeSeedDeadlineBlocks, Globals.TrustModelRepairHeight, Globals.VrfSeedHeight);
            try
            {
                Globals.SeatRolesHeight = Gate;
                Globals.FinalityVoteHeight = Gate;
                Globals.FinalityEnforceHeight = Gate;
                Globals.FinalityEpochBlocks = 10;
                Globals.DrawnCommitteeHeight = Gate;
                Globals.CommitteeSeedDeadlineBlocks = Deadline;
                Globals.TrustModelRepairHeight = repaired ? 0 : long.MaxValue;
                Globals.VrfSeedHeight = VrfStart;
                Globals.SeatSuspendBlocks = 100_000;   // nobody is suspended for silence in this window

                // A chain with its genesis block: a signed vote names the chain.
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = 0, Hash = "genesis-one-height", Transactions = new List<Transaction>() });
                await BondEveryone();
                long h = 560;
                foreach (var v in _old) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);

                // The gate: the first set is seeded, and the first checkpoint (epoch 60) sits on it.
                await ApplyHashed(Gate);
                var seats = _old.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                Assert.Equal(seats, Members(Gate));
                for (var b = Gate + 1; b <= Gate + 32; b++)
                {
                    var votes = !seatsVote ? Array.Empty<Transaction>()
                        : b == Gate + 22 ? new[] { SeatVotes(60, 61) }
                        : b == Gate + 32 ? new[] { SeatVotes(61, 62) }
                        : Array.Empty<Transaction>();
                    await ApplyHashed(b, votes);
                }
                Assert.True(Finality.Checkpoint(60)!.Final);
                // The first link's voters are the first set (#806), so finality can leave the gate.
                Assert.Equal(seats, Finality.VotersFor(60, 61).OrderBy(a => a, StringComparer.Ordinal).ToList());
                Assert.Equal(seatsVote ? 61L : 60L, Finality.LastFinal()!.Epoch);

                // Three change points, each with the block its rotation opens at. By 900 finality has not moved for 24
                // epochs either way: an outage.
                foreach (var lapse in new[] { Gate + 100, Gate + 200, Gate + 300 })
                {
                    await ApplyHashed(lapse - Deadline);
                    await ApplyHashed(lapse);
                }
                Assert.NotNull(Finality.OutageSince(Gate + 300));

                if (!repaired)
                {
                    // As on Marigold: nobody could vote, every seat is suspended for the outage, P is empty, and no term
                    // without its Bitcoin seed rotates.
                    Assert.Empty(Members(Gate + 300));
                    Assert.Equal(VreeElection.RotationSeedSource.None, VreeElection.RotationSeedAt(Gate + 100).Source);
                    Assert.Null(VreeElection.EpochForRotation(VreeElection.TermOf(Committee(0, 1, "Genesis"), _ => null)!, Committee(0, 1, "Genesis")));
                    return;
                }

                // P whole at every change point.
                foreach (var cp in new[] { Gate + 100, Gate + 200, Gate + 300 })
                    Assert.Equal(seats, Members(cp));

                // No term has its Bitcoin seed, and every one rotates with the anchor material. Each committee is the one the
                // rotation before it drew (its rung 0), so from the second term on the outgoing committee is five seats, left
                // out of the next draw: the electorate is the other seats, never dark, and each committee hands over to new
                // members. (A rotation signed by the electors and appended is VreeElectionTests'
                // FromTheRepairHeight_ATermWithNoBitcoinSeed_RotatesWithTheEmergencySeed_AndIsRatified.)
                var anchorMaterial = Utilities.VrfSeed.SeedMaterialAt(Utilities.VrfSeed.AnchorHeight(Gate + 100 - Deadline));
                Assert.NotNull(anchorMaterial);
                var current = Committee(0, 1, "Genesis");                                           // the gate's term, lapsing at 700
                for (var i = 0; i < 3; i++)
                {
                    var term = VreeElection.TermOf(current, _ => null)!;
                    Assert.Equal(Gate + 100 * (i + 1), term.LapseHeight);
                    Assert.Null(CommitteeSeed.For(term.LapseHeight));
                    Assert.Equal(VreeElection.RotationSeedSource.Anchor, VreeElection.RotationSeed(term).Source);
                    var epoch = VreeElection.EpochForRotation(term, current);
                    Assert.NotNull(epoch);
                    Assert.False(epoch!.Dark);
                    var outgoing = current.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
                    Assert.Equal(seats.Where(a => !outgoing.Contains(a)), epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal));

                    var next = VreeElection.RungMembers(epoch.Ranked, 0);
                    Assert.Equal(VreeElection.RungSize, next.Count);
                    Assert.All(next, a => Assert.Contains(a, seats));
                    Assert.Empty(next.Intersect(outgoing));
                    current = new CasterMembershipRecord
                    {
                        RecordSeq = i + 1, EffectiveFromHeight = term.LapseHeight + VreeElection.HandoverBlocks, ChangeType = VreeElection.ScheduledRotationChangeType,
                        Casters = next.Select(a => new CasterInfo { Address = a }).ToList(),
                    };
                }

                // And it is shown: three rotations in a row without the Bitcoin seed.
                var readout = VreeElection.RotationSeeds(Gate + 300)!;
                Assert.Equal(Gate + 300, readout.LastLapseHeight);
                Assert.Equal("Anchor", readout.LastSource);
                Assert.Equal(3, readout.MissedBitcoinInARow);
            }
            finally
            {
                (Globals.SeatRolesHeight, Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks, Globals.DrawnCommitteeHeight,
                    Globals.CommitteeSeedDeadlineBlocks, Globals.TrustModelRepairHeight, Globals.VrfSeedHeight) = prior;
            }
        }
    }
}
