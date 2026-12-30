using System;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// S3C AutoBridge sends the owner's Bitcoin only to a companion vault its owner created: the vault on chain under the
    /// companion's UID must have the requester as its owner and the group key of the wallet's own key ceremony. Any other
    /// vault under that UID is never used, and the wallet's record of the companion is marked so it is never adopted again.
    /// The deposit-address route refuses the same mismatch.
    /// </summary>
    [Collection("DbContextSequential")]
    public class S3C_AutoBridgeCompanionOwnerTests : IDisposable
    {
        private const string Requester = "xRequester";
        private const string S3C = "s3c:1";
        private const string Companion = "7b7b7b7b7b7b7b7b7b7b7b7b7b7b7b7b:1790800000";
        private const string Deposit = "bc1pownerscompanion000000000000000000000000000000000000000000";
        private const string ForeignDeposit = "bc1panothervault0000000000000000000000000000000000000000000000";
        private static readonly string OwnKey = "02" + new string('a', 64);
        private static readonly string OtherKey = "02" + new string('b', 64);
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;

        public S3C_AutoBridgeCompanionOwnerTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"s3cab_owner_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            // What the wallet holds right after CreateVBTCContract for the companion: its own ceremony's address and key,
            // and a creation sent a moment ago that is not mined yet.
            VBTCContractV2.SaveContract(new VBTCContractV2
            {
                SmartContractUID = Companion, OwnerAddress = Requester, DepositAddress = Deposit, FrostGroupPublicKey = OwnKey,
                LinkedContractUID = S3C, CreateTxHash = "createtx", CreateTxTimestamp = TimeUtil.GetTime() - 100,
            });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>A vault mined under the companion's UID with the given owner and key.</summary>
        private static void OnChain(string owner, string key, string deposit) => SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
        {
            SmartContractUID = Companion, ContractData = VbtcTestContracts.VaultContractData(Companion, owner, deposit, groupKey: key),
            MinterAddress = owner, OwnerAddress = owner,
        });

        private static bool Marked => VBTCContractV2.GetContract(Companion)!.TakenByAnotherVault;

        public static TheoryData<string, string> NotTheOwnersVault => new()
        {
            { "xSomeoneElse", "02" + new string('b', 64) },   // another sender's ceremony
            { "xSomeoneElse", "02" + new string('a', 64) },   // another sender, the owner's key
            { Requester, "02" + new string('b', 64) },        // the owner, another key
        };

        [Theory]
        [MemberData(nameof(NotTheOwnersVault))]
        public async Task AVaultThatIsNotTheOwnersUnderTheCompanionUid_GetsNoBitcoin_AndTheRecordIsMarked(string owner, string key)
        {
            OnChain(owner, key, ForeignDeposit);

            var started = S3CAutoBridgeService.StartAutoBridge(S3C, Requester, 0.001M, "0x0000000000000000000000000000000000000001");
            S3CAutoBridgeState? state = null;
            for (var i = 0; i < 100; i++)
            {
                state = S3CAutoBridgeService.GetStatus(started.OrchestrationId);
                if (state?.Status is S3CAutoBridgeStatus.Abandoned or S3CAutoBridgeStatus.Failed or S3CAutoBridgeStatus.Completed) break;
                await Task.Delay(100);
            }

            Assert.Equal(S3CAutoBridgeStatus.Abandoned, state!.Status);
            Assert.Contains("not the one this wallet created", state.Error);
            Assert.NotEqual(ForeignDeposit, state.PublicDepositAddress);
            Assert.True(Marked);
            // Never adopted again, and its address is never given out.
            Assert.Null(S3CAutoBridgeService.DiscoverCompanion(Requester, S3C));
            Assert.Null(await S3CAutoBridgeService.WaitForCompanionOnChain(Companion, 0, 1, Requester));
        }

        [Fact]
        public async Task TheOwnersOwnCompanion_IsUsed()
        {
            OnChain(Requester, OwnKey, Deposit);

            Assert.Equal(Companion, S3CAutoBridgeService.DiscoverCompanion(Requester, S3C, out var taken)?.SmartContractUID);
            Assert.Null(taken);
            Assert.Equal(Deposit, await S3CAutoBridgeService.WaitForCompanionOnChain(Companion, 0, 1, Requester));
            Assert.False(Marked);
        }

        [Fact]
        public void DiscoveryDuringATransfer_LeavesTheCompanionUsableByTheNewOwner()
        {
            const string newOwner = "xNewOwner";
            OnChain(newOwner, OwnKey, Deposit);
            Assert.Null(S3CAutoBridgeService.DiscoverCompanion(Requester, S3C));
            Assert.True(Marked);
            Assert.True(VBTCContractV2.SetOwner(Companion, newOwner));
            Assert.False(Marked);
            Assert.Equal(Companion, S3CAutoBridgeService.DiscoverCompanion(newOwner, S3C)?.SmartContractUID);
        }

        /// <summary>
        /// The requester transferred the companion to another address of this wallet while its bridge waited for it: no Bitcoin goes there for
        /// the requester any more, and the new owner's record is not marked, so the new owner can use it.
        /// </summary>
        [Fact]
        public async Task ACompanionTransferredMeanwhile_GetsNoBitcoin_AndStaysItsNewOwnersToUse()
        {
            const string newOwner = "xNewOwner";
            OnChain(newOwner, OwnKey, Deposit);
            var record = VBTCContractV2.GetContract(Companion)!;
            record.OwnerAddress = newOwner;
            Assert.True(VBTCContractV2.GetDb().Update(record));

            Assert.Null(await S3CAutoBridgeService.WaitForCompanionOnChain(Companion, 0, 1, Requester));

            Assert.False(Marked);
            Assert.Equal(Companion, S3CAutoBridgeService.DiscoverCompanion(newOwner, S3C)?.SmartContractUID);
        }

        [Fact]
        public async Task APendingCompanion_ThenAnotherVaultMinedUnderItsUid_IsNotAdopted()
        {
            // The creation is not mined yet: the record is waited for, as a retry must not make a duplicate.
            Assert.Equal(Companion, S3CAutoBridgeService.DiscoverCompanion(Requester, S3C)?.SmartContractUID);

            var wait = S3CAutoBridgeService.WaitForCompanionOnChain(Companion, 20, 1, Requester);
            await Task.Delay(1500);
            OnChain("xSomeoneElse", OtherKey, ForeignDeposit);
            var finished = await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(8)));

            Assert.Same(wait, finished);                      // it stops at once, it does not wait out the window
            Assert.Null(await wait);
            Assert.True(Marked);
            Assert.Null(S3CAutoBridgeService.DiscoverCompanion(Requester, S3C));
        }

        [Fact]
        public async Task TheDepositAddressRoute_RefusesAVaultThatIsNotTheWalletsOrNotTheExpectedOwners()
        {
            var api = new VBTCController();
            OnChain("xSomeoneElse", OtherKey, ForeignDeposit);

            var refused = JObject.Parse(await api.GetMPCDepositAddress(Companion));
            Assert.False((bool)refused["Success"]!);
            Assert.True((bool)refused["NotTheExpectedVault"]!);
            Assert.Null(refused["DepositAddress"]);

            // A node with no record of its own is refused when the caller names the owner it expects, and answers when it does not.
            VBTCContractV2.DeleteContract(Companion);
            Assert.True((bool)JObject.Parse(await api.GetMPCDepositAddress(Companion, Requester))["NotTheExpectedVault"]!);
            // Unchecked, the answer says so and names the owner, so a client depositing for someone can compare it.
            var unchecked_ = JObject.Parse(await api.GetMPCDepositAddress(Companion));
            Assert.Equal(ForeignDeposit, (string)unchecked_["DepositAddress"]!);
            Assert.False((bool)unchecked_["OwnerChecked"]!);
            Assert.Equal("xSomeoneElse", (string)unchecked_["OwnerAddress"]!);
            var checked_ = JObject.Parse(await api.GetMPCDepositAddress(Companion, "xSomeoneElse"));
            Assert.Equal(ForeignDeposit, (string)checked_["DepositAddress"]!);
            Assert.True((bool)checked_["OwnerChecked"]!);
        }

        [Fact]
        public async Task TheDepositAddressRoute_AnswersAHolderWhoseRecordNamesTheMinter_AfterTheVaultChangedHands()
        {
            // A holder's record (written when vBTC of the vault arrives) names the minter and the vault's key, not a creation.
            var api = new VBTCController();
            VBTCContractV2.DeleteContract(Companion);
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = Companion, OwnerAddress = "xMinter", DepositAddress = Deposit, FrostGroupPublicKey = OwnKey });
            OnChain("xNewOwner", OwnKey, Deposit);

            var holder = JObject.Parse(await api.GetMPCDepositAddress(Companion));
            Assert.Equal(Deposit, (string)holder["DepositAddress"]!);
            Assert.False((bool)holder["OwnerChecked"]!);                         // the owner was not compared
            Assert.Equal("xNewOwner", (string)holder["OwnerAddress"]!);
            // The key is still checked for such a record.
            const string other = "6c6c6c6c6c6c6c6c6c6c6c6c6c6c6c6c:1790800000";
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = other, OwnerAddress = "xMinter", DepositAddress = Deposit, FrostGroupPublicKey = OwnKey });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = other, ContractData = VbtcTestContracts.VaultContractData(other, "xNewOwner", ForeignDeposit, groupKey: OtherKey),
                MinterAddress = "xNewOwner", OwnerAddress = "xNewOwner",
            });
            Assert.True((bool)JObject.Parse(await api.GetMPCDepositAddress(other))["NotTheExpectedVault"]!);
        }

        [Fact]
        public async Task TheDepositAddressRoute_AnswersForTheWalletsOwnVault()
        {
            var api = new VBTCController();
            OnChain(Requester, OwnKey, Deposit);

            var answer = JObject.Parse(await api.GetMPCDepositAddress(Companion));
            Assert.True((bool)answer["Success"]!);
            Assert.Equal(Deposit, (string)answer["DepositAddress"]!);
            Assert.True((bool)answer["OwnerChecked"]!);                          // this wallet created it: its owner was compared
            Assert.Equal(Deposit, (string)JObject.Parse(await api.GetMPCDepositAddress(Companion, Requester))["DepositAddress"]!);
        }
    }
}
