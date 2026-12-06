using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node catching up takes blocks by download, behind the network's tip, and was not asked for their certificates: a
    /// node whose only peer forged a chain took it. From DownloadCertificateHeight, at heights the membership chain judges,
    /// a downloaded block needs its committee's certificate as the next block on a synced node does. Through the download
    /// loop (BlockStaging and ValidateBlocks) and BlockValidatorService.ValidateBlock with blockDownloads.
    /// </summary>
    [Collection("DbContextSequential")]
    public class DownloadCertificateTests : MembershipChainTestBase
    {
        private readonly long _priorDownloadHeight = Globals.DownloadCertificateHeight;

        private List<V> Committee => Casters.Take(4).ToList();

        public override void Dispose()
        {
            Globals.DownloadCertificateHeight = _priorDownloadHeight;
            base.Dispose();
        }

        /// <summary>The membership chain starts from a record of <see cref="Committee"/>; the node is then catching up.</summary>
        private async Task StartTheChainAndCatchUp()
        {
            await Start();
            var anchor = Record(3, 50, "prev", Committee, "Promotion", Committee.Last().Address);
            Hold(anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { anchor })), false));
            Assert.True(MembershipChain.ActiveAt(Tip + 1));
            Globals.IsChainSynced = false;
        }

        /// <summary>The download loop as it runs: the block is staged from a peer, then validated.</summary>
        private static async Task Download(Block block)
        {
            Assert.True(BlockStaging.Stage(Relayed(block), "10.9.0.1"));
            await Globals.BlocksDownloadSlim.WaitAsync();
            try { await BlockValidatorService.ValidateBlocks(); }
            finally { Globals.BlocksDownloadSlim.Release(); }
        }

        [Fact]
        public async Task FromTheHeight_ADownloadedBlockWithoutACertificate_IsRefused_AndOneTheCommitteeCertified_IsTaken()
        {
            await StartTheChainAndCatchUp();
            Globals.DownloadCertificateHeight = Tip + 1;
            var tip = Tip;

            var since = DateTime.UtcNow;
            await Download(NextBlock(null, null));
            Assert.Equal(tip, Tip);
            Assert.Contains(CertStep, StepsSince(since));

            since = DateTime.UtcNow;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(new[] { Producer, Casters[4] }, null)), false, blockDownloads: true));
            Assert.Equal(new[] { CertStep }, StepsSince(since));        // signed, but by no one on the committee

            await Download(NextBlock(Committee.Take(3), null));
            Assert.Equal(tip + 1, Tip);
        }

        [Fact]
        public async Task BelowTheHeight_TheDownloadExemptionHolds()
        {
            await StartTheChainAndCatchUp();
            Globals.DownloadCertificateHeight = long.MaxValue;
            var tip = Tip;

            await Download(NextBlock(null, null));

            Assert.Equal(tip + 1, Tip);
        }

        [Fact]
        public async Task WhereTheMembershipChainDoesNotJudge_TheDownloadExemptionHolds_EvenPastTheHeight()
        {
            await Start();
            Globals.DownloadCertificateHeight = 1;
            Globals.IsChainSynced = false;
            Assert.False(MembershipChain.ActiveAt(Tip + 1));
            var tip = Tip;

            var since = DateTime.UtcNow;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false, blockDownloads: true));

            Assert.Equal(tip + 1, Tip);
            Assert.DoesNotContain(CertStep, StepsSince(since));
        }
    }
}
