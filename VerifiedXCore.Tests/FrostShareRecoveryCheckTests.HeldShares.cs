using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Shares that were restored before a restore checked them: a wrong one in the store is neither used nor sent to peers once
    /// the right one is there too, whichever came first and wherever each is filed, and no record is written over or removed.
    /// </summary>
    public partial class FrostShareRecoveryCheckTests
    {
        private static List<VBTCValidator> Peers => Others.Select(a => new VBTCValidator { ValidatorAddress = a, IPAddress = AddressOf(a), IsActive = true }).ToList();

        /// <summary>Runs with the FROST library up and this node a vBTC validator, as a node that binds and sends its shares is.</summary>
        private static async Task AsAValidatorsNode(Func<Task> run)
        {
            var (library, validator) = (Globals.FrostFFIAvailable, Globals.IsFrostValidator);
            FrostKeyShareBinding.ResetForTests();
            try { (Globals.FrostFFIAvailable, Globals.IsFrostValidator) = (true, true); await run(); }
            finally { (Globals.FrostFFIAvailable, Globals.IsFrostValidator) = (library, validator); }
        }

        /// <summary>A record as it lies in the store of a node that ran an earlier build.</summary>
        private static void Lies(FrostValidatorKeyStore record) =>
            DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys").InsertSafe(record);

        private async Task<List<string>> SentToPeersBy(string uid, Func<Task> send)
        {
            await Task.Delay(300); // what was queued before
            _network.Stored.Clear();
            await send();
            return await SharesSentToPeers(uid);
        }

        public static IEnumerable<object[]> WrongBesideRight =>
            from wrongIsOlder in new[] { true, false }
            from underTheCeremony in new[] { "the wrong one", "the right one", "none" }
            from how in new[] { "a share made up with a package that lists it", "one digit of the share" }
            select new object[] { wrongIsOlder, underTheCeremony, how };

        [Theory]
        [MemberData(nameof(WrongBesideRight))]
        public Task A_wrong_share_beside_the_right_one_is_neither_used_nor_sent(bool wrongIsOlder, string underTheCeremony, string how) => AsAValidatorsNode(async () =>
        {
            var key = NewKey().OnChain(TestVaultKey.ProofOf.CompletionHash);
            var ceremony = Guid.NewGuid().ToString();
            var (wrong, right) = (Altered(key, how), key.Share(_me));
            if (underTheCeremony == "the wrong one") wrong.SmartContractUID = ceremony;
            if (underTheCeremony == "the right one") right.SmartContractUID = ceremony;
            foreach (var record in wrongIsOlder ? new[] { wrong, right } : new[] { right, wrong }) Lies(record);
            var share = key.Share(_me).KeyPackage;

            var sentByTheBind = await SentToPeersBy(key.Uid, () => { Assert.Equal(underTheCeremony == "none" ? 0 : 1, FrostKeyShareBinding.BindSessionShares().Bound); return Task.CompletedTask; });
            Assert.DoesNotContain(wrong.KeyPackage, sentByTheBind);
            Assert.Equal((share, key.PubkeyPackage), (FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.PubkeyPackage));
            Assert.True(FrostKeyShareBinding.Report().Ok);

            Assert.Equal(new[] { share }, await SentToPeersBy(key.Uid, () => FrostKeyBackupService.BroadcastAllExistingBackups(_me, Peers)));
            Assert.Equal(new[] { share }, await SentToPeersBy(key.Uid, () => FrostKeyBackupService.RebroadcastOnceAsync()));

            // Both are still there, each as it was.
            Assert.Equal(new[] { wrong.KeyPackage, share }.OrderBy(k => k), FrostValidatorKeyStore.GetAllKeyPackages().Select(r => r.KeyPackage).OrderBy(k => k));
        });

        /// <summary>A wrong record under the vault that spells the group key its own way does not keep the right share out.</summary>
        [Fact]
        public Task The_right_share_joins_a_wrong_one_that_spells_the_key_its_own_way() => AsAValidatorsNode(async () =>
        {
            var key = NewKey().OnChain(TestVaultKey.ProofOf.CompletionHash);
            var wrong = key.ForgedFor(_me);
            wrong.GroupPublicKey = "0x" + key.GroupKey.Substring(2);
            Lies(wrong);
            Lies(key.Share(_me, filedUnder: Guid.NewGuid().ToString()));
            var share = key.Share(_me).KeyPackage;

            Assert.Equal(new[] { share }, await SentToPeersBy(key.Uid, () => { Assert.Equal(1, FrostKeyShareBinding.BindSessionShares().Bound); return Task.CompletedTask; }));
            Assert.Equal(share, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
            Assert.Equal(new[] { share }, await SentToPeersBy(key.Uid, () => FrostKeyBackupService.RebroadcastOnceAsync()));
        });

        /// <summary>A vault whose body names one holder more than its key has does not say which place is whose: a good share is bound as before.</summary>
        [Fact]
        public Task A_good_share_is_bound_to_a_vault_that_names_other_holders_than_its_key_has() => AsAValidatorsNode(() =>
        {
            var key = NewKey();
            key.OnChain(TestVaultKey.ProofOf.CompletionHash, snapshot: key.Holders.Prepend("0AddedByTheVaultsMaker"));
            Lies(key.Share(_me, filedUnder: Guid.NewGuid().ToString()));
            Assert.Equal(1, FrostKeyShareBinding.BindSessionShares().Bound);
            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
            return Task.CompletedTask;
        });

        /// <summary>
        /// A wrong share that is the only one held is not filed under its vault: it is not sent to peers in the place of a good
        /// backup of the vault's, and the good one still counts as missing, so the node gets it by itself and uses it.
        /// </summary>
        [Theory]
        [InlineData("one digit of the share", TestVaultKeyProof.Completion)]
        [InlineData("one digit of the share", TestVaultKeyProof.Attested)]
        [InlineData("a share made up with a package that lists it", TestVaultKeyProof.Attested)]
        public Task A_wrong_share_alone_is_not_bound_and_the_right_one_is_still_got_from_peers(string how, TestVaultKeyProof proof) => AsAValidatorsNode(async () =>
        {
            var key = NewKey().OnChain(proof == TestVaultKeyProof.Attested ? TestVaultKey.ProofOf.AttestedHash : TestVaultKey.ProofOf.CompletionHash);
            var wrong = Altered(key, how);
            wrong.SmartContractUID = Guid.NewGuid().ToString();
            Lies(wrong);
            var sentByTheBind = await SentToPeersBy(key.Uid, () =>
            {
                var bound = FrostKeyShareBinding.BindSessionShares();
                Assert.Equal((0, 1), (bound.Bound, bound.Failed));
                return Task.CompletedTask;
            });
            Assert.Empty(sentByTheBind);
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me));
            Assert.Equal(wrong.KeyPackage, Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages()).KeyPackage); // kept

            var good = CopyOf(key.Share(_me));
            PeersReturn(good, good, good, good);
            Assert.Equal(1, await Recover(operatorRoute: false, onlyMissing: true));
            Assert.Equal(1, FrostKeyShareBinding.BindSessionShares().Bound); // now it joins the right one, which stays the one used
            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
        });
        public enum TestVaultKeyProof { Completion, Attested }

        /// <summary>
        /// Where it cannot be told which share is right, nothing changes: a share is bound, the older of two is used and both are
        /// sent. That is so when the chain has no hash of the key's public package, and when the FROST library is not up.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task A_share_that_cannot_be_judged_is_bound_used_and_sent_as_before(bool chainHasTheHash) => AsAValidatorsNode(async () =>
        {
            Globals.FrostFFIAvailable = !chainHasTheHash;
            var key = NewKey().OnChain(TestVaultKey.ProofOf.CompletionHash, chainHasTheHash ? null : TestVaultKey.HashOf("another"));
            var held = Altered(key, "one digit of the share");
            held.SmartContractUID = Guid.NewGuid().ToString();
            Lies(held);
            Assert.Equal(1, FrostKeyShareBinding.BindSessionShares().Bound);
            Assert.Equal(held.KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
            if (chainHasTheHash) return;

            Lies(key.Share(_me));
            Assert.Equal(held.KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
            var sent = await SentToPeersBy(key.Uid, () => FrostKeyBackupService.RebroadcastOnceAsync());
            Assert.Equal(new[] { held.KeyPackage, key.Share(_me).KeyPackage }.OrderBy(k => k), sent.OrderBy(k => k));
        });

        /// <summary>
        /// A checked share that the key store does not take is not restored, and is said to be so: the recovery that runs by itself
        /// asks again, and the operator is told. Before, it was in the error log only.
        /// </summary>
        [Fact]
        public async Task A_checked_share_that_cannot_be_saved_counts_as_not_restored()
        {
            var key = NewKey().OnChain();
            var nameless = key.ForgedFor(_me);
            nameless.GroupPublicKey = ""; // holds a key nobody can name: never written over
            Lies(nameless);
            var good = CopyOf(key.Share(_me));
            PeersReturn(good, good, good, good);

            var result = await FrostKeyBackupService.RecoverKeysFromPeers(_me, Peers);

            Assert.Empty(result.RestoredContracts);
            Assert.Equal(new[] { key.Uid }, result.Unconfirmed);
            Assert.Equal(nameless.KeyPackage, Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages()).KeyPackage);
        }

        /// <summary>Has the database fail the next write that gives a record this field of <paramref name="of"/>'s, as a disk that is full does, until the index is dropped.</summary>
        private static LiteDB.ILiteCollection<FrostValidatorKeyStore> FailWritesOf(string field, FrostValidatorKeyStore of)
        {
            of.ValidatorAddress = Others[0];
            Lies(of);
            var records = DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys");
            records.EnsureIndex("only_one", "$." + field, unique: true);
            return records;
        }

        /// <summary>
        /// The same when the store takes the share and the database fails to write it, new or in the place of a wrong one: the share
        /// is not said to be restored, and the next recovery gets it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_checked_share_whose_write_fails_counts_as_not_restored(bool holdsAWrongOne)
        {
            var key = NewKey().OnChain();
            var wrong = key.ForgedFor(_me);
            if (holdsAWrongOne) Lies(wrong);
            var records = FailWritesOf(nameof(FrostValidatorKeyStore.KeyPackage), key.Share(_me, filedUnder: "elsewhere"));
            var good = CopyOf(key.Share(_me));
            PeersReturn(good, good, good, good);

            var result = await FrostKeyBackupService.RecoverKeysFromPeers(_me, Peers);

            Assert.Empty(result.RestoredContracts);
            Assert.Equal(new[] { key.Uid }, result.Unconfirmed);
            Assert.Equal(holdsAWrongOne ? wrong.KeyPackage : null, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)?.KeyPackage);
            Assert.Empty(await SharesSentToPeers(key.Uid));

            records.DropIndex("only_one");
            Assert.Equal(new[] { key.Uid }, (await FrostKeyBackupService.RecoverKeysFromPeers(_me, Peers)).RestoredContracts);
            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
        }

        /// <summary>A share whose new id the database fails to write is not said to be bound to its vault, nor sent as the vault's; it is bound the next time.</summary>
        [Fact]
        public Task A_share_whose_binding_is_not_written_counts_as_not_bound() => AsAValidatorsNode(async () =>
        {
            var key = NewKey().OnChain(TestVaultKey.ProofOf.CompletionHash);
            var ceremony = Guid.NewGuid().ToString();
            Lies(key.Share(_me, filedUnder: ceremony));
            var records = FailWritesOf(nameof(FrostValidatorKeyStore.SmartContractUID), key.Share(_me));

            Assert.Empty(await SentToPeersBy(key.Uid, () =>
            {
                var result = FrostKeyShareBinding.BindSessionShares();
                Assert.Equal((0, 1), (result.Bound, result.Failed));
                return Task.CompletedTask;
            }));
            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(ceremony, _me)!.KeyPackage);

            records.DropIndex("only_one");
            Assert.Equal(1, FrostKeyShareBinding.BindSessionShares().Bound);
            Assert.Equal(key.Share(_me).KeyPackage, FrostValidatorKeyStore.GetKeyPackage(key.Uid, _me)!.KeyPackage);
        });
    }
}
