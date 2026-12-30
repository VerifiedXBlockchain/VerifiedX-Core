using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The seats' roll call (Globals.SeatRollCallHeight). Blocks are applied with StateData.UpdateTreis on the custom testnet's
    /// clock: a change point every 600 blocks from 600, a checkpoint every 10, silence after 1,800; a roll call is read from the
    /// 300 blocks before a change point.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class SeatRollCallTests : IDisposable
    {
        private sealed record Seat(PrivateKey Key, string Pub, string Address);
        private const long Start = 600, Term = 600;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock, _priorOwnBlock = Globals.NextValidatorBlock;
        private readonly (string?, bool, long) _priorNode = (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.LastBlockAddedTimestamp);
        private readonly Func<IEnumerable<string>> _priorWaiting = SeatRollCallService.WaitingLife;
        private readonly Func<string, string, Task<string?>> _priorPost = FinalityVoteService.Post;
        private readonly Func<(string, PrivateKey?, string)> _priorKey = FinalityVoteService.LocalKey;
        private readonly Func<string, long, long, bool> _priorIsVoter = FinalityVotePool.IsVoter;
        private readonly (Func<(string, PrivateKey?, string)>, Func<string, string, Task<string?>>) _priorVree = (VreeService.LocalKey, VreeService.HttpGet);
        /// <summary>Block hashes differ from test to test: what a node keeps by hash is never another test's.</summary>
        private static string _chain = "";
        private readonly long[] _prior = Read();
        private readonly string _priorAnchor = Globals.MembershipAnchorRecordHash;
        private readonly System.Collections.Concurrent.ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private List<Seat> _seats = new();

        private static long[] Read() => new[]
        {
            Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks, Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks,
            Globals.ValidatorBondHeight, Globals.BitcoinAttestationRecordHeight, Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks, Globals.TrustModelRepairHeight, Globals.SeatReturnsUnpacedHeight,
            Globals.CeremonyLivenessHeight, Globals.DrawnCommitteeHeight, Globals.VrfSeedHeight, Globals.CommitteeSeedDeadlineBlocks, Globals.SeatRollCallHeight, Globals.VreeActivationHeight, Globals.CertEnforceHeight, Globals.CommitmentFormatV3Height,
            Globals.EarlyTermEndHeight, Globals.MembershipChainHeight, Globals.MembershipUncarriedReplaceHeight, Globals.FinalityLeastVotesHeight, Globals.VreeRungReplaceHeight, Globals.FinalityVotersRenewedHeight,
            Globals.DrawByKeyHeight,
        };

        private static void Write(long[] v)
        {
            (Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight, Globals.FinalityEpochBlocks, Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks) = (v[0], v[1], v[2], v[3], v[4], v[5]);
            (Globals.ValidatorBondHeight, Globals.BitcoinAttestationRecordHeight, Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks, Globals.TrustModelRepairHeight, Globals.SeatReturnsUnpacedHeight) = (v[6], v[7], v[8], v[9], v[10], v[11]);
            (Globals.CeremonyLivenessHeight, Globals.DrawnCommitteeHeight, Globals.VrfSeedHeight, Globals.CommitteeSeedDeadlineBlocks, Globals.SeatRollCallHeight) = (v[12], v[13], v[14], v[15], v[16]);
            if (v.Length > 17) (Globals.VreeActivationHeight, Globals.CertEnforceHeight, Globals.CommitmentFormatV3Height, Globals.EarlyTermEndHeight, Globals.MembershipChainHeight, Globals.MembershipUncarriedReplaceHeight, Globals.FinalityLeastVotesHeight, Globals.VreeRungReplaceHeight, Globals.FinalityVotersRenewedHeight, Globals.DrawByKeyHeight) = (v[17], v[18], v[19], v[20], v[21], v[22], v[23], v[24], v[25], v[26]);
        }

        public SeatRollCallTests(ITestOutputHelper output)
        {
            _output = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), $"rollcall_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            _chain = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            ResetCaches();
            try { DbContext.CloseDB(); } catch { }
            (Globals.LastBlock, Globals.NextValidatorBlock) = (_priorLastBlock, _priorOwnBlock);
            (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.LastBlockAddedTimestamp) = _priorNode;
            SeatRollCallService.WaitingLife = _priorWaiting;
            (FinalityVoteService.Post, FinalityVoteService.LocalKey, FinalityVotePool.IsVoter) = (_priorPost, _priorKey, _priorIsVoter);
            (VreeService.LocalKey, VreeService.HttpGet) = _priorVree;
            VreeService.ResetForTests();
            CasterMembershipStore.InvalidateCache();
            Write(_prior);
            Globals.MembershipAnchorRecordHash = _priorAnchor;
            Globals.BlockCasters = _priorCasters;                                                  // a block that carries an election seats its casters
            Globals.SyncKnownCastersFromBlockCasters();
            MembershipChain.ResetForTests();
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void ResetCaches()
        {
            FinalityVotePool.ResetForTests();
            Finality.ResetCensorshipForTests();
            SeatRollCallService.ResetForTests();
            TermEndService.ResetForTests();
            VrfSeed.ClearCacheForTests();
            VreeElection.ClearCachesForTests();
            VBTCValidatorRegistry.ResetWindowForTests();
            Globals.CasterApprovedBlockHashDict.Clear();                                           // a recovery approves the certified block it takes
        }

        /// <summary>Seats bonded long ago, in P from the first change point, and registered in the first block.</summary>
        private async Task Network(int seats, long ruleFrom, long epochBlocks = 10)
        {
            _seats = Enumerable.Range(0, seats).Select(_ => NewSeat()).ToList();
            Write(new[] { Start, Start, epochBlocks, Start, Start, Term, long.MaxValue, long.MaxValue, 1_800L, 100_000L, 1L, 1L, 1L, Start, 1_800L, 60L, ruleFrom });
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 0, Hash = Hex(0), Transactions = new List<Transaction>() });
            Globals.LastBlock = new Block { Height = Start - 1, Hash = Hex(Start - 1) };
            SeatRows.Upsert(new ValidatorSeatRow { Address = ValidatorSeats.SeededMarkerForTests, EnteredAtHeight = Start });
            foreach (var s in _seats)
            {
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = s.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
                SeatRows.Upsert(new ValidatorSeatRow { Address = s.Address, State = SeatState.Seat, EnteredAtHeight = Start, AgedAtHeight = 1, BondFundedSinceHeight = 1, LastSignOfLifeHeight = Start - 1 });
            }
            ResetCaches();
            SeatRollCallService.WaitingLife = () => Enumerable.Empty<string>();
            FinalityVoteService.Post = (_, _) => Task.FromResult<string?>("held");
            FinalityVoteService.LocalKey = () => ("", null, "");
            Globals.IsChainSynced = true;
            await Apply(Start);
            await Apply(Start + 1, _seats.Select(s => Life(s, TransactionType.VBTC_V2_VALIDATOR_REGISTER)).ToArray());
        }

        private static LiteDB.ILiteCollection<ValidatorSeatRow> SeatRows => DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);

        private static Seat NewSeat()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new Seat(key, pub, AccountData.GetHumanAddress(pub));
        }

        private static string Hex(long height) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_chain + "block" + height))).ToLowerInvariant();

        private static async Task Apply(long height, params Transaction[] txs)
        {
            var block = new Block { Height = height, Hash = Hex(height), PrevHash = Hex(height - 1), StateRoot = "root" + height, Timestamp = 1_800_000_000L + height, Transactions = txs.ToList() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
        }

        private static async Task Through(long to)
        {
            for (var h = Globals.LastBlock.Height + 1; h <= to; h++) await Apply(h);
        }

        private static Transaction Life(Seat s, TransactionType type = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, JToken? rollCall = null, JToken? ip = null)
        {
            var data = JObject.FromObject(new { ValidatorAddress = s.Address, IPAddress = ip ?? "8.8.8.8", FrostPublicKey = s.Pub, IsS3C = false });
            if (rollCall != null) data[SeatRollCall.HeartbeatField] = rollCall;
            return Signed(s, type, data.ToString(Formatting.None));
        }

        private static Transaction Signed(Seat s, TransactionType type, string data)
        {
            var tx = new Transaction { Timestamp = TimeUtil.GetTime(), FromAddress = s.Address, ToAddress = s.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0, TransactionType = type, Data = data };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, s.Key, s.Pub);
            return tx;
        }

        /// <summary>A roll call naming these seats in both lists, for the change point after the tip.</summary>
        private static JObject Naming(IEnumerable<Seat> named, long changePoint)
        {
            var bits = SeatRollCall.Encode(ValidatorSeats.SetInForceAt(changePoint)!.Members, named.Select(s => s.Address).ToHashSet());
            return SeatRollCall.ToField(new SeatRollCall.Statement(changePoint, bits, bits));
        }

        private static FinalityVotePool.Received Vote(Seat s, long source, long target)
        {
            var v = new FinalityVote
            {
                ChainId = ConsensusMessageFormatter.ChainIdAt(FinalityVote.HeightOf(target)), SourceEpoch = source, SourceHash = Hex(FinalityVote.HeightOf(source)),
                TargetEpoch = target, TargetHash = Hex(FinalityVote.HeightOf(target)), TargetCommitment = CheckpointCommitment.At(FinalityVote.HeightOf(target))!.Commitment, Voter = s.Address,
            };
            return new FinalityVotePool.Received(v, SignatureService.CreateSignature(v.Text, s.Key, s.Pub));
        }

        private static Transaction VotesTx(IEnumerable<FinalityVotePool.Received> votes, long height)
        {
            var list = votes.ToList();
            Assert.Null(Finality.Refusal(list.Select(v => new Finality.Carried(v.Vote, v.Signature)).ToList(), height));
            return BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(list), 1_800_000_000L);
        }

        private static long Opens(long target) => Finality.VotingLook.OpensAt(target);

        private static async Task Carry(long source, long target, IEnumerable<Seat> seats)
        {
            await Through(Opens(target) - 1);
            await Apply(Opens(target), VotesTx(seats.Select(s => Vote(s, source, target)), Opens(target)));
        }

        private static SeatState StateOf(Seat s) => ValidatorSeats.Row(s.Address)!.State;
        private static int Seated(IEnumerable<Seat> seats) => seats.Count(s => StateOf(s) == SeatState.Seat);

        // ── A committee that leaves the other seats' messages out ───────────────────────────────────────────

        /// <summary>
        /// A group under a third of the seats has three of the five committee places. Over four terms the blocks carry the group's
        /// heartbeats alone, each naming every other seat, and just enough votes to finalize once a term and to justify every
        /// fifth checkpoint. With the rule nobody is suspended, and every other seat stays a candidate for the committee and a
        /// producer. Without it the others are suspended, the next committee is the group's, and it soon has two thirds of P.
        /// </summary>
        [Theory]
        [InlineData(30, 9, true)]
        [InlineData(16, 5, true)]
        [InlineData(10, 3, true)]
        [InlineData(30, 9, false)]
        public async Task LeavingMessagesOutOfBlocks_SuspendsNobody_AndDoesNotKeepTheCommittee(int seats, int group, bool rule)
        {
            await Network(seats, rule ? Start : long.MaxValue);
            var bad = _seats.Take(group).ToList();
            var others = _seats.Skip(group).ToList();
            long source = 60;
            for (var term = 0; term < 4; term++)
            {
                var from = Start + term * Term;
                var lapse = from + Term;
                var voters = Finality.VotersFor(source, source + 1);
                var carried = bad.Concat(others.Where(s => voters.Contains(s.Address)).Take(Math.Max(0, Finality.Need(voters.Count) - group))).ToList();
                var first = FinalityVote.EpochOf(from) + 1;
                for (var t = first; Opens(t) < lapse - 20; t = t == first ? t + 1 : t + 5)
                {
                    await Carry(source, t, carried);
                    Assert.Equal(t, Finality.LastJustified()!.Epoch);
                    source = t;
                    await Apply(Globals.LastBlock.Height + 1, bad.Select(s => Life(s, rollCall: Naming(others, lapse))).ToArray());
                }

                // The draw of the next committee, and who may produce, as the outgoing one left the chain.
                var opens = lapse - Globals.CommitteeSeedDeadlineBlocks;
                await Through(opens);
                DbContext.DB_BtcAttest.GetCollection<CommitteeSeedRow>(CommitteeSeed.Collection).Upsert(new CommitteeSeedRow { TermStartHeight = lapse, CommittedAtHeight = 1, BitcoinHeight = 1, Seed = Hex(1_000_000 + lapse), SeedFixedAtHeight = opens });
                var record = new CasterMembershipRecord { ChangeType = VreeElection.DrawnTermChangeType, RecordSeq = term + 1, EffectiveFromHeight = from, LapseHeight = lapse };
                var outgoing = new CasterMembershipRecord { RecordSeq = term + 1, EffectiveFromHeight = from, Casters = bad.Take(3).Concat(others.Take(2)).Select(s => new CasterInfo { Address = s.Address, PeerIP = "8.8.8.8" }).ToList() };
                var next = VreeElection.EpochForRotation(record, outgoing)!;
                var candidates = others.Skip(2).Count(s => next.Ranked.Contains(s.Address));
                var producers = lapse < Globals.VrfSeedHeight ? -1 : others.Count(s => VrfSeed.Ineligibility(s.Address, lapse) == null);
                await Through(lapse);
                var set = ValidatorSeats.SetInForceAt(lapse + 1)!;
                if (rule)
                {
                    Assert.Equal(seats, set.Members.Count);
                    Assert.Equal(others.Count, Seated(others));
                    Assert.Equal(others.Count - 2, candidates);
                    Assert.True(producers is -1 || producers == others.Count, $"{producers} of {others.Count} may produce at {lapse}");
                    // A burn nobody else attests stays short of two thirds of P.
                    Assert.True(group < BurnAttestations.Need(set.Members.Count));
                }
                else if (term >= 2)
                {
                    Assert.Equal(0, candidates);
                    Assert.Equal(0, producers);
                }
            }
            if (!rule)
                Assert.True(Seated(bad) >= BurnAttestations.Need(ValidatorSeats.SetInForceAt(Globals.LastBlock.Height + 1)!.Members.Count));
        }

        // ── Seats that stop voting ──────────────────────────────────────────────────────────────────────────

        public enum Voting { Stopped, EveryOther, Late, FromAnOlderSource, Regular }

        /// <summary>
        /// Ten seats; all vote for two checkpoints, so the first is final by votes. Then four, more than a third, stop, or vote in a
        /// way that helps finality no more, while their heartbeats go on. The six others name them, each in its own heartbeat as
        /// its node writes it, and the change point suspends the four: the six finalize again. Four that do vote are not named.
        /// </summary>
        [Theory]
        [InlineData(Voting.Stopped)]
        [InlineData(Voting.EveryOther)]
        [InlineData(Voting.Late)]
        [InlineData(Voting.FromAnOlderSource)]
        [InlineData(Voting.Regular)]
        public async Task SeatsThatHoldFinalityUp_AreSuspended_ThoughTheyVotedOnce(Voting four)
        {
            await Network(10, Start);
            var voting = _seats.Take(6).ToList();
            var others = _seats.Skip(6).ToList();
            await Carry(60, 61, _seats);
            await Carry(61, 62, _seats);
            Assert.Equal(61, Finality.LastFinal()!.Epoch);

            await RunTerm(voting, others, four, 63, 1_200);
            await Through(1_199);
            foreach (var s in others) Assert.True(Finality.VotedSince(s.Address, 61));     // why they were never suspended before
            await Apply(1_200);
            if (four == Voting.Regular)
            {
                Assert.Equal(10, Seated(_seats));
                return;
            }
            Assert.Equal(6, Seated(voting));
            Assert.All(others, s => Assert.True(StateOf(s) == SeatState.Suspended && ValidatorSeats.Row(s.Address)!.SuspendedForFinality));
            var source = Finality.LastJustified()!.Epoch;
            await Carry(source, 121, voting);
            await Carry(121, 122, voting);
            Assert.Equal(121, Finality.LastFinal()!.Epoch);
        }

        /// <summary>
        /// One term as the nodes run it, from checkpoint <paramref name="first"/>: every vote is heard when it is cast and carried by
        /// the next block; heartbeats every 150 blocks, written by VBTCValidatorHeartbeatService.HeartbeatData for each seat. The node
        /// takes a turn of its vote loop at every block, but in the blocks it was <paramref name="behind"/>, when it hears nothing.
        /// A heartbeat reaches its mempool before a block carries it, unless not <paramref name="heartbeatsArrive"/>: then it gets
        /// them in blocks alone. The seats of <paramref name="onceVoters"/> vote for each checkpoint they have a vote for.
        /// </summary>
        private static async Task RunTerm(List<Seat> voting, List<Seat> others, Voting how, long first, long changePoint, bool carryOthersVotes = true, (long From, long To)? behind = null, bool carryOthersHeartbeats = true, bool heartbeatsArrive = true,
            List<Seat>? onceVoters = null)
        {
            var late = new List<FinalityVotePool.Received>();
            for (var h = Globals.LastBlock.Height + 1; h < changePoint; h++)
            {
                var txs = new List<Transaction>();
                var tip = h - 1;
                var here = behind == null || h < behind.Value.From || h > behind.Value.To;
                if (here) await FinalityVoteService.StepAsync();
                if (FinalityVoteService.TargetEpochAt(tip) is var target && target >= first && tip == Opens(target))
                {
                    var source = Finality.LastJustified()!.Epoch;
                    var now = voting.Select(s => Vote(s, source, target)).ToList();
                    if (onceVoters != null && Finality.VotersFor(source, target) is var voters) now.AddRange(onceVoters.Where(s => voters.Contains(s.Address)).Select(s => Vote(s, source, target)));
                    var theirs = others.Select(s => Vote(s, how == Voting.FromAnOlderSource ? 61 : source, target)).ToList();
                    if (how is Voting.FromAnOlderSource or Voting.Regular || (how == Voting.EveryOther && target % 2 == 0)) now.AddRange(theirs);
                    if (late.Count > 0) { foreach (var v in late.Where(_ => here)) FinalityVotePool.Receive(v.Vote.Text, v.Signature); txs.Add(VotesTx(late, h)); }
                    late = how == Voting.Late ? theirs : new List<FinalityVotePool.Received>();
                    foreach (var v in now.Where(_ => here)) FinalityVotePool.Receive(v.Vote.Text, v.Signature);
                    txs.Add(VotesTx(carryOthersVotes ? now : now.Where(v => voting.Concat(onceVoters ?? new List<Seat>()).Any(s => s.Address == v.Vote.Voter)), h));
                }
                if (h % 150 == 0)
                    foreach (var s in carryOthersHeartbeats ? voting.Concat(others) : voting)
                    {
                        Globals.ValidatorAddress = s.Address;
                        txs.Add(Signed(s, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, VBTCValidatorHeartbeatService.HeartbeatData(new { ValidatorAddress = s.Address, IPAddress = "8.8.8.8", FrostPublicKey = s.Pub, IsS3C = false }, h)));
                        if (here && heartbeatsArrive) Arrives(txs[^1]);
                    }
                _seconds += 12;
                await Apply(h, txs.ToArray());
            }
        }

        /// <summary>The mempool takes a transaction, as it takes a peer's; a block carries it at once.</summary>
        private static void Arrives(Transaction tx)
        {
            var pool = TransactionData.GetPool()!;
            Assert.True(VerifiedXCore.Utilities.MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var why), why);
            pool.DeleteManySafe(x => x.Hash == tx.Hash);
        }
    }
}
