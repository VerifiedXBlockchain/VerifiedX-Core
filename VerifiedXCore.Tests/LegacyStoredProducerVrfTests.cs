using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VrfMixHeight a producer proves its block's VRF under its validator key. A producer whose account an older
    /// wallet's import stored (its key as a negative number) proves under the key it signs the block with, so its block
    /// passes its own and every verifier's VRF check. Through BlockchainData.CraftBlock_V5 as the validator loop calls it,
    /// then BlockValidatorService.ValidateBlock.
    /// </summary>
    [Collection("DbContextSequential")]
    public class LegacyStoredProducerVrfTests : MembershipChainTestBase
    {
        private readonly long _priorVrfSeedHeight = Globals.VrfSeedHeight;
        private readonly long _priorVrfMixHeight = Globals.VrfMixHeight;

        public override void Dispose()
        {
            Globals.VrfSeedHeight = _priorVrfSeedHeight;
            Globals.VrfMixHeight = _priorVrfMixHeight;
            base.Dispose();
        }

        private async Task<Block?> CraftAsTheProducer(bool legacyStored)
        {
            await Start();
            BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock); // the tip is in storage, as on a running node
            AccountData.GetAccounts().InsertSafe(new Account { Address = Producer.Address, PublicKey = Producer.Pub, PrivateKey = "0" + Producer.Key.secret.ToString("x") });
            if (legacyStored) LegacyStoredKey.Store(Producer.Address);
            Globals.ValidatorAddress = Producer.Address;
            // The VRF from the next block; the draw of producers unchanged (its seed height is later), the seed's anchor the tip.
            Globals.VrfSeedHeight = Tip + Globals.VrfAnchorLagBlocks;
            Globals.VrfMixHeight = Tip + 1;
            Assert.NotNull(BlockVrf.Alpha(Tip + 1));
            var height = Tip + 1;
            var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
            return await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true);
        }

        [Fact]
        public async Task AProducerOnALegacyStoredKey_ProvesItsBlockUnderTheKeyItSignsWith()
        {
            var block = await CraftAsTheProducer(legacyStored: true);
            Assert.NotNull(block);
            Assert.NotNull(block!.VrfProof);
            Assert.Null(BlockVrf.Refusal(block, BlockVrf.PreviousOf(block)));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
        }

        [Fact]
        public async Task AProducerOnACorrectlyStoredKey_StillProvesItsBlock()
        {
            var block = await CraftAsTheProducer(legacyStored: false);
            Assert.NotNull(block);
            Assert.Null(BlockVrf.Refusal(block!, BlockVrf.PreviousOf(block!)));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block!), false));
        }
    }
}
