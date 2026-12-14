using System;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node upgraded in place keeps rows written before a field existed (without it); a node that replayed the chain wrote
    /// the same rows with the field at its class's value. From Globals.CommitmentDefaultFieldsHeight both commit to the same
    /// checkpoint value; below it they differ, as they always have. Checkpoints every 10 blocks, the rule from 620.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointCommitmentDefaultFieldsTests : IDisposable
    {
        private const long Gate = 620;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly long _priorVote = Globals.FinalityVoteHeight;
        private readonly long _priorEpoch = Globals.FinalityEpochBlocks;
        private readonly long _priorDefaults = Globals.CommitmentDefaultFieldsHeight;

        public CheckpointCommitmentDefaultFieldsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"fncommit_defaults_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FinalityVoteHeight = 600;
            Globals.FinalityEpochBlocks = 10;
            Globals.CommitmentDefaultFieldsHeight = Gate;
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.FinalityVoteHeight = _priorVote;
            Globals.FinalityEpochBlocks = _priorEpoch;
            Globals.CommitmentDefaultFieldsHeight = _priorDefaults;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static ILiteCollection<BsonDocument> Raw(LiteDatabase db, string coll) => db.GetCollection(coll);

        /// <summary>Rows as a replaying node writes them: every field present, the newer ones at their class's value.</summary>
        private static void WriteReplayedRows()
        {
            var btc = DbContext.DB_BtcAttest;
            btc.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Insert(new VaultCoinRow
            {
                Outpoint = "aa:0", SmartContractUID = "uid1", ValueSats = 50_000, Status = VaultCoinStatus.Unspent, CreatedInHeight = 800_000,
                CreditedAtVfxHeight = 500, ScriptHex = "5120ab",
            });
            btc.GetCollection<AttestedHeaderRow>(BtcAttestStore.Headers).Insert(new AttestedHeaderRow { Height = 800_000, Hash = "h", Hex = "00", AttestedAtVfxHeight = 500 });
            btc.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Insert(new VaultDepositScriptRow
            {
                ScriptHex = "5120ab", SmartContractUID = "uid1", DepositAddress = "bc1p", CreatedAtVfxHeight = 400, MinSigners = 3,
            });
            StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = "xA", Balance = 5M, Nonce = 2 });
        }

        /// <summary>The same rows as a node upgraded in place holds them: written before these fields existed.</summary>
        private static void DropFields(LiteDatabase db, string coll, BsonValue id, params string[] fields)
        {
            var doc = Raw(db, coll).FindById(id);
            Assert.NotNull(doc);
            foreach (var f in fields) Assert.True(doc.Remove(f), $"{coll} row had no {f}");
            Assert.True(Raw(db, coll).Update(doc));
        }

        private static long AccountId() => StateData.GetAccountStateTrei().FindOne(x => x.Key == "xA")!.Id;

        private static void MakeTheRowsOld()
        {
            DropFields(DbContext.DB_BtcAttest, BtcAttestStore.Coins, "aa:0", nameof(VaultCoinRow.BacksNothing), nameof(VaultCoinRow.RequiredDepthAtCredit), nameof(VaultCoinRow.VaultMade));
            DropFields(DbContext.DB_BtcAttest, BtcAttestStore.Headers, 800_000L, nameof(AttestedHeaderRow.Active));
            DropFields(DbContext.DB_BtcAttest, BtcAttestStore.Scripts, "5120ab", nameof(VaultDepositScriptRow.HealthyHolders), nameof(VaultDepositScriptRow.RekeyDueSinceTimestamp));
            DropFields(DbContext.DB_AccountStateTrei, DbContext.RSRV_ASTATE_TREI, AccountId(), nameof(AccountStateTrei.LockedBalance));
        }

        [Fact]
        public void AnUpgradedNodesRows_AndAReplayedNodesRows_CommitAlikeFromTheHeight_AndApartBelowIt()
        {
            WriteReplayedRows();
            var replayedBelow = CheckpointCommitment.Compute(Gate - 10, "p");
            var replayedFrom = CheckpointCommitment.Compute(Gate, "p");

            MakeTheRowsOld();
            var upgradedBelow = CheckpointCommitment.Compute(Gate - 10, "p");
            var upgradedFrom = CheckpointCommitment.Compute(Gate, "p");

            Assert.NotEqual(replayedBelow.Commitment, upgradedBelow.Commitment); // below the height: as stored, as before
            Assert.Equal(replayedFrom.Commitment, upgradedFrom.Commitment);
            Assert.Equal(replayedFrom.Rows, upgradedFrom.Rows);
            // An absent header flag is read back as active: the upgraded node's row is the replayed node's row.
            Assert.True(DbContext.DB_BtcAttest.GetCollection<AttestedHeaderRow>(BtcAttestStore.Headers).FindById(800_000L).Active);
            Assert.Equal(-1, DbContext.DB_BtcAttest.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindById("5120ab").HealthyHolders);
        }

        /// <summary>A node's commitment for <paramref name="checkpoint"/>, taken as the next block starts, with <paramref name="before"/> stored for the checkpoint before.</summary>
        private static CheckpointCommitmentRow CommitAfter(long checkpoint, string before)
        {
            var rows = DbContext.DB_BtcAttest.GetCollection<CheckpointCommitmentRow>(CheckpointCommitment.Collection);
            rows.DeleteAll();
            rows.Insert(new CheckpointCommitmentRow { Height = checkpoint - 10, Commitment = before });
            CheckpointCommitment.OnBlockStart(new Block { Height = checkpoint + 1 });
            return CheckpointCommitment.At(checkpoint)!;
        }

        /// <summary>
        /// Two nodes whose commitments before the height differ (one upgraded in place, one replayed) but whose rows are the
        /// same once normalised commit alike from the first checkpoint at the height: it chains from nothing, and the next
        /// one chains from it. Below the height a checkpoint still chains from the one before.
        /// </summary>
        [Fact]
        public void TheFirstCheckpointFromTheHeight_ChainsFromNothing_SoEarlierDifferencesDoNotCarryOver()
        {
            WriteReplayedRows();
            var replayed = CommitAfter(Gate, "replayed-before-the-height");
            MakeTheRowsOld();
            var upgraded = CommitAfter(Gate, "upgraded-before-the-height");
            Assert.Equal(replayed.Commitment, upgraded.Commitment);
            Assert.True(string.IsNullOrEmpty(upgraded.Previous)); // the mapper stores an empty text as null
            Assert.Equal(CheckpointCommitment.Compute(Gate, "").Commitment, upgraded.Commitment);

            CheckpointCommitment.OnBlockStart(new Block { Height = Gate + 11 });
            Assert.Equal(upgraded.Commitment, CheckpointCommitment.At(Gate + 10)!.Previous);

            var below = CommitAfter(Gate - 10, "x");
            Assert.Equal("x", below.Previous);
            Assert.NotEqual(below.Commitment, CommitAfter(Gate - 10, "y").Commitment);
        }

        /// <summary>
        /// Leaving fields out never merges two rows that are read differently: a value other than the one a row without the
        /// field is read as changes the commitment, including false where the class starts true and 0 where it starts at -1.
        /// </summary>
        [Theory]
        [InlineData("coin", nameof(VaultCoinRow.BacksNothing), true)]
        [InlineData("coin", nameof(VaultCoinRow.RequiredDepthAtCredit), 3)]
        [InlineData("coin", nameof(VaultCoinRow.ValueSats), 50_001L)]
        [InlineData("header", nameof(AttestedHeaderRow.Active), false)]
        [InlineData("script", nameof(VaultDepositScriptRow.HealthyHolders), 0)]
        [InlineData("script", nameof(VaultDepositScriptRow.HealthyHolders), -2)]
        [InlineData("account", nameof(AccountStateTrei.LockedBalance), 1)]
        public void AValueOtherThanTheClasssOwn_ChangesTheCommitment(string row, string field, object value)
        {
            WriteReplayedRows();
            MakeTheRowsOld();
            var baseline = CheckpointCommitment.Compute(Gate, "p").Commitment;
            var (db, coll, id) = row switch
            {
                "coin" => (DbContext.DB_BtcAttest, BtcAttestStore.Coins, new BsonValue("aa:0")),
                "header" => (DbContext.DB_BtcAttest, BtcAttestStore.Headers, new BsonValue(800_000L)),
                "script" => (DbContext.DB_BtcAttest, BtcAttestStore.Scripts, new BsonValue("5120ab")),
                _ => (DbContext.DB_AccountStateTrei, DbContext.RSRV_ASTATE_TREI, new BsonValue(AccountId())),
            };
            var doc = Raw(db, coll).FindById(id);
            var before = doc.TryGetValue(field, out var had) ? had : null;
            doc[field] = value switch { bool b => new BsonValue(b), int i => field == nameof(AccountStateTrei.LockedBalance) ? new BsonValue((decimal)i) : new BsonValue(i), long l => new BsonValue(l), _ => throw new ArgumentException() };
            Raw(db, coll).Update(doc);
            Assert.NotEqual(baseline, CheckpointCommitment.Compute(Gate, "p").Commitment);

            if (before == null) doc.Remove(field); else doc[field] = before;
            Raw(db, coll).Update(doc);
            Assert.Equal(baseline, CheckpointCommitment.Compute(Gate, "p").Commitment);
        }

        [Fact]
        public void TheCanonicalRow_LeavesOutOnlyTheValueARowWithoutTheFieldIsReadAs()
        {
            var defaults = BsonMapper.Global.ToDocument(new VaultDepositScriptRow());
            var bare = new BsonDocument { ["_id"] = "s", ["MinSigners"] = 3 };
            // A field the class leaves unset (null) is not written, and a written null reads back the same; a text field that
            // starts empty is written as null too.
            Assert.Equal(CheckpointCommitment.CanonicalRow(bare, defaults: defaults),
                CheckpointCommitment.CanonicalRow(new BsonDocument { ["_id"] = "s", ["MinSigners"] = 3, ["KeyUID"] = BsonValue.Null, ["Generation"] = 0, ["HealthyHolders"] = -1 }, defaults: defaults));
            // An empty list where the class leaves the list unset is not the same as no list.
            Assert.NotEqual(CheckpointCommitment.CanonicalRow(bare, defaults: defaults),
                CheckpointCommitment.CanonicalRow(new BsonDocument { ["_id"] = "s", ["MinSigners"] = 3, ["Holders"] = new BsonArray() }, defaults: defaults));
            // The id is kept whatever its value, and a field the class does not have is hashed as stored.
            Assert.Contains("\"_id\"", CheckpointCommitment.CanonicalRow(new BsonDocument { ["_id"] = "" }, defaults: defaults));
            Assert.Contains("\"Gone\":0", CheckpointCommitment.CanonicalRow(new BsonDocument { ["_id"] = "s", ["Gone"] = 0 }, defaults: defaults));
            // Without defaults (below the height) nothing is left out.
            Assert.Contains("\"HealthyHolders\":-1", CheckpointCommitment.CanonicalRow(new BsonDocument { ["_id"] = "s", ["HealthyHolders"] = -1 }));
        }

        /// <summary>
        /// Every committed collection names its class, and for each one a new row as its database's mapper writes it and the
        /// same row with nothing but its id (a row older than all its fields) are one canonical row from the height.
        /// </summary>
        [Fact]
        public void EveryCommittedCollection_NamesTheClassItsRowsAreReadAs_AndAFullRowAndABareRowCommitAlike()
        {
            Assert.Equal(StateSnapshotService.CommittedTags.OrderBy(t => t, StringComparer.Ordinal), CheckpointCommitment.RowTypes.Keys.OrderBy(t => t, StringComparer.Ordinal));
            foreach (var (tag, source, _) in StateSnapshotService.CommittedSources)
            {
                var db = source()!;
                var defaults = CheckpointCommitment.DefaultFields(tag, db)!;
                Assert.Equal(CheckpointCommitment.Canonical(defaults), CheckpointCommitment.Canonical(CheckpointCommitment.DefaultFields(tag, db)!));
                var full = db.Mapper.ToDocument(CheckpointCommitment.RowTypes[tag], Activator.CreateInstance(CheckpointCommitment.RowTypes[tag]));
                full["_id"] = "row";
                var bare = new BsonDocument { ["_id"] = "row" };
                Assert.Equal(CheckpointCommitment.CanonicalRow(bare, defaults: defaults), CheckpointCommitment.CanonicalRow(full, defaults: defaults));
                if (full.Keys.Count(k => k != "_id" && k != "LastModifiedHeight") > 0)
                    Assert.NotEqual(CheckpointCommitment.CanonicalRow(bare), CheckpointCommitment.CanonicalRow(full));
            }
        }
    }
}
