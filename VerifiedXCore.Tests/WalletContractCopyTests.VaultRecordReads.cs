using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the passes and look-ups over the wallet's vault records hold of the store at once: some of its pages, however many records there are
    /// and however many withdrawals each keeps.
    /// </summary>
    public partial class WalletContractCopyTests
    {
        /// <summary>As many past withdrawals as a record keeps, with texts of the usual length.</summary>
        private static List<VBTCWithdrawalHistory> FullHistory(string uid) => Enumerable.Range(0, VBTCContractV2.MaxWithdrawalHistory).Select(n => new VBTCWithdrawalHistory
        {
            RequestHash = $"{n:x8}" + new string('a', 56), CompletionHash = $"{n:x8}" + new string('b', 56), BTCTransactionHash = $"{n:x8}" + new string('c', 56),
            BTCDestination = "tb1p" + new string('d', 58), Amount = 0.0001M * n, RequestTime = 1_700_000_000 + n, CompletionTime = 1_700_000_600 + n, FeeRate = 5,
        }).ToList();

        private static string RecordKey(int n) => $"{n:x8}" + new string('5', 56);

        /// <summary>Vaults of this wallet as the chain has them, each with its record and a full history of withdrawals.</summary>
        private void VaultsWithFullHistories(List<string> uids, int count)
        {
            while (uids.Count < count)
            {
                var uid = NewUid();
                var body = VbtcTestContracts.VaultContractData(uid, _owner, "tb1qfixture", snapshot: Holders);
                State(uid, body);
                var scMain = SmartContractMain.GenerateSmartContractInMemory(body);
                SmartContractMain.SmartContractData.SaveSmartContract(scMain, null);
                var record = SavedByAnEarlierBuild(uid, scMain, _owner);
                (record.WithdrawalHistory, record.DKGProof, record.FrostGroupPublicKey) = (FullHistory(uid), null!, RecordKey(uids.Count));
                VBTCContractV2.GetDb().Update(record);
                uids.Add(uid);
            }
        }

        /// <summary>
        /// Damages the key of one row in a collection's id index on the disk, not the row, and opens the store again: the store's look-ups lose
        /// their way at it, and find some of the rows after it no more. Which rows' keys do that is up to the levels the store drew for them, so
        /// it is the first from <paramref name="id"/> on that does.
        /// </summary>
        private static void DamageKeyOnDisk(string store, string file, string collection, long id)
        {
            var held = typeof(DbContext).GetProperty(store)!;
            var db = (LiteDatabase)held.GetValue(null)!;
            db.Dispose(); // written through to the file
            var path = GetPathUtility.GetDatabasePath() + file;
            var bytes = System.IO.File.ReadAllBytes(path);
            bool Damaged(int at, long id)
            {
                bytes[at + 6] ^= 0x40;
                try
                {
                    using var look = new LiteDatabase(new System.IO.MemoryStream((byte[])bytes.Clone()));
                    var ids = look.GetCollection(collection).Query().Select("{ _id }").ToList().Select(r => r["_id"].AsInt64).ToList();
                    if (ids.Contains(id + (0x40L << 40)) && look.GetCollection(collection).FindById(id + (0x40L << 40)) == null) return true;
                }
                catch { }
                bytes[at + 6] ^= 0x40; // not that collection's key
                return false;
            }
            bool AnyDamaged(long id)
            {
                var key = new[] { (byte)BsonType.Int64 }.Concat(BitConverter.GetBytes(id)).ToArray();
                return Enumerable.Range(0, bytes.Length - key.Length).Any(at => bytes.AsSpan(at, key.Length).SequenceEqual(key) && Damaged(at, id));
            }
            Assert.Contains(Enumerable.Range(0, 20), n => AnyDamaged(id + n));
            System.IO.File.WriteAllBytes(path, bytes);
            held.SetValue(null, new LiteDatabase(new StoreRoom(new LiteDB.Engine.LiteEngine(new LiteDB.Engine.EngineSettings { Filename = path })), db.Mapper));
        }

        /// <summary>A key in the id index of the vault records is damaged, the wallet's or a snapshot's: a rebuild and the next snapshots end, and leave no record behind.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ADamagedKeyOfAVaultRecord_StopsNeitherARebuildNorASnapshot(bool snapshot)
        {
            var records = VBTCContractV2.GetDb();
            for (var i = 0; i < 60; i++) records.Insert(new VBTCContractV2 { SmartContractUID = NewUid(), OwnerAddress = _owner });
            async Task Ends(Func<Task> run)
            {
                var work = Task.Run(run);
                Assert.Same(work, await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(30))));
                await work;
            }
            if (!snapshot)
            {
                DamageKeyOnDisk(nameof(DbContext.DB_vBTC), DbContext.RSRV_DB_VBTC, DbContext.RSRV_VBTC_V2_CONTRACTS, 11);
                await Ends(async () => Assert.True(await BlockRollbackUtility.ResetTreis()));
                Assert.Equal(0, VBTCContractV2.GetDb().Count());
                return;
            }
            for (var i = 0; i < 4; i++) await StateSnapshotService.UpdateCycleAsync(100 + 10 * i, "tip" + i);
            var slot = StateSnapshotService.GetSlots().Where(s => s.Status == SnapshotSlotStatus.Valid).OrderBy(s => s.Height).First().SlotId;
            DamageKeyOnDisk(nameof(DbContext.DB_Snapshot), DbContext.RSRV_DB_SNAPSHOT, $"s{slot}_vbtcv2c", 11);
            await Ends(async () => { for (var i = 0; i < 8; i++) await StateSnapshotService.UpdateCycleAsync(200 + 10 * i, "later" + i); });
            Assert.All(StateSnapshotService.GetSlots(), s => Assert.True(s.Status == SnapshotSlotStatus.Valid && s.Height >= 200, $"slot {s.SlotId}: {s.Status} at {s.Height}"));
            Assert.Equal(60, DbContext.DB_Snapshot.GetCollection($"s{slot}_vbtcv2c").Count());
        }

        /// <summary>
        /// Turns the pointer from one row to the next in a collection's id index back to an earlier row, on the disk, and opens the store again:
        /// reading on through the ids goes round for good. An index node is its slot, its levels, the addresses of its row and of the row's
        /// next node, a pointer back and one on for each level, and its key.
        /// </summary>
        private static void TurnBackOnDisk(string store, string file, string collection, long from, long to)
        {
            var held = typeof(DbContext).GetProperty(store)!;
            var db = (LiteDatabase)held.GetValue(null)!;
            db.Checkpoint();
            var pages = db.GetCollection("$dump").FindAll().Where(p => p["collection"].IsString && p["collection"].AsString == collection && p["pageType"].AsString == "Index")
                .Select(p => p["pageID"].AsInt32).ToList();
            db.Dispose();
            var path = GetPathUtility.GetDatabasePath() + file;
            var bytes = System.IO.File.ReadAllBytes(path);
            int Pointers(long id) // where the node's pointers of the lowest level begin
            {
                var key = new[] { (byte)BsonType.Int64 }.Concat(BitConverter.GetBytes(id)).ToArray();
                // A page ends with where each of its entries begins (byte 30: the last of them). What it held before may still be between them.
                return pages.SelectMany(p => Enumerable.Range(0, bytes[p * 8192 + 30] + 1).Select(i => (Page: p * 8192, At: (int)BitConverter.ToUInt16(bytes, (p + 1) * 8192 - 4 * i - 2))))
                    .Where(e => e.At > 0).Select(e => e.Page + e.At)
                    .Single(start => bytes[start] == 0 && bytes.AsSpan(start + 12 + 10 * bytes[start + 1], key.Length).SequenceEqual(key)) + 12;
            }
            byte[] Pointer(long id, bool on) => bytes.AsSpan(Pointers(id) + (on ? 5 : 0), 5).ToArray();
            Assert.Equal(Pointer(to - 1, on: true), Pointer(to + 1, on: false));                             // the nodes are these rows'
            Assert.Equal(Pointer(from - 1, on: true), Pointer(from + 1, on: false));
            Pointer(to + 1, on: false).CopyTo(bytes, Pointers(from) + 5);
            System.IO.File.WriteAllBytes(path, bytes);
            held.SetValue(null, new LiteDatabase(new StoreRoom(new LiteDB.Engine.LiteEngine(new LiteDB.Engine.EngineSettings { Filename = path })), db.Mapper));
        }

        /// <summary>
        /// A pointer in the id index of the vault records leads back to an earlier one, the wallet's or a snapshot's. A rebuild ends and says it
        /// could not wipe them; the next snapshots end too, and the other slots go on.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task APointerBackAmongTheVaultRecords_EndsARebuild_AndHoldsUpNoOtherSnapshot(bool snapshot)
        {
            for (var i = 0; i < 60; i++) VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = NewUid(), OwnerAddress = _owner });
            async Task Ends(Func<Task> run)
            {
                var work = Task.Run(run);
                Assert.Same(work, await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(30))));
                await work;
            }
            if (!snapshot)
            {
                TurnBackOnDisk(nameof(DbContext.DB_vBTC), DbContext.RSRV_DB_VBTC, DbContext.RSRV_VBTC_V2_CONTRACTS, 40, 20);
                await Ends(async () => Assert.False(await BlockRollbackUtility.ResetTreis()));
                return;
            }
            for (var i = 0; i < 4; i++) await StateSnapshotService.UpdateCycleAsync(100 + 10 * i, "tip" + i);
            var slot = StateSnapshotService.GetSlots().Where(s => s.Status == SnapshotSlotStatus.Valid).OrderBy(s => s.Height).First().SlotId;
            TurnBackOnDisk(nameof(DbContext.DB_Snapshot), DbContext.RSRV_DB_SNAPSHOT, $"s{slot}_vbtcv2c", 40, 20);
            await Ends(async () => { for (var i = 0; i < 8; i++) await StateSnapshotService.UpdateCycleAsync(200 + 10 * i, "later" + i); });
            Assert.All(StateSnapshotService.GetSlots().Where(s => s.SlotId != slot), s => Assert.Equal(SnapshotSlotStatus.Valid, s.Status));
        }

        /// <summary>One of the wallet's vault records is damaged on the disk. A rebuild of the state empties them all the same, that one too, and is not stopped by it.</summary>
        [Fact]
        public async Task ADamagedVaultRecord_DoesNotStopARebuildOfTheState()
        {
            var records = VBTCContractV2.GetDb();
            for (var i = 0; i < 20; i++) records.Insert(new VBTCContractV2 { SmartContractUID = NewUid(), OwnerAddress = _owner });
            StoreBufferPoolTests.DamageOnDisk(DbContext.RSRV_DB_VBTC, DbContext.RSRV_VBTC_V2_CONTRACTS, 11L);

            Assert.True(await BlockRollbackUtility.ResetTreis());

            Assert.Equal(0, VBTCContractV2.GetDb().Count());
            Assert.False(StateTreiStatusService.NeedsRepair());
        }

        /// <summary>The same in a snapshot's copy of them: the next time that slot's turn comes it is filled again, and it can be restored.</summary>
        [Fact]
        public async Task ADamagedVaultRecordInASnapshot_IsReplacedWithTheNextOne()
        {
            var uid = NewUid();
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = _owner });
            for (var i = 0; i < 4; i++) await StateSnapshotService.UpdateCycleAsync(100 + 10 * i, "tip" + i);
            var slot = StateSnapshotService.GetSlots().Where(s => s.Status == SnapshotSlotStatus.Valid).OrderBy(s => s.Height).First().SlotId;
            StoreBufferPoolTests.DamageOnDisk(DbContext.RSRV_DB_SNAPSHOT, $"s{slot}_vbtcv2c", DbContext.DB_Snapshot.GetCollection($"s{slot}_vbtcv2c").FindAll().Single()["_id"]);

            for (var i = 0; i < 8; i++) await StateSnapshotService.UpdateCycleAsync(200 + 10 * i, "later" + i);

            Assert.All(StateSnapshotService.GetSlots(), s => Assert.True(s.Status == SnapshotSlotStatus.Valid && s.Height >= 200, $"slot {s.SlotId}: {s.Status} at {s.Height}"));
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot));
            Assert.Equal(uid, VBTCContractV2.GetDb().FindAll().Single().SmartContractUID);
        }

        /// <summary>The memory pages a store has had to make since it was opened: as many as it held at once, in steps of up to 1,000.</summary>
        private static int PagesMade(LiteDatabase store) => store.GetCollection("$database").FindAll().Single()["cache"]["extendPages"].AsInt32;

        [Theory]
        [InlineData("a record that is there")]
        [InlineData("no record")]
        [InlineData("a change of a record")]
        [InlineData("the backfill")]
        [InlineData("the catch-up")]
        [InlineData("the clean-up of key shares")]
        [InlineData("a restore")]
        public async Task ReadsOfTheVaultRecords_HoldNoMoreOfTheStore_WhenThereAreFourTimesAsMany(string pass)
        {
            var (synced, most) = (Globals.IsChainSynced, WalletContractWork.MostWaiting);
            try
            {
                LocalOwner();
                Globals.IsChainSynced = true;
                Globals.LastBlock = new Block { Height = 100, Timestamp = TimeUtil.GetTime() };
                var uids = new List<string>();
                async Task<int> Held(int records)
                {
                    VaultsWithFullHistories(uids, records);
                    if (pass == "a restore") await StateSnapshotService.UpdateCycleAsync(100 + records, "tip" + records);
                    OpenStoresAgain();
                    for (var run = 0; run < 2; run++) await Run(records);
                    Assert.Equal(records, VBTCContractV2.GetDb().Count());
                    return PagesMade(DbContext.DB_vBTC) + (pass == "a restore" ? PagesMade(DbContext.DB_Snapshot) : 0);
                }
                async Task Run(int records)
                {
                    switch (pass)
                    {
                        case "a record that is there":
                            Assert.Equal(VBTCContractV2.MaxWithdrawalHistory, VBTCContractV2.GetContract(uids[^1])!.WithdrawalHistory.Count);
                            break;
                        case "no record":
                            Assert.Null(VBTCContractV2.GetContract(NewUid()));
                            break;
                        case "a change of a record":
                            Assert.True(VBTCContractV2.SetVaultFieldsFrom(uids[^1], new TokenizationV2Feature { DepositAddress = "tb1qother", ValidatorAddressesSnapshot = Holders.ToList() }));
                            Assert.False(VBTCContractV2.DeleteContractIfItHoldsNoNodeData(uids[^1])); // its withdrawals are this node's own
                            VBTCContractV2.DeleteContract(NewUid());
                            break;
                        case "the backfill":
                            await VBTCService.BackfillLocalVBTCContracts();
                            break;
                        case "the catch-up":
                            await CatchUp(uids);
                            break;
                        case "the clean-up of key shares":
                            var shares = DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys");
                            shares.DeleteAll();
                            void File(string uid, string key) => shares.Insert(new FrostValidatorKeyStore
                            {
                                SmartContractUID = uid, ValidatorAddress = _owner, KeyPackage = "share", GroupPublicKey = "02" + key,
                                CreatedTimestamp = TimeUtil.GetTime() - (FrostKeyBackupService.AbandonedShareDays + 1) * 24L * 3600,
                            });
                            File("abandoned:1", new string('9', 64));
                            File("of-the-last-record:1", RecordKey(records - 1)); // that key is in the wallet's last record only
                            Assert.Equal(1, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime(), askAgainMs: 20));
                            Assert.Equal("of-the-last-record:1", Assert.Single(shares.FindAll()).SmartContractUID);
                            break;
                        default:
                            BlockRollbackUtility.WipeChainDerivedState();
                            Assert.Equal(0, VBTCContractV2.GetDb().Count());
                            Assert.True(StateSnapshotService.RestoreSlotToLive(StateSnapshotService.GetSlots().Single(s => s.Height == 100 + records).SlotId));
                            break;
                    }
                }

                var (few, many) = (await Held(24), await Held(96));

                _out.WriteLine($"{pass}: {few} pages over 24 records, {many} over 96");
                // The same for both: a pass over one record at a time settles below 2,000 in a store, and 96 of the records take 5,000.
                Assert.All(new[] { few, many }, held => Assert.True(held <= 2_000 * (pass == "a restore" ? 2 : 1), $"{few} pages over 24 records, {many} over 96"));
            }
            finally { (Globals.IsChainSynced, WalletContractWork.MostWaiting) = (synced, most); }
        }

        /// <summary>The wallet brought in line with the state for contracts whose own work found no room: each is sent here in a block while the queue is full.</summary>
        private async Task CatchUp(IEnumerable<string> uids)
        {
            var hold = new SemaphoreSlim(0);
            var prior = WalletContractWork.MostWaiting;
            try
            {
                using (WalletContractWork.BeginBlock()) await WalletContractWork.RunAsync("x", () => hold.WaitAsync(TimeSpan.FromSeconds(60)));
                WalletContractWork.MostWaiting = 0;
                foreach (var uid in uids)
                    await BlockTransactionValidatorService.ProcessIncomingTransactions(Transfer(_owner, uid, SmartContractStateTrei.GetSmartContractState(uid)!.ContractData), new Account { Address = _owner }, 500);
            }
            finally
            {
                WalletContractWork.MostWaiting = prior;
                hold.Release();
                await Task.WhenAny(WalletContractWork.RunAsync("", () => Task.CompletedTask), Task.Delay(TimeSpan.FromMinutes(2)));
            }
            for (var i = 0; i < 2_400 && WalletContractWork.RunningForTests; i++) await Task.Delay(50);
            Assert.False(WalletContractWork.RunningForTests);
        }

        /// <summary>
        /// A look-up gives the record the store's own query by the contract's id gives, over more records than one page of ids, also where two have
        /// the same id (the first), and by the store's comparison. A change or a delete by the contract's id reaches what it did.
        /// </summary>
        [Fact]
        public void ALookUpByContractId_GivesTheStoresFirstRecordOfIt()
        {
            var uids = Enumerable.Range(0, 150).Select(n => n % 40 == 7 ? "seven:1" : $"Vault{n:D3}:1").ToList();
            foreach (var uid in uids) VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = uid, DepositAddress = "tb1qfixture", ValidatorAddressesSnapshot = new() });
            VBTCContractV2.GetDb().Delete(8L);                               // the first of "seven:1": the next one is the first now
            foreach (var uid in uids.Distinct().Concat(new[] { "SEVEN:1", "vault149:1", "vault", "none:1", "" }))
            {
                var first = VBTCContractV2.GetDb().FindOne(x => x.SmartContractUID == uid);
                var given = VBTCContractV2.GetContract(uid);
                Assert.Equal((first?.Id, first?.SmartContractUID), (given?.Id, given?.SmartContractUID));
            }
            Assert.Equal(48L, VBTCContractV2.GetContract("seven:1")!.Id);
            Assert.Equal(150L, VBTCContractV2.GetContract("Vault149:1")!.Id);

            VBTCContractV2.UpdateBalance("seven:1", 2M);
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = "Vault000:1", Id = 1, Balance = 3M }); // there already: written over
            Assert.Equal(149, VBTCContractV2.GetDb().Count());
            Assert.Equal(new[] { (1L, 3M), (48L, 2M) }, VBTCContractV2.GetDb().FindAll().Where(r => r.Balance != 0).Select(r => (r.Id, r.Balance)));

            VBTCContractV2.AddWithdrawalRecord("seven:1", new VBTCWithdrawalHistory { RequestHash = "r" });
            Assert.True(VBTCContractV2.SetVaultFieldsFrom("seven:1", new TokenizationV2Feature { DepositAddress = "tb1qchain" }));
            Assert.Equal(new[] { 48L, 88L, 128L }, VBTCContractV2.GetDb().FindAll().Where(r => r.DepositAddress == "tb1qchain").Select(r => r.Id));
            Assert.True(VBTCContractV2.DeleteContractIfItHoldsNoNodeData("seven:1")); // all but the one with a withdrawal
            Assert.Equal(48L, Assert.Single(VBTCContractV2.GetDb().FindAll(), r => r.SmartContractUID == "seven:1").Id);
            VBTCContractV2.DeleteContract("seven:1");
            Assert.Null(VBTCContractV2.GetContract("seven:1"));
            Assert.Equal(146, VBTCContractV2.GetDb().Count());
        }

        /// <summary>A change by contract id is one write over all of its records, also the later ones: where one can't be written, none is, and the next look finds them all as they were.</summary>
        [Fact]
        public void AChangeByContractId_IsWrittenToAllOfItsRecords_OrToNone()
        {
            foreach (var deposit in new[] { "tb1qone", "tb1qtwo" })
                VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = "two:1", DepositAddress = deposit, ValidatorAddressesSnapshot = new() });
            string[] Deposits() => VBTCContractV2.GetDb().FindAll().Select(r => r.DepositAddress).ToArray();
            var chain = new TokenizationV2Feature { DepositAddress = "tb1qchain" };

            VBTCContractV2.GetDb().EnsureIndex("only_one", "$.DepositAddress", unique: true); // so the second write fails
            Assert.False(VBTCContractV2.SetVaultFieldsFrom("two:1", chain));
            Assert.Equal(new[] { "tb1qone", "tb1qtwo" }, Deposits());

            VBTCContractV2.GetDb().DropIndex("only_one");
            Assert.True(VBTCContractV2.SetVaultFieldsFrom("two:1", chain));
            Assert.Equal(new[] { "tb1qchain", "tb1qchain" }, Deposits());
        }

        /// <summary>While two records keep changing their store ids with each other, a look-up gives no other vault's.</summary>
        [Fact]
        public async Task ALookUpWhileRecordsAreReplaced_GivesNoOtherVaultsRecord()
        {
            var db = VBTCContractV2.GetDb();
            void Put(bool turned)
            {
                Assert.True(DbContext.DB_vBTC.BeginTrans());
                db.Upsert(new VBTCContractV2 { Id = 1, SmartContractUID = turned ? "b:1" : "a:1" });
                db.Upsert(new VBTCContractV2 { Id = 2, SmartContractUID = turned ? "a:1" : "b:1" });
                Assert.True(DbContext.DB_vBTC.Commit());
            }
            Put(false);
            using var stop = new CancellationTokenSource();
            var turning = Task.Run(() => { for (var n = 1; !stop.IsCancellationRequested; n++) Put(n % 2 == 1); });
            var found = 0;
            for (var n = 0; n < 2_000; n++)
                if (VBTCContractV2.GetContract("a:1") is { } record)
                {
                    Assert.Equal("a:1", record.SmartContractUID);
                    found++;
                }
            stop.Cancel();
            await turning;
            Assert.True(found > 1_000, $"{found}"); // how many is a matter of timing: the records change places all the while
        }
    }
}
