using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    /// records it names and not the whole store. The share of a ceremony whose contract never reached the chain is
    /// removed thirty days after it was made; a share is kept whenever its id names a contract or a vault key, a vault
    /// or vault key on chain carries its group key, it is younger than that, or the chain cannot be read.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostKeyStoreAbandonedSharesTests : IDisposable
    {
        private const long Day = 24 * 60 * 60;
        private const long Now = 1_790_000_000;
        private const string Me = "xThisValidator";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Func<string, bool> _priorNames = FrostValidatorKeyStore.NamesAContractOrKey;
        private readonly Func<HashSet<string>> _priorKeys = FrostValidatorKeyStore.GroupKeysOnChain;
        private readonly Func<List<(string ScUid, string GroupKey)>> _priorVaultKeys = FrostKeyShareBinding.OnChainVaultKeys;

        public FrostKeyStoreAbandonedSharesTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"keystoreabandoned_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            FrostValidatorKeyStore.NamesAContractOrKey = _priorNames;
            FrostValidatorKeyStore.GroupKeysOnChain = _priorKeys;
            FrostKeyShareBinding.OnChainVaultKeys = _priorVaultKeys;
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

        private static bool Held(string filedUnder) => FrostValidatorKeyStore.GetKeyPackage(filedUnder, Me) != null;

        /// <summary>The chain as the sweep sees it: the ids that name something, and the group keys vaults carry.</summary>
        private static void Chain(IEnumerable<string>? ids = null, IEnumerable<string>? groupKeys = null)
        {
            var named = new HashSet<string>(ids ?? Array.Empty<string>(), StringComparer.Ordinal);
            var carried = (groupKeys ?? Array.Empty<string>()).Select(FrostKeyShareBinding.NormalizeKey).ToHashSet(StringComparer.Ordinal);
            FrostValidatorKeyStore.NamesAContractOrKey = named.Contains;
            FrostValidatorKeyStore.GroupKeysOnChain = () => carried;
        }

        private const long Grace = FrostValidatorKeyStore.AbandonedCeremonyGraceSeconds;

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

        // ---------------------------------------------------------------- shares of ceremonies without a contract

        [Fact]
        public void TheShareOfACeremonyWhoseContractNeverCame_IsRemovedAfterTheGrace_AndNotBefore()
        {
            Chain();
            Share("abandoned", Key('a'), Now);

            Assert.Equal(0, FrostValidatorKeyStore.DeleteAbandonedCeremonyShares(Now + Day));
            Assert.Equal(0, FrostValidatorKeyStore.DeleteAbandonedCeremonyShares(Now + Grace));
            Assert.True(Held("abandoned"));

            Assert.Equal(1, FrostValidatorKeyStore.DeleteAbandonedCeremonyShares(Now + Grace + 1));
            Assert.False(Held("abandoned"));
            Assert.Equal(0, FrostValidatorKeyStore.DeleteAbandonedCeremonyShares(Now + Grace + 2));
        }

        [Fact]
        public void AVaultsShare_IsKept_HoweverOld_UnderItsContractsIdOrStillUnderItsCeremonys()
        {
            var vaultKey = Key('b');
            var movedOnKey = Key('c');
            Chain(ids: new[] { "contract-on-chain", "key-uid-of-a-rekey" },
                  groupKeys: new[] { "0x02" + Key('d'), movedOnKey.ToUpperInvariant() });
            Share("contract-on-chain", vaultKey, Now);            // filed under its contract
            Share("key-uid-of-a-rekey", Key('e'), Now);           // a later key of a watched vault, under the key's own UID
            Share("session-of-a-vault", Key('d'), Now);           // still under its ceremony's id: the vault on chain carries its key
            Share("session-other-spelling", movedOnKey, Now);     // the same, the chain spelling the key in capitals
            Share("abandoned-1", Key('f'), Now);
            Share("abandoned-2", Key('g'), Now - 5 * Day);

            Assert.Equal(2, FrostValidatorKeyStore.DeleteAbandonedCeremonyShares(Now + 400 * Day));

            Assert.True(Held("contract-on-chain"));
            Assert.True(Held("key-uid-of-a-rekey"));
            Assert.True(Held("session-of-a-vault"));
            Assert.True(Held("session-other-spelling"));
            Assert.False(Held("abandoned-1"));
            Assert.False(Held("abandoned-2"));
            Assert.Equal("share of contract-on-chain", FrostValidatorKeyStore.GetKeyPackage("contract-on-chain", Me)!.KeyPackage);
        }

        [Fact]
        public void AShareRestoredFromPeers_ANamelessKey_AndARecordWithNoTime_AreKept()
        {
            Chain();
            Share("restored-lately", Key('a'), Now - 100 * Day, restored: Now);
            Share("no-group-key", "", Now - 100 * Day);
            Share("no-time", Key('b'), 0);
            Share("abandoned", Key('c'), Now - 100 * Day, restored: Now - 90 * Day);

            Assert.Equal(1, FrostValidatorKeyStore.DeleteAbandonedCeremonyShares(Now + Day));

            Assert.True(Held("restored-lately"));
            Assert.True(Held("no-group-key"));
            Assert.True(Held("no-time"));
            Assert.False(Held("abandoned"));
        }

        [Fact]
        public void WhenTheChainCannotBeRead_NothingIsRemoved()
        {
            Share("abandoned-1", Key('a'), Now);
            Share("abandoned-2", Key('b'), Now);

            FrostValidatorKeyStore.GroupKeysOnChain = () => throw new InvalidOperationException("state unavailable");
            FrostValidatorKeyStore.NamesAContractOrKey = _ => false;
            Assert.Equal(0, FrostValidatorKeyStore.DeleteAbandonedCeremonyShares(Now + 400 * Day));

            FrostValidatorKeyStore.GroupKeysOnChain = () => new HashSet<string>();
            FrostValidatorKeyStore.NamesAContractOrKey = _ => throw new InvalidOperationException("state unavailable");
            Assert.Equal(0, FrostValidatorKeyStore.DeleteAbandonedCeremonyShares(Now + 400 * Day));

            Assert.True(Held("abandoned-1"));
            Assert.True(Held("abandoned-2"));
        }

        [Fact]
        public void ReadFromThisNodesOwnState_AContractInState_OrInItsContractRecords_KeepsItsShare()
        {
            // The real readers, over this fixture's databases.
            FrostKeyShareBinding.OnChainVaultKeys = () => new List<(string, string)> { ("a-vault", "02" + Key('d')) };
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = "in-state", ContractData = "x", OwnerAddress = "xOwner" });
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = "in-contract-records", FrostGroupPublicKey = Key('e') });
            Share("in-state", Key('a'), Now);
            Share("in-contract-records", Key('b'), Now);
            Share("session-of-a-vault-in-state", Key('d'), Now);
            Share("session-of-a-vault-in-records", Key('e'), Now);
            Share("abandoned", Key('c'), Now);

            Assert.Equal(1, FrostValidatorKeyStore.DeleteAbandonedCeremonyShares(Now + 400 * Day));

            Assert.True(Held("in-state"));
            Assert.True(Held("in-contract-records"));
            Assert.True(Held("session-of-a-vault-in-state"));
            Assert.True(Held("session-of-a-vault-in-records"));
            Assert.False(Held("abandoned"));
        }

        [Fact]
        public void TheGrace_IsThirtyDays()
        {
            Assert.Equal(30 * Day, FrostValidatorKeyStore.AbandonedCeremonyGraceSeconds);
        }
    }
}
