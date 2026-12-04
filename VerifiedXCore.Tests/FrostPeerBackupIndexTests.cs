using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The peer backups are indexed by contract and by owner, so a lookup reads the backups it names and not the whole
    /// store, and what a lookup decides without a backup's encrypted blob it decides without reading it. The store's
    /// rules (one backup an owner and contract, no other group key over a held one, the unbound caps, the stale
    /// purge) are as before, and a backup written back after such a lookup keeps its blob.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostPeerBackupIndexTests : IDisposable
    {
        private const long T0 = 1_790_000_000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public FrostPeerBackupIndexTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"peerbackupindex_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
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

        private static string Blob(string owner, string contract) => $"blob of {owner} for {contract} " + new string('b', 4096);

        private static bool Save(string owner, string contract, string? groupKey = null, bool unbound = false, long stored = T0) =>
            FrostPeerKeyBackup.SaveBackup(new FrostPeerKeyBackup
            {
                OwnerAddress = owner, SmartContractUID = contract, EncryptedBlob = Blob(owner, contract), PlaintextHash = "h",
                GroupPublicKey = groupKey ?? "g-" + contract, StoredTimestamp = stored, Unbound = unbound,
            });

        private static void Fill()
        {
            foreach (var owner in new[] { "xA", "xB", "xC" })
                foreach (var contract in new[] { "vault-1", "vault-2", "vault-3", "vault-4" })
                    Assert.True(Save(owner, contract));
        }

        private static (string Name, string Mode) IndexOf(ILiteQueryable<FrostPeerKeyBackup> query)
        {
            var index = query.GetPlan()["index"].AsDocument;
            return (index["name"].AsString, index["mode"].AsString);
        }

        [Fact]
        public void ALookup_SeeksItsContractOrItsOwner_AndDoesNotReadTheWholeStore()
        {
            Fill();

            var (name, mode) = IndexOf(FrostPeerKeyBackup.OfContractAndOwner("vault-2", "xB"));
            Assert.Equal("SmartContractUID", name);
            Assert.StartsWith("INDEX SEEK", mode);

            (name, mode) = IndexOf(FrostPeerKeyBackup.OfOwner("xB"));
            Assert.Equal("OwnerAddress", name);
            Assert.StartsWith("INDEX SEEK", mode);

            // And the lookups answer what they did.
            Assert.Equal(Blob("xB", "vault-2"), FrostPeerKeyBackup.GetBackup("xB", "vault-2")!.EncryptedBlob);
            Assert.Null(FrostPeerKeyBackup.GetBackup("xB", "vault-9"));
            Assert.Null(FrostPeerKeyBackup.GetBackup("xZ", "vault-2"));
            Assert.True(FrostPeerKeyBackup.HasBackup("xB", "vault-2"));
            Assert.False(FrostPeerKeyBackup.HasBackup("xB", "vault-9"));
            Assert.False(FrostPeerKeyBackup.HasBackup("xZ", "vault-2"));
            Assert.Equal(new[] { "vault-1", "vault-2", "vault-3", "vault-4" }, FrostPeerKeyBackup.GetBackupsForOwner("xB").Select(b => b.SmartContractUID).OrderBy(c => c));
            Assert.Equal(4, FrostPeerKeyBackup.GetBackupIdsForOwner("xC").Count);
        }

        [Fact]
        public void OfTwoRowsForOneOwnerAndContract_ALookupTakesTheOlder_AsBeforeTheIndex()
        {
            // Two requests stored at once can leave two rows; which one a lookup answers with does not change.
            var raw = DbContext.DB_vBTC.GetCollection<FrostPeerKeyBackup>("rsrv_frost_peer_backups");
            Fill();
            raw.Insert(new FrostPeerKeyBackup { OwnerAddress = "xTwice", SmartContractUID = "vault-2", EncryptedBlob = "first", GroupPublicKey = "g-first", StoredTimestamp = T0 });
            raw.Insert(new FrostPeerKeyBackup { OwnerAddress = "xTwice", SmartContractUID = "vault-2", EncryptedBlob = "second", GroupPublicKey = "g-second", StoredTimestamp = T0 });

            for (var i = 0; i < 5; i++)
                Assert.Equal("first", FrostPeerKeyBackup.GetBackup("xTwice", "vault-2")!.EncryptedBlob);
            // And a save is judged against that one.
            Assert.False(FrostPeerKeyBackup.SaveBackup(new FrostPeerKeyBackup { OwnerAddress = "xTwice", SmartContractUID = "vault-2", EncryptedBlob = "third", GroupPublicKey = "g-second", StoredTimestamp = T0 }));
        }

        [Fact]
        public void AStoreFilledBeforeItHadIndexes_IsIndexedWhenItIsNextUsed()
        {
            // Rows written the way a build without the indexes wrote them.
            var raw = DbContext.DB_vBTC.GetCollection<FrostPeerKeyBackup>("rsrv_frost_peer_backups");
            raw.DropIndex("SmartContractUID");
            raw.DropIndex("OwnerAddress");
            for (var i = 0; i < 20; i++)
                raw.Insert(new FrostPeerKeyBackup { OwnerAddress = "xOld" + i % 4, SmartContractUID = "old-vault-" + i / 4, EncryptedBlob = "old", GroupPublicKey = "g", StoredTimestamp = T0 });
            // A node starting on this build: the store is another database object to it.
            DbContext.CloseDB();
            DbContext.Initialize();

            Assert.True(FrostPeerKeyBackup.HasBackup("xOld1", "old-vault-2"));
            Assert.StartsWith("INDEX SEEK", IndexOf(FrostPeerKeyBackup.OfContractAndOwner("old-vault-2", "xOld1")).Mode);
            Assert.Equal(5, FrostPeerKeyBackup.GetBackupsForOwner("xOld1").Count);
        }

        [Fact]
        public void SavingAgain_ReplacesTheSameKeysBackup_AndRefusesAnotherKeys()
        {
            Fill();
            var id = FrostPeerKeyBackup.GetBackup("xA", "vault-1")!.Id;

            // The same group key: the one row is replaced, blob and all.
            Assert.True(FrostPeerKeyBackup.SaveBackup(new FrostPeerKeyBackup
                { OwnerAddress = "xA", SmartContractUID = "vault-1", EncryptedBlob = "newer", PlaintextHash = "h2", GroupPublicKey = "G-VAULT-1", StoredTimestamp = T0 + 5 }));
            var replaced = FrostPeerKeyBackup.GetBackup("xA", "vault-1")!;
            Assert.Equal(id, replaced.Id);
            Assert.Equal("newer", replaced.EncryptedBlob);
            Assert.Equal(12, FrostPeerKeyBackup.GetBackupCount());

            // Another group key: refused, and what is held stays.
            Assert.False(Save("xA", "vault-1", groupKey: "another-key"));
            Assert.Equal("newer", FrostPeerKeyBackup.GetBackup("xA", "vault-1")!.EncryptedBlob);
            Assert.Equal(12, FrostPeerKeyBackup.GetBackupCount());
        }

        [Fact]
        public void TrimmingUnboundBackups_CountsThemAsBefore_AndABackupKeptAsItsContracts_KeepsItsBlob()
        {
            var late = T0 + 2 * FrostPeerKeyBackup.UnboundGraceSeconds;
            var total = FrostPeerKeyBackup.MaxUnboundBackupsPerOwner + 3;
            for (var i = 0; i < total; i++)
                Assert.True(Save("xA", $"session-{i:D2}", unbound: true, stored: T0 + i));
            Assert.True(Save("xB", "session-of-b", unbound: true, stored: T0)); // another owner's is not counted or touched
            Assert.True(Save("xA", "vault-1"));                                   // nor a bound one

            // The three oldest give way; the oldest of them has come to name a contract and is kept as that contract's.
            var removed = FrostPeerKeyBackup.TrimUnbound("xA", uid => uid == "session-00", late);

            Assert.Equal(2, removed);
            var kept = FrostPeerKeyBackup.GetBackup("xA", "session-00")!;
            Assert.False(kept.Unbound);
            Assert.Equal(Blob("xA", "session-00"), kept.EncryptedBlob);
            Assert.Equal("g-session-00", kept.GroupPublicKey);
            Assert.Equal(T0, kept.StoredTimestamp);
            Assert.False(FrostPeerKeyBackup.HasBackup("xA", "session-01"));
            Assert.False(FrostPeerKeyBackup.HasBackup("xA", "session-02"));
            Assert.True(FrostPeerKeyBackup.HasBackup("xA", "session-03"));
            Assert.True(FrostPeerKeyBackup.HasBackup("xB", "session-of-b"));
            Assert.True(FrostPeerKeyBackup.HasBackup("xA", "vault-1"));
        }

        [Fact]
        public void TheStalePurge_StampsAndClears_AndABackupItStamps_KeepsItsBlob()
        {
            Fill();
            var active = new List<string> { "xA", "xB" };

            Assert.Equal(0, FrostPeerKeyBackup.DeleteStaleBackups(active, T0));
            var stamped = FrostPeerKeyBackup.GetBackup("xC", "vault-3")!;
            Assert.Equal(T0, stamped.MissingSince);
            Assert.Equal(Blob("xC", "vault-3"), stamped.EncryptedBlob);
            Assert.Equal(0, FrostPeerKeyBackup.GetBackup("xA", "vault-3")!.MissingSince);

            active.Add("xC");
            Assert.Equal(0, FrostPeerKeyBackup.DeleteStaleBackups(active, T0 + 10));
            var cleared = FrostPeerKeyBackup.GetBackup("xC", "vault-3")!;
            Assert.Equal(0, cleared.MissingSince);
            Assert.Equal(Blob("xC", "vault-3"), cleared.EncryptedBlob);

            active.Remove("xA");
            Assert.Equal(0, FrostPeerKeyBackup.DeleteStaleBackups(active, T0 + 20));
            Assert.Equal(4, FrostPeerKeyBackup.DeleteStaleBackups(active, T0 + 21 + FrostPeerKeyBackup.StaleGraceSeconds));
            Assert.Empty(FrostPeerKeyBackup.GetBackupsForOwner("xA"));
            Assert.Equal(8, FrostPeerKeyBackup.GetBackupCount());
        }
    }
}
