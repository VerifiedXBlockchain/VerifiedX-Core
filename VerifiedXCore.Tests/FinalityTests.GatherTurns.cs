using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The casters take turns to gather a checkpoint's votes: the one the epoch names first, the others one after another
    /// a few blocks apart if the votes are still not carried. Every caster used to gather every vote at once, so each
    /// checkpoint's votes travelled in as many transactions as there were casters, and all but one were refused.
    /// </summary>
    public partial class FinalityTests
    {
        private static readonly string[] Ring = { "xGatherA", "xGatherB", "xGatherC" };

        [Fact]
        public void GatherTurns_StartWithTheCasterTheEpochNames_AndGoRoundTheRest()
        {
            // Epoch 61 of three casters in address order names the second; its votes are includable from 610 + 12.
            var from = FinalityVote.HeightOf(61) + Globals.FinalityVoteDelayBlocks;
            Assert.True(FinalityVoteService.GathersNow(61, from, "xGatherB", Ring));
            Assert.False(FinalityVoteService.GathersNow(61, from, "xGatherC", Ring));
            Assert.True(FinalityVoteService.GathersNow(61, from + FinalityVoteService.GatherTurnBlocks, "xGatherC", Ring));
            Assert.False(FinalityVoteService.GathersNow(61, from + FinalityVoteService.GatherTurnBlocks, "xGatherA", Ring));
            Assert.True(FinalityVoteService.GathersNow(61, from + 2 * FinalityVoteService.GatherTurnBlocks, "xGatherA", Ring));

            // The next epoch names the next caster.
            Assert.True(FinalityVoteService.GathersNow(62, FinalityVote.HeightOf(62) + Globals.FinalityVoteDelayBlocks, "xGatherC", Ring));

            // A caster the list does not hold goes after all of them; with no list, everyone gathers at once.
            Assert.False(FinalityVoteService.GathersNow(61, from + 2 * FinalityVoteService.GatherTurnBlocks, "xGatherZ", Ring));
            Assert.True(FinalityVoteService.GathersNow(61, from + 3 * FinalityVoteService.GatherTurnBlocks, "xGatherZ", Ring));
            Assert.True(FinalityVoteService.GathersNow(61, from, "xGatherZ", Array.Empty<string?>()));

            // The order is the addresses', not the list's, and duplicates and blanks do not count.
            Assert.True(FinalityVoteService.GathersNow(61, from, "xGatherB", new[] { "xGatherC", null, "xGatherA", "xGatherB", "xGatherA", "" }));
        }

        [Theory]
        [InlineData("xGatherB", 622)]   // the caster epoch 61 names: as soon as a block can carry the votes
        [InlineData("xGatherC", 624)]   // the next one: one turn later
        [InlineData("xGatherA", 626)]   // the last one: two turns later
        public async Task ACasterGathersACheckpointsVotes_OnlyOnItsTurn(string self, long firstHeight)
        {
            var priorSubmit = FinalityVoteService.Submit;
            var priorCaster = Globals.IsBlockCaster;
            var priorAddress = Globals.ValidatorAddress;
            var priorCasters = Globals.BlockCasters;
            var submitted = new List<Transaction>();
            try
            {
                await ApplyThrough(firstHeight - 2);
                foreach (var v in _seats.Take(3).Select(s => Vote(s, 60, 61)))
                    Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature));
                Globals.IsBlockCaster = true;
                Globals.ValidatorAddress = self;
                Globals.BlockCasters = new ConcurrentBag<Peers>(Ring.Select(a => new Peers { ValidatorAddress = a, PeerIP = "10.0.0." + a.Length }));
                FinalityVoteService.Submit = tx => { submitted.Add(tx); return Task.FromResult((true, "")); };

                // One block before its turn (or before the votes are includable at all) it sends nothing.
                Assert.Equal(0, await FinalityVoteService.GatherOnceAsync());
                await ApplyThrough(firstHeight - 1);
                Assert.Equal(1, await FinalityVoteService.GatherOnceAsync());
                Assert.Equal(3, Finality.Parse(submitted.Single().Data, firstHeight)!.Count);
            }
            finally
            {
                FinalityVoteService.Submit = priorSubmit;
                Globals.IsBlockCaster = priorCaster;
                Globals.ValidatorAddress = priorAddress;
                Globals.BlockCasters = priorCasters;
            }
        }
    }
}
