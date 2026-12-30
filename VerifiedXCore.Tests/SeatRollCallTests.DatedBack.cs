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
    /// A committee that dates its blocks far back while they come on time. Finality goes on and it hides nothing, so all there is against it is how long before
    /// this node took them its blocks were dated. The same network as in the other tests of the early term end.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>This node took its last blocks on time, each this many seconds after its date, the last one's last.</summary>
        private static void DatedBack(params long[] back)
        {
            var (height, at) = (Globals.LastBlock.Height - back.Length, 5_000_000L);
            VreeElection.NoteArrival(height, at, at);
            foreach (var by in back) VreeElection.NoteArrival(++height, at += 12, at - by);
        }

        /// <summary>
        /// The chain's dates stand while its blocks come every twelve seconds and carry every vote. The electors end the committee's term, its blocks
        /// count up to the end and none after it, and the committee they elect there, whose blocks are dated right, takes over.
        /// </summary>
        [Fact]
        public async Task ACommitteeThatDatesItsBlocksFarBack_IsReplacedByTheElectors()
        {
            await NetworkThatEndsTerms();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            var stood = Opens(75) - TermEnd.SlowBlocks - TermEnd.DatedBackSeconds / 12;             // from here on each block has this one's date
            long Back(long height) => Math.Max(0, height - stood) * 12;
            await RunCommittee(Opens(75), _ => _seats, Honest, tip => Assert.Null(Finality.CommitteeStopsFinality(tip)), due: due, back: Back);
            Assert.True(Finality.LastFinal()!.Epoch >= 73);
            Assert.True(TermEnd.LastBlocksTook(762) <= TermEnd.SlowSeconds);

            List<string> asked = new();
            await WithPeers(async () =>
            {
                Assert.Null(TermEnd.ProofAgainst(761));                                            // one block of the 25 not far enough back
                Assert.NotNull(TermEnd.ProofAgainst(762));
                asked = await WithSeats(async _ => await TermEndService.TickAsync());
            });
            Assert.Contains(asked, a => a.Contains("GetTermEndSignature"));
            var order = TermEnd.Standing();
            Assert.Equal((750, 782, 4), (order?.Checkpoint, order?.EndsAt, order?.Signatures.Count));

            await RunCommittee(781, _ => _seats, Honest, due: due, back: Back);
            Assert.Same(order, TermEnd.Standing());
            var (taken, step) = await Takes(RealBlock(Office));
            Assert.False(taken);
            Assert.StartsWith("BlockValidatorService.ValidateBlock()-termEnd", step);

            var (elected, refusals) = ElectedAtTheTip(Outside);
            Assert.True(elected != null, string.Join(" | ", refusals));
            Assert.Empty(elected!.Casters.Select(c => c.Address).Intersect(Office.Select(s => s.Address)));
            var (first, why) = await Takes(RealBlock(MembersOf(elected), elected));
            Assert.True(first, why);
            Assert.Null(TermEnd.Standing());

            // The new committee dates its blocks right. Its predecessor's are not held against it.
            VreeElection.NoteArrival(782, _seconds += 420, _seconds);
            await RunCommittee(830, _ => _seats, Honest, due: due, back: _ => 0);
            await WithPeers(() =>
            {
                foreach (var tip in new long[] { 783, 800, 806, 807, 830 }) Assert.Null(TermEnd.ProofAgainst(tip));
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// Which dates of the last 25 blocks an elector ends a term on: each of them more than an hour before the block came. One dated right among them is
        /// enough to say nothing, wherever it is, and so is one of which this node did not note it.
        /// </summary>
        [Fact]
        public async Task AnElectorSigns_WhenEachOfTheLastBlocksWasDatedFarBack()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Honest);
            Assert.Equal((25, 3_600), (TermEnd.SlowBlocks, TermEnd.DatedBackSeconds));
            await WithPeers(() =>
            {
                Assert.Equal(NoProof, Answer());
                foreach (var (back, signs) in new[]
                {
                    (Each(0), false), (Each(110), false), (Each(3_600), false), (Each(3_601), true), (Each(21 * 3_600), true), (Each(-3_601), false),
                    (Each(21 * 3_600, 24).Append(0).ToArray(), false), (Each(21 * 3_600, 24).Prepend(0).ToArray(), false),
                    (Each(21 * 3_600, 12).Append(3_600).Concat(Each(21 * 3_600, 12)).ToArray(), false),
                    (Enumerable.Range(0, 25).Select(i => 3_601L + 12 * i).ToArray(), true),        // the dates stand
                    (Each(0, 1).Concat(Each(21 * 3_600)).ToArray(), true),                         // the one before the 25 does not count
                })
                {
                    DatedBack(back);
                    Assert.Equal((string.Join(",", back), signs ? "signed" : NoProof), (string.Join(",", back), Answer()));
                }
                foreach (var height in new long[] { 762, 750, 738 })
                {
                    DatedBack(Each(21 * 3_600));
                    Assert.Equal("signed", Answer());
                    VreeElection.NoteArrival(height, VreeElection.ArrivalAt(height)!.Value);       // when it came, and not when it was dated
                    Assert.Equal((height, NoProof), (height, Answer()));
                }
                return Task.CompletedTask;
            });
            // Most of its peers are further than that: it takes the blocks long after they were made.
            DatedBack(Each(21 * 3_600));
            foreach (var (ahead, answer) in new[] { (26, NoProof), (25, "signed") })
                await WithPeers(Each(Globals.LastBlock.Height + ahead, 3), () => { Assert.Equal((ahead, answer), (ahead, Answer())); return Task.CompletedTask; });
        }

        /// <summary>A committee elected or drawn just now is not charged with the dates of the one before it.</summary>
        [Fact]
        public async Task ACommitteeInOfficeSinceAFewBlocks_IsNotChargedWithTheDatesBefore()
        {
            await NetworkThatEndsTerms();
            var since = Start + TermEnd.SlowBlocks;
            await RunCommittee(700, _ => _seats, Honest);
            foreach (var (tip, charged) in new[] { (since - 1, false), (since, true) })
            {
                Globals.LastBlock = BlockchainData.GetBlockByHeight(tip)!;
                DatedBack(Each(21 * 3_600));
                await WithPeers(() => { Assert.Equal(charged, TermEnd.ProofAgainst(tip) != null); return Task.CompletedTask; });
            }
        }

        /// <summary>The reason is one of the early term end, from its height on: below it nobody signs.</summary>
        [Theory]
        [InlineData(782, true)]
        [InlineData(783, false)]
        public async Task ItsTerm_IsEndedOnlyFromTheRulesHeight(long ruleFrom, bool ended)
        {
            await NetworkThatEndsTerms(ruleFrom);
            await RunCommittee(Opens(75), _ => _seats, Honest, back: _ => 7_200);
            List<string> asked = new();
            await WithPeers(async () => asked = await WithSeats(async _ => await TermEndService.TickAsync()));
            Assert.Equal((ended, ended), (TermEnd.Standing() != null, asked.Any(a => a.Contains("GetTermEndSignature"))));
            await WithPeers(() => { Assert.Equal(ended ? "an order ends this term already" : "a term is not ended early at this height", Answer()); return Task.CompletedTask; });
        }

        /// <summary>
        /// A wallet that no order reached asks for one while blocks are dated half as far back as an elector ends a term on, and for as long after as an order
        /// may be ahead of it.
        /// </summary>
        [Fact]
        public async Task ANodeWithoutAnOrder_AsksWhileBlocksAreDatedFarBack_AndAWhileAfter()
        {
            await NetworkThatEndsTerms();
            VreeService.LocalKey = () => ("", null, "");                                           // a wallet
            Globals.ValidatorAddress = "";
            async Task<bool> Asks() => (await WithSeats(async _ => await TermEndService.TickAsync(), (_, _, _) => "0")).Any(a => a.Contains(" GetTermEnd/"));
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(740, _ => _seats, Honest, due: due);
            DatedBack(Each(1_800, 26));
            Assert.False(await Asks());
            await RunCommittee(762, _ => _seats, Honest, due: due, back: _ => 1_801);
            Assert.False(await Asks());                                                            // three of the last 25 are not that far back
            await RunCommittee(765, _ => _seats, Honest, due: due, back: _ => 1_801);
            Assert.True(await Asks());
            for (var tip = 766L; tip <= 830; tip++)
            {
                await RunCommittee(tip, _ => _seats, Honest, due: due, back: _ => 0);              // dated right from here
                if (tip % 3 == 0) Assert.Equal((tip, tip <= TermEnd.EndsAtFor(765)), (tip, await Asks()));  // it asks at most every half minute
            }
        }
    }
}
