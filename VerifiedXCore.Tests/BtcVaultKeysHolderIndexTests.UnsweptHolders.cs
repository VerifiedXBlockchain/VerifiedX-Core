using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The holders of a key not yet swept (BtcVaultKeys.HoldersOfUnswept) come from the amounts kept per key, not from the coins, and
    /// are the ones the coins give; <see cref="UnsweptByTheCoins"/> is that read, kept as it was.
    /// </summary>
    public partial class BtcVaultKeysHolderIndexTests
    {
        /// <summary>The keys that list one of these addresses, once for each address they list.</summary>
        private static List<(string Holder, string Vault, string Script, bool Retired)> KeysOfEach(IReadOnlyCollection<string> asked, LiteDatabase db) =>
            BtcVaultKeys.KeyHolderIndex.Of(db).KeysOf(asked.ToHashSet()).SelectMany(k => k.Holders.Where(asked.Contains).Distinct().Select(h => (h, k.Vault, k.Script, k.Retired))).ToList();

        private static HashSet<string> UnsweptByTheCoins(IReadOnlyCollection<string> asked, LiteDatabase db)
        {
            var keys = KeysOfEach(asked, db);
            var holders = keys.Where(k => !k.Retired).Select(k => k.Holder).ToHashSet(StringComparer.Ordinal);
            foreach (var vault in keys.Where(k => k.Retired && !holders.Contains(k.Holder)).GroupBy(k => k.Vault).ToList())
            {
                var wanted = vault.Select(k => k.Script).ToHashSet(StringComparer.Ordinal);
                var held = new Dictionary<string, long>(StringComparer.Ordinal);
                var coins = db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
                var uid = vault.Key;
                foreach (var coin in coins.Find(c => c.FreeOf == uid).Concat(coins.Find(c => c.SmartContractUID == uid && c.Status == VaultCoinStatus.Pinned))
                             .Where(c => c.SmartContractUID == uid && c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned)
                             .GroupBy(c => c.Outpoint, StringComparer.Ordinal).Select(g => g.First()).ToList())
                    if (coin.SmartContractUID == uid && BtcAttestStore.ScriptRowOfCoin(coin, db)?.ScriptHex is { } script && wanted.Contains(script))
                        held[script] = held.GetValueOrDefault(script) + coin.ValueSats;
                holders.UnionWith(vault.Where(k => held.GetValueOrDefault(k.Script) > 0).Select(k => k.Holder));
            }
            return holders;
        }

        private static readonly string[] Seats = Enumerable.Range(0, 9).Select(i => "h" + i).ToArray();

        /// <summary>Asked for each seat, for all of them and for pairs: the same holders as from the coins. How many of them only a retired key's coins hold.</summary>
        private static int AssertUnsweptAsByTheCoins(LiteDatabase db)
        {
            foreach (var asked in Seats.Select(s => new[] { s }).Concat(Seats.Select((s, i) => new[] { s, Seats[(i + 4) % Seats.Length] })).Append(Seats).Append(new[] { "nobody" }))
            {
                var (byCoins, kept) = (UnsweptByTheCoins(asked, db), BtcVaultKeys.HoldersOfUnswept(asked, db));
                Assert.True(byCoins.SetEquals(kept), $"asked {string.Join(",", asked)}: the coins give {string.Join(",", byCoins)}, the amounts {string.Join(",", kept)}");
            }
            var current = KeysOfEach(Seats, db).Where(k => !k.Retired).Select(k => k.Holder).ToHashSet();
            return BtcVaultKeys.HoldersOfUnswept(Seats, db).Count(h => !current.Contains(h));
        }

        private LiteDatabase OpenHeld(string file, string? order = null)
        {
            var settings = new EngineSettings { Filename = Path.Combine(_tempRoot, file) };
            if (order != null) settings.Collation = new Collation(order);
            var db = DbContext.OpenAttestation(new LiteEngine(settings), DbContext.DB_BtcAttest.Mapper);
            BtcAttestStore.EnsureIndexes(db);
            return db;
        }

        /// <summary>A key is looked at once, not once for each seat that asks to leave and holds a share of it.</summary>
        [Fact]
        public void SeatsThatLeaveTogether_CostNoMoreForEachKey()
        {
            var seats = Enumerable.Range(0, 40).Select(i => "leaving" + i).ToArray();
            var db = BtcAttestStore.Db;
            db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).InsertBulk(Enumerable.Range(0, 3_000).Select(i => Key(i.ToString("x8"), "v" + i % 30, 10, 50, seats)));
            BtcAttestStore.NoteScriptsWritten();
            BtcVaultKeys.HoldersOfUnswept(new[] { "nobody" }); // the index is made
            long Allocated(string[] asked)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                Assert.Empty(BtcVaultKeys.HoldersOfUnswept(asked));
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Allocated(seats); // compiled
            var (one, all) = (Allocated(seats[..1]), Allocated(seats));
            Assert.True(all < 2 * one, $"{one} bytes for one seat, {all} for {seats.Length}");
        }

        /// <summary>
        /// Keys and coins at random, in vaults whose names differ in case alone and one of a long name: coins free, pinned, spent, orphaned
        /// and frozen, of a single satoshi, without a script (whose key is the vault's first, as that changes) and recorded before their key.
        /// After every few writes, inside a transaction and once it is taken back, after a wipe, and in a store opened again, last used by
        /// a build that did not keep the amounts.
        /// </summary>
        [Theory]
        [InlineData("en-US/IgnoreCase")]
        [InlineData("da-DK/IgnoreCase")]
        [InlineData("en-US/None")]
        public void TheHoldersOfUnsweptKeys_AreThoseTheCoinsGive_WhateverWroteThem(string order)
        {
            var vaults = new[] { "aa:1", "AA:1", "ab:1", "v:" + new string('a', 210), "v:" + new string('A', 210) };
            var scripts = Enumerable.Range(0, 24).Select(i => new[] { "aa", "a1", "0f", "ff" }[i % 4] + i.ToString("x2")).ToArray();
            var random = new Random(1293);
            var db = OpenHeld("held.db", order);
            int onlyByCoins = 0, changes = 0;
            try
            {
                void SaveAKey()
                {
                    var script = scripts[random.Next(scripts.Length)];
                    var key = BtcAttestStore.ScriptRow(script, db) ?? Key(script, vaults[random.Next(vaults.Length)], createdAt: random.Next(5, 40));
                    key.Generation = random.Next(6);
                    key.Holders = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Seats[random.Next(Seats.Length)]).ToList();
                    key.SiblingOfScriptHex = random.Next(4) == 0 ? scripts[random.Next(scripts.Length)] : null;
                    key.RetiredAtVfxHeight = random.Next(6) == 0 ? 0 : 50;
                    BtcAttestStore.SaveScript(key, db);
                }
                void SaveACoin()
                {
                    var outpoint = random.Next(40).ToString("x64") + ":0";
                    BtcAttestStore.SaveCoin(new VaultCoinRow
                    {
                        Outpoint = outpoint, SmartContractUID = vaults[random.Next(vaults.Length)], ValueSats = random.Next(3) == 0 ? 1 : random.Next(300, 90_000),
                        ScriptHex = random.Next(5) == 0 ? null : scripts[random.Next(scripts.Length)], Status = (VaultCoinStatus)random.Next(5),
                        BacksNothing = random.Next(3) == 0, CreatedInHeight = 1,
                    }, BtcAttestStore.Coin(outpoint, db), db);
                }
                void Write() { if (random.Next(3) == 0) SaveAKey(); else SaveACoin(); }
                void Check() { onlyByCoins += AssertUnsweptAsByTheCoins(db); changes++; }

                Check(); // nothing stored
                for (var round = 0; round < 90; round++)
                {
                    for (var n = random.Next(1, 4); n > 0; n--) Write();
                    Check();
                    if (round % 9 == 4)
                    {
                        Assert.True(db.BeginTrans());
                        for (var n = 0; n < 4; n++) Write();
                        Check();
                        Assert.True(db.Rollback());
                        Check();
                    }
                    if (round == 40)
                    {
                        BtcAttestStore.WipeAll(db);
                        Assert.Empty(BtcVaultKeys.HoldersOfUnswept(Seats, db));
                        for (var n = 0; n < 20; n++) Write();
                        Check();
                    }
                    if (round % 30 != 20) continue;
                    // A build before the amounts were kept writes coins alone, and leaves what it finds beside them.
                    var coins = db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
                    foreach (var coin in coins.FindAll().Take(8).ToList())
                    {
                        coin.Status = coin.Status == VaultCoinStatus.Unspent ? VaultCoinStatus.Spent : VaultCoinStatus.Unspent;
                        coin.FreeOf = coin.Status == VaultCoinStatus.Unspent ? coin.SmartContractUID : null;
                        coins.Update(coin);
                    }
                    db.Dispose();
                    db = OpenHeld("held.db");
                    Check();
                }
            }
            finally { db.Dispose(); }
            Assert.True(onlyByCoins > changes / 2, $"{onlyByCoins} holders known by coins alone in {changes} looks");
        }

        [Fact]
        public void AfterARestore_TheHoldersOfUnsweptKeys_AreTheSnapshots()
        {
            var updating = Globals.TreisUpdating;
            try
            {
                Globals.TreisUpdating = false;
                using var writing = StateWriteContext.WritingAt(100);
                Save(Key("aa01", "vA", 10, 50, "h1"));
                Save(Key("aa02", "vA", 50, 0, "h2"));
                Save(Key("bb01", "vB", 10, 50, "h3"));
                Save(Key("bb02", "vB", 50, 0, "h2"));
                var held = new VaultCoinRow { Outpoint = "a:0", SmartContractUID = "vA", ScriptHex = "aa01", ValueSats = 1, Status = VaultCoinStatus.Pinned };
                BtcAttestStore.SaveCoin(held, null);
                Assert.Equal(new[] { "h1" }, BtcVaultKeys.HoldersOfUnswept(new[] { "h1", "h3" }));
                StateSnapshotService.UpdateCycleAsync(100).GetAwaiter().GetResult();
                var slot = StateSnapshotService.GetSlots().First(s => s.Height == 100);

                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = "a:0", SmartContractUID = "vA", ScriptHex = "aa01", ValueSats = 1, Status = VaultCoinStatus.Spent }, held);
                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = "b:0", SmartContractUID = "vB", ValueSats = 700, Status = VaultCoinStatus.Unspent }, null); // under vB's first key
                Assert.Equal(new[] { "h3" }, BtcVaultKeys.HoldersOfUnswept(new[] { "h1", "h3" }));
                BtcAttestStore.WipeAll();
                Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Assert.Equal(new[] { "h1" }, BtcVaultKeys.HoldersOfUnswept(new[] { "h1", "h3" }));
                AssertUnsweptAsByTheCoins(BtcAttestStore.Db);
            }
            finally { Globals.TreisUpdating = updating; }
        }

        /// <summary>However many coins lie under a seat's replaced keys, none is read, and one amount is for each key.</summary>
        [Theory]
        [InlineData(20)]
        [InlineData(100)]
        public void ALeavingSeatsKeys_AreLookedUp_WithoutTheirCoins(int keys)
        {
            for (var i = 1; i <= keys; i++) Save(Key("aa" + i.ToString("x4"), "v" + i % 5, 10, 50, "leaving", "other" + i));
            var coins = Enumerable.Range(0, keys * 6).Select(n => new VaultCoinRow
            {
                Outpoint = n.ToString("x64") + ":0", SmartContractUID = "v" + (n % keys + 1) % 5, FreeOf = "v" + (n % keys + 1) % 5, ScriptHex = "aa" + (n % keys + 1).ToString("x4"),
                ValueSats = 5_000, Status = VaultCoinStatus.Unspent, CreatedInHeight = 1,
            }).ToList();
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(coins);
            var counts = CountedAttestStore.Install(DbContext.OpenAttestation); // the amounts are worked out as the store is opened
            BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db);
            counts.Reset();
            Assert.Equal(new[] { "leaving" }, BtcVaultKeys.HoldersOfUnswept(new[] { "leaving", "elsewhere" }));
            Assert.Equal(0, counts.Documents(BtcAttestStore.Coins));
            Assert.Equal(0, counts.Documents(BtcAttestStore.Scripts));
            Assert.InRange(counts.Documents(BtcAttestStore.HeldByKey), 1, 2);                       // found at the first key: the rest are not read

            Assert.Equal(1, BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).UpdateMany("{ Status: 'Spent', FreeOf: null }", "_id = '" + 0.ToString("x64") + ":0'"));
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).UpdateMany("{ Status: 'Spent', FreeOf: null }", "1 = 1");
            for (var i = 1; i <= keys; i++) // what is held now is another seat's
            {
                var key = BtcAttestStore.ScriptRow("aa" + i.ToString("x4"))!;
                Save(Key("bb" + i.ToString("x4"), key.SmartContractUID, 10, 50, "someone"));
                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = i.ToString("x64") + ":1", SmartContractUID = key.SmartContractUID, ScriptHex = "bb" + i.ToString("x4"), ValueSats = 5_000, Status = VaultCoinStatus.Pinned }, null);
            }
            BtcAttestStore.RebuildHeldByKey();
            BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db);
            counts.Reset();
            Assert.Empty(BtcVaultKeys.HoldersOfUnswept(new[] { "leaving" }));
            Assert.Equal(0, counts.Documents(BtcAttestStore.Coins));
            Assert.Equal(0, counts.Documents(BtcAttestStore.Scripts));
            Assert.Equal(keys, counts.Documents(BtcAttestStore.HeldByKey));                         // every key with coins, once
        }
    }
}
