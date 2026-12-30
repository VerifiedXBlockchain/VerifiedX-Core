using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator's key records are indexed by the id they are filed under and by group key, so a lookup reads the
    /// records it names and not the whole store, and answers what it did before. No record is ever removed: a share
    /// cannot be made again, and a vault's deposit address is shown before its contract is on chain.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostKeyStoreIndexTests : IDisposable
    {
        private const long Now = 1_790_000_000;
        private const string Me = "xThisValidator";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public FrostKeyStoreIndexTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"keystoreindex_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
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

        private static string Key(char c) => new string(c, 64);

        private static void Share(string filedUnder, string groupKey, long made, long restored = 0, string validator = Me) =>
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
            {
                SmartContractUID = filedUnder, ValidatorAddress = validator, KeyPackage = "share of " + filedUnder, PubkeyPackage = "package of " + filedUnder,
                GroupPublicKey = groupKey, ParticipantOrderJson = "[\"xA\",\"xB\",\"xC\"]", CreatedTimestamp = made, RestoredFromPeersAt = restored,
            }));

        [Fact]
        public async Task AShareIsNotReportedSavedUntilTheWriterFinishes()
        {
            await NodeShutdownTests.WaitForCommit(DbContext.DB_vBTC, () =>
            {
                Share("first", Key('a'), Now);
                return Task.FromResult(true);
            });
            await NodeShutdownTests.WaitForCommit(DbContext.DB_vBTC, () =>
            {
                Share("first", Key('a'), Now + 1);
                return Task.FromResult(true);
            });
        }

        // ---------------------------------------------------------------- the indexes

        private static (string Name, string Mode) IndexOf(ILiteQueryable<FrostValidatorKeyStore> query)
        {
            var index = query.GetPlan()["index"].AsDocument;
            return (index["name"].AsString, index["mode"].AsString);
        }

        [Fact]
        public void ALookup_SeeksTheIdOrTheGroupKey_AndAnswersWhatItDid()
        {
            for (var i = 0; i < 12; i++) Share($"ceremony-{i:D2}", Key((char)('a' + i)), Now);

            var (name, mode) = IndexOf(FrostValidatorKeyStore.FiledUnder("ceremony-07"));
            Assert.Equal("SmartContractUID", name);
            Assert.StartsWith("INDEX SEEK", mode);
            (name, mode) = IndexOf(FrostValidatorKeyStore.OfGroupKey(Key('h')));
            Assert.Equal("GroupPublicKey", name);
            Assert.StartsWith("INDEX SEEK", mode);

            Assert.Equal("share of ceremony-07", FrostValidatorKeyStore.GetKeyPackage("ceremony-07", Me)!.KeyPackage);
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage("ceremony-07", "xAnotherValidator"));
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage("ceremony-99", Me));
            Assert.Equal("package of ceremony-03", FrostValidatorKeyStore.GetPubkeyPackage("ceremony-03"));
            Assert.Null(FrostValidatorKeyStore.GetPubkeyPackage("ceremony-99"));
            Assert.Equal("ceremony-07", FrostValidatorKeyStore.GetKeyPackageByGroupPublicKey(Key('h'), Me)!.SmartContractUID);
            Assert.Null(FrostValidatorKeyStore.GetKeyPackageByGroupPublicKey(Key('z'), Me));
            Assert.True(FrostValidatorKeyStore.HasValidParticipantOrder("ceremony-07"));
            Assert.False(FrostValidatorKeyStore.HasValidParticipantOrder("ceremony-99"));
            Assert.Equal(12, FrostValidatorKeyStore.GetAllKeyPackages().Count);
        }

        [Fact]
        public void OfTwoRecordsWithOneGroupKey_ALookupTakesTheOlder_AsBeforeTheIndex()
        {
            Share("filed-first", Key('a'), Now);
            Share("filed-second", Key('a'), Now);
            for (var i = 0; i < 6; i++) Share($"other-{i}", Key((char)('b' + i)), Now);

            for (var i = 0; i < 5; i++)
                Assert.Equal("filed-first", FrostValidatorKeyStore.GetKeyPackageByGroupPublicKey(Key('a'), Me)!.SmartContractUID);
        }

        [Fact]
        public void AStoreFilledBeforeItHadIndexes_IsIndexedWhenItIsNextUsed()
        {
            var raw = DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys");
            raw.DropIndex("SmartContractUID");
            raw.DropIndex("GroupPublicKey");
            for (var i = 0; i < 10; i++)
                raw.Insert(new FrostValidatorKeyStore { SmartContractUID = $"old-{i}", ValidatorAddress = Me, KeyPackage = "old share", GroupPublicKey = Key((char)('a' + i)), CreatedTimestamp = Now });
            DbContext.CloseDB();
            DbContext.Initialize(); // a node starting on this build

            Assert.Equal("old share", FrostValidatorKeyStore.GetKeyPackage("old-4", Me)!.KeyPackage);
            Assert.StartsWith("INDEX SEEK", IndexOf(FrostValidatorKeyStore.FiledUnder("old-4")).Mode);
            Assert.StartsWith("INDEX SEEK", IndexOf(FrostValidatorKeyStore.OfGroupKey(Key('c'))).Mode);
        }

        /// <summary>
        /// Nothing in the node removes a key record by its age or by what the chain holds: the share of a ceremony whose
        /// contract is not on chain stays, however old.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void AShareWhoseContractIsNotOnChain_IsKept_HoweverOld()
        {
            Share("ceremony-without-a-contract", Key('a'), Now - 400L * 24 * 60 * 60);

            Assert.Equal("share of ceremony-without-a-contract", FrostValidatorKeyStore.GetKeyPackage("ceremony-without-a-contract", Me)!.KeyPackage);
            var removers = typeof(FrostValidatorKeyStore).GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Where(m => m.Name.Contains("Delete") || m.Name.Contains("Remove") || m.Name.Contains("Purge") || m.Name.Contains("Sweep")).Select(m => m.Name).ToList();
            Assert.Equal(new[] { nameof(FrostValidatorKeyStore.DeleteKeyPackages) }, removers); // the one remover there always was, which nothing calls
        }

    }
}
