using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the payments fixed on a vault come to by key (<see cref="VaultFixedRows.PaymentsByKey"/>) is kept while rows come, change and go. After every
    /// step it is what the rows give when they are added up from none, and with the rows read one by one besides it is what a walk over all of them gives.
    /// </summary>
    public class VaultFixedRowsPaymentSumsTests
    {
        private const string Vault = "a-vault:1";

        /// <summary>A few coins under three keys, some in small values no sweep takes, two not named as Bitcoin names a coin.</summary>
        private sealed class History
        {
            private readonly Random _random;
            public readonly List<(string Outpoint, long Sats, string Key)> Coins;
            public readonly Dictionary<string, FixedWithdrawal> Rows = new(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Steps = new(StringComparer.Ordinal);
            private int _made;

            public History(int seed, int coins)
            {
                _random = new Random(seed);
                Coins = Enumerable.Range(0, coins).Select(i => (i % 17 == 5 ? $"coin {i}" : $"{i + 1:x64}:{i % 3}", i % 6 == 0 ? 400L + i : 700L + 90 * i, $"key{i % 3}")).ToList();
            }

            private List<string> Some(string? key = null)
            {
                key ??= $"key{_random.Next(3)}";
                return Coins.Where(c => c.Key == key).OrderBy(_ => _random.Next()).Take(1 + _random.Next(4)).Select(c => c.Outpoint).ToList();
            }

            private FixedWithdrawal? One(Func<FixedWithdrawal, bool> which)
            {
                var some = Rows.Values.Where(which).OrderBy(r => r.Ref, StringComparer.Ordinal).ToList();
                return some.Count == 0 ? null : some[_random.Next(some.Count)];
            }

            /// <summary>A row on these coins. Noted: with what they are worth, now and then with another value than the row before it noted.</summary>
            public FixedWithdrawal Fixed(string reference, List<string> coins, bool noted, bool sweep = false, bool exit = false, List<string>? newest = null, bool ended = false)
            {
                var known = coins.ConvertAll(o => Coins.Single(c => c.Outpoint == o));
                return new FixedWithdrawal(reference, Vault, exit, sweep, "00", 1_000, 0, new FixedFigures
                {
                    Ref = reference, Transactions = 1, CoinsNamed = coins.Count, Pays = ended ? null : 1 + _random.Next(9), NewestAt = 7, NewestFeeSats = 300, Coins = coins, NewestCoins = newest,
                    CoinSats = noted ? known.ConvertAll(c => c.Sats + (_random.Next(8) == 0 ? 1 : 0)) : null, CoinHeights = noted ? known.ConvertAll(_ => 3L) : null,
                    CoinsKeyScriptHex = noted ? known[0].Key : null,
                });
            }

            public (string Ref, FixedWithdrawal? Now) Step()
            {
                string New(bool sweep) => sweep ? $"{BtcWithdrawals.SweepPrefix}{Vault}|g{++_made}" : $"{_random.Next(1 << 30):x8}{++_made:x56}|{Vault}"; // any place among the rows
                bool Pays(FixedWithdrawal r) => !r.IsSweep;
                while (true)
                {
                    var (name, now) = _random.Next(18) switch
                    {
                        0 or 1 => ("fix", Fixed(New(false), Some(), true)),
                        2 => ("fix without notes", Fixed(New(false), Some(), false, exit: _random.Next(3) == 0)),
                        3 => ("exit", Fixed(New(false), Some(), true, exit: true)),
                        4 => ("sweep", Fixed(New(true), Some(), true, sweep: true)),
                        5 => ("sweep without notes", Fixed(New(true), Some(), false, sweep: true)),
                        6 when One(Pays) is { } stopped => ("take over", Fixed(New(false), stopped.Coins.Concat(Some(Coins.Single(c => c.Outpoint == stopped.Coins[0]).Key)).Distinct().ToList(),
                            _random.Next(3) != 0, exit: _random.Next(3) == 0)),
                        7 when One(r => r.Says.CoinSats != null) is { } raised => ("raise on other coins", Fixed(raised.Ref, raised.Coins, true, raised.IsSweep, raised.IsBridgeExit,
                            raised.Coins.Take(_random.Next(raised.Coins.Count + 1)).ToList())),
                        8 or >= 13 when One(r => r.Says.CoinSats == null) is { } unnoted => ("note", Fixed(unnoted.Ref, unnoted.Coins, true, unnoted.IsSweep, unnoted.IsBridgeExit)),
                        9 when One(_ => true) is { } ended => ("no transaction left", Fixed(ended.Ref, ended.Coins, true, ended.IsSweep, ended.IsBridgeExit, ended: true)),
                        10 or 11 or 12 when One(_ => _random.Next(2) == 0) is { } gone => ("paid", gone),
                        _ => ("", null!),
                    };
                    if (name == "") continue;
                    Steps[name] = Steps.GetValueOrDefault(name) + 1;
                    if (name == "paid") Rows.Remove(now.Ref); else Rows[now.Ref] = now;
                    return (now.Ref, name == "paid" ? null : now);
                }
            }

            /// <summary>
            /// Row by row in the order of the references, as the walk over all rows does: the coins that count for each key (once each, by the last
            /// note, not one a sweep spends) and the keys an exit part draws on. <paramref name="alsoSwept"/>: the summed sweeps, when these are not all rows.
            /// </summary>
            public (Dictionary<string, List<long>> Values, HashSet<string> Exits) Walk(IEnumerable<FixedWithdrawal> rows, IEnumerable<FixedWithdrawal>? alsoSwept = null)
            {
                var sorted = rows.Where(r => r.Pays != null).OrderBy(r => r.Ref, StringComparer.Ordinal).ToList();
                var known = Coins.ToDictionary(c => c.Outpoint, c => (c.Sats, c.Key), StringComparer.Ordinal);
                foreach (var row in sorted.Where(r => r.Says.CoinSats != null))
                    for (var i = 0; i < row.Coins.Count; i++) known[row.Coins[i]] = (row.Says.CoinSats![i], row.Says.CoinsKeyScriptHex!);
                var swept = sorted.Concat(alsoSwept ?? Array.Empty<FixedWithdrawal>()).Where(r => r.IsSweep).SelectMany(r => r.NewestCoins).ToHashSet(StringComparer.Ordinal);
                var (values, exits, counted) = (new Dictionary<string, List<long>>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
                foreach (var row in sorted.Where(r => !r.IsSweep))
                    foreach (var coin in row.NewestCoins.Where(c => !swept.Contains(c)))
                    {
                        var (sats, key) = known[coin];
                        if (row.IsBridgeExit) exits.Add(key);
                        if (!counted.Add(coin) || !BtcCanonicalWithdrawal.WorthItsInput(sats, BtcWithdrawals.SweepFeeRate)) continue;
                        if (!values.TryGetValue(key, out var some)) values[key] = some = new();
                        some.Add(sats);
                    }
                return (values, exits);
            }
        }

        private static string Text(VaultFixedRows rows) => rows.PaymentsByKey() is not { } sums ? "none" : Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            Keys = sums.Keys.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => new { k.Key, k.Value.Exit, k.Value.Count, k.Value.Total, Values = k.Value.Values() }), Others = rows.Others(sums),
        });

        private static VaultFixedRows FromNone(VaultFixedRows rows) => VaultFixedRows.Of(rows.All());

        /// <summary>What the sums and the rows beside them give together is what the walk over all rows gives.</summary>
        private static void AsTheWalkGives(History history, VaultFixedRows kept)
        {
            var sums = kept.PaymentsByKey()!;
            var (walked, exits) = history.Walk(history.Rows.Values);
            var (values, others) = history.Walk(kept.Others(sums), kept.All().Where(r => r.IsSweep && r.Pays != null));
            foreach (var (key, sum) in sums.Keys)
            {
                if (sum.Exit) others.Add(key);
                if (sum.Count > 0) values[key] = values.GetValueOrDefault(key, new()).Concat(sum.Values()).ToList();
            }
            static string Said(Dictionary<string, List<long>> of, HashSet<string> exits) =>
                string.Join("; ", of.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + ": " + string.Join(",", k.Value.OrderBy(v => v)))) + " exits " + string.Join(",", exits.OrderBy(k => k, StringComparer.Ordinal));
            Assert.Equal(Said(walked, exits), Said(values, others));
        }

        [Theory]
        [InlineData(1, 40)]
        [InlineData(2, 40)]
        [InlineData(3, 14)]  // nearly every coin held by several
        [InlineData(4, 200)] // hardly one
        public void ThePaymentsSums_ThroughARandomHistory_AreWhatAllRowsGive(int seed, int coins)
        {
            var history = new History(seed, coins);
            var random = new Random(50 + seed);
            var kept = VaultFixedRows.Of(Array.Empty<FixedWithdrawal>());
            var handedOut = new Queue<(VaultFixedRows Rows, string Said)>();
            var (compared, shared, summed) = (0, 0, 0);
            for (var step = 0; step < 2_500; step++)
            {
                if (random.Next(3) != 0) // somebody has these, and asks them first once the copy has gone on
                {
                    if (step % 5 == 0) handedOut.Enqueue((kept, Text(FromNone(kept))));
                    kept = kept.Copy();
                }
                var (reference, now) = history.Step();
                kept.Set(reference, now);
                if (history.Rows.Count > Math.Min(60, 4 + coins / 2)) foreach (var row in history.Rows.Keys.OrderBy(_ => random.Next()).Take(history.Rows.Count / 2).ToList()) { kept.Set(row, null); history.Rows.Remove(row); }
                if (random.Next(4) == 0) continue; // several writes between two questions
                var said = Text(kept);
                Assert.Equal(Text(FromNone(kept)), said);
                AsTheWalkGives(history, kept);
                compared++;
                var sums = kept.PaymentsByKey()!;
                if (sums.Other.Any(o => o.Part != null)) shared++;
                if (sums.Keys.Values.Sum(k => k.Count) >= 4) summed++;
                if (step % 7 == 0) { handedOut.Enqueue((kept, said)); kept = kept.Copy(); }
                if (handedOut.Count > 5) { var (rows, before) = handedOut.Dequeue(); Assert.Equal(before, Text(rows)); }
            }
            Assert.True(compared > 1_500 && shared > 300 && summed > 400 && history.Steps.Count == 10, $"{compared} compared, {shared} with a shared coin, {summed} with four coins or more in the sums; {string.Join(", ", history.Steps)}");
            Console.WriteLine($"seed {seed}: {compared} compared, {shared} with a shared coin, {summed} with four coins or more in the sums");
            foreach (var row in history.Rows.Keys.ToList()) kept.Set(row, null);
            var left = kept.PaymentsByKey()!;
            Assert.Empty(left.Keys);
            Assert.Empty(left.Other);
            Assert.Equal(0, kept.Bytes);
        }

        /// <summary>Each case by itself, there and back: what it is once the row has gone is what it was before it came.</summary>
        [Theory]
        [InlineData("a row without notes on a coin of two payments")]
        [InlineData("a payment whose only coin a summed sweep spends")]
        [InlineData("a sweep before its payment")]
        [InlineData("a sweep that is not summed")]
        [InlineData("a takeover")]
        [InlineData("the key's only exit part")]
        [InlineData("a key's only payment")]
        public void ARowThatComesAndGoes_LeavesThePaymentsSumsAsTheyWere(string which)
        {
            var history = new History(9, 60);
            var of = history.Coins.GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.Where(c => c.Sats > 700).Select(c => c.Outpoint).ToList());
            var (one, other) = (of["key0"], of["key1"]);
            var kept = VaultFixedRows.Of(Array.Empty<FixedWithdrawal>());
            void Set(string reference, FixedWithdrawal? now)
            {
                kept = kept.Copy();
                kept.Set(reference, now);
                if (now == null) history.Rows.Remove(reference); else history.Rows[reference] = now;
                Assert.Equal(Text(FromNone(kept)), Text(kept));
                AsTheWalkGives(history, kept);
            }
            string Ref(string name) => $"{name}|{Vault}";
            void Pay(string name, params string[] coins) => Set(Ref(name), history.Fixed(Ref(name), coins.ToList(), noted: true));
            Pay("b", one[0], one[1]);
            Pay("d", one[1], one[2]);
            Pay("f", one[3], one[4]);
            var before = Text(kept);
            var sweep = $"{BtcWithdrawals.SweepPrefix}{Vault}|g0";
            switch (which)
            {
                case "a row without notes on a coin of two payments":
                    Set(Ref("c"), history.Fixed(Ref("c"), new() { one[1] }, noted: false));
                    var sums = kept.PaymentsByKey()!;
                    Assert.Equal(4, sums.Keys["key0"].Count); // all but the coin it names
                    Assert.Equal(new[] { Ref("c"), Ref("d") }, kept.Others(sums).Select(r => r.Ref));
                    Assert.Equal(new[] { one[1] }, kept.Others(sums).Last().Coins);
                    Set(Ref("c"), null);
                    break;
                case "a payment whose only coin a summed sweep spends":
                    Pay("a", one[5]);
                    Set(sweep, history.Fixed(sweep, new() { one[5] }, noted: true, sweep: true));
                    Assert.Equal(before, Text(kept));
                    Set(Ref("c"), history.Fixed(Ref("c"), new() { one[5] }, noted: false)); // and a row without notes on that coin
                    Set(Ref("c"), null);
                    Set(sweep, null);
                    Assert.Equal(6, kept.PaymentsByKey()!.Keys["key0"].Count);
                    Set(Ref("a"), null);
                    break;
                case "a sweep before its payment":
                    Set(sweep, history.Fixed(sweep, new() { one[5] }, noted: true, sweep: true));
                    Pay("a", one[5]);
                    Assert.Equal(before, Text(kept));
                    Set(Ref("a"), null);
                    Set(sweep, null);
                    break;
                case "a sweep that is not summed":
                    Set(sweep, history.Fixed(sweep, new() { one[0], one[3] }, noted: false, sweep: true));
                    Assert.Equal(3, kept.PaymentsByKey()!.Keys["key0"].Count);
                    Set(sweep, null);
                    break;
                case "a takeover":
                    Pay("e", one[0], one[1], one[2], one[3], one[4]);
                    Assert.Equal(5, kept.PaymentsByKey()!.Keys["key0"].Count);
                    Set(Ref("e"), null);
                    break;
                case "the key's only exit part":
                    Set(Ref("c"), history.Fixed(Ref("c"), new() { one[1] }, noted: true, exit: true));
                    Assert.True(kept.PaymentsByKey()!.Keys["key0"].Exit);
                    Set(Ref("c"), null);
                    Assert.False(kept.PaymentsByKey()!.Keys["key0"].Exit);
                    break;
                default:
                    Pay("c", other[0]);
                    Assert.Equal(1, kept.PaymentsByKey()!.Keys["key1"].Count);
                    Set(Ref("c"), null);
                    Assert.DoesNotContain("key1", kept.PaymentsByKey()!.Keys.Keys);
                    break;
            }
            Assert.Equal(before, Text(kept));
        }

        /// <summary>A payment that spends a coin it does not hold: none are given while it is there, from none or kept, and all of them once it has gone.</summary>
        [Fact]
        public void WhileAPaymentSpendsACoinNobodyNoted_EveryRowIsToBeLookedAt()
        {
            var history = new History(5, 30);
            var kept = VaultFixedRows.Of(new[] { history.Fixed("a", new() { history.Coins[1].Outpoint }, noted: true) });
            var before = Text(kept);
            kept.Set("b", history.Fixed("b", new() { history.Coins[4].Outpoint }, noted: true, newest: new() { history.Coins[7].Outpoint }));
            Assert.Null(kept.PaymentsByKey());
            Assert.Null(FromNone(kept).PaymentsByKey());
            kept.Set("b", null);
            Assert.Equal(before, Text(kept));
        }

        /// <summary>
        /// However many payments there are, and however they are tied to each other by shared coins, one that changes opens itself before and after, and a
        /// question opens the rows that are not in the sums. Those stay few beside a row without notes that names a coin of the many.
        /// </summary>
        [Theory]
        [InlineData(20)]
        [InlineData(1_000)]
        public void APaymentThatChanges_OpensNoOtherOne(int payments)
        {
            var history = new History(8, 3 * payments + 3);
            var coins = history.Coins.Where(c => c.Key == "key0").Select(c => c.Outpoint).ToList();
            string Ref(int i) => $"{i:x64}|{Vault}";
            FixedWithdrawal Payment(int i) => history.Fixed(Ref(i), new() { coins[i], coins[i + 1] }, noted: true); // each shares a coin with the next
            var kept = VaultFixedRows.Of(Enumerable.Range(0, payments).Select(Payment).Append(history.Fixed("late", new() { coins[3] }, noted: false)));
            kept.PaymentsByKey();
            var opened = 0;
            VaultFixedRows.OpenedForTests = () => opened++;
            try
            {
                foreach (var i in new[] { 5, 9, 3, 12 })
                {
                    opened = 0;
                    kept = kept.Copy();
                    kept.Set(Ref(i), i == 9 ? null : Payment(i));
                    _ = kept.Others(kept.PaymentsByKey()!).ToList();
                    Assert.InRange(opened, 1, 8);
                }
            }
            finally { VaultFixedRows.OpenedForTests = null; }
            Assert.Equal(Text(FromNone(kept)), Text(kept));
        }

        /// <summary>Payments that come and go while nobody asks for the sums: no more of them are noted than there are rows, and the sums are right after.</summary>
        [Fact]
        public void PaymentsThatComeAndGoUnasked_AreNotAllNoted()
        {
            var history = new History(6, 60);
            FixedWithdrawal Payment(int i) => history.Fixed($"{i:x64}|{Vault}", new() { history.Coins[i % 60].Outpoint }, noted: true);
            var kept = VaultFixedRows.Of(Enumerable.Range(0, 10).Select(Payment));
            kept.PaymentsByKey();
            for (var i = 10; i < 2_000; i++)
            {
                kept.Set($"{i:x64}|{Vault}", Payment(i));
                if (i % 3 == 0) kept = kept.Copy();
                kept.Set($"{i:x64}|{Vault}", null);
                Assert.InRange(kept.ChangesNotedForTests, 0, 12);
            }
            Assert.Equal(Text(FromNone(kept)), Text(kept));
        }
    }
}
