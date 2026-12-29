using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Some rules measure from when an earlier block was made. Each such look-up reads that block's time and not its transactions,
    /// and answers as it did when it read the whole block: also where the block is not held, and where its stored time is missing or
    /// no number. For an update of a shop, whose shop it is comes first.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockTimeLookUpTests : BtcAttestTestBase
    {
        private const long At = 50;
        private const long Tip = 101;
        private const string Uid = "shop-1";
        private const string TwiceInTwelveHours = "more than 1 time in 12 hours";
        private const string NotTheOwner = "You must be the valid owner of this shop.";

        private readonly (long, long, bool, string?) _prior = (Globals.BridgeVotesBoundToAttemptHeight, Globals.VreeActivationHeight, Globals.IsChainSynced, Globals.ValidatorAddress);
        private readonly long _now = TimeUtil.GetTime();
        /// <summary>The time of the block at <see cref="At"/>.</summary>
        private readonly long _time;

        public BlockTimeLookUpTests() : base(realMainnetRules: false)
        {
            _time = _now - 100_000;
            Globals.LastBlock = new VfxBlock { Height = Tip, Hash = "the-tip", Timestamp = _now, Transactions = new List<VfxTx>() };
            VreeElection.ForgetArrivalsFrom(0);
        }

        public override void Dispose()
        {
            (Globals.BridgeVotesBoundToAttemptHeight, Globals.VreeActivationHeight, Globals.IsChainSynced, Globals.ValidatorAddress) = _prior;
            base.Dispose();
        }

        /// <summary>A block in the place of any other at its height, with <paramref name="transactions"/> transactions.</summary>
        private static void Store(long height, long time, int transactions)
        {
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == height);
            BlockchainData.GetBlocks().Insert(new VfxBlock
            {
                Height = height, Timestamp = time, Hash = $"h{height}", PrevHash = $"h{height - 1}", Validator = "v", ChainRefId = "c", Transactions = Enumerable.Range(0, transactions)
                    .Select(i => new VfxTx { Hash = $"t{i}", FromAddress = "a", ToAddress = "b", Amount = 1, Data = new string('x', 500) }).ToList(),
            });
        }

        // ── Updates of a shop ───────────────────────────────────────────────────────────────────

        /// <summary>A shop of <see cref="BtcAttestTestBase.Minter"/>'s, last updated in the block at <paramref name="height"/>; <paramref name="stamped"/> is the time on its own row.</summary>
        private void ShopUpdatedIn(long height, long stamped)
        {
            DecShop.DecShopTreiDb()!.DeleteAll();
            DecShop.DecShopTreiDb()!.InsertSafe(new DecShop
            {
                UniqueId = Uid, Name = "n", DecShopURL = "vfx://a-shop", Description = "d", OwnerAddress = Minter.Address, IP = "10.0.0.1", LatestBlockHeight = height, UpdateTimestamp = stamped,
            });
        }

        private static VfxTx Update(V sender, decimal pays)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = "DecShop_Base", Amount = pays, Fee = 0, Nonce = 0, TransactionType = TransactionType.DSTR,
                Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = "DecShopUpdate()", DecShop = new DecShop { UniqueId = Uid, Name = "n2", DecShopURL = "vfx://a-shop", Description = "d2", OwnerAddress = sender.Address, IP = "10.0.0.1" } }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        /// <summary>The verdict of a block (which has a time of its own), or of a node that is sent the transaction.</summary>
        private async Task<(bool Ok, string Why)> Judged(VfxTx tx, bool inABlock)
        {
            var (ok, why) = inABlock
                ? await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, Tip + 1, _now)
                : await TransactionValidatorService.VerifyTX(tx);
            return (ok, why);
        }

        /// <summary>
        /// The wait between two updates is measured from the block of the last one, as before; where this node does not hold that block,
        /// from the time on the shop's row. Nobody but the owner updates it, whatever they pay.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AShopUpdate_IsJudgedByTheTimeOfTheBlockOfTheLastOne(bool inABlock)
        {
            var (lately, longAgo) = (_now - 1_000, _now - 50_000); // twelve hours are 43,200 seconds
            async Task Is(string? refusal, V sender, decimal pays)
            {
                var (ok, why) = await Judged(Update(sender, pays), inABlock);
                Assert.Equal((refusal == null, true), (ok, why.Contains(refusal ?? "", StringComparison.Ordinal)));
            }

            foreach (var (block, stamped, wait) in new[] { ((long?)lately, longAgo, true), (longAgo, lately, false), (null, lately, true), (null, longAgo, false) })
            {
                BlockchainData.GetBlocks().DeleteMany(b => b.Height == At);
                if (block is { } time) Store(At, time, 1);
                ShopUpdatedIn(At, stamped);
                await Is(wait ? TwiceInTwelveHours : null, Minter, 0.1M);
                await Is(null, Minter, 1.0M);                    // paid for, it need not wait
                await Is(NotTheOwner, Signers[0], 1.0M);
            }
        }

        /// <summary>
        /// The last update of a shop stands in a full block. Another update, the owner's or anybody else's, is judged without that block's
        /// transactions, by a block and by a node that is sent it; one that is not the owner's without the block at all.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ShopUpdatesAfterAFullBlock_ReadNoWholeBlock(bool inABlock)
        {
            Store(At, _now - 1_000, 2_000);
            ShopUpdatedIn(At, _now - 50_000);
            var reads = BridgeStoreReads.OpenBlocks();
            async Task<List<BridgeStoreReads.Read>> Of(VfxTx update, string? refusal) => await reads.DuringAsync(async () =>
            {
                var (ok, why) = await Judged(update, inABlock);
                Assert.True((refusal == null) == ok && why.Contains(refusal ?? "", StringComparison.Ordinal), why);
            });

            foreach (var (pays, refusal) in new[] { (1.0M, null), (0.1M, TwiceInTwelveHours) })
                Assert.Empty(Whole(await Of(Update(Minter, pays), refusal)));
            foreach (var pays in new[] { 1.0M, 0.1M }) // the same reason whatever a stranger pays: whose shop it is comes first
                Assert.DoesNotContain(await Of(Update(Signers[0], pays), NotTheOwner), r => r.Mode.StartsWith("INDEX SEEK(Height", StringComparison.Ordinal));
        }

        private static List<string> Whole(IEnumerable<BridgeStoreReads.Read> reads) => reads.Where(r => r.Records > 0 && r.Fields == "$").Select(r => r.ToString()).ToList();

        // ── The other look-ups ──────────────────────────────────────────────────────────────────

        /// <summary>Blocks from the first to the tip, ten seconds apart; the one at <see cref="At"/> is full, and its row has another time, none, or is not there.</summary>
        private void Chain(string how)
        {
            if (how == "held")
                for (long h = 0; h <= Tip; h++)
                    Store(h, _time + (h - At) * 10, h == At ? 2_000 : 0);
            else Store(At, _time, 2_000);
            if (how == "none") { BlockchainData.GetBlocks().DeleteMany(b => b.Height == At); return; }
            var blocks = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);
            var row = blocks.FindOne(DbQuery.EQ("Height", At));
            switch (how)
            {
                case "later": row["Timestamp"] = _time + 5; break;
                case "much earlier": row["Timestamp"] = _time - 5_000; break;
                case "missing": row.Remove("Timestamp"); break;
                case "text": row["Timestamp"] = "noon"; break;
            }
            Assert.True(blocks.Update(row));
        }

        /// <summary>The election of a new committee at <paramref name="effective"/>, unsigned.</summary>
        private static CasterMembershipRecord ElectionAt(long effective) => new()
        {
            RecordSeq = 900, EffectiveFromHeight = effective, ChangeType = VreeElection.EmergencyElectionChangeType, RecordHash = "made-up", Rung = 0, Casters = new List<CasterInfo>(),
        };

        /// <summary>Each look-up, set up for the block at <see cref="At"/>: what it answers, as text; times as seconds after that block's.</summary>
        private Func<string?> LookUp(string name)
        {
            string? After(long? time) => time is { } t ? t == 0 ? "0" : (t - _time).ToString() : null;
            Func<string?> Election(long effective)
            {
                Globals.VreeActivationHeight = 1;
                return () =>
                {
                    var refusal = VreeElection.NeverOpenedRefusal(ElectionAt(effective), out var openRung, out var undecided);
                    return $"{(refusal == null ? "not refused" : refusal.Contains("does not hold", StringComparison.Ordinal) ? "not held" : "refused")}, {(openRung > 1_000_000 ? "every rung" : $"rung {openRung}")}{(undecided ? ", undecided" : "")}";
                };
            }
            switch (name)
            {
                case "the block the path-audit rules start at":
                    return () => After(BlockchainData.PathAuditRulesBlockTime(At, Tip));
                case "the block of a burn's failed exit":
                    Globals.BridgeVotesBoundToAttemptHeight = 1;
                    VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState { BaseBurnTxHash = "b1", BtcTxHash = VBTCBridgeBtcExitState.FailedMarkerPrefix + "x", ExitVfxHeight = At });
                    var margin = BridgeCasterConsensus.LatestVoteInBlock(0) + 1;
                    return () => BridgeCasterConsensus.AttemptFor("s", "b1", Tip, Tip, null) is var (attempt, refusal) && attempt != null ? After(attempt.NotBefore - margin) : refusal;
                case "the block that opened a payment":
                    Assert.True(VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest { TransactionHash = new string('a', 64), SmartContractUID = "vault", RequestBlockHeight = At }));
                    var share = new FrostValidatorKeyStore { SmartContractUID = "vault", RestoredFromPeersAt = _time + 1 };
                    return () => FrostStartup.RestoredShareRefusal(share, "vault", new string('a', 64)) == null ? "signs" : "does not sign";
                case "the block a signing record was made in":
                    return () => VBTCCancellationVoteService.HeightAtOrBefore(_time, Tip).ToString();
                case "the block a rollback goes back to":
                    ReserveTransactions.GetReserveTransactionsDb().InsertSafe(new ReserveTransactions { Hash = "r", FromAddress = "xRBX", ToAddress = "b", ConfirmTimestamp = _time + 2, ReserveTransactionStatus = ReserveTransactionStatus.Pending });
                    var removed = new[] { new VfxBlock { Height = At + 1, Timestamp = _time + 10, Transactions = new List<VfxTx>() } };
                    return () => BlockRollbackUtility.WhyNotIncremental(removed, At);
                case "the block before an election": return Election(At + 1);
                case "an election's own block": return Election(At);
                case "the block after an election's": return Election(At - 1);
                case "the second block after an election's": return Election(At - 2);
                default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
            }
        }

        private const string Throws = "throws";
        private const string Undecided = "not refused, rung -1, undecided";
        private const string DueAbove = "A delayed reserve payment fell due above block 50.";

        /// <summary>
        /// What each answers for the block held, one there with another time (5 seconds later, 5,000 earlier), one whose stored time is missing
        /// or a text, and none: as they answered when the whole block was read.
        /// </summary>
        public static IEnumerable<object?[]> Answers() => new[]
        {
            new object?[] { "the block the path-audit rules start at", "0", "5", "-5000", "0", Throws, null },
            new object?[] { "the block of a burn's failed exit", "0", "5", "-5000", "0", Throws, $"The block of this burn's earlier exit ({At}) could not be read." },
            new object?[] { "the block that opened a payment", "does not sign", "signs", "does not sign", "does not sign", Throws, "does not sign" },
            new object?[] { "the block a signing record was made in", "50", "49", "50", "50", Throws, "49" },
            new object?[] { "the block a rollback goes back to", DueAbove, null, DueAbove, DueAbove, "Reserve settlements above the target could not be checked.", DueAbove },
            new object?[] { "the block before an election", Undecided, Undecided, "not refused, rung 79", "not refused, every rung", Throws, "not held, rung -1" },
            new object?[] { "an election's own block", Undecided, Undecided, Undecided, Undecided, Throws, "not held, rung -1" },
            new object?[] { "the block after an election's", Undecided, Undecided, Undecided, Undecided, Throws, "not held, rung -1" },
            new object?[] { "the second block after an election's", Undecided, Undecided, Undecided, Undecided, Throws, Undecided },
        };

        [Theory]
        [MemberData(nameof(Answers))]
        public void ALookUpOfABlocksTime_AnswersAsTheWholeBlockDid(string name, string? held, string? later, string? muchEarlier, string? missing, string? text, string? none)
        {
            Chain("held");
            var ask = LookUp(name);
            foreach (var (how, expected) in new[] { ("held", held), ("later", later), ("much earlier", muchEarlier), ("missing", missing), ("text", text), ("none", none) })
            {
                Chain(how);
                string? answer;
                try { answer = ask(); } catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { answer = Throws; }
                Assert.Equal((how, expected), (how, answer));
            }
        }

        [Theory]
        [MemberData(nameof(Answers))]
        public void ALookUpOfABlocksTime_ReadsNoWholeBlock(string name, string? held, string? later, string? muchEarlier, string? missing, string? text, string? none)
        {
            _ = (later, muchEarlier, missing, text, none);
            Chain("held");
            var ask = LookUp(name);
            var before = BlockchainData.WholeBlockReadsForTests;
            for (var i = 0; i < 3; i++) Assert.Equal(held, ask());
            Assert.Equal(before, BlockchainData.WholeBlockReadsForTests);
        }

        /// <summary>
        /// A maintenance hold runs from the time of the block before it: whether one still holds an elector back is judged by that time
        /// alone, for the facts an elector signs by, and as before where the block is not held.
        /// </summary>
        [Fact]
        public void AMaintenanceHold_IsJudgedByTheTimeOfTheBlockBeforeIt_WithoutTheWholeBlock()
        {
            Chain("held");
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(0L, new CasterMembershipRecord
            {
                RecordSeq = 0, EffectiveFromHeight = At + 1, ChangeType = VreeElection.MaintenanceHoldChangeType, HoldSeconds = 1_500, RecordHash = "hold", Casters = new List<CasterInfo>(),
            });
            CasterMembershipStore.InvalidateCache();
            try
            {
                var view = new VreeElection.ElectionView { Epoch = new VreeElection.ElectionEpoch(), Prev = CasterMembershipStore.GetCurrent()!, TipHeight = Tip, TipHash = "the-tip" };
                foreach (var (ago, holds) in new[] { (1_000L, true), (2_000L, false), ((long?)null, false) })
                {
                    if (ago is { } seconds) Store(At, _now - seconds, 2_000); else BlockchainData.GetBlocks().DeleteMany(b => b.Height == At);
                    var before = BlockchainData.WholeBlockReadsForTests;
                    Assert.Equal((ago, holds), (ago, VreeService.FactsFor(view, "xElector").HoldActive));
                    Assert.Equal(before, BlockchainData.WholeBlockReadsForTests);
                }
            }
            finally { CasterMembershipStore.InvalidateCache(); }
        }

        /// <summary>
        /// An election's text for a block this node holds is not refused when that block carries the record: read without the block's
        /// transactions, by the record's hash in either case. A block that carries another record, or none, says nothing for it.
        /// </summary>
        [Fact]
        public void AnElectionItsBlockCarries_IsKnownWithoutTheWholeBlock()
        {
            Chain("held");
            var ask = LookUp("an election's own block");
            var blocks = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);
            foreach (var (carried, expected) in new[] { ("made-up", "not refused, rung -1"), ("MADE-UP", "not refused, rung -1"), ("another", Undecided), (null, Undecided) })
            {
                Store(At, _time, 2_000);
                var row = blocks.FindOne(DbQuery.EQ("Height", At));
                if (carried != null) row["MembershipRecord"] = new BsonDocument { ["RecordSeq"] = 900L, ["RecordHash"] = carried };
                Assert.True(blocks.Update(row));
                Assert.Equal(carried, BlockchainData.GetBlockByHeight(At)!.MembershipRecord?.RecordHash);
                var before = BlockchainData.WholeBlockReadsForTests;
                Assert.Equal((carried, expected), (carried, ask()));
                Assert.Equal(before, BlockchainData.WholeBlockReadsForTests);
            }
        }
    }
}
