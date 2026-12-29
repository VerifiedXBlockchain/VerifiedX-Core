using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The key holder index behind BtcVaultKeys.FirstBlockNotListing answers as reading every key row did, for every address
    /// and every pair of heights, whatever wrote the rows; <see cref="Scan"/> is that read, kept as it was.
    /// </summary>
    internal static class KeyHolderIndexOracle
    {
        /// <summary>FirstBlockNotListing as it read the key rows before the index: every key, its holders checked in memory.</summary>
        internal static long Scan(string address, long from, long until, LiteDatabase? db = null)
        {
            if (from >= until) return from;
            var spans = (db ?? BtcAttestStore.Db).GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts)
                .Find(x => x.RetiredAtVfxHeight == 0 || x.RetiredAtVfxHeight >= from)
                .Where(k => BtcVaultKeys.Holders(k).Contains(address, StringComparer.Ordinal))
                .Select(k => (First: k.CreatedAtVfxHeight + 1, Last: k.RetiredAtVfxHeight == 0 ? long.MaxValue : k.RetiredAtVfxHeight))
                .Where(s => s.First <= s.Last)
                .OrderBy(s => s.First).ToList();
            var at = from;
            foreach (var (first, last) in spans)
            {
                if (first > at) break;
                if (last == long.MaxValue) return long.MaxValue;
                at = Math.Max(at, last + 1);
                if (at >= until) return until;
            }
            return at;
        }

        /// <summary>
        /// Every holder of every key row (and an address no key lists), at every pair of heights around each key's first and
        /// last block: the index's answer is the scan's. Returns how many answers were compared.
        /// </summary>
        internal static int AssertMatchesTheScan(LiteDatabase? db = null)
        {
            var keys = (db ?? BtcAttestStore.Db).GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll().ToList();
            var addresses = keys.SelectMany(BtcVaultKeys.Holders).Append("xNoKeyListsThis").Distinct(StringComparer.Ordinal).ToList();
            var heights = new SortedSet<long> { 0, 1, 10_000_000 };
            foreach (var key in keys)
            {
                foreach (var d in new long[] { -1, 0, 1, 2 }) heights.Add(Math.Max(0, key.CreatedAtVfxHeight + d));
                if (key.RetiredAtVfxHeight > 0)
                    foreach (var d in new long[] { -1, 0, 1, 2 }) heights.Add(Math.Max(0, key.RetiredAtVfxHeight + d));
            }
            var compared = 0;
            foreach (var address in addresses)
                foreach (var from in heights)
                    foreach (var until in heights)
                    {
                        var scanned = Scan(address, from, until, db);
                        var indexed = BtcVaultKeys.FirstBlockNotListing(address, from, until, db);
                        Assert.True(scanned == indexed, $"FirstBlockNotListing({address}, {from}, {until}) = {indexed}; the scan of the key rows reads {scanned}");
                        compared++;
                    }
            return compared;
        }
    }

    [Collection("DbContextSequential")]
    public class BtcVaultKeysHolderIndexTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public BtcVaultKeysHolderIndexTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"keyindex_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static VaultDepositScriptRow Key(string script, string vault, long createdAt, long retiredAt = 0, params string[] holders) => new()
        {
            ScriptHex = script, SmartContractUID = vault, KeyUID = vault + "-" + script, DepositAddress = "bc1q" + script,
            Holders = holders.Length == 0 ? null : holders.ToList(), MinSigners = 2, CreatedAtVfxHeight = createdAt, RetiredAtVfxHeight = retiredAt,
        };

        private static void Save(VaultDepositScriptRow key) => BtcAttestStore.SaveScript(key);

        private static void Retire(string script, long at)
        {
            var key = BtcAttestStore.ScriptRow(script)!;
            key.RetiredAtVfxHeight = at;
            BtcAttestStore.SaveScript(key);
        }

        private static string NewAddress() => AccountData.GetHumanAddress("04" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(64)).ToLowerInvariant());

        /// <summary>
        /// A key's row can name far more holders than a key ceremony has, and in names of any length. The index and the sets of holders keep the
        /// addresses among them alone, and answer for each as the rows do: also for one that comes last.
        /// </summary>
        [Fact]
        public void AVeryLongListOfNames_IsAnsweredAsTheRowsDo_AndOnlyItsAddressesAreKept()
        {
            var db = BtcAttestStore.Db;
            var (last, first, beside, few, nobody) = (NewAddress(), NewAddress(), NewAddress(), NewAddress(), NewAddress());
            var made = Enumerable.Range(0, 23_000).Select(i => "x" + i.ToString("D5").Replace('0', 'a') + new string('y', 28)).ToArray();
            Save(Key("aa", "v1", 100, 250, made.Prepend(first).Append(last).ToArray()));
            Save(Key("bb", "v1", 250, 0, few, beside));                                                // the key made after it
            Save(Key("cc", "v2", 300, 0, new string('z', 1_100_000), last));                           // few names, one of them long
            Save(Key("dd", "v3", 120, 180, made.Append(few).ToArray()));
            var named = Key("ee", "v4", 130);                                                          // no names, and a key's text of any length
            named.GroupKeyHex = new string('a', 1_100_000);
            Save(named);

            var heights = new long[] { 0, 99, 100, 101, 119, 121, 180, 181, 249, 250, 251, 252, 299, 300, 301, 10_000 };
            foreach (var address in new[] { last, first, beside, few, nobody })
                foreach (var from in heights)
                    foreach (var until in heights)
                        Assert.Equal(KeyHolderIndexOracle.Scan(address, from, until), BtcVaultKeys.FirstBlockNotListing(address, from, until));
            Assert.Equal(251, BtcVaultKeys.FirstBlockNotListing(last, 101, 10_000));                   // held until the key it is last of is retired
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing(last, 301, 10_000));

            var index = BtcVaultKeys.KeyHolderIndex.Of(db);
            Assert.True(new[] { last, first, beside, few }.ToHashSet().SetEquals(index.Listing.Keys));
            Assert.Null(Assert.Single(index.HoldersFromContract).Key.GroupKeyHex);

            foreach (var script in new[] { "aa", "cc" })
                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = script + ":0", SmartContractUID = "v1", ValueSats = 50_000, Status = VaultCoinStatus.Unspent, ScriptHex = script }, null);
            VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.ForgetForTests();
            try
            {
                Assert.True(new[] { last, first, beside, few }.ToHashSet().SetEquals(VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.RecordedHolders()));
                Assert.True(new[] { last, first }.ToHashSet().SetEquals(VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.LiveHolders()));
            }
            finally { VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.ForgetForTests(); }
        }

        /// <summary>The quick look at a name passes every address, and nothing else that the full check refuses for its characters, length or checksum.</summary>
        [Fact]
        public void TheQuickLookAtAName_PassesWhatTheFullCheckPasses()
        {
            var random = new Random(1);
            var passed = 0;
            for (var i = 0; i < 3_000; i++)
            {
                var address = NewAddress();
                var spoiled = address.ToCharArray();
                spoiled[random.Next(spoiled.Length)] = "0OIl1xyzRB9".ToCharArray()[random.Next(11)];
                foreach (var name in new[] { address, new string(spoiled), address[..^1], address + "1", "1" + address, new string('z', 26 + i % 10), new string('1', 26 + i % 10), "" })
                {
                    var full = VerifiedXCore.Utilities.AddressValidateUtility.ValidateRBXAddress(name);
                    var quick = VerifiedXCore.Utilities.AddressValidateUtility.CanBeAddress(name);
                    Assert.True(quick || !full, name);
                    // (The full check asks besides for the one spelling of the bytes, which leading ones and zero bytes can break.)
                    if (quick && !full) Assert.StartsWith("1", name);
                    if (full) passed++;
                }
            }
            Assert.True(passed >= 3_000);
        }

        /// <summary>A key of the largest ceremony keeps every name its row has, whatever the names are.</summary>
        [Fact]
        public void TheLargestCeremonysHolders_AreAllKept()
        {
            var names = Enumerable.Range(0, VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants).Select(i => $"xHolder{i:D4}").ToArray();
            Save(Key("aa", "v1", 100, 0, names));
            Assert.True(names.ToHashSet().SetEquals(BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db).Listing.Keys));
        }

        /// <summary>
        /// Keys of one first block, re-keys in one block, a key recorded retired, a key recorded without holders, chained and
        /// gapped keys: the index answers as the scan at every step, and is built again after each kind of write.
        /// </summary>
        [Fact]
        public void TheIndex_AnswersAsTheScan_AfterEveryKindOfWrite()
        {
            var db = BtcAttestStore.Db;
            Assert.True(KeyHolderIndexOracle.AssertMatchesTheScan() > 0);                   // no keys at all

            // Two vaults' keys recorded by one block, both listing xA: the one retired first saved last, its script first.
            Save(Key("ff10", "vB", createdAt: 100, retiredAt: 0, "xA", "xB", "xC"));
            Save(Key("0a10", "vA", createdAt: 100, retiredAt: 150, "xA", "xC", "xD"));
            // A gap, then a chain: K1 retired by the block that records K2, K3 recorded before K2 is retired.
            Save(Key("1101", "vC", createdAt: 200, retiredAt: 300, "xE", "xF"));
            Save(Key("1102", "vC", createdAt: 300, retiredAt: 0, "xE", "xG"));
            Save(Key("2201", "vD", createdAt: 350, retiredAt: 0, "xE", "xH"));
            Save(Key("3301", "vE", createdAt: 500, retiredAt: 0, "xE", "xE", "xI"));     // the address twice
            // A key made on another branch, recorded retired by its own block; and one recorded without its holders.
            Save(Key("4401", "vC", createdAt: 300, retiredAt: 300, "xE", "xJ"));
            Save(Key("5501", "vNoContract", createdAt: 120));
            var compared = KeyHolderIndexOracle.AssertMatchesTheScan();
            Assert.True(compared > 1_000, $"only {compared} answers compared");

            // Unchanged rows: the same index serves every read.
            var built = BtcVaultKeys.KeyHolderIndex.Of(db);
            Assert.Same(built, BtcVaultKeys.KeyHolderIndex.Of(db));

            // A re-key's block: one key retired, the next recorded.
            Retire("1102", 420);
            Save(Key("1103", "vC", createdAt: 420, retiredAt: 0, "xG", "xK"));
            Assert.NotSame(built, BtcVaultKeys.KeyHolderIndex.Of(db));
            KeyHolderIndexOracle.AssertMatchesTheScan();
            Assert.Equal(301, BtcVaultKeys.FirstBlockNotListing("xF", 201, 10_000));               // K1 only
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xG", 301, 10_000));     // K2, then K3 from its block on
            Assert.Equal(301, BtcVaultKeys.FirstBlockNotListing("xJ", 301, 10_000));               // the key recorded retired lists it for no block

            // A row inserted without the store (only a test writes so): the row count moves, and the index is built again.
            db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Insert(Key("6601", "vF", createdAt: 600, retiredAt: 0, "xL"));
            KeyHolderIndexOracle.AssertMatchesTheScan();
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xL", 601, 10_000));

            // A rollback of the databases' open writes may take key rows back: the index is built again.
            built = BtcVaultKeys.KeyHolderIndex.Of(db);
            DbContext.Rollback("BtcVaultKeysHolderIndexTests");
            Assert.NotSame(built, BtcVaultKeys.KeyHolderIndex.Of(db));
            KeyHolderIndexOracle.AssertMatchesTheScan();

            // The tables wiped (a rebuild): no key lists anyone.
            BtcAttestStore.WipeAll();
            KeyHolderIndexOracle.AssertMatchesTheScan();
            Assert.Equal(120, BtcVaultKeys.FirstBlockNotListing("xA", 120, 10_000));

            // A database opened again is read afresh.
            Save(Key("7701", "vG", createdAt: 700, retiredAt: 0, "xM"));
            DbContext.CloseDB();
            DbContext.Initialize();
            KeyHolderIndexOracle.AssertMatchesTheScan();
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xM", 701, 10_000));
        }

        /// <summary>A key read for a database the node replays into is that database's, not the live one's.</summary>
        [Fact]
        public void EachDatabase_HasItsOwnIndex()
        {
            Save(Key("8801", "vH", createdAt: 100, retiredAt: 0, "xA"));
            using var scratch = new LiteDatabase(new MemoryStream());
            BtcAttestStore.SaveScript(Key("8801", "vH", createdAt: 100, retiredAt: 200, "xA"), scratch);
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xA", 101, 10_000));
            Assert.Equal(201, BtcVaultKeys.FirstBlockNotListing("xA", 101, 10_000, scratch));
            KeyHolderIndexOracle.AssertMatchesTheScan();
            KeyHolderIndexOracle.AssertMatchesTheScan(scratch);
        }
    }
}
