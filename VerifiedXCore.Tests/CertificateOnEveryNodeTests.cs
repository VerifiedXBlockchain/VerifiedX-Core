using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Once the membership chain is active, a block is taken only with its committee's certificate naming its producer, on
    /// every node and every path that takes it (trust model of 3 December 2026, section 3: "Where that is skipped"):
    /// a node at the synced tip that holds no membership record of its own, a node catching up by download, and the full
    /// acceptance path behind every validate-only preflight. A validate-only check writes nothing: the block it judged is
    /// taken only through the full path, which asks for the certificate. Driven through BlockValidatorService.ValidateBlock.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CertificateOnEveryNodeTests : MembershipChainTestBase
    {
        private readonly long _priorDownloadHeight = Globals.DownloadCertificateHeight;

        private List<V> Committee => Casters.Take(4).ToList();

        public override void Dispose()
        {
            Globals.DownloadCertificateHeight = _priorDownloadHeight;
            base.Dispose();
        }

        private async Task StartTheChain()
        {
            await Start();
            var anchor = Record(3, 50, "prev", Committee, "Promotion", Committee.Last().Address);
            Hold(anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { anchor })), false));
            Assert.True(MembershipChain.ActiveAt(Tip + 1));
        }

        /// <summary>A node whose record store is empty (never received, or cleared): the chain, not the store, says a certificate is needed.</summary>
        private static void ForgetTheHeldRecords()
        {
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").DeleteAll();
            CasterMembershipStore.InvalidateCache();
            Globals.CertEnforceHeight = long.MaxValue;
        }

        [Fact]
        public async Task ANodeAtTheSyncedTipWithNoRecordOfItsOwn_RefusesABlockWithoutItsCommitteesCertificate()
        {
            await StartTheChain();
            ForgetTheHeldRecords();
            Assert.Null(CasterMembershipStore.GetCurrent());
            var tip = Tip;

            var since = DateTime.UtcNow;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            Assert.Equal(tip, Tip);
            Assert.Contains(CertStep, StepsSince(since));

            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(new[] { Producer, Casters[4] }, null)), false));
            Assert.Equal(tip, Tip);                                     // signed, but by no one on the chain's committee

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(Committee.Take(3), null)), false));
            Assert.Equal(tip + 1, Tip);
        }

        [Fact]
        public async Task ANodeCatchingUpWithNoRecordOfItsOwn_RefusesADownloadedBlockWithoutItsCertificate()
        {
            await StartTheChain();
            ForgetTheHeldRecords();
            Globals.DownloadCertificateHeight = Tip + 1;
            Globals.IsChainSynced = false;
            var tip = Tip;

            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false, blockDownloads: true));
            Assert.Equal(tip, Tip);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(Committee.Take(3), null)), false, blockDownloads: true));
            Assert.Equal(tip + 1, Tip);
        }

        [Fact]
        public async Task AValidateOnlyCheck_WritesNothing_AndTheFullPathStillAsksForTheCertificate()
        {
            await StartTheChain();
            var tip = Tip;
            var uncertified = NextBlock(null, null);

            // The preflight a producer runs on its own block and a peer runs on a queued one: it never adds the block.
            await BlockValidatorService.ValidateBlock(Relayed(uncertified), false, false, validateOnly: true);
            Assert.Equal(tip, Tip);
            Assert.Null(BlockchainData.GetBlockByHeight(tip + 1));

            // Taking it is the full path, which refuses it without its certificate.
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(uncertified), false));
            Assert.Equal(tip, Tip);
        }
    }
}
