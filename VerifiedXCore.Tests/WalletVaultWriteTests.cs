using System;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    [Collection("DbContextSequential")]
    public class WalletVaultWriteTests : BtcAttestTestBase
    {
        public WalletVaultWriteTests() : base(realMainnetRules: false) { }

        private const string Vault = "wallet-vault:1778560000";
        private const string Deposit = "watched-deposit";

        private static VBTCContractV2 CreateLocalVault()
        {
            var vaults = VBTCContractV2.GetDb();
            var id = vaults.Insert(new VBTCContractV2
            {
                SmartContractUID = Vault, OwnerAddress = "before", Balance = 2M,
                DepositAddress = Deposit, RequiredThreshold = 3, FrostGroupPublicKey = "group"
            });
            return vaults.FindById(id);
        }

        private static VBTCContractV2 ReadBeforeTransfer()
        {
            var read = CreateLocalVault();
            Transfer();
            return read;
        }

        private static void Transfer()
        {
            var vaults = VBTCContractV2.GetDb();
            var transferred = VBTCContractV2.GetContract(Vault)!;
            transferred.OwnerAddress = "after";
            transferred.WithdrawalStatus = VBTCWithdrawalStatus.Requested;
            transferred.ActiveWithdrawalRequestHash = "request";
            transferred.ActiveWithdrawalAmount = 0.25M;
            transferred.ActiveWithdrawalBTCDestination = "destination";
            transferred.ActiveWithdrawalFeeRate = 11;
            transferred.ActiveWithdrawalRequestTime = 12345;
            transferred.WithdrawalRequestBlock = 202;
            transferred.RequiredThreshold = 7;
            Assert.True(vaults.Update(transferred));
        }

        private static VBTCContractV2 ReadAfterWrite()
        {
            var now = VBTCContractV2.GetContract(Vault)!;
            Assert.Equal("after", now.OwnerAddress);
            Assert.Equal(VBTCWithdrawalStatus.Requested, now.WithdrawalStatus);
            Assert.Equal("request", now.ActiveWithdrawalRequestHash);
            Assert.Equal(0.25M, now.ActiveWithdrawalAmount);
            Assert.Equal("destination", now.ActiveWithdrawalBTCDestination);
            Assert.Equal(11, now.ActiveWithdrawalFeeRate);
            Assert.Equal(12345, now.ActiveWithdrawalRequestTime);
            Assert.Equal(202L, now.WithdrawalRequestBlock);
            Assert.Equal(7, now.RequiredThreshold);
            return now;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABalanceReadBeforeATransfer_SavesOnlyTheBalance(bool display)
        {
            var read = ReadBeforeTransfer();
            BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Insert(new VaultDepositScriptRow
            {
                ScriptHex = "5120" + new string('a', 64), SmartContractUID = Vault, DepositAddress = Deposit, Generation = 0
            });
            Assert.True(BtcAttestBalance.IsAttestedVault(Vault));
            if (display)
                Assert.Equal((0M, false), await VBTCService.GetDepositBalanceForDisplay(Deposit, read, Vault));
            else
                Assert.Equal(0M, await VBTCService.ScanSingleContractBalance(read));
            Assert.Equal(0M, ReadAfterWrite().Balance);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATransferDuringTheBalanceLookup_PreservesTheCurrentRecord(bool display)
        {
            var local = CreateLocalVault();
            Assert.False(BtcAttestBalance.IsAttestedVault(Vault));
            if (display)
            {
                using var server = new FakeElectrum(("balance", true, 1M));
                var reply = DepositBalanceLookup.QueryServer;
                DepositBalanceLookup.QueryServer = async (source, address) =>
                {
                    await Task.Yield();
                    Transfer();
                    return await reply(source, address);
                };
                Assert.Equal((1M, false), await VBTCService.GetDepositBalanceForDisplay(Deposit, local, Vault));
                Assert.Single(server.Asked);
            }
            else
            {
                var balance = await VBTCService.ScanSingleContractBalance(local, async address =>
                {
                    await Task.Yield();
                    Transfer();
                    return UtxoLookupResult.ConfirmedEmpty(2);
                });
                Assert.Equal(0M, balance);
            }
            Assert.Equal(display ? 1M : 0M, ReadAfterWrite().Balance);
        }

        [Theory]
        [InlineData("activity")]
        [InlineData("companion")]
        [InlineData("package")]
        [InlineData("creation")]
        public void ALocalWriteAfterATransfer_KeepsTheOwnerAndTheNewRequest(string field)
        {
            var read = CreateLocalVault();
            var prior = VBTCService.BeforeRecordWriteForTests;
            try
            {
                // The creation and package writers fetch their own record. Activity and
                // companion selection finish with the record the caller has already read.
                VBTCService.BeforeRecordWriteForTests = uid => { if (uid == Vault) Transfer(); };
                switch (field)
                {
                    case "activity":
                        Transfer();
                        VBTCService.RecordValidatorActivity(read, 250);
                        Assert.Equal(250, ReadAfterWrite().LastValidatorActivityBlock);
                        break;
                    case "companion":
                        Transfer();
                        S3CAutoBridgeService.MarkTaken(read);
                        // It was judged by the owner before the transfer, so the new owner's record is not marked.
                        Assert.False(ReadAfterWrite().TakenByAnotherVault);
                        break;
                    case "package":
                        FrostMPCService.CacheInitialPublicPackage(Vault, "public package");
                        Assert.Equal("public package", ReadAfterWrite().FrostPubkeyPackage);
                        break;
                    case "creation":
                        VBTCController.RecordCreationTx(Vault, "creation", 123);
                        var now = ReadAfterWrite();
                        Assert.Equal("creation", now.CreateTxHash);
                        Assert.Equal(123L, now.CreateTxTimestamp);
                        break;
                    default: throw new ArgumentOutOfRangeException(nameof(field));
                }
                Assert.Equal(2M, ReadAfterWrite().Balance);
            }
            finally { VBTCService.BeforeRecordWriteForTests = prior; }
        }

        [Fact]
        public void AWriteForAReplacedRecord_DoesNotChangeItsReplacement()
        {
            var read = ReadBeforeTransfer();
            var vaults = VBTCContractV2.GetDb();
            var now = ReadAfterWrite();
            now.SmartContractUID = "replacement:1778560001";
            now.OwnerAddress = read.OwnerAddress; // the UID alone tells the two apart
            Assert.True(vaults.Update(now));
            read.TakenByAnotherVault = true;
            VBTCContractV2.SaveCompanionTaken(read);
            Assert.False(vaults.FindById(now.Id).TakenByAnotherVault);
            Assert.Null(VBTCContractV2.GetContract(Vault));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ADelayedCompletion_LeavesALaterStepOrAnotherRequestInPlace(bool changedRequest)
        {
            ReadBeforeTransfer();
            var earlier = ReadAfterWrite();
            var current = ReadAfterWrite();
            if (changedRequest) current.ActiveWithdrawalRequestHash = "later";
            else current.WithdrawalStatus = VBTCWithdrawalStatus.Pending_BTC;
            Assert.True(VBTCContractV2.GetDb().Update(current));

            VBTCContractV2.SaveWithdrawalStatus(earlier, VBTCWithdrawalStatus.Completed);

            var persisted = VBTCContractV2.GetContract(Vault)!;
            Assert.Equal(current.WithdrawalStatus, persisted.WithdrawalStatus);
            Assert.Equal(current.ActiveWithdrawalRequestHash, persisted.ActiveWithdrawalRequestHash);
            Assert.Equal(0.25M, persisted.ActiveWithdrawalAmount);
            Assert.Equal("after", persisted.OwnerAddress);
        }

        [Fact]
        public void ALocalRequestChangesItsOwnFields_AndLeavesTheWalletRecordInPlace()
        {
            ReadBeforeTransfer();
            VBTCContractV2.UpdateWithdrawalStatus(Vault, VBTCWithdrawalStatus.Pending_BTC);
            var pending = VBTCContractV2.GetContract(Vault)!;
            Assert.Equal(VBTCWithdrawalStatus.Pending_BTC, pending.WithdrawalStatus);
            Assert.Equal("request", pending.ActiveWithdrawalRequestHash);
            Assert.Equal(0.25M, pending.ActiveWithdrawalAmount);
            VBTCContractV2.UpdateWithdrawalStatus(Vault, VBTCWithdrawalStatus.Completed);
            var done = VBTCContractV2.GetContract(Vault)!;
            Assert.Equal(VBTCWithdrawalStatus.Completed, done.WithdrawalStatus);
            Assert.Null(done.ActiveWithdrawalRequestHash);
            Assert.Null(done.ActiveWithdrawalAmount);
            Assert.Null(done.ActiveWithdrawalBTCDestination);
            Assert.Null(done.WithdrawalRequestBlock);
            VBTCContractV2.UpdateWithdrawalStatus(Vault, VBTCWithdrawalStatus.Requested, "next", 0.5M, "request2", 303);
            var next = VBTCContractV2.GetContract(Vault)!;
            Assert.Equal("after", next.OwnerAddress);
            Assert.Equal(2M, next.Balance);
            Assert.Equal(7, next.RequiredThreshold);
            Assert.Equal(VBTCWithdrawalStatus.Requested, next.WithdrawalStatus);
            Assert.Equal("request2", next.ActiveWithdrawalRequestHash);
            Assert.Equal(0.5M, next.ActiveWithdrawalAmount);
            Assert.Equal("next", next.ActiveWithdrawalBTCDestination);
            Assert.Equal(303L, next.WithdrawalRequestBlock);
        }
    }
}
