using System;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node that two thirds of the seats outvote on a checkpoint's state signs nothing until its own commitment there is
    /// theirs (SigningRecord.RequireFinalityRepair). The mark sits in the config database, outside the chain state a
    /// rebuild or a restore replaces, beside every other silence: it lifts only once the node's commitment at the marked
    /// checkpoint is the committed one, and lifting it changes no other silence.
    /// </summary>
    public partial class FinalityTests
    {
        private const string StrayBond = "xStrayBondOnlyThisNodeHas";

        /// <summary>
        /// The node's state at checkpoint 610 holds a bond row no other node has, so its commitment there is not the one the
        /// seats sign; three of four then commit to the true one, and the third vote stops the node. Returns that commitment.
        /// </summary>
        private async Task<string> OutvotedAt610()
        {
            await ApplyThrough(610);
            var truth = CheckpointCommitment.Compute(610, CheckpointCommitment.At(600)!.Commitment).Commitment;
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = StrayBond, BondedAtHeight = 1, FundedSinceHeight = 1 });
            await ApplyThrough(621);
            Assert.NotEqual(truth, CheckpointCommitment.At(610)!.Commitment);
            await Apply(622, VotesTx(Vote(_seats[0], 60, 61, commitment: truth), Vote(_seats[1], 60, 61, commitment: truth)));
            Assert.Throws<NodeStateFaultException>(() => Finality.Apply(VotesTx(Vote(_seats[2], 60, 61, commitment: truth)), 623));
            return truth;
        }

        /// <summary>
        /// A snapshot restore from a node that kept the chain's state: marked failed while it copies, the stray row gone, the
        /// commitment rows copied, and (when <paramref name="finished"/>) the state marked synced at the end, as
        /// SnapshotRestoreUtility does.
        /// </summary>
        private static void RestoreTo(string commitmentAt610, bool finished = true)
        {
            StateTreiStatusService.SetFailed("a snapshot restore is copying the state");
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Delete(StrayBond);
            var row = CheckpointCommitment.At(610)!;
            row.Commitment = commitmentAt610;
            DbContext.DB_BtcAttest.GetCollection<CheckpointCommitmentRow>(CheckpointCommitment.Collection).Upsert(row);
            if (finished) StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
        }

        private string? VoteRefusal() =>
            FinalityVoteRecord.TrySign(Vote(_seats[3], 60, 61, commitment: new string('a', 64)).Vote, _seats[3].Key, _seats[3].Pub).Refusal;

        /// <summary>Runs <paramref name="body"/> on the signing record in the config database, as production keeps it.</summary>
        private static async Task OnTheDiskRecord(Func<Task> body)
        {
            var priorV2 = Globals.SlashableMessageV2Height;
            Globals.SlashableMessageV2Height = long.MaxValue;   // no restart floor: only the record's own reasons
            SigningRecord.UseMemoryForTests(false);
            SigningRecord.ResetForTests();
            try { await body(); }
            finally
            {
                SigningRecord.ResetForTests();
                Globals.SlashableMessageV2Height = priorV2;
            }
        }

        [Fact]
        public Task ALostFinalityCount_StopsEverySignature()
        {
            return OnTheDiskRecord(async () =>
            {
                await OutvotedAt610();
                Assert.Contains("two thirds of the seats committed", SigningRecord.Refusal(700));
                Assert.Contains("two thirds of the seats committed", SigningRecord.ElectionRefusal(623, 624, 623));
                Assert.Contains("two thirds of the seats committed", VoteRefusal());
                Assert.Equal(long.MaxValue, SigningRecord.SilencedThrough());
                Assert.Equal(long.MaxValue, SigningRecord.SilencedThroughReported());
            });
        }

        [Fact]
        public Task AfterARepair_TheMarkLifts_AndTheNodeSignsAgain_WhileEveryOtherSilenceHolds()
        {
            return OnTheDiskRecord(async () =>
            {
                var truth = await OutvotedAt610();
                // The operator's clear and the own-key alarm, set while the mark holds.
                Assert.Equal(650, SigningRecord.Silence(650, "the operator cleared the attestation guard"));
                Assert.Equal(SigningRecord.ExtendOutcome.Extended, SigningRecord.Extend(680, 0, "a text by this node's key the record lacks").Outcome);
                Assert.Contains("two thirds of the seats committed", SigningRecord.Refusal(700));

                RestoreTo(truth);

                Assert.Null(SigningRecord.Refusal(700));
                // Heights the other silences cover are still refused, for their own reasons.
                Assert.Contains("the operator cleared the attestation guard", VoteRefusal());
                Assert.Contains("the operator cleared the attestation guard", SigningRecord.ElectionRefusal(623, 624, 623));
                Assert.Contains("the operator cleared the attestation guard", SigningRecord.Refusal(640));
                Assert.Contains("a text by this node's key the record lacks", SigningRecord.Refusal(670));
                Assert.Equal(680, SigningRecord.SilencedThrough());
                Assert.Equal(680, SigningRecord.SilencedThroughReported());
            });
        }

        [Fact]
        public Task ANodeThatStillDisagrees_StaysSilent_WhateverTheOperatorClears()
        {
            return OnTheDiskRecord(async () =>
            {
                var truth = await OutvotedAt610();
                // The operator's clear never lifts it (a shorter silence than any stored one changes nothing here).
                SigningRecord.Silence(630, "the operator cleared the attestation guard");
                Assert.Contains("two thirds of the seats committed", SigningRecord.Refusal(700));
                // A repair that leaves the state wrong, or brings it to a third state, does not lift it either.
                RestoreTo(new string('f', 64));
                Assert.Contains("two thirds of the seats committed", SigningRecord.Refusal(700));
                Assert.Contains("two thirds of the seats committed", VoteRefusal());
                // Nor does a restore that has copied the right commitment but not finished (the rest may be missing).
                RestoreTo(truth, finished: false);
                Assert.Contains("two thirds of the seats committed", SigningRecord.Refusal(700));
                // Missing writes found after it keep it too, until the next repair completes.
                StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
                StateTreiStatusService.SetIncompleteApply("a block was committed with some of its state writes not applied");
                Assert.Contains("two thirds of the seats committed", SigningRecord.Refusal(700));
                RestoreTo(new string('f', 64));
                // A lower checkpoint marked again (a replay meeting the same stop) keeps the higher one.
                Assert.True(SigningRecord.RequireFinalityRepair(600, new string('b', 64), "replayed"));
                Assert.Contains($"state {truth} at checkpoint 610", SigningRecord.Refusal(700));
            });
        }

        [Fact]
        public Task TheMark_SurvivesARestart()
        {
            return OnTheDiskRecord(async () =>
            {
                var truth = await OutvotedAt610();
                DbContext.CloseDB();
                DbContext.Initialize();
                Assert.Contains($"state {truth} at checkpoint 610", SigningRecord.Refusal(700));

                RestoreTo(truth);
                Assert.Null(SigningRecord.Refusal(700));
                Assert.Null(VoteRefusal());
                Assert.Null(SigningRecord.ElectionRefusal(623, 624, 623));
                DbContext.CloseDB();
                DbContext.Initialize();
                Assert.Null(SigningRecord.Refusal(700));   // lifted on disk too
            });
        }
    }
}
