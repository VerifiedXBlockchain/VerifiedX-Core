using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A committee that dates its blocks far back while they come on time. Finality goes on and it hides nothing, so all there is against it is how long before
    /// this node took them its blocks were dated. The same network as in the other tests of the early term end.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>This node took its last blocks as they were made, each this many seconds after its date, the last one's last, and those of the hour before on time.</summary>
        private static void DatedBack(params long[] back)
        {
            var (height, at) = (Globals.LastBlock.Height - back.Length, 5_000_000L);
            FollowedTo(height, at);
            foreach (var by in back) VreeElection.NoteArrival(++height, at += 12, at - by);
        }

        /// <summary>This node took the block at <paramref name="height"/> at a time and those of the hour before one after the other, every twelve seconds, each on time.</summary>
        private static void FollowedTo(long height, long at)
        {
            for (var i = 0; i <= TermEnd.DatedBackSeconds / 12; i++) VreeElection.NoteArrival(height - i, at - 12 * i, at - 12 * i);
        }

        /// <summary>The tip came some seconds ago, and is dated some seconds ago.</summary>
        private static void TipCame(long secondsAgo, long dated)
        {
            TipMade(dated);
            Globals.LastBlockAddedTimestamp = TimeUtil.GetTime() - secondsAgo;
            VreeElection.ClearCachesForTests();
        }

        /// <summary>
        /// A committee whose checkpoints are each dated a second too far back to be signed, and every other block as late as that allows. At whatever pace its blocks come, there is proof against it
        /// at every tip after its first 25 blocks and the checkpoint that follows: for the dates at each of them, or for the pace at a checkpoint or half way to it.
        /// </summary>
        [Theory]
        [InlineData(1, 1)]
        [InlineData(12, 12)]
        [InlineData(1, 71)]
        [InlineData(71, 71)]
        [InlineData(60, 90)]
        [InlineData(1, 300)]
        public async Task ACommitteeWhoseCheckpointsAreNotSigned_IsAlwaysHeldToAccount(int fastest, int slowest)
        {
            await NetworkThatEndsTerms();
            const int epoch = 50;                                                                  // the longest there is on any network
            var random = new Random(fastest * 1_000 + slowest);
            var (from, at) = ((Globals.LastBlock.Height / epoch + 1) * epoch, 5_000_000L);
            FollowedTo(from, at);
            var came = new List<long> { at };
            for (var i = 0; i < 10 * epoch; i++) came.Add(at += random.Next(fastest, slowest + 1));
            var term = new CasterMembershipRecord { EffectiveFromHeight = from + 1 };
            await WithPeers(() =>
            {
                for (var i = 1; i <= 10 * epoch; i++) VreeElection.NoteArrival(from + i, came[i], came[(i + epoch - 1) / epoch * epoch] - TermEnd.UnsignedSeconds - 1);
                for (var c = 2 * epoch; c <= 10 * epoch; c += epoch)
                {
                    Assert.Equal(TermEnd.UnsignedSeconds + 1, VreeElection.DatedBackBy(from + c, from + c));
                    bool Proof(int block) => TermEnd.ProofAgainst(from + block, term) != null;
                    Assert.True(Enumerable.Range(c - epoch + 1, epoch).All(Proof) || Proof(c) || Proof(c - epoch / 2), $"no proof up to checkpoint {c / epoch}");
                    if (slowest <= 71) Assert.True(Enumerable.Range(c - epoch + 1, epoch).All(Proof));
                }
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// Six of ten vote and four do not, so finality stands still. The four are named and suspended for it, unless the checkpoints were dated so far back as they came that a validator may not have
        /// signed them.
        /// </summary>
        [Theory]
        [InlineData(3_600, true, 6)]
        [InlineData(3_601, true, 10)]
        [InlineData(7_200, true, 10)]
        [InlineData(7_200, false, 6)]
        public async Task SeatsThatDoNotSignCheckpointsDatedFarBack_AreNotSuspendedForIt(long back, bool rule, int seated)
        {
            var prior = Globals.SignedReserveWaitHeight;
            try
            {
                await Network(10, Start);
                Globals.SignedReserveWaitHeight = rule ? Start : long.MaxValue;
                await Carry(60, 61, _seats);
                await Carry(61, 62, _seats);
                for (var height = Globals.LastBlock.Height + 1; height <= 1_200; height++) VreeElection.NoteArrival(height, 5_000_000L + 12 * height, 5_000_000L + 12 * height - back);
                await RunTerm(_seats.Take(6).ToList(), _seats.Skip(6).ToList(), Voting.Stopped, 63, 1_200);
                await Through(1_200);
                Assert.Equal(seated, Seated(_seats));
            }
            finally { Globals.SignedReserveWaitHeight = prior; }
        }

        /// <summary>
        /// The chain's dates stand while its blocks come every twelve seconds and carry every vote. The electors end the committee's term, its blocks
        /// count up to the end and none after it, and the committee they elect there, whose blocks are dated right, takes over.
        /// </summary>
        [Fact]
        public async Task ACommitteeThatDatesItsBlocksFarBack_IsReplacedByTheElectors()
        {
            await NetworkThatEndsTerms();
            FollowedTo(Globals.LastBlock.Height, _seconds);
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

        /// <summary>
        /// The electors get a second block at one height after another, each go back one block for it, and take it. When the block came that they went back to is no longer
        /// noted, but how far back it was dated is, so they sign as they would have. One dated right among the last 25 still speaks for the committee, also when they went back to it.
        /// </summary>
        [Theory]
        [InlineData(1, 0, true)]
        [InlineData(24, 0, true)]
        [InlineData(1, 750, false)]
        public async Task AnElectorThatWentBackABlock_KeepsHowFarBackItsBlocksWereDated(int every, long datedRight, bool signs)
        {
            await NetworkThatEndsTerms();
            FollowedTo(Globals.LastBlock.Height, _seconds);
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            Task To(long height, bool again = false) => RunCommittee(height, _ => again ? _seats.Take(0) : _seats, Honest, due: due, back: h => h == datedRight ? 0 : 21 * 3_600);
            await To(Opens(75) - TermEnd.SlowBlocks);
            for (var height = Globals.LastBlock.Height + 1; height <= Opens(75); height++)
            {
                var second = (Opens(75) - height) % every == 0;
                if (second) await TakeSnapshot();
                await To(height);
                if (!second) continue;
                Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
                Assert.Equal((height - 1, null, null), (Globals.LastBlock.Height, VreeElection.ArrivalAt(height - 1), VreeElection.ArrivalAt(height)));
                await To(height, again: true);                                                     // the votes were given with the first
                Assert.NotNull(VreeElection.ArrivalAt(height));
            }
            Assert.Null(TermEnd.LastBlocksTook(Opens(75)));
            await WithPeers(() => { Assert.Equal(signs ? "signed" : NoProof, Answer()); return Task.CompletedTask; });
        }

        /// <summary>
        /// The same through the whole hour before, in which an elector must have followed the chain: it did. It says nothing once it forgot all, as at its start.
        /// </summary>
        [Fact]
        public async Task ANodeThatWentBackABlockAgainAndAgain_StillFollowedTheChain()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Honest);
            var tip = Globals.LastBlock.Height;
            var at = 5_000_000L;
            for (var height = tip - 330; height <= tip; height++)
            {
                VreeElection.NoteArrival(height, at += 6, at - 21 * 3_600);
                VreeElection.TipMovedBackTo(height - 1);
                VreeElection.NoteArrival(height, at += 6, at - 21 * 3_600);
            }
            await WithPeers(() =>
            {
                Assert.Equal("signed", Answer());
                VreeElection.ForgetArrivalsFrom(0);
                Assert.Equal(NoProof, Answer());
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// An elector was on another branch for a while, went back to where it began, and took the blocks beside it. What it waited for there counts as on its own chain: it followed
        /// the chain unless one wait was of twenty minutes or more, or the branch took it the whole hour.
        /// </summary>
        [Fact]
        public async Task AnElectorThatLeftABranch_FollowedTheChainMeanwhile()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Honest);
            var (tip, to) = (Globals.LastBlock.Height, Globals.LastBlock.Height - 60);
            // It waited so long for each block of the branches that it left, one branch after the other, and then for the first of its chain.
            async Task<string> Left(long then, params long[][] branches)
            {
                VreeElection.ForgetArrivalsFrom(0);
                FollowedTo(to, 5_000_000);
                var at = 5_000_000L;
                foreach (var waits in branches)
                {
                    for (var i = 0; i < waits.Length; i++) VreeElection.NoteArrival(to + 1 + i, at += waits[i], at - 21 * 3_600);
                    VreeElection.TipMovedBackTo(to);
                }
                at += then - 12;
                for (var height = to + 1; height <= tip; height++) VreeElection.NoteArrival(height, at += 12, at - 21 * 3_600);
                var answer = "";
                await WithPeers(() => { answer = Answer(); return Task.CompletedTask; });
                return answer;
            }
            Assert.Equal("signed", await Left(20, Each(250, 5)));
            Assert.Equal("signed", await Left(299, Each(299, ForkChoiceUtility.MAX_REORG_DEPTH)));
            Assert.Equal("signed", await Left(20, Each(250, 5), Each(250, 5)));
            Assert.Equal(NoProof, await Left(20, Each(299, 12)));                                  // an hour
            Assert.Equal(NoProof, await Left(20, Each(299, 6), Each(299, 6)));
            Assert.Equal("signed", await Left(1_199, Each(1_199, 1)));
            Assert.Equal(NoProof, await Left(1_200, Each(12, 1)));
            foreach (var cut in new[] { new long[] { 1_200, 1 }, new long[] { 1, 1_200, 1 } })
            {
                Assert.Equal(NoProof, await Left(1, cut));                                         // nothing reached it meanwhile
                Assert.Equal(NoProof, await Left(1, cut, Each(12, 1)));                            // and it still knows that when it goes back again
            }
        }

        /// <summary>
        /// Electors that were cut off for two hours take the blocks of an honest committee, a tenth of a second each, long after they were made. Their peers were cut off with
        /// them and are no further, so by those they are not behind. None signs: not while they catch up, and not in the hour after, when they take the blocks on time.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(4)]
        public async Task ElectorsThatWereCutOffTogether_SignNothingWhileTheyCatchUp(int peersAtTheTip)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(700, _ => _seats, Honest, back: _ => 0);
            var (cut, longest) = (_seconds, 0L);
            for (var h = 701L; h <= 1_100; h++)
            {
                await Apply(h);
                VreeElection.NoteArrival(h, cut + 7_200 + (h - 701) / 10, cut + 12 * (h - 700));
                if (h % 5 == 0)
                    await WithPeers(Each(1_300, peersAtTheTip).Concat(Each(h + 3, 6)).ToList(), () => { Assert.Equal((h, NoProof), (h, Answer(h / 10 * 10 - 20))); return Task.CompletedTask; });
                longest = Math.Max(longest, TermEnd.LastBlocksDatedBack(h) ?? 0);
            }
            Assert.True(longest > 2 * 3_000, $"{longest}s");                                       // by the dates alone they would have
        }

        /// <summary>
        /// What an elector must have seen of the hour before the tip came: blocks through all of it, and no wait for one of them of twenty minutes or more, as no committee
        /// could cause it.
        /// </summary>
        [Fact]
        public async Task AnElectorSigns_OnlyWhenItFollowedTheChainThroughTheLastHour()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Honest);
            var tip = Globals.LastBlock.Height;
            const long at = 5_000_000;
            // The last 25 blocks came twelve seconds apart, dated 21 hours back; before them this node waited so long for each, the last wait last.
            async Task<string> Waited(params long[] waits)
            {
                VreeElection.ForgetArrivalsFrom(0);
                DbContext.DB_Config!.GetCollection(VreeElection.ArrivalCollection).DeleteAll();
                var came = at;
                for (var i = 0; i < TermEnd.SlowBlocks; i++) VreeElection.NoteArrival(tip - i, came - 12 * i, came - 12 * i - 21 * 3_600);
                came -= 12 * (TermEnd.SlowBlocks - 1);
                var height = tip - TermEnd.SlowBlocks + 1;
                foreach (var wait in waits.Reverse()) VreeElection.NoteArrival(--height, came -= wait, came);
                var answer = "";
                await WithPeers(() => { answer = Answer(); return Task.CompletedTask; });
                return answer;
            }
            const long rest = 3_600 - 12 * (TermEnd.SlowBlocks - 1);
            Assert.Equal("signed", await Waited(rest - 2 * 1_199, 1_199, 1_199));
            Assert.Equal("signed", await Waited(1_200, rest - 2 * 1_199, 1_199, 1_199));           // the long wait was before that hour
            Assert.Equal(NoProof, await Waited(1_200, rest - 2 * 1_199 - 1, 1_199, 1_199));        // one second of it was not
            Assert.Equal(NoProof, await Waited(600, 600, 1_200));
            Assert.Equal(NoProof, await Waited(rest - 2 * 1_199 - 1, 1_199, 1_199));                            // it has noted blocks for one second less than an hour
            Assert.Equal(NoProof, await Waited());
        }

        /// <summary>
        /// The committee lets its dates stand when its term is nearly over, as its rotation opens or when the next committee is ratified already. The electors end the term before it
        /// lapses and elect where the chain stops then; the elected committee serves until the lapse, and the chain goes on after it.
        /// </summary>
        [Theory]
        [InlineData(1_110, false)]
        [InlineData(1_130, false)]
        [InlineData(1_130, true)]
        public async Task ACommitteeNearTheEndOfItsTerm_IsReplacedByTheElectors(long checkpoint, bool nextRatified)
        {
            await NetworkThatEndsTerms();
            Globals.VreeRungReplaceHeight = Start;
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            if (nextRatified)
            {
                DbContext.DB_BtcAttest.GetCollection<CommitteeSeedRow>(CommitteeSeed.Collection).Upsert(new CommitteeSeedRow { TermStartHeight = 1_200, CommittedAtHeight = 1, BitcoinHeight = 1, Seed = Hex(77), SeedFixedAtHeight = 1_140 });
                await RunCommittee(1_141, _ => _seats, Honest, due: due);
                TipMade(12);
                await Turn(new(), Array.Empty<Block>(), signs: true);
                Assert.Equal((VreeElection.ScheduledRotationChangeType, 1_212L), (CasterMembershipStore.GetCurrent()!.ChangeType, CasterMembershipStore.GetCurrent()!.EffectiveFromHeight));
            }
            await RunCommittee(checkpoint + Globals.FinalityVoteDelayBlocks, _ => _seats, Honest, due: due);
            DatedBack(Each(36_000));
            await WithPeers(async () => await WithSeats(async _ => await TermEndService.TickAsync()));
            var order = TermEnd.Standing();
            Assert.Equal((checkpoint, checkpoint + 32), (order?.Checkpoint, order?.EndsAt));

            await RunCommittee(order!.EndsAt - 1, _ => _seats, Honest, due: due);
            Assert.Same(order, TermEnd.Standing());
            TipCame(320, 36_000);
            var (elected, refusals) = ElectedAtTheTip(Outside);
            Assert.True(elected != null, string.Join(" | ", refusals));
            Assert.Equal((VreeElection.EmergencyElectionChangeType, order.EndsAt), (elected!.ChangeType, elected.EffectiveFromHeight));
            var (first, why) = await Takes(RealBlock(MembersOf(elected), elected));
            Assert.True(first, why);
            Assert.Null(TermEnd.Standing());
            // It serves until the lapse and has no rotation of its own, ratified or not: twelve blocks past the lapse its certificates count no longer, and the electors elect the next.
            foreach (var tip in new long[] { 1_199, 1_200, 1_212 })
            {
                await RunCommittee(tip, _ => _seats, Honest, due: due);
                TipMade(12);
                Assert.Null(VreeService.CurrentView());
            }
            var (taken, _) = await Takes(RealBlock(MembersOf(elected)));
            Assert.False(taken);
            (elected, refusals) = ElectedAtTheTip(_seats.Except(MembersOf(elected)));
            Assert.True(elected != null, string.Join(" | ", refusals));
            Assert.Equal((VreeElection.EmergencyElectionChangeType, 1_213), (elected!.ChangeType, elected.EffectiveFromHeight));
            (first, why) = await Takes(RealBlock(MembersOf(elected), elected));
            Assert.True(first, why);
        }

        /// <summary>A seed node that is an elector signs while blocks come, also when their dates have it think that the chain stopped; not when it did.</summary>
        [Fact]
        public async Task ASeedNodeThatIsAnElector_SignsWhileBlocksCome()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Honest);
            DatedBack(Each(36_000));
            var state = typeof(BootstrapCoordinationService).GetField("_state", BindingFlags.NonPublic | BindingFlags.Static)!;
            Assert.True(Globals.BootstrapCasterAddresses.Add(Globals.ValidatorAddress!));
            try
            {
                state.SetValue(null, BootstrapCoordinationService.BootstrapState.Agreed);
                foreach (var (came, answer) in new[] { (12L, "signed"), (100L, "signed"), (130L, "this node does not follow the chain") })
                {
                    TipCame(came, 36_000);
                    Assert.True(Globals.IsBootstrapMode);
                    await WithPeers(() => { Assert.Equal((came, answer), (came, Answer())); return Task.CompletedTask; });
                }
            }
            finally
            {
                state.SetValue(null, BootstrapCoordinationService.BootstrapState.Normal);
                Globals.BootstrapCasterAddresses.Remove(Globals.ValidatorAddress!);
            }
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
            FollowedTo(Globals.LastBlock.Height, _seconds);
            await RunCommittee(Opens(75), _ => _seats, Honest, back: _ => 7_200);
            List<string> asked = new();
            await WithPeers(async () => asked = await WithSeats(async _ => await TermEndService.TickAsync()));
            Assert.Equal((ended, ended), (TermEnd.Standing() != null, asked.Any(a => a.Contains("GetTermEndSignature"))));
            await WithPeers(() => { Assert.Equal(ended ? "an order ends this term already" : "a term is not ended early at this height", Answer()); return Task.CompletedTask; });
        }

        /// <summary>
        /// A wallet that no order reached asks for one while blocks are dated half as far back as an elector ends a term on, and for as long after as an order
        /// may be ahead of it. Else it asks only every two minutes.
        /// </summary>
        [Fact]
        public async Task ANodeWithoutAnOrder_AsksWhileBlocksAreDatedFarBack_AndAWhileAfter()
        {
            await NetworkThatEndsTerms();
            VreeService.LocalKey = () => ("", null, "");                                           // a wallet
            Globals.ValidatorAddress = "";
            var last = 0L;
            async Task<bool> Asks()
            {
                var asks = (await WithSeats(async _ => await TermEndService.TickAsync(), (_, _, _) => "0")).Any(a => a.Contains(" GetTermEnd/"));
                if (asks) last = _seconds;
                return asks;
            }
            // It has asked in quiet times, and may ask again once there is something to ask for.
            async Task AskedJustNow() { _seconds += TermEndService.QuietPullSeconds; Assert.True(await Asks()); _seconds += TermEndService.PullSeconds; }
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(740, _ => _seats, Honest, due: due);
            DatedBack(Each(1_800, 26));
            await AskedJustNow();
            Assert.False(await Asks());
            await RunCommittee(762, _ => _seats, Honest, due: due, back: _ => 1_801);
            await AskedJustNow();
            Assert.False(await Asks());                                                            // three of the last 25 are not that far back
            await RunCommittee(765, _ => _seats, Honest, due: due, back: _ => 1_801);
            Assert.True(await Asks());
            for (var tip = 766L; tip <= 830; tip++)
            {
                await RunCommittee(tip, _ => _seats, Honest, due: due, back: _ => 0);              // dated right from here
                if (tip % 3 == 0) Assert.Equal((tip, tip <= TermEnd.EndsAtFor(765) || _seconds - last >= TermEndService.QuietPullSeconds), (tip, await Asks()));  // it asks at most every half minute
            }
        }
    }
}
