using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.Controllers;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The attestation store takes heights up to 64 above the tip, as many as it keeps below it: a caster some blocks behind
    /// keeps what is pushed to it, one further behind asks the casters for it once it is there, and an attestation for a
    /// height past that is refused before its signature is read.
    /// </summary>
    public partial class HeldClaimResolverTests
    {
        private CasterAttestation V1Entry(int i, Block b) => new() { CasterAddress = _casters[i].Address, Signature = SignedBy(i, b) };

        private ActionResult Push(int by, Block b, int? signedBy = null) =>
            new ValidatorController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } }.SubmitAttestation(new SubmitAttestationRequest
            {
                BlockHeight = b.Height, BlockHash = b.Hash, WinnerAddress = b.Validator, PrevHash = b.PrevHash, CasterAddress = _casters[by].Address, Signature = SignedBy(signedBy ?? by, b),
            }).Result!;

        private static Block TipAt(long height) => new() { Height = height, Hash = $"tip-{height}", PrevHash = $"tip-{height - 1}", Transactions = new List<Transaction>() };

        [Theory]
        [InlineData(Tip + 65)]
        [InlineData(Tip + 1_000_000)]
        [InlineData(long.MaxValue)]
        public void AnAttestationForAHeightPastThoseKeptAhead_IsRefusedBeforeItsSignatureIsRead_AndLeavesNothing(long height)
        {
            ConsensusAttestationStore.Prune(long.MaxValue);
            var block = new Block { Height = height, Hash = "ahead", PrevHash = "before", Validator = _casters[3].Address };

            Assert.IsType<ConflictObjectResult>(Push(1, block));
            Assert.IsType<ConflictObjectResult>(Push(1, block, signedBy: 2));                      // a signature that was read would answer Unauthorized
            Assert.False(ConsensusAttestationStore.TryAdd(height, _casters[1].Address, block.Hash, V1Entry(1, block), out var why));
            Assert.Contains("ahead of the tip", why);
            Assert.Empty(ConsensusAttestationStore.GetForHeight(height));

            // The last height kept: its signature is read, and the attestation is taken.
            block.Height = Tip + 64;
            Assert.IsType<UnauthorizedResult>(Push(1, block, signedBy: 2));
            Assert.IsType<OkResult>(Push(1, block));
            Assert.Single(ConsensusAttestationStore.GetForHeight(Tip + 64));
        }

        [Theory]
        [InlineData(3)]
        [InlineData(64)]
        public async Task ACasterSomeBlocksBehind_CertifiesTheBlockFromWhatWasPushedToItThen(int behind)
        {
            using var heard = NothingHeardYet();
            var block = NextBlock(3, 1_000);
            Globals.LastBlock = TipAt(H - behind);
            Pushed(block, 1, 2, 3);

            Globals.LastBlock = _tip;                                                              // no caster serves it
            await ConsensusCertificateHelper.TryCompleteCertificateAsync(block);
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(block));
        }

        [Fact]
        public async Task ACasterFurtherBehind_CertifiesTheBlockFromTheOtherCastersOnceItIsThere()
        {
            using var heard = NothingHeardYet();
            var block = NextBlock(3, 1_000);
            Globals.LastBlock = TipAt(H - 65);
            Assert.IsType<ConflictObjectResult>(Push(1, block));
            Assert.Empty(ConsensusAttestationStore.GetForHeight(H));

            Globals.LastBlock = _tip;
            PeersServe(block, i => V1Entry(i, block), 1, 2, 3);
            await ConsensusCertificateHelper.TryCompleteCertificateAsync(block);
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(block));
        }

        [Fact]
        public async Task ACastersOwnAttestation_IsKeptForTheOthersToAskFor()
        {
            using var state = new SigningRecordState();
            using var heard = NothingHeardYet();
            var block = NextBlock(3, 1_000);
            PeersServe(block, i => V1Entry(i, block), 1, 2);

            Assert.True(await ConsensusCertificateHelper.TryAttachCertificateAsync(block, block.Validator, maxPollRounds: 1));
            Assert.Single(ConsensusAttestationStore.GetForCaster(H, _casters[0].Address));
        }
    }
}
