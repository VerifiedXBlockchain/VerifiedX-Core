using System;
using System.IO;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A share is recorded under the UID its signing was started with: the vault's for coins of its first key, a later
    /// key's own for coins of that key. Before giving a share, a validator looks for an earlier transaction of the same
    /// payment, and it read only the records under the UID it was asked with: a transaction signed under one key of a
    /// vault did not stop another for the same payment under its next key. A vault's payment is now one payment under
    /// every UID of the vault. A signing start also names its vault or key exactly as the chain records it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostSigningAcrossVaultKeysTests : IDisposable
    {
        private const string Vault = "aa11bb22cc33:1700000001";
        private const string SecondKey = "dd44ee55ff66:1700000002";
        private const string OtherVault = "0123456789ab:1700000003";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public FrostSigningAcrossVaultKeysTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"across_keys_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            var keys = BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts);
            keys.Insert(new VaultDepositScriptRow { SmartContractUID = Vault, ScriptHex = "5120" + new string('a', 64), Generation = 0 });
            keys.Insert(new VaultDepositScriptRow { SmartContractUID = Vault, KeyUID = SecondKey, ScriptHex = "5120" + new string('b', 64), Generation = 1, DepositAddress = "address-of-the-second-key" });
            keys.Insert(new VaultDepositScriptRow { SmartContractUID = OtherVault, ScriptHex = "5120" + new string('c', 64), Generation = 0 });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Signed(string uid, string payment, string txid) =>
            Assert.True(FrostSignedWithdrawalEvidence.Record(uid, payment, txid, new[] { txid + ":0" }));

        [Fact]
        public void ATransactionSignedUnderOneKeyOfAVault_IsFoundForThePaymentUnderItsOtherKey()
        {
            Signed(Vault, "request-1", "t1");      // signed for coins of the first key
            Signed(SecondKey, "request-2", "t2");  // signed for coins of the second

            Assert.Equal(new[] { "t1" }, FrostSignedWithdrawalEvidence.ForPayment(SecondKey, "request-1", throwIfUnreadable: true).Select(e => e.BtcTxId));
            Assert.Equal(new[] { "t2" }, FrostSignedWithdrawalEvidence.ForPayment(Vault, "request-2", throwIfUnreadable: true).Select(e => e.BtcTxId));
            // Under the UID it was signed with, each is found once, as before.
            Assert.Equal(new[] { "t1" }, FrostSignedWithdrawalEvidence.ForPayment(Vault, "request-1", throwIfUnreadable: true).Select(e => e.BtcTxId));
            Assert.Equal(new[] { "t2" }, FrostSignedWithdrawalEvidence.ForPayment(SecondKey, "request-2", throwIfUnreadable: true).Select(e => e.BtcTxId));
            // Another vault's payment of the same reference is not this vault's.
            Assert.Empty(FrostSignedWithdrawalEvidence.ForPayment(OtherVault, "request-1", throwIfUnreadable: true));
            Signed(OtherVault, "request-1", "t9");
            Assert.Equal(new[] { "t1" }, FrostSignedWithdrawalEvidence.ForPayment(SecondKey, "request-1", throwIfUnreadable: true).Select(e => e.BtcTxId));
        }

        [Fact]
        public async System.Threading.Tasks.Task AShareIsNotGivenUnderAVaultsNextKey_ForAPaymentSignedUnderItsFirst()
        {
            Signed(Vault, "request-1", new string('1', 64));

            // Another transaction for the payment, asked for under the vault's next key: the earlier one may still pay.
            var (ok, reason) = await FrostStartup.CheckPriorSignedTransactionAsync(SecondKey, "request-1", new string('2', 64));

            Assert.False(ok, reason);
        }

        /// <summary>
        /// A key the chain made and then dropped again (a rewind past the re-key) is no longer among the vault's keys.
        /// A transaction signed under it is still found for the payment when it is asked for under the vault's UID.
        /// </summary>
        [Fact]
        public void ATransactionSignedUnderAKeyTheChainHasDroppedSince_IsStillFoundForItsVaultsPayment()
        {
            Signed(SecondKey, "request-3", "t3");
            var keys = BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts);
            Assert.Equal(1, keys.DeleteMany(k => k.KeyUID == SecondKey));
            Assert.Null(BtcVaultKeys.KeyRow(SecondKey) is { } row && row.KeyUID == SecondKey ? row : null);

            Assert.Equal(new[] { "t3" }, FrostSignedWithdrawalEvidence.ForPayment(Vault, "request-3", throwIfUnreadable: true).Select(e => e.BtcTxId));
            Assert.Empty(FrostSignedWithdrawalEvidence.ForPayment(OtherVault, "request-3", throwIfUnreadable: true));
        }

        /// <summary>Whether a recorded transaction can still pay is asked of the key its coins were held under, whichever key the new one is asked with.</summary>
        [Fact]
        public void ARecordedTransactionsCoins_AreLookedForAtTheKeyItWasSignedUnder()
        {
            Signed(SecondKey, "request-2", "t2");
            var record = Assert.Single(FrostSignedWithdrawalEvidence.ForPayment(Vault, "request-2", throwIfUnreadable: true));

            Assert.Equal("address-of-the-second-key", FrostStartup.DepositAddressOfRecord(Vault, record));
            Assert.Equal("address-of-the-second-key", FrostStartup.DepositAddressOfRecord(SecondKey, record));
        }

        [Theory]
        [InlineData(Vault, true)]
        [InlineData(SecondKey, true)]
        [InlineData("AA11BB22CC33:1700000001", false)]
        [InlineData("aa11bb22cc33:1700000001‍", false)]
        [InlineData("DD44EE55FF66:1700000002", false)]
        [InlineData("a-uid-nothing-is-recorded-under", true)] // the rules that follow refuse it
        public void ASigningStartNamesItsVaultOrKeyAsTheChainRecordsIt(string uid, bool asRecorded)
        {
            Assert.Equal(asRecorded, FrostSigningAuthorization.IsUidAsRecorded(uid));
        }
    }
}
