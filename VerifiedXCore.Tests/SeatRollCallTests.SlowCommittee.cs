using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A committee that makes blocks far too slowly, each just before the electors could replace it. Finality goes on and it hides nothing, so
    /// all there is against it is how long its blocks took to come. The same network as in the other tests of the early term end.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>Runs <paramref name="act"/> with peers that report these heights.</summary>
        private static async Task WithPeers(IReadOnlyList<long> heights, Func<Task> act)
        {
            var peers = heights.Select((height, i) => new NodeInfo { NodeIP = $"198.51.100.{i + 1}", NodeHeight = height }).ToList();
            foreach (var p in peers) Assert.True((p.NodeIP.EndsWith("1") ? Globals.ValidatorNodes : Globals.Nodes).TryAdd(p.NodeIP, p));
            try { await act(); }
            finally
            {
                foreach (var p in peers)
                {
                    Globals.Nodes.TryRemove(p.NodeIP, out _);
                    Globals.ValidatorNodes.TryRemove(p.NodeIP, out _);
                }
            }
        }

        /// <summary>As above, with five peers at this node's own height.</summary>
        private static Task WithPeers(Func<Task> act) => WithPeers(Enumerable.Repeat(Globals.LastBlock.Height, 5).ToList(), act);

        /// <summary>This node took its last blocks after these waits, the last one's last.</summary>
        private static void Waited(params long[] waits)
        {
            var (height, at) = (Globals.LastBlock.Height - waits.Length, 5_000_000L);
            VreeElection.NoteArrival(height, at);
            foreach (var wait in waits) VreeElection.NoteArrival(++height, at += wait);
        }

        private static long[] Each(long seconds, int blocks = TermEnd.SlowBlocks) => Enumerable.Repeat(seconds, blocks).ToArray();

        /// <summary>This elector's answer when it is asked to end the term at the newest checkpoint votes are due on.</summary>
        private static string Answer(long? checkpoint = null) =>
            TermEndService.AnswerSignature(checkpoint ?? FinalityVoteService.TargetEpochAt(Globals.LastBlock.Height) * Globals.FinalityEpochBlocks) is var a && a.Signature.Length > 0 ? "signed" : a.Refusal;

        private const string NoProof = "no proof against the committee";

        // ── A slow committee is replaced ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The committee makes a block just before each election would open, and carries every vote: finality goes on, and no election ever opens. The
        /// electors end its term, its blocks count up to the end and none after it, and the committee they elect there takes over. The
        /// blocks' own times say all the while that they came a second apart: nobody goes by those.
        /// </summary>
        [Theory]
        [InlineData(80)]
        [InlineData(290)]
        [InlineData(595)]
        public async Task ACommitteeThatMakesBlocksFarTooSlowly_IsReplacedByTheElectors(long seconds)
        {
            await NetworkThatEndsTerms();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(Opens(75) - TermEnd.SlowBlocks, _ => _seats, Honest, due: due);
            await RunCommittee(Opens(75), _ => _seats, Honest, tip => Assert.Null(Finality.CommitteeStopsFinality(tip)), due: due, seconds: _ => seconds);
            Assert.Equal(1, Globals.LastBlock.Timestamp - BlockchainData.GetBlockByHeight(761)!.Timestamp);
            Assert.True(Finality.LastFinal()!.Epoch >= 73);

            await WithPeers(() => WithSeats(async _ => await TermEndService.TickAsync()));
            var order = TermEnd.Standing();
            Assert.Equal((750, 782, 4), (order?.Checkpoint, order?.EndsAt, order?.Signatures.Count));

            await RunCommittee(781, _ => _seats, Honest, due: due, seconds: _ => seconds);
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

            // The new committee is on time. Its predecessor's blocks, and the wait for its own first one, are not held against it.
            VreeElection.NoteArrival(782, _seconds += 420);
            await RunCommittee(807, _ => _seats, Honest, due: due);
            await WithPeers(() =>
            {
                foreach (var tip in new long[] { 803, 807 })
                {
                    Assert.True(tip == 807 || VreeElection.WaitedFor(tip - TermEnd.SlowBlocks, tip, TermEnd.SlowestWaitSeconds) > 420);
                    Assert.Null(TermEnd.ProofAgainst(tip));
                }
                return Task.CompletedTask;
            });
        }

        /// <summary>A committee elected or drawn just now is not charged with the blocks of the one before it, however slow those were.</summary>
        [Fact]
        public async Task ACommitteeInOfficeSinceAFewBlocks_IsNotChargedWithTheBlocksBefore()
        {
            await NetworkThatEndsTerms();
            var since = Start + TermEnd.SlowBlocks;                                                // the term began at 600
            await RunCommittee(700, _ => _seats, Honest);
            foreach (var (tip, charged) in new[] { (since - 1, false), (since, true) })
            {
                Globals.LastBlock = BlockchainData.GetBlockByHeight(tip)!;
                Waited(Each(290));
                await WithPeers(() => { Assert.Equal(charged, TermEnd.ProofAgainst(tip) != null); return Task.CompletedTask; });
            }
        }

        // ── What counts as slow ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Which waits for the last 25 blocks an elector ends a term on. More than 1,800 seconds together, and no one wait counts for more than 600:
        /// two outages, however long, among ordinary blocks are not enough, nor is a chain at two thirds of its speed.
        /// </summary>
        [Fact]
        public async Task AnElectorSigns_WhenTheLastBlocksTookTooLongTogether()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Honest);
            Assert.Equal((25, 1_800, 600), (TermEnd.SlowBlocks, TermEnd.SlowSeconds, TermEnd.SlowestWaitSeconds));
            await WithPeers(() =>
            {
                Assert.Equal(NoProof, Answer());
                foreach (var (waits, signs) in new[]
                {
                    (Each(12), false), (Each(18), false), (Each(60), false), (Each(72), false), (Each(72, 24).Append(73).ToArray(), true), (Each(290), true),
                    (Each(15, 11).Append(50_000).Concat(Each(15, 12)).Append(50_000).ToArray(), false),   // two outages of half a day
                    (Each(12, 20).Append(900).Append(900).Concat(Each(12, 3)).ToArray(), false),
                    (Each(12, 20).Append(900).Append(900).Append(900).Concat(Each(12, 2)).ToArray(), true),
                    (Each(50_000, 1).Concat(Each(12, 24)).ToArray(), false),
                    (Each(1_000, 2).Append(-50_000).Concat(Each(1, 22)).ToArray(), false),                // the clock was put back
                    (Each(-300), false),
                })
                {
                    Waited(waits);
                    Assert.Equal((string.Join(",", waits), signs ? "signed" : NoProof), (string.Join(",", waits), Answer()));
                }
                return Task.CompletedTask;
            });
        }

        /// <summary>An elector that did not note when each of the last blocks came does not sign: it started again, went back a block, or missed one.</summary>
        [Fact]
        public async Task AnElectorWithAGapInItsTimes_DoesNotSign()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Honest);
            var times = DbContext.DB_Config!.GetCollection<VreeElection.BlockArrival>(VreeElection.ArrivalCollection);
            await WithPeers(() =>
            {
                Waited(Each(290));
                Assert.Equal("signed", Answer());
                foreach (var gap in new long[] { 762, 761, 750, 738, 737 })
                {
                    Waited(Each(290));
                    times.Delete(gap);
                    Assert.Equal((gap, NoProof), (gap, Answer()));
                }
                Waited(Each(290));
                times.Delete(736);
                Assert.Equal("signed", Answer());

                VreeElection.ForgetArrivalsFrom(0);                                                // as at its start
                Assert.Equal(NoProof, Answer());
                return Task.CompletedTask;
            });
        }

        /// <summary>The rule is that of the early term end, from its height on: below it nobody signs, and nobody asks.</summary>
        [Theory]
        [InlineData(782, true)]
        [InlineData(783, false)]
        public async Task ASlowCommitteesTerm_IsEndedOnlyFromTheRulesHeight(long ruleFrom, bool ended)
        {
            await NetworkThatEndsTerms(ruleFrom);
            await RunCommittee(Opens(75), _ => _seats, Honest, seconds: _ => 290);
            List<string> asked = new();
            await WithPeers(async () => asked = await WithSeats(async _ => await TermEndService.TickAsync()));
            Assert.Equal((ended, ended), (TermEnd.Standing() != null, asked.Any(a => a.Contains("GetTermEndSignature"))));
            await WithPeers(() => { Assert.Equal(ended ? "an order ends this term already" : "a term is not ended early at this height", Answer()); return Task.CompletedTask; });
        }

        // ── An elector that is behind ───────────────────────────────────────────────────────────────────────

        /// <summary>
        /// An elector whose peers are further than it can say waits longer for its blocks than the chain took to make them: it does not sign. Most of
        /// the peers that gave a height decide, so that a few cannot keep it from signing.
        /// </summary>
        [Fact]
        public async Task AnElectorThatMayBeBehind_DoesNotSign()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Honest, seconds: _ => 290);
            const long tip = 762, far = 762 + 26, near = 762 + 25;
            foreach (var (heights, signs) in new[]
            {
                (new long[] { tip, tip, tip }, true), (new[] { near, near, near }, true), (new[] { far, far, far }, false),
                (new[] { far, far, tip, tip, tip }, true), (new[] { far, far, far, tip, tip }, false), (new[] { far, tip }, false),
                (new[] { 1_000_000L, 1_000_000L, tip, tip, tip - 3 }, true), (new[] { tip - 700, tip - 700, tip - 700 }, true),
                (Array.Empty<long>(), false), (new long[] { 0, -1, 0 }, false), (new[] { 0, 0, 0, far, -1 }, false), (new[] { 0, 0, 0, tip, -1 }, true),
            })
                await WithPeers(heights, () =>
                {
                    Assert.Equal((string.Join(",", heights), signs ? "signed" : NoProof), (string.Join(",", heights), Answer()));
                    return Task.CompletedTask;
                });
        }

        /// <summary>
        /// Two peers of each kind claim to be far ahead, and the loops drop every other one for being behind those. The dropped ones gave their
        /// heights: this elector does not take itself for behind, neither then nor while the two are all it has.
        /// </summary>
        [Fact]
        public async Task PeersThatOnlyClaimToBeAhead_KeepNoElectorFromSigning()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Honest, seconds: _ => 290);
            var tip = Globals.LastBlock.Height;
            var adjudicator = Globals.AdjudicateAccount;
            PeerConnectionBackoff.ResetForTests();
            void Connect(System.Collections.Concurrent.ConcurrentDictionary<string, NodeInfo> pool, int from, int peers)
            {
                for (var i = 0; i < peers; i++) pool[$"198.51.100.{from + i}"] = new NodeInfo { NodeIP = $"198.51.100.{from + i}", NodeHeight = i < 2 ? tip + 26 : tip };
            }
            try
            {
                Globals.AdjudicateAccount = null;
                for (var turn = 0; turn < 3; turn++)                                              // the dropped ones come back, and are dropped again
                {
                    Connect(Globals.Nodes, 1, 10);
                    Connect(Globals.ValidatorNodes, 21, 20);
                    Assert.Equal("signed", Answer());
                    await DropsThoseBehind(Globals.Nodes, P2PClient.RemoveNode);
                    await DropsThoseBehind(Globals.ValidatorNodes, P2PValidatorClient.RemoveNode);
                    Assert.Equal((2, 2, "signed"), (Globals.Nodes.Count, Globals.ValidatorNodes.Count, Answer()));
                }
                PeerConnectionBackoff.ResetForTests();                                            // with no word of the dropped ones the two decide
                Assert.Equal(NoProof, Answer());
            }
            finally
            {
                Globals.AdjudicateAccount = adjudicator;
                Globals.Nodes.Clear();
                Globals.ValidatorNodes.Clear();
                PeerConnectionBackoff.ResetForTests();
            }
        }

        /// <summary>
        /// The loops of the peers and of the validators connect to one address each on their own. A peer in both counts once: two that claim to be far ahead there do
        /// not outweigh three that are at this node's height, neither while those are connected nor once they were dropped or are asked anew.
        /// </summary>
        [Theory]
        [InlineData(2, 3, "signed")]
        [InlineData(3, 3, NoProof)]
        public async Task APeerConnectedInBothWays_CountsOnce(int ahead, int here, string answer)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Honest, seconds: _ => 290);
            var tip = Globals.LastBlock.Height;
            PeerConnectionBackoff.ResetForTests();
            try
            {
                foreach (var pool in new[] { Globals.Nodes, Globals.ValidatorNodes })
                    for (var i = 1; i <= ahead; i++) pool[$"198.51.100.{i}"] = new NodeInfo { NodeIP = (pool == Globals.Nodes ? "" : "::ffff:") + $"198.51.100.{i}", NodeHeight = tip + 26 };
                for (var i = 11; i < 11 + here; i++) Globals.Nodes[$"198.51.100.{i}"] = new NodeInfo { NodeIP = $"198.51.100.{i}", NodeHeight = tip };
                Assert.Equal(answer, Answer());
                for (var i = 11; i < 11 + here; i++)
                {
                    PeerConnectionBackoff.MarkLagEvicted($"198.51.100.{i}", probeFailed: false, tip);
                    Globals.Nodes[$"198.51.100.{i}"].NodeHeight = 0;                              // connected again, and not asked yet
                }
                Assert.Equal(answer, Answer());
                for (var i = 11; i < 11 + here; i++) Globals.Nodes.TryRemove($"198.51.100.{i}", out _);
                Assert.Equal(answer, Answer());
            }
            finally
            {
                Globals.Nodes.Clear();
                Globals.ValidatorNodes.Clear();
                PeerConnectionBackoff.ResetForTests();
            }
        }

        /// <summary>What the height loops of Program and ValidatorService do with a pool (PeerHeightTrustTests looks at their text).</summary>
        private static async Task DropsThoseBehind(System.Collections.Concurrent.ConcurrentDictionary<string, NodeInfo> pool, Func<NodeInfo, Task> remove)
        {
            var behindBelow = P2PClient.BehindBelow(pool.Values.Select(x => x.NodeHeight));
            foreach (var node in pool.Values)
            {
                if (node.NodeHeight >= behindBelow) continue;
                PeerConnectionBackoff.MarkLagEvicted(node.NodeIP, probeFailed: node.NodeHeight < 0, node.NodeHeight);
                await remove(node);
            }
        }

        /// <summary>
        /// A chain that is on time, and nodes that are not: cut off for a while, again and again, or slower at taking blocks than the chain is at
        /// making them, and faster again later. Whenever one waited long enough to call the committee slow, or took its last blocks long enough after their
        /// dates, it is so far behind that it does not sign.
        /// </summary>
        [Fact]
        public async Task OnAChainThatIsOnTime_NoNodeEverCallsTheCommitteeSlow()
        {
            await NetworkThatEndsTerms();
            var random = new Random(1_200);
            var (looksSlow, looksDatedBack, closest) = (0, 0, long.MaxValue);
            for (var run = 0; run < 12; run++)
            {
                const int blocks = 1_200;                                                          // those the node takes, of a chain that goes on
                var made = new long[20 * blocks];
                for (var i = 1; i < made.Length; i++) made[i] = made[i - 1] + random.Next(10, 16);
                var (at, work, cutUntil) = (0L, 0L, 0L);
                var arrivals = new long[blocks];
                for (var i = 0; i < blocks; i++)
                {
                    if (i % 60 == 0) work = run % 2 == 0 && random.Next(3) == 0 ? random.Next(0, 300) : 0; // seconds this node needs for a block
                    if (run % 3 != 0 && random.Next(20) == 0) cutUntil = Math.Max(at, made[i]) + random.Next(0, 6_000);
                    arrivals[i] = at = Math.Max(Math.Max(made[i], cutUntil), at + work);
                }
                var rows = DbContext.DB_Config!.GetCollection<VreeElection.BlockArrival>(VreeElection.ArrivalCollection);
                rows.DeleteAll();
                rows.InsertBulk(arrivals.Select((a, i) => new VreeElection.BlockArrival { Id = i + 1, At = a, Made = made[i] }));
                for (var i = TermEnd.SlowBlocks; i < blocks; i += 3)
                {
                    var longAgo = TermEnd.LastBlocksDatedBack(i + 1) > TermEnd.DatedBackSeconds;   // it takes them long after they were made
                    if (longAgo) looksDatedBack++;
                    if (!longAgo && !(TermEnd.LastBlocksTook(i + 1) > TermEnd.SlowSeconds)) continue;
                    var network = made.Count(m => m <= arrivals[i]);                               // the height of a peer that is on time
                    Assert.NotEqual(made.Length, network);
                    looksSlow++;
                    closest = Math.Min(closest, network - (i + 1));
                    await WithPeers(Each(network, 5), () => { Assert.True(P2P.P2PClient.MayBeBehind(i + 1, TermEnd.SlowBlocks)); return Task.CompletedTask; });
                }
            }
            Assert.True(looksSlow > 100 && looksDatedBack > 100, $"{looksSlow} times, {looksDatedBack} of them for the dates");
            Assert.True(closest > 3 * TermEnd.SlowBlocks, $"{closest} blocks behind at the least");
        }

        // ── Asking for an order ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A wallet that no order reached asks for one while blocks come slowly, though finality goes on, and gets it. It goes on asking when the
        /// committee is on time again, as one that knows of the order would be, for as long as an order may be ahead of it. Else it asks only every two minutes.
        /// </summary>
        [Fact]
        public async Task ANodeWithoutAnOrder_AsksWhileBlocksComeSlowly_AndAWhileAfter()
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
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(740, _ => _seats, Honest, due: due);
            Waited(Each(12));
            await Asks();
            _seconds += TermEndService.QuietPullSeconds - 1;
            Assert.False(await Asks());                                                            // on time: nothing to ask for
            await RunCommittee(762, _ => _seats, Honest, due: due, seconds: _ => 80);
            Assert.True(await Asks());
            var slow = 762L;
            for (var tip = 763L; tip <= 830; tip++)
            {
                await RunCommittee(tip, _ => _seats, Honest, due: due);                            // on time from here
                Assert.Null(Finality.CommitteeStopsFinality(tip));
                if (tip % 3 != 0) continue;                                                        // it asks at most every half minute
                if (TermEnd.LastBlocksTook(tip) > TermEnd.SlowSeconds / 2) slow = tip;
                Assert.Equal((tip, tip <= TermEnd.EndsAtFor(slow) || _seconds - last >= TermEndService.QuietPullSeconds), (tip, await Asks()));
            }
            Assert.InRange(slow, 765, 790);
        }

        /// <summary>The same wallet takes the order it is given, and stops at the end of the term as every node that has it.</summary>
        [Fact]
        public async Task AWallet_TakesTheOrderThatEndsASlowCommitteesTerm()
        {
            await NetworkThatEndsTerms();
            VreeService.LocalKey = () => ("", null, "");
            Globals.ValidatorAddress = "";
            await RunCommittee(Opens(75), _ => _seats, Honest, seconds: _ => 290);
            var order = JsonConvert.SerializeObject(Order(750, Outside.Take(4)));
            var asked = await WithSeats(async _ => await TermEndService.TickAsync(), (_, path, _) => path.StartsWith("GetTermEnd/") ? order : "0");
            Assert.Equal(TermEndService.PullFrom, asked.Count(a => a.Contains(" GetTermEnd/")));
            Assert.Equal(782, TermEnd.Standing()?.EndsAt);
        }

        /// <summary>A node that cannot say how long its last blocks took, as after a start, asks too.</summary>
        [Fact]
        public async Task ANodeThatStartedJustNow_AsksForAnOrder()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(740, _ => _seats, Honest);
            VreeElection.ForgetArrivalsFrom(0);
            Assert.Contains(await WithSeats(async _ => await TermEndService.TickAsync(), (_, _, _) => "0"), a => a.Contains(" GetTermEnd/"));
        }
    }
}
