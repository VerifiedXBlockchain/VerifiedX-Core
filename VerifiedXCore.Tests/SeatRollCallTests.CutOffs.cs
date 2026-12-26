using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// How long a node must have heard nothing from a seat before it names it for the keys it holds
    /// (SeatRollCallService.SilentForKeysBlocks): longer than the window, so that those who name a seat were all cut off at one time.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>
        /// What one node of several has heard. The tests run in one process, so each node's is put in place for its turn and taken out
        /// after it: everything the roll call and the vote pool keep, but no test seam.
        /// </summary>
        private sealed class NodeMemory
        {
            private static readonly FieldInfo[] Kept = new[] { typeof(SeatRollCallService), typeof(FinalityVotePool) }
                .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                .Where(f => !typeof(Delegate).IsAssignableFrom(f.FieldType) && (typeof(IDictionary).IsAssignableFrom(f.FieldType) || !(f.IsLiteral || f.IsInitOnly))).ToArray();
            private readonly Dictionary<FieldInfo, object?> _held = new();

            public void PutInPlace()
            {
                FinalityVotePool.ResetForTests();
                SeatRollCallService.ResetForTests();
                foreach (var (field, held) in _held)
                    if (held is List<DictionaryEntry> entries) foreach (var e in entries) ((IDictionary)field.GetValue(null)!)[e.Key] = e.Value;
                    else field.SetValue(null, held);
            }

            public void TakeOut()
            {
                foreach (var field in Kept)
                {
                    var value = field.GetValue(null);
                    if (value is IDictionary map)
                    {
                        var entries = new List<DictionaryEntry>();
                        for (var e = map.GetEnumerator(); e.MoveNext();) entries.Add(e.Entry);
                        value = entries;
                    }
                    _held[field] = value;
                }
            }
        }

        /// <summary>A seat in P from the second change point that has no vote: it was suspended when finality stopped.</summary>
        private static void TakeItsVote(Seat seat)
        {
            var row = ValidatorSeats.Row(seat.Address)!;
            (row.State, row.SuspendedAtHeight) = (SeatState.Suspended, Start);
            SeatRows.Update(row);
            var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
            var set = ValidatorSeats.SetAt(Start)!;
            set.Members.Remove(seat.Address);
            sets.Update(set);
            ResetCaches();
        }

        public enum Lifted { ByOneVotePassedOn, OverHalfByVotesPassedOn, OverHalfWhereTheyCanBeSuspended, ByASeatWithoutAVote, ByAWaitingHeartbeat }

        /// <summary>
        /// Four of sixteen seats have the block committee, and blocks carry their heartbeats alone, each naming the other twelve. Two of the
        /// twelve are cut off, one after the other, each for as long as a window and the time before it allow: the first until it has just spoken as the
        /// window opens, the second from then on until it speaks at the end. Each hears the four and itself, and is <paramref name="lifted"/> over a third or a half of the
        /// seats. The first names those it did not hear for 1,100 blocks. The second heard them later than that and names nobody, so
        /// everybody counts for their keys. Cut off at the same time, both name them, and with the four that is more than a third.
        /// </summary>
        [Theory]
        [InlineData(Lifted.ByOneVotePassedOn, false)]
        [InlineData(Lifted.OverHalfByVotesPassedOn, false)]
        [InlineData(Lifted.OverHalfWhereTheyCanBeSuspended, false)]
        [InlineData(Lifted.ByASeatWithoutAVote, false)]
        [InlineData(Lifted.ByAWaitingHeartbeat, false)]
        [InlineData(Lifted.ByOneVotePassedOn, true)]
        public Task SeatsCutOffInTurn_AsLongAsAWindowAllows_TakeNobodyOffTheirKeys(Lifted lifted, bool atTheSameTime) => OnMainnetsClock(16, async () =>
        {
            var changePoint = lifted == Lifted.ByASeatWithoutAVote ? 5_400L : 3_000L;
            var opens = changePoint - SeatRollCall.WindowBlocks;
            var (four, others) = (_seats.Take(4).ToList(), _seats.Skip(4).ToList());
            var last = others[11];
            Key("aa", _seats, FrostDkgAttestation.PairThreshold(16));
            if (lifted == Lifted.ByASeatWithoutAVote) TakeItsVote(last);
            if (lifted == Lifted.OverHalfWhereTheyCanBeSuspended) Globals.SeatSuspendBlocks = 2_300;
            var passedOn = lifted switch
            {
                Lifted.ByOneVotePassedOn => new List<Seat> { last },
                Lifted.OverHalfByVotesPassedOn or Lifted.OverHalfWhereTheyCanBeSuspended => others.Skip(8).ToList(),
                _ => new List<Seat>(),
            };
            var nodes = new[]
            {
                (Seat: others[0], Memory: new NodeMemory(), From: opens - 1_110, Speaks: opens + 5),
                (Seat: others[1], Memory: new NodeMemory(), From: atTheSameTime ? opens - 200 : opens + 6, Speaks: changePoint - 5),
            };
            var said = new List<int>();
            for (var h = Globals.LastBlock.Height + 1; h < changePoint; h++)
            {
                var txs = new List<Transaction>();
                if (h % 500 == 200)
                {
                    txs.AddRange(four.Select(s => Life(s, rollCall: h >= opens ? Naming(others, changePoint) : null)));
                    if (lifted == Lifted.ByASeatWithoutAVote) txs.Add(Life(last));
                }
                var tip = h - 1;
                if (tip >= opens - 1_300)
                {
                    var target = FinalityVoteService.TargetEpochAt(tip);
                    var votes = tip != Opens(target) ? new List<FinalityVotePool.Received>()
                        : _seats.Where(s => s != last || lifted != Lifted.ByASeatWithoutAVote).Select(s => Vote(s, Finality.LastJustified()!.Epoch, target)).ToList();
                    foreach (var node in nodes)
                    {
                        var cutOff = h >= node.From && h <= node.Speaks;
                        SeatRollCallService.WaitingLife = () => cutOff && lifted == Lifted.ByAWaitingHeartbeat ? new[] { last.Address } : Array.Empty<string>();
                        node.Memory.PutInPlace();
                        await FinalityVoteService.StepAsync();
                        foreach (var v in votes.Where(v => !cutOff || four.Append(node.Seat).Concat(passedOn).Any(s => s.Address == v.Vote.Voter)))
                            Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature));
                        if (h == node.Speaks)
                        {
                            var own = OwnHeartbeat(node.Seat, h);
                            said.Add(Said(SeatRollCall.Read(own.FromAddress, own.Data, h)?.Silent).Count);
                            txs.Add(own);
                        }
                        node.Memory.TakeOut();
                    }
                }
                await Apply(h, txs.ToArray());
            }
            await Through(changePoint + 101);
            var named = 12 - 1 - (lifted == Lifted.ByASeatWithoutAVote || passedOn.Count == 0 ? 1 : passedOn.Count);
            Assert.Equal(new[] { named, atTheSameTime ? named - 1 : 0 }, said);                    // by then a block carried a heartbeat of the first one
            Assert.All(four, s => Assert.Equal(changePoint, ValidatorSeats.Row(s.Address)!.RollCallFor));
            Assert.Equal(atTheSameTime ? named - 1 : 0, SilentAt(changePoint).Count);
            if (atTheSameTime) return;
            Assert.Equal((16, 0L), (KeyRow("aa").HealthyHolders, KeyRow("aa").RekeyDueSinceVfxHeight));
            Assert.True(CanSign("aa", changePoint + 102));
        });

        /// <summary>
        /// Two of ten seats are away, and a node named them for the change point. It starts again, and hears the others for long enough to
        /// speak, but not for as long as it must have heard nothing of a seat: it goes on naming them, and lets go of the one that votes again. One that had named nobody
        /// names nobody for their keys now, and still names whom the change point can suspend.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public Task ANodeThatStartedAgain_KeepsTheNamesItGave_AndGivesNoNewOnesForKeys(bool hadNamed, bool suspendable) => WithKeys(10, Start, async () =>
        {
            if (suspendable) Globals.SeatSuspendBlocks = 1_100;
            var (here, away) = (_seats.Take(8).ToList(), _seats.Skip(8).ToList());
            var both = away.Select(s => s.Address).ToHashSet();
            await RunTerm(here, new List<Seat>(), Voting.Regular, 61, 1_660);
            var row = SeatRows.FindById(here[0].Address);
            Assert.Equal(1_800, row.RollCallFor);
            Assert.Equal(both, Said(row.RollCallSilent));
            if (!hadNamed)
            {
                (row.RollCallFor, row.RollCallSilent) = (null, null);
                SeatRows.Update(row);
            }
            FinalityVotePool.ResetForTests();
            SeatRollCallService.ResetForTests();
            async Task<HashSet<string>> SaysAt(long height)
            {
                for (var h = Globals.LastBlock.Height + 1; h < height; h++)
                {
                    await FinalityVoteService.StepAsync();
                    if (FinalityVoteService.TargetEpochAt(h - 1) is var target && h - 1 == Opens(target))
                    {
                        var votes = here.Select(s => Vote(s, Finality.LastJustified()!.Epoch, target)).ToList();
                        foreach (var v in votes) FinalityVotePool.Receive(v.Vote.Text, v.Signature);
                        await Apply(h, VotesTx(votes, h));
                    }
                    else await Apply(h);
                }
                Globals.ValidatorAddress = here[0].Address;
                return Said(SeatRollCallService.StatementFor(height)?.Silent);
            }
            Assert.Equal(hadNamed || suspendable ? both : new HashSet<string>(), await SaysAt(1_780));
            var back = Vote(away[0], Finality.LastJustified()!.Epoch - 1, FinalityVoteService.TargetEpochAt(1_779));
            Assert.Null(FinalityVotePool.Receive(back.Vote.Text, back.Signature));                 // no block carries it
            Assert.Equal(hadNamed || suspendable ? new HashSet<string> { away[1].Address } : new HashSet<string>(), await SaysAt(1_785));
        });

        /// <summary>
        /// Four of sixteen seats cannot vote yet, so the others hear them by their heartbeats alone. Each misses the sending of one, off the net for some
        /// minutes, one seat after the other: that heartbeat reaches nobody, and holds the next one back until it lapses after an hour. Four dishonest seats
        /// have the committee, name the four, and leave their later heartbeats out of blocks. Nobody else names them, as a block carried one within the
        /// last 1,100 blocks, whether or not a node ever saw that one wait.
        /// </summary>
        [Fact]
        public Task SeatsThatMissTheSendingOfOneHeartbeat_KeepTheirKeys() => OnMainnetsClock(16, async () =>
        {
            const long cp = 5_400;
            var (four, honest, voteless) = (_seats.Take(4).ToList(), _seats.Skip(4).Take(8).ToList(), _seats.Skip(12).ToList());
            var last = voteless.Select((s, i) => (s.Address, At: cp - 1_010 - 40 * i)).ToDictionary(x => x.Address, x => x.At);
            Key("aa", _seats, FrostDkgAttestation.PairThreshold(16));
            foreach (var s in voteless) TakeItsVote(s);
            SeatRollCallService.WaitingLife = () => voteless.Where(s => Globals.LastBlock.Height >= last[s.Address] + VBTCValidatorHeartbeatService.HEARTBEAT_TX_INTERVAL + 360)
                .Select(s => s.Address).ToArray();
            for (var h = Globals.LastBlock.Height + 1; h < cp; h++)
            {
                var txs = voteless.Where(s => h == last[s.Address] || (h < cp - 1_500 && h % 500 == 100)).Select(s => Life(s)).ToList();
                if (h % 500 == 210) txs.AddRange(four.Select(s => Life(s, rollCall: h > cp - 1_000 ? Naming(voteless, cp) : null)));
                await FinalityVoteService.StepAsync();
                if (h > cp - 2_500 && FinalityVoteService.TargetEpochAt(h - 1) is var target && h - 1 == Opens(target))
                    foreach (var v in four.Concat(honest).Select(s => Vote(s, Finality.LastJustified()!.Epoch, target))) FinalityVotePool.Receive(v.Vote.Text, v.Signature);
                if (h == cp - 300) txs.AddRange(honest.Select(s => OwnHeartbeat(s, h)));
                await Apply(h, txs.ToArray());
            }
            Assert.All(honest, s => Assert.Null(ValidatorSeats.Row(s.Address)!.RollCallSilent));
            await Through(cp + 101);
            Assert.Empty(SilentAt(cp));
            Assert.Equal(16, KeyRow("aa").HealthyHolders);
        });

        /// <summary>
        /// Three of sixteen seats are away. No block carries the last each was heard by: a heartbeat of one that cannot vote yet came in just before
        /// the window opened, and was gone before the next look at what waits, a payment of another waited there, and the third voted. A node names a seat only once 1,100 blocks have
        /// passed since, and counts a vote from the block it was cast at, however late it was passed on.
        /// </summary>
        [Fact]
        public Task ASeatHeardJustBeforeTheWindow_IsNotNamed_UntilLongEnoughAfter() => OnMainnetsClock(16, async () =>
        {
            var (here, waited, paid, voted) = (_seats.Take(13).ToList(), _seats[13], _seats[14], _seats[15]);
            SeatRollCallService.WaitingLife = () => Globals.LastBlock.Height is >= 1_850 and <= 1_855 ? new[] { waited.Address } : Array.Empty<string>();
            var pool = TransactionData.GetPool();
            LiteDB.BsonValue? payment = null;
            FinalityVotePool.Received? late = null;
            HashSet<string> NamedAt(long height) => Said(SeatRollCallService.StatementFor(height)?.Silent);
            var names = new Dictionary<long, HashSet<string>>();
            for (var h = Globals.LastBlock.Height + 1; h < 3_000; h++)
            {
                var (tip, txs) = (h - 1, new List<Transaction>());
                if (tip == 1_870)
                {
                    Arrives(Life(waited));
                    payment = pool.Insert(Signed(paid, TransactionType.TX, ""));
                }
                if (tip == 1_881) Assert.True(pool.Delete(payment));
                await FinalityVoteService.StepAsync();
                if (FinalityVoteService.TargetEpochAt(tip) is var target && target > Finality.LastJustified()!.Epoch && tip == Opens(target))
                {
                    var votes = here.Select(s => Vote(s, Finality.LastJustified()!.Epoch, target)).ToList();
                    if (target == 37) late = Vote(voted, Finality.LastJustified()!.Epoch, target);   // cast at 1,862
                    foreach (var v in votes) FinalityVotePool.Receive(v.Vote.Text, v.Signature);
                    txs.Add(VotesTx(votes, h));
                }
                if (tip == 2_100) Assert.Null(FinalityVotePool.Receive(late!.Vote.Text, late.Signature));
                Globals.ValidatorAddress = here[0].Address;
                if (h is 2_700 or 2_962 or 2_963 or 2_970 or 2_971 or 2_980 or 2_981) names[h] = NamedAt(h);
                await Apply(h, txs.ToArray());
            }
            Assert.Equal(1_862, Opens(37));
            HashSet<string> Of(params Seat[] seats) => seats.Select(s => s.Address).ToHashSet();
            foreach (var (height, named) in new[] { (2_700L, Of()), (2_962, Of()), (2_963, Of(voted)), (2_970, Of(voted)), (2_971, Of(voted, waited)), (2_980, Of(voted, waited)), (2_981, Of(voted, waited, paid)) })
                Assert.True(named.SetEquals(names[height]), $"at {height}: {names[height].Count} named, not {named.Count}");
        });
    }
}
