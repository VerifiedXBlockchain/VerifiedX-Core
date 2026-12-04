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
    /// removed once thirty days of daily sweeps have found nothing on chain that claims it; a share is kept whenever
    /// its id names a contract or a vault key, a vault or vault key on chain carries its group key, or the chain could
    /// not be read whole.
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
        private readonly Func<List<(string ScUid, string GroupKey)>> _priorKeys = FrostValidatorKeyStore.VaultKeysOrThrow;
        private readonly Func<bool> _priorWhole = FrostValidatorKeyStore.StateIsWhole;
        private readonly long _priorRules = Globals.PathAuditRulesHeight;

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
            FrostValidatorKeyStore.VaultKeysOrThrow = _priorKeys;
            FrostValidatorKeyStore.StateIsWhole = _priorWhole;
            Globals.PathAuditRulesHeight = _priorRules;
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

        /// <summary>The chain as the sweep sees it, its state whole: the ids that name something, and the group keys vaults carry.</summary>
        private static void Chain(IEnumerable<string>? ids = null, IEnumerable<string>? groupKeys = null)
        {
            var named = new HashSet<string>(ids ?? Array.Empty<string>(), StringComparer.Ordinal);
            var carried = (groupKeys ?? Array.Empty<string>()).Select((k, i) => ($"vault-{i}", k)).ToList();
            FrostValidatorKeyStore.StateIsWhole = () => true;
            FrostValidatorKeyStore.NamesAContractOrKey = named.Contains;
            FrostValidatorKeyStore.VaultKeysOrThrow = () => carried;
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

        private static long Stamp(string filedUnder) => FrostValidatorKeyStore.GetKeyPackage(filedUnder, Me)!.UnclaimedSince;
        private static int Sweep(long at) => FrostValidatorKeyStore.DeleteAbandonedCeremonyShares(at);

        [Fact]
        public void TheShareOfACeremonyWhoseContractNeverCame_IsStampedWhenFirstSeenUnclaimed_AndRemovedThirtyDaysOn()
        {
            Chain();
            Share("abandoned", Key('a'), Now - 400 * Day); // however long ago it was made: the wait starts when it is seen

            Assert.Equal(0, Sweep(Now));
            Assert.Equal(Now, Stamp("abandoned"));
            Assert.Equal(0, Sweep(Now + Day));
            Assert.Equal(Now, Stamp("abandoned")); // the first sighting stands
            Assert.Equal(0, Sweep(Now + Grace));
            Assert.True(Held("abandoned"));

            Assert.Equal(1, Sweep(Now + Grace + 1));
            Assert.False(Held("abandoned"));
            Assert.Equal(0, Sweep(Now + Grace + 2));
        }

        [Fact]
        public void AShareThatIsClaimedAgain_LosesItsStamp_AndTheWaitStartsOver()
        {
            Chain();
            Share("late-vault", Key('a'), Now);
            Sweep(Now);
            Assert.Equal(Now, Stamp("late-vault"));

            // Its contract reaches the chain ten days on.
            Chain(ids: new[] { "late-vault" });
            Assert.Equal(0, Sweep(Now + 10 * Day));
            Assert.Equal(0, Stamp("late-vault"));
            Assert.Equal(0, Sweep(Now + 400 * Day));
            Assert.Equal("share of late-vault", FrostValidatorKeyStore.GetKeyPackage("late-vault", Me)!.KeyPackage);

            // Unclaimed once more (the contract is gone again): a new wait, from that sweep.
            Chain();
            Assert.Equal(0, Sweep(Now + 401 * Day));
            Assert.Equal(Now + 401 * Day, Stamp("late-vault"));
            Assert.Equal(0, Sweep(Now + 401 * Day + Grace));
            Assert.Equal(1, Sweep(Now + 401 * Day + Grace + 1));
        }

        [Fact]
        public void AVaultsShare_IsNeverStampedOrRemoved_UnderItsContractsIdOrStillUnderItsCeremonys()
        {
            var movedOnKey = Key('c');
            Chain(ids: new[] { "contract-on-chain", "key-uid-of-a-rekey" },
                  groupKeys: new[] { "0x02" + Key('d'), movedOnKey.ToUpperInvariant() });
            Share("contract-on-chain", Key('b'), Now);            // filed under its contract
            Share("key-uid-of-a-rekey", Key('e'), Now);           // a later key of a watched vault, under the key's own UID
            Share("session-of-a-vault", Key('d'), Now);           // still under its ceremony's id: the vault on chain carries its key
            Share("session-other-spelling", movedOnKey, Now);     // the same, the chain spelling the key in capitals
            Share("abandoned-1", Key('f'), Now);
            Share("abandoned-2", Key('g'), Now);

            Assert.Equal(0, Sweep(Now));
            Assert.Equal(2, Sweep(Now + 400 * Day));

            foreach (var kept in new[] { "contract-on-chain", "key-uid-of-a-rekey", "session-of-a-vault", "session-other-spelling" })
            {
                Assert.True(Held(kept), kept);
                Assert.Equal(0, Stamp(kept));
            }
            Assert.False(Held("abandoned-1"));
            Assert.False(Held("abandoned-2"));
            Assert.Equal("share of contract-on-chain", FrostValidatorKeyStore.GetKeyPackage("contract-on-chain", Me)!.KeyPackage);
        }

        [Fact]
        public void OneReadingOfTheChainGoneWrong_StampsAVaultsShareAtMost_AndTheNextReadingClearsIt()
        {
            Share("session-of-a-vault", Key('d'), Now - 400 * Day);
            Chain(groupKeys: new[] { Key('d') });
            Assert.Equal(0, Sweep(Now));
            Assert.Equal(0, Stamp("session-of-a-vault"));

            // A reading that misses the vault (its tables being refilled, say) and gives no sign of it.
            Chain();
            Assert.Equal(0, Sweep(Now + Day));
            Assert.True(Held("session-of-a-vault"));
            Assert.Equal(Now + Day, Stamp("session-of-a-vault"));

            // The next day's reading sees the vault again.
            Chain(groupKeys: new[] { Key('d') });
            Assert.Equal(0, Sweep(Now + 2 * Day));
            Assert.Equal(0, Stamp("session-of-a-vault"));

            // Another bad reading, more than the grace after the first: the share is stamped anew, and kept.
            Chain();
            Assert.Equal(0, Sweep(Now + 40 * Day));
            Assert.True(Held("session-of-a-vault"));
            Assert.Equal(Now + 40 * Day, Stamp("session-of-a-vault"));
        }

        [Fact]
        public void WhenAnyReadOfTheChainFails_NothingIsStampedOrRemoved_NotEvenWhatWasJudgedBeforeIt()
        {
            Chain();
            Share("abandoned-1", Key('a'), Now);
            Share("abandoned-2", Key('b'), Now);
            Share("fresh", Key('c'), Now);
            Sweep(Now);
            Share("fresh", Key('c'), Now); // saved again (a restore, a ceremony's own save): its stamp is gone
            Assert.Equal(0, Stamp("fresh"));

            // The vaults' keys cannot be read.
            FrostValidatorKeyStore.VaultKeysOrThrow = () => throw new InvalidOperationException("a contract could not be read just now");
            Assert.Equal(0, Sweep(Now + 400 * Day));

            // The second record's id cannot be looked up: the first, already judged, is not removed either.
            FrostValidatorKeyStore.VaultKeysOrThrow = () => new List<(string, string)>();
            var asked = 0;
            FrostValidatorKeyStore.NamesAContractOrKey = _ => ++asked == 2 ? throw new InvalidOperationException("state unavailable") : false;
            Assert.Equal(0, Sweep(Now + 400 * Day));
            Assert.True(asked >= 2);

            Assert.True(Held("abandoned-1"));
            Assert.True(Held("abandoned-2"));
            Assert.Equal(Now, Stamp("abandoned-1"));
            Assert.Equal(Now, Stamp("abandoned-2"));
            Assert.Equal(0, Stamp("fresh"));
        }

        [Fact]
        public void WhenTheStateIsNotWhole_BeforeOrAfterTheChainIsRead_NothingIsStampedOrRemoved()
        {
            Chain();
            Share("abandoned", Key('a'), Now);
            Share("unseen", Key('b'), Now);
            Sweep(Now);
            Share("unseen", Key('b'), Now); // saved again: its stamp is gone

            FrostValidatorKeyStore.StateIsWhole = () => false;
            Assert.Equal(0, Sweep(Now + 400 * Day));

            // Whole when the sweep begins, and a restore under way by the time the chain has been read.
            var asked = 0;
            FrostValidatorKeyStore.StateIsWhole = () => ++asked == 1;
            Assert.Equal(0, Sweep(Now + 400 * Day));
            Assert.Equal(2, asked);

            // Whole at both ends, and a restore began and ended while the chain was read.
            FrostValidatorKeyStore.StateIsWhole = () => true;
            var prior = FrostValidatorKeyStore.StateRewritesStarted;
            try
            {
                var rewrites = 7L;
                FrostValidatorKeyStore.StateRewritesStarted = () => rewrites;
                FrostValidatorKeyStore.NamesAContractOrKey = _ => { rewrites = 8; return false; };
                Assert.Equal(0, Sweep(Now + 400 * Day));
            }
            finally { FrostValidatorKeyStore.StateRewritesStarted = prior; }

            Assert.True(Held("abandoned"));
            Assert.Equal(Now, Stamp("abandoned"));
            Assert.Equal(0, Stamp("unseen"));

            // Whole while the chain was read, and a restore begins before the first share is removed: the sweep ends there.
            Chain();
            Share("abandoned-too", Key('d'), Now);
            Sweep(Now);
            var checks = 0;
            FrostValidatorKeyStore.StateIsWhole = () => ++checks <= 2;
            Assert.Equal(0, Sweep(Now + 400 * Day));
            Assert.Equal(3, checks);
            Assert.True(Held("abandoned"));
            Assert.True(Held("abandoned-too"));

            // The count is the real one: every restore and rebuild that begins moves it.
            Assert.Equal(VerifiedXCore.Utilities.SnapshotRestoreUtility.RestoresStarted + VerifiedXCore.Utilities.BlockRollbackUtility.ResetsStarted, prior());
        }

        [Fact]
        public void TheStateIsWhole_OnASyncedNodeWithItsStateInPlace_AndNotDuringARestore()
        {
            var whole = _priorWhole; // the real check
            var priorSynced = Globals.IsChainSynced;
            try
            {
                Globals.IsChainSynced = true;
                Assert.False(whole()); // a state that was never built
                VerifiedXCore.Services.StateTreiStatusService.SetSynced(1);
                Assert.True(whole());
                VerifiedXCore.Utilities.SnapshotRestoreUtility.SetRestoreRunningForTests(true);
                Assert.False(whole());
                VerifiedXCore.Utilities.SnapshotRestoreUtility.SetRestoreRunningForTests(false);
                Assert.True(whole());
                Globals.IsChainSynced = false;
                Assert.False(whole());
            }
            finally
            {
                VerifiedXCore.Utilities.SnapshotRestoreUtility.SetRestoreRunningForTests(false);
                Globals.IsChainSynced = priorSynced;
            }
        }

        [Fact]
        public void ARecordWithNoGroupKey_IsNeverStampedOrRemoved()
        {
            Chain();
            Share("no-group-key", "", Now);
            Share("abandoned", Key('c'), Now);

            Assert.Equal(0, Sweep(Now));
            Assert.Equal(1, Sweep(Now + 400 * Day));

            Assert.True(Held("no-group-key"));
            Assert.Equal(0, Stamp("no-group-key"));
            Assert.False(Held("abandoned"));
        }

        [Fact]
        public void ReadFromThisNodesOwnState_AContractInState_OrInItsContractRecords_KeepsItsShare()
        {
            // The real readers, over this fixture's databases. Under the rule a contract's text is judged before it is run.
            FrostValidatorKeyStore.StateIsWhole = () => true;
            Globals.PathAuditRulesHeight = 0;
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = "in-state-" + Guid.NewGuid().ToString("N"), ContractData = "not a contract", OwnerAddress = "xOwner" });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = "in-state", ContractData = "not a contract", OwnerAddress = "xOwner" });
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = "in-contract-records", FrostGroupPublicKey = Key('e') });
            Share("in-state", Key('a'), Now);
            Share("in-contract-records", Key('b'), Now);
            Share("session-of-a-vault-in-records", Key('e'), Now);
            Share("abandoned", Key('c'), Now);

            Assert.Equal(0, Sweep(Now));
            Assert.Equal(1, Sweep(Now + 400 * Day));

            Assert.True(Held("in-state"));
            Assert.True(Held("in-contract-records"));
            Assert.True(Held("session-of-a-vault-in-records"));
            Assert.False(Held("abandoned"));
        }

        /// <summary>
        /// The reader the sweep takes every vault's key from does not answer while a contract's reading is unsettled: a
        /// contract that could not be decompiled is "not a vault" only once that is the answer the readers keep.
        /// </summary>
        [Fact]
        public void TheVaultKeyReader_DoesNotAnswer_WhileAContractThatCouldNotBeReadMayStillBeAVault()
        {
            Globals.PathAuditRulesHeight = long.MaxValue; // the contract is judged by running its code
            var uid = "unreadable-" + Guid.NewGuid().ToString("N");
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = "not a contract", OwnerAddress = "xOwner" });

            // A share with nothing to claim it, its thirty days long over.
            FrostValidatorKeyStore.StateIsWhole = () => true;
            FrostValidatorKeyStore.NamesAContractOrKey = _ => false;
            Share("abandoned", Key('a'), Now);
            var raw = DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys");
            var record = raw.FindOne(x => x.SmartContractUID == "abandoned");
            record.UnclaimedSince = Now - 400 * Day;
            raw.Update(record);

            // The contract's first reading fails: the sweep removes nothing on it.
            Assert.Equal(0, Sweep(Now));
            Assert.True(Held("abandoned"));

            // Asked again, the reader still does not answer, and names the contract.
            var again = Assert.Throws<InvalidOperationException>(() => VerifiedXCore.Bitcoin.Services.VBTCChainView.AllVaultKeysOrThrow());
            Assert.Contains(uid, again.Message);

            // The reader everything else uses leaves the same contract out with no sign of it. This third failure is the
            // one the readers keep as the contract's answer.
            Assert.Empty(VerifiedXCore.Bitcoin.Services.VBTCChainView.AllVaults());

            // Settled as no vault, the contract no longer stops the reader, or the sweep.
            Assert.Empty(VerifiedXCore.Bitcoin.Services.VBTCChainView.AllVaultKeysOrThrow());
            Assert.Equal(1, Sweep(Now));
            Assert.False(Held("abandoned"));
        }

        [Fact]
        public void TheGrace_IsThirtyDays()
        {
            Assert.Equal(30 * Day, FrostValidatorKeyStore.AbandonedCeremonyGraceSeconds);
        }
    }
}
