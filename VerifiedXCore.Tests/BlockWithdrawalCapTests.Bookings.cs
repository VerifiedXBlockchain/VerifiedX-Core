using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From PaymentBookingsPerBlockHeight a block carries at most BlockWithdrawalCap.MaxBookingsPerBlock payment bookings, and a producer
    /// takes one of every vault's in turn, whatever else waits. Real bookings in blocks are in VaultReadsOncePerPassTests (BookingsPerBlock).
    /// </summary>
    public partial class BlockWithdrawalCapTests
    {
        private const int MostBookings = BlockWithdrawalCap.MaxBookingsPerBlock;

        private static Transaction Books(string vault, int nonce = 0) => Tx("Btc_Attestation", nonce, TransactionType.VBTC_V2_PAYMENT_BOOKED, new { V = 2, ContractUID = vault, Txid = $"p{_made}", Request = "{}" });

        private static List<Transaction> Books(string vault, int count, int from) => Enumerable.Range(from, count).Select(_ => Books(vault)).ToList();

        private static void FromHeight(long height, Action test)
        {
            var prior = Globals.PaymentBookingsPerBlockHeight;
            Globals.PaymentBookingsPerBlockHeight = height;
            try { test(); }
            finally { Globals.PaymentBookingsPerBlockHeight = prior; }
        }

        private static bool Refused(IEnumerable<Transaction> block, long height) => LedgerIntegrityRules.OverTransactionCap(block.Prepend(new Transaction { Hash = "coinbase" }).ToList(), height);

        [Fact]
        public void ABlockOfMoreBookings_IsRefusedFromTheHeight_WhateverElseItCarries() => FromHeight(Gate + 100, () =>
        {
            var most = Enumerable.Range(0, MostBookings).Select(i => Books($"v{i}")).ToList();
            var over = most.Append(Books("v0")).ToList();
            foreach (var beside in new[] { new List<Transaction>(), Enumerable.Range(0, 50).Select(i => Tx($"s{i}", 0, TransactionType.TX, null)).ToList(), Enumerable.Range(0, 400).Select(i => Asks($"s{i}", 0)).ToList() })
            {
                Assert.False(Refused(most.Concat(beside), Gate + 100));
                Assert.True(Refused(over.Concat(beside), Gate + 100));
                Assert.True(Refused(beside.Concat(over), Gate + 5_000));
                Assert.False(Refused(over.Concat(beside), Gate + 99));                                 // before it, a block is judged as before
            }
            Assert.False(Refused(new[] { Books("v0") }, Gate + 100));                                  // one alone always fits
            // Among the withdrawals a booking counts as it did.
            Assert.All(most, b => Assert.Equal(BlockWithdrawalCap.CoinsReadAgainCount, BlockWithdrawalCap.CountOf(b)));
            var requests = Enumerable.Range(0, Most - 10 * MostBookings).Select(i => Asks($"s{i}", 0)).ToList();
            Assert.False(Refused(most.Concat(requests), Gate + 100));
            Assert.True(Refused(most.Concat(requests).Append(Asks("one-more", 0)), Gate + 100));
            Assert.False(Refused(Books("v0", Most / 10, 0), Gate + 99));
        });

        /// <summary>The height of its own holds as well where withdrawals are not counted yet.</summary>
        [Fact]
        public void TheLimit_DoesNotWaitForTheOneOnWithdrawals() => FromHeight(Gate - 500, () =>
        {
            Assert.True(Refused(Books("v", MostBookings + 1, 0), Gate - 500));
            Assert.False(Refused(Books("v", MostBookings, 0).Concat(Enumerable.Range(0, Most + 1).Select(i => Asks($"s{i}", 0))), Gate - 500));
            Assert.Equal(MostBookings, BlockWithdrawalCap.WithinPool(Books("v", 60, 0), Gate - 500).Count);
            Assert.Equal(MostBookings, Produced(Books("v", 60, 0), Gate - 500).Count);
        });

        /// <summary>One vault's bookings by the thousand, or a hundred vaults with some each, keep nobody else's out: a vault has one lot, however many of its own wait.</summary>
        [Fact]
        public void OneOfEveryVaults_InTurn_WhateverOneOfThemHasWaiting() => FromHeight(Gate, () =>
        {
            var many = Books("many", 2_000, 0);
            var singles = Enumerable.Range(0, 3).Select(i => Books($"single{i}")).ToList();
            for (var block = 0; block < 50; block++)
            {
                var kept = Produced(many.Concat(singles), Gate + block);
                Assert.Equal(MostBookings, kept.Count);
                Assert.All(singles, s => Assert.Contains(s, kept));
            }
            // Alone, it has the whole five; and not the same ones each time, so one that a block cannot take holds up none of the others.
            var own = Enumerable.Range(0, 100).Select(block => Produced(many, Gate + block)).ToList();
            Assert.All(own, kept => Assert.Equal(MostBookings, kept.Count));
            Assert.InRange(own.SelectMany(kept => kept).Select(t => t.Hash).Distinct().Count(), 400, 500);

            // Among many vaults it is by lot, and more bookings are no more lots.
            var vaults = Enumerable.Range(0, 40).SelectMany(v => Books($"v{v:D2}", 1 + v, 0)).ToList();
            var taken = Enumerable.Range(0, 2_000).SelectMany(block => BlockWithdrawalCap.WithBookingsInTurn(vaults, Gate + block))
                .GroupBy(BlockWithdrawalCap.VaultOfBooking).ToDictionary(g => g.Key, g => g.Count());
            Assert.Equal(40, taken.Count);
            Assert.All(taken.Values, times => Assert.InRange(times, 170, 330));                        // 250 of 10,000 by lot
        });

        /// <summary>The exits, withdrawals and payments of a block come to it as if no more bookings waited than it carries.</summary>
        [Fact]
        public void HoweverManyBookingsWait_TheRestOfTheBlockIsTheSame() => FromHeight(Gate, () =>
        {
            var exits = Enumerable.Range(0, 120).Select(i => Exits("caster", i, 1)).ToList();
            var others = Enumerable.Range(0, 300).Select(i => Asks($"m{i:D3}", 0, 10)).ToList();
            var payments = Enumerable.Range(0, 30).Select(i => Tx($"p{i:D2}", 0, TransactionType.TX, null)).ToList();
            var bookings = Books("many", 1_000, 0);
            for (var block = 0; block < 20; block++)
            {
                var pool = bookings.Concat(exits).Concat(payments).ToList();
                var kept = Produced(pool, Gate + block);
                Assert.Equal((MostBookings, 100 - MostBookings, 30), (kept.Count(bookings.Contains), kept.Count(exits.Contains), kept.Count(payments.Contains)));
                Assert.Equal(pool.Where(kept.Contains), kept);                                         // the order kept
                kept = Produced(pool.Concat(others), Gate + block);
                Assert.Equal((MostBookings, 50 - MostBookings, 30), (kept.Count(bookings.Contains), kept.Count(exits.Contains), kept.Count(payments.Contains)));
                Assert.Equal(Most, kept.Sum(BlockWithdrawalCap.CountOf));
            }
            // Below the height they take the lane, as they did.
            Globals.PaymentBookingsPerBlockHeight = Gate + 1;
            Assert.True(Produced(bookings.Concat(exits).ToList()).Count(bookings.Contains) > 50);
        });

        /// <summary>Which ones a block takes is known before any is checked, and every pass of one proposal gives the same.</summary>
        [Fact]
        public void TheOnesABlockTakes_AreChosenBeforeTheChecks_AndTheSameInEachPass() => FromHeight(Gate, () =>
        {
            var tip = Globals.LastBlock;
            try
            {
                Globals.LastBlock = new Block { Height = Gate - 1, Hash = "tip" };
                var pool = Books("many", 200, 0).Concat(Enumerable.Range(0, 20).Select(v => Books($"v{v}"))).ToList();
                foreach (var tx in pool) (tx.TransactionRating, tx.Timestamp) = (TransactionRating.A, TimeUtil.GetTime());
                var chosen = BlockWithdrawalCap.WithBookingsInTurn(pool, Gate);
                Assert.Equal(MostBookings, chosen.Count);
                var offered = new MempoolSizeUtility.BlockCut(pool, "tip").Order(MempoolSizeUtility.Lane.Priority);
                Assert.Equal(chosen.OrderBy(t => t.Hash), offered.OrderBy(t => t.Hash));
                Assert.Equal(chosen.OrderBy(t => t.Hash), MempoolSizeUtility.SizeMempoolDown(pool).OrderBy(t => t.Hash));
                Assert.Same(chosen, BlockWithdrawalCap.WithinPool(chosen, Gate));
                Assert.Same(chosen, BlockWithdrawalCap.Within(chosen, Gate));

                Globals.LastBlock = new Block { Height = Gate - 2, Hash = "tip" };                     // the next block is below the height
                Assert.Equal(pool.Count, new MempoolSizeUtility.BlockCut(pool, "tip").Order(MempoolSizeUtility.Lane.Priority).Count);
            }
            finally { Globals.LastBlock = tip; }
        });
    }
}
