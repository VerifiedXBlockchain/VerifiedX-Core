using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWatchedVaultCannotBeCreatedUnderAnotherSpellingInThePoolOrABlock(bool after)
        {
            using var node = new SendingAs("");
            await Start();
            var creation = CreationOfAVault(out var uid, out var address);
            var watched = uid.ToUpperInvariant();
            Assert.NotEqual(uid, watched);

            // The proposed spelling is the valid, owner-bound one. The old spelling can predate that rule.
            void Rules(long height) => (Globals.VaultUidBoundHeight, Globals.VaultBurnRuleHeight,
                Globals.PathAuditRulesHeight, Globals.VbtcV2DkgAttestationHeight) = (height, height, height, height);
            Rules(after ? 1 : long.MaxValue);
            VBTCValidatorRegistry.GetActiveValidatorsAt(10);
            var (valid, reason) = await Verify(creation, Tip + 1);
            Assert.True(valid, reason);
            var (allowed, why) = await TransactionValidatorService.VerifyTX(creation);
            Assert.True(allowed, why);

            Rules(long.MaxValue);
            var first = await CreateVault(Tip + 1, keyHolders: Signers, named: watched);
            Assert.NotEqual(address, first.Address);
            var script = BtcAttestStore.ScriptRowForVault(watched)!;
            Assert.Equal(watched, script.SmartContractUID);
            Rules(after ? Tip + 1 : long.MaxValue);

            const string duplicate = "a vault's UID is never created twice";
            var (admitted, poolReason) = await TransactionValidatorService.VerifyTX(creation);
            Assert.False(admitted, poolReason);
            Assert.Contains(duplicate, poolReason);
            creation.TransactionRating = TransactionRating.A;
            TransactionData.GetPool().InsertSafe(creation);
            Assert.Equal(creation.Hash, Assert.Single(TransactionData.GetPool().FindAll()).Hash);
            Assert.DoesNotContain(await TransactionData.ProcessTxPool(), t => t.Hash == creation.Hash);

            var (verified, blockReason) = await Verify(creation, Tip + 1);
            Assert.False(verified, blockReason);
            Assert.Contains(duplicate, blockReason);
            var (taken, details) = await InPeerBlock(NewKey(), creation);
            Assert.False(taken, details);
            var only = Assert.Single(BtcAttestStore.ScriptRowsForVault(uid));
            Assert.Equal((watched, script.ScriptHex), (only.SmartContractUID, only.ScriptHex));
        }
    }
}
