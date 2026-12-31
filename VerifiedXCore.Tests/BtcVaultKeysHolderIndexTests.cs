using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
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
    public partial class BtcVaultKeysHolderIndexTests : IDisposable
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

        /// <summary>The check for long lists of names answers as the full check of an address does.</summary>
        [Fact]
        public void TheCheckForLongListsOfNames_AnswersAsTheFullOne()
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
                    Assert.Equal(full, VerifiedXCore.Utilities.AddressValidateUtility.IsAddressAmongNames(name));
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

            // Roll back an actual key change. Both the private answer and the fresh shared answer must match the rows.
            built = BtcVaultKeys.KeyHolderIndex.Of(db);
            Assert.True(db.BeginTrans());
            try
            {
                Retire("6601", 700);
                Assert.Equal(701, BtcVaultKeys.FirstBlockNotListing("xL", 601, 10_000));
            }
            finally { DbContext.Rollback("BtcVaultKeysHolderIndexTests"); }
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xL", 601, 10_000));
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

        [Fact]
        public void AHolderHasOneRangePerContinuousListingAndKeepsTheScansStoppingPoint()
        {
            // Two touching spans and an overlap. Then a gap and a finite span that overlaps a current one.
            Save(Key("3301", "vC", 25, 50, "xA"));
            Save(Key("1101", "vA", 10, 20, "xA"));
            Save(Key("2201", "vB", 20, 30, "xA", "xB", "xA"));
            Save(Key("4401", "vD", 55, 70, "xA"));
            Save(Key("5501", "vE", 60, 0, "xA"));
            Assert.Equal(51, BtcVaultKeys.FirstBlockNotListing("xA", 11, 100));
            Assert.Equal(31, BtcVaultKeys.FirstBlockNotListing("xB", 21, 100));
            Assert.Equal(11, BtcVaultKeys.FirstBlockNotListing("xB", 11, 100));
            Assert.Equal(54, BtcVaultKeys.FirstBlockNotListing("xA", 54, 100));
            Assert.Equal(71, BtcVaultKeys.FirstBlockNotListing("xA", 61, 71));
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xA", 61, 72));
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xA", 71, 90));
            KeyHolderIndexOracle.AssertMatchesTheScan();
            Assert.Equal(2, BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db).Listing["xA"].Length);

            Retire("5501", 75);
            KeyHolderIndexOracle.AssertMatchesTheScan();
            Assert.Equal(76, BtcVaultKeys.FirstBlockNotListing("xA", 56, 100));
            Assert.Equal(2, BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db).Listing["xA"].Length);
        }

        [Fact]
        public void ManyListingsAtOneHeightLeaveOneRangeAndRetainTheOrderOfTheKeys()
        {
            Save(Key("0001", "retired", 10, 60, "finiteFirst"));
            Save(Key("0002", "open", 10, 0, "finiteFirst", "openFirst"));
            for (var i = 3; i < 67; i++)
                Save(Key(i.ToString("x4"), "v" + i, 10, 90, "finiteFirst", "openFirst"));
            Assert.Equal(40, BtcVaultKeys.FirstBlockNotListing("finiteFirst", 20, 40));
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("openFirst", 20, 40));
            KeyHolderIndexOracle.AssertMatchesTheScan();
            var index = BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db);
            Assert.Single(index.Listing["finiteFirst"]);
            Assert.Single(index.Listing["openFirst"]);
        }

        [Fact]
        public void ContractHoldersJoinTheRecordedRangesAtTheKeysOriginalPosition()
        {
            const string vault = "vContract:1";
            Save(Key("0001", "before", 10, 40, "xBefore"));
            Save(Key("0002", vault, 10));
            Save(Key("0003", "after", 10, 60, "xAfter"));
            Save(Key("0004", "overlap", 20, 30, "xBefore", "xAfter"));
            var index = BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db);
            Assert.Equal(40, BtcVaultKeys.FirstBlockNotListing("xAfter", 11, 40));

            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = vault, MinterAddress = "xMinter", OwnerAddress = "xMinter",
                ContractData = VbtcTestContracts.VaultContractData(vault, "xMinter", "bc1q0002",
                    snapshot: new[] { "xBefore", "xAfter", "xContractOnly" }),
            });
            Assert.Same(index, BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db));
            Assert.Equal(40, BtcVaultKeys.FirstBlockNotListing("xBefore", 11, 40));
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xAfter", 11, 40));
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xContractOnly", 11, 40));
            KeyHolderIndexOracle.AssertMatchesTheScan();

            Retire("0002", 35);
            Save(Key("0005", "later", 35, 65, "xContractOnly"));
            Assert.Equal(66, BtcVaultKeys.FirstBlockNotListing("xContractOnly", 11, 100));
            Assert.Equal(61, BtcVaultKeys.FirstBlockNotListing("xAfter", 11, 100));
            KeyHolderIndexOracle.AssertMatchesTheScan();
        }

        private static string? DueByScan(string uid)
        {
            var hex = uid.Substring(0, 32).ToLowerInvariant();
            foreach (var key in BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll())
                if (key.RetiredAtVfxHeight == 0 && key.RekeyDueSinceVfxHeight > 0 && BtcVaultKeys.NextKeyHex(key) == hex)
                    return key.SmartContractUID;
            return null;
        }

        private static void CheckBothLookups(params string[] uids)
        {
            KeyHolderIndexOracle.AssertMatchesTheScan();
            foreach (var uid in uids)
                Assert.Equal(DueByScan(uid), BtcVaultKeys.DueKeyClaiming(uid));
        }

        [Fact]
        public void RepeatedDueKeyLookupsUseTheSameRowsAsTheHolderIndex()
        {
            var prior = Globals.ReplacedKeyCoinsHeight;
            try
            {
                Globals.ReplacedKeyCoinsHeight = long.MaxValue;
                var due = Key("1101", "vA", 10, 0, "xA");
                due.RekeyDueSinceVfxHeight = 20;
                Save(due);
                Save(Key("2201", "vB", 10, 0, "xB"));
                var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
                var uid = BtcVaultKeys.NextKeyHex(due) + ":1";
                var other = new string('0', 32) + ":1";
                Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xA", 11, 60));
                counts.Reset();
                for (var i = 0; i < 32; i++)
                {
                    Assert.Equal("vA", BtcVaultKeys.DueKeyClaiming(uid.ToUpperInvariant()));
                    Assert.Null(BtcVaultKeys.DueKeyClaiming(other));
                }
                Assert.Equal(0, counts.Queries(BtcAttestStore.Scripts));

                // The spelling of the successor also depends on the existing network setting.
                Globals.ReplacedKeyCoinsHeight = 1;
                var changed = BtcVaultKeys.NextKeyHex(due) + ":1";
                Assert.NotEqual(uid, changed);
                Assert.Null(BtcVaultKeys.DueKeyClaiming(uid));
                Assert.Equal("vA", BtcVaultKeys.DueKeyClaiming(changed));
                CheckBothLookups(uid, other, changed);
            }
            finally { Globals.ReplacedKeyCoinsHeight = prior; }
        }

        [Fact]
        public async System.Threading.Tasks.Task HolderAndDueAnswersMatchTheScanAfterRollbackRetirementAndRestore()
        {
            var updating = Globals.TreisUpdating;
            try
            {
                Globals.TreisUpdating = false;
                var db = BtcAttestStore.Db;
                var first = Key("1101", "vA", 10, 0, "xA", "xB");
                first.RekeyDueSinceVfxHeight = 20;
                var next = Key("2201", "vB", 41, 0, "xB", "xC");
                next.RekeyDueSinceVfxHeight = 42;
                var a = BtcVaultKeys.NextKeyHex(first) + ":1";
                var b = BtcVaultKeys.NextKeyHex(next) + ":2";
                Save(first);
                CheckBothLookups(a, b);
                Assert.Equal("vA", BtcVaultKeys.DueKeyClaiming(a));
                StateTreiStatusService.SetSynced(40);
                await StateSnapshotService.UpdateCycleAsync(40);
                var slot = Assert.Single(StateSnapshotService.GetSlots(), s => s.Height == 40);

                Assert.True(db.BeginTrans());
                try
                {
                    Retire("1101", 41);
                    Save(next);
                    CheckBothLookups(a, b);
                    Assert.Null(BtcVaultKeys.DueKeyClaiming(a));
                    Assert.Equal("vB", BtcVaultKeys.DueKeyClaiming(b));
                }
                finally { Assert.True(db.Rollback()); }
                CheckBothLookups(a, b);
                Assert.Equal("vA", BtcVaultKeys.DueKeyClaiming(a));
                Assert.Null(BtcVaultKeys.DueKeyClaiming(b));

                Retire("1101", 41);
                Save(next);
                CheckBothLookups(a, b);
                Assert.Equal(42, BtcVaultKeys.FirstBlockNotListing("xA", 11, 100));
                Assert.Equal("vB", BtcVaultKeys.DueKeyClaiming(b));

                BtcAttestStore.WipeAll();
                CheckBothLookups(a, b);
                var empty = BtcVaultKeys.KeyHolderIndex.Of(db);
                Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Assert.NotSame(empty, BtcVaultKeys.KeyHolderIndex.Of(db));
                CheckBothLookups(a, b);
                Assert.Equal("vA", BtcVaultKeys.DueKeyClaiming(a));
                Assert.Null(BtcVaultKeys.DueKeyClaiming(b));
                Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xA", 11, 100));
                Assert.Equal(42, BtcVaultKeys.FirstBlockNotListing("xC", 42, 100));
            }
            finally { Globals.TreisUpdating = updating; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AHealthCountOfThirtyExitedHolders_BuildsTheirListingOnceBeforeWriting(bool slice)
        {
            var prior = (Globals.KeyShareHoldHeight, Globals.ValidatorBondHeight, Globals.CeremonyLivenessHeight, Globals.KeyClassRecordedHeight, Globals.RetiredKeyHealthHeight);
            try
            {
                Globals.KeyShareHoldHeight = Globals.ValidatorBondHeight = Globals.CeremonyLivenessHeight = Globals.RetiredKeyHealthHeight = 1;
                Globals.KeyClassRecordedHeight = slice ? 1 : long.MaxValue;
                const long exit = 100;
                var least = exit + ValidatorBond.LeastWaitAfter(exit);
                var height = (least + 99) / 100 * 100;
                Assert.True(height < exit + ValidatorBond.MostWaitAfter(exit));
                BtcAttestStore.SaveMeta(new AttestationMetaRow());
                var bonds = BtcAttestStore.Db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                for (int i = 1; i <= 30; i++)
                {
                    var holder = "exited" + i;
                    bonds.Insert(new ValidatorBondRow { Address = holder, BondedAtHeight = 2, FundedSinceHeight = 2, ExitHeight = exit });
                    // Half are retired before the end of the hold. Every key has a count to correct.
                    var key = Key(i.ToString("x4"), "vault" + i, 50, i % 2 == 0 ? 80 : 0, holder);
                    key.S3C = true;
                    key.MinSigners = 1;
                    key.HealthyHolders = 2;
                    Save(key);
                }

                using var reads = CountedAttestStore.Install(DbContext.OpenAttestation);
                if (slice) BtcVaultKeys.CountHealthSlice(height);
                else BtcVaultKeys.CheckHealth(height);
                Assert.Equal(1, reads.AllScriptReads);
                for (var i = 1; i <= 30; i++)
                {
                    var key = BtcAttestStore.ScriptRow(i.ToString("x4"))!;
                    Assert.Equal(height, key.HealthCheckedAtVfxHeight);
                    Assert.Equal(i % 2, key.HealthyHolders);
                    Assert.Equal(i % 2 == 0, key.StrandedSinceVfxHeight == height);
                    Assert.Equal(KeyHolderIndexOracle.Scan("exited" + i, least, height + 1), BtcVaultKeys.FirstBlockNotListing("exited" + i, least, height + 1));
                }
            }
            finally { (Globals.KeyShareHoldHeight, Globals.ValidatorBondHeight, Globals.CeremonyLivenessHeight, Globals.KeyClassRecordedHeight, Globals.RetiredKeyHealthHeight) = prior; }
        }

        [Fact]
        public void RepeatedUnlockChecks_ReadNoKeyRowsOrCountsUntilAKeyChanges()
        {
            var prior = Globals.KeyShareHoldHeight;
            try
            {
                Globals.KeyShareHoldHeight = 1;
                const long exit = 100;
                var first = exit + ValidatorBond.LeastWaitAfter(exit);
                var last = exit + ValidatorBond.MostWaitAfter(exit);
                Assert.True(first < last);
                for (var i = 1; i <= 256; i++)
                    Save(Key(i.ToString("x4"), "v" + i, 50, 0, "holder" + i));
                var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
                Assert.Equal(last, ValidatorBond.UnlockAt("holder1", exit, out var latest));
                Assert.True(latest);
                Assert.True(counts.Documents(BtcAttestStore.Scripts) >= 256);
                counts.Reset();
                for (var i = 1; i <= 256; i++)
                {
                    Assert.Equal(last, ValidatorBond.UnlockAt("holder" + i, exit, out latest));
                    Assert.True(latest);
                    Assert.Equal(first, ValidatorBond.UnlockAt("absent" + i, exit, out latest));
                    Assert.False(latest);
                }
                Assert.Equal(0, counts.Queries(BtcAttestStore.Scripts));
                Retire("0001", first);
                counts.Reset();
                Assert.Equal(first + 1, ValidatorBond.UnlockAt("holder1", exit, out latest));
                Assert.False(latest);
                Assert.Equal(0, counts.Documents(BtcAttestStore.Scripts)); // the key is taken over from the save
                counts.Reset();
                Assert.Equal(last, ValidatorBond.UnlockAt("holder2", exit, out latest));
                Assert.True(latest);
                Assert.Equal(0, counts.Queries(BtcAttestStore.Scripts));
            }
            finally { Globals.KeyShareHoldHeight = prior; }
        }

        [Fact]
        public void DirectKeyWrites_InvalidateTheIndexEvenWhenCountAndHeightStayTheSame()
        {
            var store = BtcAttestStore.Db;
            var scripts = store.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts);
            var key = Key("7701", "vG", 700, 0, "xM");
            scripts.Insert(key);
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xM", 701, 10_000));
            key.RetiredAtVfxHeight = 800;
            Assert.True(scripts.Update(key));
            Assert.Equal(801, BtcVaultKeys.FirstBlockNotListing("xM", 701, 10_000));
            Assert.True(store.BeginTrans());
            try
            {
                Assert.True(scripts.Delete(key.ScriptHex));
                Assert.Equal(701, BtcVaultKeys.FirstBlockNotListing("xM", 701, 10_000));
            }
            finally { store.Rollback(); }
            Assert.Equal(801, BtcVaultKeys.FirstBlockNotListing("xM", 701, 10_000));
            var built = BtcVaultKeys.KeyHolderIndex.Of(store);
            Assert.True(store.BeginTrans());
            try { BtcAttestStore.SaveMeta(new AttestationMetaRow { TipHeight = 710 }); }
            finally { store.Commit(); }
            Assert.Same(built, BtcVaultKeys.KeyHolderIndex.Of(store));
            Assert.True(store.BeginTrans());
            try
            {
                key.RetiredAtVfxHeight = 850;
                Assert.True(scripts.Update(key));
                Assert.Equal(851, BtcVaultKeys.FirstBlockNotListing("xM", 701, 10_000));
            }
            finally { store.Commit(); }
            Assert.NotSame(built, BtcVaultKeys.KeyHolderIndex.Of(store));
            Assert.Equal(851, BtcVaultKeys.FirstBlockNotListing("xM", 701, 10_000));
            KeyHolderIndexOracle.AssertMatchesTheScan();
        }

        [Fact]
        public void RefusedBlocksWithoutKeyWrites_KeepTheHolderAndDueAnswersWithoutReadingRows()
        {
            var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            var db = BtcAttestStore.Db;
            var due = Key("1101", "vA", 10, 0, "xA");
            due.RekeyDueSinceVfxHeight = 20;
            Save(due);
            var uid = BtcVaultKeys.NextKeyHex(due) + ":1";
            var shared = BtcVaultKeys.KeyHolderIndex.Of(db);
            counts.Reset();
            for (var i = 0; i < 3; i++)
            {
                var version = BtcAttestStore.ScriptsVersion;
                Assert.True(db.BeginTrans());
                try { BtcAttestStore.SaveMeta(new AttestationMetaRow { TipHeight = 40 + i }); }
                finally { DbContext.Rollback("BtcVaultKeysHolderIndexTests", "block refused before writing keys"); }
                Assert.True(BtcAttestStore.ScriptsVersion > version);
                Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xA", 11, 100));
                Assert.Equal("vA", BtcVaultKeys.DueKeyClaiming(uid));
            }
            Assert.Equal(0, counts.Queries(BtcAttestStore.Scripts));
            Assert.Equal(0, counts.Documents(BtcAttestStore.Scripts));
            Assert.Same(shared, BtcVaultKeys.KeyHolderIndex.Of(db));

            Assert.True(db.BeginTrans());
            try { Retire("1101", 41); }
            finally { DbContext.Rollback("BtcVaultKeysHolderIndexTests", "discard key retirement"); }
            counts.Reset();
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xA", 11, 100));
            Assert.Equal(1, counts.Documents(BtcAttestStore.Scripts));
            Retire("1101", 41);
            counts.Reset();
            Assert.Equal(42, BtcVaultKeys.FirstBlockNotListing("xA", 11, 100));
            Assert.Equal(0, counts.Documents(BtcAttestStore.Scripts)); // taken over from the save
        }

        [Fact]
        public void AReaderThatStopsWaiting_BuildsPrivatelyAndLeavesTheSharedBuildInPlace()
        {
            var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            var db = BtcAttestStore.Db;
            Save(Key("1101", "vA", 10, 20, "xA"));
            using var opened = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var prior = StoreRoom.OpenForTests;
            BtcVaultKeys.KeyHolderIndex? published = null;
            Exception? error = null;
            var builder = new Thread(() => error = Record.Exception(() =>
            {
                using var request = StoreRoom.ForARequest("builder");
                published = BtcVaultKeys.KeyHolderIndex.Of(db);
            })) { IsBackground = true };
            BtcVaultKeys.KeyHolderIndex own;
            counts.Reset();
            try
            {
                StoreRoom.OpenForTests = name =>
                {
                    if (name != BtcAttestStore.Scripts || Thread.CurrentThread != builder) return;
                    opened.Set();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
                };
                builder.Start();
                Assert.True(opened.Wait(TimeSpan.FromSeconds(10)));
                own = BtcVaultKeys.KeyHolderIndex.Of(db);
                Assert.True(builder.IsAlive);
                Assert.Equal(21, own.FirstGap("xA", 11, 100));
            }
            finally
            {
                release.Set();
                if ((builder.ThreadState & ThreadState.Unstarted) == 0) builder.Join();
                StoreRoom.OpenForTests = prior;
            }
            Assert.Null(error);
            Assert.NotNull(published);
            Assert.NotSame(own, published);
            Assert.Same(published, BtcVaultKeys.KeyHolderIndex.Of(db));
            Assert.Equal(own.FirstGap("xA", 11, 100), published!.FirstGap("xA", 11, 100));
            Assert.Equal(2, counts.Queries(BtcAttestStore.Scripts));
        }

        [Fact]
        public void SimultaneousRequestsShareOneReadAfterAKeyWrite()
        {
            var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            Save(Key("1101", "vA", 10, 20, "xA"));
            Assert.Equal(21, BtcVaultKeys.FirstBlockNotListing("xA", 11, 100));
            var due = Key("2201", "vB", 20, 0, "xA");
            due.RekeyDueSinceVfxHeight = 30;
            Assert.True(BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Upsert(due)); // not by a save, which would leave nothing to read
            var uid = BtcVaultKeys.NextKeyHex(due) + ":1";
            counts.Reset();
            using var opened = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var entered = new CountdownEvent(4);
            var prior = StoreRoom.OpenForTests;
            var errors = new Exception?[4];
            var readers = Enumerable.Range(0, errors.Length).Select(i => new Thread(() =>
            {
                errors[i] = Record.Exception(() =>
                {
                    using var request = StoreRoom.ForARequest($"reader-{i}");
                    entered.Signal();
                    if (i % 2 == 0) Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xA", 11, 100));
                    else Assert.Equal("vB", BtcVaultKeys.DueKeyClaiming(uid));
                });
            }) { IsBackground = true }).ToArray();
            try
            {
                StoreRoom.OpenForTests = name =>
                {
                    if (name != BtcAttestStore.Scripts) return;
                    opened.Set();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
                };
                foreach (var reader in readers) reader.Start();
                Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                Assert.True(opened.Wait(TimeSpan.FromSeconds(10)));
                Assert.True(SpinWait.SpinUntil(() => readers.All(t => !t.IsAlive ||
                    (t.ThreadState & ThreadState.WaitSleepJoin) != 0), TimeSpan.FromSeconds(10)));
            }
            finally
            {
                release.Set();
                foreach (var reader in readers)
                    if ((reader.ThreadState & ThreadState.Unstarted) == 0) reader.Join();
                StoreRoom.OpenForTests = prior;
            }
            Assert.All(errors, e => Assert.Null(e));
            Assert.Equal(1, counts.Queries(BtcAttestStore.Scripts));
            Assert.Equal(2, counts.Documents(BtcAttestStore.Scripts));
            CheckBothLookups(uid);
        }

        [Fact]
        public void ASharedReaderDoesNotBlockAWriterOrPublishOverItsCommit()
        {
            Save(Key("1101", "vA", 10, 20, "xA"));
            var db = BtcAttestStore.Db;
            using var opened = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var prior = StoreRoom.OpenForTests;
            Exception? error = null;
            var reader = new Thread(() =>
            {
                error = Record.Exception(() =>
                {
                    using var request = StoreRoom.ForARequest("holder");
                    BtcVaultKeys.KeyHolderIndex.Of(db);
                });
            }) { IsBackground = true };
            try
            {
                StoreRoom.OpenForTests = name =>
                {
                    if (name != BtcAttestStore.Scripts) return;
                    opened.Set();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
                };
                reader.Start();
                Assert.True(opened.Wait(TimeSpan.FromSeconds(10)));
                Assert.True(db.BeginTrans());
                var commit = false;
                try
                {
                    Retire("1101", 50);
                    Assert.Equal(51, BtcVaultKeys.FirstBlockNotListing("xA", 11, 100));
                    commit = true;
                }
                finally { Assert.True(commit ? db.Commit() : db.Rollback()); }
            }
            finally
            {
                release.Set();
                reader.Join();
                StoreRoom.OpenForTests = prior;
            }
            Assert.Null(error);
            Assert.Equal(51, BtcVaultKeys.FirstBlockNotListing("xA", 11, 100));
            KeyHolderIndexOracle.AssertMatchesTheScan();
        }

        [Fact]
        public void AReadTransactionUsesPrivateDueRowsUntilRollback()
        {
            var key = Key("7701", "vG", 700, 0, "xM");
            key.RekeyDueSinceVfxHeight = 750;
            Save(key);
            var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            var db = BtcAttestStore.Db;
            var uid = BtcVaultKeys.NextKeyHex(key) + ":1";
            Assert.Equal("vG", BtcVaultKeys.DueKeyClaiming(uid));
            var shared = BtcVaultKeys.KeyHolderIndex.Of(db);
            Assert.True(db.BeginTrans());
            try
            {
                var expected = DueByScan(uid);
                Assert.Equal("vG", expected);
                counts.Reset();
                Assert.Equal(expected, BtcVaultKeys.DueKeyClaiming(uid));
                Assert.Equal(expected, BtcVaultKeys.DueKeyClaiming(uid));
                Assert.Equal(2, counts.Queries(BtcAttestStore.Scripts));
            }
            finally { Assert.True(db.Rollback()); }
            counts.Reset();
            Assert.Same(shared, BtcVaultKeys.KeyHolderIndex.Of(db));
            Assert.Equal("vG", BtcVaultKeys.DueKeyClaiming(uid));
            Assert.Equal(0, counts.Queries(BtcAttestStore.Scripts));
        }

        [Fact]
        public void AReadTransactionDoesNotReuseOrPublishTheSharedHolderIndex()
        {
            var db = BtcAttestStore.Db;
            Save(Key("7701", "vG", 700, 800, "xM"));
            var shared = BtcVaultKeys.KeyHolderIndex.Of(db);
            Assert.True(db.BeginTrans());
            try
            {
                var own = BtcVaultKeys.KeyHolderIndex.Of(db);
                Assert.NotSame(shared, own);
                Assert.NotSame(own, BtcVaultKeys.KeyHolderIndex.Of(db));
                Assert.Equal(KeyHolderIndexOracle.Scan("xM", 701, 900, db),
                    BtcVaultKeys.FirstBlockNotListing("xM", 701, 900, db));
            }
            finally { Assert.True(db.Rollback()); }
            Assert.Same(shared, BtcVaultKeys.KeyHolderIndex.Of(db));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void UncommittedKeyChanges_StayWithTheWriterUntilCommitOrRollback(bool commit)
        {
            var store = BtcAttestStore.Db;
            var scripts = store.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts);
            var key = Key("7701", "vG", 700, 800, "xM");
            scripts.Insert(key);
            void Check(long expected)
            {
                Assert.Equal(expected, KeyHolderIndexOracle.Scan("xM", 701, 10_000, store));
                Assert.Equal(expected, BtcVaultKeys.FirstBlockNotListing("xM", 701, 10_000, store));
            }

            Check(801); // Warm the shared index before the in-place update.
            var final = commit ? 851L : 801L;
            using var pending = new ManualResetEventSlim();
            using var inspected = new ManualResetEventSlim();
            BtcVaultKeys.KeyHolderIndex? afterWrite = null;
            Exception? error = null;
            var writer = new Thread(() =>
            {
                error = Record.Exception(() =>
                {
                    Assert.True(store.BeginTrans());
                    var publish = false;
                    try
                    {
                        key.RetiredAtVfxHeight = 850;
                        Assert.True(scripts.Update(key));
                        Check(851);
                        pending.Set();
                        Assert.True(inspected.Wait(TimeSpan.FromSeconds(30)));
                        Check(851); // The other reader must not replace the writer's view either.
                        publish = commit;
                    }
                    finally { Assert.True(publish ? store.Commit() : store.Rollback()); }
                    Check(final);
                    afterWrite = BtcVaultKeys.KeyHolderIndex.Of(store);
                });
                pending.Set(); // Let the reader report an early failure without waiting for the timeout.
            }) { IsBackground = true };

            writer.Start();
            try
            {
                Assert.True(pending.Wait(TimeSpan.FromSeconds(15)));
                Check(801);
            }
            finally
            {
                inspected.Set();
                writer.Join(); // The events and the store must outlive the writer.
            }
            Assert.Null(error);
            Check(final);
            Assert.Same(afterWrite, BtcVaultKeys.KeyHolderIndex.Of(store));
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
            scratch.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Insert(Key("8802", "vH", 200, 0, "xA"));
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("xA", 101, 10_000, scratch));
            KeyHolderIndexOracle.AssertMatchesTheScan(scratch);
        }
    }
}
