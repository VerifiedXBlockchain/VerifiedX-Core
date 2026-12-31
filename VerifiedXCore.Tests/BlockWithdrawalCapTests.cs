using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CoinsInValueOrderHeight a block carries at most BlockWithdrawalCap.MaxWithdrawalsPerBlock vault withdrawals, one
    /// counted for each vault a request draws on and ten for a transaction that reads a withdrawal's coins again. The producer stops where the validator does, leaves no sender with a gap, and
    /// takes every sender's in turn. Block validation itself is driven in BtcAttest12_BridgeExitTests (NewExitsCounted).
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class BlockWithdrawalCapTests : IDisposable
    {
        private const long Gate = 5_000;
        private const int Most = BlockWithdrawalCap.MaxWithdrawalsPerBlock;
        private readonly (long, long) _prior = (Globals.CoinsInValueOrderHeight, Globals.BlockTransactionCapHeight);

        public BlockWithdrawalCapTests() => (Globals.CoinsInValueOrderHeight, Globals.BlockTransactionCapHeight) = (Gate, 0);

        public void Dispose() => (Globals.CoinsInValueOrderHeight, Globals.BlockTransactionCapHeight) = _prior;

        private static int _made;

        private static Transaction Tx(string sender, long nonce, TransactionType type, object? data) => new()
        {
            Hash = $"t{++_made}", FromAddress = sender, ToAddress = sender, Nonce = nonce, TransactionType = type, Data = data == null ? "" : data as string ?? JsonConvert.SerializeObject(data),
        };

        private static Transaction Asks(string sender, long nonce, int vaults = 1) => Tx(sender, nonce, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, vaults == 1
            ? new { Function = "VBTCWithdrawalRequest()", ContractUID = "v:1", Amount = 0.01M }
            : new { Function = "VBTCWithdrawalRequestMultiV2()", Inputs = Enumerable.Range(0, vaults).Select(v => new { SCUID = $"v:{v}", Amount = 0.01M }) });

        private static Transaction Exits(string sender, long nonce, int locks) => Tx(sender, nonce, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC,
            new { Allocations = Enumerable.Range(0, locks).Select(l => new { LockId = $"l{l}", SmartContractUID = "v:1", UnlockAmount = 0.01M }) });

        private static List<Transaction> Produced(IEnumerable<Transaction> pool, long height = Gate)
        {
            var kept = LedgerIntegrityRules.WithinTransactionCap(pool.ToList(), 1, height);
            Assert.False(LedgerIntegrityRules.OverTransactionCap(kept.Prepend(new Transaction { Hash = "coinbase" }).ToList(), height)); // what a producer takes, a validator does
            return kept;
        }

        [Fact]
        public void WhatATransactionCountsFor_IsReadAsTheBlocksApplicationReadsIt()
        {
            Assert.Equal(1, BlockWithdrawalCap.CountOf(Asks("a", 0)));
            Assert.Equal(10, BlockWithdrawalCap.CountOf(Asks("a", 0, 10)));
            Assert.Equal(10, BlockWithdrawalCap.CountOf(Exits("c", 0, 3)));
            Assert.Equal(25, BlockWithdrawalCap.CountOf(Exits("c", 0, 25)));
            foreach (var type in new[] { TransactionType.VBTC_V2_COIN_PIN, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, TransactionType.VBTC_V2_PAYMENT_BOOKED })
                Assert.Equal(10, BlockWithdrawalCap.CountOf(Tx("a", 0, type, new { Inputs = new int[50] })));
            // A list by any form that the application reads as one.
            Transaction Wrapped(Transaction tx, string list)
            {
                var data = Newtonsoft.Json.Linq.JObject.Parse(tx.Data!);
                data[list] = new Newtonsoft.Json.Linq.JObject { ["$values"] = data[list] };
                return Tx("a", 0, tx.TransactionType, data.ToString());
            }
            Assert.Equal(10, BlockWithdrawalCap.CountOf(Wrapped(Asks("a", 0, 10), "Inputs")));
            Assert.Equal(25, BlockWithdrawalCap.CountOf(Wrapped(Exits("c", 0, 25), "Allocations")));
            Assert.Equal(1, BlockWithdrawalCap.CountOf(Tx("a", 0, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, new { Inputs = new int[50] })));

            // Only a request of several vaults has inputs: what one on a single vault carries beside is read by nobody.
            foreach (var function in new object?[] { "VBTCWithdrawalRequest()", "vbtcwithdrawalrequestmultiv2()", "", null, 5, new[] { "VBTCWithdrawalRequestMultiV2()" }, new { F = 1 } })
                Assert.Equal(1, BlockWithdrawalCap.CountOf(Tx("a", 0, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, new { Function = function, ContractUID = "v:1", Amount = 0.01M, Inputs = new int[1_000] })));
            foreach (var unreadable in new object?[] { null, "", "no json", "[1]", "{\"Inputs\":7}", "{\"Inputs\":[]}", "{\"Inputs\":[",
                         "{\"Function\":\"VBTCWithdrawalRequestMultiV2()\",\"Inputs\":{\"$type\":[]}}", "{\"Function\":\"VBTCWithdrawalRequestMultiV2()\",\"Inputs\":[{\"Amount\":\"x\"}]}" })
                Assert.Equal(1, BlockWithdrawalCap.CountOf(Tx("a", 0, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, unreadable)));
            foreach (var type in new[] { TransactionType.TX, TransactionType.VBTC_V2_TRANSFER, TransactionType.NFT_TX, TransactionType.VBTC_V2_BRIDGE_LOCK })
                Assert.Equal(0, BlockWithdrawalCap.CountOf(Tx("a", 0, type, new { Inputs = new[] { 1, 2 } })));
        }

        [Fact]
        public void ABlockOfMoreWithdrawals_IsRefusedFromTheHeight_CountingEveryVault()
        {
            var full = Enumerable.Range(0, Most / 10).Select(i => Asks($"s{i}", 0, 10)).ToList();
            Assert.False(LedgerIntegrityRules.OverTransactionCap(full, Gate));
            Assert.False(LedgerIntegrityRules.OverTransactionCap(full.Append(Tx("a", 0, TransactionType.TX, null)).ToList(), Gate));
            var over = full.Append(Asks("one-more", 0)).ToList();
            Assert.True(LedgerIntegrityRules.OverTransactionCap(over, Gate));
            Assert.False(LedgerIntegrityRules.OverTransactionCap(over, Gate - 1));
            Assert.True(LedgerIntegrityRules.OverTransactionCap(Enumerable.Range(0, Most + 1).Select(i => Asks($"s{i}", 0)).ToList(), Gate));

            // One transaction alone is never too many, whatever it draws on: it would fit no block.
            var large = Exits("caster", 0, Most + 50);
            Assert.False(LedgerIntegrityRules.OverTransactionCap(new List<Transaction> { large }, Gate));
            Assert.True(LedgerIntegrityRules.OverTransactionCap(new List<Transaction> { large, Asks("a", 0) }, Gate));
            Assert.Equal(new[] { large }, Produced(new[] { Asks("a", 0), large, Asks("b", 0) }));
        }

        [Fact]
        public void TheProducer_FillsTheBlockToTheCap_KeepsTheRest_AndLeavesNoSenderWithAGap()
        {
            // In validation order (sender, then nonce), as the producer's last pass leaves it.
            var pool = new List<Transaction>();
            for (var s = 0; s < 40; s++)
                for (var n = 0; n < 40; n++)
                    pool.Add(n % 4 == 3 ? Tx($"s{s:D2}", n, TransactionType.TX, null) : Asks($"s{s:D2}", n, vaults: 1 + (s + n) % 3));
            var others = Enumerable.Range(0, 50).Select(i => Tx($"zz{i:D2}", 0, TransactionType.TX, null)).ToList();
            pool.AddRange(others);

            var kept = Produced(pool);
            Assert.InRange(kept.Sum(BlockWithdrawalCap.CountOf), Most - 2 * 40, Most);
            Assert.All(others, o => Assert.Contains(o, kept));                                         // what asks for no withdrawal is not held back
            Assert.Equal(pool.Where(kept.Contains), kept);                                             // the order kept
            foreach (var sender in pool.GroupBy(t => t.FromAddress))
            {
                var took = kept.Where(t => t.FromAddress == sender.Key).ToList();
                Assert.Equal(sender.Take(took.Count), took);                                           // the first of them, with no gap
                Assert.NotEmpty(took);
            }

            Assert.Same(pool, BlockWithdrawalCap.Within(pool, Gate - 1));                              // below the height, all
            Assert.Same(others, BlockWithdrawalCap.Within(others, Gate));
        }

        /// <summary>
        /// The pool is cut to a block's size once its withdrawals are cut to what a block may carry: those left out take none of
        /// the block's space from the rest of the pool, however old their senders say they are.
        /// </summary>
        [Fact]
        public void WithdrawalsLeftForLaterBlocks_TakeNoneOfTheBlocksSpace()
        {
            var tip = Globals.LastBlock;
            try
            {
                Transaction Rated(Transaction tx, long timestamp) { (tx.TransactionRating, tx.Timestamp) = (TransactionRating.A, timestamp); return tx; }
                var pool = Enumerable.Range(0, 900).Select(i => Rated(Asks($"m{i:D3}", 0, 10), i)).ToList();
                pool[7].Data = pool[7].Data!.TrimEnd('}') + ",\"Note\":\"" + new string('x', 20_000) + "\"}";
                pool.AddRange(Enumerable.Range(0, 600).Select(i => Rated(Tx($"p{i:D3}", 0, TransactionType.TX, new string('p', 1_000)), 10_000 + i)));
                Assert.True(JsonConvert.SerializeObject(pool.Take(900)).Length > 1024 * 1024 / 2);

                Globals.LastBlock = new Block { Height = Gate - 1, Hash = "tip" };
                var chosen = VerifiedXCore.Utilities.MempoolSizeUtility.SizeMempoolDown(pool);
                Assert.Equal(600, chosen.Count(t => t.TransactionType == TransactionType.TX));
                Assert.Equal(Most, chosen.Sum(BlockWithdrawalCap.CountOf));
                Assert.Equal(chosen, LedgerIntegrityRules.WithinTransactionCap(chosen, 1, Gate));               // the same turns: nothing more is left out

                Globals.LastBlock = new Block { Height = Gate - 2, Hash = "tip" };                              // the next block is below the height
                Assert.True(VerifiedXCore.Utilities.MempoolSizeUtility.SizeMempoolDown(pool).Sum(BlockWithdrawalCap.CountOf) > Most);
            }
            finally { Globals.LastBlock = tip; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ARefusedRequest_TakesNeitherAWithdrawalNorItsDataFromTheApprovedRows(bool byData)
        {
            using var contracts = new LiteDB.LiteDatabase(":memory:");
            var prior = (Globals.LastBlock, Globals.WithdrawalEscrowHeight, Data.DbContext.DB_SmartContractStateTrei, BlockWithdrawalCap.DataReadForTests);
            var pool = new List<Transaction>();
            try
            {
                Data.DbContext.DB_SmartContractStateTrei = contracts; // the booking check resolves each vault's name
                Globals.LastBlock = new Block { Height = Gate - 1, Hash = "tip" };
                Globals.WithdrawalEscrowHeight = long.MaxValue; // test selection apart from the ledger debit
                const int chars = 28_000;
                var room = byData ? BlockWithdrawalCap.PoolDataRead / chars : Most / 10;
                for (var i = 0; i <= room; i++)
                {
                    var tx = Asks($"sender{i:D3}", 0, byData ? 1 : 10);
                    if (byData) tx.Data = tx.Data!.PadRight(chars);
                    tx.TransactionRating = TransactionRating.A;
                    tx.Timestamp = Utilities.TimeUtil.GetTime();
                    pool.Add(tx);
                    Data.CandidateFacts.Note(tx);
                }
                // The same draw with every row approved leaves exactly one waiting.
                var first = BlockWithdrawalCap.WithinPool(pool, Gate);
                Assert.Equal(room, first.Count);
                var next = Assert.Single(pool.Except(first));
                var refused = first[0];
                BlockWithdrawalCap.DataReadForTests = 0;
                var cut = new Utilities.MempoolSizeUtility.BlockCut(pool, "tip");
                var offered = cut.Order(Utilities.MempoolSizeUtility.Lane.Rest);
                Assert.Equal(pool.Count, offered.Count);
                var approved = offered.Where(t => t != refused).ToList();
                var kept = Data.TransactionData.ClosingPasses(approved);
                Assert.Contains(next, kept);
                Assert.Equal(room, kept.Count);
                Assert.DoesNotContain(refused, kept);
                Assert.Equal(0, BlockWithdrawalCap.DataReadForTests);

                var full = Data.TransactionData.ClosingPasses(offered.ToList());
                Assert.Equal(first.OrderBy(t => t.Hash), full.OrderBy(t => t.Hash));
                Assert.Equal(0, BlockWithdrawalCap.DataReadForTests);
                Assert.True(full.Sum(t => t.Data!.Length) <= BlockWithdrawalCap.PoolDataRead);
                Assert.False(BlockWithdrawalCap.Over(full, Gate));
            }
            finally
            {
                foreach (var tx in pool) Data.CandidateFacts.Forget(tx.Hash);
                (Globals.LastBlock, Globals.WithdrawalEscrowHeight, Data.DbContext.DB_SmartContractStateTrei, BlockWithdrawalCap.DataReadForTests) = prior;
            }
        }

        /// <summary>However much a pool's withdrawals carry in their Data, a producer reads a block's worth of it, and what it takes fits a block.</summary>
        [Fact]
        public void AFullPoolOfPaddedRequests_IsCutByReadingABlocksWorthOfData()
        {
            var padding = "[" + string.Join(",", Enumerable.Repeat("0", 14_000)) + "]";
            var data = $"{{\"Function\":\"VBTCWithdrawalRequestMultiV2()\",\"X\":{padding},\"Inputs\":[{{\"SCUID\":\"v:1\",\"Amount\":0.01}}]}}";
            var pool = Enumerable.Range(0, 1_700).Select(i => Tx($"p{i % 850:D4}", i / 850, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, data)).ToList();
            pool.AddRange(Enumerable.Range(0, 850).Select(i => Tx($"p{i:D4}", 2, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, null)).Take(3)); // behind two requests each
            pool.AddRange(Enumerable.Range(0, 200).Select(i => Tx($"u{i:D3}", 0, TransactionType.TX, null)));
            BlockWithdrawalCap.DataReadForTests = 0;
            var kept = BlockWithdrawalCap.WithinPool(pool, Gate);
            Assert.InRange(BlockWithdrawalCap.DataReadForTests, 1, BlockWithdrawalCap.PoolDataRead);
            Assert.InRange(kept.Count(t => BlockWithdrawalCap.CountOf(t) > 0), 30, 45);                        // of 28 KB each, and the six that go along
            Assert.Equal(200 + 3, kept.Count(t => BlockWithdrawalCap.CountOf(t) == 0));

            // One too long for what is left of it does not end the reading: short ones after it still have their turn.
            var rest = 1024 * 1024 % data.Length;
            var small = Enumerable.Range(0, 20).Select(i => Asks($"m{i:D2}", 0)).ToList();
            Assert.InRange(small.Sum(t => t.Data!.Length), 1, rest / 2);
            for (var block = 0; block < 10; block++)
                Assert.Equal(20, BlockWithdrawalCap.WithinPool(pool.Concat(small).ToList(), Gate + block).Count(small.Contains));
        }

        /// <summary>A pool is in no order of nonces: a sender's later transactions wait for the one left out, and nothing before it does, nor what would take its place.</summary>
        [Fact]
        public void APoolInAnyOrder_IsCutWithNoGap()
        {
            var pool = new List<Transaction>();
            for (var s = 0; s < 30; s++)
                foreach (var n in Enumerable.Range(0, 60).OrderBy(n => (n * 37 + s) % 61))
                    pool.Add(n % 3 == 0 ? Tx($"s{s:D2}", n, TransactionType.TX, null) : Asks($"s{s:D2}", n));
            pool.AddRange(pool.Where(t => BlockWithdrawalCap.CountOf(t) > 0).ToList().Select(t => Tx(t.FromAddress, t.Nonce, TransactionType.TX, null)));

            var kept = BlockWithdrawalCap.WithinPool(pool, Gate);
            Assert.False(BlockWithdrawalCap.Over(kept, Gate));
            Assert.Equal(pool.Where(kept.Contains), kept);
            foreach (var sender in pool.GroupBy(t => t.FromAddress))
            {
                var leftOut = sender.Where(t => !kept.Contains(t)).ToList();
                var from = leftOut.Where(t => BlockWithdrawalCap.CountOf(t) > 0).Min(t => t.Nonce);
                Assert.All(sender, t => Assert.Equal(t.Nonce < from || t.Nonce == from && t.TransactionType == TransactionType.TX, kept.Contains(t)));
            }
            Assert.Same(pool, BlockWithdrawalCap.WithinPool(pool, Gate - 1));
        }

        [Fact]
        public void NoSender_KeepsAnotherOutOfBlockAfterBlock_ByItsAddressOrItsNumber()
        {
            // One address that sorts first asks for far more than a block holds, 300 others for ten vaults each.
            var pool = Enumerable.Range(0, 1_500).Select(n => Asks("a-first", n)).ToList();
            pool.AddRange(Enumerable.Range(0, 300).Select(i => Asks($"m{i:D3}", 0, 10)));
            pool.Add(Asks("zz-last", 0));
            var exit = Exits("zz-caster", 0, 2);
            pool.Add(exit);

            var blocks = Enumerable.Range(0, 40).Select(b => Produced(pool, Gate + b)).ToList();
            Assert.All(blocks, b => Assert.Contains(exit, b));                                         // a burn on Base waits on it
            Assert.All(blocks, b => Assert.InRange(b.Count(t => t.FromAddress == "a-first"), 0, 10));
            Assert.Contains(blocks, b => b.Any(t => t.FromAddress == "zz-last"));
            Assert.All(blocks.Skip(1), b => Assert.NotEqual(blocks[0].Select(t => t.Hash), b.Select(t => t.Hash)));
        }

        /// <summary>
        /// Whose turn it is cannot be worked out by a sender, so neither addresses nor, for a transaction without a sender, hashes can
        /// be made to come first. And exits waiting by the hundred leave the others half of a block.
        /// </summary>
        [Fact]
        public void NeitherSendersMadeToComeFirst_NorManyExits_TakeAWholeBlock()
        {
            var others = Enumerable.Range(0, 300).Select(i => Asks($"m{i:D3}", 0, 10)).ToList();
            string First(string s) => VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.TurnOf($"{Gate}|{s}");
            var made = Enumerable.Range(0, 20_000).Select(i => $"made{i}").OrderBy(First, StringComparer.Ordinal).Take(100).ToList();
            foreach (var firsts in new[]
                     {
                         made.Select(s => Asks(s, 0, 10)).ToList(),
                         made.Select(h => { var c = Tx("Bridge_Exit", 0, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, new { }); c.Hash = h; return c; }).ToList(),
                     })
            {
                var kept = Produced(firsts.Concat(others));
                Assert.Equal(Most, kept.Sum(BlockWithdrawalCap.CountOf));
                Assert.InRange(kept.Count(others.Contains), 40, 100);                                  // 75 of 100 by lot
            }

            var exits = Enumerable.Range(0, 120).Select(i => Exits("caster", i, 1)).ToList();
            Assert.Equal(50, Produced(exits.Concat(others)).Count(exits.Contains));
            Assert.Equal(98, Produced(exits.Concat(others.Take(2))).Count(exits.Contains));            // no more is kept free than the others ask for
            Assert.Equal(100, Produced(exits).Count);
            // What their sender asked for before them goes with them, and so does what a validator asked for before its heartbeat.
            var own = Asks("caster", 0);
            var later = exits.Take(60).Select(e => Exits("caster", e.Nonce + 1, 1)).ToList();
            var asked = Asks("validator", 0, 10);
            var beat = Tx("validator", 1, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, null);
            for (var block = 0; block < 20; block++)
            {
                var kept = Produced(later.Prepend(own).Concat(others).Append(asked).Append(beat), Gate + block);
                Assert.Equal((true, 49), (kept.Contains(own), kept.Count(later.Contains)));
                Assert.Equal((true, true), (kept.Contains(asked), kept.Contains(beat)));
                Assert.InRange(kept.Sum(BlockWithdrawalCap.CountOf), Most - 9, Most);
            }
            var pooled = BlockWithdrawalCap.WithinPool(others.Append(beat).Append(asked).Concat(later).Append(own).ToList(), Gate);
            Assert.All(later.Append(own).Append(asked).Append(beat), t => Assert.Contains(t, pooled));
            Assert.Equal(100, pooled.Count(others.Contains));

            // Not without end: one heartbeat takes no more than a little of what came before it past the others, at whatever nonce.
            foreach (var step in new[] { 1, 0 })
            {
                var many = Enumerable.Range(0, 100).Select(n => Asks("validator", n * step, 10)).ToList();
                var behind = Tx("validator", 100 * step, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, null);
                Assert.InRange(Produced(many.Append(behind).Concat(others)).Count(many.Contains), 0, 1);
                Assert.InRange(BlockWithdrawalCap.WithinPool(others.Append(behind).Concat(many).ToList(), Gate).Count(many.Contains), 0, 1);
                Assert.InRange(Produced(many.Concat(exits.Select(e => Exits("validator", 100 * step + e.Nonce, 1))).Concat(others)).Count(t => t.FromAddress == "validator"), 0, 1);
            }
            var two = Enumerable.Range(0, 2).Select(n => Asks("validator", n, 10)).ToList();
            var after = Tx("validator", 2, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, null);
            Assert.All(two.Append(after), t => Assert.Contains(t, Produced(two.Append(after).Concat(others))));

            // Which of the exits waiting a block can take is not known when the pool is cut: they keep nobody out there.
            Assert.Equal(120 + 20, BlockWithdrawalCap.WithinPool(exits.Concat(others.Take(20)).ToList(), Gate).Count);
            Assert.Equal(120 + 100, BlockWithdrawalCap.WithinPool(exits.Concat(others).ToList(), Gate).Count);
        }

        [Fact]
        public void TransactionsWithNoSenderOfTheirOwn_AreLeftOutOneByOne()
        {
            var controls = Enumerable.Range(0, 200).Select(_ => Tx("Bridge_Exit", 0, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, new { })).ToList();
            var kept = Produced(controls);
            Assert.Equal(Most / 10, kept.Count);                                                       // one left out holds back none of the others
        }
    }
}
