using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block takes at most 1 MB of the mempool, by rating and then by a timestamp the sender chooses. The priority lane
    /// (the Bitcoin report or rewind, vault re-keys, validator heartbeats and registrations, reserve Recover()) is taken
    /// first in its own 1 MB, one per sender, and the per-block transaction cap counts it first.
    /// </summary>
    [Collection("DbContextSequential")]
    public class HeartbeatBlockSpaceTests : BtcAttestTestBase
    {
        public HeartbeatBlockSpaceTests() : base(realMainnetRules: false) { }

        /// <summary>A heartbeat built and pooled as VBTCValidatorHeartbeatService.SendHeartbeatTransaction does.</summary>
        private static Transaction Heartbeat(V v)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = v.Address,
                ToAddress = v.Address,
                Amount = 0.0M,
                Fee = 0.0M,
                Nonce = StateData.GetSpecificAccountStateTrei(v.Address)!.Nonce,
                TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT,
                Data = JsonConvert.SerializeObject(new
                {
                    ValidatorAddress = v.Address,
                    IPAddress = "52.1.2.3",
                    FrostPublicKey = v.Pub,
                    ReactivationBlockHeight = Globals.LastBlock.Height,
                    PreviousIPAddress = "",
                    IsS3C = false,
                    Signature = SignatureService.CreateSignature(v.Address, v.Key, v.Pub),
                }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
            return tx;
        }

        [Theory]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_REGISTER)]
        public void TheProposalChecksTheValidatorBalanceBeforeTheFullCheck(TransactionType type)
        {
            foreach (var validator in new[] { Unfunded, Signers[0] })
            {
                var tx = Heartbeat(validator);
                tx.TransactionType = type;
                tx.Build();
                try
                {
                    var reason = new ProposalPrecheck(Globals.LastBlock.Height + 1).DeadReason(tx);
                    if (validator.Address == Unfunded.Address) Assert.Contains("validator balance", reason);
                    else Assert.Null(reason);
                }
                finally { CandidateFacts.Forget(tx.Hash); }
            }
        }

        [Fact]
        public async Task AHeartbeat_IsInTheBlock_WhenThePoolHoldsOverAMegabyteOfEarlierDatedTransfers()
        {
            await Start();
            var pool = TransactionData.GetPool();

            // Free vBTC transfers dated half an hour back (the rating a heartbeat has, and earlier) filling the block's 1 MB
            // to within less than a heartbeat, as a flood of small transfers does; more of them wait behind.
            Transaction Filler(int i, int dataChars) => new()
            {
                Hash = $"filler-{i}-{Guid.NewGuid():N}", Timestamp = TimeUtil.GetTime() - 1800 + i, FromAddress = Minter.Address,
                ToAddress = Signers[1].Address, Nonce = i, TransactionType = TransactionType.VBTC_V2_TRANSFER,
                TransactionRating = TransactionRating.A, Signature = "x", Data = new string('a', dataChars),
            };
            static long SizeOf(Transaction t) => JsonConvert.SerializeObject(t).Length; // as SizeMempoolDown measures
            for (var i = 0; i < 25; i++)
                pool.InsertSafe(Filler(i, 40_000));
            var last = Filler(25, 0);
            pool.InsertSafe(last);
            const long Full = 1_053_700; // the cut keeps a set while its size rounds to 1.00 MB
            last.Data = new string('a', (int)(Full - pool.FindAll().Sum(SizeOf)));
            pool.UpdateSafe(last);
            Assert.InRange(pool.FindAll().Sum(SizeOf), Full - 50, Full);
            for (var i = 26; i < 40; i++)
                pool.InsertSafe(Filler(i, 800));

            var heartbeat = Heartbeat(Signers[0]);
            var (ok, why) = await TransactionValidatorService.VerifyTX(heartbeat);
            Assert.True(ok, why);
            heartbeat.TransactionRating = await TransactionRatingService.GetTransactionRating(heartbeat);
            Assert.Equal(TransactionRating.A, heartbeat.TransactionRating);
            await TransactionData.AddToPool(heartbeat);

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Contains(chosen, t => t.Hash == heartbeat.Hash);
            var (inBlock, inBlockWhy) = await Verify(chosen.Single(t => t.Hash == heartbeat.Hash), Globals.LastBlock.Height + 1);
            Assert.True(inBlock, inBlockWhy);
        }

        private static Transaction Tx(string hash, string from, long timestamp, TransactionType type, int dataChars, string? function = null) => new()
        {
            Hash = hash, FromAddress = from, Timestamp = timestamp, TransactionType = type, TransactionRating = TransactionRating.A,
            Data = function == null ? new string('d', dataChars) : JsonConvert.SerializeObject(new { Function = function, Pad = new string('d', dataChars) }),
        };

        public static IEnumerable<object[]> PriorityKinds()
        {
            foreach (var kind in Enum.GetValues<TransactionType>().Distinct())
            {
                if (kind == TransactionType.RESERVE) continue;
                if (MempoolSizeUtility.PriorityKind(new Transaction { TransactionType = kind }))
                    yield return new object[] { kind };
            }
        }

        [Theory]
        [MemberData(nameof(PriorityKinds))]
        public void EachPriorityKindLeavesChecksTimeAndRoomForRecoveryInBothPasses(TransactionType kind)
        {
            const MempoolSizeUtility.Lane lane = MempoolSizeUtility.Lane.Priority;
            var row = new Transaction { TransactionType = kind };
            var recovery = Tx("recovery", "xRBX1", 1, TransactionType.RESERVE, 10, "Recover()");
            Assert.True(MempoolSizeUtility.AheadOfRecovers(row));
            Assert.False(MempoolSizeUtility.AheadOfRecovers(recovery));
            var before = MempoolSizeUtility.TakenBeforeTheParts(row);
            foreach (var own in new[] { true, false })
            {
                long Available(long total) => own ? MempoolSizeUtility.PartOf(total, lane) : total;
                var checks = new MempoolSizeUtility.LaneBudget();
                for (var i = 0; i < Available(MempoolSizeUtility.MaxCandidatesCheckedPerBlock) / 2; i++)
                {
                    Assert.False(checks.AheadShareSpent(own));
                    checks.LookedAt(lane);
                    checks.Checked(lane);
                    checks.TookAhead(0, checkedInFull: true);
                }
                Assert.True(checks.AheadShareSpent(own));
                Assert.False(checks.Spent(lane, own));

                foreach (var cost in new[] { 10, 20 }) // the same work at half speed
                {
                    var time = new MempoolSizeUtility.LaneBudget();
                    time.TookBeforeTheLanes(MempoolSizeUtility.ProposalTimeMs / 2);
                    var remaining = Available(MempoolSizeUtility.ProposalTimeMs) / 2;
                    for (int i = 0; i < remaining && !time.AheadShareSpent(own); i++)
                    {
                        // Include both a precheck on its own and time spent in the full check.
                        time.TookWithoutACheck(lane, cost);
                        time.TookAhead(cost, checkedInFull: false);
                        time.Took(lane, cost);
                        time.TookAhead(cost, checkedInFull: true);
                    }
                    Assert.True(time.AheadShareSpent(own));
                    Assert.False(time.Spent(lane, own));
                }

                var space = new MempoolSizeUtility.LaneBudget();
                const int size = 4096;
                Assert.True(space.HasRoom(lane, size, own, before, aheadOfRecovers: true));
                while (space.HasRoom(lane, size, own, before, aheadOfRecovers: true))
                    space.Add(lane, size, before, aheadOfRecovers: true);
                Assert.True(space.HasRoom(lane, 8 * 1024, own));
            }
        }

        [Theory]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_REGISTER)]
        public void ValidatorsShareTheirPartWithBurnsAndCasterWork(TransactionType validator)
        {
            const MempoolSizeUtility.Lane lane = MempoolSizeUtility.Lane.Priority;
            var validators = Enumerable.Range(0, 20).Select(i => Tx("v" + i, "validator" + i, i, validator, 12_000)).ToList();
            var recover = Tx("recovery", "xRBXowner", 25, TransactionType.RESERVE, 8_000, "Recover()");
            var burn = Tx("burn", BtcAttestRules.SystemAddress, 30, TransactionType.VBTC_V2_BURN_ATTESTATION, 90_000);
            var bridge = Tx("bridge", "caster", 31, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, 20_000);

            List<Transaction> OwnPart(params Transaction[] waiting)
            {
                var cut = new MempoolSizeUtility.BlockCut(validators.Append(recover).Concat(waiting).ToList(), "tip");
                var budget = new MempoolSizeUtility.LaneBudget();
                var selected = new List<Transaction>();
                foreach (var tx in cut.Order(lane))
                {
                    var ahead = MempoolSizeUtility.AheadOfRecovers(tx);
                    if (!budget.HasRoom(lane, cut.SizeOf(tx), ownPart: true, aheadOfRecovers: ahead)) continue;
                    selected.Add(tx);
                    budget.Add(lane, cut.SizeOf(tx), aheadOfRecovers: ahead);
                }
                return selected;
            }

            var mixed = OwnPart(burn, bridge);
            Assert.Contains(burn, mixed);
            Assert.Contains(bridge, mixed);
            Assert.Contains(validators[0], mixed);
            Assert.Contains(recover, mixed);
            var alone = OwnPart();
            Assert.Equal(validators.Take(alone.Count - 1).Append(recover), alone);
            var room = MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, lane) * 3 / 4;
            var used = alone.Where(t => t != recover).Sum(MempoolSizeUtility.CandidateBytes);
            Assert.InRange(used, room - MempoolSizeUtility.CandidateBytes(validators[alone.Count - 1]) + 1, room);
        }

        [Fact]
        public void ExitControlsAndBridgeWorkTakeOneTurnEachWithRecoveries()
        {
            var pool = new List<Transaction>();
            for (var i = 0; i < 3; i++)
            {
                pool.Add(Tx("control" + i, BtcAttestRules.SystemAddress, i, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, 20));
                pool.Add(Tx("bridge" + i, "caster" + i, i, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, 20));
                pool.Add(Tx("recover" + i, "xRBX" + i, i, TransactionType.RESERVE, 20, "Recover()"));
            }
            var cut = new MempoolSizeUtility.BlockCut(pool, "tip");
            var expected = new[] { TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, TransactionType.RESERVE };
            Assert.Equal(Enumerable.Repeat(expected, 3).SelectMany(x => x), cut.Order(MempoolSizeUtility.Lane.Priority).Select(t => t.TransactionType));
            Assert.Equal(pool.Count, cut.First().Count);
        }

        [Theory]
        [InlineData(250)]
        [InlineData(500)]
        public async Task ARecoveryGetsItsTurnWhileValidatorChecksStillHaveWork(int checkMs)
        {
            await Start();
            var prior = (Globals.ReserveRecoverRulesHeight, TransactionData.ProposalMilliseconds,
                TransactionData.FullCheckingForTests, MempoolSizeUtility.BlockTimeForProposals);
            try
            {
                Globals.ReserveRecoverRulesHeight = 1;
                MempoolSizeUtility.BlockTimeForProposals = () => 12_000;
                var recover = ReserveRecoverBlockRoomTests.RecoveryAndPayment().Recovery;
                var validators = Signers.Select(Heartbeat).ToList();
                foreach (var tx in validators.Append(recover))
                {
                    tx.TransactionRating = TransactionRating.A;
                    Assert.NotNull(TransactionData.GetPool().InsertSafe(tx));
                }
                long clock = 0;
                var checkedRows = new List<string>();
                TransactionData.ProposalMilliseconds = () => clock;
                TransactionData.FullCheckingForTests = tx =>
                {
                    checkedRows.Add(tx.Hash);
                    clock += checkMs;
                };
                var chosen = await TransactionData.ProcessTxPool();
                Assert.Contains(chosen, t => t.Hash == recover.Hash);
                Assert.All(validators, v => Assert.Contains(chosen, t => t.Hash == v.Hash));
                Assert.Equal(500 / checkMs, checkedRows.IndexOf(recover.Hash));
            }
            finally
            {
                (Globals.ReserveRecoverRulesHeight, TransactionData.ProposalMilliseconds,
                    TransactionData.FullCheckingForTests, MempoolSizeUtility.BlockTimeForProposals) = prior;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        [Fact]
        public void TheLane_IsTakenFirst_InItsOrder_AndTheBlockStaysWithinWhatPeersTake()
        {
            // 1.2 MB of transfers dated earlier than everything in the lane, so by time alone they come first.
            var pool = Enumerable.Range(0, 30).Select(i => Tx($"transfer-{i}", $"xT{i}", 10 + i, TransactionType.VBTC_V2_TRANSFER, 40_000)).ToList();
            pool.Add(Tx("recover", "xRBXowner", 900, TransactionType.RESERVE, 20_000, "Recover()"));
            pool.Add(Tx("callback", "xRBXother", 50, TransactionType.RESERVE, 1_000, "CallBack()"));
            pool.Add(Tx("heartbeat", "xVal", 800, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, 1_000));
            pool.Add(Tx("rekey", "BTC_Attestation", 700, TransactionType.VBTC_V2_VAULT_REKEY, 20_000));
            pool.Add(Tx("report", "BTC_Attestation", 600, TransactionType.VBTC_V2_BTC_REPORT, 400_000));

            var sized = MempoolSizeUtility.SizeMempoolDown(pool);

            Assert.Equal(new[] { "report", "rekey", "heartbeat", "recover" }, sized.Take(4).Select(t => t.Hash));
            // The rest fills what the lane left of the same 1 MB, so the block is within the size a peer takes a broadcast
            // block at (1,179,648 characters, P2PClient and NodeDataProcessor); a reserve's CallBack() with this much text is not in the lane.
            Assert.InRange(sized.Sum(t => JsonConvert.SerializeObject(t).Length), 1_000_000, 1_053_818);
            Assert.True(sized.Skip(4).Any());
            Assert.False(MempoolSizeUtility.InPriorityLane(pool.Single(t => t.Hash == "callback")));
        }

        /// <summary>
        /// Finality votes are in the lane, every transaction of them: more than a megabyte of transfers dated earlier does not keep them
        /// out of the block, and a checkpoint's votes are due within the next.
        /// </summary>
        [Fact]
        public void FinalityVotes_AreInTheLane_AheadOfEarlierDatedTransfers()
        {
            var pool = Enumerable.Range(0, 30).Select(i => Tx($"transfer-{i}", $"xT{i}", 10 + i, TransactionType.VBTC_V2_TRANSFER, 40_000)).ToList();
            foreach (var part in new[] { "a", "b" })
            {
                var votes = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, new string(part[0], 30_000), 900);
                (votes.Hash, votes.TransactionRating) = ("votes-" + part, TransactionRating.A);
                pool.Add(votes);
            }

            var sized = MempoolSizeUtility.SizeMempoolDown(pool);

            Assert.Equal(new[] { "votes-a", "votes-b" }, sized.Take(2).Select(t => t.Hash).OrderBy(h => h));
        }

        /// <summary>
        /// The casters' bridge transactions are in the lane: a megabyte of transfers dated earlier does not keep a pool unlock,
        /// an exit to Bitcoin, its completion or failure, or a burn refund out of the block. A user's bridge lock is not.
        /// </summary>
        [Fact]
        public void TheCastersBridgeTransactions_AreInTheLane_AheadOfEarlierDatedTransfers()
        {
            var pool = Enumerable.Range(0, 30).Select(i => Tx($"transfer-{i}", $"xT{i}", 10 + i, TransactionType.VBTC_V2_TRANSFER, 40_000)).ToList();
            var bridge = new[]
            {
                TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE,
                TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND,
            };
            for (var i = 0; i < bridge.Length; i++)
                pool.Add(Tx($"bridge-{i}", $"xCaster{i}", 900 + i, bridge[i], 1_000));
            pool.Add(Tx("lock", "xHolder", 950, TransactionType.VBTC_V2_BRIDGE_LOCK, 1_000));

            var sized = MempoolSizeUtility.SizeMempoolDown(pool);

            var lane = sized.TakeWhile(MempoolSizeUtility.InPriorityLane).Select(t => t.Hash).ToList();
            Assert.Equal(Enumerable.Range(0, bridge.Length).Select(i => $"bridge-{i}"), lane.OrderBy(h => h, StringComparer.Ordinal)); // they take turns by vault
            Assert.False(MempoolSizeUtility.InPriorityLane(pool.Single(t => t.Hash == "lock"))); // it takes its turn by rating and time
        }

        [Fact]
        public void TheLane_TakesOnePerSender_AndNoMoreThanItsSpace_TheRestWaitsInThePool()
        {
            var pool = new List<Transaction>
            {
                Tx("hb-early", "xVal", 100, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, 1_000),
                Tx("hb-later", "xVal", 200, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, 1_000),
                Tx("register", "xVal", 150, TransactionType.VBTC_V2_VALIDATOR_REGISTER, 1_000),
                Tx("report", "BTC_Attestation", 300, TransactionType.VBTC_V2_BTC_REPORT, 400_000),
            };
            // Many reserves' Recover() calls, more than the lane holds: they come after the report and the heartbeat.
            pool.AddRange(Enumerable.Range(0, 60).Select(i => Tx($"recover-{i}", $"xRBX{i}", 10 + i, TransactionType.RESERVE, 29_000, "Recover()")));
            pool.Add(Tx("recover-again", "xRBX0", 5, TransactionType.RESERVE, 29_000, "Recover()"));
            pool.Add(Tx("transfer", "xT", 1, TransactionType.VBTC_V2_TRANSFER, 1_000)); // the oldest, of another lane

            var cut = new MempoolSizeUtility.BlockCut(pool);
            var lane = cut.Order(MempoolSizeUtility.Lane.Priority).ToList();
            var sized = cut.First();

            Assert.Equal("report", lane[0].Hash);
            Assert.Equal("hb-early", lane[1].Hash); // one of the validator's heartbeat and registration
            Assert.Single(lane, t => t.FromAddress == "xVal");
            Assert.Single(lane, t => t.FromAddress == "xRBX0");
            Assert.Contains(sized, t => t.Hash == "report");
            Assert.Contains(sized, t => t.Hash == "hb-early");
            Assert.InRange(sized.Sum(t => JsonConvert.SerializeObject(t).Length), 0, 1_053_818);
            Assert.True(sized.Count(t => t.TransactionType == TransactionType.RESERVE) < 60);
            // What the lane holds one place a sender of is not dropped: it is among the rest.
            Assert.Contains(cut.Order(MempoolSizeUtility.Lane.Rest), t => t.Hash == "hb-later");
            Assert.Contains(cut.Order(MempoolSizeUtility.Lane.Rest), t => t.Hash == "register");
        }

        [Fact]
        public void TheTransactionCap_KeepsTheLane_AndCutsASendersLaterTransactionsWithItsFirst()
        {
            var priorCapHeight = Globals.BlockTransactionCapHeight;
            Globals.BlockTransactionCapHeight = 0;
            try
            {
                // In validation order (sender, then nonce): the validator sorts after the 3,100 senders of transfers.
                var txs = Enumerable.Range(0, 3_100).Select(i => Tx($"t-{i:D4}", $"xA{i:D4}", i, TransactionType.TX, 10)).ToList();
                txs.Add(Tx("t-z1", "xZZ", 1, TransactionType.TX, 10));
                txs.Add(Tx("hb", "xZZ", 2, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, 10));
                txs.Add(Tx("hb-other", "xZZother", 2, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, 10));

                var kept = LedgerIntegrityRules.WithinTransactionCap(txs, 1, 1);

                Assert.InRange(kept.Count, Globals.MaxTransactionsPerBlock - 3, Globals.MaxTransactionsPerBlock - 1);
                Assert.Contains(kept, t => t.Hash == "hb-other");
                // xZZ's transfer is past the cap, so its heartbeat after it goes too: no sender is left with a gap.
                Assert.DoesNotContain(kept, t => t.FromAddress == "xZZ");
                Assert.Equal(kept.Select(t => t.Hash), txs.Where(t => kept.Contains(t)).Select(t => t.Hash)); // order kept
            }
            finally
            {
                Globals.BlockTransactionCapHeight = priorCapHeight;
            }
        }
    }
}
