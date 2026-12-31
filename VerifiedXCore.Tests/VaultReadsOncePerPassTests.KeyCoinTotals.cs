using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheCoinsOfEachKey_ARewindReopensAPaymentAndOrphansItsOtherInputHeldByASweep(bool orphanFirst)
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            const string vault = "rewound", request = "payment", sweep = "sweep:rewound";
            var script = OutputKey(1);
            var payment = 3.ToString("x64");
            var spent = BtcAttestStore.OutpointKey((orphanFirst ? 2 : 1).ToString("x64"), 0);
            var swept = BtcAttestStore.OutpointKey((orphanFirst ? 1 : 2).ToString("x64"), 0);
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                SmartContractUID = vault, ScriptHex = script, Generation = 1, RetiredAtVfxHeight = Tip
            });
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                SmartContractUID = vault, ScriptHex = OutputKey(2), Generation = 2
            });

            // Only the older input was spent. While the withdrawal waited for a booking,
            // the younger input was released and then pinned for a sweep.
            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
            {
                SmartContractUID = vault, Ref = request, RequestVfxHeight = Tip, State = VaultWithdrawalState.Held,
                HeldForTxid = payment, HeldUntilVfxHeight = Tip + 100, AmountSats = 90_000, DestinationScriptHex = OutputKey(3),
                Pins = new() { new() { Txid = 4.ToString("x64"), Inputs = new() { spent, swept }, PinnedAtVfxHeight = Tip } }
            });
            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
            {
                SmartContractUID = vault, Ref = sweep, State = VaultWithdrawalState.Pinned, IsSweep = true,
                SweepFromScriptHex = script, DestinationScriptHex = OutputKey(2), AmountSats = 60_000,
                Pins = new() { new() { Txid = 5.ToString("x64"), Inputs = new() { swept }, PinnedAtVfxHeight = Tip } }
            });
            BtcAttestStore.SaveCoin(new VaultCoinRow
            {
                SmartContractUID = vault, ScriptHex = script, Outpoint = spent, ValueSats = 60_000, CreatedInHeight = 1,
                Status = VaultCoinStatus.Spent, PinnedToRef = request, SpentInHeight = 120, SpentByTxid = payment
            }, null);
            BtcAttestStore.SaveCoin(new VaultCoinRow
            {
                SmartContractUID = vault, ScriptHex = script, Outpoint = swept, ValueSats = 60_000, CreatedInHeight = 100,
                Status = VaultCoinStatus.Pinned, PinnedToRef = sweep
            }, null);
            Assert.Empty(BtcAttestStore.CoinsByKey(vault));

            BtcWithdrawals.OnRewind(90, new VerifiedXCore.Models.Transaction { Hash = 6.ToString("x64") }, Tip);
            Assert.Equal(VaultWithdrawalState.Pinned, BtcAttestStore.Withdrawal(request)!.State);
            var restored = BtcAttestStore.Coin(spent)!;
            Assert.Equal(VaultCoinStatus.Pinned, restored.Status);
            Assert.Equal(request, Assert.Single(BtcWithdrawals.RefsOn(restored)));
            var orphan = BtcAttestStore.Coin(swept)!;
            Assert.Equal(VaultCoinStatus.Orphaned, orphan.Status);
            Assert.Equal(new[] { sweep, request }, BtcWithdrawals.RefsOn(orphan));
            Assert.Equal(1L, Assert.Single(BtcAttestStore.CoinsByKey(vault)).HeldCount);
            BtcAttestStore.RebuildKeyCoins();
            Assert.Equal(1L, Assert.Single(BtcAttestStore.CoinsByKey(vault)).HeldCount);
        }

        [Fact]
        public async Task TheCoinsOfEachKey_GiveOneSweepPlaceToBothPartsOfTheFirstKeyAndSkipEmptyVaults()
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            using var counts = CountedAttestStore.Install();
            var db = BtcAttestStore.Db;
            void Key(string vault, int n, int generation, bool sibling = false, bool stranded = false, bool retired = true) =>
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    SmartContractUID = vault, ScriptHex = OutputKey(n), Generation = generation,
                    SiblingOfScriptHex = sibling ? OutputKey(n - 1) : null, RetiredAtVfxHeight = retired ? Tip : 0,
                    StrandedSinceVfxHeight = stranded ? Tip : 0
                });
            void Coin(string vault, int n, int? script, long sats, string? held = null) =>
                BtcAttestStore.SaveCoin(new VaultCoinRow
                {
                    SmartContractUID = vault, Outpoint = $"{n:x64}:0", ValueSats = sats, CreatedInHeight = 1,
                    ScriptHex = script.HasValue ? OutputKey(script.Value) : null, PinnedToRef = held,
                    Status = held == null ? VaultCoinStatus.Unspent : VaultCoinStatus.Pinned
                }, null);

            Coin("z", 1, 1, 10_000);
            Key("z", 1, 1, retired: false);
            Assert.Null(BtcAttestStore.NextSweepVault(null, db));
            Key("z", 1, 1);
            Assert.Equal("z", BtcAttestStore.NextSweepVault(null, db));
            Key("b", 2, 1);
            Coin("b", 2, 2, 330);
            Coin("b", 3, 2, 10_000, "sweep:1");
            Key("b", 3, 2, stranded: true);
            Coin("b", 4, 3, 10_000);
            Key("a", 4, 12);
            Coin("a", 5, 4, 10_000, "payment");
            Coin("a", 6, null, 1_200);
            Key("a", 5, 2);
            Key("a", 6, 2, sibling: true);
            Coin("a", 7, 6, 1_200);
            Coin("a", 8, 5, 12_000);

            void Check()
            {
                counts.Reset();
                Assert.Equal("a", BtcAttestStore.NextSweepVault(null, db));
                Assert.Equal("z", BtcAttestStore.NextSweepVault("a", db));
                Assert.Null(BtcAttestStore.NextSweepVault("z", db));
                Assert.Null(BtcAttestStore.NextSweepKey("b", null, db));
                var first = BtcAttestStore.NextSweepKey("a", null, db)!;
                Assert.Equal((OutputKey(6), 2L, 2_400L), (first.ScriptHex, first.FreeCount, first.FreeSats));
                var second = BtcAttestStore.NextSweepKey("a", first.SweepOrder, db)!;
                Assert.Equal(OutputKey(5), second.ScriptHex);
                var third = BtcAttestStore.NextSweepKey("a", second.SweepOrder, db)!;
                Assert.Equal((OutputKey(4), 1L), (third.ScriptHex, third.HeldCount));
                Assert.Null(BtcAttestStore.NextSweepKey("a", third.SweepOrder, db));
                Assert.Equal(0, counts.OpenReaders);
                Assert.Equal(0, counts.OverlappingQueries);
                Assert.InRange(counts.Documents(BtcAttestStore.KeyCoins), 6L, 8L);
            }
            Check();
            BtcAttestStore.RebuildKeyCoins(db);
            Check();
            Key("b", 3, 2);
            Assert.Equal("b", BtcAttestStore.NextSweepVault("a", db));
        }

        [Fact]
        public async Task TheCoinsOfEachKey_AgreeWithAFullCountAfterWritesRestartAndRollback()
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            var db = BtcAttestStore.Db;
            const string vault = "key-totals";
            string Script(int n) => "5120" + n.ToString("x64");
            void Key(int n, bool retired = false, bool stranded = false, bool due = false)
            {
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    SmartContractUID = vault, ScriptHex = Script(n), Generation = n,
                    RetiredAtVfxHeight = retired ? Tip + 1 : 0, StrandedSinceVfxHeight = stranded ? Tip + 1 : 0,
                    RekeyDueSinceVfxHeight = due ? Tip + 1 : 0
                }, db);
            }
            string Outpoint(int n) => BtcAttestStore.OutpointKey((n + 50_000).ToString("x64"), 0);
            void Put(int n, int key, long sats, VaultCoinStatus status = VaultCoinStatus.Unspent, string? holder = null)
            {
                var coin = new VaultCoinRow
                {
                    SmartContractUID = vault, Outpoint = Outpoint(n), ValueSats = sats, CreatedInHeight = 1,
                    ScriptHex = key == 0 ? null : Script(key), Status = status, PinnedToRef = holder
                };
                BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(coin.Outpoint, db), db);
            }

            void Check()
            {
                var scripts = db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll()
                    .Where(k => k.SmartContractUID == vault).OrderBy(k => k.Generation)
                    .ThenBy(k => k.SiblingOfScriptHex == null).ThenBy(k => k.ScriptHex, StringComparer.Ordinal).ToList();
                var coins = db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().Where(c => c.SmartContractUID == vault).ToList();
                var expected = new List<(string Script, int Generation, bool Retired, bool Stranded, bool Due, long Free, long Sats, long Held)>();
                foreach (var key in scripts)
                {
                    var here = coins.Where(c => (c.ScriptHex ?? scripts[0].ScriptHex) == key.ScriptHex).ToList();
                    var lockedOrFree = here.Where(c => c.Status == VaultCoinStatus.Pinned || c.Status == VaultCoinStatus.Unspent);
                    Assert.Equal(lockedOrFree.Sum(c => c.ValueSats), BtcAttestStore.StrandedAmount(vault, new[] { key }, false, db));
                    var free = here.Where(c => c.Status == VaultCoinStatus.Unspent && c.ValueSats >= 576).ToList();
                    var held = here.LongCount(c => c.Status == VaultCoinStatus.Pinned &&
                        (c.AlsoPinnedTo ?? new List<string>()).Append(c.PinnedToRef).Any(r => !string.IsNullOrEmpty(r) && !r.StartsWith("sweep:", StringComparison.Ordinal)));
                    if (free.Count + held > 0)
                        expected.Add((key.ScriptHex, key.Generation, key.RetiredAtVfxHeight > 0, key.StrandedSinceVfxHeight > 0,
                            key.RekeyDueSinceVfxHeight > 0, free.Count, free.Sum(c => c.ValueSats), held));
                }
                var stranded = scripts.Where(k => k.StrandedSinceVfxHeight > 0).ToList();
                Assert.Equal(BtcAttestStore.StrandedAmount(vault, stranded, false, db), BtcVaultKeys.StrandedSats(vault, db));
                var actual = BtcAttestStore.CoinsByKey(vault, db)
                    .Select(k => (k.ScriptHex, k.Generation, k.Retired, k.Stranded, k.Due, k.FreeCount, k.FreeSats, k.HeldCount)).ToList();
                Assert.Equal(expected, actual);
                string? after = null;
                foreach (var key in expected.Where(k => k.Retired && !k.Stranded))
                {
                    var next = BtcAttestStore.NextSweepKey(vault, after, db);
                    Assert.NotNull(next);
                    Assert.Equal((key.Script, key.Free, key.Sats, key.Held),
                        (next!.ScriptHex, next.FreeCount, next.FreeSats, next.HeldCount));
                    after = next.SweepOrder;
                }
                Assert.Null(BtcAttestStore.NextSweepKey(vault, after, db));
            }

            Key(2);
            Key(3);
            Put(0, 0, 2_000);
            Put(1, 2, 575);
            Put(2, 2, 576);
            Put(3, 3, 7_000, VaultCoinStatus.Pinned, "withdrawal");
            Put(4, 3, 3_000, VaultCoinStatus.Pinned, "sweep:1");
            Check();
            Key(1, retired: true);
            Key(2, retired: true, stranded: true);
            Key(3, due: true);
            Check();

            var old = BtcAttestStore.Coin(Outpoint(4), db)!;
            var shared = BtcAttestStore.Coin(Outpoint(4), db)!;
            shared.AlsoPinnedTo = new() { "withdrawal", "second" };
            BtcAttestStore.SaveCoinHolders(new[] { (shared, old) }, db);
            Check();
            Assert.Equal(2, BtcAttestStore.CoinsByKey(vault, db).Single(k => k.ScriptHex == Script(3)).HeldCount);
            old = BtcAttestStore.Coin(Outpoint(4), db)!;
            shared.AlsoPinnedTo.Remove("withdrawal");
            var freed = BtcAttestStore.Coin(Outpoint(3), db)!;
            freed.PinnedToRef = null;
            freed.Status = VaultCoinStatus.Unspent;
            BtcAttestStore.SaveCoinHolders(new[] { (shared, old), (freed, BtcAttestStore.Coin(Outpoint(3), db)!) }, db);
            Check();
            Assert.Equal(1, BtcAttestStore.CoinsByKey(vault, db).Single(k => k.ScriptHex == Script(3)).HeldCount);
            Assert.True(db.BeginTrans());
            Key(2, retired: true);
            Put(2, 1, 1_200);
            Put(4, 3, 3_000, VaultCoinStatus.Frozen);
            Check();
            Assert.True(db.Rollback());
            Check();

            var random = new Random(901);
            for (var step = 0; step < 64; step++)
            {
                var state = (VaultCoinStatus)random.Next(5);
                Put(random.Next(9), random.Next(4), random.Next(330, 20_000), state,
                    state == VaultCoinStatus.Pinned ? (step % 2 == 0 ? "sweep:2" : "request") : null);
                Check();
            }
            Put(9, 2, 11_000);
            Check();
            Assert.DoesNotContain(BtcAttestStore.KeyCoins, BtcAttestStore.AllCollections);
            await StateSnapshotService.UpdateCycleAsync(Tip);
            var slot = StateSnapshotService.GetSlots().First(s => s.Height == Tip);
            var saved = BtcAttestStore.CoinsByKey(vault, db).Select(k => (k.ScriptHex, k.HeldCount, k.FreeCount, k.FreeSats)).ToList();
            Assert.NotEmpty(saved);
            db.GetCollection(BtcAttestStore.KeyCoins).DeleteAll();
            using var reopened = CountedAttestStore.Install();
            db = BtcAttestStore.Db;
            Check();
            VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
            Check();
            Assert.Empty(db.GetCollection(BtcAttestStore.KeyCoins).FindAll());
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Check();
            Assert.Equal(saved, BtcAttestStore.CoinsByKey(vault, db).Select(k => (k.ScriptHex, k.HeldCount, k.FreeCount, k.FreeSats)));
        }

        [Fact]
        public async Task TheCoinsOfEachKey_EquivalentVaultSpellings_RefreshTheFirstKeyAndTheNamedKey_WithoutMergingTheCoins()
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            var vault = new string('a', 198) + ":1";
            var other = vault.Insert(10, "\u00ad");
            var db = BtcAttestStore.Db;
            Assert.Equal(0, db.Collation.Compare(vault, other));
            string Script(int n) => "5120" + n.ToString("x64");
            void Key(string uid, int generation, bool retired = false) =>
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    SmartContractUID = uid, ScriptHex = Script(generation), Generation = generation,
                    RetiredAtVfxHeight = retired ? Tip : 0
                }, db);
            void Coin(string uid, int n, string? key) =>
                BtcAttestStore.SaveCoin(new VaultCoinRow
                {
                    Outpoint = BtcAttestStore.OutpointKey(n.ToString("x64"), 0),
                    SmartContractUID = uid, ScriptHex = key, ValueSats = 1000 * n, Status = VaultCoinStatus.Unspent
                }, null, db);
            Key(other, 2);
            Coin(vault, 1, null);
            Coin(vault, 2, Script(2));
            Coin(other, 3, null);
            Assert.Equal(2, Assert.Single(BtcAttestStore.CoinsByKey(vault, db)).FreeCount);
            Key(other, 1);
            Key(other, 2, retired: true);
            void Check()
            {
                var rows = BtcAttestStore.CoinsByKey(vault, db);
                Assert.Equal(new[] { (Script(1), 1000L, false), (Script(2), 2000L, true) },
                    rows.Select(r => (r.ScriptHex, r.FreeSats, r.Retired)));
                var second = Assert.Single(BtcAttestStore.CoinsByKey(other, db));
                Assert.Equal((Script(1), 3000L), (second.ScriptHex, second.FreeSats));
            }
            Check();
            using var reopened = CountedAttestStore.Install();
            db = BtcAttestStore.Db;
            Check();
        }
    }
}
