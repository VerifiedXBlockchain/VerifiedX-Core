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

        /// <summary>A withdrawal of the vault as a raw caller announces it to the node, and the transaction that brings it into a block.</summary>
        private (VBTCWithdrawalRawPayload Payload, VerifiedXCore.Models.Transaction Mined) Announced(string destination)
        {
            var state = new VerifiedXCore.Models.SmartContractStateTrei { SmartContractUID = Vault, ContractData = VbtcTestContracts.PlainNftContractData, MinterAddress = Minter.Address, OwnerAddress = Minter.Address, Nonce = 0 };
            VaultLedgerStore.Append(state, new VerifiedXCore.Models.SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = Minter.Address, Amount = 1M });
            VerifiedXCore.Models.SmartContractStateTrei.SaveSmartContract(state);
            var (now, unique) = (VerifiedXCore.Utilities.TimeUtil.GetTime(), Guid.NewGuid().ToString("N"));
            var payload = new VBTCWithdrawalRawPayload { VFXAddress = Minter.Address, BTCAddress = destination, SmartContractUID = Vault, Amount = 0.25M, FeeRate = 10, Timestamp = now, UniqueId = unique };
            payload.VFXSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{payload.VFXAddress}{payload.BTCAddress}{payload.SmartContractUID}{payload.Amount}{payload.FeeRate}{payload.Timestamp}{payload.UniqueId}", Minter.Key, Minter.Pub);
            var mined = new VerifiedXCore.Models.Transaction
            {
                Hash = "mined-request", FromAddress = Minter.Address, ToAddress = Minter.Address, Height = 300, Timestamp = now + 5, TransactionType = VerifiedXCore.Models.TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = Vault, payload.BTCAddress, payload.Amount, payload.FeeRate, UniqueId = unique }),
            };
            return (payload, mined);
        }

        [Fact]
        public void AWithdrawalOnAnOlderRecord_LeavesTheWalletFieldsSavedMeanwhile()
        {
            var made = CreateLocalVault();
            made.DKGProof = "earlier proof";
            Assert.True(VBTCContractV2.GetDb().Update(made));
            var (_, mined) = Announced("bcrt1announced");
            VBTCContractV2.BeforeNoteWrittenForTests = uid =>
            {
                var scanned = VBTCContractV2.GetContract(uid)!;
                scanned.Balance = 3M;
                VBTCContractV2.SaveScannedBalance(scanned);
                VBTCController.RecordCreationTx(uid, "creation", 123);
            };
            try { VerifiedXCore.Data.StateData.ApplyWithdrawalRequest(mined); }
            finally { VBTCContractV2.BeforeNoteWrittenForTests = null; }

            var saved = VBTCContractV2.GetContract(Vault)!;
            Assert.Equal("mined-request", saved.ActiveWithdrawalRequestHash);
            Assert.Equal(3M, saved.Balance);
            Assert.Equal("creation", saved.CreateTxHash);
            Assert.Equal(123L, saved.CreateTxTimestamp);
        }

        /// <summary>
        /// A block notes a withdrawal in the wallet's record while another part of the node writes the vault's owner and its balance: the block
        /// writes what is the withdrawal's, and both of the others stay.
        /// </summary>
        [Fact]
        public void ABlocksNoteOfAWithdrawal_LeavesAnOwnerAndABalanceWrittenMeanwhile()
        {
            var vaults = VBTCContractV2.GetDb();
            var made = CreateLocalVault();
            made.WithdrawalHistory = new() { new VBTCWithdrawalHistory { RequestHash = "an earlier one", Amount = 0.1M } };
            Assert.True(vaults.Update(made));
            var (payload, mined) = Announced("bcrt1announced");
            var written = 0;
            VBTCContractV2.BeforeNoteWrittenForTests = uid =>
            {
                Assert.Equal(Vault, uid);
                written++;
                Assert.True(VBTCContractV2.SetOwner(Vault, "after"));
                var scanned = VBTCContractV2.GetContract(Vault)!;
                scanned.Balance = 3M;
                VBTCContractV2.SaveScannedBalance(scanned);
            };
            try { VerifiedXCore.Data.StateData.ApplyWithdrawalRequest(mined); }
            finally { VBTCContractV2.BeforeNoteWrittenForTests = null; }

            Assert.Equal(1, written);
            var record = VBTCContractV2.GetContract(Vault)!;
            Assert.Equal(("after", 3M), (record.OwnerAddress, record.Balance));
            Assert.Equal((VBTCWithdrawalStatus.Requested, "mined-request", 0.25M, "bcrt1announced", 10, payload.Timestamp + 5),
                (record.WithdrawalStatus, record.ActiveWithdrawalRequestHash!, record.ActiveWithdrawalAmount!.Value, record.ActiveWithdrawalBTCDestination!, record.ActiveWithdrawalFeeRate, record.ActiveWithdrawalRequestTime));
            Assert.Equal(("an earlier one", 0.1M), (Assert.Single(record.WithdrawalHistory).RequestHash, record.WithdrawalHistory[0].Amount));
        }

        /// <summary>The wallet's record of the vault, which only shows a withdrawal, can't be read: a raw withdrawal is registered all the same.</summary>
        [Fact]
        public async Task AnAnnouncedWithdrawal_IsRegistered_WhenTheWalletsRecordCannotBeRead()
        {
            var made = CreateLocalVault();
            StoreBufferPoolTests.Misshape(VerifiedXCore.Data.DbContext.DB_vBTC, VerifiedXCore.Data.DbContext.RSRV_VBTC_V2_CONTRACTS, made.Id, nameof(VBTCContractV2.ProofBlockHeight));
            Assert.ThrowsAny<Exception>(() => VBTCContractV2.GetContract(Vault));
            var (payload, _) = Announced("bcrt1announced");

            var answer = Newtonsoft.Json.Linq.JObject.Parse(await new VBTCController().RequestWithdrawalRaw(payload));

            Assert.True((bool)answer["Success"]!, answer.ToString());
            Assert.Equal(0.25M, VBTCWithdrawalRequest.GetByUniqueId(Minter.Address, payload.UniqueId, Vault)!.Amount);
        }

        /// <summary>
        /// A withdrawal announced to this node by a raw caller: its vault record names the announced request, until the block with it is
        /// applied. When that block comes while the announcement is still being recorded, the record keeps the mined request.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnAnnouncedWithdrawal_LeavesTheMinedRequestInTheRecord(bool minedMeanwhile)
        {
            const string destination = "bcrt1announced";
            CreateLocalVault();
            var (payload, mined) = Announced(destination);
            var (now, unique) = (payload.Timestamp, payload.UniqueId);
            var applied = false;
            Newtonsoft.Json.Linq.JObject answer;
            if (minedMeanwhile)
                VBTCService.BeforeRecordWriteForTests = _ =>
                {
                    Assert.True(string.IsNullOrEmpty(VBTCWithdrawalRequest.GetByUniqueId(Minter.Address, unique, Vault)!.TransactionHash)); // announced, not mined
                    applied = true;
                    VerifiedXCore.Data.StateData.ApplyWithdrawalRequest(mined);
                };
            try { answer = Newtonsoft.Json.Linq.JObject.Parse(await new VBTCController().RequestWithdrawalRaw(payload)); }
            finally { VBTCService.BeforeRecordWriteForTests = null; }
            Assert.True((bool)answer["Success"]!, answer.ToString());
            Assert.Equal(minedMeanwhile, applied);
            if (!minedMeanwhile)
            {
                var announced = VBTCContractV2.GetContract(Vault)!;
                Assert.Equal((VBTCWithdrawalStatus.Requested, (string)answer["RequestHash"]!, 0.25M, destination),
                    (announced.WithdrawalStatus, announced.ActiveWithdrawalRequestHash!, announced.ActiveWithdrawalAmount!.Value, announced.ActiveWithdrawalBTCDestination!));
                VerifiedXCore.Data.StateData.ApplyWithdrawalRequest(mined);
            }

            var record = VBTCContractV2.GetContract(Vault)!;
            Assert.Equal((VBTCWithdrawalStatus.Requested, "mined-request", 0.25M, destination, 10, now + 5),
                (record.WithdrawalStatus, record.ActiveWithdrawalRequestHash!, record.ActiveWithdrawalAmount!.Value, record.ActiveWithdrawalBTCDestination!, record.ActiveWithdrawalFeeRate, record.ActiveWithdrawalRequestTime));
            Assert.Equal((2M, "before", Deposit), (record.Balance, record.OwnerAddress, record.DepositAddress));
            Assert.Equal("mined-request", VBTCWithdrawalRequest.GetByUniqueId(Minter.Address, unique, Vault)!.TransactionHash);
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
