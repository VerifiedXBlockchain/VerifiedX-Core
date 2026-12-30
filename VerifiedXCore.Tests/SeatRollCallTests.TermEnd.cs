using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The early end of a committee's term (Globals.EarlyTermEndHeight). Ten seats, the first five are the committee; four of the
    /// other five end its term. A checkpoint every ten blocks, so an order for checkpoint C ends the term at C + 32. The seats
    /// answer over HTTP, each through the validator API's host.
    /// </summary>
    public partial class SeatRollCallTests
    {
        private static string AddressOf(int seat) => $"203.0.113.{seat + 1}";

        /// <summary>
        /// <see cref="NetworkWithCommittee"/> on a chain that carries its committee's record, with every seat at an address of its own and
        /// the rule from <paramref name="ruleFrom"/>. The last checkpoint carried as it should be is 62, so 61 is final.
        /// </summary>
        private async Task NetworkThatEndsTerms(long ruleFrom = Start, int seats = 10)
        {
            await NetworkWithCommittee(seats);
            PutInOffice(Office, 0, Start, "Genesis", s => AddressOf(_seats.IndexOf(s)));
            var office = CasterMembershipStore.GetCurrent()!;
            DbContext.DB!.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain").Upsert(
                new MembershipChain.ChainRow { Id = Start, BlockHash = Hex(Start), IsRun = true, Records = new List<CasterMembershipRecord> { office } });
            (Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash) = (Start, office.RecordHash);
            MembershipChain.ResetForTests();
            (Globals.EarlyTermEndHeight, Globals.DrawByKeyHeight) = (ruleFrom, 1);
            TermEnd.Seconds = () => _seconds;
            await Apply(Globals.LastBlock.Height + 1, _seats.Select((s, i) => Life(s, ip: AddressOf(i))).ToArray());
            Assert.Equal(office.RecordHash, MembershipChain.RecordFor(Globals.LastBlock.Height + 1)?.RecordHash);
        }

        /// <summary>The network's seats over HTTP: a request goes to the validator API's host as the seat at that address.</summary>
        private sealed class SeatsOverHttp : DelegatingHandler
        {
            private readonly List<Seat> _seats;
            private readonly SemaphoreSlim _one = new(1);
            private readonly Func<int, string, HttpContent?, string?>? _instead;
            public readonly List<string> Asked = new();

            /// <param name="instead">What a seat answers instead of its node, by its place, the path and the body; null for the node's own answer. "" is no answer at all.</param>
            public SeatsOverHttp(List<Seat> seats, HttpMessageHandler host, Func<int, string, HttpContent?, string?>? instead = null) : base(host) => (_seats, _instead) = (seats, instead);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var seat = Enumerable.Range(0, _seats.Count).First(i => AddressOf(i) == request.RequestUri!.Host);
                var path = request.RequestUri!.AbsolutePath.Replace("/valapi/validator/", "");
                await _one.WaitAsync(cancel);
                var (key, address) = (VreeService.LocalKey, Globals.ValidatorAddress);
                try
                {
                    Asked.Add($"{seat} {path}");
                    if (_instead?.Invoke(seat, path, request.Content) is { } answer)
                        return answer.Length == 0 ? throw new HttpRequestException("no answer") : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) };
                    var s = _seats[seat];
                    (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (s.Address, s.Key, s.Pub), s.Address);
                    return await base.SendAsync(request, cancel);
                }
                finally
                {
                    (VreeService.LocalKey, Globals.ValidatorAddress) = (key, address);
                    _one.Release();
                }
            }
        }

        /// <summary>Runs <paramref name="act"/> with the seats reachable over HTTP; the paths asked, each with the seat's place.</summary>
        private async Task<List<string>> WithSeats(Func<HttpClient, Task> act, Func<int, string, HttpContent?, string?>? instead = null)
        {
            using var host = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            using var seats = new SeatsOverHttp(_seats, host.CreateHandler(), instead);
            // The set in force was taken before the seats had announced where they are: this node's directory knows one of them, the seats' rows the others.
            var directory = Globals.NetworkValidators;
            Globals.NetworkValidators = new(new[] { KeyValuePair.Create(_seats[6].Address, new NetworkValidator { Address = _seats[6].Address, IPAddress = AddressOf(6) }) });
            var (handler, factory) = (NodeHttp.PeerHandlerForTests, Globals.HttpClientFactory);
            NodeHttp.PeerHandlerForTests = seats;
            try
            {
                using var client = new HttpClient(seats, disposeHandler: false);
                await act(client);
                return seats.Asked;
            }
            finally { (NodeHttp.PeerHandlerForTests, Globals.HttpClientFactory, Globals.NetworkValidators) = (handler, factory, directory); }
        }

        /// <summary>No row keeps an address, so this node can ask only the one seat its directory knows (<see cref="WithSeats"/>).</summary>
        private static void OnlyTheDirectoryKnowsASeat()
        {
            foreach (var row in SeatRows.FindAll().ToList())
            {
                row.LastIPAddress = null;
                SeatRows.Update(row);
            }
        }

        private static async Task<(HttpStatusCode Code, string Body)> Announce(HttpClient client, string json, int to = 6)
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var reply = await client.PostAsync($"http://{AddressOf(to)}:{Globals.ValAPIPort}/valapi/validator/AnnounceTermEnd", content);
            return (reply.StatusCode, await reply.Content.ReadAsStringAsync());
        }

        /// <summary>An order for a checkpoint of this chain, signed by <paramref name="signers"/> with their own keys.</summary>
        private static TermEndOrder Order(long checkpoint, IEnumerable<Seat> signers, string? hash = null, long? endsAt = null)
        {
            hash ??= Hex(checkpoint);
            var text = TermEnd.Text(checkpoint, hash);
            return new TermEndOrder
            {
                Checkpoint = checkpoint, CheckpointHash = hash, EndsAt = endsAt ?? TermEnd.EndsAtFor(checkpoint),
                Signatures = signers.Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(text, s.Key, s.Pub) }).ToList(),
            };
        }

        /// <summary>The seats outside the committee: this node's is the first.</summary>
        private List<Seat> Outside => _seats.Skip(5).ToList();

        /// <summary>The tip was made this long ago, on this node's clock and by its own time; the blocks here are stamped in the future otherwise.</summary>
        private static void TipMade(long secondsAgo)
        {
            Globals.LastBlock.Timestamp = Globals.LastBlockAddedTimestamp = TimeUtil.GetTime() - secondsAgo;
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height == Globals.LastBlock.Height);
            BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
            VreeElection.ClearCachesForTests();
        }

        private static ConsensusCertificate Certificate(Block block, List<Seat> committee)
        {
            var message = ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash);
            return new ConsensusCertificate
            {
                BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                Attestations = committee.Take(3).Select(s => new CasterAttestation { CasterAddress = s.Address, Signature = SignatureService.CreateSignature(message, s.Key, s.Pub) }).ToList(),
            };
        }

        /// <summary>The next block as its producer serves it, with these transactions, certified by three of <paramref name="committee"/>.</summary>
        private Block RealBlock(List<Seat> committee, CasterMembershipRecord? record = null, long? made = null, params Transaction[] carried)
        {
            if (record == null && made == null) TipMade(12);
            var (height, prev) = (Globals.LastBlock.Height + 1, Globals.LastBlock.Hash);
            var producer = _seats[9];
            var reward = new Transaction { FromAddress = "Coinbase_BlkRwd", ToAddress = producer.Address, TransactionType = TransactionType.TX, Timestamp = 1_800_000_000L + height, Amount = BlockVersionUtility.GetBlockVersion(height) < 4 ? BlockchainData.GetBlockReward() : 0.0M };
            reward.Build();
            var block = new Block
            {
                Height = height, Version = BlockVersionUtility.GetBlockVersion(height), PrevHash = prev, Timestamp = made ?? TimeUtil.GetTime(), NumOfTx = 1 + carried.Length, Validator = producer.Address,
                ValidatorAnswer = ProofUtility.ComputeVrf(producer.Pub, height, VrfSeed.ThirdInput(height, prev) ?? prev).ProofHash, ChainRefId = BlockchainData.ChainRef, Transactions = carried.Prepend(reward).ToList(),
            };
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, producer.Key, producer.Pub);
            block.MembershipRecord = record;
            block.ConsensusCertificate = Certificate(block, committee);
            return block;
        }

        /// <summary>Whether this node takes a block as a peer passes it on, and the step that refused it.</summary>
        private static async Task<(bool Taken, string Step)> Takes(Block block)
        {
            var since = DateTime.UtcNow;
            var copy = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(block))!;
            var taken = await BlockValidatorService.ValidateBlock(copy, false);
            return (taken, string.Join(" | ", BlockDiagnostics.RollbackSnapshot().Where(r => r.TimeUtc >= since).Select(r => r.Location + " " + r.Message)));
        }

        /// <summary>
        /// The election at this tip as the electors sign it: each of <paramref name="signers"/> asked for rung 0 when the tip has stood for
        /// <paramref name="stood"/> seconds and the committee still answers. The refusals of those that do not sign.
        /// </summary>
        private (CasterMembershipRecord? Record, List<string> Refusals) ElectedAtTheTip(IEnumerable<Seat> signers, long stood = 420)
        {
            TipMade(stood);
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: false);
            var (key, address) = (VreeService.LocalKey, Globals.ValidatorAddress);
            var answers = new List<VreeSignatureAnswer>();
            try
            {
                foreach (var s in signers)
                {
                    (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (s.Address, s.Key, s.Pub), s.Address);
                    answers.Add(VreeService.AnswerSignature(Globals.LastBlock.Height, 0));
                }
            }
            finally { (VreeService.LocalKey, Globals.ValidatorAddress) = (key, address); }
            var refusals = answers.Where(a => a.Signature.Length == 0).Select(a => a.Refusal).ToList();
            var view = VreeService.CurrentView();
            if (view == null || refusals.Count > 0) return (null, refusals);
            var record = view.Build(0);
            record.Signatures = answers.Take(view.Epoch.RatifyNeeded).Select(a => new RecordSignature { SignerAddress = a.SignerAddress, Signature = a.Signature }).ToList();
            return (record, refusals);
        }

        // ── A committee that goes on ────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The committee keeps finality standing still and goes on though the validators no longer acknowledge it. The electors
        /// end its term: one that holds the proof asks the others, and four of the five sign. Its blocks count up to the end and
        /// none after it, the electors sign the election there though it still answers and certified a block above, and the block
        /// that carries the election is taken. Then the order has done its work.
        /// </summary>
        [Theory]
        [InlineData(Carrying.EveryOther)]
        [InlineData(Carrying.EveryOtherAndOneShort)]
        [InlineData(Carrying.SomeLate)]
        [InlineData(Carrying.LastVoteLate)]
        public async Task ACommitteeThatGoesOn_IsReplacedByTheElectors(Carrying how)
        {
            await NetworkThatEndsTerms();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(how), due: due);
            Assert.False((await Probe(Office)).Ack);
            Assert.Null(TermEnd.Standing());

            var asked = await WithSeats(async _ => await TermEndService.TickAsync());
            var order = TermEnd.Standing();
            Assert.NotNull(order);
            Assert.Equal((750, 782, 4), (order!.Checkpoint, order.EndsAt, order.Signatures.Count));
            Assert.Equal(Enumerable.Range(6, 4).Select(i => $"{i} GetTermEndSignature/750"), asked.Where(a => a.Contains("GetTermEndSignature")).OrderBy(a => a));
            Assert.Equal(9, asked.Count(a => a.EndsWith("AnnounceTermEnd")));                     // the four others and the committee

            // Up to the end its blocks count as before.
            await RunCommittee(781, _ => _seats, Dishonest(how), tip => Assert.Equal(tip >= 781, TermEnd.Waiting), due: due);
            Assert.Equal(781, Globals.LastBlock.Height);
            Assert.Same(order, TermEnd.Standing());

            var (taken, step) = await Takes(RealBlock(Office));
            Assert.False(taken);
            Assert.StartsWith("BlockValidatorService.ValidateBlock()-termEnd", step);
            var answer = await VreeService.AnswerProbeAsync(ProbeOf(Office, RealBlock(Office)), null);
            Assert.Equal((false, "the electors ended this committee's term"), (answer.Ack, answer.Reason));

            var (elected, refusals) = ElectedAtTheTip(Outside);
            Assert.True(elected != null, string.Join(" | ", refusals));
            Assert.Empty(refusals);
            var members = _seats.Where(s => elected!.Casters.Any(c => c.Address == s.Address)).ToList();
            Assert.Empty(members.Intersect(Office));
            var (first, why) = await Takes(RealBlock(members, elected));
            Assert.True(first, why);
            Assert.Equal(782, Globals.LastBlock.Height);
            Assert.NotNull(VreeElection.ArrivalAt(782));                                           // what a hurry is read from
            Assert.Equal(elected!.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
            Assert.Null(TermEnd.Standing());
            Assert.False(TermEnd.Waiting);
        }

        // ── Who signs, and from which height ────────────────────────────────────────────────────────────────

        /// <summary>
        /// The rule begins with the first block the committee no longer makes. One block below its height nobody signs, asks, or
        /// keeps an order, and the committee's next block is taken as before.
        /// </summary>
        [Theory]
        [InlineData(782, true)]
        [InlineData(783, false)]
        public async Task ATermIsEndedEarly_OnlyFromTheRulesHeight(long ruleFrom, bool ended)
        {
            await NetworkThatEndsTerms(ruleFrom);
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), due: due);
            Assert.NotNull(Finality.CommitteeCensorsVotes(Globals.LastBlock.Height));

            var own = TermEndService.AnswerSignature(750);
            Assert.Equal(ended, own.Signature.Length > 0);
            if (!ended) Assert.Equal("a term is not ended early at this height", own.Refusal);
            var asked = await WithSeats(async client =>
            {
                await TermEndService.TickAsync();
                var (code, body) = await Announce(client, JsonConvert.SerializeObject(Order(750, Outside.Take(4))));
                Assert.Equal(ended ? (HttpStatusCode.OK, "known") : (HttpStatusCode.Conflict, "a term is not ended early at this height"), (code, body));
            });
            Assert.Equal(ended, asked.Any(a => a.Contains("GetTermEndSignature")));
            Assert.Equal(ended, TermEnd.Standing() != null);

            await RunCommittee(781, _ => _seats, Dishonest(Carrying.EveryOther), due: due);
            Assert.Equal(ended, VreeService.StandDownReason(782) != null);
            var (taken, step) = await Takes(RealBlock(Office));
            Assert.True(taken != ended, step);
        }

        /// <summary>
        /// Who signs the end of a term and when: a seat outside the committee with the proof, from the block at which votes on the
        /// checkpoint are due to a checkpoint and a half later, on its own chain, and only while the committee is in office
        /// for longer than that anyway.
        /// </summary>
        [Fact]
        public async Task OnlyAnElectorWithTheProof_Signs_AndOnlyInTime()
        {
            await NetworkThatEndsTerms();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            string As(Seat s, long checkpoint)
            {
                var (key, address) = (VreeService.LocalKey, Globals.ValidatorAddress);
                (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (s.Address, s.Key, s.Pub), s.Address);
                try { return TermEndService.AnswerSignature(checkpoint) is var a && a.Signature.Length > 0 ? "signed" : a.Refusal; }
                finally { (VreeService.LocalKey, Globals.ValidatorAddress) = (key, address); }
            }
            await RunCommittee(Opens(70), _ => _seats, Dishonest(Carrying.EveryOther), due: due);
            Assert.Equal("no proof against the committee", As(_seats[5], 700));
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), due: due);
            Assert.Equal(762, Globals.LastBlock.Height);
            Assert.Equal("signed", As(_seats[5], 750));
            Assert.Equal("signed", As(_seats[5], 740));                                            // still in its time, at 767
            Assert.Equal("this validator is no elector", As(_seats[0], 750));
            Assert.Equal("this validator is no elector", As(NewSeat(), 750));
            Assert.Equal("no checkpoint", As(_seats[5], 755));
            Assert.Equal("not signed at tip 762", As(_seats[5], 730));
            Assert.Equal("not signed at tip 762", As(_seats[5], 760));
            Assert.Equal("not signed at tip 762", As(_seats[5], long.MaxValue / 100 * 10));
            Assert.Equal("a term is not ended early at this height", As(_seats[5], long.MaxValue / 10 * 10));
            Globals.IsChainSynced = false;
            Assert.Equal("this node does not follow the chain", As(_seats[5], 750));
            Globals.IsChainSynced = true;

            // The same signature however often it is asked for, and none once an order stands.
            var first = TermEndService.AnswerSignature(750);
            Assert.Equal(first.Signature, TermEndService.AnswerSignature(750).Signature);
            Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
            var then = TermEndService.AnswerSignature(750);
            Assert.Equal(("", true, "an order ends this term already"), (then.Signature, then.OrderStands, then.Refusal));
        }

        /// <summary>
        /// The term lapses at 1,200 and the next committee takes over at 1,212. The last order that may ends the term at 1,162, when its rotation has opened: a node that has it too
        /// late still sees three rungs of the election, and has asked for it, before the next committee begins on its own branch.
        /// </summary>
        [Fact]
        public async Task ATermWhoseNextCommitteeIsNear_IsNotEndedEarly()
        {
            await NetworkThatEndsTerms();
            var term = VreeElection.TermOf(MembershipChain.RecordFor(700), MembershipChain.BySeqAt(700))!;
            Assert.Equal((1_140, 1_200), (VreeElection.RotationOpensAt(term), term.LapseHeight));
            Assert.True(12 * (TermEnd.BlocksBeforeTheNext - ForkChoiceUtility.MAX_REORG_DEPTH) >= VreeElection.ElectSeconds + 2 * VreeElection.RungSeconds + TermEndService.PullSeconds);
            await RunCommittee(Opens(113), _ => _seats, Dishonest(Carrying.EveryOther));
            Assert.True(TermEndService.AnswerSignature(1_130).Signature.Length > 0);
            await RunCommittee(Opens(114), _ => _seats, Dishonest(Carrying.EveryOther));
            Assert.Equal("the next committee takes over soon", TermEndService.AnswerSignature(1_140).Refusal);
            Assert.Equal("the next committee takes over soon after its end", TermEndService.Take(Order(1_140, Outside.Take(4))));
            Assert.Null(TermEndService.Take(Order(1_130, Outside.Take(4))));
        }

        /// <summary>
        /// An elector asks the others: some do not answer, some refuse, one signs with another's name and one sends junk. Short of four
        /// signatures there is no order; with four there is. A seat that holds an order says so, and it is asked for the order.
        /// </summary>
        [Fact]
        public async Task TheElectorThatAsks_KeepsOnlySignaturesThatHold_AndTakesAnOrderAnotherHas()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther));
            var foreign = JsonConvert.SerializeObject(new TermEndSignatureAnswer { SignerAddress = _seats[7].Address, Signature = Order(750, new[] { _seats[8] }).Signatures[0].Signature });
            string? Answers(int seat, string path, HttpContent? _) => !path.StartsWith("GetTermEndSignature") ? null : seat switch { 7 => foreign, 8 => "{\"SignerAddress\":[", 9 => "", _ => null };
            await WithSeats(async _ => await TermEndService.TickAsync(), Answers);
            Assert.Null(TermEnd.Standing());

            // Asked again only a while later.
            Assert.DoesNotContain(await WithSeats(async _ => await TermEndService.TickAsync()), a => a.Contains("GetTermEndSignature"));
            Assert.Null(TermEnd.Standing());
            _seconds += 15;
            var order = JsonConvert.SerializeObject(Order(750, Outside.Skip(1)));
            var asked = await WithSeats(async _ => await TermEndService.TickAsync(), (seat, path, _) =>
                path.StartsWith("GetTermEndSignature") ? JsonConvert.SerializeObject(new TermEndSignatureAnswer { SignerAddress = _seats[seat].Address, OrderStands = seat == 8, Refusal = "an order ends this term already" })
                : path.StartsWith("GetTermEnd/") ? (seat == 8 ? order : "0") : null);
            Assert.Contains("8 GetTermEnd/610", asked);
            Assert.Equal(782, TermEnd.Standing()?.EndsAt);
        }

        /// <summary>The electors ask in turn: five at once, the next five half a minute later.</summary>
        [Fact]
        public async Task TheElectorsAskInTurn()
        {
            await NetworkThatEndsTerms(seats: 17);                                                 // twelve electors, eight sign
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther));
            var ranked = VreeElection.Ranked(Hex(750), Outside.Select(s => s.Address).ToHashSet());
            var last = _seats.First(s => s.Address == ranked[11]);
            (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (last.Address, last.Key, last.Pub), last.Address);
            for (var waited = 0; waited < 60; waited += 20, _seconds += 20)
                Assert.DoesNotContain(await WithSeats(async _ => await TermEndService.TickAsync()), a => a.Contains("GetTermEndSignature"));
            Assert.Null(TermEnd.Standing());
            Assert.Equal("7 signatures, not 8", TermEndService.Take(Order(750, Outside.Take(7))));
            await WithSeats(async _ => await TermEndService.TickAsync());
            Assert.Equal(8, TermEnd.Standing()?.Signatures.Count);
        }

        // ── Orders that do not hold ─────────────────────────────────────────────────────────────────────────

        /// <summary>An order that is not two thirds of the electors' for this chain, sent to a node: it keeps none, and its chain goes on.</summary>
        [Theory]
        [InlineData("three", "too few signatures")]
        [InlineData("too few", "too few signatures")]
        [InlineData("five", "5 signatures, not 4")]
        [InlineData("none", "too few signatures")]
        [InlineData("twice", "a signer is no seat, or named twice")]
        [InlineData("committee", "a signer is no elector")]
        [InlineData("stranger", "a signer is no seat, or named twice")]
        [InlineData("eleven", "more signatures than seats")]
        [InlineData("first signature", "a signature does not verify")]
        [InlineData("last signature", "a signature does not verify")]
        [InlineData("another end", "it ends no term at a checkpoint")]
        [InlineData("no checkpoint", "it ends no term at a checkpoint")]
        [InlineData("another chain", "its checkpoint is another chain's")]
        [InlineData("above", "its checkpoint is above this node's tip")]
        [InlineData("far above", "its checkpoint is above this node's tip")]
        [InlineData("past every height", "a term is not ended early at this height")]
        [InlineData("below final", "a block at or above its end is final")]
        [InlineData("negative", "it ends no term at a checkpoint")]
        public async Task AnOrderThatDoesNotHold_IsNotKept(string what, string refusal)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75) + 2, _ => _seats, Honest);                                // the committee is honest: these are all there is
            Assert.Equal(740, Finality.FinalThrough());
            var good = Outside.Take(4).ToList();
            var order = what switch
            {
                "eleven" => Order(750, _seats.Append(NewSeat())),
                "three" => Order(750, good.Take(3)), "too few" => Order(750, good.Take(1)), "five" => Order(750, Outside), "none" => Order(750, Array.Empty<Seat>()),
                "twice" => Order(750, good.Take(3).Append(good[0])), "committee" => Order(750, good.Take(3).Append(_seats[0])), "stranger" => Order(750, new[] { NewSeat() }.Concat(good.Take(3))),
                "another end" => Order(750, good, endsAt: 781), "no checkpoint" => Order(755, good), "another chain" => Order(750, good, hash: Hex(9_750)),
                "above" => Order(770, good), "far above" => Order(long.MaxValue / 100 * 10, good), "past every height" => Order(long.MaxValue / 10 * 10, good), "below final" => Order(700, good), "negative" => Order(-10, good),
                _ => Order(750, good),
            };
            if (what is "first signature" or "last signature") order.Signatures[what == "first signature" ? 0 : 3].Signature = Order(740, new[] { _seats[8] }).Signatures[0].Signature;
            await WithSeats(async client =>
            {
                var (code, body) = await Announce(client, JsonConvert.SerializeObject(order));
                Assert.Equal((HttpStatusCode.Conflict, refusal), (code, body));
                foreach (var junk in new[] { "null", "{}", "[]", "{\"Checkpoint\":750,\"CheckpointHash\":\"" + Hex(750) + "\",\"EndsAt\":782,\"Signatures\":null}", "{\"Checkpoint\":750,\"CheckpointHash\":\"" + Hex(750) + "\",\"EndsAt\":782,\"Signatures\":[null,null,null,null]}" })
                    Assert.NotEqual(HttpStatusCode.OK, (await Announce(client, junk)).Code);
            });
            Assert.Empty(TermEnd.Kept());
            var (taken, step) = await Takes(RealBlock(Office));
            Assert.True(taken, step);
        }

        /// <summary>
        /// The order reaches a node whose chain made a block at or above its end final: the committee gave way in time. The node keeps no such order and
        /// stays where it is. One that stood already stands no more.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AFinalBlockAtTheEndOrAbove_OutranksTheOrder(bool heldBefore)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther));
            var order = Order(750, Outside.Take(4));
            if (heldBefore) Assert.Null(TermEndService.Take(order));
            await RunCommittee(Opens(80), _ => _seats, Honest);                                    // applied as a node without the order does
            Assert.Equal(780, Finality.FinalThrough());
            Assert.Equal(heldBefore, TermEnd.Standing() != null);
            await RunCommittee(Opens(81) + 2, _ => _seats, Honest);
            Assert.Equal(800, Finality.FinalThrough());
            Assert.Null(TermEnd.Standing());
            Assert.Equal(heldBefore ? "known" : "a block at or above its end is final", TermEndService.Take(order));
            var tip = Globals.LastBlock.Height;
            await TermEndService.AtTheEndAsync();
            Assert.Equal(tip, Globals.LastBlock.Height);
        }

        // ── A node past the end, and one that waits there ───────────────────────────────────────────────────

        /// <summary>The snapshots a node takes as it takes a block (BlockValidatorService.ValidateBlock): while it catches up, a few anchors only.</summary>
        private static void Snapshots(long tip)
        {
            if (tip % StateSnapshotService.SnapshotCadence != 0) return;
            StateTreiStatusService.SetSynced(tip);
            var anchor = StateSnapshotService.AnchorDue(tip);
            (anchor != 0 ? StateSnapshotService.UpdateAnchorCycleAsync(tip, Globals.LastBlock.Hash, anchor)
                : Globals.IsChainSynced ? StateSnapshotService.UpdateCycleAsync(tip, Globals.LastBlock.Hash) : Task.CompletedTask).GetAwaiter().GetResult();
        }

        /// <summary>
        /// A node the order did not reach follows the committee past the end of its term. While finality stands still it asks a few
        /// seats now and then; the order that comes takes it back to the end, however far on it is, and it takes the block
        /// that carries the election there. The snapshot it goes back by is the one it had when finality stopped: the
        /// others are of blocks after the end. The seats have the order and vote for nothing past the end.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(130)]
        public async Task ANodePastTheEnd_GoesBackToIt_WhenTheOrderComes(long past)
        {
            await NetworkThatEndsTerms();
            (Globals.ValidatorAddress, VreeService.LocalKey) = ("", () => ("", null, ""));          // a wallet: no part of the seats' own exchange
            await RunCommittee(781 + past, UpTo(782), Dishonest(Carrying.EveryOther), Snapshots);
            Assert.Equal(640, StateSnapshotService.GetSlots().Where(x => x.Status == SnapshotSlotStatus.Valid).Min(x => x.Height));
            OnlyTheDirectoryKnowsASeat();
            var order = JsonConvert.SerializeObject(Order(750, Outside.Take(4)));
            var replies = new Queue<string>(new[] { "", "{\"Checkpoint\":", new string('x', TermEndService.MaxOrderBytes + 1), "0", JsonConvert.SerializeObject(Order(750, Outside.Take(3))), order });
            while (replies.Count > 0)
            {
                Assert.False(TermEnd.Waiting);
                var asked = await WithSeats(async _ => await TermEndService.TickAsync(), (_, _, _) => replies.Dequeue());
                Assert.Equal(new[] { "6 GetTermEnd/610" }, asked);
                Assert.Empty(await WithSeats(async _ => await TermEndService.TickAsync()).ContinueWith(a => a.Result.Where(x => !x.StartsWith("6 GetBlock"))));
                if (replies.Count > 0) Assert.Equal(781 + past, Globals.LastBlock.Height);
                _seconds += TermEndService.PullSeconds;
            }
            Assert.Equal((781, Hex(781)), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.Equal(781, StateData.StateAppliedThrough);
            Assert.True(TermEnd.Waiting);
            Assert.False((await Takes(RealBlock(Office))).Taken);

            var (elected, refusals) = ElectedAtTheTip(Outside);
            Assert.True(elected != null, string.Join(" | ", refusals));
            var first = RealBlock(_seats.Where(s => elected!.Casters.Any(c => c.Address == s.Address)).ToList(), elected);
            _seconds += TermEndService.PullSeconds;
            await WithSeats(async _ => await TermEndService.TickAsync(), Elected(first));
            Assert.Equal(first.Hash, Globals.LastBlock.Hash);
            Assert.Null(TermEnd.Standing());
        }

        /// <summary>A seat on the branch that was elected: where its chain carried the election, and the block there.</summary>
        private static Func<int, string, HttpContent?, string?> Elected(Block first, string? served = null) => (_, path, _) =>
            path.StartsWith("GetElectionAbove/") ? first.Height.ToString() : path == $"GetBlock/{first.Height}" ? served ?? JsonConvert.SerializeObject(first) : "0";

        /// <summary>
        /// A node waits half an hour for the election and gives the order up: it follows the chain again, also after a restart. When the
        /// electors do elect a committee, it takes that branch from a seat that has it, though its own chain went on. Also when the
        /// ended committee went on with the very block that carries the election, and left the election off.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANodeThatWaitedInVain_GoesOn_AndTakesTheElectedBranchLater(bool sameBlockWithoutTheElection)
        {
            await NetworkThatEndsTerms();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), Snapshots, due: due);
            Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
            await RunCommittee(781, _ => _seats, Dishonest(Carrying.EveryOther), Snapshots, due: due);
            var (elected, _) = ElectedAtTheTip(Outside);
            var made = TimeUtil.GetTime();
            var first = RealBlock(_seats.Where(s => elected!.Casters.Any(c => c.Address == s.Address)).ToList(), elected, made);
            var went = RealBlock(Office, made: sameBlockWithoutTheElection ? made : made - 1);
            Assert.Equal(sameBlockWithoutTheElection, went.Hash == first.Hash);

            await TermEndService.AtTheEndAsync();
            _seconds += TermEnd.WaitsSeconds - 1;
            await TermEndService.AtTheEndAsync();
            Assert.True(TermEnd.Waiting);
            TermEndService.ResetForTests();                                                        // a restart at the end: the order is on disk, the wait begins again
            TermEnd.Seconds = () => _seconds;
            Assert.True(TermEnd.Waiting);
            Assert.False((await Takes(went)).Taken);
            _seconds += TermEnd.WaitsSeconds - 1;
            Assert.False((await Takes(went)).Taken);
            _seconds++;
            var (taken, step) = await Takes(went);                                                 // the loops stand still while a node that starts catches up: the wait ends all the same
            Assert.True(taken, step);
            TermEndService.ResetForTests();
            TermEnd.Seconds = () => _seconds;
            Assert.False(TermEnd.Waiting);
            Assert.Null(TermEndService.Serve(0));                                                  // nor does it give it to others
            for (var h = 783; h <= 790; h++) { await Apply(h); Snapshots(h); }

            // Seats that serve the ended committee's block, another block with the election, or none, change nothing.
            var twisted = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(first))!;
            twisted.MembershipRecord!.Signatures = twisted.MembershipRecord.Signatures.Take(3).ToList();
            var uncertified = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(first))!;
            uncertified.ConsensusCertificate = went.ConsensusCertificate;
            foreach (var served in new[] { "0", "", "{", JsonConvert.SerializeObject(went), JsonConvert.SerializeObject(twisted), JsonConvert.SerializeObject(uncertified) })
            {
                _seconds += TermEndService.PullSeconds;
                await WithSeats(async _ => await TermEndService.PullAsync(), Elected(first, served));
                Assert.Equal(790, Globals.LastBlock.Height);
            }
            _seconds += TermEndService.PullSeconds;
            foreach (var height in new[] { "0", "", "x", "750", "783", "9223372036854775807", new string('7', 100) })
            {
                Assert.DoesNotContain(await WithSeats(async _ => await TermEndService.PullAsync(), (_, path, _) => path.StartsWith("GetElectionAbove/") ? height : path.StartsWith("GetBlock/") ? JsonConvert.SerializeObject(first) : "0"), a => a.Contains("GetBlock/"));
                _seconds += TermEndService.PullSeconds;
            }
            await WithSeats(async _ => await TermEndService.PullAsync(), Elected(first));
            Assert.Equal((782, first.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.Equal(elected!.RecordHash, MembershipChain.RecordFor(783)?.RecordHash);
            Assert.Empty(TermEnd.Unanswered());
        }

        /// <summary>
        /// At the end of the term this node's peers are ahead on the ended committee's branch. It does not take itself for stalled, heals
        /// nothing, and of two certified blocks takes the one that carries the election. Without the order it does as before.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANodeThatWaits_IsNotBehindItsPeers(bool ordered)
        {
            await NetworkThatEndsTerms();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), Snapshots, due: due);
            if (ordered) Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
            await RunCommittee(781, _ => _seats, Dishonest(Carrying.EveryOther), Snapshots, due: due);
            Assert.Equal(ordered, TermEnd.Waiting);

            static System.Reflection.FieldInfo Field(string name) => typeof(ForkDetectionService).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var peer = new NodeInfo { NodeIP = "203.0.113.200", NodeHeight = 900 };
            Assert.True(Globals.Nodes.TryAdd(peer.NodeIP, peer));
            try
            {
                await ForkDetectionService.CheckAsync("test");
                Field("_observedTipSinceUtc").SetValue(null, DateTime.UtcNow.AddMinutes(-20));
                await ForkDetectionService.CheckAsync("test");
                Assert.Equal(!ordered, ForkDetectionService.IsStalled);
            }
            finally
            {
                Globals.Nodes.TryRemove(peer.NodeIP, out _);
                Field("_observedTipSinceUtc").SetValue(null, DateTime.UtcNow);
                typeof(ForkDetectionService).GetMethod("MarkHealthy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, new object[] { 0L });
            }

            var theirs = RealBlock(Office);
            var (elected, _) = ElectedAtTheTip(Outside);
            if (ordered)
            {
                var first = RealBlock(_seats.Where(s => elected!.Casters.Any(c => c.Address == s.Address)).ToList(), elected);
                // Of two certified blocks the lower hash wins otherwise.
                theirs = Enumerable.Range(0, 200).Select(i => RealBlock(Office, made: TimeUtil.GetTime() - i)).First(b => string.CompareOrdinal(b.Hash, first.Hash) < 0);
                foreach (var both in new[] { new[] { theirs, first }, new[] { first, theirs } })
                    Assert.Equal(first.Hash, BlockDownloadService.SelectCanonicalBlock(both.Select(b => (b, "203.0.113.200")).ToList())!.Hash);
            }
            Assert.Equal(theirs.Hash, BlockDownloadService.SelectCanonicalBlock(new List<(Block, string)> { (theirs, "a"), (theirs, "b") })!.Hash);

            await ForkRecoveryUtility.RecoverAsync(781, "DesyncReconcile", 1);
            Assert.Equal(ordered ? 781 : 780, Globals.LastBlock.Height);
        }

        /// <summary>
        /// Two orders, for checkpoints one after the other: the earlier end counts, whichever came first, and a node asks no more than that one
        /// of another. A node keeps the newest sixteen.
        /// </summary>
        [Fact]
        public async Task OfTwoOrders_TheEarlierEndCounts()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(76), _ => _seats, Dishonest(Carrying.EveryOther));
            Assert.Null(TermEndService.Take(Order(760, Outside.Take(4))));
            Assert.Equal(792, TermEnd.Standing()?.EndsAt);
            Assert.Null(TermEndService.Take(Order(750, Outside.Skip(1))));
            Assert.Equal(782, TermEnd.Standing()?.EndsAt);
            Assert.Equal("known", TermEndService.Take(Order(750, Outside.Take(4))));                 // by others: it says the same
            Assert.Equal((782, 792), (TermEndService.Serve(610)!.EndsAt, TermEndService.Serve(785)!.EndsAt));
            Assert.Null(TermEndService.Serve(792));
            await RunCommittee(Opens(92), _ => _seats, Dishonest(Carrying.EveryOther));
            for (var c = 770; c <= 920; c += 10) Assert.Null(TermEndService.Take(Order(c, Outside.Take(4))));
            Assert.Equal(Enumerable.Range(77, 16).Select(e => e * 10L).Reverse(), TermEnd.Kept().Select(k => k.Checkpoint));
            TermEnd.ResetForTests();
            Assert.Equal(16, TermEnd.Kept().Count);
        }

        // ── Blocks that come too fast ───────────────────────────────────────────────────────────────────────

        /// <summary>
        /// For every second checkpoint the committee makes the blocks in which votes are heard, or those in which they are passed on and
        /// carried, a second apart: the votes come after, no vote was held back in time, and the validators acknowledge
        /// it. The electors end its term on that. At the fastest pace casters keep, voters that are late are no such proof.
        /// </summary>
        [Theory]
        [InlineData(0, 1, true)]
        [InlineData(5, 1, true)]
        [InlineData(0, 6, true)]
        [InlineData(0, 10, false)]
        [InlineData(5, 10, false)]
        public async Task ACommitteeThatLeavesNoTimeForVotes_IsReplaced(long from, long seconds, bool replaced)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, (target, votes, tip) => target % 2 == 0 ? votes.Select(v => (v, tip + 2)) : votes.Take(0).Select(v => (v, 0L)), StillAcknowledged,
                delay: _ => FinalityVoteService.TargetEpochAt(Globals.LastBlock.Height) % 2 == 0 ? 0 : 5,
                seconds: h => FinalityVoteService.TargetEpochAt(h - 1) is var t && t % 2 == 1 && h > Opens(t) + from && h <= Opens(t) + from + 5 ? seconds : 10);
            Assert.True(Finality.LastFinal()!.Epoch <= 62);
            var answer = await Probe(Office);
            Assert.True(answer.Ack, answer.Reason);
            var proof = Finality.CommitteeStopsFinality(Globals.LastBlock.Height);
            if (!replaced)
            {
                Assert.Null(proof);
                Assert.Equal("no proof against the committee", TermEndService.AnswerSignature(750).Refusal);
                return;
            }
            Assert.StartsWith("nothing became final since epoch 61, and the blocks for the votes on epochs 73, 71, 69", proof);
            await WithSeats(async _ => await TermEndService.TickAsync());
            Assert.Equal(782, TermEnd.Standing()?.EndsAt);
            await RunCommittee(781, _ => _seats.Take(0), Honest);
            var (elected, refusals) = ElectedAtTheTip(Outside);
            Assert.True(elected != null, string.Join(" | ", refusals));                              // by the order alone: it is reachable and acknowledged
            Assert.True((await Takes(RealBlock(MembersOf(elected!), elected))).Taken);
            Assert.Null(Finality.CommitteeStopsFinality(Globals.LastBlock.Height));                 // the committee now in office made none of those blocks
        }
    }
}
