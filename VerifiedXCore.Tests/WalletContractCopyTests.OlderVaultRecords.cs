using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Vault records an earlier build saved: whole, and under the id the contract's code gave at that moment, for which the chain may have no
    /// contract. The start pass reaches each by its store id.
    /// </summary>
    public partial class WalletContractCopyTests
    {
        /// <summary>A vault's record as an earlier build saved it: every text its code gives, whole.</summary>
        private static VBTCContractV2 SavedByAnEarlierBuild(string id, SmartContractMain read, string owner)
        {
            var vault = (TokenizationV2Feature)read.Features!.Single(f => f.FeatureName == FeatureName.TokenizationV2).FeatureFeatures;
            var record = new VBTCContractV2
            {
                SmartContractUID = id, OwnerAddress = owner, DepositAddress = vault.DepositAddress, ValidatorAddressesSnapshot = vault.ValidatorAddressesSnapshot,
                FrostGroupPublicKey = vault.FrostGroupPublicKey, RequiredThreshold = vault.RequiredThreshold, DKGProof = vault.DKGProof,
                TotalRegisteredValidators = vault.ValidatorAddressesSnapshot.Count, WithdrawalHistory = new List<VBTCWithdrawalHistory>(),
            };
            VBTCContractV2.GetDb().Insert(record);
            return record;
        }

        private static IEnumerable<LiteDB.BsonDocument> Stored() => DbContext.DB_vBTC.GetCollection(DbContext.RSRV_VBTC_V2_CONTRACTS).FindAll();

        /// <summary>
        /// One contract whose code gives another id at every start, through many starts of an earlier build, and records under ids longer than
        /// any on the chain: the start pass, or a snapshot taken before it, holds one at a time and leaves the first kind small and none of the
        /// second, for everything that reads the records after it (the next snapshot, a restore from it, the contract list).
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RecordsUnderIdsTheChainDoesNotHave_AreMadeSmallOrGo_AtTheStartPassOrTheFirstSnapshot(bool snapshotFirst)
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var body = PaddedVault(uid, doublings: 8, proofDoublings: 11);  // a proof of two million characters
            State(uid, body);
            const int starts = 48, tooLong = 4;
            var ids = Enumerable.Range(0, starts).Select(_ => NewUid()).ToList();
            var read = SmartContractMain.GenerateSmartContractInMemory(body);
            foreach (var id in ids) SavedByAnEarlierBuild(id, read, _owner);
            for (var i = 0; i < tooLong; i++) SavedByAnEarlierBuild(new string((char)('a' + i), 2_031_616), read, _owner);
            read = null;
            Assert.True(RecordBytes() > 30_000_000, $"{RecordBytes():N0} bytes"); // read once: the store's page cache is warm

            Globals.LastBlock = new Block { Height = 100 };
            var (held, _) = await HeldWhile(async () =>
            {
                if (snapshotFirst) await StateSnapshotService.BootstrapAsync(); // as the start does, before the pass
                else await StartupService.UpdateSCOwnership();
                return 0;
            });

            _out.WriteLine($"held at most {held / 1e6:N0} MB");
            Assert.True(held < 24_000_000, $"{held}");                      // all of them would take more than 100 MB
            Assert.Equal(ids.OrderBy(x => x), VBTCContractV2.GetDb().FindAll().Select(r => r.SmartContractUID).OrderBy(x => x));
            Assert.All(VBTCContractV2.GetDb().FindAll(), r => Assert.True(VBTCContractV2.IsBounded(r)));
            Assert.All(Stored(), d => Assert.True(LiteDB.BsonSerializer.Serialize(d).Length < 2_048));
            Assert.True(ids.ToHashSet().SetEquals(VerifiedXCore.Controllers.SCV1Controller.VaultRecordIds()));

            if (!snapshotFirst) await StateSnapshotService.UpdateCycleAsync(100, "tip");
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(StateSnapshotService.RestoreSlotToLive(StateSnapshotService.GetSlots().Single(s => s.Height == 100).SlotId));
            Assert.Equal(starts, Stored().Count());
            Assert.All(Stored(), d => Assert.True(LiteDB.BsonSerializer.Serialize(d).Length < 2_048));
        }

        /// <summary>
        /// A record keeps the destinations of its past withdrawals, so many records can be large. A snapshot copies them a few megabytes at a time,
        /// also over the copy the slot held before, with every entry as it is, and a restore brings them back so.
        /// </summary>
        [Fact]
        public async Task ASnapshotOfVaultsWithLongWithdrawalHistories_HoldsAFewRecordsAtATime_AndCopiesEachWhole()
        {
            LocalOwner();
            const int records = 16, entries = 100, chars = 28_000;
            for (var i = 0; i < records; i++)
            {
                var uid = NewUid();
                State(uid, "code");
                VBTCContractV2.GetDb().Insert(new VBTCContractV2
                {
                    SmartContractUID = uid, OwnerAddress = _owner, DepositAddress = "tb1qfixture", ValidatorAddressesSnapshot = Holders.ToList(), Balance = i,
                    WithdrawalHistory = Enumerable.Range(0, entries).Select(n => new VBTCWithdrawalHistory { RequestHash = $"{i}:{n}", BTCDestination = new string((char)('a' + (i + n) % 26), chars), Amount = 0.1M }).ToList(),
                });
            }
            static Dictionary<long, string> Hashes(IEnumerable<LiteDB.BsonDocument> docs) =>
                docs.ToDictionary(d => d["_id"].AsInt64, d => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(LiteDB.BsonSerializer.Serialize(d))));
            var before = Hashes(Stored());
            OpenStoresAgain();

            const int cycles = SnapshotManifest.SlotCount + 1;              // each slot filled, and one filled over what it held
            var (held, _) = await HeldWhile(async () =>
            {
                for (var i = 1; i <= cycles; i++) await StateSnapshotService.UpdateCycleAsync(100 + 10 * i, "tip" + i);
                return 0;
            });

            _out.WriteLine($"held at most {held / 1e6:N0} MB over {records} records of {1.0 * entries * chars / 1e6:N1} MB each");
            Assert.True(held < 80_000_000, $"{held}");                      // the same for 12 records and for 96
            Assert.Equal(before, Hashes(Stored()));
            var slot = StateSnapshotService.GetSlots().Single(s => s.Height == 100 + 10 * cycles).SlotId;
            Assert.Equal(before, Hashes(DbContext.DB_Snapshot.GetCollection($"s{slot}_vbtcv2c").FindAll()));
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot));
            Assert.Equal(before, Hashes(Stored()));
        }

        /// <summary>
        /// Records stored under other kinds of ids than this build gives stop neither the start pass, nor the snapshot, nor the contract ids: they stay
        /// and are copied as they are, beside the records of an earlier build, which are brought to their form.
        /// </summary>
        [Fact]
        public async Task ARecordUnderAnotherKindOfId_StopsNoPassAndNoSnapshot()
        {
            LocalOwner();
            var uid = NewUid();
            var body = PaddedVault(uid, doublings: 8, proofDoublings: 4);
            State(uid, body);
            SavedByAnEarlierBuild(uid, SmartContractMain.GenerateSmartContractInMemory(body), _owner);
            var live = DbContext.DB_vBTC.GetCollection(DbContext.RSRV_VBTC_V2_CONTRACTS);
            live.Insert(new LiteDB.BsonDocument { ["SmartContractUID"] = "vbtc:1" });                       // the store's own kind of id
            live.Insert(new LiteDB.BsonDocument { ["_id"] = "a text", ["SmartContractUID"] = "vbtc:2" });
            var others = Stored().Where(d => !d["_id"].IsNumber).Select(d => d.ToString()).ToHashSet();
            Assert.Equal(2, others.Count);

            await StateSnapshotService.UpdateCycleAsync(90, "kinds");

            Assert.Equal(uid, Assert.Single(VBTCContractV2.RecordIds()).Uid);
            var slot = StateSnapshotService.GetSlots().Single(s => s.Height == 90).SlotId;
            foreach (var docs in new[] { Stored().ToList(), DbContext.DB_Snapshot.GetCollection($"s{slot}_vbtcv2c").FindAll().ToList() })
            {
                Assert.True(others.SetEquals(docs.Where(d => !d["_id"].IsNumber).Select(d => d.ToString())));
                Assert.True(Assert.Single(docs, d => d["_id"].IsNumber)["DKGProof"].IsNull);
            }
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot));
            Assert.Equal(3, Stored().Count());
        }

        /// <summary>Nor do they stop what reads an owner's vaults, the balance scans or the start pass over V1 records: the others are read.</summary>
        [Fact]
        public async Task ARecordUnderAnotherKindOfId_KeepsNoneOfTheOthersFromBeingRead()
        {
            LocalOwner();
            var uid = NewUid();
            State(uid, "code");
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = _owner });
            TokenizedBitcoin.GetDb()!.Insert(new TokenizedBitcoin { SmartContractUID = uid, RBXAddress = _owner, DepositAddress = "tb1qfixture", TokenName = new string('N', 5_000), IsPublished = true });
            foreach (var records in new[] { DbContext.DB_vBTC.GetCollection(DbContext.RSRV_VBTC_V2_CONTRACTS), DbContext.DB_Assets.GetCollection(DbContext.RSRV_BITCOIN_TOKENS) })
            {
                records.Insert(new LiteDB.BsonDocument { ["SmartContractUID"] = "vbtc:1", ["OwnerAddress"] = _owner });
                records.Insert(new LiteDB.BsonDocument { ["_id"] = "a text", ["SmartContractUID"] = "vbtc:2", ["OwnerAddress"] = _owner });
            }

            Assert.Equal(uid, Assert.Single(VBTCContractV2.GetContractsByOwner(_owner)).SmartContractUID);
            var scanned = new List<string>();
            await VerifiedXCore.Bitcoin.Services.VBTCService.ScanVBTCV2Balances(record => { scanned.Add(record.SmartContractUID); return Task.FromResult(0M); });
            await VerifiedXCore.Bitcoin.Bitcoin.CheckTokenizedAddresses(record => { scanned.Add(record.SmartContractUID); return Task.CompletedTask; });
            Assert.Equal(new[] { uid, uid }, scanned);

            await StartupService.UpdateSCOwnership();
            Assert.True(TokenizedBitcoin.IsBounded(TokenizedBitcoin.GetDb()!.FindById(1L)));
            Assert.Equal(3, DbContext.DB_Assets.GetCollection(DbContext.RSRV_BITCOIN_TOKENS).Count());
            Assert.Empty(WalletRecordPage.Ids(TokenizedBitcoin.GetDb()!, long.MaxValue, out var next));
            Assert.Null(next);
        }

        /// <summary>Owners that do something the first time a record's owner is found among them.</summary>
        private sealed class OwnersThen : HashSet<string>, IReadOnlySet<string>
        {
            private Action? _then;
            public OwnersThen(string owner, Action then) : base(new[] { owner }) => _then = then;
            bool IReadOnlySet<string>.Contains(string item)
            {
                var found = Contains(item);
                if (found) Interlocked.Exchange(ref _then, null)?.Invoke();
                return found;
            }
        }

        /// <summary>A vault that goes to another owner while its record is looked up is not given as one of the owner before.</summary>
        [Fact]
        public void AVaultThatChangesHandsWhileItIsLookedUp_IsNotGivenAsTheFormerOwners()
        {
            var (sold, kept) = (NewUid(), NewUid());
            foreach (var uid in new[] { sold, kept }) VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = _owner });
            var owners = new OwnersThen(_owner, () =>
            {
                var record = VBTCContractV2.GetContract(sold)!;
                record.OwnerAddress = "xSomeoneElse";
                VBTCContractV2.GetDb().Update(record);
            });

            Assert.Equal(kept, Assert.Single(VBTCContractV2.GetContractsOf(owners)).SmartContractUID);
        }

        /// <summary>
        /// A restore from a slot an earlier build filled holds one of its records at a time and puts each back small, but for those under ids no
        /// contract on the chain can have, which stay out. A vault made here and not mined yet comes back with all it needs, and an owner longer
        /// than any address is the chain's.
        /// </summary>
        [Fact]
        public async Task ARestoreFromASlotOfAnEarlierBuild_HoldsOneVaultRecordAtATime_AndPutsEachBackSmall()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var body = PaddedVault(uid, doublings: 8, proofDoublings: 11);  // a proof of two million characters
            State(uid, body);
            await StateSnapshotService.UpdateCycleAsync(90, "older");
            var slot = StateSnapshotService.GetSlots().Single(s => s.Height == 90).SlotId;

            const int starts = 48, tooLong = 4;
            var read = SmartContractMain.GenerateSmartContractInMemory(body);
            var ids = Enumerable.Range(0, starts).Select(_ => NewUid()).ToList();
            foreach (var id in ids) SavedByAnEarlierBuild(id, read, _owner);
            for (var i = 0; i < tooLong; i++) SavedByAnEarlierBuild(new string((char)('a' + i), 2_031_616), read, _owner);
            SavedByAnEarlierBuild(uid, read, new string('o', 5_000));
            var made = SavedByAnEarlierBuild(NewUid(), SmartContractMain.GenerateSmartContractInMemory(VbtcTestContracts.VaultContractData(NewUid(), _owner, "tb1qfixture", snapshot: Holders, dkgProof: "theproof")), _owner);
            (made.CreateTxHash, made.CreateTxTimestamp, made.FrostPubkeyPackage, made.Balance) = ("made here", 1_700_000_000, new string('f', 5_000), 1.5M);
            VBTCContractV2.GetDb().Update(made);
            read = null;
            var filled = DbContext.DB_Snapshot.GetCollection($"s{slot}_vbtcv2c");
            foreach (var record in Stored()) filled.Upsert(record);         // as an earlier build filled it, whole
            var unread = new LiteDB.BsonDocument { ["_id"] = 9_999L, ["SmartContractUID"] = "another:layout", ["Balance"] = "no number", ["DKGProof"] = "p", ["OfAnotherBuild"] = 7 };
            filled.Upsert(unread);                                          // and one this build cannot read as a record
            Assert.Equal(starts + tooLong + 3, filled.FindAll().Count());   // read once: the store's page cache is warm
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.Empty(Stored());

            var (held, restored) = await HeldWhile(() => Task.Run(() => StateSnapshotService.RestoreSlotToLive(slot)));

            _out.WriteLine($"held at most {held / 1e6:N0} MB");
            Assert.True(restored);
            Assert.True(held < 24_000_000, $"{held}");                      // all of them would take more than 100 MB
            var live = DbContext.DB_vBTC.GetCollection(DbContext.RSRV_VBTC_V2_CONTRACTS);
            Assert.Equal(unread.ToString(), live.FindById(9_999L).ToString());
            live.Delete(9_999L);
            Assert.True(ids.Append(uid).Append(made.SmartContractUID).ToHashSet().SetEquals(VBTCContractV2.GetDb().FindAll().Select(r => r.SmartContractUID)));
            Assert.All(VBTCContractV2.GetDb().FindAll(), r => Assert.True(VBTCContractV2.IsBounded(r)));
            Assert.Equal(_owner, VBTCContractV2.GetContract(uid)!.OwnerAddress);
            var expected = JObject.FromObject(made);
            expected["DKGProof"] = null;
            Assert.Equal(expected.ToString(), JObject.FromObject(VBTCContractV2.GetContract(made.SmartContractUID)!).ToString());
        }

        /// <summary>
        /// A record made while the pass runs, for a balance on its way to an address here (credited once it unlocks, which makes no record): the
        /// pass, which read the pending sends before, leaves it and its copy, also where a restore puts it back under a lower store id than the
        /// others have, or under the store id another vault's record had. A record there before the pass that nothing here has a claim on goes.
        /// </summary>
        [Theory]
        [InlineData(0L)]
        [InlineData(10L)]
        [InlineData(20L)]
        public async Task ARecordMadeDuringThePass_IsNotJudgedByWhatThePassReadBefore(long underId)
        {
            LocalOwner();
            var (gone, made) = (NewUid(), NewUid());
            foreach (var uid in new[] { gone, made }) State(uid, Plain(uid), "xSomeoneElse");
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { Id = 20, SmartContractUID = gone, OwnerAddress = "xSomeoneElse", DKGProof = "theproof" });
            VBTCContractV2.BeforeBoundingForTests = _ =>
            {
                SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(Plain(made)), null);
                VBTCContractV2.GetDb().Upsert(new VBTCContractV2 { Id = underId, SmartContractUID = made, OwnerAddress = "xSomeoneElse" });
            };
            try { await StartupService.UpdateSCOwnership(); }
            finally { VBTCContractV2.BeforeBoundingForTests = null; }

            Assert.Equal(made, Assert.Single(VBTCContractV2.GetDb().FindAll()).SmartContractUID);
            Assert.Equal(made, Assert.Single(Copies()).SmartContractUID);
        }

        /// <summary>A record of another address that this build cannot read does not keep an owner's own vaults from being found.</summary>
        [Fact]
        public async Task AnOwnersVaults_AreFoundPastAnothersRecordThatCannotBeRead()
        {
            LocalOwner();
            var uid = NewUid();
            DbContext.DB_vBTC.GetCollection(DbContext.RSRV_VBTC_V2_CONTRACTS).Insert(
                new LiteDB.BsonDocument { ["_id"] = 1L, ["SmartContractUID"] = "another:layout", ["OwnerAddress"] = "xSomeoneElse", ["Balance"] = "no number" });
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = _owner });
            Assert.ThrowsAny<Exception>(() => VBTCContractV2.GetDb().FindById(1L));
            Assert.Equal(uid, Assert.Single(VBTCContractV2.GetContractsByOwner(_owner)).SmartContractUID);
            var scanned = new List<string>();
            await VerifiedXCore.Bitcoin.Services.VBTCService.ScanVBTCV2Balances(record => { scanned.Add(record.SmartContractUID); return Task.FromResult(0M); });
            Assert.Equal(uid, Assert.Single(scanned));
        }

        /// <summary>A restore gives the store ids out again: what was decided about the record that had one before is not done to another vault's.</summary>
        [Fact]
        public void ADelete_LeavesAnotherVaultsRecordUnderTheSameStoreId()
        {
            var (before, now) = (NewUid(), NewUid());
            var record = new VBTCContractV2 { SmartContractUID = now, OwnerAddress = _owner };
            VBTCContractV2.GetDb().Insert(record);

            VBTCContractV2.DeleteRecord(record.Id, before);
            Assert.Equal(now, Assert.Single(VBTCContractV2.GetDb().FindAll()).SmartContractUID);
            VBTCContractV2.DeleteRecord(record.Id, now);
            Assert.Empty(VBTCContractV2.GetDb().FindAll());
        }

        /// <summary>The browser wallet's list is read in full while its request is counted: nothing is left to read once the action has returned.</summary>
        [Theory]
        [InlineData(null)]
        [InlineData(0L)]
        public void TheBrowserWalletsNftList_IsReadBeforeTheActionReturns(long? after)
        {
            LocalOwner();
            var uid = NewUid();
            State(uid, Plain(uid, name: "Listed here"));
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(Plain(uid, name: "Listed here")), null);
            var api = new VerifiedXCore.Controllers.WalletController { ControllerContext = new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() } };

            var answer = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(api.GetNFTs(_owner, after));
            SmartContractStateTrei.GetSCST().DeleteAll();
            SmartContractMain.SmartContractData.GetSCs().DeleteAll();

            var row = Assert.Single(JArray.Parse(JsonConvert.SerializeObject(answer.Value)));
            Assert.Equal((uid, "Listed here"), ((string)row["scUID"]!, (string)row["name"]!));
        }

        /// <summary>A block's change to a record that was read before it was brought to its form keeps the change, and the form.</summary>
        [Fact]
        public void ARecordWrittenWholeFromAnEarlierRead_KeepsTheChange_AndItsForm()
        {
            var uid = NewUid();
            State(uid, "code", "xChainOwner");
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = new string('o', 5_000), DepositAddress = "tb1qfixture", DKGProof = "theproof", ValidatorAddressesSnapshot = Holders.Concat(Holders).ToList() });
            var read = VBTCContractV2.GetContract(uid)!;
            Assert.False(VBTCContractV2.KeepAllBounded());                  // there was something to do, so a snapshot looks again
            Assert.True(VBTCContractV2.KeepAllBounded());

            (read.WithdrawalStatus, read.ActiveWithdrawalAmount) = (VBTCWithdrawalStatus.Requested, 0.5M);
            VBTCContractV2.UpdateContract(read);
            var after = VBTCContractV2.GetContract(uid)!;
            Assert.True(VBTCContractV2.IsBounded(after));
            Assert.Equal((VBTCWithdrawalStatus.Requested, 0.5M, "xChainOwner", "tb1qfixture", 4), (after.WithdrawalStatus, after.ActiveWithdrawalAmount, after.OwnerAddress, after.DepositAddress, after.ValidatorAddressesSnapshot.Count));
        }

        /// <summary>Before a pass, too: no reader of the records' ids is given one longer than any the chain can hold.</summary>
        [Fact]
        public void AnIdLongerThanAnyOnTheChain_IsNotRead_AndTheOthersAre()
        {
            var (ordinary, longest) = (NewUid(), new string('i', SmartContractMain.SmartContractData.MaxChainIdBytes));
            var overInBytes = new string('é', SmartContractMain.SmartContractData.MaxChainIdBytes - 1); // few enough characters, twice the bytes
            foreach (var id in new[] { ordinary, longest + "i", longest, overInBytes, new string('j', 200_000) })
            {
                VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = id });
                TokenizedBitcoin.GetDb()!.Insert(new TokenizedBitcoin { SmartContractUID = id[..^1] + "1", RBXAddress = _owner }); // of the same length, and about the same bytes
            }

            Assert.Equal(new[] { ordinary, longest }, VBTCContractV2.ContractUids());
            Assert.Equal(new[] { false, true, false, true, true }, VBTCContractV2.RecordIds().Select(r => r.TooLong));
            Assert.True(new HashSet<string> { ordinary, longest, ordinary[..^1] + "1", longest[..^1] + "1" }.SetEquals(VerifiedXCore.Controllers.SCV1Controller.VaultRecordIds()));
        }

        /// <summary>A vault made here whose creation is not mined yet: the pass takes the proof an earlier build kept and nothing else, and the vault is used as it is once it is on the chain.</summary>
        [Fact]
        public async Task AVaultMadeHere_NotMinedYet_KeepsAllItNeeds()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var body = VbtcTestContracts.VaultContractData(uid, _owner, "tb1qfixture", snapshot: Holders, dkgProof: "theproof");
            var made = SavedByAnEarlierBuild(uid, SmartContractMain.GenerateSmartContractInMemory(body), _owner);
            (made.CreateTxHash, made.CreateTxTimestamp, made.FrostPubkeyPackage, made.Balance) = ("made here", 1_700_000_000, new string('f', 5_000), 1.5M);
            VBTCContractV2.GetDb().Update(made);
            var expected = JObject.FromObject(made);
            expected["DKGProof"] = null;

            await StartupService.UpdateSCOwnership();
            Assert.Equal(expected.ToString(), JObject.FromObject(VBTCContractV2.GetContract(uid)!).ToString());

            State(uid, body);                                                // mined
            await StartupService.UpdateSCOwnership();
            await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();
            Assert.Equal(expected.ToString(), JObject.FromObject(Assert.Single(VBTCContractV2.GetDb().FindAll())).ToString());
        }

        /// <summary>What the backfill and a transfer write between the pass's read of a record and its write stays: only what is still over its bound is written.</summary>
        [Fact]
        public void WhatIsWrittenBetweenTheReadAndTheWrite_Stays()
        {
            var uid = NewUid();
            var old = new VBTCContractV2
            {
                SmartContractUID = uid, OwnerAddress = new string('o', 5_000), DepositAddress = "tb1qolder", FrostGroupPublicKey = new string('k', 5_000), DKGProof = "theproof",
                LinkedContractUID = new string('l', 5_000), ValidatorAddressesSnapshot = new List<string> { "older", "older" }, TotalRegisteredValidators = 2,
            };
            VBTCContractV2.GetDb().Insert(old);
            State(uid, "code", "xChainOwner");
            var chain = new TokenizationV2Feature { DepositAddress = "tb1qchain", FrostGroupPublicKey = "chainkey", LinkedContractUID = "linked:1", ValidatorAddressesSnapshot = Holders.ToList(), RequiredThreshold = 51 };
            VBTCContractV2.BeforeBoundingForTests = id =>
            {
                Assert.True(VBTCContractV2.SetVaultFieldsFrom(id, chain));
                var now = VBTCContractV2.GetContract(id)!;
                now.OwnerAddress = "xOwnerAfterTheTransfer";
                VBTCContractV2.GetDb().Update(now);
            };
            try { VBTCContractV2.KeepBounded(old.Id); }
            finally { VBTCContractV2.BeforeBoundingForTests = null; }

            var after = VBTCContractV2.GetContract(uid)!;
            Assert.Equal(("xOwnerAfterTheTransfer", "tb1qchain", "chainkey", "linked:1", 4), (after.OwnerAddress, after.DepositAddress, after.FrostGroupPublicKey, after.LinkedContractUID, after.TotalRegisteredValidators));
            Assert.Equal(Holders, after.ValidatorAddressesSnapshot);

            VBTCContractV2.GetDb().Update(old);                              // and with nothing written meanwhile, each goes to its bound
            Assert.True(VBTCContractV2.KeepBounded(old.Id));
            after = VBTCContractV2.GetContract(uid)!;
            Assert.True(VBTCContractV2.IsBounded(after));
            Assert.Equal(("xChainOwner", "tb1qolder", null, null, 1), (after.OwnerAddress, after.DepositAddress, after.FrostGroupPublicKey, after.LinkedContractUID, after.TotalRegisteredValidators));
            Assert.False(VBTCContractV2.KeepBounded(old.Id));
        }

        /// <summary>The pass's work grows in step with the number of records: none makes it search the store for another.</summary>
        [Fact]
        public async Task TheStartPass_ReadsEachVaultRecordOnce_HoweverManyThereAre()
        {
            LocalOwner();
            async Task<double> PassOver(int records)
            {
                while (VBTCContractV2.GetDb().Count() < records)
                {
                    var uid = NewUid();
                    State(uid, "code");
                    VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = _owner, DepositAddress = "tb1qfixture", ValidatorAddressesSnapshot = Holders.ToList() });
                }
                await StartupService.UpdateSCOwnership();
                var before = GC.GetTotalAllocatedBytes(true);
                await StartupService.UpdateSCOwnership();
                return GC.GetTotalAllocatedBytes(true) - before;
            }

            var (hundred, eightHundred) = (await PassOver(100), await PassOver(800));

            _out.WriteLine($"100 records: {hundred / 1e6:N1} MB allocated, 800: {eightHundred / 1e6:N1} MB");
            Assert.Equal(800, VBTCContractV2.GetDb().Count());
            Assert.True(eightHundred < 12 * hundred, $"{eightHundred / hundred:N1} times the work for 8 times the records");
        }
    }
}
