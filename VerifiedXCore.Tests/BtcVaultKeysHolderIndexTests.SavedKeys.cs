using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The index of the vault keys after keys saved one at a time (BtcAttestStore.SaveScript): it takes them over from the saves,
    /// reads no row again, and answers as one built from every row.
    /// </summary>
    public partial class BtcVaultKeysHolderIndexTests
    {
        private const int OtherKeys = 64;

        /// <summary>Keys of other vaults, holder1 and up, in a store that counts its reads, with the index built.</summary>
        private static CountedAttestStore WithTheIndexBuilt()
        {
            for (var i = 1; i <= OtherKeys; i++) Save(Key(i.ToString("x4"), "v" + i, 10, 0, "holder" + i));
            var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("holder1", 11, 60));
            Assert.Equal(OtherKeys, counts.Documents(BtcAttestStore.Scripts));
            counts.Reset();
            return counts;
        }

        /// <summary>The index brought up to date is the one built whole from the rows, whatever the store's order of the scripts.</summary>
        private static void AssertAsBuiltWhole(LiteDatabase db)
        {
            var index = BtcVaultKeys.KeyHolderIndex.Of(db);
            Assert.Same(index, BtcVaultKeys.KeyHolderIndex.Of(db));
            var rows = db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll().ToList();
            var due = new Dictionary<string, string>();
            foreach (var row in rows.Where(r => r.RetiredAtVfxHeight == 0 && r.RekeyDueSinceVfxHeight > 0)) due.TryAdd(BtcVaultKeys.NextKeyHex(row), row.SmartContractUID);
            foreach (var vault in rows.Select(r => r.SmartContractUID).Append("none").Distinct(StringComparer.Ordinal))
            {
                var listed = rows.Where(r => r.SmartContractUID == vault).SelectMany(BtcVaultKeys.Holders).ToHashSet(StringComparer.Ordinal);
                foreach (var name in rows.SelectMany(BtcVaultKeys.Holders).Append("nobody").Distinct(StringComparer.Ordinal))
                    Assert.Equal(listed.Contains(name), BtcVaultKeys.KeyHolderIndex.HoldsIn(vault, name, db));
            }
            foreach (var hex in rows.Select(BtcVaultKeys.NextKeyHex)) Assert.Equal(due.GetValueOrDefault(hex), BtcVaultKeys.DueKeyClaiming(hex + ":1", db));
            foreach (var vault in rows.Select(r => r.SmartContractUID).Distinct().SelectMany(v => new[] { v, v.ToUpperInvariant() }).Append("missing"))
            {
                var holders = rows.Where(r => db.Collation.Compare(r.SmartContractUID, vault) == 0).SelectMany(BtcVaultKeys.Holders).ToHashSet(StringComparer.Ordinal);
                foreach (var name in Enumerable.Range(0, 9).Select(i => "h" + i).Append("nobody"))
                    Assert.Equal(holders.Contains(name), BtcVaultKeys.KeyHolderIndex.HoldsIn(vault, name, db));
            }
            Assert.True(db.BeginTrans()); // a view of its own: every row read
            try
            {
                var whole = BtcVaultKeys.KeyHolderIndex.Of(db);
                Assert.NotSame(index, whole);
                Assert.Equal(whole.Listing.Keys.OrderBy(n => n, StringComparer.Ordinal), index.Listing.Keys.OrderBy(n => n, StringComparer.Ordinal));
                foreach (var (name, ranges) in whole.Listing) Assert.Equal(ranges, index.Listing[name]);
                var names = rows.SelectMany(BtcVaultKeys.Holders).Append("nobody").Distinct(StringComparer.Ordinal).ToList();
                List<(string, string, bool, string)> KeysOf(BtcVaultKeys.KeyHolderIndex of) => of.KeysOf(names.Where((_, i) => i % 3 == 0).ToHashSet())
                    .Select(k => (k.Vault, k.Script, k.Retired, string.Join(",", k.Holders))).ToList();
                Assert.Equal(KeysOf(whole), KeysOf(index));
                Assert.True(names.Where(n => n != "nobody").ToHashSet().SetEquals(index.Everyone()));
                foreach (var name in names)
                    for (var from = 1L; from < 80; from += 13)
                        Assert.Equal(whole.FirstGap(name, from, from + 20), index.FirstGap(name, from, from + 20));
            }
            finally { db.Rollback(); }
        }

        /// <summary>
        /// Keys recorded, retired, due, named anew, made on another branch and (in half the runs) recorded without holders,
        /// a few at a time, with a write now and then that is no single save.
        /// </summary>
        [Theory]
        [InlineData("en-US/IgnoreCase", false)]
        [InlineData("en-US/IgnoreCase", true)]
        [InlineData("da-DK/IgnoreCase", false)]
        [InlineData("da-DK/IgnoreCase", true)]
        public void AfterSavedKeys_TheIndexIsTheOneBuiltFromEveryRow(string order, bool someWithoutHolders)
        {
            var file = Path.Combine(_tempRoot, "keys.db");
            using var db = DbContext.OpenAttestation(new LiteEngine(new EngineSettings { Filename = file, Collation = new Collation(order) }), DbContext.DB_BtcAttest.Mapper);
            var random = new Random(1251);
            var scripts = db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts);
            AssertAsBuiltWhole(db);
            for (var round = 0; round < 60; round++)
            {
                for (var n = random.Next(1, 4); n > 0; n--)
                {
                    var script = string.Concat(Enumerable.Range(0, random.Next(2, 5)).Select(_ => "09abcdef"[random.Next(8)]));
                    var key = scripts.FindById(script) ?? Key(script, "v" + random.Next(12), createdAt: random.Next(5, 40));
                    if (key.Holders == null || random.Next(4) == 0)
                        key.Holders = someWithoutHolders && random.Next(10) == 0 ? new List<string>()
                            : Enumerable.Range(0, random.Next(1, 5)).Select(_ => "h" + random.Next(9)).ToList(); // a name can come twice
                    key.RetiredAtVfxHeight = random.Next(3) == 0 ? key.CreatedAtVfxHeight + random.Next(0, 30) : 0; // 0 later: made on another branch
                    key.RekeyDueSinceVfxHeight = random.Next(3) == 0 ? 50 : 0;
                    if (random.Next(12) == 0) scripts.Upsert(key);
                    else BtcAttestStore.SaveScript(key, db);
                }
                if (random.Next(15) == 0 && scripts.FindAll().FirstOrDefault() is { } gone) scripts.Delete(gone.ScriptHex);
                AssertAsBuiltWhole(db);
            }
            Assert.True(scripts.Count() > 40);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AKeySaveIsFollowedWithoutReadingAKey_WithOrWithoutItsOwnTransaction(bool ownTransaction)
        {
            using var counts = WithTheIndexBuilt();
            var db = BtcAttestStore.Db;
            var key = Key("0001", "v1", 10, 0, "newHolder");
            var scripts = db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts);
            var prior = scripts.FindById(key.ScriptHex);
            Assert.NotNull(prior);
            long? Revision()
            {
                var now = BtcVaultKeys.KeyHolderIndex.BeforeSave(db);
                BtcVaultKeys.KeyHolderIndex.SaveEnded(db, now);
                return now;
            }
            var before = Revision();
            Assert.NotNull(before);
            if (ownTransaction) Save(key);
            else
            {
                // Exercise the single-write form directly. SaveScript normally opens a transaction.
                var from = BtcVaultKeys.KeyHolderIndex.BeforeSave(db);
                try
                {
                    Assert.True(scripts.Update(key));
                    BtcVaultKeys.KeyHolderIndex.Saved(db, prior, key, from, ownTransaction: false);
                }
                finally { BtcVaultKeys.KeyHolderIndex.SaveEnded(db, from); }
            }
            Assert.Equal(before + (ownTransaction ? 2 : 1), Revision());
            counts.Reset();
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("newHolder", 11, 60));
            Assert.Equal(11, BtcVaultKeys.FirstBlockNotListing("holder1", 11, 60));
            Assert.Equal(0, counts.Documents(BtcAttestStore.Scripts)); // the save handed the key over
        }

        /// <summary>
        /// A vault's holders after a key is saved with a list longer than a ceremony takes, of which the index leaves names out, and after a short one takes
        /// its place. A vault whose keys list the same as before keeps what was gathered.
        /// </summary>
        [Fact]
        public void AVaultsHolders_FollowEachSavedKey_AlsoOneWithALongList()
        {
            using var counts = WithTheIndexBuilt();
            var db = BtcAttestStore.Db;
            bool Holds(string vault, string name) => BtcVaultKeys.KeyHolderIndex.HoldsIn(vault, name, db);
            Assert.True(Holds("v1", "holder1") && !Holds("v1", "many7") && !Holds("v1", "holder2"));
            Save(Key("aa01", "v1", 30, 0, Enumerable.Range(0, FrostDkgAttestation.MaxParticipants + 1).Select(i => "many" + i).ToArray()));
            Assert.True(Holds("v1", "many7") && Holds("V1", "many7") && Holds("v1", "holder1") && !Holds("v1", "nobody") && !Holds("v2", "many7"));
            Save(Key("aa01", "v1", 30, 0, "few"));
            Assert.True(Holds("v1", "few") && Holds("v1", "holder1") && !Holds("v1", "many7"));

            var address = NewAddress(); // kept of a long list, which the names beside it are not
            Save(Key("aa03", "v3", 30, 0, address));
            Assert.True(Holds("v3", address) && !Holds("v3", "many7"));
            Save(Key("aa03", "v3", 30, 0, Enumerable.Range(0, FrostDkgAttestation.MaxParticipants).Select(i => "many" + i).Prepend(address).ToArray()));
            Assert.True(Holds("v3", address) && Holds("v3", "many7"));
            Save(Key("aa04", "v4", 30, 0)); // recorded without holders, then with some, then without again
            Assert.False(Holds("v4", "late"));
            Save(Key("aa04", "v4", 30, 0, "late"));
            Assert.True(Holds("v4", "late"));
            Save(Key("aa04", "v4", 30, 0));
            Assert.True(!Holds("v4", "late") && Holds("v4", "holder4"));

            counts.Reset();
            Save(Key("aa02", "v1", 40, 0, "few", "holder1"));
            Assert.True(Holds("v1", "few") && Holds("v1", "holder1") && !Holds("v1", "many7"));
            Assert.Equal(0, counts.Documents(BtcAttestStore.Scripts));
        }

        [Fact]
        public void KeysSavedOneAtATime_AreNotReadAgain_AndAnyOtherWriteReadsEveryKey()
        {
            using var counts = WithTheIndexBuilt();
            var db = BtcAttestStore.Db;
            var before = BtcVaultKeys.KeyHolderIndex.Of(db);
            Retire("0001", 20);
            Retire("0001", 30);
            Save(Key("aa01", "v1", 30, 0, "holder2", "newHolder"));
            Assert.Equal(31, BtcVaultKeys.FirstBlockNotListing("holder1", 11, 60));
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("newHolder", 31, 60));
            Assert.Equal(2 + 2, counts.Documents(BtcAttestStore.Scripts)); // the rows Retire looked up, and those its saves replaced
            // A reader that still holds the index of before goes on with its answers.
            Assert.Equal(long.MaxValue, before.FirstGap("holder1", 11, 60));
            Assert.Equal(31, before.FirstGap("newHolder", 31, 60));

            counts.Reset();
            Save(Key("0003", "v3", 10, 0, "third"));
            Assert.True(db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Update(Key("0004", "v4", 10, 0, "fourth")));
            Save(Key("0005", "v5", 10, 0, "fifth"));
            foreach (var name in new[] { "third", "fourth", "fifth" }) Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing(name, 11, 60));
            foreach (var i in new[] { 3, 4, 5 }) Assert.Equal(11, BtcVaultKeys.FirstBlockNotListing("holder" + i, 11, 60));
            Assert.Equal(OtherKeys + 1 + 2, counts.Documents(BtcAttestStore.Scripts)); // every key, and the rows the two saves replaced
            AssertAsBuiltWhole(db);
        }

        /// <summary>A key another thread writes between the start of a save and its end is not taken for a part of the save.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void AKeyWrittenBesideASave_IsReadToo(int beside)
        {
            using var counts = WithTheIndexBuilt();
            var db = BtcAttestStore.Db;
            var (prior, saver) = (StoreRoom.TransactionEndedForTests, Environment.CurrentManagedThreadId);
            var written = false;
            try
            {
                StoreRoom.TransactionEndedForTests = () => // the save's own row is stored, and the save not yet noted
                {
                    if (written || Environment.CurrentManagedThreadId != saver) return;
                    written = true;
                    var other = new System.Threading.Thread(() =>
                    {
                        for (var i = 0; i < beside; i++)
                            Assert.True(db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Update(Key((3 + i).ToString("x4"), "v" + (3 + i), 10, 0, "beside" + i)));
                    });
                    other.Start();
                    other.Join();
                };
                Save(Key("0002", "v2", 10, 0, "second"));
            }
            finally { StoreRoom.TransactionEndedForTests = prior; }
            Assert.True(written);
            foreach (var name in Enumerable.Range(0, beside).Select(i => "beside" + i).Append("second"))
                Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing(name, 11, 60));
            foreach (var i in Enumerable.Range(2, 1 + beside)) Assert.Equal(11, BtcVaultKeys.FirstBlockNotListing("holder" + i, 11, 60));
            AssertAsBuiltWhole(db);
        }

        [Fact]
        public void ACreationAfterASavedKey_IsToldWhetherItsUidIsOneFixedForADueKey()
        {
            using var counts = WithTheIndexBuilt();
            var key = Key("0001", "v1", 10, 0, "holder1");
            var uid = BtcVaultKeys.NextKeyHex(key) + ":1";
            Assert.Null(LedgerIntegrityRules.CreatedUidWasNeverWatched(uid));
            counts.Reset();
            key.RekeyDueSinceVfxHeight = 30;
            uid = BtcVaultKeys.NextKeyHex(key) + ":1";
            Save(key);
            Assert.Contains("fixed for vault v1's next key", LedgerIntegrityRules.CreatedUidWasNeverWatched(uid));
            Assert.InRange(counts.Documents(BtcAttestStore.Scripts), 0, 1);
        }

        /// <summary>Each of these addresses left long ago, its stake free: it bonds anew in a block that also saves keys.</summary>
        [Fact]
        public void RegistrationsInABlockThatSavesKeys_ReadNoKeyAgain()
        {
            var prior = (Globals.ValidatorBondHeight, Globals.KeyShareHoldHeight);
            try
            {
                Globals.ValidatorBondHeight = Globals.KeyShareHoldHeight = 1;
                const long exit = 100;
                var height = exit + ValidatorBond.LeastWaitAfter(exit) + 1;
                Assert.True(height < exit + ValidatorBond.MostWaitAfter(exit)); // the keys decide whether the stake is held
                using var counts = WithTheIndexBuilt();
                var bonds = BtcAttestStore.Db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                for (var i = 1; i <= 6; i++)
                {
                    bonds.Insert(new ValidatorBondRow { Address = "holder" + i, BondedAtHeight = 20, ExitHeight = exit });
                    if (i <= 5) Save(Key(i.ToString("x4"), "v" + i, 10, 90, "holder" + i)); // the sixth's key is still current
                    ValidatorBond.OnTransactionApplied(new Transaction { TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = "holder" + i }, height);
                }
                for (var i = 1; i <= 5; i++) Assert.Equal((height, 0L), (ValidatorBond.Row("holder" + i)!.BondedAtHeight, ValidatorBond.Row("holder" + i)!.ExitHeight));
                Assert.Equal(20, ValidatorBond.Row("holder6")!.BondedAtHeight);
                Assert.Equal(5, counts.Documents(BtcAttestStore.Scripts)); // the rows the saves replaced
            }
            finally { (Globals.ValidatorBondHeight, Globals.KeyShareHoldHeight) = prior; }
        }

        [Fact]
        public void TheRecordedHolders_ReadNoKeyAfterACommitOrASave()
        {
            using var counts = WithTheIndexBuilt();
            var holders = FrostHolderIdentity.RecordedHolders();
            Assert.Equal(OtherKeys, holders.Count);
            for (var i = 0; i < 5; i++)
            {
                DbContext.Commit(); // a block's end
                Assert.Same(holders, FrostHolderIdentity.RecordedHolders());
            }
            Assert.Equal(0, counts.Queries(BtcAttestStore.Scripts));
            Save(Key("aa01", "v1", 30, 30, "elsewhere")); // made on another branch: its holders have shares all the same
            Assert.Contains("elsewhere", FrostHolderIdentity.RecordedHolders());
            Assert.Equal(OtherKeys + 1, FrostHolderIdentity.RecordedHolders().Count);
            Assert.Equal(0, counts.Documents(BtcAttestStore.Scripts));
        }
    }
}
