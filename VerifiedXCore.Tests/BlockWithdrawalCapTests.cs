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
    /// counted for each vault a request draws on. The producer stops where the validator does, leaves no sender with a gap, and
    /// takes every sender's in turn. Block validation itself is driven in BtcAttest12_BridgeExitTests.WithdrawalsInABlock.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockWithdrawalCapTests : IDisposable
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
        public void WhatATransactionAsksFor_IsOneForEachVaultOrLockItDrawsOn()
        {
            Assert.Equal(1, BlockWithdrawalCap.CountOf(Asks("a", 0)));
            Assert.Equal(10, BlockWithdrawalCap.CountOf(Asks("a", 0, 10)));
            Assert.Equal(3, BlockWithdrawalCap.CountOf(Exits("c", 0, 3)));
            foreach (var type in new[] { TransactionType.VBTC_V2_COIN_PIN, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, TransactionType.VBTC_V2_PAYMENT_BOOKED })
                Assert.Equal(1, BlockWithdrawalCap.CountOf(Tx("a", 0, type, new { Inputs = new[] { 1, 2 } })));
            foreach (var unreadable in new object?[] { null, "", "no json", "[1]", "{\"Inputs\":7}", "{\"Inputs\":[]}", "{\"Inputs\":[" })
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

        [Fact]
        public void TransactionsWithNoSenderOfTheirOwn_AreLeftOutOneByOne()
        {
            var controls = Enumerable.Range(0, Most + 200).Select(_ => Tx("Bridge_Exit", 0, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, new { })).ToList();
            var kept = Produced(controls);
            Assert.Equal(Most, kept.Count);                                                            // one left out holds back none of the others
        }
    }
}
