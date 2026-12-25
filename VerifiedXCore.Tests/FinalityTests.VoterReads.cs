using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a finality vote costs the node that is sent it before the voter's signature is checked: the rows read from the
    /// database, counted there. The same few for four seats and three checkpoints as for 512 seats and thousands.
    /// </summary>
    public partial class FinalityTests
    {
        private static ILiteCollection<FinalityCheckpointRow> CheckpointRows => DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection);
        private static ILiteCollection<SeatSetRow> SetRows => DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
        private static ILiteCollection<ValidatorSeatRow> RowsOfSeats => DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);

        /// <summary>A set of <paramref name="seats"/> seats, the test's four among them, each with its row, and justified checkpoints from epoch 60 on, final but the last and every seventh.</summary>
        private void Grown(int seats, int checkpoints)
        {
            Globals.SeatChangePointBlocks = 1_000_000;                                            // one set for all of them
            var members = _seats.Select(s => s.Address).Concat(Enumerable.Range(0, seats - _seats.Count).Select(i => $"xSeat{i:D28}")).OrderBy(a => a, StringComparer.Ordinal).ToList();
            SetRows.Upsert(new SeatSetRow { ChangePointHeight = 500, Members = members, MemberAddresses = members.Select((_, i) => $"10.0.{i / 250}.{i % 250}").ToList() });
            RowsOfSeats.Upsert(members.Select(m => new ValidatorSeatRow { Address = m, State = SeatState.Seat, EnteredAtHeight = 500 }));
            CheckpointRows.Upsert(Enumerable.Range(60, checkpoints).Select(e => new FinalityCheckpointRow
            {
                Epoch = e, Hash = Hex(e * 10), Justified = true, JustifiedBySource = e - 1, JustifiedAtHeight = e * 10 + 12, Final = e < 59 + checkpoints && e % 7 != 0, FinalAtHeight = e * 10 + 22,
            }));
        }

        private FinalityVotePool.Received Unsigned(string voter, long source, long target, string? signature = null) => new(new FinalityVote
        {
            ChainId = ConsensusMessageFormatter.ChainIdAt(target * 10), SourceEpoch = source, SourceHash = Hex(source * 10),
            TargetEpoch = target, TargetHash = Hex(target * 10), TargetCommitment = new string('c', 64), Voter = voter,
        }, signature ?? NotTheVoters);

        /// <summary>
        /// A signature in its one spelling (a mempool takes no other: BtcAttestTxValidator.FormRefusal) over some other text, by a
        /// key that is no voter's: the votes' reader is what refuses it.
        /// </summary>
        private static readonly string NotTheVoters = NotTheVotersSignature();
        private static string NotTheVotersSignature()
        {
            var key = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1");
            return SignatureService.CreateSignature("not this vote", key, "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant());
        }

        private static string TooLong => new string('M', BlockStaging.MaxAttestationSignatureChars) + ".";

        private static void AssertFewReads(List<BridgeStoreReads.Read> reads, int most, string what)
        {
            var told = $"{what}: {string.Join("; ", reads)}";
            Assert.True(reads.Sum(r => r.Records) <= most, told);
            // Every row is found through an index, none is read and thrown away.
            Assert.True(reads.All(r => !r.Filtered && (r.Mode.StartsWith("INDEX SEEK", StringComparison.Ordinal) || r.Mode.StartsWith($"INDEX SCAN({Finality.FinalNewestIndexName}", StringComparison.Ordinal))), told);
        }

        [Theory]
        [InlineData(4, 3)]
        [InlineData(512, 3_000)]
        public void AVotePosted_ReadsTheRowsOfItsOwnVoterAlone_BeforeItsSignatureIsChecked(int seats, int checkpoints)
        {
            var prior = (Globals.FinalityEnforceHeight, SignatureService.BeforeVerifyForTests);
            var verified = 0;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                Grown(seats, checkpoints);
                var newest = 59L + checkpoints;
                Globals.LastBlock = new Block { Height = (newest + 1) * 10, Hash = Hex((newest + 1) * 10) };
                RowsOfSeats.Upsert(new ValidatorSeatRow { Address = _seats[2].Address, State = SeatState.Suspended, EnteredAtHeight = 500 });
                SignatureService.BeforeVerifyForTests = () => verified++;
                var controller = new ValidatorController();
                var stranger = NewSeat().Address;
                var reads = BridgeStoreReads.OpenAttestation();
                string Sent(FinalityVotePool.Received vote, int most)
                {
                    ActionResult<string> answer = null!;
                    AssertFewReads(reads.During(() => answer = controller.FinalityVote(new FinalityVoteMessage { Text = vote.Vote.Text, Signature = vote.Signature })), most, $"{vote.Vote.Voter} from {vote.Vote.SourceEpoch}");
                    return Assert.IsType<BadRequestObjectResult>(answer.Result).Value!.ToString()!;
                }

                // Whatever source the sender names: the newest, one in between, the first, one below every checkpoint.
                foreach (var source in new[] { newest, newest + 1, 60 + checkpoints / 2, 60, 59, 0 })
                {
                    Assert.Contains("not one of its link's voters", Sent(Unsigned(stranger, source, newest + 2), 2));        // the final checkpoint and the set
                    Assert.Contains("not one of its link's voters", Sent(Unsigned(_seats[2].Address, source, newest + 2), 3)); // and the row of the one named
                }
                Assert.Equal(0, verified);
                foreach (var source in new[] { newest, 60 })
                    Assert.Contains("the signature is not the voter's", Sent(Unsigned(_seats[0].Address, source, newest + 2), 3));
                Assert.Equal(2, verified);
                // One no signature can be as long as costs nothing at all, whoever it names.
                Assert.Contains("the signature is not the voter's", Sent(Unsigned(_seats[0].Address, newest, newest + 2, TooLong), 0));
                Assert.Equal(2, verified);

                // The voter's own vote is taken for the same three rows.
                var vote = Vote(_seats[0], newest, newest + 2, new string('c', 64));
                verified = 0;
                AssertFewReads(reads.During(() => Assert.IsType<OkObjectResult>(controller.FinalityVote(new FinalityVoteMessage { Text = vote.Vote.Text, Signature = vote.Signature }).Result)), 3, "a seat's vote");
                Assert.Equal(1, verified);
            }
            finally { (Globals.FinalityEnforceHeight, SignatureService.BeforeVerifyForTests) = prior; }
        }

        [Theory]
        [InlineData(4, 3)]
        [InlineData(512, 3_000)]
        public async Task AVotesTransaction_ReadsTheRowsOfItsOwnVoterAlone_BeforeItsSignatureIsChecked(int seats, int checkpoints)
        {
            var prior = (Globals.FinalityEnforceHeight, SignatureService.BeforeVerifyForTests);
            var verified = 0;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                Globals.BitcoinAttestationRecordHeight = 1;
                Grown(seats, checkpoints);
                var target = 60L + checkpoints;
                BlockchainData.GetBlocks().Insert(new Block { Height = target * 10, Hash = Hex(target * 10), PrevHash = Hex(target * 10 - 1), Transactions = new List<Transaction>() });
                Globals.LastBlock = new Block { Height = target * 10 + 15, Hash = Hex(target * 10 + 15) };
                RowsOfSeats.Upsert(new ValidatorSeatRow { Address = _seats[2].Address, State = SeatState.Suspended, EnteredAtHeight = 500 });
                SignatureService.BeforeVerifyForTests = () => verified++;
                var stranger = NewSeat().Address;
                var reads = BridgeStoreReads.OpenAttestation();
                foreach (var (voter, source, most, why) in new[]
                {
                    (stranger, target - 1, 3, "not a voter of the link"), (stranger, 60L, 3, "not a voter of the link"),
                    (_seats[2].Address, target - 1, 5, "not a voter of the link"), (_seats[2].Address, 60L, 5, "not a voter of the link"),
                    (_seats[0].Address, target - 1, 5, "the signature is not the voter's"), (_seats[0].Address, 60L, 5, "the signature is not the voter's"),
                })
                {
                    verified = 0;
                    var tx = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(new[] { Unsigned(voter, source, target) }));
                    (bool Ok, string Why) judged = default;
                    var read = await reads.DuringAsync(async () => judged = await TransactionValidatorService.VerifyTX(tx));
                    Assert.False(judged.Ok);
                    Assert.Contains(why, judged.Why);
                    Assert.Equal(voter == _seats[0].Address ? 1 : 0, verified);
                    AssertFewReads(read, most, $"{voter} from {source}");       // the source, the final checkpoint, the set; the bond and the seat of the one named
                }
            }
            finally { (Globals.FinalityEnforceHeight, SignatureService.BeforeVerifyForTests) = prior; }
        }

        /// <summary>
        /// A seat that left long ago is still one of the seats at an old source. Whether its bond holds while a key lists it can
        /// take every vault key: its seat's own row says first that it is no voter.
        /// </summary>
        [Fact]
        public async Task AVoteNamingASeatThatLeftLongAgo_IsRefused_WithoutLookingThroughTheVaultKeys()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.KeyShareHoldHeight);
            try
            {
                (Globals.FinalityEnforceHeight, Globals.KeyShareHoldHeight, Globals.BitcoinAttestationRecordHeight) = (600, 1, 1);
                Grown(4, 3);
                var gone = _seats[2].Address;
                const long exit = 1_000;
                var target = (exit + ValidatorBond.KeyShareMinHoldBlocks) / 10 + 100;                // past the least hold, inside the most
                BlockchainData.GetBlocks().Insert(new Block { Height = target * 10, Hash = Hex(target * 10), PrevHash = Hex(target * 10 - 1), Transactions = new List<Transaction>() });
                Globals.LastBlock = new Block { Height = target * 10 + 15, Hash = Hex(target * 10 + 15) };
                RowsOfSeats.Upsert(new ValidatorSeatRow { Address = gone, State = SeatState.Out, EnteredAtHeight = 500 });
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = gone, BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = exit });
                DbContext.DB_BtcAttest.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).InsertBulk(Enumerable.Range(0, 50).Select(i => new VaultDepositScriptRow
                {
                    ScriptHex = "00" + i.ToString("x40"), SmartContractUID = "sc:" + i, CreatedAtVfxHeight = 700, Holders = new List<string> { gone }, LastModifiedHeight = 700,
                }));
                var reads = BridgeStoreReads.OpenAttestation();
                Assert.NotEmpty(BridgeStoreReads.Full(reads.During(() => Assert.True(ValidatorBond.Holds(ValidatorBond.Row(gone), target * 10)))));     // what its bond takes
                var tx = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(new[] { Unsigned(gone, 60, target) }));
                (bool Ok, string Why) judged = default;
                BtcAttestStore.NoteScriptsWritten();
                var read = await reads.DuringAsync(async () => judged = await TransactionValidatorService.VerifyTX(tx));
                Assert.Contains("not a voter of the link", judged.Why);
                AssertFewReads(read, 4, "a seat that left");
            }
            finally { (Globals.FinalityEnforceHeight, Globals.KeyShareHoldHeight) = prior; }
        }

        [Fact]
        public async Task AVotesTransaction_ReadsTheHashOfItsTargetAlone_AndNoSignatureTooLongToBeOne()
        {
            var prior = SignatureService.BeforeVerifyForTests;
            var verified = 0;
            try
            {
                await ApplyThrough(621);
                Globals.BitcoinAttestationRecordHeight = 1;
                var good = _seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray();
                var reads = BridgeStoreReads.OpenBlocks();
                SignatureService.BeforeVerifyForTests = () => verified++;
                async Task<(bool Ok, string Why)> Judged(params FinalityVotePool.Received[] votes)
                {
                    (bool Ok, string Why) judged = default;
                    var read = await reads.DuringAsync(async () => judged = await TransactionValidatorService.VerifyTX(BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(votes))));
                    Assert.True(read.All(r => r.Fields == "Hash,Height" && r.Records == 1), string.Join("; ", read.Select(r => $"{r}: {r.Fields}")));
                    Assert.Equal(judged.Why.Contains("too long") || judged.Why.Contains("in its one spelling") ? 0 : votes.Length, read.Count);
                    return judged;
                }
                var taken = await Judged(good);
                Assert.True(taken.Ok, taken.Why);
                Assert.Equal(3, verified);
                Assert.Contains("not a voter of the link", (await Judged(Vote(NewSeat(), 60, 61))).Why);
                verified = 0;
                // A mempool refuses it by its spelling first (BtcAttestTxValidator.FormRefusal), before any read; a block, as too long.
                var tooLong = (await Judged(Unsigned(_seats[0].Address, 60, 61, TooLong))).Why;
                Assert.True(tooLong.Contains("too long") || tooLong.Contains("in its one spelling"), tooLong);
                Assert.Equal(0, verified);
            }
            finally { SignatureService.BeforeVerifyForTests = prior; }
        }

        /// <summary>
        /// A stored block whose hash is damaged on this node says nothing of a vote for it: the votes are neither taken nor refused, and are
        /// judged as on every other node once the row is right.
        /// </summary>
        [Theory]
        [InlineData("number")]
        [InlineData("list")]
        [InlineData("document")]
        [InlineData("true or false")]
        [InlineData("missing")]
        [InlineData("empty")]
        public async Task VotesForABlockWhoseStoredHashIsDamaged_GetNoVerdict(string damage)
        {
            await ApplyThrough(621);
            Globals.BitcoinAttestationRecordHeight = 1;
            var votes = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(_seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray()));
            var blocks = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);
            var row = blocks.FindOne(Query.EQ("Height", 610));
            var hash = row["Hash"];
            Task<(bool, string)> InItsBlock() => TransactionValidatorService.VerifyTX(votes, blockVerify: true, blockHeight: 622, blockTimestamp: TimeUtil.GetTime());
            row["Hash"] = damage switch
            {
                "number" => new BsonValue(610), "list" => new BsonArray { hash }, "document" => new BsonDocument(), "true or false" => new BsonValue(true), "missing" => BsonValue.Null, _ => new BsonValue(""),
            };
            Assert.True(blocks.Update(row));
            await Assert.ThrowsAsync<NodeStateFaultException>(InItsBlock);
            Assert.Throws<NodeStateFaultException>(() => BlockchainData.GetBlockHashByHeight(610));
            row["Hash"] = hash;
            Assert.True(blocks.Update(row));
            var (ok, why) = await InItsBlock();
            Assert.True(ok, why);
            Assert.Null(BlockchainData.GetBlockHashByHeight(9_999));                                                    // no such block: an answer
        }

        /// <summary>
        /// Nor does a node that does not hold the block a vote is for, or holds the justified checkpoint it goes out from without its hash. A
        /// checkpoint that is not justified, or that is another chain's, is an answer as before.
        /// </summary>
        [Theory]
        [InlineData("the block a vote is for is not held", null)]
        [InlineData("the source's hash is missing", null)]
        [InlineData("the source's hash is empty", null)]
        [InlineData("the source is not justified", "not a justified checkpoint")]
        [InlineData("the source has another hash", "not a justified checkpoint")]
        [InlineData("the target has another hash", "not this chain's checkpoint")]
        public async Task VotesJudgedByRowsThisNodeLacks_GetNoVerdict(string damage, string? refusedFor)
        {
            await ApplyThrough(621);
            Globals.BitcoinAttestationRecordHeight = 1;
            var votes = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(_seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray()));
            Task<(bool, string)> InItsBlock() => TransactionValidatorService.VerifyTX(votes, blockVerify: true, blockHeight: 622, blockTimestamp: TimeUtil.GetTime());
            var blocks = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);
            var checkpoints = DbContext.DB_BtcAttest.GetCollection(Finality.CheckpointsCollection);
            var (block, source) = (blocks.FindOne(Query.EQ("Height", 610)), checkpoints.FindById(60L));
            var (hash, sourceHash) = (block["Hash"], source["Hash"]);
            switch (damage)
            {
                case "the block a vote is for is not held": Assert.True(blocks.Delete(block["_id"])); break;
                case "the source's hash is missing": source["Hash"] = BsonValue.Null; break;
                case "the source's hash is empty": source["Hash"] = ""; break;
                case "the source is not justified": source["Justified"] = false; source["Hash"] = ""; break;
                case "the source has another hash": source["Hash"] = Hex(7); break;
                default: block["Hash"] = Hex(7); Assert.True(blocks.Update(block)); break;
            }
            Assert.True(checkpoints.Update(source));
            if (refusedFor == null) await Assert.ThrowsAsync<NodeStateFaultException>(InItsBlock);
            else
            {
                var (taken, reason) = await InItsBlock();
                Assert.False(taken);
                Assert.Contains(refusedFor, reason);
            }
            (block["Hash"], source["Hash"], source["Justified"]) = (hash, sourceHash, true);
            blocks.Upsert(block);
            Assert.True(checkpoints.Update(source));
            var (ok, why) = await InItsBlock();
            Assert.True(ok, why);
        }

        /// <summary>
        /// The sender of a vote chooses its epochs. One no node can hold the block of, also one whose height is past what a number holds, is refused
        /// by every node: only a block below the one judged can be missing on this node alone.
        /// </summary>
        [Theory]
        [InlineData(62, "too near")]
        [InlineData(63, "too near")]
        [InlineData(1_000_000, "too near")]
        [InlineData(922_337_203_685_477_580, "not this chain's checkpoint")]                                             // the last whose height is a number, and
        [InlineData(922_337_203_685_477_581, "not this chain's checkpoint")]                                             // the first whose height is not
        [InlineData(999_999_999_999_999_999, "not this chain's checkpoint")]
        public async Task AVoteForAnEpochNoNodeHolds_IsRefused(long target, string refusedFor)
        {
            await ApplyThrough(621);
            Globals.BitcoinAttestationRecordHeight = 1;
            foreach (var source in new[] { 60, target - 1 })
            {
                var votes = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(new[] { Vote(_seats[0], source, target, Hex(8), Hex(9)) }));
                var (taken, why) = await TransactionValidatorService.VerifyTX(votes, blockVerify: true, blockHeight: 622, blockTimestamp: TimeUtil.GetTime());
                Assert.False(taken);
                Assert.Contains(refusedFor, why);
            }
        }

        /// <summary>
        /// The length of a vote's signature is looked at where a transaction is let in, not where a block is judged: every node, of this release
        /// or an earlier one, refuses such a vote there for the same reason, that the signature is not the voter's.
        /// </summary>
        [Fact]
        public async Task ASignatureTooLongToBeOne_IsRefusedInABlock_AsTheVotersIsNot()
        {
            await ApplyThrough(621);
            Globals.BitcoinAttestationRecordHeight = 1;
            var votes = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(new[] { new FinalityVotePool.Received(Vote(_seats[0], 60, 61).Vote, TooLong) }));
            var (ok, why) = await TransactionValidatorService.VerifyTX(votes, blockVerify: true, blockHeight: 622, blockTimestamp: TimeUtil.GetTime());
            Assert.False(ok);
            Assert.Contains("the signature is not the voter's", why);
            Assert.DoesNotContain("too long", why);
            (ok, why) = await TransactionValidatorService.VerifyTX(votes);
            Assert.False(ok);
            Assert.Contains("too long", why);
        }

        /// <summary>
        /// Whether the committee keeps votes out of blocks, asked by every probe of the tip. With no vote held for a newer checkpoint not
        /// one seat is read; with a vote held the voters are read once for the tip; asked again nothing is.
        /// </summary>
        [Theory]
        [InlineData(4, false)]
        [InlineData(512, false)]
        [InlineData(4, true)]
        [InlineData(512, true)]
        public async Task WhetherTheCommitteeCensors_IsReadOnceForATip_HoweverManySeats(int seats, bool voteHeld)
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                Finality.ResetCensorshipForTests();
                await ApplyThrough(661);
                Grown(seats, 1);
                CheckpointRows.Update(new FinalityCheckpointRow { Epoch = 60, Hash = Hex(600), Justified = true, JustifiedBySource = 60, Final = true });
                Assert.Equal(seats, Finality.VotersFor(60).Count);
                if (voteHeld) Hold(Vote(_seats[0], 60, 65));
                var (reads, blocks) = (BridgeStoreReads.OpenAttestation(), BridgeStoreReads.OpenBlocks());
                List<BridgeStoreReads.Read> ofBlocks = null!;
                List<BridgeStoreReads.Read> Asked() => reads.During(() => ofBlocks = blocks.During(() => Assert.Null(Finality.CommitteeCensorsVotes(661))));
                var first = Asked();
                if (voteHeld) Assert.InRange(first.Count(r => r.Collection == ValidatorSeats.Collection), seats, seats + 1);
                else Assert.DoesNotContain(first, r => r.Collection == ValidatorSeats.Collection);
                Assert.Equal(voteHeld ? 1 : 0, ofBlocks.Count);
                Assert.All(ofBlocks, b => Assert.Equal("Hash,Height", b.Fields));
                for (var again = 0; again < 3; again++)
                {
                    Assert.Empty(Asked());
                    Assert.Empty(ofBlocks);
                }
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        [Fact]
        public void TheNewestCheckpoints_AreOneRowEach_HoweverManyThereAre()
        {
            Grown(4, 3_000);
            var reads = BridgeStoreReads.OpenAttestation();
            var final = reads.During(() => Assert.Equal(3_058, Finality.LastFinal()!.Epoch));
            AssertFewReads(final, 1, "the newest final checkpoint");
            var justified = reads.During(() => Assert.Equal(3_059, Finality.LastJustified()!.Epoch));
            Assert.True(justified.Sum(r => r.Records) == 1 && justified.All(r => !r.Filtered), string.Join("; ", justified));
        }

        /// <summary>The index follows the rows: a checkpoint made final, taken back by a rollback, removed, or there before the index was.</summary>
        [Fact]
        public void OneVoterAsked_IsTheSameAnswer_AsTheWholeListOfVoters()
        {
            var prior = Globals.FinalityEnforceHeight;
            var random = new Random(1065);
            try
            {
                CheckpointRows.DropIndex(Finality.FinalNewestIndexName);
                foreach (var change in new[] { 500, 700, 900 })
                    SetRows.Upsert(new SeatSetRow { ChangePointHeight = change, Members = _seats.Where(_ => random.Next(4) > 0).Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList() });
                Globals.SeatChangePointBlocks = 200;
                var addresses = _seats.Select(s => s.Address).Append(NewSeat().Address).Append("").ToList();
                var (voters, others) = (0, 0);
                for (var round = 0; round < 60; round++)
                {
                    if (round == 10) Finality.EnsureIndexes(DbContext.DB_BtcAttest);              // the first ten without the index
                    for (var i = 0; i < 6; i++)
                    {
                        var epoch = random.Next(50, 110);
                        if (random.Next(4) == 0) CheckpointRows.Delete(epoch);
                        else CheckpointRows.Upsert(new FinalityCheckpointRow { Epoch = epoch, Hash = Hex(epoch * 10), Justified = random.Next(5) > 0, Final = random.Next(2) == 0 });
                    }
                    foreach (var s in _seats)
                        if (random.Next(5) == 0) RowsOfSeats.Delete(s.Address);
                        else RowsOfSeats.Upsert(new ValidatorSeatRow { Address = s.Address, State = (SeatState)random.Next(4), EnteredAtHeight = 500 });
                    Globals.FinalityEnforceHeight = random.Next(2) == 0 ? 600 : long.MaxValue;

                    var rows = CheckpointRows.FindAll().ToList();
                    Assert.Equal(rows.Where(r => r.Final).Select(r => (long?)r.Epoch).Max(), Finality.LastFinal()?.Epoch);
                    Assert.Equal(rows.Where(r => r.Justified).Select(r => (long?)r.Epoch).Max(), Finality.LastJustified()?.Epoch);
                    foreach (var source in new long[] { 0, 49, 50, 60, 75, 90, 109, 110, 999_999_999_999_999_999 })
                    {
                        var final = rows.Where(r => r.Final && r.Epoch <= source).Select(r => (long?)r.Epoch).Max();
                        var expected = (final == null ? null : ValidatorSeats.SetForCheckpoint(final.Value * 10)?.Members ?? new List<string>()) ?? new List<string>();
                        if (Globals.FinalityEnforceHeight == 600)
                            expected = expected.Where(a => ValidatorSeats.Row(a) is not { State: SeatState.Suspended or SeatState.Out }).ToList();
                        Assert.Equal(expected, Finality.VotersFor(source));
                        foreach (var a in addresses)
                        {
                            Assert.Equal(expected.Contains(a), Finality.IsVoterOf(a, source));
                            if (expected.Contains(a)) voters++; else others++;
                        }
                    }
                }
                Assert.True(voters > 300 && others > 300, $"{voters} voters, {others} others");
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }
    }
}
