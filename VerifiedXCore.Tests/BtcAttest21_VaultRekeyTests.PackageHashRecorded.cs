using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A re-key's proof names the public key package the new key's holders attested. From RekeyPackageHashRecordedHeight
    /// the new key's row keeps that hash, and a node leading a signing run for the key that asks another holder for the
    /// package uses only the one that hashes to it. Below the height the row is written as before, and for a key recorded
    /// without the hash a package given is used only when it carries the key's recorded group key.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private static BsonDocument StoredKey(string scriptHex) => BtcAttestStore.Db.GetCollection(BtcAttestStore.Scripts).FindById(scriptHex);

        /// <summary>Every key row as the checkpoint commitment reads it.</summary>
        private static List<string> KeyRowsAsCommitted() =>
            BtcAttestStore.Db.GetCollection(BtcAttestStore.Scripts).FindAll().OrderBy(d => d["_id"].AsString, StringComparer.Ordinal)
                .Select(d => CheckpointCommitment.CanonicalRow(d)).ToList();

        /// <summary>The fields a later key's row is stored with when nothing of this rule is written (a null is not stored).</summary>
        private static readonly string[] FieldsOfALaterKeyBefore =
        {
            "_id", "SmartContractUID", "DepositAddress", "CreatedAtVfxHeight", "WatchFromBitcoinHeight", "Generation", "KeyUID", "Holders",
            "MinSigners", "GroupKeyHex", "RetiredAtVfxHeight", "HealthyHolders", "HealthCheckedAtVfxHeight", "RekeyDueSinceVfxHeight",
            "RekeyDueSinceTimestamp", "StrandedSinceVfxHeight", "LastModifiedHeight",
        };

        [Theory]
        [InlineData(0)]    // the re-key's block is the height
        [InlineData(1)]    // the re-key's block is the one before the height
        public async Task AReKeysNewKey_KeepsItsPackagesHash_FromTheHeight_AndIsStoredAsBeforeBelowIt(int blocksBelow)
        {
            var prior = Globals.RekeyPackageHashRecordedHeight;
            try
            {
                var (vault, _, _, ceremonies) = await DueWithCeremonies(1);
                var at = Tip + 1;
                Globals.RekeyPackageHashRecordedHeight = at + blocksBelow;
                var before = BtcAttestStore.ScriptRowForVault(vault)!;
                await Mine(RekeyTx(vault, ceremonies[0].Proof));
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal((1, at), (key.Generation, key.CreatedAtVfxHeight));
                var hash = FrostDkgAttestation.ParseProof(ceremonies[0].Proof)!.PublicKeyPackageHash!;
                Assert.Equal(64, hash.Length);

                // The key it replaced is retired, and nothing of the rule is written to it either side of the height.
                Assert.Equal(FieldsOfALaterKeyBefore.OrderBy(f => f), StoredKey(before.ScriptHex).Keys.OrderBy(f => f));

                // Saved again by later blocks (its health is looked at every epoch), the row keeps what it was recorded with.
                for (var again = 0; again < 2; again++)
                {
                    var stored = StoredKey(key.ScriptHex);
                    key = BtcAttestStore.ScriptRow(key.ScriptHex)!;
                    if (blocksBelow > 0)
                    {
                        Assert.Null(key.PublicKeyPackageHash);
                        Assert.Equal(FieldsOfALaterKeyBefore.OrderBy(f => f), stored.Keys.OrderBy(f => f));
                        Assert.DoesNotContain("PublicKeyPackageHash", CheckpointCommitment.CanonicalRow(stored));
                        Assert.Null(FrostMPCService.AttestedPackageHash(key.KeyUID!));
                    }
                    else
                    {
                        Assert.Equal(hash, key.PublicKeyPackageHash);
                        Assert.Equal(FieldsOfALaterKeyBefore.Append("PublicKeyPackageHash").OrderBy(f => f), stored.Keys.OrderBy(f => f));
                        Assert.Equal(hash, stored["PublicKeyPackageHash"].AsString);
                        Assert.Equal(hash, FrostMPCService.AttestedPackageHash(key.KeyUID!));
                    }
                    if (again == 0)
                    {
                        await ToNextEpoch(Signers.Take(3));
                        BtcAttestStore.SaveScript(BtcAttestStore.ScriptRow(key.ScriptHex)!);
                    }
                }

                if (blocksBelow == 0)
                {
                    // The row and the state's commitment differ from what they were before the rule by that one field.
                    var stored = StoredKey(key.ScriptHex);
                    var commitment = CheckpointCommitment.Compute(Tip, "").Commitment;
                    var asCommitted = CheckpointCommitment.CanonicalRow(stored);
                    stored.Remove("PublicKeyPackageHash");
                    Assert.Equal(asCommitted.Replace($"\"PublicKeyPackageHash\":\"{hash}\",", ""), CheckpointCommitment.CanonicalRow(stored));
                    Assert.NotEqual(asCommitted, CheckpointCommitment.CanonicalRow(stored));
                    BtcAttestStore.Db.GetCollection(BtcAttestStore.Scripts).Update(stored);
                    Assert.NotEqual(commitment, CheckpointCommitment.Compute(Tip, "").Commitment);
                }
            }
            finally { Globals.RekeyPackageHashRecordedHeight = prior; }
        }

        /// <summary>
        /// Two vaults re-keyed either side of the height: a rebuild from the same blocks, and a snapshot's copy, arrive at
        /// the same rows, the one with the hash and the other without.
        /// </summary>
        [Fact]
        public async Task ARebuildAcrossTheHeight_AndASnapshot_GiveTheSameKeyRows()
        {
            var prior = Globals.RekeyPackageHashRecordedHeight;
            try
            {
                await Start();
                var below = await CreateVault(H1 + 1, keyHolders: Signers);
                var above = await CreateVault(H1 + 2, keyHolders: Signers);
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                Globals.RekeyPackageHashRecordedHeight = Tip + 2;
                await Mine(RekeyTx(below.Uid, Ceremony(below.Uid, stillHere, 2, Signers[0].Address).Proof));
                await Mine(RekeyTx(above.Uid, Ceremony(above.Uid, stillHere, 2, Signers[0].Address).Proof));
                Assert.Null(BtcAttestStore.ScriptRowForVault(below.Uid)!.PublicKeyPackageHash);
                Assert.NotNull(BtcAttestStore.ScriptRowForVault(above.Uid)!.PublicKeyPackageHash);
                var live = KeyRowsAsCommitted();
                Assert.Equal(4, live.Count);
                Assert.Single(live, r => r.Contains("PublicKeyPackageHash"));

                // A snapshot's copy of the rows, put back over wiped state.
                await StateSnapshotService.UpdateCycleAsync(Tip);
                var slot = StateSnapshotService.GetSlots().Single(x => x.Height == Tip);
                BlockRollbackUtility.WipeChainDerivedState();
                Assert.Empty(KeyRowsAsCommitted());
                Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Assert.Equal(live, KeyRowsAsCommitted());

                // A rebuild from the same blocks.
                BlockRollbackUtility.WipeChainDerivedState();
                SeedAccounts();
                StateWriteContext.Clear();
                Globals.LastBlock = new VerifiedXCore.Models.Block { Height = H1 - 2 };
                foreach (var b in AppliedBlocks.ToList())
                {
                    Assert.True(await StateData.UpdateTreis(b), $"block {b.Height} did not apply on rebuild");
                    Globals.LastBlock = b;
                }
                Assert.Equal(live, KeyRowsAsCommitted());
            }
            finally { Globals.RekeyPackageHashRecordedHeight = prior; }
        }

        /// <summary>A vault moved to a later key, at the height or below it; this node holds no record of the key.</summary>
        private async Task<(VaultDepositScriptRow Key, string Package)> ALaterKey(bool withItsPackagesHash)
        {
            var (vault, _, _, ceremonies) = await DueWithCeremonies(1);
            Globals.RekeyPackageHashRecordedHeight = withItsPackagesHash ? Tip + 1 : long.MaxValue;
            await Mine(RekeyTx(vault, ceremonies[0].Proof));
            var key = BtcAttestStore.ScriptRowForVault(vault)!;
            Assert.Equal(withItsPackagesHash, key.PublicKeyPackageHash != null);
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = vault, OwnerAddress = Minter.Address, DepositAddress = "" });
            return (key, "pkp|" + key.KeyUID);   // the package the ceremony's participants attested
        }

        [Fact]
        public async Task ARunForALaterKeyRecordedWithItsPackagesHash_TakesOnlyThatPackage_AndKeepsItNowhere()
        {
            var prior = Globals.RekeyPackageHashRecordedHeight;
            try
            {
                var (key, package) = await ALaterKey(withItsPackagesHash: true);

                // Only another package is given, one that carries the key's group key: there is none.
                var (outcome, holders) = await LeadARunFor(key, validatingAs: "", packageTheHoldersGive: PackageOfGroupKey(key.GroupKeyHex!));
                Assert.True(holders.AskedForThePackage);
                Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);

                // The first holder in the list gives another, the rest the attested one: the attested one is an answer.
                (outcome, holders) = await LeadARunFor(key, validatingAs: "", packageTheHoldersGive: package, packageTheFirstHolderGives: PackageOfGroupKey(key.GroupKeyHex!));
                Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);

                // It is kept in no record: the next run asks again.
                Assert.True(string.IsNullOrEmpty(VBTCContractV2.GetContract(key.SmartContractUID)!.FrostPubkeyPackage));
                Assert.Null(VBTCContractV2.GetContract(key.KeyUID!));
                (outcome, holders) = await LeadARunFor(key, validatingAs: "");
                Assert.True(holders.AskedForThePackage);
                Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
            }
            finally { Globals.RekeyPackageHashRecordedHeight = prior; }
        }

        [Fact]
        public async Task ARunForALaterKeyRecordedWithoutTheHash_TakesOnlyAPackageOfItsGroupKey_AndKeepsItNowhere()
        {
            var prior = Globals.RekeyPackageHashRecordedHeight;
            try
            {
                var (key, package) = await ALaterKey(withItsPackagesHash: false);
                var ofAnotherKey = PackageOfGroupKey(new string('b', 64));

                // A package of another group key, and one no group key can be read from, are not answers.
                var (outcome, holders) = await LeadARunFor(key, validatingAs: "", packageTheHoldersGive: ofAnotherKey);
                Assert.True(holders.AskedForThePackage);
                Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
                (outcome, _) = await LeadARunFor(key, validatingAs: "", packageTheHoldersGive: package);
                Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);

                // One of the key's group key is, wherever in the list its giver is.
                (outcome, _) = await LeadARunFor(key, validatingAs: "", packageTheHoldersGive: PackageOfGroupKey(key.GroupKeyHex!), packageTheFirstHolderGives: ofAnotherKey);
                Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
                // The group key is matched as a key record's is: whatever the letters' case.
                (outcome, _) = await LeadARunFor(key, validatingAs: "", packageTheHoldersGive: PackageOfGroupKey(key.GroupKeyHex!.ToUpperInvariant()));
                Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);

                Assert.True(string.IsNullOrEmpty(VBTCContractV2.GetContract(key.SmartContractUID)!.FrostPubkeyPackage));
                (outcome, holders) = await LeadARunFor(key, validatingAs: "");
                Assert.True(holders.AskedForThePackage);
                Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
            }
            finally { Globals.RekeyPackageHashRecordedHeight = prior; }
        }

        /// <summary>
        /// A key recorded beside the vault's current one (made on another branch, retired) keeps its own package's hash from
        /// the height, and a run for it is matched against that, not against the current key's.
        /// </summary>
        [Fact]
        public async Task ARunForARetiredLaterKey_IsMatchedAgainstItsOwnRow_NotTheCurrentKeys()
        {
            var prior = (Globals.RekeyPackageHashRecordedHeight, Globals.SiblingKeyHeight);
            try
            {
                var (vault, _, _, ceremonies) = await DueWithCeremonies(2);
                Globals.RekeyPackageHashRecordedHeight = Tip + 1;
                Globals.SiblingKeyHeight = Tip + 1;
                await Mine(RekeyTx(vault, ceremonies[0].Proof));
                await Mine(RekeyTx(vault, ceremonies[1].Proof));
                var current = BtcAttestStore.ScriptRowForVault(vault)!;
                var retired = BtcAttestStore.ScriptRowsForVault(vault).Single(k => k.KeyUID == ceremonies[1].KeyUid);
                Assert.Equal(ceremonies[0].KeyUid, current.KeyUID);
                Assert.True(retired.RetiredAtVfxHeight > 0 && retired.SiblingOfScriptHex != null && retired.Generation == 1);
                Assert.Equal(FrostDkgAttestation.KeyPackageHash("pkp|" + retired.KeyUID), retired.PublicKeyPackageHash);
                Assert.Equal(FrostDkgAttestation.KeyPackageHash("pkp|" + current.KeyUID), current.PublicKeyPackageHash);
                Assert.NotEqual(retired.PublicKeyPackageHash, current.PublicKeyPackageHash);
                Assert.Equal(retired.PublicKeyPackageHash, FrostMPCService.AttestedPackageHash(retired.KeyUID!));

                // The current key's package is not the retired key's.
                var (outcome, _) = await LeadARunFor(retired, validatingAs: "", packageTheHoldersGive: "pkp|" + current.KeyUID);
                Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
                (outcome, _) = await LeadARunFor(retired, validatingAs: "", packageTheHoldersGive: "pkp|" + retired.KeyUID);
                Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
                // And the other way round.
                (outcome, _) = await LeadARunFor(current, validatingAs: "", packageTheHoldersGive: "pkp|" + retired.KeyUID);
                Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
            }
            finally { (Globals.RekeyPackageHashRecordedHeight, Globals.SiblingKeyHeight) = prior; }
        }
    }
}
