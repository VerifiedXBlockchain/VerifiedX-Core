using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The replaced key a re-key was made for, and the keys recorded beside it, are looked up by name (BtcAttestStore.ReplacedKeysNamed,
    /// SiblingsOf) and are the ones a walk over every key of the vault finds; <see cref="TargetByEveryKey"/> is that walk, kept as it was.
    /// </summary>
    public partial class BtcVaultKeysHolderIndexTests
    {
        /// <summary>The names worked out from the rows as they are now.</summary>
        private static void KeepTargets(LiteDatabase db) => BtcAttestStore.RebuildKeyCoins(db);

        private static VaultDepositScriptRow? TargetByEveryKey(string vault, string hex, VaultDepositScriptRow current, long height, LiteDatabase db)
        {
            if (height < Globals.SiblingKeyHeight) return null;
            if (current.RekeyDueSinceVfxHeight > 0 && current.RekeyDueSinceVfxHeight <= height && BtcVaultKeys.NextKeyHex(current) == hex) return null;
            return BtcAttestStore.ScriptRowsForVault(vault, db).FirstOrDefault(k =>
                k.RetiredAtVfxHeight > 0 && k.SiblingOfScriptHex == null && k.RekeyDueSinceVfxHeight > 0 && k.RekeyDueSinceVfxHeight <= height
                && BtcVaultKeys.NextKeyHex(k) == hex);
        }

        private static readonly Dictionary<string, string> ProofsNaming = new();

        private static BtcRekey RekeyNaming(string vault, string hex)
        {
            if (!ProofsNaming.TryGetValue(hex, out var proof))
                ProofsNaming[hex] = proof = FrostDkgAttestation.BuildProof(hex + ":1760000000", "aa", "bc1p", "leader", 2, new[] { "one", "two" }, Array.Empty<FrostDkgAttestation.Attestation>());
            Assert.Equal(hex + ":1760000000", FrostDkgAttestation.ParseProof(proof)!.ContractUID);
            return new BtcRekey { ContractUID = vault, DKGProof = proof };
        }

        /// <summary>For each vault and each name one of the keys gives its successor, at several heights: the key every key of the vault gives.</summary>
        private static (int Found, int OfSeveral, int Siblings) AssertTargetsAsByEveryKey(IReadOnlyCollection<string> vaults, IReadOnlyCollection<string> scripts, LiteDatabase db)
        {
            int found = 0, ofSeveral = 0, siblings = 0;
            var all = db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll().ToList();
            var names = all.Select(BtcVaultKeys.NextKeyHex).Append(new string('0', 32)).Distinct().ToList();
            foreach (var vault in vaults)
            {
                var keys = BtcAttestStore.ScriptRowsForVault(vault, db);
                foreach (var script in scripts)
                {
                    var beside = keys.Where(k => k.SiblingOfScriptHex == script).Select(k => k.ScriptHex).ToList();
                    Assert.Equal(beside, BtcAttestStore.SiblingsOf(script, vault, db).Where(k => k.SiblingOfScriptHex == script).Select(k => k.ScriptHex));
                    siblings += beside.Count;
                }
                if (BtcAttestStore.ScriptRowForVault(vault, db) is not { } current) continue;
                foreach (var hex in names)
                    foreach (var height in new[] { 15L, 45, 70 })
                    {
                        var walked = TargetByEveryKey(vault, hex, current, height, db);
                        var named = BtcVaultKeys.SiblingTarget(RekeyNaming(vault, hex), current, height, db);
                        Assert.True(walked?.ScriptHex == named?.ScriptHex, $"{hex} of {vault} at {height}: every key gives {walked?.ScriptHex ?? "none"}, the names {named?.ScriptHex ?? "none"}");
                        if (walked == null) continue;
                        found++;
                        if (keys.Count(k => k.RetiredAtVfxHeight > 0 && k.SiblingOfScriptHex == null && k.RekeyDueSinceVfxHeight > 0 && BtcVaultKeys.NextKeyHex(k) == hex) > 1) ofSeveral++;
                    }
            }
            return (found, ofSeveral, siblings);
        }

        /// <summary>
        /// Keys at random, in vaults whose names differ in case alone: due before the height their successor's name no longer says the block
        /// and after it, several of one generation, recorded beside another, due but not replaced and never due. After every few writes, inside
        /// a transaction and once it is taken back, after a wipe, and in a store opened again, last used by a build without the names.
        /// </summary>
        [Theory]
        [InlineData("en-US/IgnoreCase")]
        [InlineData("da-DK/IgnoreCase")]
        [InlineData("en-US/None")]
        public void TheKeyAReKeyWasMadeFor_IsTheOneEveryKeyOfTheVaultGives(string order)
        {
            var heights = (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            var vaults = new[] { "aa:1", "AA:1", "ab:1", "v:" + new string('a', 210), "v:" + new string('A', 210) };
            var scripts = Enumerable.Range(0, 30).Select(i => new[] { "aa", "a1", "0f", "ff" }[i % 4] + i.ToString("x2")).ToArray();
            var random = new Random(1295);
            var db = OpenHeld("named.db", order);
            int found = 0, ofSeveral = 0, siblings = 0;
            try
            {
                (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = (20, 40);
                VaultDepositScriptRow AKey()
                {
                    var script = scripts[random.Next(scripts.Length)];
                    var key = BtcAttestStore.ScriptRow(script, db) ?? Key(script, vaults[random.Next(vaults.Length)], createdAt: random.Next(5, 40));
                    key.Generation = random.Next(3);
                    key.RekeyDueSinceVfxHeight = new[] { 0L, 10, 30, 39, 40, 41, 60 }[random.Next(7)];
                    key.RetiredAtVfxHeight = random.Next(5) == 0 ? 0 : 50;
                    key.SiblingOfScriptHex = random.Next(4) == 0 ? scripts[random.Next(scripts.Length)] : null;
                    return key;
                }
                void Write() => BtcAttestStore.SaveScript(AKey(), db);
                void Check()
                {
                    var (f, s, b) = AssertTargetsAsByEveryKey(vaults, scripts, db);
                    (found, ofSeveral, siblings) = (found + f, ofSeveral + s, siblings + b);
                }

                KeepTargets(db);
                Check(); // nothing stored
                for (var round = 0; round < 40; round++)
                {
                    for (var n = random.Next(1, 4); n > 0; n--) Write();
                    KeepTargets(db);
                    Check();
                    if (round % 9 == 4)
                    {
                        Assert.True(db.BeginTrans());
                        for (var n = 0; n < 4; n++) Write();
                        KeepTargets(db);
                        Check();
                        Assert.True(db.Rollback());
                        Check();
                    }
                    if (round == 20)
                    {
                        BtcAttestStore.WipeAll(db);
                        Assert.Empty(db.GetCollection(BtcAttestStore.RekeyTargets).FindAll());
                        for (var n = 0; n < 20; n++) Write();
                        KeepTargets(db);
                        Check();
                    }
                    if (round % 15 != 10) continue;
                    // A build before the names were kept writes the keys alone, and leaves what it finds beside them.
                    for (var n = 0; n < 6; n++) db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Upsert(AKey());
                    db.Dispose();
                    db = OpenHeld("named.db");
                    Check();
                }
            }
            finally
            {
                db.Dispose();
                (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = heights;
            }
            Assert.True(found > 200 && ofSeveral > 20 && siblings > 100, $"{found} keys found, {ofSeveral} of several with the name, {siblings} beside another");
        }

        [Fact]
        public void AfterARestore_TheKeysNamedAreTheSnapshots()
        {
            var (updating, heights) = (Globals.TreisUpdating, (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight));
            try
            {
                Globals.TreisUpdating = false;
                (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = (1, 40);
                using var writing = StateWriteContext.WritingAt(100);
                VaultDepositScriptRow Replaced(string script, int generation, long due, string? beside = null)
                {
                    var key = Key(script, "vA", 10, 50, "h1");
                    (key.Generation, key.RekeyDueSinceVfxHeight, key.SiblingOfScriptHex) = (generation, due, beside);
                    return key;
                }
                Save(Replaced("aa01", 0, 30));
                Save(Replaced("aa02", 1, 45));
                Save(Replaced("aa03", 1, 0, beside: "aa01"));
                var current = Key("aa04", "vA", 50, 0, "h2");
                current.Generation = 2;
                Save(current);
                KeepTargets(BtcAttestStore.Db);
                string?[] Named() => new[] { Replaced("", 0, 30), Replaced("", 1, 45), Replaced("", 0, 31), Replaced("", 1, 44) }
                    .Select(k => BtcVaultKeys.SiblingTarget(RekeyNaming("vA", BtcVaultKeys.NextKeyHex(k)), current, 100, null)?.ScriptHex).ToArray();
                var (saved, others) = (new[] { "aa01", "aa02", null, "aa02" }, new[] { null, null, "aa01", null }); // from height 40 whatever the block
                Assert.Equal(saved, Named());
                Assert.DoesNotContain(BtcAttestStore.RekeyTargets, BtcAttestStore.AllCollections);
                Assert.DoesNotContain(StateSnapshotService.CommittedSources, s => s.Coll == BtcAttestStore.RekeyTargets); // no part of the state's commitment
                StateSnapshotService.UpdateCycleAsync(100).GetAwaiter().GetResult();
                var slot = StateSnapshotService.GetSlots().First(s => s.Height == 100);

                Save(Replaced("aa01", 0, 31));
                Save(Replaced("aa02", 1, 0));
                Save(Replaced("aa03", 1, 0));
                KeepTargets(BtcAttestStore.Db);
                Assert.Equal(others, Named());
                Assert.Empty(BtcAttestStore.SiblingsOf("aa01", "vA", null));
                BtcAttestStore.WipeAll();
                Assert.Equal(new string?[4], Named());
                Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Assert.Equal(saved, Named());
                Assert.Equal("aa03", Assert.Single(BtcAttestStore.SiblingsOf("aa01", "vA", null)).ScriptHex);
            }
            finally { (Globals.TreisUpdating, (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight)) = (updating, heights); }
        }

        /// <summary>However many keys the vault has replaced, the one a re-key names is read, and those recorded beside it.</summary>
        [Theory]
        [InlineData(200)]
        [InlineData(1_000)]
        public void TheKeyAReKeyWasMadeFor_IsReadAlone(int keys)
        {
            var heights = (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            try
            {
                (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = (1, 1);
                var rows = Enumerable.Range(1, keys).Select(i =>
                {
                    var key = Key("aa" + i.ToString("x4"), "vA", 10, 50, "h" + i % 9);
                    (key.Generation, key.RekeyDueSinceVfxHeight) = (i, 40);
                    if (i > keys - 3) (key.Generation, key.SiblingOfScriptHex) = (8, "aa0007");
                    return key;
                }).ToList();
                var current = Key("bb", "vA", 50, 0, "h1");
                current.Generation = keys + 1;
                BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).InsertBulk(rows.Append(current));
                var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
                Assert.Equal("aa0007", BtcVaultKeys.SiblingTarget(RekeyNaming("vA", BtcVaultKeys.NextKeyHex(rows[6])), current, 100, null)!.ScriptHex);
                Assert.Equal(1, counts.Documents(BtcAttestStore.Scripts));
                Assert.InRange(counts.Documents(BtcAttestStore.RekeyTargets), 1, 2); // by either name
                counts.Reset();
                Assert.Equal(3, BtcAttestStore.SiblingsOf("aa0007", "vA", null).Count);
                Assert.Equal((3L, 3L), (counts.Documents(BtcAttestStore.Scripts), counts.Documents(BtcAttestStore.RekeyTargets)));
            }
            finally { (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = heights; }
        }
    }
}
