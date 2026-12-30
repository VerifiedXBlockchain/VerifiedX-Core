using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Snapshot-restore recovery layer tests: LastModifiedHeight stamping via the typed
    /// extension overloads, deletion tombstones, slot rotation/diffing in StateSnapshotService,
    /// restore-slot selection, and crash-mid-update handling.
    ///
    /// All chain-derived live collections are backed by ONE temp LiteDB file (collection names
    /// are globally unique) and the snapshot store by a second — mirroring production layout
    /// closely enough for the copy/diff logic while keeping the fixture small.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class StateSnapshotTests : IDisposable
    {
        private readonly string _livePath;
        private readonly string _snapPath;
        private readonly LiteDatabase _live;
        private readonly LiteDatabase _snap;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        /// <summary>Set by a test that writes into a slot itself: its digests then describe other rows.</summary>
        private bool _slotWrittenByTheTest;

        public StateSnapshotTests()
        {
            _livePath = Path.Combine(Path.GetTempPath(), $"snap_live_{Guid.NewGuid():N}.db");
            _snapPath = Path.Combine(Path.GetTempPath(), $"snap_store_{Guid.NewGuid():N}.db");
            _live = new LiteDatabase(new ConnectionString { Filename = _livePath, Connection = ConnectionType.Direct });
            _snap = new LiteDatabase(new ConnectionString { Filename = _snapPath, Connection = ConnectionType.Direct });

            // Every chain-derived source the snapshot spec list reads from:
            DbContext.DB_AccountStateTrei = _live;
            DbContext.DB_SmartContractStateTrei = _live;
            DbContext.DB_WorldStateTrei = _live;
            DbContext.DB_DecShopStateTrei = _live;
            DbContext.DB_DNR = _live;
            DbContext.DB_TopicTrei = _live;
            DbContext.DB_Vote = _live;
            DbContext.DB_Wallet = _live;
            DbContext.DB_Reserve = _live;
            DbContext.DB_TokenizedWithdrawals = _live;
            DbContext.DB_VBTCWithdrawalRequests = _live;
            DbContext.DB_vBTC = _live;
            DbContext.DB_Privacy = _live;
            DbContext.DB_BtcAttest = _live;
            DbContext.DB_Snapshot = _snap;

            Globals.TreisUpdating = false;
            Globals.IsChainSynced = true; // the cycles here are a synced node's; one that catches up says so
            Globals.LastBlock = new Block { Height = 100 };
            StateWriteContext.Clear();

            // Snapshot cycles refuse to run on state not flagged synced.
            StateTreiStatusService.SetSynced(100);
        }

        public void Dispose()
        {
            StateWriteContext.Clear();
            StateSnapshotService.BackgroundCopyDoneForTests = null;
            StateSnapshotService.RollStepForTests = null;
            try { StateSnapshotService.RebuildCopy?.Wait(TimeSpan.FromSeconds(30)); } catch { }
            StateSnapshotService.ForgetRebuildForTests(); // a roll under way is stopped and waited for first
            Globals.IsChainSynced = _priorSynced;
            // On every route a test takes, a slot marked valid holds the rows of the digests it was marked with.
            var mismatched = _slotWrittenByTheTest || DbContext.DB_Snapshot != _snap ? new List<int>()
                : StateSnapshotService.GetSlots().Where(x => x.Status == SnapshotSlotStatus.Valid && !StateSnapshotService.SlotHoldsItsRowsForTests(x)).Select(x => x.SlotId).ToList();
            try { _live.Dispose(); } catch { }
            try { _snap.Dispose(); } catch { }
            DbContext.DB_AccountStateTrei = null;
            DbContext.DB_SmartContractStateTrei = null;
            DbContext.DB_WorldStateTrei = null;
            DbContext.DB_DecShopStateTrei = null;
            DbContext.DB_DNR = null;
            DbContext.DB_TopicTrei = null;
            DbContext.DB_Vote = null;
            DbContext.DB_Wallet = null;
            DbContext.DB_Reserve = null;
            DbContext.DB_TokenizedWithdrawals = null;
            DbContext.DB_VBTCWithdrawalRequests = null;
            DbContext.DB_vBTC = null;
            DbContext.DB_Privacy = null;
            DbContext.DB_BtcAttest = null;
            DbContext.DB_Snapshot = null;
            try { if (File.Exists(_livePath)) File.Delete(_livePath); } catch { }
            try { if (File.Exists(_snapPath)) File.Delete(_snapPath); } catch { }
            Assert.Empty(mismatched);
        }

        private ILiteCollection<AccountStateTrei> Accounts()
            => _live.GetCollection<AccountStateTrei>(DbContext.RSRV_ASTATE_TREI);

        private ILiteCollection<SmartContractStateTrei> Contracts()
            => _live.GetCollection<SmartContractStateTrei>(DbContext.RSRV_SCSTATE_TREI);

        private static AccountStateTrei NewAccount(string key, decimal balance) => new AccountStateTrei
        {
            Key = key,
            Balance = balance,
            Nonce = 0,
            StateRoot = "root",
            CodeHash = "hash"
        };

        private static SmartContractStateTrei NewContract(string uid) => new SmartContractStateTrei
        {
            SmartContractUID = uid,
            ContractData = "data",
            MinterAddress = "minter",
            OwnerAddress = "owner"
        };

        // ── Stamping ────────────────────────────────────────────────────────────────────────

        [Fact]
        public void TypedOverloads_StampLastModifiedHeight_OnInsertAndUpdate()
        {
            StateWriteContext.SetHeight(42);
            try
            {
                var col = Accounts();
                var acct = NewAccount("addr1", 10m);
                col.InsertSafe(acct); // must resolve to the typed stamping overload

                var stored = col.FindOne(x => x.Key == "addr1");
                Assert.Equal(42, stored.LastModifiedHeight);

                StateWriteContext.SetHeight(55);
                stored.Balance = 25m;
                col.UpdateSafe(stored);

                stored = col.FindOne(x => x.Key == "addr1");
                Assert.Equal(55, stored.LastModifiedHeight);
                Assert.Equal(25m, stored.Balance);
            }
            finally
            {
                StateWriteContext.Clear();
            }
        }

        [Fact]
        public async Task TypedOverloads_StampAsyncWrites_AndSmartContracts()
        {
            StateWriteContext.SetHeight(77);
            try
            {
                var accounts = Accounts();
                await accounts.InsertSafeAsync(NewAccount("addr2", 1m));
                Assert.Equal(77, accounts.FindOne(x => x.Key == "addr2").LastModifiedHeight);

                var contracts = Contracts();
                SmartContractStateTrei.SaveSmartContract(NewContract("sc:1"));
                Assert.Equal(77, contracts.FindOne(x => x.SmartContractUID == "sc:1").LastModifiedHeight);
            }
            finally
            {
                StateWriteContext.Clear();
            }
        }

        [Fact]
        public void StampHeight_FallsBackToOverStamp_WhenContextUnset()
        {
            StateWriteContext.Clear();
            Globals.LastBlock = new Block { Height = 500 };

            // Over-stamp (tip + 1) is the safe direction: an unchanged record copied one extra
            // time is harmless, an under-stamped change missed by the diff is corruption.
            Assert.Equal(501, StateWriteContext.StampHeight);

            StateWriteContext.SetHeight(123);
            Assert.Equal(123, StateWriteContext.StampHeight);
            StateWriteContext.Clear();
            Assert.Equal(501, StateWriteContext.StampHeight);
        }

        // ── Tombstones ──────────────────────────────────────────────────────────────────────

        [Fact]
        public void DeleteSmartContract_WritesTombstone()
        {
            StateWriteContext.SetHeight(88);
            try
            {
                var sc = NewContract("sc:doomed");
                SmartContractStateTrei.SaveSmartContract(sc);
                SmartContractStateTrei.DeleteSmartContract(sc);

                var tombstones = StateTombstone.GetTombstones().FindAll().ToList();
                var ts = Assert.Single(tombstones);
                Assert.Equal(StateTombstone.COLL_SCSTATE, ts.SourceColl);
                Assert.Equal("sc:doomed", ts.Key);
                Assert.Equal(88, ts.Height);
            }
            finally
            {
                StateWriteContext.Clear();
            }
        }

        // ── Rotation / diffing ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task UpdateCycle_RotatesThreeSlots_AndDiffCopiesChanges()
        {
            SeedAccount("alice", 100m, stamp: 35);
            SeedAccount("bob", 50m, stamp: 35);

            await StateSnapshotService.UpdateCycleAsync(40); // slot A full copy @40
            await StateSnapshotService.UpdateCycleAsync(50); // slot B full copy @50
            await StateSnapshotService.UpdateCycleAsync(60); // slot C full copy @60

            var heights = StateSnapshotService.GetSlots().Select(x => x.Height).OrderBy(x => x).ToArray();
            Assert.Equal(new long[] { 40, 50, 60 }, heights);
            Assert.All(StateSnapshotService.GetSlots(), s => Assert.Equal(SnapshotSlotStatus.Valid, s.Status));

            // Mutate alice at height 65 — only the slot that rolls forward past 65 sees it.
            SeedAccount("alice", 999m, stamp: 65);

            await StateSnapshotService.UpdateCycleAsync(70); // oldest slot (40) rolls to 70 via diff

            var slots = StateSnapshotService.GetSlots();
            var rolled = slots.Single(x => x.Height == 70);
            var stale = slots.Single(x => x.Height == 50);

            Assert.Equal(999m, SlotBalance(rolled.SlotId, "alice"));
            Assert.Equal(100m, SlotBalance(stale.SlotId, "alice"));
            Assert.Equal(50m, SlotBalance(rolled.SlotId, "bob")); // untouched record still present after diff
        }

        [Fact]
        public async Task UpdateCycle_PropagatesDeletionsViaTombstones_AndPrunes()
        {
            StateWriteContext.SetHeight(35);
            SmartContractStateTrei.SaveSmartContract(NewContract("sc:burn"));
            StateWriteContext.Clear();

            await StateSnapshotService.UpdateCycleAsync(40);
            await StateSnapshotService.UpdateCycleAsync(50);
            await StateSnapshotService.UpdateCycleAsync(60);

            // Burn at height 65 — deletion must reach the slot rolling 40 → 70.
            StateWriteContext.SetHeight(65);
            SmartContractStateTrei.DeleteSmartContract(NewContract("sc:burn"));
            StateWriteContext.Clear();

            await StateSnapshotService.UpdateCycleAsync(70);

            var rolled = StateSnapshotService.GetSlots().Single(x => x.Height == 70);
            Assert.Equal(0, SlotCount(rolled.SlotId, "scstate", "sc:burn"));

            // Slots at 50/60 still predate the burn and legitimately keep the record.
            var stale = StateSnapshotService.GetSlots().Single(x => x.Height == 50);
            Assert.Equal(1, SlotCount(stale.SlotId, "scstate", "sc:burn"));

            // Once every slot has rolled past the tombstone height it gets pruned.
            await StateSnapshotService.UpdateCycleAsync(80); // 50 → 80
            await StateSnapshotService.UpdateCycleAsync(90); // 60 → 90
            Assert.Equal(0, StateTombstone.GetTombstones().Count());

            Assert.All(StateSnapshotService.GetSlots(),
                s => Assert.Equal(0, SlotCount(s.SlotId, "scstate", "sc:burn")));
        }

        private void AssertContractLookup(int slot)
        {
            var contracts = _snap.GetCollection($"s{slot}_scstate");
            // Read to its end: GetPlan stops at the first row and leaves the read open, which a checkpoint on another thread waits for.
            using var plan = _snap.Execute($"EXPLAIN SELECT $ FROM {contracts.Name} WHERE $.SmartContractUID = @0", "sc:gone");
            Assert.True(plan.Read());
            Assert.Equal("SmartContractUID", plan.Current["index"]["name"].AsString);
            Assert.False(plan.Read());
        }

        [Fact]
        public async Task ContractDeletions_UseTheContractIndexInEachSlot_AndKeepTheNewCopy()
        {
            DbContext.DB = _live;
            try
            {
                var blocks = _live.GetCollection<Block>(DbContext.RSRV_BLOCKS);
                async Task Copy(long height)
                {
                    var hash = $"canon-{height}";
                    blocks.Insert(new Block { Height = height, Hash = hash, Transactions = new List<Transaction>() });
                    await StateSnapshotService.UpdateCycleAsync(height, hash);
                }
                ILiteCollection<BsonDocument> Contracts(int slot) => _snap.GetCollection($"s{slot}_scstate");
                using (StateWriteContext.WritingAt(35))
                    foreach (var id in new[] { "sc:gone", "sc:again", "sc:keep" })
                        SmartContractStateTrei.SaveSmartContract(NewContract(id));
                foreach (var height in new long[] { 40, 50, 60 }) await Copy(height);
                var slots = StateSnapshotService.GetSlots();
                Assert.Equal(SnapshotManifest.SlotCount, slots.Count);
                foreach (var slot in slots) AssertContractLookup(slot.SlotId);

                // A slot from an earlier version can still have just the primary index.
                var oldest = slots.Single(slot => slot.Height == 40).SlotId;
                Assert.True(Contracts(oldest).DropIndex("SmartContractUID"));
                StateSnapshotService.EnsureDeletionIndexes(_snap);
                AssertContractLookup(oldest);
                using (StateWriteContext.WritingAt(65))
                {
                    SmartContractStateTrei.DeleteSmartContract(NewContract("sc:gone"));
                    SmartContractStateTrei.DeleteSmartContract(NewContract("sc:again"));
                }
                using (StateWriteContext.WritingAt(66))
                {
                    var replacement = NewContract("sc:again");
                    replacement.OwnerAddress = "replacement";
                    SmartContractStateTrei.SaveSmartContract(replacement);
                }

                foreach (var height in new long[] { 70, 80, 90 })
                {
                    await Copy(height);
                    var slot = StateSnapshotService.GetSlots().Single(s => s.Height == height);
                    Assert.Equal(SnapshotSlotStatus.Valid, slot.Status);
                    AssertContractLookup(slot.SlotId);
                    Assert.Equal(0, SlotCount(slot.SlotId, "scstate", "sc:gone"));
                    Assert.Equal(1, SlotCount(slot.SlotId, "scstate", "sc:keep"));
                    var again = Assert.Single(Contracts(slot.SlotId).Find(DbQuery.EQ("$.SmartContractUID", "sc:again")));
                    Assert.Equal("replacement", again["OwnerAddress"].AsString);
                }
            }
            finally { DbContext.DB = null; }
        }

        [Fact]
        public async Task ARollback_DropsDeletionsFromTheDiscardedBlocks_AndKeepsTheOnesBelowIt()
        {
            DbContext.DB = _live; // anchored slots, so slot 40 diffs forward instead of being copied whole
            try
            {
                var blocks = _live.GetCollection<Block>(DbContext.RSRV_BLOCKS);
                StateWriteContext.SetHeight(35);
                SmartContractStateTrei.SaveSmartContract(NewContract("sc:nft"));
                SmartContractStateTrei.SaveSmartContract(NewContract("sc:burned"));
                StateWriteContext.Clear();
                foreach (var h in new long[] { 40, 50, 60 })
                {
                    blocks.Insert(new Block { Height = h, Hash = $"canon-{h}", Transactions = new List<Transaction>() });
                    await StateSnapshotService.UpdateCycleAsync(h, $"canon-{h}");
                }

                // Burned at 61 on the chain that stays; sc:nft burned at 65 on a branch that is then rolled back to 62.
                StateWriteContext.SetHeight(61);
                SmartContractStateTrei.DeleteSmartContract(NewContract("sc:burned"));
                StateWriteContext.SetHeight(65);
                SmartContractStateTrei.DeleteSmartContract(NewContract("sc:nft"));
                StateWriteContext.Clear();

                StateSnapshotService.InvalidateAbove(62);
                // The rollback brings sc:nft back with its original stamp, below every slot height.
                StateWriteContext.SetHeight(35);
                SmartContractStateTrei.SaveSmartContract(NewContract("sc:nft"));
                StateWriteContext.Clear();

                blocks.Insert(new Block { Height = 70, Hash = "canon-70", Transactions = new List<Transaction>() });
                await StateSnapshotService.UpdateCycleAsync(70, "canon-70"); // slot 40 diffs forward to 70

                var rolled = StateSnapshotService.GetSlots().Single(x => x.Height == 70);
                Assert.Equal(SnapshotSlotStatus.Valid, rolled.Status);
                Assert.Equal(1, SlotCount(rolled.SlotId, "scstate", "sc:nft"));
                Assert.Equal(0, SlotCount(rolled.SlotId, "scstate", "sc:burned"));
            }
            finally
            {
                DbContext.DB = null;
            }
        }

        [Fact]
        public void DeletionRecordsAboveTheStoredTip_AreDropped_AtOrBelowItKept()
        {
            var tombstones = StateTombstone.GetTombstones()!;
            tombstones.Insert(new StateTombstone { SourceColl = StateTombstone.COLL_SCSTATE, Key = "at-tip", Height = 60 });
            tombstones.Insert(new StateTombstone { SourceColl = StateTombstone.COLL_SCSTATE, Key = "orphan", Height = 61 });

            StateSnapshotService.DropDeletionRecordsAbove(60);

            Assert.Equal(new[] { "at-tip" }, tombstones.FindAll().Select(x => x.Key).ToArray());
        }

        [Fact]
        public async Task TheFirstStartAfterAFormatChange_DropsEveryDeletionRecord_AndLaterStartsKeepThem()
        {
            SeedAccount("alice", 100m, stamp: 35);
            await StateSnapshotService.UpdateCycleAsync(40);
            await StateSnapshotService.UpdateCycleAsync(50);
            var tombstones = StateTombstone.GetTombstones()!;
            tombstones.Insert(new StateTombstone { SourceColl = StateTombstone.COLL_SCSTATE, Key = "left-over", Height = 45 }); // below the tip

            // A later start with slots in the current format keeps the records.
            StateSnapshotService.ResetAfterFormatChange();
            Assert.Equal(1, tombstones.Count());

            // A slot written by an older build: the first start of this one drops them all and invalidates the slots.
            var old = StateSnapshotService.GetSlots().First(x => x.Status == SnapshotSlotStatus.Valid);
            old.SchemaVersion = SnapshotManifest.CurrentSchemaVersion - 1;
            SnapshotManifest.GetManifest()!.Upsert(old);

            StateSnapshotService.ResetAfterFormatChange();

            Assert.Equal(0, tombstones.Count());
            Assert.False(StateSnapshotService.HasValidSlot());
        }

        [Fact]
        public async Task UpdateCycle_SkipsWhenStateNotSynced()
        {
            StateTreiStatusService.SetFailed("test: dirty state");
            await StateSnapshotService.UpdateCycleAsync(40);
            Assert.False(StateSnapshotService.HasValidSlot());
        }

        [Fact]
        public async Task UpdateCycle_RunsWhenNoStatusRecordExists()
        {
            // Fresh-sync wallets build state via full validation from genesis and never run
            // ResetTreis, so no StateTreiStatus record exists — snapshots must still run.
            _live.GetCollection("state_trei_status").DeleteAll();
            Assert.Null(StateTreiStatusService.GetStatus());

            SeedAccount("alice", 100m, stamp: 35);
            await StateSnapshotService.UpdateCycleAsync(40);

            Assert.True(StateSnapshotService.HasValidSlot());
            Assert.Equal(40, StateSnapshotService.PickSlotForRestore(40)!.Height);
        }

        // ── Restore-slot selection ──────────────────────────────────────────────────────────

        [Fact]
        public async Task PickSlotForRestore_ChoosesNewestSlotAtOrBelowTarget()
        {
            SeedAccount("alice", 100m, stamp: 35);
            await StateSnapshotService.UpdateCycleAsync(40);
            await StateSnapshotService.UpdateCycleAsync(50);
            await StateSnapshotService.UpdateCycleAsync(60);

            Assert.Equal(50, StateSnapshotService.PickSlotForRestore(55)!.Height);
            Assert.Equal(60, StateSnapshotService.PickSlotForRestore(60)!.Height);
            Assert.Equal(40, StateSnapshotService.PickSlotForRestore(41)!.Height);
            Assert.Null(StateSnapshotService.PickSlotForRestore(39)); // below oldest → ResetTreis fallback
        }

        [Fact]
        public async Task InvalidateAbove_ExcludesForkTaintedSlots()
        {
            SeedAccount("alice", 100m, stamp: 35);
            await StateSnapshotService.UpdateCycleAsync(40);
            await StateSnapshotService.UpdateCycleAsync(50);
            await StateSnapshotService.UpdateCycleAsync(60);

            StateSnapshotService.InvalidateAbove(45);

            Assert.Equal(40, StateSnapshotService.PickSlotForRestore(60)!.Height);
            Assert.Equal(2, StateSnapshotService.GetSlots().Count(x => x.Status == SnapshotSlotStatus.Invalid));
        }

        [Fact]
        public async Task PickVerifiedSlot_RejectsForkTaintedSnapshot_ByBlockHashAnchor()
        {
            // Block store lives in DbContext.DB — give it a temp home for this test.
            DbContext.DB = _live;
            try
            {
                var blocks = _live.GetCollection<Block>(DbContext.RSRV_BLOCKS);
                blocks.Insert(new Block { Height = 40, Hash = "canonical-hash-40", Transactions = new List<Transaction>() });
                blocks.Insert(new Block { Height = 50, Hash = "canonical-hash-50", Transactions = new List<Transaction>() });

                SeedAccount("alice", 100m, stamp: 35);
                await StateSnapshotService.UpdateCycleAsync(40, "canonical-hash-40");
                await StateSnapshotService.UpdateCycleAsync(50, "FORK-hash-50"); // taken on a fork branch

                // Height-only picker would happily hand back the fork-tainted slot at 50...
                Assert.Equal(50, StateSnapshotService.PickSlotForRestore(55)!.Height);

                // ...the verified picker rejects it (hash mismatch vs block store), invalidates it,
                // and falls back to the older clean slot.
                var verified = StateSnapshotService.PickVerifiedSlotForRestore(55);
                Assert.NotNull(verified);
                Assert.Equal(40, verified!.Height);
                Assert.Contains(StateSnapshotService.GetSlots(), s => s.Height == 50 && s.Status == SnapshotSlotStatus.Invalid);

                // A slot whose anchor block is missing from the store entirely is also rejected.
                blocks.DeleteMany(x => x.Height == 40);
                Assert.Null(StateSnapshotService.PickVerifiedSlotForRestore(55));
            }
            finally
            {
                DbContext.DB = null;
            }
        }

        /// <summary>
        /// A slot taken on a branch a fast rollback removed: its anchor block was replaced, so the next cycle rebuilds it
        /// rather than diffing forward from its height (which kept the dead branch's state and re-anchored it).
        /// </summary>
        [Fact]
        public async Task UpdateCycle_RebuildsASlotWhoseAnchorBlockWasReplaced()
        {
            DbContext.DB = _live;
            try
            {
                var blocks = _live.GetCollection<Block>(DbContext.RSRV_BLOCKS);
                blocks.Insert(new Block { Height = 40, Hash = "fork-40", Transactions = new List<Transaction>() });
                SeedAccount("alice", 100m, stamp: 35);
                await StateSnapshotService.UpdateCycleAsync(40, "fork-40");
                foreach (var h in new long[] { 50, 60 })
                {
                    blocks.Insert(new Block { Height = h, Hash = $"canon-{h}", Transactions = new List<Transaction>() });
                    await StateSnapshotService.UpdateCycleAsync(h, $"canon-{h}");
                }

                // Block 40 is rolled back and replaced; the replacement's write is stamped at 40.
                blocks.DeleteMany(x => x.Height == 40);
                blocks.Insert(new Block { Height = 40, Hash = "canon-40", Transactions = new List<Transaction>() });
                SeedAccount("alice", 70m, stamp: 40);
                blocks.Insert(new Block { Height = 70, Hash = "canon-70", Transactions = new List<Transaction>() });

                await StateSnapshotService.UpdateCycleAsync(70, "canon-70"); // rolls the oldest slot (40) forward

                var rolled = StateSnapshotService.GetSlots().Single(x => x.Height == 70);
                Assert.Equal(70m, SlotBalance(rolled.SlotId, "alice"));
            }
            finally
            {
                DbContext.DB = null;
            }
        }

        [Fact]
        public async Task ASlotFromBeforeTheAnchorCheck_IsNotRestored_AndIsRebuilt()
        {
            SeedAccount("alice", 100m, stamp: 35);
            await StateSnapshotService.UpdateCycleAsync(40);
            var manifest = SnapshotManifest.GetManifest()!;
            var old = StateSnapshotService.GetSlots().Single(x => x.Height == 40);
            old.SchemaVersion = 1; // written by a build before the anchor check
            manifest.Upsert(old);

            Assert.Null(StateSnapshotService.PickSlotForRestore(45));

            SeedAccount("alice", 70m, stamp: 40); // what the slot's diff from 40 would miss
            await StateSnapshotService.UpdateCycleAsync(50);
            await StateSnapshotService.UpdateCycleAsync(60);
            await StateSnapshotService.UpdateCycleAsync(70); // reaches the old slot: rebuilt, not diffed

            var slots = StateSnapshotService.GetSlots();
            Assert.All(slots.Where(x => x.Status == SnapshotSlotStatus.Valid), x => Assert.Equal(SnapshotManifest.CurrentSchemaVersion, x.SchemaVersion));
            Assert.Equal(70m, SlotBalance(slots.Single(x => x.SlotId == old.SlotId).SlotId, "alice"));
        }

        [Fact]
        public async Task UpdateCycle_StillRollsAnAnchoredSlotForwardOnALinearChain()
        {
            DbContext.DB = _live;
            try
            {
                var blocks = _live.GetCollection<Block>(DbContext.RSRV_BLOCKS);
                SeedAccount("alice", 100m, stamp: 35);
                foreach (var h in new long[] { 40, 50, 60 })
                {
                    blocks.Insert(new Block { Height = h, Hash = $"canon-{h}", Transactions = new List<Transaction>() });
                    await StateSnapshotService.UpdateCycleAsync(h, $"canon-{h}");
                }
                SeedAccount("alice", 999m, stamp: 65);
                blocks.Insert(new Block { Height = 70, Hash = "canon-70", Transactions = new List<Transaction>() });

                await StateSnapshotService.UpdateCycleAsync(70, "canon-70");

                var rolled = StateSnapshotService.GetSlots().Single(x => x.Height == 70);
                Assert.Equal(SnapshotSlotStatus.Valid, rolled.Status);
                Assert.Equal("canon-70", rolled.BlockHash);
                Assert.Equal(999m, SlotBalance(rolled.SlotId, "alice"));
                Assert.NotNull(StateSnapshotService.PickVerifiedSlotForRestore(70));
            }
            finally
            {
                DbContext.DB = null;
            }
        }

        [Fact]
        public async Task CrashMidUpdate_SlotLeftUpdating_IsSkippedAndRebuilt()
        {
            SeedAccount("alice", 100m, stamp: 35);
            await StateSnapshotService.UpdateCycleAsync(40);
            await StateSnapshotService.UpdateCycleAsync(50);

            // Simulate a crash mid-cycle: slot stuck in Updating.
            var manifest = SnapshotManifest.GetManifest();
            var victim = StateSnapshotService.GetSlots().Single(x => x.Height == 40);
            victim.Status = SnapshotSlotStatus.Updating;
            manifest.Upsert(victim);

            Assert.Equal(50, StateSnapshotService.PickSlotForRestore(100)!.Height); // Updating slot skipped

            // Next cycle prefers the broken slot and rebuilds it via full copy.
            await StateSnapshotService.UpdateCycleAsync(60);
            var rebuilt = StateSnapshotService.GetSlots().Single(x => x.SlotId == victim.SlotId);
            Assert.Equal(SnapshotSlotStatus.Valid, rebuilt.Status);
            Assert.Equal(60, rebuilt.Height);
            Assert.Equal(100m, SlotBalance(rebuilt.SlotId, "alice"));
        }

        // ── Restore round-trip ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task RestoreSlotToLive_RoundTripsAllRecords()
        {
            SeedAccount("alice", 100m, stamp: 35);
            StateWriteContext.SetHeight(35);
            SmartContractStateTrei.SaveSmartContract(NewContract("sc:keep"));
            StateWriteContext.Clear();

            await StateSnapshotService.UpdateCycleAsync(40);
            var slot = StateSnapshotService.PickSlotForRestore(40)!;

            // Diverge live state after the snapshot, then wipe it (as TryRestoreAsync does).
            SeedAccount("alice", 1m, stamp: 45);
            SeedAccount("mallory", 666m, stamp: 45);
            Accounts().DeleteAllSafe();
            Contracts().DeleteAllSafe();

            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));

            var alice = Accounts().FindOne(x => x.Key == "alice");
            Assert.Equal(100m, alice.Balance);
            Assert.Null(Accounts().FindOne(x => x.Key == "mallory"));
            Assert.NotNull(Contracts().FindOne(x => x.SmartContractUID == "sc:keep"));
        }

        /// <summary>The burned-UID retirements (C-169) are chain state: a snapshot holds them and a restore brings them back.</summary>
        [Fact]
        public async Task RetiredContractUids_AreSnapshot_AndRestored()
        {
            RetiredContractUid.Retire("abc:1", 35, "burn");
            await StateSnapshotService.UpdateCycleAsync(40);
            var slot = StateSnapshotService.PickSlotForRestore(40)!;
            _live.GetCollection(RetiredContractUid.CollectionName).DeleteAll();
            Assert.False(RetiredContractUid.IsRetired("abc:1"));

            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));

            Assert.True(RetiredContractUid.IsRetired("abc:1"));
        }

        /// <summary>
        /// The Bitcoin attestation tables are chain state: a snapshot holds them as they stood at its height, and a
        /// restore brings exactly that back (a coin spent after the snapshot is unspent again, a later header is gone).
        /// Most of them are copied by the LastModifiedHeight stamp, so the second cycle must pick up the later writes.
        /// </summary>
        [Fact]
        public async Task BitcoinAttestationTables_AreSnapshotByStamp_AndRestoredAsTheyStood()
        {
            Assert.True(BtcHeader.TryParse(new string('1', 160), out var first));
            Assert.True(BtcHeader.TryParse(new string('2', 160), out var second));
            SeedAccount("alice", 100m, stamp: 35);

            StateWriteContext.SetHeight(35);
            BtcAttestStore.SaveHeader(900, first!, 35);
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = "5120aa", SmartContractUID = "v:1", DepositAddress = "bc1p", CreatedAtVfxHeight = 35, WatchFromBitcoinHeight = 890 });
            var coin = new VaultCoinRow { Outpoint = "aa:0", SmartContractUID = "v:1", ValueSats = 5_000, Status = VaultCoinStatus.Unspent, CreatedInHeight = 900 };
            BtcAttestStore.SaveCoin(coin, null);
            BtcAttestStore.SaveMeta(new AttestationMetaRow { CheckpointHeight = 800, TipHeight = 900, TipHash = first!.Hash, EventsThroughHeight = 900 });
            BtcAttestStore.SaveSignerSet(new AttestationSignerSetRow { Epoch = 0, AtVfxHeight = 30, Addresses = new List<string> { "a", "b", "c" } });
            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow { Ref = "req|v:1", SmartContractUID = "v:1", RequestHash = "req", Requester = "alice", AmountSats = 4_000, State = VaultWithdrawalState.Waiting, RequestVfxHeight = 35 });
            StateWriteContext.Clear();

            await StateSnapshotService.UpdateCycleAsync(40);
            var early = StateSnapshotService.PickSlotForRestore(40)!;

            // After the snapshot: the coin is spent, a header and a signer set are added, the tip moves.
            StateWriteContext.SetHeight(45);
            BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = "aa:0", SmartContractUID = "v:1", ValueSats = 5_000, Status = VaultCoinStatus.Spent, CreatedInHeight = 900, SpentByTxid = "bb", SpentInHeight = 901 }, coin);
            BtcAttestStore.SaveHeader(901, second!, 45);
            BtcAttestStore.SaveMeta(new AttestationMetaRow { CheckpointHeight = 800, TipHeight = 901, TipHash = second!.Hash, EventsThroughHeight = 901 });
            BtcAttestStore.SaveSignerSet(new AttestationSignerSetRow { Epoch = 1, AtVfxHeight = 45, Addresses = new List<string> { "a", "b", "c", "d" } });
            var pinned = BtcAttestStore.Withdrawal("req|v:1")!;
            pinned.State = VaultWithdrawalState.Pinned;
            pinned.Pins.Add(new VaultPin { Txid = "bb", TxHex = "00", Inputs = new List<string> { "aa:0" }, DestinationSats = 3_000, FeeSats = 1_000, PinnedAtVfxHeight = 45 });
            BtcAttestStore.SaveWithdrawal(pinned);
            StateWriteContext.Clear();
            Assert.Equal(0, BtcAttestStore.Total("v:1").HeldSats);

            // A later cycle copies the rows written since, by their stamp.
            await StateSnapshotService.UpdateCycleAsync(50);
            var late = StateSnapshotService.PickSlotForRestore(50)!;
            Assert.NotEqual(early.SlotId, late.SlotId);

            // The restore path wipes chain state first (BlockRollbackUtility.WipeChainDerivedState).
            Accounts().DeleteAllSafe();
            BtcAttestStore.WipeAll();
            Assert.True(StateSnapshotService.RestoreSlotToLive(late.SlotId));
            Assert.Equal(VaultCoinStatus.Spent, BtcAttestStore.Coin("aa:0")!.Status);
            Assert.Equal(0, BtcAttestStore.Total("v:1").HeldSats);
            Assert.Equal(second.Hash, BtcAttestStore.HeaderAt(901)!.Hash);
            Assert.Equal(901, BtcAttestStore.GetMeta()!.TipHeight);
            Assert.Equal(4, BtcAttestStore.SignerSet(1)!.Addresses.Count);
            Assert.Equal("bb", Assert.Single(BtcAttestStore.Withdrawal("req|v:1")!.Pins).Txid);
            Assert.Empty(BtcAttestStore.FreeCoinsOf("v:1"));

            Accounts().DeleteAllSafe();
            BtcAttestStore.WipeAll();
            Assert.True(StateSnapshotService.RestoreSlotToLive(early.SlotId));
            Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin("aa:0")!.Status);
            Assert.Equal(5_000, BtcAttestStore.Total("v:1").HeldSats);
            Assert.Equal(first.Hash, BtcAttestStore.HeaderAt(900)!.Hash);
            Assert.Null(BtcAttestStore.HeaderAt(901));
            var meta = BtcAttestStore.GetMeta()!;
            Assert.Equal(900, meta.TipHeight);
            Assert.Equal(900, meta.EventsThroughHeight);
            Assert.Equal(new[] { "a", "b", "c" }, BtcAttestStore.SignerSet(0)!.Addresses);
            Assert.Null(BtcAttestStore.SignerSet(1));
            Assert.Equal(VaultWithdrawalState.Waiting, BtcAttestStore.Withdrawal("req|v:1")!.State);
            Assert.Empty(BtcAttestStore.Withdrawal("req|v:1")!.Pins);
            Assert.Equal("aa:0", Assert.Single(BtcAttestStore.FreeCoinsOf("v:1")).Outpoint); // found through its index after the restore
            Assert.Equal("v:1", BtcAttestStore.ScriptRow("5120aa")!.SmartContractUID);
        }

        [Theory]
        [InlineData(false, 41)]
        [InlineData(true, 41)]
        [InlineData(false, 29)]
        public async Task Bootstrap_ChecksTheSlotsAndReadsTheTipAfterTheBlockFinishes(bool slotMade, long height)
        {
            SeedAccount("alice", 100m, stamp: 35);
            Globals.LastBlock = new Block { Height = 40, Hash = "before" };
            var gate = BlockValidatorService.ValidateBlockSemaphore;
            Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(10)));
            Task copying;
            try
            {
                copying = StateSnapshotService.BootstrapAsync();
                Assert.False(copying.IsCompleted);
                Globals.LastBlock = new Block { Height = height, Hash = "after" };
                if (slotMade) await StateSnapshotService.UpdateCycleAsync(height, "after");
            }
            finally { gate.Release(); }
            await copying.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, gate.CurrentCount);
            if (height == 29)
            {
                Assert.False(StateSnapshotService.HasValidSlot()); // rollback below the first snapshot height
                return;
            }
            var slot = Assert.Single(StateSnapshotService.GetSlots().Where(x => x.Status == SnapshotSlotStatus.Valid));
            Assert.Equal((height, "after"), (slot.Height, slot.BlockHash));
        }

        [Fact]
        public async Task Bootstrap_NoOpsOnceAValidSlotExists()
        {
            SeedAccount("alice", 100m, stamp: 35);
            Globals.LastBlock = new Block { Height = 40 };

            await StateSnapshotService.BootstrapAsync();
            Assert.True(StateSnapshotService.HasValidSlot());
            var height = StateSnapshotService.GetSlots().Single(x => x.Status == SnapshotSlotStatus.Valid).Height;
            Assert.Equal(40, height);

            Globals.LastBlock = new Block { Height = 90 };
            await StateSnapshotService.BootstrapAsync(); // must not touch existing slots
            Assert.Equal(height, StateSnapshotService.GetSlots().Single(x => x.Status == SnapshotSlotStatus.Valid).Height);
        }

        // ── Helpers ─────────────────────────────────────────────────────────────────────────

        private void SeedAccount(string key, decimal balance, long stamp)
        {
            StateWriteContext.SetHeight(stamp);
            try
            {
                var col = Accounts();
                var existing = col.FindOne(x => x.Key == key);
                if (existing == null)
                {
                    col.InsertSafe(NewAccount(key, balance));
                }
                else
                {
                    existing.Balance = balance;
                    col.UpdateSafe(existing);
                }
            }
            finally
            {
                StateWriteContext.Clear();
            }
        }

        // ── Reserve transaction rows: copied by stamp ───────────────────────────────────────

        private static ILiteCollection<ReserveTransactions> ReserveRows() => ReserveTransactions.GetReserveTransactionsDb()!;

        private static ReserveTransactions ReserveRow(string hash, ReserveTransactionStatus status = ReserveTransactionStatus.Pending) => new()
        {
            Id = Guid.NewGuid(), Hash = hash, FromAddress = "xRBXreserve", ToAddress = "xTo", Amount = 1m, Fee = 0.00001m,
            Data = new string('d', 2_000), Signature = "sig", ConfirmTimestamp = 1_000, ReserveTransactionStatus = status,
        };

        /// <summary>A reserve row's status in a slot as a restore brings it back, or null when the slot does not hold the row.</summary>
        private string? SlotReserveStatus(int slotId, string hash)
        {
            var row = _snap.GetCollection($"s{slotId}_rsrvtx").FindOne("$.Hash = @0", hash);
            if (row == null) return null;
            var changed = _snap.GetCollection($"s{slotId}_rsrvtxst").FindById(row["_id"]);
            return (changed?["Status"] ?? row["ReserveTransactionStatus"]).AsString;
        }

        private void WriteAt(long height, Action write)
        {
            StateWriteContext.SetHeight(height);
            try { write(); }
            finally { StateWriteContext.Clear(); }
        }

        /// <summary>A cycle at a block the store holds, so the slot is anchored and its next cycle copies by stamp.</summary>
        private async Task AnchoredCycle(long height)
        {
            _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Insert(new Block { Height = height, Hash = $"canon-{height}", Transactions = new List<Transaction>() });
            await StateSnapshotService.UpdateCycleAsync(height, $"canon-{height}");
        }

        [Fact]
        public async Task ReserveRows_AreStampedWhenWritten_AndEveryStatusChangeIsRecordedApart()
        {
            var row = ReserveRow("stamped");
            WriteAt(41, () => ReserveRows().InsertSafe(row));
            Assert.Equal(41, ReserveRows().FindOne(x => x.Hash == "stamped").LastModifiedHeight);

            // A status change keeps the row's stamp (its body is unchanged) and is recorded at the block applied.
            row.ReserveTransactionStatus = ReserveTransactionStatus.Confirmed;
            StateWriteContext.SetHeight(47);
            try { Assert.True(await ReserveRows().UpdateSafeAsync(row)); }
            finally { StateWriteContext.Clear(); }
            var stored = ReserveRows().FindOne(x => x.Hash == "stamped");
            Assert.Equal(41, stored.LastModifiedHeight);
            Assert.Equal(ReserveTransactionStatus.Confirmed, stored.ReserveTransactionStatus);

            // With no block being applied the record is past the tip: copied again, never missed.
            row.ReserveTransactionStatus = ReserveTransactionStatus.CalledBack;
            Assert.True(ReserveRows().UpdateSafe(row));
            Assert.Equal(41, ReserveRows().FindOne(x => x.Hash == "stamped").LastModifiedHeight);

            var changes = ReserveStatusChange.GetChanges()!.FindAll().OrderBy(x => x.Id).ToList();
            Assert.Equal(new[] { (row.Id, ReserveTransactionStatus.Confirmed, 47L), (row.Id, ReserveTransactionStatus.CalledBack, Globals.LastBlock.Height + 1) },
                changes.Select(x => (x.RowId, x.Status, x.Height)).ToArray());
        }

        [Fact]
        public async Task UpdateCycle_CopiesOnlyTheReserveRowsChangedSinceTheSlot_AndTheSlotHoldsThemAll()
        {
            var priorBlocks = DbContext.DB;
            DbContext.DB = _live;
            try { await Body(); } finally { DbContext.DB = priorBlocks; }

            async Task Body()
            {
            WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("settles-later")));
            WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("untouched")));
            // A row from a build before rows were stamped: it carries no stamp at all.
            var legacy = BsonMapper.Global.ToDocument(ReserveRow("written-before-stamps"));
            legacy.Remove("LastModifiedHeight");
            _live.GetCollection(DbContext.RSRV_RESERVE_TRANSACTIONS).Insert(legacy);

            await AnchoredCycle(40);
            await AnchoredCycle(50);
            await AnchoredCycle(60);
            Assert.All(StateSnapshotService.GetSlots().Where(x => x.Height > 0), slot =>
            {
                Assert.Equal("Pending", SlotReserveStatus(slot.SlotId, "settles-later"));
                Assert.Equal("Pending", SlotReserveStatus(slot.SlotId, "written-before-stamps"));
            });

            // Block 65 settles one row and adds another.
            WriteAt(65, () =>
            {
                var settled = ReserveRows().FindOne(x => x.Hash == "settles-later");
                settled.ReserveTransactionStatus = ReserveTransactionStatus.Confirmed;
                Assert.True(ReserveRows().UpdateSafe(settled));
                ReserveRows().InsertSafe(ReserveRow("sent-at-65"));
            });
            // Tell a copied row from one left in place: mark the untouched one in the slot that is about to roll.
            var oldest = StateSnapshotService.GetSlots().Single(x => x.Height == 40);
            var inSlot = _snap.GetCollection($"s{oldest.SlotId}_rsrvtx");
            var marked = inSlot.FindOne("$.Hash = @0", "untouched");
            marked["Signature"] = "left in place";
            inSlot.Update(marked);
            _slotWrittenByTheTest = true;

            await AnchoredCycle(70);

            var rolled = StateSnapshotService.GetSlots().Single(x => x.Height == 70);
            var stale = StateSnapshotService.GetSlots().Single(x => x.Height == 50);
            Assert.Equal(oldest.SlotId, rolled.SlotId);
            Assert.Equal("Confirmed", SlotReserveStatus(rolled.SlotId, "settles-later"));
            Assert.Equal("Pending", SlotReserveStatus(rolled.SlotId, "sent-at-65"));
            Assert.Equal("Pending", SlotReserveStatus(rolled.SlotId, "written-before-stamps"));
            Assert.Equal("left in place", inSlot.FindOne("$.Hash = @0", "untouched")["Signature"].AsString); // not copied again
            Assert.Equal(4, inSlot.Count());
            // The slot that did not roll still holds block 50's rows.
            Assert.Equal("Pending", SlotReserveStatus(stale.SlotId, "settles-later"));
            Assert.Null(SlotReserveStatus(stale.SlotId, "sent-at-65"));
            }
        }

        [Fact]
        public async Task ASlotRolledForwardByStamp_RestoresTheReserveRowsAsTheyAre()
        {
            var priorBlocks = DbContext.DB;
            DbContext.DB = _live;
            try { await Body(); } finally { DbContext.DB = priorBlocks; }

            async Task Body()
            {
            for (var i = 0; i < 20; i++)
                WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("row-" + i)));
            await AnchoredCycle(40);
            await AnchoredCycle(50);
            await AnchoredCycle(60);
            for (var h = 61; h <= 69; h++)
                WriteAt(h, () =>
                {
                    var row = ReserveRows().FindOne(x => x.Hash == "row-" + (h - 60));
                    row.ReserveTransactionStatus = ReserveTransactionStatus.Confirmed;
                    Assert.True(ReserveRows().UpdateSafe(row));
                    ReserveRows().InsertSafe(ReserveRow("late-" + h));
                });
            await AnchoredCycle(70);

            var raw = _live.GetCollection(DbContext.RSRV_RESERVE_TRANSACTIONS);
            var before = raw.FindAll().OrderBy(d => d["Hash"].AsString).Select(d => d.ToString()).ToList();
            var rolled = StateSnapshotService.GetSlots().Single(x => x.Height == 70);

            // As a restore does: the live table is emptied, then the slot is copied back by the node's own restore.
            raw.DeleteAll();
            Assert.True(StateSnapshotService.RestoreSlotToLive(rolled.SlotId));

            Assert.Equal(29, before.Count);
            Assert.Equal(before, raw.FindAll().OrderBy(d => d["Hash"].AsString).Select(d => d.ToString()).ToList());
            }
        }

        // ── Settled reserve rows are copied once a slot; whole copies run off the block path ──────────────────────

        private static Block BlockAt(long height) => new Block { Height = height, Hash = $"canon-{height}", Timestamp = 2_000 + height, Transactions = new List<Transaction>() };

        /// <summary>A cycle as the block path runs it, at a block the store holds.</summary>
        private async Task BlockPathCycle(long height)
        {
            _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(height));
            await StateSnapshotService.UpdateCycleAsync(height, $"canon-{height}", rebuildInBackground: true);
            await RollDone();
        }

        /// <summary>Waits for the slot a block-path cycle handed over to be rolled forward.</summary>
        private static async Task RollDone()
        {
            if (StateSnapshotService.RollCopy is { } roll) await roll.WaitAsync(TimeSpan.FromSeconds(30));
        }

        private List<string> LiveReserveRows() =>
            _live.GetCollection(DbContext.RSRV_RESERVE_TRANSACTIONS).FindAll().OrderBy(d => d["Hash"].AsString).Select(d => d.ToString()).ToList();

        /// <summary>The live state emptied and refilled from the slot by the node's own restore, as TryRestoreAsync does: the reserve table after it.</summary>
        private List<string> RestoredReserveRows(int slotId)
        {
            foreach (var coll in StateSnapshotService.SourceCollectionNames)
                _live.GetCollection(coll).DeleteAll();
            Assert.True(StateSnapshotService.RestoreSlotToLive(slotId));
            return LiveReserveRows();
        }

        private async Task WithBlockStore(Func<Task> body)
        {
            var priorBlocks = DbContext.DB;
            DbContext.DB = _live;
            try { await body(); } finally { DbContext.DB = priorBlocks; }
        }

        [Fact]
        public async Task RowsThatSettleTogether_AreNotCopiedAgain_AndTheSlotRestoresThemSettled()
        {
            await WithBlockStore(async () =>
            {
                for (var i = 0; i < 30; i++)
                    WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("due-together-" + i)));
                await AnchoredCycle(40);
                await AnchoredCycle(50);
                await AnchoredCycle(60);

                // Tell a row copied again from one left in place, in every slot.
                foreach (var slot in StateSnapshotService.GetSlots().Where(x => x.Height > 0))
                {
                    var inSlot = _snap.GetCollection($"s{slot.SlotId}_rsrvtx");
                    foreach (var doc in inSlot.FindAll().ToList())
                    {
                        doc["Signature"] = "left in place";
                        inSlot.Update(doc);
                    }
                }
                _slotWrittenByTheTest = true;

                // Every row falls due after block 65 and settles there, as the block path settles them.
                var due = ReserveRows().FindAll().ToList();
                Assert.True(await StateData.UpdateTreiFromReserve(due, BlockAt(65)));
                Assert.All(ReserveRows().FindAll(), row =>
                {
                    Assert.Equal(ReserveTransactionStatus.Confirmed, row.ReserveTransactionStatus);
                    Assert.Equal(35, row.LastModifiedHeight); // the row itself is not marked changed
                });
                Assert.All(ReserveStatusChange.GetChanges()!.FindAll(), x => Assert.Equal(65, x.Height));

                var live = LiveReserveRows();
                await AnchoredCycle(70);
                await AnchoredCycle(80);
                await AnchoredCycle(90);

                Assert.All(StateSnapshotService.GetSlots().Where(x => x.Height > 0), slot =>
                {
                    Assert.Equal(SnapshotSlotStatus.Valid, slot.Status);
                    var inSlot = _snap.GetCollection($"s{slot.SlotId}_rsrvtx");
                    Assert.Equal(30, inSlot.Count());
                    Assert.All(inSlot.FindAll(), doc => Assert.Equal("left in place", doc["Signature"].AsString)); // no row copied again
                    Assert.Equal(30, _snap.GetCollection($"s{slot.SlotId}_rsrvtxst").Count());
                    Assert.All(Enumerable.Range(0, 30), i => Assert.Equal("Confirmed", SlotReserveStatus(slot.SlotId, "due-together-" + i)));
                });
                // Every slot has passed block 65: the records went.
                Assert.Equal(0, ReserveStatusChange.GetChanges()!.Count());

                // A slot rolled forward over the settlement restores the table exactly as it stood (the marks aside).
                var rolled = StateSnapshotService.GetSlots().Single(x => x.Height == 90);
                var restored = RestoredReserveRows(rolled.SlotId);
                Assert.Equal(live, restored.Select(x => x.Replace("\"left in place\"", "\"sig\"")).ToList());
            });
        }

        [Fact]
        public async Task ASettlementAfterABlock_IsRecordedAtThatBlock_AndKeptOrDroppedWithIt()
        {
            await WithBlockStore(async () =>
            {
                WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("settles-after-64")));
                WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("called-back-at-66")));
                Assert.True(await StateData.UpdateTreiFromReserve(ReserveRows().Find(x => x.Hash == "settles-after-64").ToList(), BlockAt(64)));
                var calledBack = ReserveRows().FindOne(x => x.Hash == "called-back-at-66");
                calledBack.ReserveTransactionStatus = ReserveTransactionStatus.CalledBack;
                WriteAt(66, () => Assert.True(ReserveRows().UpdateSafe(calledBack)));
                Assert.Equal(new[] { 64L, 66L }, ReserveStatusChange.GetChanges()!.FindAll().Select(x => x.Height).OrderBy(x => x).ToArray());

                // A start with 64 stored keeps the settlement made after it; the change from block 66 never stood.
                StateSnapshotService.DropDeletionRecordsAbove(64);
                Assert.Equal(new[] { 64L }, ReserveStatusChange.GetChanges()!.FindAll().Select(x => x.Height).ToArray());

                // A rollback to 63 drops it too.
                StateSnapshotService.InvalidateAbove(63);
                Assert.Equal(0, ReserveStatusChange.GetChanges()!.Count());
            });
        }

        /// <summary>Holds the background copy once it has copied its slot, until released.</summary>
        private sealed class HeldCopy : IDisposable
        {
            public readonly System.Threading.ManualResetEventSlim Copied = new(false);
            public readonly System.Threading.ManualResetEventSlim Release = new(false);

            public HeldCopy()
            {
                StateSnapshotService.BackgroundCopyDoneForTests = _ => { Copied.Set(); Release.Wait(TimeSpan.FromSeconds(30)); };
            }

            public void WaitCopied() => Assert.True(Copied.Wait(TimeSpan.FromSeconds(30)));

            public void Dispose()
            {
                StateSnapshotService.BackgroundCopyDoneForTests = null;
                Release.Set();
                try { StateSnapshotService.RebuildCopy?.Wait(TimeSpan.FromSeconds(30)); } catch { }
            }
        }

        [Fact]
        public async Task ASlotToBeRetakenWhole_IsCopiedOffTheBlockPath_AndFinishedByALaterCycle()
        {
            await WithBlockStore(async () =>
            {
                SeedAccount("alice", 100m, stamp: 35);
                StateWriteContext.SetHeight(35);
                SmartContractStateTrei.SaveSmartContract(NewContract("sc:burned-at-45"));
                StateWriteContext.Clear();
                for (var i = 0; i < 1_200; i++) // more than one page of the background copy
                    WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("row-" + i)));

                Task<bool> copy;
                using (var held = new HeldCopy())
                {
                    // The block path's cycle returns while the copy is held: it does not wait for it.
                    await BlockPathCycle(40);
                    copy = StateSnapshotService.RebuildCopy!;
                    Assert.NotNull(copy);
                    Assert.False(StateSnapshotService.HasValidSlot());
                    Assert.Equal(SnapshotSlotStatus.Updating, StateSnapshotService.GetSlots().Single(x => x.SlotId == 1).Status);
                    held.WaitCopied();
                    Assert.False(copy.IsCompleted);
                    Assert.Equal(1_200, _snap.GetCollection("s1_rsrvtx").Count());

                    // Blocks go on after the copy has read the state: each change must reach the slot when it is finished.
                    SeedAccount("alice", 7m, stamp: 45);
                    SeedAccount("bob", 5m, stamp: 45);
                    StateWriteContext.SetHeight(45);
                    SmartContractStateTrei.DeleteSmartContract(NewContract("sc:burned-at-45"));
                    StateWriteContext.Clear();
                    WriteAt(45, () => ReserveRows().InsertSafe(ReserveRow("sent-at-45")));
                    Assert.True(await StateData.UpdateTreiFromReserve(ReserveRows().Find(x => x.Hash == "row-7").ToList(), BlockAt(45)));
                    Assert.Equal(100m, SlotBalance(1, "alice"));
                    Assert.Equal("Pending", SlotReserveStatus(1, "row-7"));
                }
                Assert.True(await copy);
                AssertContractLookup(1);
                Assert.False(StateSnapshotService.HasValidSlot()); // copied, not yet brought to a block

                var live = LiveReserveRows();
                await BlockPathCycle(50);

                var slot = StateSnapshotService.GetSlots().Single(x => x.SlotId == 1);
                Assert.Equal(SnapshotSlotStatus.Valid, slot.Status);
                Assert.Equal(50, slot.Height);
                Assert.Equal("canon-50", slot.BlockHash);
                Assert.Null(StateSnapshotService.RebuildCopy);
                Assert.Equal(7m, SlotBalance(1, "alice"));
                Assert.Equal(5m, SlotBalance(1, "bob"));
                Assert.Equal(0, SlotCount(1, "scstate", "sc:burned-at-45"));
                Assert.Equal("Confirmed", SlotReserveStatus(1, "row-7"));
                Assert.Equal("Pending", SlotReserveStatus(1, "sent-at-45"));
                Assert.Equal(live, RestoredReserveRows(1));
            });
        }

        /// <summary>A slot rolled forward at each cycle's height leaves nothing in memory for the heights it was brought from.</summary>
        [Fact]
        public async Task SlotsRolledForwardAtManyHeights_LeaveNothingBehind()
        {
            await WithBlockStore(async () =>
            {
                foreach (var h in new long[] { 20, 30, 40 }) await AnchoredCycle(h);
                await DbQueryTests.KeepsNothing(40, async i =>
                {
                    var height = 50 + 10 * i;
                    _live.GetCollection<FinalityVoteRow>(Finality.VotesCollection).DeleteAll();
                    _live.GetCollection<FinalityVoteRow>(Finality.VotesCollection).Insert(new FinalityVoteRow { Id = "vote-" + i, TargetEpoch = i, LastModifiedHeight = height - 5 });
                    SeedAccount("alice", i, stamp: height - 5);
                    await AnchoredCycle(height);
                    var rolled = StateSnapshotService.GetSlots().Single(x => x.Height == height);
                    Assert.Equal((decimal)i, SlotBalance(rolled.SlotId, "alice"));
                    Assert.Equal(i, _snap.GetCollection($"s{rolled.SlotId}_fnvotes").FindAll().Single()["TargetEpoch"].AsInt64);
                });
            });
        }

        /// <summary>
        /// The background copy pages through a collection by the last id read, and empties the slot's old rows by their ids: the
        /// slot holds every row, and nothing is left in memory for each page.
        /// </summary>
        [Fact]
        public async Task ASlotCopiedInManyPages_HoldsEveryRow_AndLeavesNothingBehindForAPage()
        {
            await WithBlockStore(async () =>
            {
                async Task Retake(long height, int rows)
                {
                    ReserveRows().DeleteAll();                               // other rows each time, so other ids at the pages' ends
                    ReserveRows().InsertBulk(Enumerable.Range(0, rows).Select(i => { var row = ReserveRow($"at-{height}-{i}"); row.Data = "d"; return row; }));
                    StateSnapshotService.InvalidateAbove(0);
                    await BlockPathCycle(height);
                    Assert.True(await StateSnapshotService.RebuildCopy!);
                    Assert.Equal(LiveReserveRows(), _snap.GetCollection("s1_rsrvtx").FindAll().OrderBy(d => d["Hash"].AsString).Select(d => d.ToString()).ToList());
                    await BlockPathCycle(height + 10);
                    Assert.Equal(SnapshotSlotStatus.Valid, StateSnapshotService.GetSlots().Single(x => x.SlotId == 1).Status);
                }
                await Retake(40, 1_200);
                await Retake(60, 1_200);
                var before = DbQueryTests.Kept();
                await Retake(80, 4_800);                                    // ten pages in, three out
                await Retake(100, 4_800);                                   // ten in, ten out
                Assert.InRange(DbQueryTests.Kept() - before, 0, 10);
            });
        }

        [Fact]
        public async Task ABackgroundCopyOverlappingARollback_IsDropped_AndTheSlotRetakenFromTheNextBlock()
        {
            await WithBlockStore(async () =>
            {
                SeedAccount("alice", 100m, stamp: 35);
                Task<bool> copy;
                using (var held = new HeldCopy())
                {
                    await BlockPathCycle(40);
                    copy = StateSnapshotService.RebuildCopy!;
                    held.WaitCopied();
                    StateSnapshotService.InvalidateAbove(38); // a rollback while it copies
                }
                Assert.True(await copy);

                await BlockPathCycle(50);
                Assert.False(StateSnapshotService.HasValidSlot()); // not finished from the dropped copy
                var again = StateSnapshotService.RebuildCopy;
                Assert.NotNull(again); // retaken from block 50
                Assert.NotSame(copy, again);
                Assert.True(await again!);
                await BlockPathCycle(60);
                var slot = StateSnapshotService.GetSlots().Single(x => x.Status == SnapshotSlotStatus.Valid);
                Assert.Equal(60, slot.Height);
                Assert.Equal(100m, SlotBalance(slot.SlotId, "alice"));
            });
        }

        [Fact]
        public async Task AWholeSlotCopyAndTheBlocksRollingAnotherSlotForwardBothFinishAndRestore()
        {
            await WithBlockStore(async () =>
            {
                // More than one page of the background copy. The rolled slot
                // needs space for the rows added since its last block.
                void AddRows(int first, int count, int height) => WriteAt(height, () =>
                {
                    for (var n = first; n < first + count; n++)
                        ReserveRows().InsertSafe(ReserveRow($"copy-{n:D4}"));
                });

                AddRows(0, 510, 35);
                await AnchoredCycle(40);
                await AnchoredCycle(50);
                await AnchoredCycle(60);
                var copy = StateSnapshotService.GetSlots().Single(x => x.Height == 40);
                var roll = StateSnapshotService.GetSlots().Single(x => x.Height == 50);
                copy.Status = SnapshotSlotStatus.Invalid;
                SnapshotManifest.GetManifest()!.Upsert(copy);
                AddRows(510, 100, 65);
                await Task.Run(() => BlockPathCycle(70)).WaitAsync(TimeSpan.FromSeconds(20));
                var background = StateSnapshotService.RebuildCopy;
                Assert.NotNull(background);
                Assert.True(await background!.WaitAsync(TimeSpan.FromSeconds(20)));
                var at70 = StateSnapshotService.GetSlots().Single(x => x.SlotId == roll.SlotId);
                Assert.Equal(SnapshotSlotStatus.Valid, at70.Status);
                Assert.Equal(70, at70.Height);
                Assert.Equal(610, _snap.GetCollection($"s{roll.SlotId}_rsrvtx").Count());

                AddRows(610, 10, 75);
                await BlockPathCycle(80);
                var at80 = StateSnapshotService.GetSlots().Single(x => x.SlotId == copy.SlotId);
                Assert.Equal(SnapshotSlotStatus.Valid, at80.Status);
                Assert.Equal(80, at80.Height);
                var expected = LiveReserveRows();
                Assert.Equal(620, expected.Count);
                await BlockPathCycle(90);
                Assert.Contains(StateSnapshotService.GetSlots(), x => x.Height == 90 && x.Status == SnapshotSlotStatus.Valid);
                Assert.Equal(expected, RestoredReserveRows(copy.SlotId));
            });
        }

        [Fact]
        public async Task WhileASlotIsRetaken_TheOthersRollForward_AndKeepTheRecordsItNeeds()
        {
            await WithBlockStore(async () =>
            {
                WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("settles-at-75")));
                await AnchoredCycle(40);
                await AnchoredCycle(50);
                await AnchoredCycle(60);
                _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(60));
                await StateSnapshotService.UpdateAnchorCycleAsync(60, "canon-60", SnapshotManifest.AnchorSlot100);
                var manifest = SnapshotManifest.GetManifest()!;
                var broken = StateSnapshotService.GetSlots().Single(x => x.Height == 40);
                var at50 = StateSnapshotService.GetSlots().Single(x => x.Height == 50).SlotId;
                broken.Status = SnapshotSlotStatus.Invalid;
                manifest.Upsert(broken);

                Task<bool> copy;
                using (var held = new HeldCopy())
                {
                    await BlockPathCycle(70); // retakes the broken slot from 70 and rolls the oldest usable one (50) forward
                    copy = StateSnapshotService.RebuildCopy!;
                    Assert.Equal(70, StateSnapshotService.GetSlots().Single(x => x.SlotId == at50).Height);
                    held.WaitCopied(); // the copy has read the row as pending

                    var row = ReserveRows().FindOne(x => x.Hash == "settles-at-75");
                    row.ReserveTransactionStatus = ReserveTransactionStatus.Confirmed;
                    WriteAt(75, () => Assert.True(ReserveRows().UpdateSafe(row)));

                    await BlockPathCycle(80); // 60 → 80
                    _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(90));
                    await StateSnapshotService.UpdateAnchorCycleAsync(90, "canon-90", SnapshotManifest.AnchorSlot100, rebuildInBackground: true); // 60 → 90
                    await RollDone();
                    await BlockPathCycle(100); // 70 → 100: every usable slot is past 75 now
                    var usable = StateSnapshotService.GetSlots().Where(x => x.Status == SnapshotSlotStatus.Valid).ToList();
                    Assert.Equal(3, usable.Count);
                    Assert.All(usable, x => Assert.True(x.Height > 75));
                    Assert.Equal(1, ReserveStatusChange.GetChanges()!.Count(x => x.Height == 75)); // the slot being retaken still needs it
                    Assert.False(copy.IsCompleted);
                }
                Assert.True(await copy);

                await BlockPathCycle(110);
                var finished = StateSnapshotService.GetSlots().Single(x => x.SlotId == broken.SlotId);
                Assert.Equal(SnapshotSlotStatus.Valid, finished.Status);
                Assert.Equal(110, finished.Height);
                Assert.Equal("Confirmed", SlotReserveStatus(finished.SlotId, "settles-at-75"));
            });
        }

        [Fact]
        public async Task AnAnchorSlotFoundBusy_IsRetakenByALaterCycle_InTheBackground()
        {
            await WithBlockStore(async () =>
            {
                SeedAccount("alice", 100m, stamp: 35);
                await AnchoredCycle(40);
                await AnchoredCycle(50);
                await AnchoredCycle(60);
                var manifest = SnapshotManifest.GetManifest()!;
                var broken = StateSnapshotService.GetSlots().Single(x => x.Height == 40);
                broken.Status = SnapshotSlotStatus.Invalid;
                manifest.Upsert(broken);

                Task<bool> copy;
                using (var held = new HeldCopy())
                {
                    await BlockPathCycle(70); // the broken fine slot is being retaken
                    copy = StateSnapshotService.RebuildCopy!;
                    _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(80));
                    await StateSnapshotService.UpdateAnchorCycleAsync(80, "canon-80", SnapshotManifest.AnchorSlot100, rebuildInBackground: true);
                    await RollDone();
                    Assert.Same(copy, StateSnapshotService.RebuildCopy); // the anchor waits
                    Assert.Equal(SnapshotSlotStatus.Empty, StateSnapshotService.GetSlots().Single(x => x.SlotId == SnapshotManifest.AnchorSlot100).Status);
                }
                Assert.True(await copy);
                await BlockPathCycle(90); // finishes the fine slot
                Assert.Equal(90, StateSnapshotService.GetSlots().Single(x => x.SlotId == broken.SlotId).Height);

                SeedAccount("alice", 3m, stamp: 95);
                await BlockPathCycle(100); // nothing else to retake: the anchor slot is, from 100
                var anchorCopy = StateSnapshotService.RebuildCopy;
                Assert.NotNull(anchorCopy);
                Assert.True(await anchorCopy!);
                SeedAccount("alice", 4m, stamp: 105);
                await BlockPathCycle(110);
                var anchor = StateSnapshotService.GetSlots().Single(x => x.SlotId == SnapshotManifest.AnchorSlot100);
                Assert.Equal(SnapshotSlotStatus.Valid, anchor.Status);
                Assert.Equal(110, anchor.Height);
                Assert.Equal(4m, SlotBalance(anchor.SlotId, "alice"));
            });
        }

        /// <summary>A fine slot retaken in the background, its copy done, so the next cycle finishes it.</summary>
        private async Task FineSlotCopiedAndWaiting(long height)
        {
            var manifest = SnapshotManifest.GetManifest()!;
            var broken = StateSnapshotService.GetSlots().Where(x => x.SlotId <= SnapshotManifest.SlotCount).OrderBy(x => x.Height).First();
            broken.Status = SnapshotSlotStatus.Invalid;
            manifest.Upsert(broken);
            await BlockPathCycle(height);
            Assert.True(await StateSnapshotService.RebuildCopy!);
        }

        private List<string> LiveRows(string coll) =>
            _live.GetCollection(coll).FindAll().Select(d => d.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToList();

        [Fact]
        public async Task AnAnchorCycleSpentFinishingAnotherSlot_IsTakenByTheNextCycle_AndRestoresExactly()
        {
            await WithBlockStore(async () =>
            {
                SeedAccount("alice", 100m, stamp: 35);
                WriteAt(35, () => ReserveRows().InsertSafe(ReserveRow("settles-at-985")));
                await AnchoredCycle(40);
                await AnchoredCycle(50);
                await AnchoredCycle(60);
                _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(60));
                await StateSnapshotService.UpdateAnchorCycleAsync(60, "canon-60", SnapshotManifest.AnchorSlot1000);
                Assert.Equal(60, StateSnapshotService.GetSlots().Single(x => x.SlotId == SnapshotManifest.AnchorSlot1000).Height);

                await FineSlotCopiedAndWaiting(990);
                SeedAccount("alice", 9m, stamp: 995);
                var row = ReserveRows().FindOne(x => x.Hash == "settles-at-985");
                Assert.True(await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { row }, BlockAt(995)));

                // Block 1000's anchor cycle goes to finishing the fine slot.
                _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(1000));
                await StateSnapshotService.UpdateAnchorCycleAsync(1000, "canon-1000", SnapshotManifest.AnchorSlot1000, rebuildInBackground: true);
                await RollDone();
                Assert.Equal(1000, StateSnapshotService.GetSlots().Where(x => x.SlotId <= SnapshotManifest.SlotCount).Max(x => x.Height));
                Assert.Equal(60, StateSnapshotService.GetSlots().Single(x => x.SlotId == SnapshotManifest.AnchorSlot1000).Height);

                // The next cycle takes the anchor.
                await BlockPathCycle(1010);
                var anchorSlot = StateSnapshotService.GetSlots().Single(x => x.SlotId == SnapshotManifest.AnchorSlot1000);
                Assert.Equal(SnapshotSlotStatus.Valid, anchorSlot.Status);
                Assert.Equal(1010, anchorSlot.Height);
                Assert.Equal("canon-1010", anchorSlot.BlockHash);
                Assert.Equal(9m, SlotBalance(anchorSlot.SlotId, "alice"));
                Assert.Equal("Confirmed", SlotReserveStatus(anchorSlot.SlotId, "settles-at-985"));

                // Then the fine rotation goes on as before.
                var fineBefore = StateSnapshotService.GetSlots().Where(x => x.SlotId <= SnapshotManifest.SlotCount).Max(x => x.Height);
                await BlockPathCycle(1020);
                Assert.Equal(1020, StateSnapshotService.GetSlots().Where(x => x.SlotId <= SnapshotManifest.SlotCount).Max(x => x.Height));
                Assert.Equal(1000, fineBefore);

                // Restored, the anchor brings back the state exactly as it stood.
                var accounts = LiveRows(DbContext.RSRV_ASTATE_TREI);
                var reserve = LiveReserveRows();
                Assert.Equal(reserve, RestoredReserveRows(anchorSlot.SlotId));
                Assert.Equal(accounts, LiveRows(DbContext.RSRV_ASTATE_TREI));
            });
        }

        [Fact]
        public async Task AnAnchorNotYetTaken_WhoseCycleFinishedAnotherSlot_IsCopiedFromTheNextCycle()
        {
            await WithBlockStore(async () =>
            {
                SeedAccount("alice", 100m, stamp: 35);
                await AnchoredCycle(40);
                await AnchoredCycle(50);
                await AnchoredCycle(60);
                await FineSlotCopiedAndWaiting(90);

                _live.GetCollection<Block>(DbContext.RSRV_BLOCKS).Upsert(BlockAt(100));
                await StateSnapshotService.UpdateAnchorCycleAsync(100, "canon-100", SnapshotManifest.AnchorSlot100, rebuildInBackground: true);
                await RollDone();
                Assert.DoesNotContain(StateSnapshotService.GetSlots(), x => x.SlotId == SnapshotManifest.AnchorSlot100 && x.Status != SnapshotSlotStatus.Empty);

                await BlockPathCycle(110); // the anchor's copy starts
                Assert.Equal(SnapshotSlotStatus.Updating, StateSnapshotService.GetSlots().Single(x => x.SlotId == SnapshotManifest.AnchorSlot100).Status);
                Assert.True(await StateSnapshotService.RebuildCopy!);
                SeedAccount("alice", 2m, stamp: 115);
                await BlockPathCycle(120); // and is finished
                var anchorSlot = StateSnapshotService.GetSlots().Single(x => x.SlotId == SnapshotManifest.AnchorSlot100);
                Assert.Equal(SnapshotSlotStatus.Valid, anchorSlot.Status);
                Assert.Equal(120, anchorSlot.Height);
                Assert.Equal(2m, SlotBalance(anchorSlot.SlotId, "alice"));
            });
        }

        private decimal SlotBalance(int slotId, string key)
        {
            var col = _snap.GetCollection($"s{slotId}_astate");
            var doc = col.FindOne("$.Key = @0", key);
            Assert.NotNull(doc);
            return doc["Balance"].AsDecimal;
        }

        /// <summary>
        /// The bridge's locks, exits, redeemed burns and refunds are kept for good: a cycle copies only the rows written since
        /// its slot was taken; a failed exit's record, deleted and written again under its burn when the burn is exited
        /// again (as the exit's apply does, in one block), is in the slot as written again, not removed by its deletion
        /// record; and the slot restores the rows as they stood.
        /// </summary>
        [Fact]
        public async Task BridgeRows_AreCopiedByStamp_AndAFailedExitsRecordWrittenAgainByItsReExit_IsTheOneTheSlotHolds()
        {
            var priorBlocks = DbContext.DB;
            DbContext.DB = _live;
            try { await Body(); } finally { DbContext.DB = priorBlocks; }

            async Task Body()
            {
            const string failedBurn = "0x" + "aa00000000000000000000000000000000000000000000000000000000000000";
            static Bitcoin.Models.VBTCBridgeLockState.LockInsert InsertLock(string id) => Bitcoin.Models.VBTCBridgeLockState.InsertFromLockTx(
                new Transaction { Hash = "tx-" + id, FromAddress = "xOwner", Timestamp = 1 }, "vault:1", id, 0.001M, 100_000, "0x" + new string('1', 40));
            WriteAt(35, () =>
            {
                Assert.Equal(Bitcoin.Models.VBTCBridgeLockState.LockInsert.Inserted, InsertLock("untouched"));
                Assert.Equal(Bitcoin.Models.VBTCBridgeLockState.LockInsert.Inserted, InsertLock("drawn-later"));
                Assert.True(Bitcoin.Models.VBTCBridgeBtcExitState.TryInsert(new Bitcoin.Models.VBTCBridgeBtcExitState
                    { BaseBurnTxHash = failedBurn, LockId = "drawn-later", BtcTxHash = Bitcoin.Models.VBTCBridgeBtcExitState.FailedMarkerPrefix + "x" }));
                Assert.True(Bitcoin.Models.VBTCBridgeConsumedBurn.TryMarkConsumed("0x" + new string('b', 64), "POOL", "vfx-b", 35));
                Assert.True(Bitcoin.Models.VBTCBridgeRefundState.TryInsert(new Bitcoin.Models.VBTCBridgeRefundState { RefundId = "refund-1", BaseBurnTxHash = "refund-1" }));
            });

            await AnchoredCycle(40);
            await AnchoredCycle(50);
            await AnchoredCycle(60);

            // Tell a copied row from one left in place: mark the untouched lock in the slot that is about to roll.
            var oldest = StateSnapshotService.GetSlots().Single(x => x.Height == 40);
            var locksInSlot = _snap.GetCollection($"s{oldest.SlotId}_bridgelocks");
            var marked = locksInSlot.FindById("untouched");
            marked["EvmDestination"] = "left in place";
            locksInSlot.Update(marked);
            _slotWrittenByTheTest = true;

            // Block 65 draws on one lock, adds one, redeems a burn and exits the failed burn again: the exit's apply deletes the
            // failed record and writes the new exit's record under the same burn.
            WriteAt(65, () =>
            {
                Assert.True(Bitcoin.Models.VBTCBridgeLockState.ApplyPartialUnlock("drawn-later", 0.0004M, 40_000));
                Assert.Equal(Bitcoin.Models.VBTCBridgeLockState.LockInsert.Inserted, InsertLock("new-at-65"));
                Assert.True(Bitcoin.Models.VBTCBridgeConsumedBurn.TryMarkConsumed("0x" + new string('c', 64), "POOL", "vfx-c", 65));
                Assert.True(Bitcoin.Models.VBTCBridgeBtcExitState.DeleteFailedRecord(failedBurn));
                Assert.True(Bitcoin.Models.VBTCBridgeBtcExitState.TryInsert(new Bitcoin.Models.VBTCBridgeBtcExitState
                    { BaseBurnTxHash = failedBurn, LockId = "drawn-later", ExitTxHash = "re-exit-at-65" }));
            });

            await AnchoredCycle(70);

            var rolled = StateSnapshotService.GetSlots().Single(x => x.Height == 70);
            var stale = StateSnapshotService.GetSlots().Single(x => x.Height == 50);
            Assert.Equal(oldest.SlotId, rolled.SlotId);
            Assert.Equal("left in place", locksInSlot.FindById("untouched")["EvmDestination"].AsString); // not copied again
            Assert.Equal(40_000, locksInSlot.FindById("drawn-later")["UnlockedAmountSats"].AsInt64);
            Assert.NotNull(locksInSlot.FindById("new-at-65"));
            var exitInSlot = Assert.Single(_snap.GetCollection($"s{rolled.SlotId}_bridgeexits").FindAll());
            var plan = _snap.GetCollection($"s{rolled.SlotId}_bridgeexits").Query().Where(DbQuery.EQ("$._id", failedBurn)).GetPlan();
            Assert.Equal("_id", plan["index"]["name"].AsString);
            Assert.Equal("re-exit-at-65", exitInSlot["ExitTxHash"].AsString);              // the record written again, not the failed one
            Assert.Equal(2, _snap.GetCollection($"s{rolled.SlotId}_bridgeburns").Count());
            Assert.Equal(1, _snap.GetCollection($"s{rolled.SlotId}_bridgerefunds").Count());
            // The slot that did not roll still holds block 50's rows.
            Assert.StartsWith(Bitcoin.Models.VBTCBridgeBtcExitState.FailedMarkerPrefix,
                Assert.Single(_snap.GetCollection($"s{stale.SlotId}_bridgeexits").FindAll())["BtcTxHash"].AsString); // still the failed one
            Assert.Equal(0, _snap.GetCollection($"s{stale.SlotId}_bridgelocks").FindById("drawn-later")["UnlockedAmountSats"].AsInt64);

            // Restored, the bridge holds the rows block 70 left (the mark aside).
            var liveLocks = _live.GetCollection(Bitcoin.Models.VBTCBridgeLockState.CollectionName);
            foreach (var name in new[] { Bitcoin.Models.VBTCBridgeLockState.CollectionName, Bitcoin.Models.VBTCBridgeBtcExitState.CollectionName,
                         Bitcoin.Models.VBTCBridgeConsumedBurn.CollectionName, Bitcoin.Models.VBTCBridgeRefundState.CollectionName })
                _live.GetCollection(name).DeleteAll();
            Assert.True(StateSnapshotService.RestoreSlotToLive(rolled.SlotId));
            Assert.Equal(3, liveLocks.Count());
            Assert.Equal(40_000, Bitcoin.Models.VBTCBridgeLockState.GetByLockId("drawn-later")!.UnlockedAmountSats);
            var restoredExit = Bitcoin.Models.VBTCBridgeBtcExitState.GetByBurnHash(failedBurn);
            Assert.NotNull(restoredExit);
            Assert.False(restoredExit!.IsFailedRecord);
            Assert.Equal("re-exit-at-65", restoredExit.ExitTxHash);
            Assert.True(Bitcoin.Models.VBTCBridgeConsumedBurn.IsConsumed("0x" + new string('c', 64)));
            Assert.NotNull(Bitcoin.Models.VBTCBridgeRefundState.Get("refund-1"));
            }
        }

        private int SlotCount(int slotId, string tag, string scUid)
        {
            var col = _snap.GetCollection($"s{slotId}_{tag}");
            return col.Count("$.SmartContractUID = @0", scUid);
        }
    }
}
