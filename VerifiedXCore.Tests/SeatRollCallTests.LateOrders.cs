using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An order that ends a committee's term and reaches the nodes long after the end, though the chain's checkpoints went on becoming final: the
    /// electors did not have it, or they would have stopped there. No node goes back for it by itself, and one goes over to the branch of a committee
    /// that was elected all the same.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>Three waits of 590 seconds, 12 blocks apart, and the block after the last one at once: only at 762 are all three among the last 25.</summary>
        private static long ProofFor762(long height) => height is 738 or 750 or 762 ? 590 : height == 763 ? 1 : 12;

        /// <summary>The order by the checkpoint at 750 that somebody makes who asks every elector in that moment.</summary>
        private async Task<TermEndOrder> AskedAt762()
        {
            Assert.Equal(762, Globals.LastBlock.Height);
            var given = new List<RecordSignature>();
            await WithPeers(() => WithSeats(async client =>
            {
                foreach (var i in Enumerable.Range(5, 5))
                {
                    var answer = JsonConvert.DeserializeObject<TermEndSignatureAnswer>(await client.GetStringAsync($"http://{AddressOf(i)}:{Globals.ValAPIPort}/valapi/validator/GetTermEndSignature/750"))!;
                    if (answer.Signature.Length > 0) given.Add(new RecordSignature { SignerAddress = answer.SignerAddress, Signature = answer.Signature });
                }
            }));
            Assert.Equal(5, given.Count);
            return new TermEndOrder { Checkpoint = 750, CheckpointHash = Hex(750), EndsAt = 782, Signatures = given.OrderBy(s => s.SignerAddress, StringComparer.Ordinal).Take(4).ToList() };
        }

        private static bool GaveUp(TermEndOrder order) => TermEnd.Kept().Find(k => k.Order.Checkpoint == order.Checkpoint) is { GivenUp: true };

        /// <summary>
        /// A committee gives the proof for a moment, asks for the signatures itself, makes the next block at once, and goes on past the end as if nothing
        /// was. Then it shows the order. Up to nine blocks past the end the nodes go back, as far as any reorganisation goes. Later they stay where they
        /// are, and finality goes on: the seats have voted from a checkpoint past the end by then, and could not on another branch.
        /// </summary>
        [Theory]
        [InlineData(785, true)]
        [InlineData(791, true)]
        [InlineData(792, false)]
        [InlineData(803, false)]
        [InlineData(811, false)]
        [InlineData(813, false)]
        public async Task AnOrderKeptBack_TakesNoNodeBackFurtherThanAReorganisation(long shownAt, bool goesBack)
        {
            await NetworkThatEndsTerms();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(762, _ => _seats, Honest, Snapshots, due: due, seconds: ProofFor762);
            var order = await AskedAt762();
            await RunCommittee(shownAt, _ => _seats, Honest, Snapshots, due: due, seconds: ProofFor762);
            Assert.Empty(TermEnd.Kept());

            Assert.Null(TermEndService.Take(order));
            await TermEndService.AtTheEndAsync();
            Assert.Equal((goesBack ? 781 : shownAt, goesBack, !goesBack), (Globals.LastBlock.Height, TermEnd.Standing() != null, GaveUp(order)));
            Assert.Null(goesBack ? null : TermEndService.Serve(0));                                 // nobody is given one this node does not follow
            if (goesBack) return;

            Assert.False(TermEnd.Ended(shownAt + 1, CasterMembershipStore.GetForHeight(shownAt + 1)));
            Assert.Null(TermEnd.BlockRefusal(RealBlock(Office)));
            Assert.Equal("known", TermEndService.Take(order));
            await RunCommittee(860, _ => _seats, Honest, Snapshots, due: due);
            await TermEndService.AtTheEndAsync();
            Assert.Equal(860, Globals.LastBlock.Height);
            Assert.True(Finality.LastFinal()!.Epoch >= 83, $"final: {Finality.LastFinal()!.Epoch}");
            Assert.Empty(TermEnd.Unanswered());
        }

        /// <summary>
        /// The other seats had the order in time and elected a committee. This node learns of it thirteen blocks past the end, does not go back by itself, and asks for
        /// the election: it takes that branch from the first seat that has it.
        /// </summary>
        [Fact]
        public async Task ANodeThatLearnsOfTheOrderLate_TakesTheElectedBranch()
        {
            await NetworkThatEndsTerms();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(762, _ => _seats, Honest, Snapshots, due: due, seconds: ProofFor762);
            var order = await AskedAt762();
            await RunCommittee(781, _ => _seats, Honest, Snapshots, due: due, seconds: ProofFor762);
            Assert.Null(TermEndService.Take(order));                                              // what the electors see
            var (elected, refusals) = ElectedAtTheTip(Outside);
            Assert.True(elected != null, string.Join(" | ", refusals));
            var first = RealBlock(MembersOf(elected!), elected);
            Assert.True(DbContext.DB_Config.DropCollection(TermEnd.Collection));                  // and this node, which has not heard of it
            TermEndService.ResetForTests();
            TermEnd.Seconds = () => _seconds;

            await RunCommittee(795, _ => _seats, Honest, Snapshots, due: due);
            Assert.Null(TermEndService.Take(order));
            await TermEndService.TickAsync();
            Assert.Equal((795, true), (Globals.LastBlock.Height, GaveUp(order)));
            for (var turn = 0; turn < 2 && Globals.LastBlock.Height == 795; turn++)
            {
                _seconds += TermEndService.PullSeconds;
                await WithSeats(async _ => await TermEndService.TickAsync(), Elected(first));
            }
            Assert.Equal((782, first.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.Equal(elected!.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }

        /// <summary>
        /// The order comes long after the end, when finality stands still. It takes the node back when it already did at the end, and not when it went on until
        /// then, or when a checkpoint past the end is justified: two thirds of the seats voted for it, and from it since.
        /// </summary>
        [Theory]
        [InlineData(72, 78, true)]
        [InlineData(72, 79, false)]
        [InlineData(73, 78, false)]
        [InlineData(77, 78, false)]
        public async Task WhenFinalityStandsStill_AnOrderThatComesLate_CountsOnlyIfItDidAtTheEnd(long final, long justified, bool goesBack)
        {
            await FinalAt(71, 10);
            await Blocks(781);
            Final(final);
            await Blocks(900);
            Checkpoints.Upsert(new FinalityCheckpointRow { Epoch = justified, Hash = Hex(justified * 10), Justified = true });
            Assert.True(Finality.FinalThrough() < 782);
            Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
            await TermEndService.AtTheEndAsync();
            Assert.Equal(goesBack ? 781 : 900, Globals.LastBlock.Height);
        }
    }
}
