using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a probe of the tip and a request for an election's signature cost the validator that is asked, through the routes that
    /// answer them: the rows read from the database, counted there. Whether the committee keeps votes back is judged once for a
    /// tip, and again when something the answer stands on changes.
    /// </summary>
    public partial class SeatRollCallTests
    {
        private readonly ITestOutputHelper _output;

        public enum Heard { NoVotes, TooFewVotes, EveryVote }

        private static ValidatorController Api() => new() { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        private static T Answered<T>(ActionResult<string> answer) => JsonConvert.DeserializeObject<T>((string)Assert.IsType<OkObjectResult>(answer.Result).Value!)!;

        private static readonly Plan CarryNone = (_, votes, _) => votes.Take(0).Select(v => (v, 0L));

        /// <summary>
        /// The network at the opening of voting for checkpoint 75, with no checkpoint justified since 62 and what was heard held by this
        /// node. It was probed at every block but the last.
        /// </summary>
        private async Task StalledSince62(Heard heard, int seats = 10)
        {
            await NetworkWithCommittee(seats);
            var voting = heard switch { Heard.NoVotes => 0, Heard.TooFewVotes => seats / 2, _ => seats };
            await RunCommittee(Opens(75), _ => _seats.Take(voting), CarryNone, tip => { if (tip < Opens(75)) Finality.CommitteeCensorsVotes(tip); });
            Assert.Equal(62, Finality.LastJustified()!.Epoch);
        }

        private sealed record Cost(List<BridgeStoreReads.Read> Rows, List<BridgeStoreReads.Read> Blocks);

        /// <summary>What a step reads of the seats, bonds, votes and checkpoints, and of the blocks.</summary>
        private Func<string, Func<Task>, Task<Cost>> Counting()
        {
            var (rows, blocks) = (BridgeStoreReads.OpenAttestation(), BridgeStoreReads.OpenBlocks());
            return async (what, step) =>
            {
                List<BridgeStoreReads.Read> ofBlocks = null!;
                var ofRows = await rows.DuringAsync(async () => ofBlocks = await blocks.DuringAsync(step));
                _output.WriteLine($"{what}: {ofRows.Count} queries, {ofRows.Sum(r => r.Records)} rows; {ofBlocks.Count} blocks, {ofBlocks.Count(b => b.Fields == "$")} of them whole");
                return new Cost(ofRows, ofBlocks);
            };
        }

        /// <summary>
        /// The tip is probed again and again, by any member's name and with an older tip: only the first probe of a tip reads what
        /// the seats and their votes are, and of a checkpoint's block it reads the hash alone.
        /// </summary>
        [Theory]
        [InlineData(Heard.NoVotes, 10)]
        [InlineData(Heard.NoVotes, 40)]
        [InlineData(Heard.TooFewVotes, 10)]
        [InlineData(Heard.TooFewVotes, 40)]
        [InlineData(Heard.EveryVote, 10)]
        [InlineData(Heard.EveryVote, 40)]
        public async Task ATipProbedAgain_ReadsNoSeatAgain(Heard heard, int seats)
        {
            await StalledSince62(heard, seats);
            var count = Counting();
            Task<Cost> Probed(string what, VreeProbe probe) => count($"{seats} seats, {heard}, {what}", async () =>
            {
                var answer = Answered<VreeProbeAnswer>(await Api().ProbeTip(probe));
                Assert.Equal(heard != Heard.EveryVote, answer.Ack);
                if (heard == Heard.EveryVote) Assert.StartsWith("finality: no checkpoint justified since epoch 62", answer.Reason);
            });

            var tip = Globals.LastBlock;
            var first = await Probed("first probe", ProbeOf(Office, tip));
            var again = await Probed("the same again", ProbeOf(Office, tip));
            var other = ProbeOf(Office, tip);
            other.Prober = Office[3].Address;
            var byAnother = await Probed("by another member", other);
            var older = await Probed("of the block before", ProbeOf(Office, BlockchainData.GetBlockByHeight(tip.Height - 1)!));
            await Apply(tip.Height + 1);
            var next = await Probed("at the next block", ProbeOf(Office, Globals.LastBlock));
            var nextAgain = await Probed("that again", ProbeOf(Office, Globals.LastBlock));

            Assert.NotEmpty(first.Rows);
            Assert.NotEmpty(next.Rows);
            Assert.DoesNotContain(new[] { first, older, next }.SelectMany(cost => cost.Blocks), b => b.Fields == "$");
            Assert.All(new[] { again, byAnother, older, nextAgain }, cost => Assert.Empty(cost.Rows));
            Assert.Empty(again.Blocks);
            // With no vote held, not one seat's row is read at all.
            if (heard == Heard.NoVotes) Assert.DoesNotContain(first.Rows.Concat(next.Rows), r => r.Collection is ValidatorSeats.Collection or ValidatorBond.Collection);
        }

        /// <summary>A signature for the election at a stalled tip, asked for again and again: the rows read do not grow with the seats, and none of the votes is read.</summary>
        [Theory]
        [InlineData(Heard.NoVotes, 10)]
        [InlineData(Heard.NoVotes, 40)]
        [InlineData(Heard.EveryVote, 10)]
        [InlineData(Heard.EveryVote, 40)]
        public async Task AnElectionsSignatureAskedForAgain_ReadsNoSeatAgain(Heard heard, int seats)
        {
            await StalledSince62(heard, seats);
            var count = Counting();
            var tip = Globals.LastBlock.Height;
            Elect();
            Task<Cost> Asked(string what) => count($"{seats} seats, {heard}, {what}", () =>
            {
                var answer = Answered<VreeSignatureAnswer>(Api().GetElectionSignature(tip, 0));
                Assert.Equal(heard == Heard.EveryVote, answer.Signature.Length > 0);
                return Task.CompletedTask;
            });
            foreach (var again in new[] { await Asked("asked again"), await Asked("and again") })
            {
                Assert.True(again.Rows.Sum(r => r.Records) <= Office.Count, string.Join("; ", again.Rows));
                Assert.DoesNotContain(again.Rows, r => r.Collection is ValidatorSeats.Collection or Finality.VotesCollection or Finality.CheckpointsCollection);
            }
        }

        /// <summary>
        /// The stalled tip's election, the electorate as of the last hundredth block and a caster's reach set are each computed from every
        /// seat's bond. Asked for in turn, each is computed once.
        /// </summary>
        [Theory]
        [InlineData(10)]
        [InlineData(40)]
        public async Task AnElectionAndTheElectorateAskedForInTurn_ReadNoSeatAgain(int seats)
        {
            var prior = Globals.SlashBurnHeight;
            Globals.SlashBurnHeight = 1;
            try
            {
                await StalledSince62(Heard.EveryVote, seats);
                var count = Counting();
                var tip = Globals.LastBlock;
                var office = Office.Select(s => s.Address).ToHashSet(StringComparer.Ordinal);
                Elect();
                VreeElection.ClearCachesForTests();
                async Task<List<Cost>> InTurn(string when) => new()
                {
                    await count($"{seats} seats, {when}, signature", () => { Assert.NotEmpty(Answered<VreeSignatureAnswer>(Api().GetElectionSignature(tip.Height, 0)).Signature); return Task.CompletedTask; }),
                    await count($"{seats} seats, {when}, electorate", () => { Assert.Equal(seats - Office.Count, (int)JObject.Parse(Answered<object>(Api().GetElectorate()).ToString()!)["Electors"]!); return Task.CompletedTask; }),
                    await count($"{seats} seats, {when}, reach set", () => { Assert.Equal(seats - Office.Count, VreeElection.ReachSetFor(tip.Height, tip.Hash, office)!.Electors.Count); return Task.CompletedTask; }),
                };
                static int Bonds(Cost cost) => cost.Rows.Where(r => r.Collection == ValidatorBond.Collection).Sum(r => r.Records);
                Assert.All(await InTurn("first"), cost => Assert.True(Bonds(cost) >= seats - Office.Count));
                foreach (var cost in (await InTurn("again")).Concat(await InTurn("and again")))
                    Assert.True(Bonds(cost) <= 2 * Office.Count, string.Join("; ", cost.Rows)); // the signature looks at the committee it signs
            }
            finally { Globals.SlashBurnHeight = prior; }
        }

        /// <summary>
        /// The electorate is asked for when a block is the tip and its state is not applied yet, and again after it. The block slashes a
        /// seat: that seat is no elector in the second answer.
        /// </summary>
        [Fact]
        public async Task AnElectorateReadBeforeTheTipsState_IsNotTheOneAfterIt()
        {
            var prior = Globals.SlashBurnHeight;
            Globals.SlashBurnHeight = 1;
            try
            {
                await NetworkWithCommittee();
                await Through(699);
                var slashed = _seats[^1].Address;
                string[] Electors() => JObject.Parse(Answered<object>(Api().GetElectorate()).ToString()!)["Addresses"]!.Select(a => (string)a!).ToArray();
                var block = new Block { Height = 700, Hash = Hex(700), PrevHash = Hex(699), StateRoot = "root700", Timestamp = 1_800_000_700L, Transactions = new List<Transaction>() };
                BlockchainData.GetBlocks().Insert(block);
                Globals.LastBlock = block;
                Assert.Contains(slashed, Electors());
                StateData.ApplyStepForTests = _ =>
                {
                    var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                    var bond = ValidatorBond.Row(slashed)!;
                    bond.SlashedAtHeight = 700;
                    Assert.True(bonds.Update(bond));
                };
                Assert.True(await BlockValidatorService.ApplyStateAsync(block));
                Assert.DoesNotContain(slashed, Electors());
            }
            finally { (Globals.SlashBurnHeight, StateData.ApplyStepForTests) = (prior, null); }
        }

        /// <summary>Many ask at once as a block comes in: one of them judges, and the others are given its answer.</summary>
        [Fact]
        public async Task ManyThatAskAtOnce_AreJudgedForOnce()
        {
            await StalledSince62(Heard.EveryVote);
            var count = Counting();
            await Apply(Globals.LastBlock.Height + 1);
            var one = await count("one", () => Task.FromResult(Finality.CommitteeCensorsVotes(Globals.LastBlock.Height)));
            await Apply(Globals.LastBlock.Height + 1);
            var tip = Globals.LastBlock.Height;
            using var start = new System.Threading.Barrier(8);
            var many = await count("eight", () => Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                Assert.StartsWith("no checkpoint justified", Finality.CommitteeCensorsVotes(tip));
            }, TaskCreationOptions.LongRunning))));
            Assert.Equal(one.Rows.Count, many.Rows.Count);
            Assert.Equal(one.Blocks.Count, many.Blocks.Count);
        }

        /// <summary>
        /// A block is the tip before its state is applied. A probe that comes in between is answered from the state before the block, and
        /// one after it from the block's own: here the block carries the votes that were missing.
        /// </summary>
        [Fact]
        public async Task AProbeBeforeTheTipsStateIsApplied_DoesNotAnswerForAfterIt()
        {
            await NetworkWithCommittee();
            Globals.SeatRollCallHeight = long.MaxValue;
            await RunCommittee(Opens(75), _ => _seats, CarryNone, tip => { if (tip < Opens(75)) Finality.CommitteeCensorsVotes(tip); });
            var h = Globals.LastBlock.Height + 1;
            var carries = VotesTx(FinalityVotePool.ForTarget(74), h);
            var block = new Block { Height = h, Hash = Hex(h), PrevHash = Hex(h - 1), StateRoot = "root" + h, Timestamp = 1_800_000_000L + h, Transactions = new List<Transaction> { carries } };
            BlockchainData.GetBlocks().Insert(block);
            Globals.LastBlock = block;
            Assert.StartsWith("finality: no checkpoint justified since epoch 62", (await Probe(Office)).Reason);
            Assert.True(await BlockValidatorService.ApplyStateAsync(block));
            Assert.Equal(74, Finality.LastJustified()!.Epoch);
            var answer = await Probe(Office);
            Assert.True(answer.Ack, answer.Reason);
        }

        /// <summary>
        /// The tip stands still, and this node hears a second vote of four of the ten voters for every checkpoint whose votes it holds: the
        /// proof is taken back, also below the roll call's height, where no vote is kept past the pool's epochs.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SecondVotesHeardLater_TakeTheProofBackAtTheSameTip(bool rollCall)
        {
            await NetworkWithCommittee();
            if (!rollCall) Globals.SeatRollCallHeight = long.MaxValue;
            await RunCommittee(Opens(75), _ => _seats, CarryNone, tip => { if (tip < Opens(75)) Finality.CommitteeCensorsVotes(tip); });
            var tip = Globals.LastBlock.Height;
            Assert.False((await Probe(Office)).Ack);
            foreach (var s in _seats.Skip(6))
                for (var target = 63L; target <= 75; target++)
                    if (FinalityVotePool.Held(s.Address, target) is { Count: 1 } held && NoBlockTakes(held[0], s, 'd') is var second && target >= FinalityVote.EpochOf(tip) - Globals.FinalityVoteKeepEpochs)
                        Assert.Null(FinalityVotePool.Receive(second.Vote.Text, second.Signature));
            Assert.StartsWith(rollCall ? "nothing became final" : "none", Finality.CommitteeCensorsVotes(tip) ?? "none");
            Assert.Equal(!rollCall, (await Probe(Office)).Ack);
        }

        /// <summary>
        /// The record of a committee in office since the tip reaches this node only now: it is not blamed at the same tip for what the
        /// last one left out, whether that let no checkpoint be justified or every other one.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANewCommitteesRecordHeardLater_IsReadAtTheSameTip(bool everyOtherJustified)
        {
            if (everyOtherJustified) await EveryOtherJustified();
            else await StalledSince62(Heard.EveryVote);
            var tip = Globals.LastBlock.Height;
            Assert.StartsWith(everyOtherJustified ? "finality: nothing became final" : "finality: no checkpoint justified", (await Probe(Office)).Reason);
            var next = _seats.Skip(5).ToList();
            var me = _seats[0];
            (Globals.ValidatorAddress, VreeService.LocalKey) = (me.Address, () => (me.Address, me.Key, me.Pub));
            PutInOffice(next, 1, tip, VreeElection.EmergencyElectionChangeType);
            NotBlamed(tip);
            var answer = await Probe(next);
            Assert.True(answer.Ack, answer.Reason);
        }

        /// <summary>The network at a tip where the committee is proven to let every other checkpoint be justified and none become final.</summary>
        private async Task EveryOtherJustified()
        {
            await NetworkWithCommittee();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther));
            Assert.Equal(61, Finality.LastFinal()!.Epoch);
        }

        /// <summary>That proof too is read once for a tip, however often the tip is probed.</summary>
        [Fact]
        public async Task ACommitteeThatLetsNoneBecomeFinal_IsReadOnceForATip()
        {
            await EveryOtherJustified();
            var count = Counting();
            Task<Cost> Probed(string what) => count(what, async () =>
                Assert.StartsWith("finality: nothing became final", Answered<VreeProbeAnswer>(await Api().ProbeTip(ProbeOf(Office, Globals.LastBlock))).Reason));
            await Apply(Globals.LastBlock.Height + 1);
            Assert.NotEmpty((await Probed("first probe")).Rows);
            var again = await Probed("the same again");
            Assert.Empty(again.Rows);
            Assert.Empty(again.Blocks);
        }

        /// <summary>
        /// The committee is asked about when a block is the tip and its state is not applied yet, and again after it. The block slashes four
        /// of the ten voters: the votes they cast can be carried no more, and what is left justifies nothing.
        /// </summary>
        [Fact]
        public async Task VotersTheTipSlashes_AreNoProofOnceItsStateIsApplied()
        {
            await EveryOtherJustified();
            var h = Globals.LastBlock.Height + 1;
            var block = new Block { Height = h, Hash = Hex(h), PrevHash = Hex(h - 1), StateRoot = "root" + h, Timestamp = 1_800_000_000L + h, Transactions = new List<Transaction>() };
            BlockchainData.GetBlocks().Insert(block);
            Globals.LastBlock = block;
            Assert.StartsWith("finality: nothing became final", (await Probe(Office)).Reason);
            StateData.ApplyStepForTests = _ =>
            {
                var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                foreach (var seat in _seats.Skip(6))
                {
                    var bond = ValidatorBond.Row(seat.Address)!;
                    bond.SlashedAtHeight = h;
                    Assert.True(bonds.Update(bond));
                }
            };
            try { Assert.True(await BlockValidatorService.ApplyStateAsync(block)); }
            finally { StateData.ApplyStepForTests = null; }
            NotBlamed(h);
            var answer = await Probe(Office);
            Assert.True(answer.Ack, answer.Reason);
        }

        private static async Task TakeSnapshot()
        {
            StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
            await StateSnapshotService.UpdateCycleAsync(Globals.LastBlock.Height, Globals.LastBlock.Hash);
        }

        /// <summary>
        /// This node's state lost what was justified, and it holds no proof. The state is restored from a snapshot, and the tip and the
        /// height the state is applied through are the same as before: it is judged from the state restored.
        /// </summary>
        [Fact]
        public async Task AStateRestoredAtTheSameTip_IsJudgedAgain()
        {
            await StalledSince62(Heard.EveryVote);
            var tip = Globals.LastBlock;
            await TakeSnapshot();
            var checkpoints = DbContext.DB_BtcAttest.GetCollection(Finality.CheckpointsCollection);
            Assert.True(checkpoints.DeleteAll() > 0);
            var through = StateData.StateAppliedThrough;
            Assert.True((await Probe(Office)).Ack);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(tip.Height));
            Assert.Equal((tip.Hash, through), (Globals.LastBlock.Hash, StateData.StateAppliedThrough));
            Assert.StartsWith("finality: no checkpoint justified since epoch 62", (await Probe(Office)).Reason);
        }

        /// <summary>The tip is rolled back and another block takes its height, one that carries the votes that were missing: the answer for the first is not given for the second.</summary>
        [Fact]
        public async Task AnotherBlockAtTheTipsHeight_IsJudgedByItself()
        {
            await NetworkWithCommittee();
            Globals.SeatRollCallHeight = long.MaxValue;
            await RunCommittee(Opens(75), _ => _seats, CarryNone, tip => Finality.CommitteeCensorsVotes(tip));
            await TakeSnapshot();                                                               // with finality on, a rollback restores one
            var h = Globals.LastBlock.Height + 1;
            await Apply(h);
            Assert.False((await Probe(Office)).Ack);
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(h - 1, Globals.LastBlock.Height);
            await Apply(h, VotesTx(FinalityVotePool.ForTarget(74), h));
            Assert.Equal(74, Finality.LastJustified()!.Epoch);
            var answer = await Probe(Office);
            Assert.True(answer.Ack, answer.Reason);
        }

        /// <summary>
        /// Committees that carry some votes and not others, votes that come late, seats that sign two, over random histories: at every
        /// look, several a block, the answer kept is the one judging it then gives.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task TheAnswerKept_IsTheOneJudgedNow(int seed)
        {
            var random = new Random(seed);
            await NetworkWithCommittee();
            if (seed == 4) Globals.SeatRollCallHeight = long.MaxValue;
            var (proofs, none, takenBack) = (0, 0, 0);
            string? Look()
            {
                var tip = Globals.LastBlock.Height;
                var kept = Finality.CommitteeCensorsVotes(tip);
                Assert.Equal(Finality.JudgeCensorship(tip), kept);
                if (kept == null) none++; else proofs++;
                return kept;
            }
            var late = new Dictionary<(string, long), long>();
            // Up to checkpoint 79 the committee holds votes back: all of them, or all of every second checkpoint's. Then it carries most.
            await RunCommittee(Opens(92), _ => _seats, (target, votes, tip) => votes
                .Where(v => target < 80 ? seed % 2 == 0 ? random.Next(8) == 0 : target % 2 == 0 : random.Next(20) > 0).Select(v => (v, tip + 1 + random.Next(3))).ToList(), tip =>
            {
                Look();
                if (random.Next(16) == 0)
                {
                    var before = Look();
                    var target = FinalityVoteService.TargetEpochAt(tip) - random.Next(4);
                    foreach (var s in _seats.OrderBy(_ => random.Next()).Take(1 + random.Next(5)))
                        if (FinalityVotePool.Held(s.Address, target) is { Count: 1 } held && NoBlockTakes(held[0], s, 'd') is var second)
                            Assert.Null(FinalityVotePool.Receive(second.Vote.Text, second.Signature));
                    if (before != null && Look() == null) takenBack++;
                }
                Look();
            }, s =>
            {
                var key = (s.Address, FinalityVoteService.TargetEpochAt(Globals.LastBlock.Height));
                return late.TryGetValue(key, out var by) ? by : late[key] = random.Next(4);
            });
            _output.WriteLine($"seed {seed}: {proofs} proofs, {none} without, {takenBack} taken back");
            Assert.True(none > 50 && proofs > 50, $"{proofs} proofs, {none} without");
        }
    }
}
