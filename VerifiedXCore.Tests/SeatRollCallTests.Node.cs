using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>What a node says of the other seats (SeatRollCallService), from what it heard itself.</summary>
    public partial class SeatRollCallTests
    {
        private HashSet<string> Said(string? bits)
        {
            var members = ValidatorSeats.SetInForceAt(Globals.LastBlock.Height + 1)!.Members;
            var bytes = bits == null ? Array.Empty<byte>() : Convert.FromHexString(bits);
            return members.Where((_, i) => i / 8 < bytes.Length && (bytes[i / 8] >> (i % 8) & 1) == 1).ToHashSet();
        }

        /// <summary>
        /// Four of ten seats vote and the committee leaves their votes out, for a whole term. Each of the others heard them, so its
        /// heartbeat names nobody, the change point suspends nobody, and the votes heard are passed on to the committee.
        /// </summary>
        [Fact]
        public async Task ASeatWhoseVotesAreLeftOutOfBlocks_IsHeard_AndNotNamed()
        {
            await Network(10, Start);
            var sent = new List<(string Ip, string Voter)>();
            FinalityVoteService.Post = (ip, json) => { lock (sent) sent.Add((ip, JObject.Parse(json).Value<string>("Text")!.Split('|')[^1])); return Task.FromResult<string?>("held"); };
            await Carry(60, 61, _seats);
            await Carry(61, 62, _seats);
            var (carried, leftOut) = (_seats.Take(6).ToList(), _seats.Skip(6).ToList());
            await RunTerm(carried, leftOut, Voting.Regular, 63, 1_188, carryOthersVotes: false);

            // The votes for checkpoint 117 go to the committee once they were all due; those a block carried do not. Once.
            Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(new[] { "5.5.5.1", "5.5.5.2", "5.5.5.3" }.Select((ip, i) => new Peers { PeerIP = ip, ValidatorAddress = _seats[i + 3].Address }));
            try { await RunTerm(carried, leftOut, Voting.Regular, 63, 1_190, carryOthersVotes: false); }
            finally { Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(); }
            Assert.Equal(4 * SeatRollCallService.RelayTargets, sent.Count);
            Assert.Equal(leftOut.Select(s => s.Address).OrderBy(a => a), sent.Select(x => x.Voter).Distinct().OrderBy(a => a));
            Assert.All(sent, x => Assert.StartsWith("5.5.5.", x.Ip));

            Globals.ValidatorAddress = carried[0].Address;
            Assert.NotNull(Finality.OutageSince(1_200));
            Assert.Null(SeatRollCallService.StatementFor(1_190));
            Assert.All(_seats, s => Assert.Null(ValidatorSeats.Row(s.Address)!.RollCallFor));

            await Through(1_200);
            Assert.Equal(10, Seated(_seats));
        }

        /// <summary>
        /// The votes no block carries are to reach two members each. Those too few took are sent again at the next turns, to members
        /// that did not take them, three turns in all for a checkpoint; one a block carries meanwhile is not. While this node knows
        /// no committee, no turn is used.
        /// </summary>
        [Fact]
        public async Task AVoteTheCommitteeDidNotTake_IsSentAgain_AFewTimes()
        {
            await Network(10, Start);
            await Carry(60, 61, _seats);
            await Carry(61, 62, _seats);
            var (carried, leftOut) = (_seats.Take(6).ToList(), _seats.Skip(6).OrderBy(s => s.Address, StringComparer.Ordinal).ToList());
            var sent = new List<(string Voter, string Ip)>();
            Func<string, string, bool> takes = (_, _) => false;
            FinalityVoteService.Post = (ip, json) =>
            {
                var voter = JObject.Parse(json).Value<string>("Text")!.Split('|')[^1];
                lock (sent) sent.Add((voter, ip));
                return Task.FromResult(takes(voter, ip) ? "held" : null);
            };
            async Task<List<(string Voter, string Ip)>> Turn()
            {
                sent.Clear();
                await FinalityVoteService.StepAsync();
                return sent.OrderBy(x => x.Voter, StringComparer.Ordinal).ThenBy(x => x.Ip, StringComparer.Ordinal).ToList();
            }
            Task VotesHeardAt(long tip) => RunTerm(carried, leftOut, Voting.Regular, 63, tip + 1, carryOthersVotes: false);   // the first block at which all votes for a checkpoint were due
            void Committee(int members) => Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(
                Enumerable.Range(1, members).Select(i => new Peers { PeerIP = $"5.5.5.{i}", ValidatorAddress = _seats[i + 2].Address }));
            List<(string, string)> ToBoth(IEnumerable<Seat> seats) => seats.SelectMany(s => new[] { (s.Address, "5.5.5.1"), (s.Address, "5.5.5.2") }).ToList();
            try
            {
                await VotesHeardAt(1_157);
                for (var i = 0; i < 4; i++) Assert.Empty(await Turn());
                Committee(3);
                for (var i = 0; i < SeatRollCallService.RelayTries; i++)
                    Assert.Equal(leftOut.SelectMany(s => new[] { s.Address, s.Address }), (await Turn()).Select(x => x.Voter));
                Assert.Empty(await Turn());

                // One member takes them, but not the first seat's: the others' go to the other member only.
                await VotesHeardAt(1_167);
                Committee(2);
                takes = (voter, ip) => ip == "5.5.5.1" && voter != leftOut[0].Address;
                Assert.Equal(ToBoth(leftOut), await Turn());
                takes = (_, _) => true;
                Assert.Equal(ToBoth(leftOut.Take(1)).Concat(leftOut.Skip(1).Select(s => (s.Address, "5.5.5.2"))), await Turn());
                Assert.Empty(await Turn());

                // A block carries one of them after the first turn.
                await VotesHeardAt(1_177);
                takes = (_, _) => false;
                Assert.Equal(ToBoth(leftOut), await Turn());
                await Apply(1_178, VotesTx(new[] { Vote(leftOut[0], 62, 116) }, 1_178));
                Assert.Equal(ToBoth(leftOut.Skip(1)), await Turn());
            }
            finally { Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(); }
        }

        /// <summary>
        /// Blocks carry none of the votes this node heard. However many they are, it has begun to pass on all of them within ten turns of its
        /// loop, evenly: up to 160 as before, sixteen a turn.
        /// </summary>
        [Theory]
        [InlineData(100, 16, 7)]
        [InlineData(300, 30, 10)]
        public async Task HoweverManyVotesWait_AllAreBegunWithinTenTurns(int seats, int aTurn, int turns)
        {
            await Network(seats, Start);
            foreach (var target in new[] { 61L, 62L })
            {
                await Through(Opens(target) - 1);
                await Apply(Opens(target), _seats.Take(Finality.Need(seats)).Chunk(50).Select(c => VotesTx(c.Select(s => Vote(s, target - 1, target)), Opens(target))).ToArray());
            }
            var tip = Opens(70);
            while (Globals.LastBlock.Height < tip) { await FinalityVoteService.StepAsync(); await Apply(Globals.LastBlock.Height + 1); }
            var votes = _seats.Select(s => Vote(s, 62, 70)).ToList();
            await Task.WhenAll(votes.Chunk(50).Select(c => Task.Run(() => { foreach (var v in c) Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature)); })));
            await Through(tip + Globals.FinalityEpochBlocks / 2);
            var sent = new List<string>();
            FinalityVoteService.Post = (_, json) => { lock (sent) sent.Add(JObject.Parse(json).Value<string>("Text")!.Split('|')[^1]); return Task.FromResult<string?>("held"); };
            Globals.ValidatorAddress = _seats[0].Address;
            Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(Enumerable.Range(1, 5).Select(i => new Peers { PeerIP = $"5.5.5.{i}", ValidatorAddress = _seats[i].Address }));
            try
            {
                var begun = new HashSet<string>();
                for (var turn = 1; turn <= turns; turn++)
                {
                    sent.Clear();
                    await FinalityVoteService.StepAsync();
                    Assert.True(sent.Distinct().Count() <= aTurn, $"{sent.Distinct().Count()} in turn {turn}");
                    Assert.Equal(sent.Distinct().Count() * SeatRollCallService.RelayTargets, sent.Count);
                    begun.UnionWith(sent);
                    Assert.Equal(turn == turns, begun.Count == seats);
                }
            }
            finally { Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(); }
        }

        /// <summary>
        /// Two of ten seats are away. A node names them as silent once the change point could suspend them, unless a heartbeat of
        /// theirs waits in its mempool. A node that has not listened long enough, or that hears no more than half of the
        /// reference, names nobody: it is the one that is cut off.
        /// </summary>
        [Fact]
        public async Task ANodeNamesWhomItDidNotHear_ButNobodyWhenItIsCutOffItself()
        {
            await Network(10, Start);
            Globals.SeatSuspendBlocks = 500;
            var (here, away) = (_seats.Take(8).ToList(), _seats.Skip(8).ToList());
            await RunTerm(here, away.Take(0).ToList(), Voting.Regular, 61, 1_190);
            Globals.ValidatorAddress = here[0].Address;
            var said = SeatRollCallService.StatementFor(1_190)!;
            Assert.Equal(1_200, said.ChangePoint);
            Assert.Equal(away.Select(s => s.Address).ToHashSet(), Said(said.Silent));
            Assert.Null(said.NotVoting);                                                          // finality goes on without them

            // The heartbeat loop sends it before the next regular heartbeat, once it differs from what is on chain.
            string? Why(long tip, long last) => VBTCValidatorHeartbeatService.WhyNow(tip, new Bitcoin.Models.VBTCValidator { ValidatorAddress = here[0].Address, IsActive = true, LastHeartbeatBlock = last });
            Assert.True(ValidatorSeats.Row(here[0].Address)!.RollCallFor == 1_200);
            Assert.Null(Why(1_189, 1_050));
            var row = SeatRows.FindById(here[0].Address);
            (row.RollCallFor, row.RollCallSilent) = (null, null);
            SeatRows.Update(row);
            Assert.StartsWith("roll call", Why(1_189, 1_050));
            Assert.Null(Why(1_189, 1_100));                                                        // a block takes one in 100
            Assert.Null(Why(1_040, 900));                                                          // the second half of the window only

            // A heartbeat waiting in the mempool, left out of blocks: heard.
            SeatRollCallService.WaitingLife = () => new[] { away[0].Address };
            await Apply(1_190);
            await FinalityVoteService.StepAsync();
            Assert.Equal(new[] { away[1].Address }, Said(SeatRollCallService.StatementFor(1_191)!.Silent));

            // Not a seat; started too late; hears half.
            Globals.ValidatorAddress = NewSeat().Address;
            Assert.Null(SeatRollCallService.StatementFor(1_191));
            Globals.ValidatorAddress = here[0].Address;
            SeatRollCallService.ResetForTests();
            Assert.Null(SeatRollCallService.StatementFor(1_191));
            await FinalityVoteService.StepAsync();
            Assert.Null(SeatRollCallService.StatementFor(1_191));
        }

        /// <summary>
        /// Eight of ten seats named the two that are away. Then their nodes start again, or see a reorganisation of a few blocks:
        /// neither takes back what they said, in a heartbeat of its own or in the one a node sends when it starts.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANodeThatCannotSay_DoesNotTakeBackWhatItSaid(bool restart)
        {
            await Network(10, Start);
            Globals.SeatSuspendBlocks = 500;
            var (here, away) = (_seats.Take(8).ToList(), _seats.Skip(8).ToList());
            await RunTerm(here, new List<Seat>(), Voting.Regular, 61, 1_160);
            Assert.All(here, s => Assert.Equal(1_200, ValidatorSeats.Row(s.Address)!.RollCallFor));
            var tip = Globals.LastBlock;
            Globals.ValidatorAddress = here[0].Address;
            if (restart) SeatRollCallService.ResetForTests();
            else
            {
                Globals.LastBlock = BlockchainData.GetBlockByHeight(tip.Height - 8)!;
                await FinalityVoteService.StepAsync();
                Globals.LastBlock = tip;
            }
            await FinalityVoteService.StepAsync();
            var again = new List<Transaction>();
            foreach (var s in here)
            {
                Globals.ValidatorAddress = s.Address;
                Assert.Null(VBTCValidatorHeartbeatService.WhyNow(1_160, new Bitcoin.Models.VBTCValidator { ValidatorAddress = s.Address, IsActive = true, LastHeartbeatBlock = 1_050 }));
                var data = VBTCValidatorHeartbeatService.HeartbeatData(new { ValidatorAddress = s.Address, IPAddress = "8.8.8.8", FrostPublicKey = s.Pub, IsS3C = false }, 1_161);
                Assert.Equal(away.Select(a => a.Address).ToHashSet(), Said(SeatRollCall.Read(s.Address, data, 1_161)!.Silent));
                again.Add(Signed(s, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, data));
            }
            await Apply(1_160, again.ToArray());
            await Through(1_200);
            Assert.Equal((8, 0), (Seated(here), Seated(away)));
        }

        /// <summary>A reorganisation of a few blocks loses nothing this node heard: it can still say what it has not said yet.</summary>
        [Fact]
        public async Task ANodeCanStillSay_AfterAShortReorganisation()
        {
            await Network(10, Start);
            Globals.SeatSuspendBlocks = 500;
            await RunTerm(_seats.Take(8).ToList(), new List<Seat>(), Voting.Regular, 61, 1_160);
            Globals.ValidatorAddress = _seats[0].Address;
            var row = SeatRows.FindById(_seats[0].Address);
            (row.RollCallFor, row.RollCallSilent) = (null, null);
            SeatRows.Update(row);
            var tip = Globals.LastBlock;
            foreach (var at in new[] { tip, BlockchainData.GetBlockByHeight(tip.Height - 8)!, tip })
            {
                Globals.LastBlock = at;
                await FinalityVoteService.StepAsync();
            }
            Assert.Equal(_seats.Skip(8).Select(s => s.Address).ToHashSet(), Said(SeatRollCallService.StatementFor(1_160)?.Silent));
        }

        /// <summary>
        /// Six of ten vote and name the four that do not. Then one of the six stops too: with only half heard voting regularly a node
        /// cannot say who votes any more, and repeats that part of what it said.
        /// </summary>
        [Fact]
        public async Task ANodeThatCannotSayWhoVotes_RepeatsThatPart()
        {
            await Network(10, Start);
            var (voting, others) = (_seats.Take(6).ToList(), _seats.Skip(6).ToList());
            await Carry(60, 61, _seats);
            await Carry(61, 62, _seats);
            await RunTerm(voting, others, Voting.Stopped, 63, 1_100);
            await RunTerm(voting.Take(5).ToList(), others, Voting.Stopped, 63, 1_190);
            Globals.ValidatorAddress = voting[0].Address;
            Assert.Equal(others.Select(s => s.Address).ToHashSet(), Said(SeatRollCallService.StatementFor(1_190)?.NotVoting));
        }

        /// <summary>
        /// A node that was behind for the votes of four checkpoints of the twelve still names the seats that stopped voting, and
        /// nobody else: what it missed counts for everyone. For five it cannot say.
        /// </summary>
        [Theory]
        [InlineData(Voting.Stopped, 40, 4)]
        [InlineData(Voting.EveryOther, 40, 0)]
        [InlineData(Voting.Stopped, 50, 0)]
        public async Task ANodeThatWasBehindForAWhile_CountsWhatItMissedForEveryone(Voting four, int blocks, int named)
        {
            await Network(10, Start);
            var (voting, others) = (_seats.Take(6).ToList(), _seats.Skip(6).ToList());
            await Carry(60, 61, _seats);
            await Carry(61, 62, _seats);
            await RunTerm(voting, others, four, 63, 1_190, carryOthersVotes: false, behind: (1_099, 1_099 + blocks - 1));
            Globals.ValidatorAddress = voting[0].Address;
            var row = SeatRows.FindById(voting[0].Address);                                        // as if it had said nothing yet
            (row.RollCallFor, row.RollCallNotVoting) = (null, null);
            SeatRows.Update(row);
            Assert.Equal(named, Said(SeatRollCallService.StatementFor(1_190)?.NotVoting).Count);
        }

        /// <summary>A vote this node holds already is known at once: it is passed on by many, and who may vote is read from every seat's row.</summary>
        [Fact]
        public async Task AVoteHeldAlready_IsKnown_BeforeTheVotersAreRead()
        {
            await Network(10, Start);
            await Through(Opens(61));
            var asked = 0;
            FinalityVotePool.IsVoter = (voter, source, target) => { asked++; return Finality.IsVoterOf(voter, source, target); };
            var vote = Vote(_seats[0], 60, 61);
            Assert.Null(FinalityVotePool.Receive(vote.Vote.Text, vote.Signature));
            Assert.Equal("known", FinalityVotePool.Receive(vote.Vote.Text, vote.Signature));
            Assert.Equal(1, asked);
        }

        /// <summary>A seat's vote goes to every other seat at the address this node knows and at the last one on chain.</summary>
        [Fact]
        public async Task AVote_IsSentToTheLastAddressOnChain_OfASeatThisNodeDoesNotKnow()
        {
            await Network(10, Start);
            await Apply(602, _seats.Select((s, i) => Life(s, ip: $"7.7.7.{i + 1}")).ToArray());
            await Through(Opens(61));
            var sent = new List<string>();
            FinalityVoteService.Post = (ip, _) => { lock (sent) sent.Add(ip); return Task.FromResult<string?>("held"); };
            FinalityVoteService.LocalKey = () => (_seats[0].Address, _seats[0].Key, _seats[0].Pub);
            FinalityVoteRecord.UseMemoryForTests(true);
            SigningRecord.UseMemoryForTests(true);
            Assert.True(Globals.NetworkValidators.TryAdd(_seats[1].Address, new NetworkValidator { Address = _seats[1].Address, IPAddress = "::ffff:6.6.6.6" }));
            try { await FinalityVoteService.StepAsync(); }
            finally
            {
                Globals.NetworkValidators.TryRemove(_seats[1].Address, out _);
                FinalityVoteRecord.UseMemoryForTests(false);
                SigningRecord.UseMemoryForTests(false);
                FinalityVoteService.ResetForTests();
            }
            Assert.Equal(Enumerable.Range(2, 9).Select(i => $"7.7.7.{i}").Append("6.6.6.6").OrderBy(x => x, StringComparer.Ordinal), sent.OrderBy(x => x, StringComparer.Ordinal));
        }

        /// <summary>
        /// A seat that asked to leave before the first change point of the roll call has no address on its row there, and this node does not
        /// know it. Its last one is looked up beside the voting, once, and the next votes go there too: a later vote needs no old block.
        /// </summary>
        [Fact]
        public async Task AVote_IsSentToTheLastAddress_OfASeatThatAskedToLeaveBeforeTheRollCallStarts()
        {
            await Network(10, 1_000);
            await Apply(602, _seats.Select((s, i) => Life(s, ip: $"7.7.7.{i + 1}")).ToArray());
            await Apply(603, Life(_seats[9], ip: "7.7.8.10"));
            var leaves = _seats[9];
            for (var i = 8; i < 10; i++)                                                               // one is served a change point
            {
                await Through(791 + i);
                await Apply(792 + i, Signed(_seats[i], TransactionType.VBTC_V2_VALIDATOR_EXIT, JObject.FromObject(new { ValidatorAddress = _seats[i].Address }).ToString()));
                ValidatorSeats.RequestLeave(_seats[i].Address, 792 + i, toS3C: false);                 // as the bonds do, which are off here
            }
            var sent = new List<string>();
            FinalityVoteService.Post = (ip, _) => { lock (sent) sent.Add(ip); return Task.FromResult<string?>("held"); };
            FinalityVoteService.LocalKey = () => (_seats[0].Address, _seats[0].Key, _seats[0].Pub);
            FinalityVoteRecord.UseMemoryForTests(true);
            SigningRecord.UseMemoryForTests(true);
            async Task<List<string>> SentAt(long tip)
            {
                await Through(tip);
                sent.Clear();
                await FinalityVoteService.StepAsync();
                await FinalityVoteService.AddressLookUp;
                return sent.OrderBy(x => x, StringComparer.Ordinal).ToList();
            }
            var staying = Enumerable.Range(2, 7).Select(i => $"7.7.7.{i}").ToList();
            try
            {
                Assert.Empty(await SentAt(Opens(110)));                                                // no row has one before the first change point
                Assert.Equal(staying, await SentAt(Opens(121)));
                Assert.Equal((SeatState.Seat, null), (StateOf(leaves), ValidatorSeats.Row(leaves.Address)!.LastIPAddress));
                Assert.Equal(staying.Append("7.7.8.10"), await SentAt(Opens(122)));
                BlockchainData.GetBlocks().DeleteMany(b => b.Height == 602 || b.Height == 603);
                Assert.Equal(staying.Append("7.7.8.10"), await SentAt(Opens(123)));
            }
            finally
            {
                FinalityVoteRecord.UseMemoryForTests(false);
                SigningRecord.UseMemoryForTests(false);
                FinalityVoteService.ResetForTests();
            }
        }

        /// <summary>Every heartbeat a node builds goes through HeartbeatData: one without a roll call takes the last one back.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryHeartbeatThisNodeBuilds_CarriesItsRollCall()
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !Directory.Exists(Path.Combine(root.FullName, "VerifiedXCore", "Services"))) root = root.Parent;
            var built = 0;
            foreach (var file in Directory.GetFiles(Path.Combine(root!.FullName, "VerifiedXCore"), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
            {
                var text = File.ReadAllText(file);
                for (var at = text.IndexOf(Built, StringComparison.Ordinal); at >= 0; at = text.IndexOf(Built, at + 1, StringComparison.Ordinal), built++)
                {
                    var data = text.IndexOf("Data = ", at, StringComparison.Ordinal);
                    Assert.True(data > 0 && text.Substring(data, 60).Contains("HeartbeatData("), $"{file}: a heartbeat not written by VBTCValidatorHeartbeatService.HeartbeatData");
                }
            }
            Assert.True(built >= 2);
        }
        private const string Built = "TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT,";

        /// <summary>A node that hears only half of the reference (itself among them) names nobody, though six do not reach it.</summary>
        [Theory]
        [InlineData(5, false)]
        [InlineData(6, true)]
        public async Task ANodeThatHearsNoMoreThanHalf_NamesNobody(int hears, bool names)
        {
            await Network(10, Start);
            Globals.SeatSuspendBlocks = 500;
            await RunTerm(_seats.Take(hears).ToList(), new List<Seat>(), Voting.Regular, 61, 1_190);
            Globals.ValidatorAddress = _seats[0].Address;
            Assert.Equal(names, SeatRollCallService.StatementFor(1_190) != null);
        }

        /// <summary>The roll call goes into the heartbeat this node sends, beside its other fields; outside the window, or with nobody to name, the heartbeat is as it was.</summary>
        [Fact]
        public async Task TheHeartbeat_CarriesTheRollCall_OnlyWhenItNamesSomebody()
        {
            await Network(10, Start);
            Globals.SeatSuspendBlocks = 500;
            await RunTerm(_seats.Take(8).ToList(), new List<Seat>(), Voting.Regular, 61, 1_190);
            Globals.ValidatorAddress = _seats[0].Address;
            var fields = new { ValidatorAddress = _seats[0].Address, IPAddress = "8.8.8.8" };
            var data = VBTCValidatorHeartbeatService.HeartbeatData(fields, 1_190);
            Assert.Equal(_seats[0].Address, JObject.Parse(data).Value<string>("ValidatorAddress"));
            Assert.Equal(SeatRollCallService.StatementFor(1_190), SeatRollCall.Read(_seats[0].Address, data, 1_190));
            Assert.Equal(JsonConvert.SerializeObject(fields), VBTCValidatorHeartbeatService.HeartbeatData(fields, 1_201));
            Globals.SeatRollCallHeight = long.MaxValue;
            Assert.Equal(JsonConvert.SerializeObject(fields), VBTCValidatorHeartbeatService.HeartbeatData(fields, 1_190));
        }
    }
}
