using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The tree a report finds fixed rows in by the amounts they accept (BtcWithdrawals.FixedByAmount): built once when a vault's
    /// rows are read, and giving the answer trying every row gives, the oldest row that accepts an output, for random rows with ties
    /// of age, equal figures, references that sort apart by ordinal and by culture, and amounts and outputs on every boundary.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FixedByAmountTests
    {
        private sealed record P(string Ref, long Height, long Amount, long Share, long Own, long MinPayout, bool Exit);

        private static VaultWithdrawalRow RowOf(P p) => new()
        {
            Ref = p.Ref, RequestVfxHeight = p.Height, AmountSats = p.Amount, ShortfallShareSats = p.Share, State = VaultWithdrawalState.Pinned,
            IsBridgeExit = p.Exit, MinPayoutShareSats = p.MinPayout,
            Pins = p.Own > 0 ? new List<VaultPin> { new() { DestinationSats = p.Own } } : new List<VaultPin>(),
        };

        private static long Lowest(P p) => p.Amount - Math.Max(0, p.Share) - BtcCanonicalWithdrawal.DustSats;
        private static long Highest(P p) => p.Amount;
        private static long Floor(P p, bool bound) => !bound ? 0 : Math.Max(p.Exit && p.MinPayout > 0 ? p.MinPayout : 0, p.Own > 0 ? p.Own : 0);

        private static string? OneByOne(IEnumerable<P> live, long amount, long output, bool bound) =>
            live.Where(p => Lowest(p) <= amount && amount <= Highest(p) && Floor(p, bound) <= output)
                .OrderBy(p => p.Height).ThenBy(p => p.Ref, StringComparer.Ordinal).FirstOrDefault()?.Ref;

        [Theory]
        [InlineData(1, false)]
        [InlineData(2, true)]
        [InlineData(3, true)]
        [InlineData(4, false)]
        [InlineData(5, true)]
        public void TheTree_GivesTheOldestRowThatAcceptsAnOutput_AsTryingEveryRowDoes(int seed, bool payoutBound)
        {
            var prior = Globals.TakeoverPayoutBoundHeight;
            Globals.TakeoverPayoutBoundHeight = payoutBound ? 1 : long.MaxValue;
            try
            {
                var random = new Random(seed);
                string[] stems = { "a", "A", "b", "B", "é", "e\u0301", "Z", "z", "_", "0", "aa", "aA", "Aa" };
                var mismatches = new List<string>();
                long queries = 0;
                for (var round = 0; round < 40; round++)
                {
                    var tree = new BtcWithdrawals.FixedByAmount(100);
                    var live = new Dictionary<string, P>(StringComparer.Ordinal);
                    var size = 1 + random.Next(round < 20 ? 40 : 300);
                    var heights = 1 + random.Next(5); // few heights: many ties of age
                    P Make(string reference)
                    {
                        var amount = 10_000L + random.Next(0, round % 3 == 0 ? 3 : 1_200); // equal figures often
                        var share = random.Next(4) == 0 ? random.Next(0, 300) : 0;
                        var own = random.Next(5) == 0 ? 0 : amount - share - random.Next(0, 900);
                        var exit = random.Next(4) == 0;
                        return new P(reference, 1 + random.Next(heights), amount, share, own, exit ? random.Next(0, (int)amount) : 0, exit);
                    }
                    for (var op = 0; op < size * 3; op++)
                    {
                        var kind = random.Next(10);
                        if (kind < 5 || live.Count == 0)
                        {
                            var reference = stems[random.Next(stems.Length)] + random.Next(0, size);
                            var p = Make(reference);
                            live[reference] = p; // the same reference again replaces it (a save)
                            tree.Add(RowOf(p));
                        }
                        else if (kind < 7)
                        {
                            var gone = live.Keys.ElementAt(random.Next(live.Count));
                            live.Remove(gone);
                            tree.Remove(gone);
                        }
                        else
                            for (var q = 0; q < 6; q++)
                            {
                                long amount, output;
                                if (live.Count > 0 && random.Next(2) == 0)
                                {
                                    // On a boundary of a live row: its lowest, its highest, its floor exactly and a sat under it.
                                    var p = live.Values.ElementAt(random.Next(live.Count));
                                    amount = random.Next(3) switch { 0 => Lowest(p), 1 => Highest(p), _ => Lowest(p) + random.Next(0, 547) };
                                    output = random.Next(3) switch { 0 => Floor(p, payoutBound), 1 => Floor(p, payoutBound) - 1, _ => amount - random.Next(0, 900) };
                                }
                                else { amount = 10_000L + random.Next(-600, 1_800); output = amount - random.Next(0, 1_500); }
                                queries++;
                                var want = OneByOne(live.Values, amount, output, payoutBound);
                                var got = tree.OldestAccepting(amount, output);
                                if (want != got) mismatches.Add($"round {round} amount {amount} output {output}: tree {got}, one by one {want}");
                            }
                    }
                }
                Assert.True(queries > 1_000, $"{queries} queries");
                Assert.Empty(mismatches);
            }
            finally { Globals.TakeoverPayoutBoundHeight = prior; }
        }

        /// <summary>
        /// Rows taken out for one match and put back for the next: which is found, how many there are and how many come before one are those
        /// of trying every row left, also when a row goes, is saved again or is added in between.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void RowsTakenAndPutBack_AreFoundAndCountedAsTryingEveryRowLeftDoes(int seed)
        {
            var random = new Random(seed);
            int found = 0, goneWhileTaken = 0;
            for (var round = 0; round < 40; round++)
            {
                var tree = new BtcWithdrawals.FixedByAmount(100, booking: true);
                var rows = new Dictionary<string, P>(StringComparer.Ordinal);
                var taken = new HashSet<string>(StringComparer.Ordinal);
                var size = 1 + random.Next(120);
                void Save()
                {
                    var amount = 10_000L + random.Next(0, 1_200);
                    var p = new P($"{(random.Next(2) == 0 ? "a" : "B")}{random.Next(0, size * 2)}", 1 + random.Next(9), amount, random.Next(4) == 0 ? random.Next(0, 300) : 0, 0, random.Next(3) == 0 ? random.Next(9_000, 11_000) : 0, false);
                    rows[p.Ref] = p;
                    taken.Remove(p.Ref); // saved again, it is another row
                    tree.Add(RowOf(p));
                }
                for (var n = 0; n < size; n++) Save();
                for (var op = 0; op < size * 4; op++)
                {
                    var some = rows.Count == 0 ? "none" : rows.Keys.ElementAt(random.Next(rows.Count));
                    switch (random.Next(20))
                    {
                        case 0: tree.PutBack(); taken.Clear(); break;
                        case 1: tree.Remove(some); rows.Remove(some); if (taken.Remove(some)) goneWhileTaken++; break;
                        case 2: Save(); break;
                        case < 6: tree.Take(some); if (rows.ContainsKey(some)) taken.Add(some); break;
                        default:
                            var amount = 10_000L + random.Next(-600, 1_800);
                            var output = amount - random.Next(0, 1_500);
                            // Held rows go by reference alone, and by their least share.
                            var left = rows.Values.Where(p => !taken.Contains(p.Ref)).OrderBy(p => p.Ref, StringComparer.Ordinal).ToList();
                            var want = left.FirstOrDefault(p => Lowest(p) <= amount && amount <= Highest(p) && p.MinPayout <= output)?.Ref;
                            Assert.Equal(want, tree.OldestAccepting(amount, output));
                            Assert.Equal(left.Count, tree.Count);
                            Assert.Equal(left.Count(p => string.CompareOrdinal(p.Ref, some) < 0), tree.CountBefore(0, some));
                            if (want != null) { found++; if (random.Next(2) == 0) { tree.Take(want); taken.Add(want); } }
                            break;
                    }
                }
            }
            Assert.True(found > 300, $"only {found} found");
            Assert.True(goneWhileTaken > 10, $"only {goneWhileTaken} rows went while they were taken");
        }

        [Fact]
        public void AVaultsFixedRows_ReadOneByOne_BuildTheTreeOnce_AtTheFirstQuery()
        {
            const int rows = 5_000;
            var tree = new BtcWithdrawals.FixedByAmount(100);
            var builds = BtcWithdrawals.FixedByAmount.BuildsForTests;
            for (var i = 0; i < rows; i++)
                tree.Add(RowOf(new P($"r{i:D5}", 1 + i % 7, 10_000 + i % 500, 0, 9_000 + i % 400, 0, false)));
            Assert.Equal(builds, BtcWithdrawals.FixedByAmount.BuildsForTests); // none while they are read
            for (var q = 0; q < 50; q++) tree.OldestAccepting(10_000 + q, 9_500);
            Assert.Equal(builds + 1, BtcWithdrawals.FixedByAmount.BuildsForTests); // once, at the first query
            // A few rows saved after it are looked at one by one, not built in again at each query.
            for (var i = 0; i < 5; i++) tree.Add(RowOf(new P($"n{i}", 9, 10_100, 0, 9_000, 0, false)));
            for (var q = 0; q < 50; q++) tree.OldestAccepting(10_100, 9_500);
            Assert.Equal(builds + 1, BtcWithdrawals.FixedByAmount.BuildsForTests);
        }
    }
}
