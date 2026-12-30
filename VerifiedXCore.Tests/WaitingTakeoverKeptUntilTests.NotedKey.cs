using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class WaitingTakeoverKeptUntilTests
    {
        private static VaultWithdrawalRow WaitingFor(string vault) => new()
        {
            SmartContractUID = vault, State = VaultWithdrawalState.Waiting,
            DestinationScriptHex = "0014" + Hex("elsewhere")[..40], FeeRate = 100
        };

        private static void NoteAtStart()
        {
            var prior = Globals.CoinsInValueOrderHeight;
            try
            {
                Globals.CoinsInValueOrderHeight = Base + 1;
                BtcWithdrawals.OnBlockStart(Base + 1);
                BtcWithdrawals.OnBlockStart(Base + 2);
            }
            finally { Globals.CoinsInValueOrderHeight = prior; }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(257)]
        public void NotedKeys_AWaitBesideReplacedKeysReadsNoCoin(int count)
        {
            using var write = StateWriteContext.WritingAt(Base);
            const string vault = "noted-keys";
            var old = "5120" + Hex("old");
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { SmartContractUID = vault, ScriptHex = old, Generation = 1, RetiredAtVfxHeight = Base });
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { SmartContractUID = vault, ScriptHex = "5120" + Hex("new"), Generation = 2 });
            for (var i = 0; i < count; i++)
            {
                var reference = $"{Hex($"ref-{i}")}|{vault}";
                var point = $"{Hex($"coin-{i}")}:0";
                BtcAttestStore.SaveCoin(new VaultCoinRow
                {
                    Outpoint = point, SmartContractUID = vault, ValueSats = 10_000, CreatedInHeight = 1,
                    Status = VaultCoinStatus.Pinned, PinnedToRef = reference, ScriptHex = i == 0 ? null : old.ToUpperInvariant()
                }, null);
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = reference, SmartContractUID = vault, RequestVfxHeight = Base, State = VaultWithdrawalState.Pinned,
                    Pins = new List<VaultPin> { new() { Inputs = new() { point }, Txid = Hex($"pin-{i}"), FeeRate = 2, PinnedAtVfxHeight = Base } }
                });
            }
            var waiting = WaitingFor(vault);
            using var reads = CountedAttestStore.Install();
            void Check(bool noted)
            {
                var rows = FixedWithdrawal.OfVault(vault);
                Assert.Equal(count, rows.Count);
                Assert.All(rows, p => Assert.Equal(noted ? old : null, p.Says.CoinsKeyScriptHex));
                reads.Reset();
                Assert.Equal(long.MaxValue, BtcWithdrawals.LowestRateWaitedFor(vault, rows, Base + 3));
                Assert.Equal(noted ? 0L : count, reads.Documents(BtcAttestStore.Coins));
                Assert.Equal(noted ? 0 : count == 1 ? 1 : 5, reads.Queries(BtcAttestStore.Coins));
                // EndKey reads both UID buckets for the current key and for the first.
                // The repeated upper-case script adds one query across all groups.
                Assert.Equal(noted ? 2 : count == 1 ? 4 : 5, reads.Queries(BtcAttestStore.Scripts));
                reads.Reset();
                Assert.Equal(0, BtcWithdrawals.KeptForTakeoverUntil(waiting, rows, Base + 3));
                Assert.Equal(noted ? 0L : count, reads.Documents(BtcAttestStore.Coins));
                if (noted) Assert.Equal(0, reads.Queries(BtcAttestStore.Coins));
            }
            Check(false);
            NoteAtStart();
            Check(true);
            using var after = CountedAttestStore.Install();
            var reopened = FixedWithdrawal.OfVault(vault);
            Assert.All(reopened, row => Assert.Equal(old, row.Says.CoinsKeyScriptHex));
            after.Reset();
            Assert.Equal(long.MaxValue, BtcWithdrawals.LowestRateWaitedFor(vault, reopened, Base + 3));
            Assert.Equal(0, after.Queries(BtcAttestStore.Coins));

            // An incomplete note must not decide either answer, even if it names the current key.
            var one = reopened.Take(1).ToList();
            var note = one[0].Says;
            note.CoinsKeyScriptHex = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
            note.CoinHeights = new();
            Assert.Equal(long.MaxValue, BtcWithdrawals.LowestRateWaitedFor(vault, one, Base + 3));
            note.CoinHeights.Add(1);
            note.CoinSats = null;
            Assert.Equal(0, BtcWithdrawals.KeptForTakeoverUntil(waiting, one, Base + 3));
            Assert.Equal(2, after.Documents(BtcAttestStore.Coins));
        }

        [Fact]
        public void NotedKeys_BothAnswersMatchReadingTheNewestCoinsBeforeAndAfterNotes()
        {
            using var write = StateWriteContext.WritingAt(Base);
            var random = new Random(360);
            var current = "5120" + Hex("current");
            var first = "5120" + Hex("first");
            const string vault = "mixed-keys";
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { SmartContractUID = vault, ScriptHex = first, Generation = 1 });
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { SmartContractUID = vault, ScriptHex = current, Generation = 2 });

            for (var i = 0; i < 80; i++)
            {
                var hash = Hex($"request-{i}");
                var row = new VaultWithdrawalRow
                {
                    SmartContractUID = vault, RequestVfxHeight = Base, State = VaultWithdrawalState.Pinned,
                    Ref = $"{hash}|{vault}", RequestHash = hash, FeeRate = random.Next(1, 50), IsBridgeExit = i % 3 == 0
                };
                string Coin(string? script)
                {
                    var point = $"{hash}:{random.Next()}";
                    BtcAttestStore.SaveCoin(new VaultCoinRow
                    {
                        Outpoint = point, SmartContractUID = vault, ValueSats = random.Next(1_000, 100_000),
                        CreatedInHeight = 5, Status = VaultCoinStatus.Pinned, PinnedToRef = row.Ref, ScriptHex = script
                    }, null);
                    return point;
                }
                void Pin(params string[] coins) => row.Pins.Add(new VaultPin
                {
                    Txid = Hex($"{hash}-{row.Pins.Count}"), Inputs = coins.ToList(), FeeRate = random.Next(1, 40),
                    PinnedAtVfxHeight = Base - random.Next(1, 50) + row.Pins.Count * 50
                });
                switch (i % 10)
                {
                    case 0: Pin(Coin(current.ToUpperInvariant())); break;
                    case 1: Pin(Coin(null)); break;
                    case 2: Pin(Coin(first), Coin(current)); break;
                    case 3: Pin(Coin(current), $"{hash}:missing"); break;
                    case 4: Pin(Coin(first)); Pin(Coin(current)); break;
                    case 5: Pin(Coin(current)); Pin(); break;
                    case 6: Pin(Coin("5120" + Hex("no key"))); break;
                    case 7: Pin(Coin(current)); Pin(Coin(first)); row.Pins[1].Dead = true; break;
                    case 8: Pin(Coin(first), Coin(null)); break;
                    default: Pin(Coin(current), Coin(current)); break;
                }
                BtcAttestStore.SaveWithdrawal(row);
            }

            void Compare()
            {
                var all = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned);
                var waiting = WaitingFor(vault);
                foreach (var row in all)
                {
                    var fixedRow = FixedWithdrawal.Of(row);
                    foreach (var height in new[] { Base + 1, Base + 150, Base + 221 })
                    {
                        var until = KeptUntilKeyFirst(waiting, new[] { row }, height);
                        Assert.Equal(until, BtcWithdrawals.KeptForTakeoverUntil(waiting, new[] { fixedRow }, height));
                        Assert.Equal(until >= height ? fixedRow.Pays!.Value : long.MaxValue,
                            BtcWithdrawals.LowestRateWaitedFor(vault, new[] { fixedRow }, height));
                    }
                }
            }
            Compare();
            NoteAtStart();
            var noted = FixedWithdrawal.OfVault(vault);
            Assert.Contains(noted, p => p.Says.CoinsKeyScriptHex == current && p.Says.CoinSats!.Contains(0));
            Assert.Contains(noted, p => p.Says.CoinsKeyScriptHex == current && p.NewestCoins.Count == 0);
            Assert.Contains(noted, p => p.Says.CoinsKeyScriptHex == null && p.Coins.Count == 2);
            Compare();

            // A miss fills the first group. In the next, an unnoted hit must beat a noted hit
            // on both price and deadline, even though the latter needs no coin read.
            var singles = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned)
                .Where(r => !r.IsBridgeExit && r.Pins.Count == 1 && r.Pins[0].Inputs.Count == 1 && r.CoinSats is { Count: 1 } && r.CoinSats[0] > 0).ToList();
            var miss = singles.First(r => r.CoinsKeyScriptHex == first);
            var matches = singles.Where(r => r.CoinsKeyScriptHex == current).Take(2).ToList();
            Assert.Equal(2, matches.Count);
            matches[0].CoinSats = null;
            var competing = new[] { miss, matches[0], matches[1] };
            for (int i = 0; i < competing.Length; i++)
            {
                competing[i].Pins[0].FeeRate = i + 1;
                competing[i].Pins[0].PinnedAtVfxHeight = Base + 1 - i;
            }
            var candidates = competing.Select(FixedWithdrawal.Of).ToList();
            Assert.Equal(2, BtcWithdrawals.LowestRateWaitedFor(vault, candidates, Base + 150));
            Assert.Equal(Base + StuckBlocks + BtcAttestRules.TakeRetryBlocks,
                BtcWithdrawals.KeptForTakeoverUntil(WaitingFor(vault), candidates, Base + 150));

            // Force the boundary after each possible row in a run of misses. The sorted
            // inputs are stable for ties. A hit before a later fee or deadline wins.
            var originals = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned);
            foreach (var row in originals)
                if (random.Next(2) == 0) row.CoinSats = null;
            var waiting = WaitingFor(vault);
            var height = Base + 150;
            bool Matches(VaultWithdrawalRow row) => KeptUntilKeyFirst(waiting, new[] { row }, height) >= height;
            var hits = originals.Where(Matches).ToList();
            var misses = originals.Except(hits).ToList();
            foreach (var row in originals)
                foreach (var pin in row.Pins)
                {
                    pin.FeeRate = hits.Contains(row) ? 2 : 1;
                    pin.PinnedAtVfxHeight = hits.Contains(row) ? Base : Base + 1;
                }
            Assert.NotEmpty(misses);
            Assert.NotEmpty(hits);
            for (int cut = 0; cut <= 33; cut++)
            {
                var ordered = misses.OrderBy(_ => random.Next()).Take(cut).Append(hits[random.Next(hits.Count)]).ToList();
                Assert.Equal(cut + 1, ordered.Count);
                var rows = ordered.Select(FixedWithdrawal.Of).ToList();
                Assert.Equal(2, BtcWithdrawals.LowestRateWaitedFor(vault, rows, height));
                Assert.Equal(KeptUntilKeyFirst(waiting, ordered, height), BtcWithdrawals.KeptForTakeoverUntil(waiting, rows, height));
            }
        }
    }
}
