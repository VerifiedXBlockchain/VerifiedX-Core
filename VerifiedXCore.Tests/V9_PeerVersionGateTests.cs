using System;
using VerifiedXCore;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node on a new major version used to refuse every peer on the previous one at once (P2P handshakes, the validator
    /// liveness sweep, proof generation and the winner check), so a node upgraded one at a time cut itself off from a
    /// network that had not yet upgraded. The required major version depends on the height. Release 11: on a network with
    /// the V2 height (testnet, devnet) the release before it (10) until that height, then 11; on mainnet, which has none
    /// yet, the earlier release (8) until mainnet's own height for this release (Globals.MajorVerHeight), then 11.
    /// </summary>
    [Collection("DbContextSequential")]
    public class V9_PeerVersionGateTests : IDisposable
    {
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorRecordHeight = Globals.BitcoinAttestationRecordHeight;
        private readonly long _priorBondHeight = Globals.ValidatorBondHeight;
        private readonly long _priorMajorVerHeight = Globals.MajorVerHeight;
        private readonly (int, long) _priorV2 = (Globals.SlashableMessageV2MajorVer, Globals.SlashableMessageV2Height);

        public void Dispose()
        {
            Globals.LastBlock = _priorLastBlock;
            Globals.BitcoinAttestationRecordHeight = _priorRecordHeight;
            Globals.ValidatorBondHeight = _priorBondHeight;
            Globals.MajorVerHeight = _priorMajorVerHeight;
            (Globals.SlashableMessageV2MajorVer, Globals.SlashableMessageV2Height) = _priorV2;
        }

        /// <summary>Mainnet as this release starts there: no V2 height.</summary>
        private static void Mainnet() => (Globals.SlashableMessageV2MajorVer, Globals.SlashableMessageV2Height) = (0, long.MaxValue);

        /// <summary>
        /// The heights as set on 13 October 2026 (tips: mainnet 7,496,705, testnet 1,124,010). Observation needs no
        /// coordination and starts at once; recording is the one fork point, with the fund-loss rules; enforcement
        /// follows after the migration window. Both networks' checkpoints are twelve real headers that link, meet
        /// their own proof-of-work and end at the first block of a difficulty interval.
        /// </summary>
        [Fact]
        public void ThisReleaseIsMajorEleven_AndItsHeightsAndCheckpointsAreSet()
        {
            Assert.Equal(11, Globals.MajorVer);
            Assert.Equal(8, Globals.PriorMajorVer);                     // mainnet's peers until its height for this release
            Assert.Equal(long.MaxValue, _priorMajorVerHeight);           // set on mainnet's release day, from its tip
            Assert.Equal(11, Globals.SlashableMessageV2MajorVerTestnet);  // testnet: 10 until its V2 height, then 11
            Assert.Equal(11, Globals.CustomTestNetSlashableMessageV2MajorVer);

            // Mainnet (the defaults a node starts with).
            Assert.Equal(7_568_350, Globals.FundLossAuditHeight);     // set 2026-10-23: tip plus 4.5 hours, for 23:30 CDT
            Assert.Equal(Globals.FundLossAuditHeight, _priorRecordHeight);
            Assert.True(Globals.BitcoinAttestationObserveHeight < _priorRecordHeight);
            Assert.True(_priorRecordHeight < Globals.BitcoinAttestationHeight);
            Assert.Equal(Globals.FundLossAuditHeight, Globals.VaultBurnRuleHeight);
            Assert.Equal(Globals.FundLossAuditHeight - 1, Globals.ValidatorBondHeight);   // one block before recording: the first signer set counts locked stakes
            Assert.Equal(Globals.FundLossAuditHeight, Globals.PathAuditRulesHeight);
            Assert.True(Globals.ValidatorBondGrandfatherHeight < Globals.ValidatorBondHeight);
            // Testnet (applied at startup).
            Assert.Equal(400, Globals.FundLossAuditTestnetHeight);   // reset to genesis 2026-10-22: bonds at 399, recording at 400
            Assert.Equal(Globals.FundLossAuditTestnetHeight, Globals.BitcoinAttestationRecordTestnetHeight);
            Assert.True(Globals.BitcoinAttestationObserveTestnetHeight < Globals.BitcoinAttestationRecordTestnetHeight);
            Assert.True(Globals.BitcoinAttestationRecordTestnetHeight < Globals.BitcoinAttestationTestnetHeight);

            Assert.True(VerifiedXCore.Bitcoin.Attestation.BtcCheckpoint.TryParse(Globals.BitcoinCheckpointHeightMainnet, Globals.BitcoinCheckpointHeadersMainnet, out var mainnet, out var why), why);
            Assert.Equal(969_696, mainnet!.Height);
            Assert.Equal("000000000000000000001e39df127cbab82a824ac43cfcdbf62e59f6a08b9f0b", mainnet.Tip.Hash);
            Assert.True(VerifiedXCore.Bitcoin.Attestation.BtcCheckpoint.TryParse(Globals.BitcoinCheckpointHeightTestnet, Globals.BitcoinCheckpointHeadersTestnet, out var testnet, out why), why);
            // The VFX testnet's Bitcoin is the VFX signet: its checkpoint is the signet's first retarget.
            Assert.Equal(2_016, testnet!.Height);
            Assert.Equal("0000027cac5b1c96e3459b40b572662d7e9d2014336ef73362befaca43a9ba9a", testnet.Tip.Hash);
        }

        /// <summary>
        /// Mainnet: the earlier release (8) is accepted until mainnet's height for this release, past this release's first
        /// fork height too, and refused from it.
        /// </summary>
        [Fact]
        public void OnMainnet_TheEarlierReleaseIsAcceptedUntilItsHeightForThisRelease_AndRefusedFromIt()
        {
            Mainnet();
            (Globals.BitcoinAttestationRecordHeight, Globals.ValidatorBondHeight) = (500, 499);
            Globals.MajorVerHeight = 1_000;

            foreach (var height in new long[] { -1, 0, 499, 500, 999 })   // -1: the tip before it is loaded at startup
            {
                Globals.LastBlock = new Block { Height = height };
                Assert.Equal(8, Globals.MinimumPeerMajorVersion(height));
                Assert.True(WalletVersionUtility.Verify("8.2.1.1742-beta"));
                Assert.True(WalletVersionUtility.Verify("9.0.0.1745-beta"));
                Assert.True(WalletVersionUtility.Verify("11.0.0.1"));
                Assert.False(WalletVersionUtility.Verify("7.9.9.1"));
                Assert.True(ProofUtility.IsMajorVersionCurrent("8.2.1.1742-beta"));
                Assert.False(ProofUtility.IsMajorVersionCurrent("7.0.0.1"));
            }

            foreach (var height in new long[] { 1_000, 1_001, 5_000_000 })
            {
                Globals.LastBlock = new Block { Height = height };
                Assert.Equal(11, Globals.MinimumPeerMajorVersion(height));
                Assert.False(WalletVersionUtility.Verify("8.2.1.1742-beta"));
                Assert.False(WalletVersionUtility.Verify("10.0.0.1"));
                Assert.True(WalletVersionUtility.Verify("11.0.0.1"));
                Assert.False(ProofUtility.IsMajorVersionCurrent("10.0.0.1"));
                Assert.True(ProofUtility.IsMajorVersionCurrent("11.0.0.1"));
            }

            // Malformed or missing versions are refused at any height.
            Globals.LastBlock = new Block { Height = 10 };
            Assert.False(WalletVersionUtility.Verify(""));
            Assert.False(WalletVersionUtility.Verify(null!));
            Assert.False(WalletVersionUtility.Verify("abc"));
            Assert.False(ProofUtility.IsMajorVersionCurrent(null));
            Assert.False(ProofUtility.IsMajorVersionCurrent("x.y"));
        }

        /// <summary>
        /// Testnet and devnet (the V2 height set): the release before this one (10) is accepted until the V2 height, and
        /// refused from it; mainnet's own height for this release plays no part there.
        /// </summary>
        [Fact]
        public void OnANetworkWithTheV2Height_TheReleaseBeforeIsAcceptedUntilIt_AndRefusedFromIt()
        {
            (Globals.BitcoinAttestationRecordHeight, Globals.ValidatorBondHeight) = (500, 499);
            (Globals.SlashableMessageV2MajorVer, Globals.SlashableMessageV2Height) = (Globals.SlashableMessageV2MajorVerTestnet, 2_000);
            Globals.MajorVerHeight = long.MaxValue;

            foreach (var height in new long[] { 500, 1_999 })
            {
                Globals.LastBlock = new Block { Height = height };
                Assert.Equal(10, Globals.MinimumPeerMajorVersion(height));
                Assert.True(WalletVersionUtility.Verify("10.0.0.1"));
                Assert.False(WalletVersionUtility.Verify("9.0.0.1745-beta"));
            }
            foreach (var height in new long[] { 2_000, 5_000_000 })
            {
                Globals.LastBlock = new Block { Height = height };
                Assert.Equal(11, Globals.MinimumPeerMajorVersion(height));
                Assert.False(WalletVersionUtility.Verify("10.0.0.1"));
                Assert.True(WalletVersionUtility.Verify("11.0.0.1"));
            }
        }

        /// <summary>On mainnet with its height for this release unset (as shipped), the earlier release is always accepted.</summary>
        [Fact]
        public void OnMainnet_WithItsHeightUnset_TheEarlierReleaseIsAlwaysAccepted()
        {
            Mainnet();
            Globals.MajorVerHeight = long.MaxValue;
            Globals.LastBlock = new Block { Height = 50_000_000 };
            Assert.True(WalletVersionUtility.Verify("8.2.1.1742-beta"));
            Assert.True(ProofUtility.IsMajorVersionCurrent("8.2.1.1742-beta"));
            Assert.False(WalletVersionUtility.Verify("7.5.0.1"));
        }
    }
}
