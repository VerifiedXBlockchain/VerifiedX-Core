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
    /// A vote names a checkpoint no higher than the epoch of the block that carries it, whatever the height of its epoch comes out as.
    /// Judged by VerifyTX, as a block, the pool and a node's own proposal ask it, with 50 blocks an epoch.
    /// </summary>
    public partial class FinalityTests
    {
        /// <summary>Epochs whose height is past what a long holds, and comes out as 34 and as 18.</summary>
        private const long FirstRound = 368_934_881_474_191_033, SecondRound = 737_869_762_948_382_065;
        private const long Source = 12, Tip50 = 1_300;

        private async Task With50BlockEpochs(long leastVotesHeight, Func<Task> body)
        {
            var prior = Globals.FinalityLeastVotesHeight;
            try
            {
                Globals.FinalityEpochBlocks = 50;
                Globals.FinalityLeastVotesHeight = leastVotesHeight;
                Globals.BitcoinAttestationRecordHeight = 1;
                foreach (var h in new long[] { 18, 34 })
                    BlockchainData.GetBlocks().InsertSafe(new Block { Height = h, Hash = Hex(h), Transactions = new List<Transaction>() });
                await ApplyThrough(Tip50);
                await body();
            }
            finally { Globals.FinalityLeastVotesHeight = prior; }
        }

        private Transaction Wrapped(long target, int seat = 0) => Fresh(Vote(_seats[seat], Source, target, commitment: new string('a', 64)));

        private static Transaction Fresh(params FinalityVotePool.Received[] votes) =>
            BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(votes));

        private static Task<(bool Ok, string Why)> InABlock(Transaction tx, long height = Tip50 + 1) =>
            TransactionValidatorService.VerifyTX(tx, blockDownloads: false, blockVerify: true, blockHeight: height, blockTimestamp: tx.Timestamp);

        [Theory]
        [InlineData(FirstRound)]                  // block 34, before finality began
        [InlineData(FirstRound + 12)]             // block 634
        [InlineData(FirstRound + 24)]             // block 1,234
        [InlineData(SecondRound)]                 // block 18
        [InlineData(SecondRound + 13)]            // block 668
        public async Task FromTheHeight_ABlockCarriesNoVoteForAnEpochAboveItsOwn_AndBelowItEverythingIsJudgedAsBefore(long target)
        {
            await With50BlockEpochs(Tip50 + 2, async () =>
            {
                Assert.InRange(FinalityVote.HeightOf(target), 1, Tip50);
                var tx = Wrapped(target);
                var (below, why) = await InABlock(tx);
                Assert.True(below, why);
                var (from, refusal) = await InABlock(tx, Tip50 + 2);
                Assert.False(from);
                Assert.Contains("above this block", refusal);
            });
        }

        [Fact]
        public async Task ThePoolAndANodesOwnBlock_TakeNoSuchVote_WhateverTheHeight()
        {
            await With50BlockEpochs(long.MaxValue, async () =>
            {
                var tx = Wrapped(FirstRound + 12);
                var (taken, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.False(taken);
                Assert.Contains("above this block", why);

                // One already waiting, from a release that took it, goes into no block this node makes; an honest vote beside it does.
                var honest = Fresh(Vote(_seats[1], Source, 25));
                foreach (var waiting in new[] { tx, honest })
                {
                    waiting.TransactionRating = TransactionRating.A;
                    TransactionData.GetPool().InsertSafe(waiting);
                }
                var chosen = await TransactionData.ProcessTxPool();
                Assert.Equal(new[] { honest.Hash }, chosen.Select(t => t.Hash));
            });
        }

        [Fact]
        public async Task HonestVotes_AreTakenAsBefore_FromTheHeight()
        {
            await With50BlockEpochs(600, async () =>
            {
                var votes = _seats.Take(3).Select(s => Vote(s, Source, 25)).ToArray();   // checkpoint 1,250
                var tx = Fresh(votes);
                var (pool, whyNot) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(pool, whyNot);
                var (block, why) = await InABlock(tx);
                Assert.True(block, why);
                await Apply(Tip50 + 1, tx);
                Assert.True(Finality.Checkpoint(25)!.Justified);
            });
        }
    }
}
