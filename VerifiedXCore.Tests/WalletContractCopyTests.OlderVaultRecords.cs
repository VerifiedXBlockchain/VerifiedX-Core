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
        /// any on the chain: the first pass holds one at a time and leaves the first kind small and none of the second, and so does everything
        /// that reads the records after it (the snapshot, a restore from it, the contract list, the clean-up of key shares).
        /// </summary>
        [Fact]
        public async Task RecordsUnderIdsTheChainDoesNotHave_AreMadeSmallOrGo_AtTheStartPass()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var body = PaddedVault(uid, doublings: 8, proofDoublings: 11);  // a proof of two million characters
            State(uid, body);
            const int starts = 30, tooLong = 8;
            var ids = Enumerable.Range(0, starts).Select(_ => NewUid()).ToList();
            var read = SmartContractMain.GenerateSmartContractInMemory(body);
            foreach (var id in ids) SavedByAnEarlierBuild(id, read, _owner);
            for (var i = 0; i < tooLong; i++) SavedByAnEarlierBuild(new string((char)('a' + i), 2_031_616), read, _owner);
            read = null;
            Assert.True(RecordBytes() > 70_000_000, $"{RecordBytes():N0} bytes"); // read once: the store's page cache is warm

            var (held, _) = await HeldWhile(async () => { await StartupService.UpdateSCOwnership(); return 0; });

            _out.WriteLine($"the pass held at most {held / 1e6:N0} MB");
            Assert.True(held < 24_000_000, $"{held}");                      // all of them would take 150 MB
            Assert.Equal(ids.OrderBy(x => x), VBTCContractV2.GetDb().FindAll().Select(r => r.SmartContractUID).OrderBy(x => x));
            Assert.All(VBTCContractV2.GetDb().FindAll(), r => Assert.True(VBTCContractV2.IsBounded(r)));
            Assert.All(Stored(), d => Assert.True(LiteDB.BsonSerializer.Serialize(d).Length < 2_048));
            Assert.True(ids.ToHashSet().SetEquals(VerifiedXCore.Controllers.SCV1Controller.VaultRecordIds()));

            await StateSnapshotService.UpdateCycleAsync(100, "tip");
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(StateSnapshotService.RestoreSlotToLive(StateSnapshotService.GetSlots().Single(s => s.Height == 100).SlotId));
            Assert.Equal(starts, Stored().Count());
            Assert.All(Stored(), d => Assert.True(LiteDB.BsonSerializer.Serialize(d).Length < 2_048));
        }

        /// <summary>Before a pass, too: no reader of the records' ids is given one longer than any the chain can hold.</summary>
        [Fact]
        public void AnIdLongerThanAnyOnTheChain_IsNotRead_AndTheOthersAre()
        {
            var (ordinary, longest) = (NewUid(), new string('i', SmartContractMain.SmartContractData.MaxChainIdBytes));
            var overInBytes = new string('é', SmartContractMain.SmartContractData.MaxChainIdBytes - 1); // few enough characters, twice the bytes
            foreach (var id in new[] { ordinary, longest + "i", longest, overInBytes, new string('j', 200_000) })
                VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = id });

            Assert.Equal(new[] { ordinary, longest }, VBTCContractV2.ContractUids());
            Assert.Equal(new[] { false, true, false, true, true }, VBTCContractV2.RecordIds().Select(r => r.TooLong));
            Assert.True(new HashSet<string> { ordinary, longest }.SetEquals(VerifiedXCore.Controllers.SCV1Controller.VaultRecordIds()));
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
            var chain = new TokenizationV2Feature { DepositAddress = "tb1qchain", FrostGroupPublicKey = "chainkey", LinkedContractUID = "linked:1", ValidatorAddressesSnapshot = Holders.ToList(), RequiredThreshold = 51 };
            VBTCContractV2.BeforeBoundingForTests = id =>
            {
                Assert.True(VBTCContractV2.SetVaultFieldsFrom(id, chain));
                var now = VBTCContractV2.GetContract(id)!;
                now.OwnerAddress = "xOwnerAfterTheTransfer";
                VBTCContractV2.GetDb().Update(now);
            };
            try { VBTCContractV2.KeepBounded(old.Id, "xOwnerBefore"); }
            finally { VBTCContractV2.BeforeBoundingForTests = null; }

            var after = VBTCContractV2.GetContract(uid)!;
            Assert.Equal(("xOwnerAfterTheTransfer", "tb1qchain", "chainkey", "linked:1", 4), (after.OwnerAddress, after.DepositAddress, after.FrostGroupPublicKey, after.LinkedContractUID, after.TotalRegisteredValidators));
            Assert.Equal(Holders, after.ValidatorAddressesSnapshot);

            VBTCContractV2.GetDb().Update(old);                              // and with nothing written meanwhile, each goes to its bound
            Assert.True(VBTCContractV2.KeepBounded(old.Id, "xOwner"));
            after = VBTCContractV2.GetContract(uid)!;
            Assert.True(VBTCContractV2.IsBounded(after));
            Assert.Equal(("xOwner", "tb1qolder", null, null, 1), (after.OwnerAddress, after.DepositAddress, after.FrostGroupPublicKey, after.LinkedContractUID, after.TotalRegisteredValidators));
            Assert.False(VBTCContractV2.KeepBounded(old.Id, "xOwner"));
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
