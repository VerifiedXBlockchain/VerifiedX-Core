using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using VerifiedXCore;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A custom testnet (Marigold) starts from genesis, so every rule is active by Globals.CustomTestNetRulesHeight (401),
    /// while the live testnet keeps its own heights. Driven the way a node starts: the heights applied for testnet first
    /// (Program.cs / the Warden), then the config read through Config.ProcessConfig.
    /// </summary>
    [Collection("GlobalCasterState")]
    public class CustomTestNetHeightsTests : IDisposable
    {
        /// <summary>Long fields named like heights that are not rule activations, or that are set elsewhere.</summary>
        private static readonly HashSet<string> NotRuleHeights = new(StringComparer.Ordinal)
        {
            nameof(Globals.SpecialBlockHeight),                   // the supply block (mints up to 200M), not a rule
            nameof(Globals.V3Height),                             // Program.cs sets 0 on testnet after the config is read
            nameof(Globals.TXHeightRule4),                        // the nonce rule, dark on every network
            nameof(Globals.ShieldedSupplyCorrectionsThroughHeight), // mainnet history
            nameof(Globals.BitcoinCheckpointHeightMainnet),       // Bitcoin heights
            nameof(Globals.BitcoinCheckpointHeightTestnet),
            nameof(Globals.CertEnforceHeight),                    // armed by the genesis membership record
            nameof(Globals.ValidatorLastBlockHeight),             // runtime state
            nameof(Globals.ValidatorListSyncedHeight),
            nameof(Globals.ConsensusStartHeight),
            nameof(Globals.SeatAnchorHeight),                     // a block the first seats are read from, not a rule
        };

        private readonly Dictionary<FieldInfo, object?> _priorFields;
        private readonly List<Bitcoin.ElectrumX.ClientSettings> _priorClientSettings = Globals.ClientSettings;
        private readonly StunServer[] _priorStun = Globals.STUNServers.ToArray();
        private readonly Dictionary<string, decimal> _priorBurns = new(Globals.ForgedVfxBurns, StringComparer.Ordinal);
        private readonly Dictionary<string, decimal> _priorCorrections = new(Globals.ShieldedSupplyCorrections, StringComparer.Ordinal);

        public CustomTestNetHeightsTests()
        {
            _priorFields = typeof(Globals).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => !f.IsLiteral && !f.IsInitOnly)
                .ToDictionary(f => f, f => f.GetValue(null));
        }

        public void Dispose()
        {
            foreach (var (field, value) in _priorFields)
                field.SetValue(null, value);
            Globals.ClientSettings = _priorClientSettings;
            Globals.STUNServers = new ConcurrentBag<StunServer>(_priorStun);
            Globals.ForgedVfxBurns.Clear();
            foreach (var kv in _priorBurns) Globals.ForgedVfxBurns[kv.Key] = kv.Value;
            Globals.ShieldedSupplyCorrections.Clear();
            foreach (var kv in _priorCorrections) Globals.ShieldedSupplyCorrections[kv.Key] = kv.Value;
        }

        private static void StartTestnetNode(Config.Config config)
        {
            Globals.IsTestNet = true;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Config.Config.ProcessConfig(config);
        }

        private static IEnumerable<FieldInfo> RuleHeights() =>
            typeof(Globals).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => !f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(long))
                .Where(f => f.Name.EndsWith("Height", StringComparison.Ordinal) || f.Name.StartsWith("TXHeightRule", StringComparison.Ordinal))
                .Where(f => !NotRuleHeights.Contains(f.Name));

        [Fact]
        public void Marigold_EveryRuleIsActiveBy401_ExceptRulesAddedWhileItRuns()
        {
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });

            Assert.True(Globals.IsCustomTestNet);
            Assert.Equal(401, Globals.CustomTestNetRulesHeight);
            // Rules added after Marigold was already running start at CustomTestNetInputRulesHeight instead (a past
            // height would judge blocks produced under the old rules); every other rule is active by 401.
            var addedWhileRunning = new[] { nameof(Globals.VaultShortfallSharedFromStartHeight), nameof(Globals.CanonicalInputHeight), nameof(Globals.RawDataVerbatimHeight), nameof(Globals.StrictDataReaderHeight), nameof(Globals.ContractBodyKeySpellingHeight), nameof(Globals.ContractRunLimitsHeight), nameof(Globals.VrfMixHeight), nameof(Globals.BridgeLockMinimumHeight), nameof(Globals.BridgeAllocationsArrayHeight), nameof(Globals.PoolUnlockCreditsAddressHeight), nameof(Globals.BridgeLockEvmAddressHeight), nameof(Globals.WithdrawalOwnScriptAttributionHeight), nameof(Globals.VaultLedgerHeight), nameof(Globals.PlonkKeyBoundRulesHeight), nameof(Globals.BridgeVotesBoundToAttemptHeight), nameof(Globals.BridgeAllocationsSignableHeight), nameof(Globals.BridgeLockPartMinimumHeight), nameof(Globals.ExitPartTakeoverHeight), nameof(Globals.BridgeBurnRefundHeight), nameof(Globals.ExitMinPayoutHeight), nameof(Globals.ExitPartRefundHeight), nameof(Globals.BaseCasterCatchUpHeight), nameof(Globals.MembershipChainHeight), nameof(Globals.BridgeExitFullReferenceHeight), nameof(Globals.ExitPartUnpaidRefundHeight), nameof(Globals.OrphanedPaymentBookingHeight), nameof(Globals.CanonicalSignatureHeight), nameof(Globals.BridgeVaultKeyFloorHeight), nameof(Globals.ReplacementRealSizeHeight), nameof(Globals.CertificateCheckBoundHeight), nameof(Globals.RetiredKeyHealthHeight), nameof(Globals.DataEdgeWhitespaceHeight), nameof(Globals.DataDatesAsTextHeight), nameof(Globals.DownloadCertificateHeight), nameof(Globals.VreeRungReplaceHeight), nameof(Globals.RewindMustDivergeHeight), nameof(Globals.ExitReopenFromVoidingBlockHeight), nameof(Globals.BtcTxMoneyRangeHeight), nameof(Globals.BtcHeaderLimitsHeight), nameof(Globals.FreezeRecreatedCoinHeight), nameof(Globals.ShownPaymentHoldsItsCoinsHeight), nameof(Globals.RekeyEligibleBeforeBlockHeight), nameof(Globals.SignerSetCapHeight), nameof(Globals.SignerEndorsementHeight), nameof(Globals.DepositMaturityHeight), nameof(Globals.RekeyCeremonyTimeHeight), nameof(Globals.VaultKeyPairHeight), nameof(Globals.SiblingKeyHeight), nameof(Globals.RekeyDueTimeHeight), nameof(Globals.RekeyDueTimeBackfillHeight), nameof(Globals.KeyAbovePairHeight), nameof(Globals.WithdrawalUniqueIdUnpaddedHeight), nameof(Globals.ExitBurnerRequiredHeight), nameof(Globals.SalePaymentsReadAsAppliedHeight), nameof(Globals.BridgeAllocationsDrawnHeight), nameof(Globals.ExitShareGivenBackHeight), nameof(Globals.SeatPopulationHeight), nameof(Globals.SeatRolesHeight), nameof(Globals.CeremonyStartSignedHeight), nameof(Globals.SlashableMessageV2Height), nameof(Globals.EvidenceRecordHeight), nameof(Globals.BaseBridgeV6Height) };
            var late = RuleHeights()
                .Where(f => !addedWhileRunning.Contains(f.Name))
                .Select(f => (f.Name, Value: (long)f.GetValue(null)!))
                .Where(x => x.Value > Globals.CustomTestNetRulesHeight)
                .Select(x => $"{x.Name}={x.Value}")
                .ToList();
            Assert.True(late.Count == 0, "Heights above 401 on Marigold: " + string.Join(", ", late));

            // The ones the live testnet staged later now start at 401 ...
            Assert.Equal(401, Globals.VrfSeedHeight);
            Assert.Equal(401, Globals.VreeActivationHeight);
            Assert.Equal(401, Globals.ContractBodyLimitsHeight);
            Assert.Equal(401, Globals.PlonkCurrentRulesHeight);
            Assert.Equal(401, Globals.TXHeightRule3);
            Assert.Equal(Globals.CustomTestNetInputRulesHeight, Globals.CanonicalInputHeight); // not yet set on the live testnet; later than 401, Marigold was already running
            // ... and the genesis-staged ones keep their order (bonds before the fund-loss rules, observation first).
            Assert.Equal(Globals.BitcoinAttestationObserveTestnetHeight, Globals.ValidatorBondGrandfatherHeight);
            Assert.Equal(Globals.FundLossAuditTestnetHeight - 1, Globals.ValidatorBondHeight);
            Assert.Equal(Globals.FundLossAuditTestnetHeight, Globals.PrivateTxProofRulesHeight);
            Assert.Equal(Globals.BitcoinAttestationTestnetHeight, Globals.BitcoinAttestationHeight);
            // Not yet on the live testnet or mainnet, active here.
            Assert.Equal(Globals.CustomTestNetInputRulesHeight, Globals.RawDataVerbatimHeight);
            Assert.Equal(Globals.CustomTestNetInputRulesHeight, Globals.StrictDataReaderHeight);
            Assert.Equal(Globals.CustomTestNetInputRulesHeight, Globals.ContractBodyKeySpellingHeight);
            Assert.Equal(Globals.CustomTestNetInputRulesHeight, Globals.ContractRunLimitsHeight);
            Assert.Equal(Globals.CustomTestNetInputRulesHeight, Globals.VrfMixHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.BridgeLockMinimumHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.BridgeAllocationsArrayHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.PoolUnlockCreditsAddressHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.BridgeLockEvmAddressHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.WithdrawalOwnScriptAttributionHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.VaultLedgerHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.PlonkKeyBoundRulesHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.BridgeVotesBoundToAttemptHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.BridgeAllocationsSignableHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.BridgeLockPartMinimumHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.ExitPartTakeoverHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.BridgeBurnRefundHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.ExitMinPayoutHeight);
            Assert.Equal(Globals.CustomTestNetLateRulesHeight, Globals.ExitPartRefundHeight);
            // Added after Marigold passed the late rules' tip: from a later block again.
            Assert.Equal(60_000L, Globals.CustomTestNetDecemberRulesHeight);
            Assert.True(Globals.CustomTestNetDecemberRulesHeight > Globals.CustomTestNetLateRulesHeight);
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.BridgeExitFullReferenceHeight);
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.OrphanedPaymentBookingHeight);
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.VaultShortfallSharedFromStartHeight);
            Assert.True(Globals.ExitPartRefundHeight <= Globals.VaultShortfallSharedFromStartHeight); // an exit names its burner by then
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.CanonicalSignatureHeight);
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.ReplacementRealSizeHeight);
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.CertificateCheckBoundHeight);
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.RetiredKeyHealthHeight);
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.DataEdgeWhitespaceHeight);
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.DataDatesAsTextHeight);
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.DownloadCertificateHeight);
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.VreeRungReplaceHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.RekeyDueTimeHeight);
            Assert.Equal(Globals.CustomTestNetFollowUpRulesHeight, Globals.ExitShareGivenBackHeight);
            Assert.Equal(Globals.CustomTestNetFollowUpRulesHeight, Globals.RekeyDueTimeBackfillHeight);
            Assert.Equal(Globals.CustomTestNetFollowUpRulesHeight, Globals.KeyAbovePairHeight);
            Assert.Equal(Globals.CustomTestNetFollowUpRulesHeight, Globals.WithdrawalUniqueIdUnpaddedHeight);
            Assert.Equal(Globals.CustomTestNetFollowUpRulesHeight, Globals.ExitBurnerRequiredHeight);
            Assert.Equal(Globals.CustomTestNetFollowUpRulesHeight, Globals.SalePaymentsReadAsAppliedHeight);
            Assert.Equal(Globals.CustomTestNetFollowUpRulesHeight, Globals.BridgeAllocationsDrawnHeight);
            Assert.True(Globals.CustomTestNetFollowUpRulesHeight > Globals.CustomTestNetDecemberLateRulesHeight, "the follow-up rules start after Marigold passed the attestation batch's");
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.SiblingKeyHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.SignerEndorsementHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.SignerSetCapHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.DepositMaturityHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.RewindMustDivergeHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.RekeyCeremonyTimeHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.VaultKeyPairHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.ExitReopenFromVoidingBlockHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.BtcTxMoneyRangeHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.BtcHeaderLimitsHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.FreezeRecreatedCoinHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.ShownPaymentHoldsItsCoinsHeight);
            Assert.Equal(Globals.CustomTestNetDecemberLateRulesHeight, Globals.RekeyEligibleBeforeBlockHeight);
            Assert.True(Globals.CustomTestNetDecemberLateRulesHeight > Globals.CustomTestNetDecemberRulesHeight, "the attestation batch's rules start after Marigold passed the December rules");
            Assert.Equal(Globals.CustomTestNetDecemberRulesHeight, Globals.BridgeVaultKeyFloorHeight);
            Assert.True(Globals.CustomTestNetInputRulesHeight > Globals.CustomTestNetRulesHeight, "rules added while Marigold runs start after its tip, not at 401");
            Assert.True(Globals.CustomTestNetLateRulesHeight > Globals.CustomTestNetInputRulesHeight, "rules added after Marigold passed 8,500 start after its tip then");
            // The Base casters' catch-up rule is judged at epoch boundaries: its own height, on one, past the late rules.
            Assert.Equal(36_000L, Globals.BaseCasterCatchUpHeight);
            Assert.Equal(0, Globals.BaseCasterCatchUpHeight % Bitcoin.Services.BaseSignerSetPolicy.EpochBlocks);
            Assert.True(Globals.BaseCasterCatchUpHeight > Globals.CustomTestNetLateRulesHeight);
            Assert.Equal(Globals.CustomTestNetMembershipChainHeight, Globals.MembershipChainHeight);
            Assert.Equal(Globals.CustomTestNetMembershipAnchorRecordHash, Globals.MembershipAnchorRecordHash);
            Assert.True(Globals.CustomTestNetMembershipChainHeight > Globals.CustomTestNetLateRulesHeight, "the membership chain was added after the late rules' tip");
            Assert.Equal(Globals.CustomTestNetExitPartUnpaidRefundHeight, Globals.ExitPartUnpaidRefundHeight);
            Assert.True(Globals.CustomTestNetExitPartUnpaidRefundHeight > Globals.CustomTestNetMembershipChainHeight, "added with Marigold past 46,000");
            Assert.True(Globals.ExitPartUnpaidRefundHeight >= Globals.ExitPartRefundHeight, "the refund needs the burner recorded from ExitPartRefundHeight");
        }

        [Fact]
        public void ReleaseRules_AreUnsetOnMainnetAndSetTogetherOnTheLiveTestnet()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.RawDataVerbatimHeight);
            Assert.Equal(long.MaxValue, Globals.BridgeAllocationsArrayHeight);
            Assert.Equal(long.MaxValue, Globals.PoolUnlockCreditsAddressHeight);
            Assert.Equal(long.MaxValue, Globals.BridgeLockEvmAddressHeight);
            Assert.Equal(long.MaxValue, Globals.WithdrawalOwnScriptAttributionHeight);
            Assert.Equal(long.MaxValue, Globals.PlonkKeyBoundRulesHeight);
            Assert.Equal(long.MaxValue, Globals.BridgeVotesBoundToAttemptHeight);
            Assert.Equal(long.MaxValue, Globals.BridgeAllocationsSignableHeight);
            Assert.Equal(long.MaxValue, Globals.BridgeLockPartMinimumHeight);
            Assert.Equal(long.MaxValue, Globals.ExitPartTakeoverHeight);
            Assert.Equal(long.MaxValue, Globals.BridgeBurnRefundHeight);
            Assert.Equal(long.MaxValue, Globals.ExitMinPayoutHeight);
            Assert.Equal(long.MaxValue, Globals.ExitPartRefundHeight);
            Assert.Equal(long.MaxValue, Globals.ExitPartUnpaidRefundHeight);
            Assert.Equal(long.MaxValue, Globals.BridgeExitFullReferenceHeight);
            Assert.Equal(long.MaxValue, Globals.OrphanedPaymentBookingHeight);
            Assert.Equal(long.MaxValue, Globals.CanonicalSignatureHeight);
            Assert.Equal(long.MaxValue, Globals.ReplacementRealSizeHeight);
            Assert.Equal(long.MaxValue, Globals.CertificateCheckBoundHeight);
            Assert.Equal(long.MaxValue, Globals.RetiredKeyHealthHeight);
            Assert.Equal(long.MaxValue, Globals.DataEdgeWhitespaceHeight);
            Assert.Equal(long.MaxValue, Globals.DataDatesAsTextHeight);
            Assert.Equal(long.MaxValue, Globals.DownloadCertificateHeight);
            Assert.Equal(long.MaxValue, Globals.VreeRungReplaceHeight);
            Assert.Equal(long.MaxValue, Globals.RekeyDueTimeHeight);
            Assert.Equal(long.MaxValue, Globals.ExitShareGivenBackHeight);
            Assert.Equal(long.MaxValue, Globals.RekeyDueTimeBackfillHeight);
            Assert.Equal(long.MaxValue, Globals.KeyAbovePairHeight);
            Assert.Equal(long.MaxValue, Globals.WithdrawalUniqueIdUnpaddedHeight);
            Assert.Equal(long.MaxValue, Globals.ExitBurnerRequiredHeight);
            Assert.Equal(long.MaxValue, Globals.SalePaymentsReadAsAppliedHeight);
            Assert.Equal(long.MaxValue, Globals.BridgeAllocationsDrawnHeight);
            Assert.Equal(long.MaxValue, Globals.SiblingKeyHeight);
            Assert.Equal(long.MaxValue, Globals.SignerEndorsementHeight);
            Assert.Equal(long.MaxValue, Globals.SignerSetCapHeight);
            Assert.Equal(long.MaxValue, Globals.DepositMaturityHeight);
            Assert.Equal(long.MaxValue, Globals.RewindMustDivergeHeight);
            Assert.Equal(long.MaxValue, Globals.ExitReopenFromVoidingBlockHeight);
            Assert.Equal(long.MaxValue, Globals.BtcTxMoneyRangeHeight);
            Assert.Equal(long.MaxValue, Globals.BtcHeaderLimitsHeight);
            Assert.Equal(long.MaxValue, Globals.FreezeRecreatedCoinHeight);
            Assert.Equal(long.MaxValue, Globals.ShownPaymentHoldsItsCoinsHeight);
            Assert.Equal(long.MaxValue, Globals.RekeyEligibleBeforeBlockHeight);
            Assert.Equal(long.MaxValue, Globals.BridgeVaultKeyFloorHeight);
            Assert.Equal(long.MaxValue, Globals.VaultKeyPairHeight);
            Assert.Equal(long.MaxValue, Globals.VaultShortfallSharedFromStartHeight);
            Assert.Equal(long.MaxValue, Globals.RekeyCeremonyTimeHeight);
            Assert.Equal(long.MaxValue, Globals.BaseCasterCatchUpHeight);
            Assert.Equal(long.MaxValue, Globals.MembershipChainHeight);
            Assert.Equal("", Globals.MembershipAnchorRecordHash);

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(261_100L, Globals.MembershipChainHeight);
            Assert.Equal("a0dbf7253d9dc45efd51924b1d4047bf5543e746a90e402b27aab0fc80ea9ae7", Globals.MembershipAnchorRecordHash);
            Assert.Equal(230_750L, Globals.ReleaseRulesTestnetHeight);
            Assert.Equal(Globals.ReleaseRulesTestnetHeight, Globals.RawDataVerbatimHeight);
            Assert.Equal(Globals.ReleaseRulesTestnetHeight, Globals.ContractBodyKeySpellingHeight);
            Assert.Equal(Globals.ReleaseRulesTestnetHeight, Globals.ContractRunLimitsHeight);
            Assert.Equal(Globals.ReleaseRulesTestnetHeight, Globals.BridgeLockMinimumHeight);
            Assert.Equal(Globals.ReleaseRulesTestnetHeight, Globals.VrfMixHeight);
            Assert.Equal(Globals.ReleaseRulesTestnetHeight, Globals.CanonicalInputHeight);
            Assert.Equal(Globals.ReleaseRulesTestnetHeight, Globals.StrictDataReaderHeight);
            Assert.Equal(261_100L, Globals.BridgeAllocationsArrayHeight);
            Assert.Equal(261_100L, Globals.PoolUnlockCreditsAddressHeight);
            Assert.Equal(261_100L, Globals.BridgeLockEvmAddressHeight);
            Assert.Equal(261_100L, Globals.WithdrawalOwnScriptAttributionHeight);
            Assert.Equal(261_100L, Globals.PlonkKeyBoundRulesHeight);
            Assert.Equal(261_100L, Globals.BridgeVotesBoundToAttemptHeight);
            Assert.Equal(261_100L, Globals.BridgeAllocationsSignableHeight);
            Assert.Equal(261_100L, Globals.BridgeLockPartMinimumHeight);
            Assert.Equal(261_100L, Globals.ExitPartTakeoverHeight);
            Assert.Equal(261_100L, Globals.BridgeBurnRefundHeight);
            Assert.Equal(261_100L, Globals.ExitMinPayoutHeight);
            Assert.Equal(261_100L, Globals.ExitPartRefundHeight);
            Assert.Equal(307_500L, Globals.ExitPartUnpaidRefundHeight);
            Assert.Equal(307_500L, Globals.BridgeExitFullReferenceHeight);
            Assert.Equal(307_500L, Globals.OrphanedPaymentBookingHeight);
            Assert.Equal(307_500L, Globals.CanonicalSignatureHeight);
            Assert.Equal(307_500L, Globals.ReplacementRealSizeHeight);
            Assert.Equal(307_500L, Globals.CertificateCheckBoundHeight);
            Assert.Equal(307_500L, Globals.RetiredKeyHealthHeight);
            Assert.Equal(307_500L, Globals.DataEdgeWhitespaceHeight);
            Assert.Equal(307_500L, Globals.DataDatesAsTextHeight);
            Assert.Equal(307_500L, Globals.DownloadCertificateHeight);
            Assert.Equal(307_500L, Globals.VreeRungReplaceHeight);
            Assert.Equal(307_500L, Globals.RekeyDueTimeHeight);
            Assert.Equal(307_500L, Globals.ExitShareGivenBackHeight);
            Assert.Equal(307_500L, Globals.RekeyDueTimeBackfillHeight);
            Assert.Equal(307_500L, Globals.KeyAbovePairHeight);
            Assert.Equal(307_500L, Globals.WithdrawalUniqueIdUnpaddedHeight);
            Assert.Equal(307_500L, Globals.ExitBurnerRequiredHeight);
            Assert.Equal(307_500L, Globals.SalePaymentsReadAsAppliedHeight);
            Assert.Equal(307_500L, Globals.BridgeAllocationsDrawnHeight);
            Assert.Equal(307_500L, Globals.SiblingKeyHeight);
            Assert.Equal(307_500L, Globals.SignerEndorsementHeight);
            Assert.Equal(307_500L, Globals.SignerSetCapHeight);
            Assert.Equal(307_500L, Globals.DepositMaturityHeight);
            Assert.Equal(307_500L, Globals.RewindMustDivergeHeight);
            Assert.Equal(307_500L, Globals.ExitReopenFromVoidingBlockHeight);
            Assert.Equal(307_500L, Globals.BtcTxMoneyRangeHeight);
            Assert.Equal(307_500L, Globals.BtcHeaderLimitsHeight);
            Assert.Equal(307_500L, Globals.FreezeRecreatedCoinHeight);
            Assert.Equal(307_500L, Globals.ShownPaymentHoldsItsCoinsHeight);
            Assert.Equal(307_500L, Globals.RekeyEligibleBeforeBlockHeight);
            Assert.Equal(307_500L, Globals.BridgeVaultKeyFloorHeight);
            Assert.Equal(307_500L, Globals.VaultKeyPairHeight);
            Assert.Equal(307_500L, Globals.VaultShortfallSharedFromStartHeight);
            Assert.Equal(307_500L, Globals.RekeyCeremonyTimeHeight);
            Assert.Equal(266_400L, Globals.BaseCasterCatchUpHeight);
        }

        public static IEnumerable<object[]> SeatGates() => new[]
        {
            new object[] { nameof(Globals.SeatPopulationHeight) }, new object[] { nameof(Globals.SeatRolesHeight) },
            new object[] { nameof(Globals.CeremonyStartSignedHeight) }, new object[] { nameof(Globals.SlashableMessageV2Height) },
            new object[] { nameof(Globals.EvidenceRecordHeight) }, new object[] { nameof(Globals.BaseBridgeV6Height) },
        };

        private static long Gate(string name) => (long)typeof(Globals).GetField(name, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        /// <summary>
        /// The seats and the rules built on them are in no release yet: each height is unset on mainnet, on the live testnet
        /// and on Marigold, as a node sets them at start.
        /// </summary>
        [Theory]
        [MemberData(nameof(SeatGates))]
        public void TheSeatRules_AreUnsetOnEveryNetwork(string gate)
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Gate(gate));

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.False(Globals.IsCustomTestNet);
            Assert.Equal(long.MaxValue, Gate(gate));

            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.True(Globals.IsCustomTestNet);
            Assert.Equal(long.MaxValue, Gate(gate));
        }

        /// <summary>
        /// The order the seat rules depend on holds whatever heights a release gives them: a role reads the seats only once
        /// they are kept, evidence is recorded only for messages that name the chain, and the Base list is the seats only
        /// once the roles read them. A release that set them the other way round is put right when the heights are applied.
        /// </summary>
        [Fact]
        public void TheSeatRules_KeepTheirOrder_WhenAReleaseSetsThemOutOfOrder()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.SeatPopulationHeight = 9_000_000L;
            Globals.SeatRolesHeight = 8_000_000L;
            Globals.SlashableMessageV2Height = 9_100_000L;
            Globals.EvidenceRecordHeight = 8_100_000L;
            Globals.BaseBridgeV6Height = 8_200_000L;
            Globals.ApplyNetworkHeights();

            Assert.Equal(9_000_000L, Globals.SeatPopulationHeight);
            Assert.Equal(9_000_000L, Globals.SeatRolesHeight);
            Assert.Equal(9_100_000L, Globals.EvidenceRecordHeight);
            Assert.Equal(9_000_000L, Globals.BaseBridgeV6Height);
        }

        [Fact]
        public void LiveTestnet_KeepsItsOwnHeights()
        {
            var rule3 = Globals.TXHeightRule3;
            StartTestnetNode(new Config.Config { TestNet = true });

            Assert.False(Globals.IsCustomTestNet);
            Assert.Equal(Globals.LedgerRulesBatchTestnetHeight, Globals.VrfSeedHeight);
            Assert.Equal(Globals.VreeActivationTestnetHeight, Globals.VreeActivationHeight);
            Assert.Equal(Globals.ContractBodyLimitsTestnetHeight, Globals.ContractBodyLimitsHeight);
            Assert.Equal(Globals.PlonkCurrentRulesTestnetHeight, Globals.PlonkCurrentRulesHeight);
            Assert.Equal(rule3, Globals.TXHeightRule3);
            Assert.Equal(Globals.ReleaseRulesTestnetHeight, Globals.CanonicalInputHeight);
        }

        /// <summary>
        /// A payment to a withdrawal's own vault stops settling it at WithdrawalOwnScriptAttributionHeight; such a withdrawal
        /// stops being fixed on coins at WithdrawalDestinationRecheckHeight. The first must never come before the second, on
        /// any network: between the two, a bridge exit's part to its own vault would be voided by its own payment, fixed
        /// again, paid to the vault again, and so on, at a Bitcoin fee each time.
        /// </summary>
        [Fact]
        public void OwnScriptAttribution_StartsNoEarlierThanTheDestinationRecheck_OnEveryNetwork()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.True(Globals.WithdrawalOwnScriptAttributionHeight >= Globals.WithdrawalDestinationRecheckHeight, "mainnet");

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.False(Globals.IsCustomTestNet);
            Assert.True(Globals.WithdrawalOwnScriptAttributionHeight >= Globals.WithdrawalDestinationRecheckHeight, "testnet");

            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.True(Globals.IsCustomTestNet);
            Assert.True(Globals.WithdrawalOwnScriptAttributionHeight >= Globals.WithdrawalDestinationRecheckHeight, "custom testnet");
        }

        [Fact]
        public void Mainnet_LeavesTheCanonicalInputRuleUnset()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.CanonicalInputHeight = long.MaxValue;
            Globals.ApplyNetworkHeights();

            Assert.Equal(long.MaxValue, Globals.CanonicalInputHeight);
        }
    }
}
