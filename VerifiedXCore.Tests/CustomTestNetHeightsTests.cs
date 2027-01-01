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
    public partial class CustomTestNetHeightsTests : IDisposable
    {
        /// <summary>Long fields named like heights that are not rule activations, or that are set elsewhere.</summary>
        private static readonly HashSet<string> NotRuleHeights = new(StringComparer.Ordinal)
        {
            nameof(Globals.SpecialBlockHeight),                   // the supply block (mints up to 200M), not a rule
            nameof(Globals.V3Height),                             // Program.cs sets 0 on testnet after the config is read
            nameof(Globals.TXHeightRule4),                        // the nonce rule, dark on every network
            nameof(Globals.ShieldedSupplyCorrectionsThroughHeight), // mainnet history
            nameof(Globals.BtcOwnNodeRequiredHeight),             // signer behaviour (own Bitcoin node), not a rule of the chain; set per release
            nameof(Globals.MajorVerHeight),                       // which peers mainnet connects to before its V2 release, not a rule of the chain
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
        // A property, not a field: the field restore below does not put it back, and ApplyNetworkHeights sets it.
        private readonly long _priorVbtcPrivacyGate = Globals.VbtcPrivacyDisableHeight;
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
            Globals.VbtcPrivacyDisableHeight = _priorVbtcPrivacyGate;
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

        /// <summary>
        /// The slash corrections are empty on every network, Marigold's drill list included, and a list a node cannot apply
        /// as every node does stops it where the heights are applied: a malformed entry, one at or below the burn height (or
        /// with no burn height), an amount not above 0 or above the stake a burn takes at most, heights out of order, an
        /// offence corrected twice, one address corrected twice in one block. One address corrected at two blocks (a second
        /// burn after a correction) is a list a node applies.
        /// </summary>
        [Fact]
        public void SlashCorrections_AreEmptyEverywhere_AndAListANodeCannotApplyStopsIt()
        {
            Assert.Empty(Globals.SlashCorrectionsMainnet);
            Assert.Empty(Globals.SlashCorrectionsTestnet);
            Assert.Empty(Globals.CustomTestNetSlashCorrections);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Empty(Globals.SlashCorrections);
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Empty(Globals.SlashCorrections);

            const string a = "RAddressOfTheCorrectedValidator000";
            string Key(long h) => Services.SlashingEvidence.OffenceKey(a, Services.SlashingEvidence.AttestationKind, h);
            Services.SlashCorrection At(string key, long height, decimal amount = 5_000M, string address = a) => new(address, key, height, amount);
            var good = new[]
            {
                At(Key(1_000), 2_000), At(Services.SlashingEvidence.OffenceKey(a, Services.SlashingEvidence.ElectionKind, new string('e', 64), 1), 2_100, 0.5M),
                At(Services.SlashingEvidence.OffenceKey(a, Services.SlashingEvidence.FinalityDoubleKind, 7L), 2_200),
                At(Services.SlashingEvidence.OffenceKey(a, Services.SlashingEvidence.FinalitySurroundKind, 9L, 8L), 2_300),
            };
            Services.SlashCorrections.Validate(good, 1_500);
            Services.SlashCorrections.Validate(Array.Empty<Services.SlashCorrection>(), long.MaxValue);
            foreach (var bad in new[]
            {
                new[] { At(Key(1_000), 2_000, address: "") },
                new[] { At("", 2_000) },
                new[] { At(Services.SlashingEvidence.OffenceKey("ROther", Services.SlashingEvidence.AttestationKind, 1_000), 2_000) },
                new[] { At($"{a}|Downtime|1000", 2_000) },
                new[] { At(Key(1_000), 1_500) },
                new[] { At(Key(1_000), 2_000, 0M) },
                new[] { At(Key(1_000), 2_000, -1M) },
                new[] { At(Key(1_000), 2_000, 5_000.00000001M) },
                new[] { At(Key(1_000), 2_000), At(Key(1_100), 1_900) },
                new[] { At(Key(1_000), 2_000), At(Key(1_000), 2_100) },
                new[] { At(Key(1_000), 2_000), At(Key(1_100), 2_000) },
            })
                Assert.Throws<FormatException>(() => Services.SlashCorrections.Validate(bad, 1_500));
            Assert.Throws<FormatException>(() => Services.SlashCorrections.Validate(good, long.MaxValue));

            // A custom testnet's list is applied with its heights: with the burn height unset there, any entry stops the node.
            var priorCustom = Globals.CustomTestNetSlashCorrections;
            try
            {
                Globals.CustomTestNetSlashCorrections = new[] { At(Key(1_000), 2_000) };
                Globals.IsTestNet = true;
                Globals.IsCustomTestNet = true;
                Assert.Throws<FormatException>(() => Globals.ApplyNetworkHeights());
            }
            finally { Globals.CustomTestNetSlashCorrections = priorCustom; }
        }

        /// <summary>
        /// The resumes are empty on every network, Marigold's drill list included, and a list a node cannot apply as every
        /// node does stops it where the heights are applied: a resume at or below the burn height (or with no burn height),
        /// blocks not rising, a held burn with no address or a malformed offence, an offence listed twice, an address twice
        /// in one resume. A resume with no held burns, and one address in two resumes, are lists a node applies.
        /// </summary>
        [Fact]
        public void SlashResumes_AreEmptyEverywhere_AndAListANodeCannotApplyStopsIt()
        {
            Assert.Empty(Globals.SlashResumesMainnet);
            Assert.Empty(Globals.SlashResumesTestnet);
            Assert.Empty(Globals.CustomTestNetSlashResumes);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Empty(Globals.SlashResumes);
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Empty(Globals.SlashResumes);

            const string a = "RAddressOfTheHeldValidator00000000", b = "RAddressOfAnotherHeldValidator0000";
            string Key(string who, long h) => Services.SlashingEvidence.OffenceKey(who, Services.SlashingEvidence.AttestationKind, h);
            Services.SlashResume At(long height, params (string Who, string Key)[] held) => new(height, held.Select(x => new Services.SlashHeldBurn(x.Who, x.Key)).ToList());
            var good = new[]
            {
                At(2_000), At(2_100, (a, Key(a, 1_000)), (b, Key(b, 1_000))),
                At(2_200, (a, Services.SlashingEvidence.OffenceKey(a, Services.SlashingEvidence.FinalitySurroundKind, 9L, 8L))),
            };
            Services.SlashResumes.Validate(good, 1_500);
            Services.SlashResumes.Validate(Array.Empty<Services.SlashResume>(), long.MaxValue);
            foreach (var bad in new[]
            {
                new[] { At(1_500) },
                new[] { At(2_000), At(2_000) },
                new[] { At(2_000), At(1_900) },
                new[] { At(2_000, ("", Key(a, 1_000))) },
                new[] { At(2_000, (a, "")) },
                new[] { At(2_000, (a, Key(b, 1_000))) },
                new[] { At(2_000, (a, $"{a}|Downtime|1000")) },
                new[] { At(2_000, (a, Key(a, 1_000)), (a, Key(a, 1_100))) },
                new[] { At(2_000, (a, Key(a, 1_000))), At(2_100, (a, Key(a, 1_000))) },
            })
                Assert.Throws<FormatException>(() => Services.SlashResumes.Validate(bad, 1_500));
            Assert.Throws<FormatException>(() => Services.SlashResumes.Validate(good, long.MaxValue));

            // A custom testnet's list is applied with its heights: with the burn height unset there, any entry stops the node.
            var priorCustom = Globals.CustomTestNetSlashResumes;
            try
            {
                Globals.CustomTestNetSlashResumes = new[] { At(2_000) };
                Globals.IsTestNet = true;
                Globals.IsCustomTestNet = true;
                Assert.Throws<FormatException>(() => Globals.ApplyNetworkHeights());
            }
            finally { Globals.CustomTestNetSlashResumes = priorCustom; }
        }

        /// <summary>
        /// No offence burns without the ejection cap: on any network the attestation, election and finality burn heights are
        /// raised to the cap's height when a release sets them below it, all three are unset while the cap is, and a burn
        /// above the cap is left where it is.
        /// </summary>
        [Fact]
        public void NoBurnHeight_IsEverBelowTheEjectionCap()
        {
            void Apply(long cap, long burn, long election, long finality)
            {
                Globals.IsTestNet = false;
                Globals.IsCustomTestNet = false;
                (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
                (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.MembershipChainHeight, Globals.VreeActivationHeight) = (8_000_000L, 8_000_000L, 8_000_000L, 8_000_000L);
                (Globals.SlashableMessageV2Height, Globals.EvidenceRecordHeight, Globals.ReleaseProofHeight, Globals.ValidatorBondHeight) = (8_000_000L, 8_000_000L, 8_000_000L, 8_000_000L);
                (Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight) = (8_000_000L, 8_000_000L);
                Globals.SlashEjectionCapHeight = cap;
                (Globals.SlashBurnHeight, Globals.ElectionSlashBurnHeight, Globals.FinalitySlashBurnHeight) = (burn, election, finality);
                Globals.ApplyNetworkHeights();
            }

            Apply(9_100_000L, 9_020_000L, 9_030_000L, 9_040_000L);
            Assert.Equal((9_100_000L, 9_100_000L, 9_100_000L), (Globals.SlashBurnHeight, Globals.ElectionSlashBurnHeight, Globals.FinalitySlashBurnHeight));
            Assert.Equal(9_100_000L, Globals.SlashEjectionCapHeight);

            Apply(long.MaxValue, 9_020_000L, 9_030_000L, 9_040_000L);
            Assert.Equal((long.MaxValue, long.MaxValue, long.MaxValue), (Globals.SlashBurnHeight, Globals.ElectionSlashBurnHeight, Globals.FinalitySlashBurnHeight));

            Apply(9_000_000L, 9_050_000L, 9_060_000L, 9_070_000L);
            Assert.Equal((9_050_000L, 9_060_000L, 9_070_000L), (Globals.SlashBurnHeight, Globals.ElectionSlashBurnHeight, Globals.FinalitySlashBurnHeight));
            Assert.Equal(9_000_000L, Globals.SlashEjectionCapHeight);               // the cap itself is never moved

            // The cap at a burn height: both may be the same block.
            Apply(9_050_000L, 9_050_000L, 9_050_000L, 9_050_000L);
            Assert.Equal((9_050_000L, 9_050_000L, 9_050_000L), (Globals.SlashBurnHeight, Globals.ElectionSlashBurnHeight, Globals.FinalitySlashBurnHeight));
        }

        /// <summary>
        /// Marigold's ejection cap is its attestation burn height, so the clamp that keeps every burn height at or above the cap
        /// leaves Marigold's three burn heights exactly as set.
        /// </summary>
        [Fact]
        public void MarigoldsCap_IsItsBurnHeight_AndLeavesItsBurnHeightsWhereTheyAreSet()
        {
            Assert.Equal(Globals.CustomTestNetSlashBurnHeight, Globals.CustomTestNetSlashEjectionCapHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.True(Globals.IsCustomTestNet);
            Assert.Equal(Globals.CustomTestNetSlashEjectionCapHeight, Globals.SlashEjectionCapHeight);
            Assert.Equal(
                (Globals.CustomTestNetSlashBurnHeight, Globals.CustomTestNetElectionSlashBurnHeight, Globals.CustomTestNetFinalitySlashBurnHeight),
                (Globals.SlashBurnHeight, Globals.ElectionSlashBurnHeight, Globals.FinalitySlashBurnHeight));
            Assert.True(Globals.SlashBurnHeight < long.MaxValue);
        }

        /// <summary>
        /// A correction names its offence as evidence records it, every part present and well formed for its kind: a key with a
        /// part missing, a part too many, or a height, epoch, rung or hash that is not one stops the node at start, never a
        /// silent no-op at its block.
        /// </summary>
        [Theory]
        [InlineData("Attestation|1000", true)]
        [InlineData("Attestation|0", true)]
        [InlineData("Attestation|", false)]
        [InlineData("Attestation", false)]
        [InlineData("Attestation|x", false)]
        [InlineData("Attestation|-5", false)]
        [InlineData("Attestation|+5", false)]
        [InlineData("Attestation|05", false)]
        [InlineData("Attestation| 5", false)]
        [InlineData("Attestation|1.5", false)]
        [InlineData("Attestation|99999999999999999999", false)]
        [InlineData("Attestation|1000|7", false)]
        [InlineData("Election|HASH|2", true)]
        [InlineData("Election|HASH|0", true)]
        [InlineData("Election|HASH|", false)]
        [InlineData("Election|HASH", false)]
        [InlineData("Election||2", false)]
        [InlineData("Election|e|2", false)]
        [InlineData("Election|UPPERHASH|2", false)]
        [InlineData("Election|HASH|-1", false)]
        [InlineData("Election|HASH|r", false)]
        [InlineData("Election|HASH|2147483648", false)]
        [InlineData("Election|HASH|2|3", false)]
        [InlineData("FinalityDouble|7", true)]
        [InlineData("FinalityDouble|", false)]
        [InlineData("FinalityDouble", false)]
        [InlineData("FinalityDouble|seven", false)]
        [InlineData("FinalityDouble|7|8", false)]
        [InlineData("FinalitySurround|9|8", true)]
        [InlineData("FinalitySurround|9|", false)]
        [InlineData("FinalitySurround||8", false)]
        [InlineData("FinalitySurround|9", false)]
        [InlineData("FinalitySurround|9|x", false)]
        [InlineData("FinalitySurround|8|8", false)]
        [InlineData("FinalitySurround|8|9", false)]
        [InlineData("FinalitySurround|9|8|7", false)]
        [InlineData("attestation|1000", false)]
        public void SlashCorrections_AnOffenceKeyMissingOrMalformingAPart_StopsTheNode(string offence, bool taken)
        {
            const string a = "RAddressOfTheCorrectedValidator000";
            var key = $"{a}|{offence.Replace("UPPERHASH", new string('E', 64)).Replace("HASH", new string('e', 64))}";
            var list = new[] { new Services.SlashCorrection(a, key, 2_000, 5_000M) };
            if (taken)
            {
                Services.SlashCorrections.Validate(list, 1_500);
                Assert.Null(Services.SlashCorrections.OffenceKeyRefusal(a, key));
            }
            else
            {
                var refused = Assert.Throws<FormatException>(() => Services.SlashCorrections.Validate(list, 1_500));
                Assert.Contains("is not an offence of", refused.Message);
            }
        }

        /// <summary>
        /// The smallest position's hold on what a block leaves (a lock's remainder, a holder's position after the block) is
        /// unset on mainnet and the live testnet until a release sets it, and starts on Marigold above the blocks made
        /// before it.
        /// </summary>
        [Fact]
        public void TheVaultRemainderMinimum_IsUnsetOnMainnet_AndSetOnTheTestnets()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.VaultRemainderMinimumHeight);

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(420_700L, Globals.VaultRemainderMinimumHeight);

            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetVaultRemainderMinimumHeight, Globals.VaultRemainderMinimumHeight);
            Assert.True(Globals.VaultRemainderMinimumHeight > Globals.CustomTestNetTrustModelRepairHeight);
        }

        [Fact]
        public void Marigold_EveryRuleIsActiveBy401_ExceptRulesAddedWhileItRuns()
        {
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });

            Assert.True(Globals.IsCustomTestNet);
            Assert.Equal(401, Globals.CustomTestNetRulesHeight);
            // Rules added after Marigold was already running start at CustomTestNetInputRulesHeight instead (a past
            // height would judge blocks produced under the old rules); every other rule is active by 401.
            var addedWhileRunning = new[] { nameof(Globals.ExitFeeWorkHeight), nameof(Globals.SweepsInTurnHeight), nameof(Globals.ReserveSettlementHeight), nameof(Globals.SeatAnchorAgeHeight), nameof(Globals.PaymentNamedExactlyHeight), nameof(Globals.VoteIsTopicVoteHeight), nameof(Globals.VoterBalanceAlwaysHeight), nameof(Globals.SignedReserveWaitHeight), nameof(Globals.DrawByKeyHeight), nameof(Globals.CallBackCostHeight), nameof(Globals.RecoverySameAccountHeight), nameof(Globals.MembershipRunFormHeight), nameof(Globals.VaultShortfallSharedFromStartHeight), nameof(Globals.CanonicalInputHeight), nameof(Globals.RawDataVerbatimHeight), nameof(Globals.StrictDataReaderHeight), nameof(Globals.ContractBodyKeySpellingHeight), nameof(Globals.ContractRunLimitsHeight), nameof(Globals.VrfMixHeight), nameof(Globals.BridgeLockMinimumHeight), nameof(Globals.BridgeAllocationsArrayHeight), nameof(Globals.PoolUnlockCreditsAddressHeight), nameof(Globals.BridgeLockEvmAddressHeight), nameof(Globals.WithdrawalOwnScriptAttributionHeight), nameof(Globals.VaultLedgerHeight), nameof(Globals.PlonkKeyBoundRulesHeight), nameof(Globals.BridgeVotesBoundToAttemptHeight), nameof(Globals.BridgeAllocationsSignableHeight), nameof(Globals.BridgeLockPartMinimumHeight), nameof(Globals.ExitPartTakeoverHeight), nameof(Globals.BridgeBurnRefundHeight), nameof(Globals.ExitMinPayoutHeight), nameof(Globals.ExitPartRefundHeight), nameof(Globals.BaseCasterCatchUpHeight), nameof(Globals.MembershipChainHeight), nameof(Globals.BridgeExitFullReferenceHeight), nameof(Globals.ExitPartUnpaidRefundHeight), nameof(Globals.OrphanedPaymentBookingHeight), nameof(Globals.CanonicalSignatureHeight), nameof(Globals.BridgeVaultKeyFloorHeight), nameof(Globals.ReplacementRealSizeHeight), nameof(Globals.CertificateCheckBoundHeight), nameof(Globals.RetiredKeyHealthHeight), nameof(Globals.DataEdgeWhitespaceHeight), nameof(Globals.DataDatesAsTextHeight), nameof(Globals.DownloadCertificateHeight), nameof(Globals.VreeRungReplaceHeight), nameof(Globals.RewindMustDivergeHeight), nameof(Globals.ExitReopenFromVoidingBlockHeight), nameof(Globals.BtcTxMoneyRangeHeight), nameof(Globals.BtcHeaderLimitsHeight), nameof(Globals.FreezeRecreatedCoinHeight), nameof(Globals.ShownPaymentHoldsItsCoinsHeight), nameof(Globals.RekeyEligibleBeforeBlockHeight), nameof(Globals.SignerSetCapHeight), nameof(Globals.SignerEndorsementHeight), nameof(Globals.DepositMaturityHeight), nameof(Globals.RekeyCeremonyTimeHeight), nameof(Globals.VaultKeyPairHeight), nameof(Globals.SiblingKeyHeight), nameof(Globals.RekeyDueTimeHeight), nameof(Globals.RekeyDueTimeBackfillHeight), nameof(Globals.KeyAbovePairHeight), nameof(Globals.WithdrawalUniqueIdUnpaddedHeight), nameof(Globals.ExitBurnerRequiredHeight), nameof(Globals.SalePaymentsReadAsAppliedHeight), nameof(Globals.BridgeAllocationsDrawnHeight), nameof(Globals.ExitShareGivenBackHeight), nameof(Globals.SeatPopulationHeight), nameof(Globals.SeatRolesHeight), nameof(Globals.CeremonyStartSignedHeight), nameof(Globals.SlashableMessageV2Height), nameof(Globals.EvidenceRecordHeight), nameof(Globals.BaseBridgeV6Height), nameof(Globals.ReleaseProofHeight), nameof(Globals.SlashBurnHeight), nameof(Globals.ElectionSlashBurnHeight), nameof(Globals.DrawnCommitteeHeight), nameof(Globals.FinalityVoteHeight), nameof(Globals.FinalityEnforceHeight), nameof(Globals.FinalitySlashBurnHeight), nameof(Globals.SlashEjectionCapHeight), nameof(Globals.StaggerMoveOnHeight), nameof(Globals.UnsweptResponseHeight), nameof(Globals.MigrateFirstHeight), nameof(Globals.KeyShareHoldHeight), nameof(Globals.TrustModelRepairHeight), nameof(Globals.ContractReadLimitsHeight), nameof(Globals.VaultRemainderMinimumHeight), nameof(Globals.StrictBookingAttestationsHeight), nameof(Globals.VaultFiguresHeight), nameof(Globals.BridgeUnpayableBurnRefundHeight), nameof(Globals.CanonicalReadsHeight), nameof(Globals.TokenIconFormatHeight), nameof(Globals.SaleBuyerCapHeight), nameof(Globals.SharedCoinReplacementHeight), nameof(Globals.VaultUidBoundHeight), nameof(Globals.TakeoverPayoutBoundHeight), nameof(Globals.CoinBacksHeight), nameof(Globals.VaultBlockTotalExactHeight), nameof(Globals.DepthAtCreditHeight), nameof(Globals.ReplacedKeyCoinsHeight), nameof(Globals.VaultFeesBookedHeight), nameof(Globals.VaultChangingHandsHeight), nameof(Globals.SweepRateRingHeight), nameof(Globals.MembershipChainStartRequiredHeight), nameof(Globals.RekeyFloorStepHeight), nameof(Globals.CheckBlockHealthHeight), nameof(Globals.RekeyPackageHashRecordedHeight), nameof(Globals.StoredReadBudgetHeight), nameof(Globals.SaleEntriesPaymentsOnlyHeight), nameof(Globals.NftSaleFieldBoundHeight), nameof(Globals.VaultMadeWithinInputsHeight), nameof(Globals.MembershipUncarriedReplaceHeight), nameof(Globals.AttestationOutageSuspendHeight), nameof(Globals.RewriteRuleTypesHeight), nameof(Globals.UnplannableBurnRefundHeight), nameof(Globals.PrivateTxContractsNamedHeight), nameof(Globals.SweepAndStepAgreeHeight), nameof(Globals.NftPurchaseKeyCapHeight), nameof(Globals.WithdrawalGateBlockHeightHeight), nameof(Globals.CommitmentDefaultFieldsHeight), nameof(Globals.CsReportV3RulesHeight), nameof(Globals.BridgeLockIdClaimHeight), nameof(Globals.TransferInputsCapHeight), nameof(Globals.StalledReportEvidenceHeight), nameof(Globals.CommitmentFormatV3Height), nameof(Globals.BaseListReferenceRuleHeight), nameof(Globals.CeremonyLivenessHeight), nameof(Globals.ContractBlockReadBudgetHeight), nameof(Globals.VaultAccountingV3Height), nameof(Globals.BridgeBurnOutcomeHeight), nameof(Globals.BridgeGiveBackMinimumHeight), nameof(Globals.BaseBurnFloorHeight), nameof(Globals.ReportV3RemainderRulesHeight), nameof(Globals.BlockHashV2Height), nameof(Globals.ShieldContractsNamedHeight), nameof(Globals.PrivateTxEntryLimitsHeight), nameof(Globals.TransparentContractsNamedHeight), nameof(Globals.TypeDefinedFieldsHeight), nameof(Globals.S3CVaultMoveHeight), nameof(Globals.CommitmentAccumulatorHeight), nameof(Globals.ExitHolderControlHeight), nameof(Globals.ClockedReturnReferenceHeight), nameof(Globals.StoredBodyReadCountHeight), nameof(Globals.BackingFourInputsHeight), nameof(Globals.KeptSeatsHoldJoinsHeight), nameof(Globals.CeremonyStopCountsLeavingHeight), nameof(Globals.VaultPinBudgetHeight), nameof(Globals.ExpiredExitRefundHeight), nameof(Globals.TokenEntryBoundHeight), nameof(Globals.ExitCancelBeforePinHeight), nameof(Globals.WithdrawalMinimumHeight), nameof(Globals.MoveClosedOnChangeOfHandsHeight), nameof(Globals.HeldRowsTurnHeight), nameof(Globals.OwnerChangeTypesHeight), nameof(Globals.StoredReadOncePerBlockHeight), nameof(Globals.OutageRowsBoundHeight), nameof(Globals.ContractTextBoundHeight), nameof(Globals.SeatReturnsUnpacedHeight), nameof(Globals.MarkedReportCountsOnHeight), nameof(Globals.CoinsInValueOrderHeight), nameof(Globals.RecoveryTokensNamedHeight), nameof(Globals.RecoveryOverflowStaysHeight), nameof(Globals.ContractTextReadCountHeight), nameof(Globals.BtcEventProofHeight), nameof(Globals.ContractSendsPerReadHeight), nameof(Globals.SeatRollCallHeight), nameof(Globals.EarlyTermEndHeight), nameof(Globals.FinalityLeastVotesHeight), nameof(Globals.ExitClockTimeAwayHeight), nameof(Globals.SameBlockReadsHeight), nameof(Globals.KeyHoldersBySeatHeight), nameof(Globals.WithdrawalMatchBudgetHeight), nameof(Globals.WithdrawalWorkInTurnsHeight), nameof(Globals.CheckpointFoldHeight), nameof(Globals.SignedPaymentSettlesHeight), nameof(Globals.FinalityVotersRenewedHeight), nameof(Globals.BlockWriteLimitHeight), nameof(Globals.SignedExitPaymentSettlesHeight), nameof(Globals.KeyClassRecordedHeight), nameof(Globals.ConsumedBurnExitRefundHeight), nameof(Globals.CoinWaitsCountedHeight), nameof(Globals.TransactionsAsWrittenHeight), nameof(Globals.PaymentsOnOtherCoinsHeight), nameof(Globals.PaymentBookingsPerBlockHeight) };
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
            Assert.Equal(420_700L, Globals.StrictBookingAttestationsHeight);
            Assert.Equal(420_700L, Globals.TokenIconFormatHeight);
            Assert.Equal(420_700L, Globals.CanonicalReadsHeight);
            Assert.Equal(420_700L, Globals.BridgeUnpayableBurnRefundHeight);
            Assert.Equal(long.MaxValue, Globals.BtcOwnNodeRequiredHeight);   // signer behaviour, not set on any network yet
            // Version 11 sets the V2 height on the live testnet: a version 10 peer is still a peer below it, so the testnet
            // upgrades one node at a time, and from it a peer must run 11.
            Assert.Equal(11, Globals.SlashableMessageV2MajorVer);
            Assert.Equal(10, Globals.MinimumPeerMajorVersion(420_699L));
            Assert.Equal(11, Globals.MinimumPeerMajorVersion(420_700L));
        }

        public static IEnumerable<object[]> SeatGates() => new[]
        {
            new object[] { nameof(Globals.SeatPopulationHeight) }, new object[] { nameof(Globals.SeatRolesHeight) },
            new object[] { nameof(Globals.CeremonyStartSignedHeight) }, new object[] { nameof(Globals.SlashableMessageV2Height) },
            new object[] { nameof(Globals.EvidenceRecordHeight) }, new object[] { nameof(Globals.BaseBridgeV6Height) },
            new object[] { nameof(Globals.ReleaseProofHeight) }, new object[] { nameof(Globals.SlashBurnHeight) },
            new object[] { nameof(Globals.ElectionSlashBurnHeight) }, new object[] { nameof(Globals.SlashEjectionCapHeight) },
            new object[] { nameof(Globals.DrawnCommitteeHeight) }, new object[] { nameof(Globals.FinalityVoteHeight) },
            new object[] { nameof(Globals.FinalityEnforceHeight) }, new object[] { nameof(Globals.FinalitySlashBurnHeight) },
            new object[] { nameof(Globals.StaggerMoveOnHeight) },
            new object[] { nameof(Globals.UnsweptResponseHeight) },
            new object[] { nameof(Globals.MigrateFirstHeight) },
            new object[] { nameof(Globals.KeyShareHoldHeight) },
        };

        private static long Gate(string name) => (long)typeof(Globals).GetField(name, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        /// <summary>
        /// The seats and the rules built on them: each height is unset on mainnet; on the live testnet it is 378,500 (385,700
        /// for the burns and the key-share hold, a day later), except the signed ceremony start, which waits for the web wallet
        /// (#744); and Marigold's is its trust-model height (its burn height for the burns and the key-share hold), as a node
        /// sets them at start.
        /// </summary>
        [Theory]
        [MemberData(nameof(SeatGates))]
        public void TheSeatRules_AreUnsetOnMainnet_AndSetOnTheTestnets(string gate)
        {
            var burns = new[] { nameof(Globals.SlashBurnHeight), nameof(Globals.ElectionSlashBurnHeight), nameof(Globals.FinalitySlashBurnHeight), nameof(Globals.KeyShareHoldHeight), nameof(Globals.SlashEjectionCapHeight) };
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Gate(gate));

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.False(Globals.IsCustomTestNet);
            Assert.Equal(gate == nameof(Globals.CeremonyStartSignedHeight) ? long.MaxValue : burns.Contains(gate) ? 427_900L : 420_700L, Gate(gate));

            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.True(Globals.IsCustomTestNet);
            Assert.Equal(burns.Contains(gate) ? Globals.CustomTestNetSlashBurnRulesHeight : Globals.CustomTestNetTrustModelRulesHeight, Gate(gate));
        }

        /// <summary>
        /// The trust model's repairs start with the trust model itself on mainnet and the live testnet (0: every rule they
        /// gate acts only once the seats are on), and on Marigold, where the trust model already ran without them, only at the
        /// height its release sets.
        /// </summary>
        [Fact]
        public void TheRepairs_StartWithTheTrustModel_ExceptOnMarigold()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(0, Globals.TrustModelRepairHeight);

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(0, Globals.TrustModelRepairHeight);

            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetTrustModelRepairHeight, Globals.TrustModelRepairHeight);
            Assert.True(Globals.TrustModelRepairHeight > Globals.CustomTestNetTrustModelRulesHeight);
            // On a seat change point, so the seats' step at the gate is the first judged by the repairs.
            Assert.True(Services.ValidatorSeats.IsChangePoint(Globals.TrustModelRepairHeight));
            Assert.Equal(112_900, Globals.TrustModelRepairHeight);
        }

        /// <summary>The rules answering ChainSecurity's second report: unset on mainnet and the live testnet, and on Marigold
        /// from its one height for them, above the trust model's repairs.</summary>
        [Fact]
        public void ReportV2Rules_AreUnsetOnMainnet_AndStartTogetherOnTheTestnets()
        {
            var gates = new[] { nameof(Globals.VaultFiguresHeight), nameof(Globals.BridgeUnpayableBurnRefundHeight), nameof(Globals.CanonicalReadsHeight), nameof(Globals.TokenIconFormatHeight), nameof(Globals.SaleBuyerCapHeight), nameof(Globals.SharedCoinReplacementHeight), nameof(Globals.VaultUidBoundHeight), nameof(Globals.TakeoverPayoutBoundHeight), nameof(Globals.CoinBacksHeight), nameof(Globals.VaultBlockTotalExactHeight), nameof(Globals.DepthAtCreditHeight), nameof(Globals.ReplacedKeyCoinsHeight), nameof(Globals.VaultFeesBookedHeight), nameof(Globals.VaultChangingHandsHeight), nameof(Globals.SweepRateRingHeight), nameof(Globals.MembershipChainStartRequiredHeight), nameof(Globals.RekeyFloorStepHeight), nameof(Globals.CheckBlockHealthHeight), nameof(Globals.RekeyPackageHashRecordedHeight), /* v2 gates */ };
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            foreach (var gate in gates) Assert.Equal(long.MaxValue, Gate(gate));
            StartTestnetNode(new Config.Config { TestNet = true });
            foreach (var gate in gates) Assert.Equal(420_700L, Gate(gate));
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            foreach (var gate in gates) Assert.Equal(Globals.CustomTestNetReportV2RulesHeight, Gate(gate));
            Assert.True(Globals.CustomTestNetReportV2RulesHeight > Globals.CustomTestNetTrustModelRepairHeight);
        }

        /// <summary>The rules from the second check of those answers: unset on mainnet and the live testnet, and on Marigold
        /// from their one height, above the report's own rules.</summary>
        [Fact]
        public void SecondCheckRules_AreUnsetOnMainnet_AndStartTogetherOnTheTestnets()
        {
            var gates = new[] { nameof(Globals.StoredReadBudgetHeight), nameof(Globals.SaleEntriesPaymentsOnlyHeight), nameof(Globals.NftSaleFieldBoundHeight), nameof(Globals.VaultMadeWithinInputsHeight), nameof(Globals.MembershipUncarriedReplaceHeight), nameof(Globals.AttestationOutageSuspendHeight), nameof(Globals.RewriteRuleTypesHeight), nameof(Globals.UnplannableBurnRefundHeight), nameof(Globals.PrivateTxContractsNamedHeight), nameof(Globals.SweepAndStepAgreeHeight), nameof(Globals.NftPurchaseKeyCapHeight), nameof(Globals.WithdrawalGateBlockHeightHeight) };
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            foreach (var gate in gates) Assert.Equal(long.MaxValue, Gate(gate));
            StartTestnetNode(new Config.Config { TestNet = true });
            foreach (var gate in gates) Assert.Equal(420_700L, Gate(gate));
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            foreach (var gate in gates) Assert.Equal(Globals.CustomTestNetSecondCheckRulesHeight, Gate(gate));
            Assert.True(Globals.CustomTestNetSecondCheckRulesHeight > Globals.CustomTestNetReportV2RulesHeight);
            Assert.True(Globals.StoredReadBudgetHeight > Globals.ContractReadLimitsHeight);
        }

        /// <summary>The rules answering the outside review's third report: unset on mainnet, on the live testnet from the release
        /// set for 22 Dec 2026 (420,700) but the Base burn floor and the fields read by type, which stay unset there, and on
        /// Marigold from their one height, above the second check's rules.</summary>
        [Fact]
        public void ReportV3Rules_AreUnsetOnMainnet_SetOnTestnetButTwo_AndStartTogetherOnMarigold()
        {
            var gates = new[] { nameof(Globals.CsReportV3RulesHeight), nameof(Globals.BridgeLockIdClaimHeight), nameof(Globals.TransferInputsCapHeight), nameof(Globals.StalledReportEvidenceHeight), nameof(Globals.CommitmentFormatV3Height), nameof(Globals.BaseListReferenceRuleHeight), nameof(Globals.CeremonyLivenessHeight), nameof(Globals.ContractBlockReadBudgetHeight), nameof(Globals.VaultAccountingV3Height), nameof(Globals.BridgeBurnOutcomeHeight), nameof(Globals.BridgeGiveBackMinimumHeight), nameof(Globals.BaseBurnFloorHeight), nameof(Globals.ReportV3RemainderRulesHeight), nameof(Globals.BlockHashV2Height), nameof(Globals.ShieldContractsNamedHeight), nameof(Globals.PrivateTxEntryLimitsHeight), nameof(Globals.TransparentContractsNamedHeight), nameof(Globals.TypeDefinedFieldsHeight), nameof(Globals.S3CVaultMoveHeight), nameof(Globals.CommitmentAccumulatorHeight), nameof(Globals.ExitHolderControlHeight) };
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            foreach (var gate in gates) Assert.Equal(long.MaxValue, Gate(gate));
            StartTestnetNode(new Config.Config { TestNet = true });
            foreach (var gate in gates) Assert.Equal(gate is nameof(Globals.BaseBurnFloorHeight) or nameof(Globals.TypeDefinedFieldsHeight) ? long.MaxValue : 420_700L, Gate(gate));
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            foreach (var gate in gates) Assert.Equal(Globals.CustomTestNetReportV3RulesHeight, Gate(gate));
            Assert.True(Globals.CustomTestNetReportV3RulesHeight > Globals.CustomTestNetSecondCheckRulesHeight);
        }

        /// <summary>
        /// The report-v3 follow-up rules merged after Marigold's build rolled out at the V3 height: unset on mainnet, with the
        /// other report-v3 rules on testnet (420,700, not yet released), and on Marigold from a height of their own above the
        /// V3 height, so no block Marigold made before running them is judged by them.
        /// </summary>
        [Fact]
        public void ReportV3FollowUpRules_StartOnMarigoldAboveTheV3Height_AndWithTheOthersOnTestnet()
        {
            var gates = new[] { nameof(Globals.StoredBodyReadCountHeight), nameof(Globals.ClockedReturnReferenceHeight), nameof(Globals.KeptSeatsHoldJoinsHeight), nameof(Globals.BackingFourInputsHeight), nameof(Globals.CeremonyStopCountsLeavingHeight), nameof(Globals.VaultPinBudgetHeight), nameof(Globals.ExpiredExitRefundHeight), nameof(Globals.TokenEntryBoundHeight), nameof(Globals.ExitCancelBeforePinHeight), nameof(Globals.WithdrawalMinimumHeight), nameof(Globals.MoveClosedOnChangeOfHandsHeight), nameof(Globals.HeldRowsTurnHeight), nameof(Globals.OwnerChangeTypesHeight), nameof(Globals.StoredReadOncePerBlockHeight), nameof(Globals.OutageRowsBoundHeight) };
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            foreach (var gate in gates) Assert.Equal(long.MaxValue, Gate(gate));
            StartTestnetNode(new Config.Config { TestNet = true });
            foreach (var gate in gates) Assert.Equal(420_700L, Gate(gate));
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            foreach (var gate in gates) Assert.Equal(Globals.CustomTestNetReportV3FollowUpRulesHeight, Gate(gate));
            Assert.True(Globals.CustomTestNetReportV3FollowUpRulesHeight > Globals.CustomTestNetReportV3RulesHeight);
        }

        [Fact]
        public void ExitFeeWork_StartsOnlyOnMarigold_AfterHolderControlsAndCoinOrdering()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.ExitFeeWorkHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.ExitFeeWorkHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetExitFeeWorkHeight, Globals.ExitFeeWorkHeight);
            Assert.True(Globals.ExitFeeWorkHeight >= Globals.ExitHolderControlHeight);
            Assert.True(Globals.ExitFeeWorkHeight >= Globals.CoinsInValueOrderHeight);
            Assert.True(Globals.ExitFeeWorkHeight >= Globals.CommitmentDefaultFieldsHeight);
        }

        [Fact]
        public void ReserveSettlement_WaitsForRecoveryInTurns_AndStartsOnlyOnMarigold()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.ReserveSettlementHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.ReserveSettlementHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetReserveSettlementHeight, Globals.ReserveSettlementHeight);
            Assert.True(Globals.ReserveSettlementHeight >= Globals.BlockWriteLimitHeight);
            Assert.True(Globals.ReserveSettlementHeight >= Globals.SignedReserveWaitHeight);
        }

        [Fact]
        public void SweepsInTurn_StartOnlyOnMarigold_AfterCoinOrderingAndDefaultFields()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.SweepsInTurnHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.SweepsInTurnHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetSweepsInTurnHeight, Globals.SweepsInTurnHeight);
            Assert.True(Globals.SweepsInTurnHeight >= Globals.CoinsInValueOrderHeight);
            Assert.True(Globals.SweepsInTurnHeight >= Globals.CommitmentDefaultFieldsHeight);
        }

        [Fact]
        public void WithdrawalMatching_StartsAt261700OnMarigold_AndRemainsUnsetOnBothPublicNetworks()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.WithdrawalMatchBudgetHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.WithdrawalMatchBudgetHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(261_700L, Globals.WithdrawalMatchBudgetHeight);
            Assert.Equal(259_300L, Globals.CheckpointFoldHeight);
            Assert.Equal(259_300L, Globals.CoinsInValueOrderHeight);
        }

        /// <summary>What a block reads to tell how long coins wait is counted only where held rows keep their place, from WithdrawalMatchBudgetHeight.</summary>
        [Fact]
        public void CoinWaitsCounted_IsUnsetOnBothPublicNetworks_AndNeverStartsBeforeHeldRowsKeepTheirPlace()
        {
            var prior = (Globals.CoinWaitsCountedHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight);
            try
            {
                Globals.IsTestNet = false;
                Globals.IsCustomTestNet = false;
                Globals.ApplyNetworkHeights();
                Assert.Equal(long.MaxValue, Globals.CoinWaitsCountedHeight);
                foreach (var (held, starts) in new[] { (700L, 700L), (400L, 500L), (long.MaxValue, long.MaxValue) })
                {
                    (Globals.CoinWaitsCountedHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = (500, held, 1, 1);
                    Globals.ApplyNetworkHeights();
                    Assert.Equal(starts, Globals.CoinWaitsCountedHeight);
                }
                StartTestnetNode(new Config.Config { TestNet = true });
                Assert.Equal(long.MaxValue, Globals.CoinWaitsCountedHeight);
                StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
                Assert.Equal(Globals.CustomTestNetCoinWaitsCountedHeight, Globals.CoinWaitsCountedHeight);
                Assert.True(Globals.CoinWaitsCountedHeight >= Globals.WithdrawalMatchBudgetHeight);
            }
            finally { (Globals.CoinWaitsCountedHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = prior; }
        }

        /// <summary>
        /// Bonds funded by the seat anchor are aged at once from the start on mainnet, where no seats have started yet; not on testnet, where they
        /// started without it; and from a change point after the first seats on Marigold. On all three the anchor is before the first seats.
        /// </summary>
        [Fact]
        public void SeatAnchorAge_IsOnFromTheStartOnMainnet_UnsetOnTestnet_AndStartsAtALaterChangePointOnMarigold()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(0, Globals.SeatAnchorAgeHeight);
            Assert.True(Globals.SeatAnchorHeight < Globals.SeatPopulationHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.SeatAnchorAgeHeight);
            Assert.True(Globals.SeatAnchorHeight < Globals.SeatPopulationHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(262_900, Globals.SeatAnchorAgeHeight);
            Assert.True(Globals.SeatAnchorAgeHeight > Globals.SeatPopulationHeight);
            Assert.True(Services.ValidatorSeats.IsChangePoint(Globals.SeatAnchorAgeHeight));
            Assert.True(Globals.SeatAnchorHeight < Globals.SeatPopulationHeight);
        }

        /// <summary>
        /// The report-v4 rules: unset on mainnet and testnet until a release sets them, but the count of the text read, which
        /// testnet has from 462,800, and together on Marigold from a height of their own above the report-v3 follow-up rules'.
        /// </summary>
        [Fact]
        public void ReportV4Rules_AreUnsetOnMainnet_AndOnTestnetButTheReadCount_AndStartTogetherOnMarigold()
        {
            var gates = new[] { nameof(Globals.ContractTextBoundHeight), nameof(Globals.SeatReturnsUnpacedHeight), nameof(Globals.MarkedReportCountsOnHeight), nameof(Globals.CoinsInValueOrderHeight), nameof(Globals.RecoveryTokensNamedHeight), nameof(Globals.RecoveryOverflowStaysHeight), nameof(Globals.ContractTextReadCountHeight), nameof(Globals.BtcEventProofHeight), nameof(Globals.ContractSendsPerReadHeight), nameof(Globals.SeatRollCallHeight), nameof(Globals.EarlyTermEndHeight), nameof(Globals.CheckpointFoldHeight) };
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            foreach (var gate in gates) Assert.Equal(long.MaxValue, Gate(gate));
            StartTestnetNode(new Config.Config { TestNet = true });
            foreach (var gate in gates) Assert.Equal(gate == nameof(Globals.ContractTextReadCountHeight) ? 462_800L : long.MaxValue, Gate(gate));
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            foreach (var gate in gates) Assert.Equal(Globals.CustomTestNetReportV4RulesHeight, Gate(gate));
            Assert.True(Globals.CustomTestNetReportV4RulesHeight > Globals.CustomTestNetReportV3FollowUpRulesHeight);
        }

        /// <summary>
        /// The budget a judged read has (StoredReadBudgetHeight) and the rule that refuses code which catches a limit of it
        /// (ContractTextReadCountHeight) belong together: a network with the first and not the second can judge a contract by
        /// another answer than its apply has. So do the limits of one run (ContractRunLimitsHeight), which the rules for a vault's
        /// code read it within. Mainnet, which has none of them yet, gives all three the same height, and a network that set the
        /// others before the read count existed has that set. It comes before none of the heights it counts with, on any network.
        /// </summary>
        [Fact]
        public void TheReadCount_StartsWithTheRunLimitsAndTheReadBudgetOnMainnet_AndIsSetWhereverTheBudgetIs()
        {
            void HoldsHere()
            {
                Assert.True(Globals.StoredReadBudgetHeight == long.MaxValue || Globals.ContractTextReadCountHeight < long.MaxValue);
                foreach (var before in new[] { nameof(Globals.StoredReadBudgetHeight), nameof(Globals.ContractReadLimitsHeight), nameof(Globals.ContractRunLimitsHeight), nameof(Globals.PathAuditRulesHeight), nameof(Globals.BitcoinAttestationHeight) })
                    Assert.True(Globals.ContractTextReadCountHeight >= Gate(before), before);
            }
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight);
            Assert.Equal(Globals.ContractRunLimitsHeight, Globals.ContractTextReadCountHeight);
            HoldsHere();
            StartTestnetNode(new Config.Config { TestNet = true });
            HoldsHere();
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            HoldsHere();
        }

        /// <summary>
        /// On mainnet the rules that keep a state row within its size limit (CsReportV3RulesHeight, TokenEntryBoundHeight, the
        /// NFT purchase-key and sale-field bounds, the vault ledger's move to one row per holder) start no later than an
        /// incomplete apply stops the chain (EvidenceRecordHeight): set later, they are moved to it; set earlier, they stay.
        /// ContractTextBoundHeight is one of them.
        /// The NFT bounds also start with the report-v3 rules, and the sale-field bound no later than the listing-key rule.
        /// Testnet keeps its own values.
        /// </summary>
        [Fact]
        public void OnMainnet_TheRowSizeRules_StartNoLaterThanTheEvidenceHeight()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.SlashableMessageV2Height = Globals.CanonicalSignatureHeight = Globals.DataDatesAsTextHeight = Globals.EvidenceRecordHeight = 5_000_000;
            Globals.CsReportV3RulesHeight = 6_000_000;
            Globals.TokenEntryBoundHeight = Globals.ContractTextBoundHeight = long.MaxValue;
            Globals.NftPurchaseKeyCapHeight = Globals.NftSaleFieldBoundHeight = Globals.VaultLedgerHeight = long.MaxValue;
            Globals.SaleListingKeyHeight = long.MaxValue;
            Globals.ApplyNetworkHeights();
            Assert.Equal(5_000_000, Globals.EvidenceRecordHeight);
            Assert.Equal(5_000_000, Globals.CsReportV3RulesHeight);
            Assert.Equal(5_000_000, Globals.TokenEntryBoundHeight);
            Assert.Equal(5_000_000, Globals.ContractTextBoundHeight);
            Assert.Equal(5_000_000, Globals.NftPurchaseKeyCapHeight);                           // the other row bounds too
            Assert.Equal(5_000_000, Globals.NftSaleFieldBoundHeight);
            Assert.Equal(5_000_000, Globals.VaultLedgerHeight);
            Globals.CsReportV3RulesHeight = 4_000_000;
            Globals.ApplyNetworkHeights();
            Assert.Equal(4_000_000, Globals.CsReportV3RulesHeight);
            Assert.Equal(4_000_000, Globals.NftPurchaseKeyCapHeight);                           // the NFT bounds ride with report-v3
            Assert.Equal(4_000_000, Globals.NftSaleFieldBoundHeight);
            Globals.SaleListingKeyHeight = 3_000_000;
            Globals.ApplyNetworkHeights();
            Assert.Equal(3_000_000, Globals.NftSaleFieldBoundHeight);                           // never after the listing-key rule
            Assert.Equal(4_000_000, Globals.NftPurchaseKeyCapHeight);

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(Globals.CsReportV3RulesTestnetHeight, Globals.CsReportV3RulesHeight);
            Assert.Equal(Globals.TokenEntryBoundTestnetHeight, Globals.TokenEntryBoundHeight);
        }

        /// <summary>
        /// The Base burn floor (#936) refuses burns below its block from its height: set without a block (0), it refuses none,
        /// and a height below the seat roles' is raised to theirs without a word, so burns before it are unprotected. On
        /// mainnet and testnet a height that is set names a floor block above 0 and is not moved by that raise. Unset, as
        /// today, nothing is checked; the release that sets it for the restarted mainnet must set both.
        /// </summary>
        [Fact]
        public void ABaseBurnFloorSetOnMainnetOrTestnet_NamesItsFloorBlock_AndIsNotRaisedToTheSeatRoles()
        {
            foreach (var testnet in new[] { false, true })
            {
                var declared = testnet ? Globals.BaseBurnFloorTestnetHeight : Globals.BaseBurnFloorHeight;
                if (testnet) StartTestnetNode(new Config.Config { TestNet = true });
                else
                {
                    Globals.IsTestNet = false;
                    Globals.IsCustomTestNet = false;
                    Globals.ApplyNetworkHeights();
                }
                if (declared == long.MaxValue) continue;
                Assert.True(Globals.BaseBurnFloorBlock > 0, $"{(testnet ? "testnet" : "mainnet")}: the Base burn floor is set at {declared} with no floor block");
                Assert.Equal(declared, Globals.BaseBurnFloorHeight);
            }
        }

        /// <summary>
        /// The bridge rule of Globals.TypeDefinedFieldsHeight reads Data as BridgeIntraBlockGuard.TryRegister read it, which keeps
        /// date-shaped values as written only from Globals.CanonicalReadsHeight: on every network it starts no earlier.
        /// </summary>
        [Fact]
        public void TheTypeDefinedFieldsRule_StartsNoEarlierThanTheCanonicalReads_OnEveryNetwork()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.True(Globals.TypeDefinedFieldsHeight >= Globals.CanonicalReadsHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.True(Globals.TypeDefinedFieldsHeight >= Globals.CanonicalReadsHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.True(Globals.TypeDefinedFieldsHeight >= Globals.CanonicalReadsHeight);
            Assert.Equal(Globals.CustomTestNetReportV3RulesHeight, Globals.TypeDefinedFieldsHeight);
        }

        /// <summary>The checkpoint commitment's default-fields rule: unset on mainnet, with finality votes on the live testnet,
        /// and on Marigold with the second-check rules.</summary>
        [Fact]
        public void TheCommitmentDefaultFieldsRule_IsUnsetOnMainnet_StartsWithFinalityVotesOnTestnet_AndWithTheSecondCheckRulesOnMarigold()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.CommitmentDefaultFieldsHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(420_700L, Globals.CommitmentDefaultFieldsHeight);
            Assert.Equal(Globals.FinalityVoteHeight, Globals.CommitmentDefaultFieldsHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetSecondCheckRulesHeight, Globals.CommitmentDefaultFieldsHeight);
        }

        /// <summary>
        /// The limits on reading a transaction's contract bodies in a block are unset on mainnet and the live testnet until
        /// a release sets them, and start on Marigold above the blocks made before them.
        /// </summary>
        [Fact]
        public void TheContractReadLimits_AreUnsetOnMainnet_AndSetOnTheTestnets()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.ContractReadLimitsHeight);

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(420_700L, Globals.ContractReadLimitsHeight);

            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetContractReadLimitsHeight, Globals.ContractReadLimitsHeight);
            Assert.True(Globals.ContractReadLimitsHeight > Globals.CustomTestNetTrustModelRepairHeight);
        }

        /// <summary>
        /// Marigold seats its first P from the bonds funded by its own anchor, a block already mined, and not from the live
        /// testnet's 0: with that, no bond qualified and the first P was empty.
        /// </summary>
        [Fact]
        public void Marigold_SeatsItsFirstP_FromItsOwnAnchor()
        {
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(Globals.SeatAnchorTestnetHeight, Globals.SeatAnchorHeight);
            Assert.Equal(357_115L, Globals.SeatAnchorHeight);   // the live testnet's tip on 13 December 2026, a block already mined
            Assert.InRange(Globals.SeatAnchorHeight, 1, Globals.SeatPopulationHeight - 1);

            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetSeatAnchorHeight, Globals.SeatAnchorHeight);
            Assert.InRange(Globals.SeatAnchorHeight, 1, Globals.SeatPopulationHeight - 1);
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
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            Globals.SlashEjectionCapHeight = 8_000_000L;   // the cap below every burn: the burns keep their own order
            Globals.ApplyNetworkHeights();

            Assert.Equal(9_000_000L, Globals.SeatPopulationHeight);
            Assert.Equal(9_000_000L, Globals.SeatRolesHeight);
            Assert.Equal(9_100_000L, Globals.EvidenceRecordHeight);
            Assert.Equal(9_000_000L, Globals.BaseBridgeV6Height);
        }

        /// <summary>
        /// Slashing's gates keep their order whatever heights a release gives them: a release proof only on the text that
        /// carries it, evidence only once data keeps its dates as text and signatures have one spelling, a burn only once
        /// evidence is recorded, an election record burned only once an attestation is.
        /// </summary>
        [Fact]
        public void TheSlashingGates_KeepTheirOrder_WhenAReleaseSetsThemOutOfOrder()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.SlashableMessageV2Height = 9_100_000L;
            Globals.ReleaseProofHeight = 9_000_000L;
            Globals.EvidenceRecordHeight = 9_200_000L;
            Globals.SlashBurnHeight = 9_150_000L;
            Globals.ElectionSlashBurnHeight = 9_000_000L;
            Globals.MembershipChainHeight = 8_000_000L;
            Globals.KeyShareHoldHeight = 9_000_000L;
            Globals.MigrateFirstHeight = 9_000_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            Globals.SlashEjectionCapHeight = 8_000_000L;   // the cap below every burn: the burns keep their own order
            Globals.ApplyNetworkHeights();

            Assert.Equal(9_100_000L, Globals.ReleaseProofHeight);
            Assert.Equal(9_200_000L, Globals.EvidenceRecordHeight);
            Assert.Equal(9_200_000L, Globals.SlashBurnHeight);
            Assert.Equal(9_200_000L, Globals.ElectionSlashBurnHeight);
            Assert.Equal(9_200_000L, Globals.KeyShareHoldHeight);       // the key-share hold never before the burn

            // Nor before a leaving seat migrates first (unset there, unset here); the migrate-first height does not move.
            Globals.MigrateFirstHeight = 9_400_000L;
            Globals.KeyShareHoldHeight = 9_250_000L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(9_400_000L, Globals.KeyShareHoldHeight);
            Assert.Equal(9_400_000L, Globals.MigrateFirstHeight);
            Globals.MigrateFirstHeight = 9_000_000L;
            Globals.KeyShareHoldHeight = 9_250_000L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(9_250_000L, Globals.KeyShareHoldHeight);
            Assert.Equal(9_000_000L, Globals.MigrateFirstHeight);
            Globals.MigrateFirstHeight = long.MaxValue;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.KeyShareHoldHeight);

            // Evidence set below either data rule moves up to the later of the two, and the burns with it; neither rule moves.
            Globals.EvidenceRecordHeight = 9_200_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (9_250_000L, 9_300_000L);
            Globals.ApplyNetworkHeights();
            Assert.Equal(9_300_000L, Globals.EvidenceRecordHeight);
            Assert.Equal((9_250_000L, 9_300_000L), (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight));
            Assert.Equal(9_300_000L, Globals.SlashBurnHeight);
            Assert.Equal(9_300_000L, Globals.ElectionSlashBurnHeight);
            Globals.EvidenceRecordHeight = 9_200_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (9_350_000L, 9_300_000L);
            Globals.ApplyNetworkHeights();
            Assert.Equal(9_350_000L, Globals.EvidenceRecordHeight);
        }

        /// <summary>
        /// The holders of a key count by the seats' roll call no earlier than a seat that asked to leave is told apart
        /// (MigrateFirstHeight), and than the electors can end a committee's term (EarlyTermEndHeight), whatever heights a release gives them: with
        /// one of those unset the rule is off.
        /// </summary>
        [Theory]
        [InlineData(nameof(Globals.MigrateFirstHeight), nameof(Globals.EarlyTermEndHeight))]
        [InlineData(nameof(Globals.EarlyTermEndHeight), nameof(Globals.MigrateFirstHeight))]
        public void KeyHoldersCountBySeat_NoEarlierThanALeavingSeatMigratesFirst_AndATermCanBeEnded(string needed, string other)
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            foreach (var gate in new[] { nameof(Globals.SeatPopulationHeight), nameof(Globals.SeatRolesHeight), nameof(Globals.SlashableMessageV2Height), nameof(Globals.EvidenceRecordHeight),
                         nameof(Globals.CanonicalSignatureHeight), nameof(Globals.DataDatesAsTextHeight), nameof(Globals.FinalityVoteHeight), nameof(Globals.FinalityEnforceHeight),
                         nameof(Globals.SeatReturnsUnpacedHeight), nameof(Globals.BtcEventProofHeight), nameof(Globals.CeremonyLivenessHeight), nameof(Globals.SweepAndStepAgreeHeight),
                         nameof(Globals.MembershipChainHeight), nameof(Globals.VreeActivationHeight), nameof(Globals.DrawnCommitteeHeight), nameof(Globals.MembershipUncarriedReplaceHeight) })
                typeof(Globals).GetField(gate)!.SetValue(null, 9_000_000L);
            foreach (var (height, starts) in new[] { (9_300_000L, 9_300_000L), (9_100_000L, 9_200_000L), (long.MaxValue, long.MaxValue) })
            {
                (Globals.SeatRollCallHeight, Globals.KeyHoldersBySeatHeight) = (9_050_000L, 9_200_000L);
                typeof(Globals).GetField(other)!.SetValue(null, 9_100_000L);
                typeof(Globals).GetField(needed)!.SetValue(null, height);
                Globals.ApplyNetworkHeights();
                Assert.Equal(starts, Globals.KeyHoldersBySeatHeight);
                Assert.Equal((9_050_000L, height), (Globals.SeatRollCallHeight, (long)typeof(Globals).GetField(needed)!.GetValue(null)!));
            }
        }

        /// <summary>
        /// Drawn committees and finality keep their order whatever heights a release gives them: a committee is drawn only
        /// from seats the roles read, under the membership chain and the election; votes only once the seats, the chain's
        /// name and evidence are live; nothing acts on finality before it is recorded; a finality vote burns only once an
        /// attestation does.
        /// </summary>
        [Fact]
        public void DrawnCommitteeAndFinalityGates_KeepTheirOrder_WhenAReleaseSetsThemOutOfOrder()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.SeatPopulationHeight = 9_000_000L;
            Globals.SeatRolesHeight = 9_010_000L;
            Globals.MembershipChainHeight = 9_020_000L;
            Globals.SlashableMessageV2Height = 9_030_000L;
            Globals.EvidenceRecordHeight = 9_040_000L;
            Globals.SlashBurnHeight = 9_090_000L;
            (Globals.ReleaseProofHeight, Globals.ValidatorBondHeight) = (9_000_000L, 9_000_000L);
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            Globals.SlashEjectionCapHeight = 8_000_000L;   // the cap below every burn: the burns keep their own order
            Globals.DrawnCommitteeHeight = 9_015_000L;
            Globals.FinalityVoteHeight = 9_035_000L;
            Globals.FinalityEnforceHeight = 9_000_000L;
            Globals.FinalitySlashBurnHeight = 9_050_000L;
            Globals.ApplyNetworkHeights();

            Assert.Equal(9_020_000L, Globals.DrawnCommitteeHeight);
            Assert.Equal(9_040_000L, Globals.FinalityVoteHeight);
            Assert.Equal(9_040_000L, Globals.FinalityEnforceHeight);
            Assert.Equal(9_090_000L, Globals.FinalitySlashBurnHeight);
        }

        /// <summary>
        /// Each prerequisite holds the new gates back on its own: the draw behind the seats' roles, the membership chain and
        /// the election; votes behind the seats' roles, the V2 messages and evidence; the finality burn behind the
        /// attestation burn. In each case that prerequisite alone is the highest.
        /// </summary>
        [Theory]
        [InlineData("SeatRoles")]
        [InlineData("MembershipChain")]
        [InlineData("Vree")]
        [InlineData("V2")]
        [InlineData("Evidence")]
        [InlineData("SlashBurn")]
        public void EachPrerequisite_HoldsTheDrawnCommitteeAndFinalityGatesBack(string highest)
        {
            const long low = 9_000_000L, top = 9_500_000L;
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            Globals.SlashEjectionCapHeight = 8_000_000L;   // the cap below every burn: the burns keep their own order
            Globals.SeatPopulationHeight = low;
            Globals.SeatRolesHeight = highest == "SeatRoles" ? top : low;
            Globals.MembershipChainHeight = highest == "MembershipChain" ? top : low;
            Globals.VreeActivationHeight = highest == "Vree" ? top : low;
            Globals.SlashableMessageV2Height = highest == "V2" ? top : low;
            Globals.EvidenceRecordHeight = highest == "Evidence" ? top : low;
            Globals.SlashBurnHeight = highest == "SlashBurn" ? top : low;
            (Globals.ReleaseProofHeight, Globals.ValidatorBondHeight) = (low, low);
            Globals.DrawnCommitteeHeight = low;
            Globals.FinalityVoteHeight = low;
            Globals.FinalityEnforceHeight = low;
            Globals.FinalitySlashBurnHeight = low;
            Globals.ApplyNetworkHeights();

            var drawHeldBack = highest is "SeatRoles" or "MembershipChain" or "Vree";
            var votesHeldBack = highest is "SeatRoles" or "V2" or "Evidence";
            Assert.Equal(drawHeldBack ? top : low, Globals.DrawnCommitteeHeight);
            Assert.Equal(votesHeldBack ? top : low, Globals.FinalityVoteHeight);
            Assert.Equal(votesHeldBack ? top : low, Globals.FinalityEnforceHeight);
            // The finality burn follows the attestation burn wherever the attestation burn's own order puts it.
            Assert.Equal(Math.Max(votesHeldBack ? top : low, Globals.SlashBurnHeight), Globals.FinalitySlashBurnHeight);
        }

        /// <summary>A term is ended early only where a node that goes over to the elected branch also lets go of the records of the branch it leaves, whatever a release sets.</summary>
        [Fact]
        public void TheEarlyEndOfATerm_StartsNoEarlierThanAnUncarriedRecordIsReplaced()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            const long low = 9_000_000L, top = 9_500_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.MembershipChainHeight, Globals.VreeActivationHeight) = (low, low, low, low);
            (Globals.SlashableMessageV2Height, Globals.EvidenceRecordHeight, Globals.DrawnCommitteeHeight, Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight) = (low, low, low, low, low);
            (Globals.SeatReturnsUnpacedHeight, Globals.BtcEventProofHeight, Globals.SeatRollCallHeight, Globals.EarlyTermEndHeight) = (low, low, low, low);
            Globals.MembershipUncarriedReplaceHeight = top;
            Globals.ApplyNetworkHeights();
            Assert.True(Math.Max(Globals.SeatRollCallHeight, Globals.DrawnCommitteeHeight) < top);
            Assert.Equal(top, Globals.EarlyTermEndHeight);
        }

        [Fact]
        public void RecoveryToTheSameAccount_IsSetOnlyOnMarigold()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.RecoverySameAccountHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.RecoverySameAccountHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetRecoverySameAccountHeight, Globals.RecoverySameAccountHeight);
            Assert.True(Globals.RecoverySameAccountHeight > Globals.CsReportV3RulesHeight);
        }

        [Fact]
        public void WhatACallBackCosts_IsLimitedInBlocksOnlyOnMarigold()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.CallBackCostHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.CallBackCostHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetCallBackCostHeight, Globals.CallBackCostHeight);
            Assert.True(Globals.CallBackCostHeight > Globals.CustomTestNetReportV4RulesHeight);
        }

        /// <summary>Every caster of a network needs the build before the height: it is set where the build rolls out, and until then the electors hold no reserve's call against a committee.</summary>
        [Fact]
        public void TheDrawByAValidatorsKey_IsUnsetOnEveryNetwork()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.DrawByKeyHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.DrawByKeyHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(long.MaxValue, Globals.DrawByKeyHeight);
        }

        [Fact]
        public void AVotersBalanceIsAskedForInEveryBlock_OnlyOnMarigold()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.VoterBalanceAlwaysHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.VoterBalanceAlwaysHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetVoterBalanceAlwaysHeight, Globals.VoterBalanceAlwaysHeight);
            Assert.True(Globals.VoterBalanceAlwaysHeight > Globals.CustomTestNetReportV4RulesHeight);
        }

        [Fact]
        public void AVoteIsATopicVote_OnlyOnMarigold_AndNeverBeforeTopicIdsArePlain()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.VoteIsTopicVoteHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.VoteIsTopicVoteHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetVoteIsTopicVoteHeight, Globals.VoteIsTopicVoteHeight);
            Assert.True(Globals.VoteIsTopicVoteHeight > Globals.CustomTestNetReportV4RulesHeight);
            Assert.True(Globals.VoteIsTopicVoteHeight >= Globals.PathAuditRulesHeight);
        }

        /// <summary>
        /// The height from which a block commits to its transactions as they are written: unset on mainnet and testnet until a release sets
        /// it, Marigold's own, and on every network never before amounts have one spelling in a transaction's own hash.
        /// </summary>
        [Fact]
        public void BlocksCommitToTheirTransactionsAsWritten_NoEarlierThanAmountsHaveOneSpelling()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.TransactionsAsWrittenHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.TransactionsAsWrittenHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetTransactionsAsWrittenHeight, Globals.TransactionsAsWrittenHeight);
            Assert.True(Globals.TransactionsAsWrittenHeight > Globals.CustomTestNetFinalityVotersRenewedHeight);
            Assert.True(Globals.TransactionsAsWrittenHeight >= Globals.CanonicalInputHeight);

            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            foreach (var (set, amounts, starts) in new[] { (100L, 500L, 500L), (900L, 500L, 900L), (0L, 0L, 0L), (100L, long.MaxValue, long.MaxValue) })
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight) = (set, amounts);
                Globals.ApplyNetworkHeights();
                Assert.Equal(starts, Globals.TransactionsAsWrittenHeight);
            }
        }

        [Fact]
        public void PaymentsOnOtherCoinsAreTakenAsSuch_OnlyOnMarigold_AfterTheRulesThatSettleBySignedPayments()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.PaymentsOnOtherCoinsHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.PaymentsOnOtherCoinsHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetPaymentsOnOtherCoinsHeight, Globals.PaymentsOnOtherCoinsHeight);
            Assert.True(Globals.PaymentsOnOtherCoinsHeight > Globals.SignedExitPaymentSettlesHeight);
        }

        [Fact]
        public void PaymentsWaitBetweenSignedCheckpoints_OnlyOnMarigold_AndNeverBeforeTheRulesThatNeeds()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.SignedReserveWaitHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.SignedReserveWaitHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetSignedReserveWaitHeight, Globals.SignedReserveWaitHeight);
            Assert.True(Globals.SignedReserveWaitHeight > Math.Max(Globals.EarlyTermEndHeight, Globals.FinalityLeastVotesHeight));
        }

        [Fact]
        public void TheFormOfARunsRecords_IsUnsetOnMainnetAndTestnet_AndStartsWithTheMembershipChainRunningOnMarigold()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.MembershipRunFormHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.MembershipRunFormHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetMembershipRunFormHeight, Globals.MembershipRunFormHeight);
            Assert.True(Globals.MembershipRunFormHeight > new[] { Globals.MembershipChainHeight, Globals.CanonicalSignatureHeight }.Max());
        }

        /// <summary>Vault key rows keep their vault's class from a height unset on mainnet and testnet until a release sets it, and Marigold's own.</summary>
        [Fact]
        public void KeyRowsKeepTheirVaultsClass_FromAHeightUnsetOnMainnetAndTestnet_AndMarigoldsOwn()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.KeyClassRecordedHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.KeyClassRecordedHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetKeyClassRecordedHeight, Globals.KeyClassRecordedHeight);
        }

        /// <summary>
        /// The height from which shares are paid back and withdrawals closed in turns: unset on mainnet and testnet until a release sets it,
        /// and on every network never before the matching budget, whose order tags and block budget it goes on by.
        /// </summary>
        [Fact]
        public void TheWithdrawalWorkInTurns_StartsNoEarlierThanTheMatchBudget()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.WithdrawalWorkInTurnsHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.WithdrawalWorkInTurnsHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetWithdrawalWorkInTurnsHeight, Globals.WithdrawalWorkInTurnsHeight);
            Assert.True(Globals.WithdrawalWorkInTurnsHeight > Globals.WithdrawalMatchBudgetHeight);

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            (Globals.WithdrawalWorkInTurnsHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = (100, 500, 100, 100);
            Globals.ApplyNetworkHeights();
            Assert.Equal(500, Globals.WithdrawalWorkInTurnsHeight);
            (Globals.WithdrawalWorkInTurnsHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = (900, 500, 100, 100);
            Globals.ApplyNetworkHeights();
            Assert.Equal(900, Globals.WithdrawalWorkInTurnsHeight);
        }

        /// <summary>
        /// The height of the limit on what a block makes the nodes write: unset on mainnet and testnet until a release sets it, and on every
        /// network never before the ledgers are kept beside their contracts, nor before the rules a recovery moves its parts by.
        /// </summary>
        [Fact]
        public void TheLimitOnWhatABlockWrites_StartsNoEarlierThanWhatItBuildsOn()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.BlockWriteLimitHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.BlockWriteLimitHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetBlockWriteLimitHeight, Globals.BlockWriteLimitHeight);
            Assert.True(Globals.BlockWriteLimitHeight > new[] { Globals.VaultLedgerHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.CoinsInValueOrderHeight }.Max());

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            const long low = 9_000_000L, late = 9_700_000L;
            Globals.EvidenceRecordHeight = long.MaxValue;                                         // (as mainnet has it: Marigold's would bring the others down)
            foreach (var after in new Action<long>[]
            {
                h => Globals.VaultLedgerHeight = h, h => Globals.CsReportV3RulesHeight = h, h => Globals.RecoveryOverflowStaysHeight = h, h => Globals.ReserveRecoverReadsEveryRowHeight = h,
            })
            {
                Globals.VaultLedgerHeight = Globals.CsReportV3RulesHeight = Globals.RecoveryOverflowStaysHeight = Globals.ReserveRecoverReadsEveryRowHeight = low - 10;
                after(late);
                Globals.BlockWriteLimitHeight = low;
                Globals.ApplyNetworkHeights();
                Assert.True(Globals.BlockWriteLimitHeight >= late, $"{Globals.BlockWriteLimitHeight}");
            }
        }

        /// <summary>
        /// The height from which a signed payment settles its withdrawal: unset on mainnet and testnet, and never before the bookings
        /// and the payment attribution it builds on. On mainnet the payout bound that leaves such a payment unattributed starts
        /// no earlier than it and than the finality that is enforced, whatever a release sets; on testnet that bound runs already.
        /// </summary>
        [Fact]
        public void SignedPaymentsSettle_FromAHeightOfTheirOwn_AndMainnetsPayoutBound_StartsNoEarlier()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal((long.MaxValue, long.MaxValue), (Globals.SignedPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight));
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal((long.MaxValue, 420_700L), (Globals.SignedPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight));
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetSignedPaymentSettlesHeight, Globals.SignedPaymentSettlesHeight);
            Assert.True(Globals.SignedPaymentSettlesHeight > Math.Max(Globals.OrphanedPaymentBookingHeight, Globals.TakeoverPayoutBoundHeight));

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            const long low = 9_000_000L, booking = 9_200_000L, enforced = 9_500_000L, late = 9_700_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SlashableMessageV2Height, Globals.EvidenceRecordHeight, Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight) = (low, low, low, low, low, enforced);
            (Globals.ExitPartTakeoverHeight, Globals.BridgeExitFullReferenceHeight) = (low, low);
            (long, long) Applied(long settles, long bound)
            {
                (Globals.OrphanedPaymentBookingHeight, Globals.VreeActivationHeight, Globals.SignedPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight) = (booking, low, settles, bound);
                Globals.SignedExitPaymentSettlesHeight = low;                                     // as early as what it builds on
                Globals.ApplyNetworkHeights();
                return (Globals.SignedPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight);
            }
            Assert.Equal((booking, enforced), Applied(low, low));                                 // finality is the later one
            Assert.Equal((late, late), Applied(late, low));                                       // this rule is
            Assert.Equal((booking, late), Applied(low, late));                                    // the release's own height is
            Assert.Equal((long.MaxValue, long.MaxValue), Applied(long.MaxValue, low));            // no bound without the rule
        }

        /// <summary>
        /// The height from which a signed payment settles its bridge exit: unset on mainnet and testnet, and never before the rules it
        /// builds on. Mainnet's payout bound, which leaves such a payment unattributed, waits for it too.
        /// </summary>
        [Fact]
        public void SignedExitPaymentsSettle_FromAHeightOfTheirOwn_NoEarlierThanWhatTheyBuildOn()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.SignedExitPaymentSettlesHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal((long.MaxValue, 420_700L), (Globals.SignedExitPaymentSettlesHeight, Globals.TakeoverPayoutBoundHeight));
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetSignedExitPaymentSettlesHeight, Globals.SignedExitPaymentSettlesHeight);
            Assert.True(Globals.SignedExitPaymentSettlesHeight > new[] { Globals.SignedPaymentSettlesHeight, Globals.ExitPartTakeoverHeight, Globals.BridgeExitFullReferenceHeight }.Max());

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            const long low = 9_000_000L, late = 9_700_000L;
            foreach (var after in new Action<long>[]
            {
                h => Globals.SignedPaymentSettlesHeight = h, h => Globals.ExitPartTakeoverHeight = h, h => Globals.BridgeExitFullReferenceHeight = h, h => Globals.SignedExitPaymentSettlesHeight = h,
            })
            {
                Globals.SignedPaymentSettlesHeight = Globals.ExitPartTakeoverHeight = Globals.BridgeExitFullReferenceHeight = Globals.SignedExitPaymentSettlesHeight = low;
                Globals.TakeoverPayoutBoundHeight = Globals.FinalityEnforceHeight = low;
                after(late);
                Globals.ApplyNetworkHeights();
                Assert.True(Globals.SignedExitPaymentSettlesHeight >= late, $"{Globals.SignedExitPaymentSettlesHeight}");
                Assert.True(Globals.TakeoverPayoutBoundHeight >= late, $"{Globals.TakeoverPayoutBoundHeight}");
            }
        }

        /// <summary>
        /// The height from which a payment booking spells its payment's id as the chain does: unset on testnet, Marigold's own on Marigold, and
        /// on mainnet never after the height of bookings, whichever of the two a release sets. On both it is there by the height from which a
        /// booking can carry a fee raise (SignedPaymentSettlesHeight): a release that sets that one for testnet sets this one no later.
        /// </summary>
        [Fact]
        public void PaymentsAreNamedExactly_FromAHeightOfTheirOwn_OnMainnetFromTheFirstBookingOn()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal((long.MaxValue, long.MaxValue), (Globals.PaymentNamedExactlyHeight, Globals.OrphanedPaymentBookingHeight));
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal((long.MaxValue, 307_500L), (Globals.PaymentNamedExactlyHeight, Globals.OrphanedPaymentBookingHeight));
            Assert.True(Globals.PaymentNamedExactlyHeight <= Globals.SignedPaymentSettlesHeight, $"set PaymentNamedExactlyTestnetHeight to {Globals.SignedPaymentSettlesHeight} or lower");
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetPaymentNamedExactlyHeight, Globals.PaymentNamedExactlyHeight);
            Assert.True(Globals.PaymentNamedExactlyHeight > Globals.CustomTestNetReportV4RulesHeight);

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            const long low = 9_000_000L, late = 9_700_000L;
            foreach (var (bookings, named, applied) in new[] { (low, long.MaxValue, low), (low, late, low), (late, low, low), (long.MaxValue, low, low) })
            {
                (Globals.OrphanedPaymentBookingHeight, Globals.PaymentNamedExactlyHeight, Globals.SignedPaymentSettlesHeight) = (bookings, named, low);
                Globals.ApplyNetworkHeights();
                Assert.Equal((bookings, applied), (Globals.OrphanedPaymentBookingHeight, Globals.PaymentNamedExactlyHeight));
                Assert.Equal(bookings, Globals.SignedPaymentSettlesHeight);
                Assert.True(Globals.PaymentNamedExactlyHeight <= Globals.SignedPaymentSettlesHeight, $"{Globals.SignedPaymentSettlesHeight}");
            }
        }

        /// <summary>
        /// The height from which a block carries a few payment bookings: unset on testnet, Marigold's own on Marigold, and on mainnet never after
        /// the height of bookings, whichever of the two a release sets.
        /// </summary>
        [Fact]
        public void ABlocksBookingsAreCounted_FromAHeightOfTheirOwn_OnMainnetFromTheFirstBookingOn()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal((long.MaxValue, long.MaxValue), (Globals.PaymentBookingsPerBlockHeight, Globals.OrphanedPaymentBookingHeight));
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal((long.MaxValue, 307_500L), (Globals.PaymentBookingsPerBlockHeight, Globals.OrphanedPaymentBookingHeight));
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetPaymentBookingsPerBlockHeight, Globals.PaymentBookingsPerBlockHeight);
            Assert.True(Globals.PaymentBookingsPerBlockHeight > Globals.CustomTestNetReportV4RulesHeight);

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            const long low = 9_000_000L, late = 9_700_000L;
            foreach (var (bookings, counted, applied) in new[] { (low, long.MaxValue, low), (low, late, low), (late, low, low), (long.MaxValue, low, low) })
            {
                (Globals.OrphanedPaymentBookingHeight, Globals.PaymentBookingsPerBlockHeight) = (bookings, counted);
                Globals.ApplyNetworkHeights();
                Assert.Equal((bookings, applied), (Globals.OrphanedPaymentBookingHeight, Globals.PaymentBookingsPerBlockHeight));
            }
        }

        /// <summary>
        /// The height from which an exit whose burn is consumed has its open parts refunded instead of being failed: unset on mainnet and
        /// testnet, Marigold's own on Marigold, and on every network never before the rules that refund a part and hold a reopened one.
        /// </summary>
        [Fact]
        public void ConsumedBurnExitsRefunded_FromAHeightOfTheirOwn_NoEarlierThanWhatTheyBuildOn()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.ConsumedBurnExitRefundHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.ConsumedBurnExitRefundHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(Globals.CustomTestNetConsumedBurnExitRefundHeight, Globals.ConsumedBurnExitRefundHeight);
            Assert.True(Globals.ConsumedBurnExitRefundHeight > new[] { Globals.ExitPartRefundHeight, Globals.ExitPartUnpaidRefundHeight, Globals.ExitPartTakeoverHeight }.Max());

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            const long low = 9_000_000L, late = 9_700_000L;
            foreach (var after in new Action<long>[]
            {
                h => Globals.ExitPartRefundHeight = h, h => Globals.ExitPartUnpaidRefundHeight = h, h => Globals.ExitPartTakeoverHeight = h, h => Globals.ConsumedBurnExitRefundHeight = h,
            })
            {
                Globals.ExitPartRefundHeight = Globals.ExitPartUnpaidRefundHeight = Globals.ExitPartTakeoverHeight = Globals.ConsumedBurnExitRefundHeight = low;
                after(late);
                Globals.ApplyNetworkHeights();
                Assert.True(Globals.ConsumedBurnExitRefundHeight >= late, $"{Globals.ConsumedBurnExitRefundHeight}");
            }
        }

        /// <summary>
        /// The least number of finality votes: unset on mainnet and testnet, and on Marigold from a seat change point of its own, above
        /// the report-v4 rules'. On mainnet it starts with the finality that is enforced, whatever a release sets.
        /// </summary>
        [Fact]
        public void TheLeastFinalityVotes_StartOnMarigoldAtAChangePoint_AndOnMainnetWithFinality()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.FinalityLeastVotesHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.True(Globals.FinalityEnforceHeight < long.MaxValue);
            Assert.Equal(long.MaxValue, Globals.FinalityLeastVotesHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(260_500, Globals.FinalityLeastVotesHeight);
            Assert.True(VerifiedXCore.Services.ValidatorSeats.IsChangePoint(Globals.FinalityLeastVotesHeight));
            Assert.True(Globals.FinalityLeastVotesHeight > Globals.SeatRollCallHeight);

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            const long low = 9_000_000L, enforced = 9_500_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SlashableMessageV2Height, Globals.EvidenceRecordHeight, Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight) = (low, low, low, low, low, enforced);
            foreach (var set in new[] { long.MaxValue, low })
            {
                Globals.FinalityLeastVotesHeight = set;
                Globals.ApplyNetworkHeights();
                Assert.Equal((enforced, enforced), (Globals.FinalityEnforceHeight, Globals.FinalityLeastVotesHeight));
            }
        }

        /// <summary>
        /// The seats in force voting after a whole exit time without a final checkpoint: unset on mainnet and testnet, and on Marigold from a
        /// seat change point after the least number of votes. Never before that or the seats' roll call, whatever a release sets, and on
        /// mainnet with the later of the two.
        /// </summary>
        [Fact]
        public void TheSeatsInForceVoting_StartsOnMarigoldAfterTheLeastVotes_AndNeverBeforeTheRollCall()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.FinalityVotersRenewedHeight);
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(long.MaxValue, Globals.FinalityVotersRenewedHeight);
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(262_900, Globals.FinalityVotersRenewedHeight);
            Assert.True(VerifiedXCore.Services.ValidatorSeats.IsChangePoint(Globals.FinalityVotersRenewedHeight));
            Assert.True(Globals.FinalityVotersRenewedHeight > Math.Max(Globals.FinalityLeastVotesHeight, Globals.SeatRollCallHeight));

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            const long low = 9_000_000L, enforced = 9_500_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SlashableMessageV2Height, Globals.EvidenceRecordHeight, Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight) = (low, low, low, low, low, enforced);
            (Globals.SeatReturnsUnpacedHeight, Globals.BtcEventProofHeight) = (low, low);
            foreach (var (set, rollCall, starts) in new[] { (low, enforced, enforced), (long.MaxValue, low, enforced), (low, 9_700_000L, 9_700_000L), (low, long.MaxValue, long.MaxValue) })
            {
                (Globals.FinalityVotersRenewedHeight, Globals.SeatRollCallHeight) = (set, rollCall);
                Globals.ApplyNetworkHeights();
                Assert.Equal((enforced, starts), (Globals.FinalityEnforceHeight, Globals.FinalityVotersRenewedHeight));
            }
        }

        /// <summary>
        /// The order rules only raise a height: finality may be enforced, and burned for, later than it is recorded.
        /// </summary>
        [Fact]
        public void DrawnCommitteeAndFinalityGates_MayBeLaterThanWhatTheyFollow()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.SeatPopulationHeight = 9_000_000L;
            Globals.SeatRolesHeight = 9_000_000L;
            Globals.MembershipChainHeight = 9_000_000L;
            Globals.SlashableMessageV2Height = 9_000_000L;
            Globals.EvidenceRecordHeight = 9_000_000L;
            Globals.SlashBurnHeight = 9_000_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            Globals.SlashEjectionCapHeight = 8_000_000L;   // the cap below every burn: the burns keep their own order
            Globals.DrawnCommitteeHeight = 9_100_000L;
            Globals.FinalityVoteHeight = 9_200_000L;
            Globals.FinalityEnforceHeight = 9_300_000L;
            Globals.FinalitySlashBurnHeight = long.MaxValue;
            Globals.ApplyNetworkHeights();

            Assert.Equal(9_100_000L, Globals.DrawnCommitteeHeight);
            Assert.Equal(9_200_000L, Globals.FinalityVoteHeight);
            Assert.Equal(9_300_000L, Globals.FinalityEnforceHeight);
            Assert.Equal(long.MaxValue, Globals.FinalitySlashBurnHeight);
        }

        /// <summary>
        /// The draw's and finality's clocks are consensus values: mainnet and the live testnet use the standard ones, Marigold
        /// its short ones, and applying another network's heights resets them.
        /// </summary>
        [Fact]
        public void DrawnCommitteeAndFinalityClocks_ArePerNetwork()
        {
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(2L, Globals.CommitteeSeedLagBitcoinBlocks);
            Assert.Equal(60L, Globals.CommitteeSeedDeadlineBlocks);
            Assert.Equal(10L, Globals.FinalityEpochBlocks);

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.False(Globals.IsCustomTestNet);
            Assert.Equal(36L, Globals.CommitteeSeedLagBitcoinBlocks);
            Assert.Equal(300L, Globals.CommitteeSeedDeadlineBlocks);
            Assert.Equal(50L, Globals.FinalityEpochBlocks);

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.FinalityEpochBlocks = 10L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(36L, Globals.CommitteeSeedLagBitcoinBlocks);
            Assert.Equal(300L, Globals.CommitteeSeedDeadlineBlocks);
            Assert.Equal(50L, Globals.FinalityEpochBlocks);
            Assert.Equal(12, Globals.FinalityVoteDelayBlocks);
        }

        /// <summary>
        /// The release proof may come after the V2 text, and the election burn later than the attestation burn: the order
        /// rules only raise a height, never pull one down to its predecessor.
        /// </summary>
        [Fact]
        public void TheSlashingGates_MayBeLaterThanWhatTheyFollow()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.SlashableMessageV2Height = 9_000_000L;
            Globals.ReleaseProofHeight = 9_010_000L;
            Globals.EvidenceRecordHeight = 9_000_000L;
            Globals.SlashBurnHeight = 9_020_000L;
            Globals.ElectionSlashBurnHeight = long.MaxValue;
            Globals.MembershipChainHeight = 8_000_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            Globals.SlashEjectionCapHeight = 8_000_000L;   // the cap below every burn: the burns keep their own order
            Globals.ApplyNetworkHeights();

            Assert.Equal(9_010_000L, Globals.ReleaseProofHeight);
            Assert.Equal(9_020_000L, Globals.SlashBurnHeight);
            Assert.Equal(long.MaxValue, Globals.ElectionSlashBurnHeight);
        }

        /// <summary>
        /// Nothing burns before the release proof judges released re-signs, nor at or below the block that starts the
        /// membership chain, whose records the burn's seat and signer checks read: a burn set earlier is raised to the later
        /// of the two (the block after the chain's start), and an unset proof or chain leaves the burn unset, on any network.
        /// </summary>
        [Fact]
        public void TheBurn_IsNeverBeforeTheReleaseProof_NorAtOrBelowTheMembershipChainsStart()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.SlashableMessageV2Height = 9_000_000L;
            Globals.EvidenceRecordHeight = 9_000_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            Globals.SlashEjectionCapHeight = 8_000_000L;   // the cap below every burn: the burns keep their own order

            Globals.ReleaseProofHeight = 9_050_000L;
            Globals.MembershipChainHeight = 9_040_000L;
            Globals.SlashBurnHeight = 9_020_000L;
            Globals.ElectionSlashBurnHeight = 9_020_000L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(9_050_000L, Globals.SlashBurnHeight);
            Assert.Equal(9_050_000L, Globals.ElectionSlashBurnHeight);

            Globals.ReleaseProofHeight = 9_010_000L;
            Globals.MembershipChainHeight = 9_060_000L;
            Globals.SlashBurnHeight = 9_060_000L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(9_060_001L, Globals.SlashBurnHeight);

            Globals.ReleaseProofHeight = long.MaxValue;
            Globals.MembershipChainHeight = 9_000_000L;
            Globals.SlashBurnHeight = 9_020_000L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.SlashBurnHeight);

            Globals.ReleaseProofHeight = 9_010_000L;
            Globals.MembershipChainHeight = long.MaxValue;
            Globals.SlashBurnHeight = 9_020_000L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(long.MaxValue, Globals.SlashBurnHeight);   // no overflow past the unset chain
        }

        /// <summary>
        /// The burn is at least two blocks above the block that seeds the bonds, on any network: at or below it every caster
        /// reads unbonded, and one above it a bond released at its first look reads differently on validate and on rebuild.
        /// A later burn is left as it is, and an unset bond height leaves the burn unset with no overflow.
        /// </summary>
        [Fact]
        public void TheBurn_IsAtLeastTwoBlocksAboveTheBondsStart()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.SlashableMessageV2Height = 9_000_000L;
            Globals.EvidenceRecordHeight = 9_000_000L;
            (Globals.CanonicalSignatureHeight, Globals.DataDatesAsTextHeight) = (8_000_000L, 8_000_000L);
            Globals.SlashEjectionCapHeight = 8_000_000L;   // the cap below every burn: the burns keep their own order
            Globals.ReleaseProofHeight = 9_000_000L;
            Globals.MembershipChainHeight = 8_000_000L;

            Globals.ValidatorBondHeight = 9_100_000L;
            Globals.SlashBurnHeight = 9_020_000L;
            Globals.ElectionSlashBurnHeight = 9_020_000L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(9_100_002L, Globals.SlashBurnHeight);
            Assert.Equal(9_100_002L, Globals.ElectionSlashBurnHeight);

            Globals.ValidatorBondHeight = 9_100_000L;
            Globals.SlashBurnHeight = 9_100_001L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(9_100_002L, Globals.SlashBurnHeight);

            Globals.ValidatorBondHeight = 9_000_000L;
            Globals.SlashBurnHeight = 9_020_000L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(9_020_000L, Globals.SlashBurnHeight);

            foreach (var unset in new[] { long.MaxValue, long.MaxValue - 1, long.MaxValue - 2 })
            {
                Globals.ValidatorBondHeight = unset;
                Globals.SlashBurnHeight = 9_020_000L;
                Globals.ApplyNetworkHeights();
                Assert.Equal(long.MaxValue, Globals.SlashBurnHeight);
            }
        }

        /// <summary>
        /// Evidence reaches back exactly as far as a validator's signing record, on every network: 14,400 blocks on mainnet
        /// and the live testnet, 600 on Marigold. The attestation guard keeps at least that many heights, so a node never
        /// forgets a signature that evidence could still name.
        /// </summary>
        [Fact]
        public void EvidenceWindow_IsTheSigningRecordWindow_OnEveryNetwork()
        {
            // Marigold first: the window is a consensus value, so applying another network's heights must reset it.
            StartTestnetNode(new Config.Config { TestNet = true, TestNetName = "marigold" });
            Assert.Equal(600L, VerifiedXCore.Services.SlashingEvidence.WindowBlocks);
            Assert.True(VerifiedXCore.Services.AttestationGuard.RetainHeights >= VerifiedXCore.Services.SlashingEvidence.WindowBlocks);
            VerifiedXCore.Services.SigningRecord.AssertRetentionCoversEvidenceWindow();

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.False(Globals.IsCustomTestNet);
            Assert.Equal(14_400L, VerifiedXCore.Services.SlashingEvidence.WindowBlocks);
            VerifiedXCore.Services.SigningRecord.AssertRetentionCoversEvidenceWindow();

            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.SigningRecordBlocks = 600L;
            Globals.ApplyNetworkHeights();
            Assert.Equal(14_400L, VerifiedXCore.Services.SlashingEvidence.WindowBlocks);
            Assert.True(VerifiedXCore.Services.AttestationGuard.RetainHeights >= VerifiedXCore.Services.SlashingEvidence.WindowBlocks);
            VerifiedXCore.Services.SigningRecord.AssertRetentionCoversEvidenceWindow();
        }

        /// <summary>
        /// Until a release names its major version for the V2 messages, the peer gate is what it was at every height.
        /// </summary>
        [Fact]
        public void PeerGate_IsUnchanged_UntilTheV2ReleaseNamesItsMajorVersion()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Equal(0, Globals.SlashableMessageV2MajorVer);
            var h1 = Math.Min(Globals.BitcoinAttestationRecordHeight, Globals.ValidatorBondHeight);
            var priorMajorVerHeight = Globals.MajorVerHeight;
            try
            {
                // Mainnet's height for this release unset (as shipped): the earlier release's peers, past H1 too.
                Globals.MajorVerHeight = long.MaxValue;
                Assert.Equal(Math.Min(Globals.MajorVer, Globals.PriorMajorVer), Globals.MinimumPeerMajorVersion(h1 - 1));
                Assert.Equal(Math.Min(Globals.MajorVer, Globals.PriorMajorVer), Globals.MinimumPeerMajorVersion(h1));
                // Set: the gate is as before from it.
                Globals.MajorVerHeight = h1;
                Assert.Equal(Math.Min(Globals.MajorVer, Globals.PriorMajorVer), Globals.MinimumPeerMajorVersion(h1 - 1));
                Assert.Equal(Globals.MajorVer, Globals.MinimumPeerMajorVersion(h1));
                Globals.SlashableMessageV2Height = h1 + 1_000;
                Assert.Equal(Globals.MajorVer, Globals.MinimumPeerMajorVersion(h1 + 2_000));
            }
            finally { Globals.MajorVerHeight = priorMajorVerHeight; }
        }

        /// <summary>
        /// Two builds of one major version would disagree on the V2 messages, so the release that sets the V2 height raises
        /// the major version: from that height its peers must run it, below it the previous major is still a peer, so the
        /// network upgrades one node at a time.
        /// </summary>
        [Fact]
        public void PeerGate_RequiresTheV2Release_FromTheV2Height_AndAcceptsThePreviousBelowIt()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            var priorMajor = Globals.MajorVer;
            var h1 = Math.Min(Globals.BitcoinAttestationRecordHeight, Globals.ValidatorBondHeight);
            var v2 = h1 + 50_000;
            Globals.MajorVer = priorMajor + 1;
            Globals.SlashableMessageV2MajorVer = priorMajor + 1;
            Globals.SlashableMessageV2Height = v2;

            Assert.Equal(priorMajor, Globals.MinimumPeerMajorVersion(v2 - 1));
            Assert.Equal(priorMajor + 1, Globals.MinimumPeerMajorVersion(v2));
            Assert.Equal(priorMajor + 1, Globals.MinimumPeerMajorVersion(v2 + 100_000));
            // Below the earlier release's own fork point its own rule still applies.
            Assert.Equal(Math.Min(Globals.MajorVer, Globals.PriorMajorVer), Globals.MinimumPeerMajorVersion(h1 - 1));
        }

        /// <summary>
        /// The V2 major version is one value for every network, the V2 height one per network: on a network whose V2 height
        /// is not set yet, the gate is the earlier release's, and never lets in a peer that release would refuse.
        /// </summary>
        [Fact]
        public void PeerGate_IsUnchanged_OnANetworkWhoseV2HeightIsNotSet()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            var priorMajor = Globals.MajorVer;
            var h1 = Math.Min(Globals.BitcoinAttestationRecordHeight, Globals.ValidatorBondHeight);
            Globals.MajorVer = priorMajor + 1;
            Globals.SlashableMessageV2MajorVer = priorMajor + 1;
            Globals.SlashableMessageV2Height = long.MaxValue;
            var priorMajorVerHeight = Globals.MajorVerHeight;
            try
            {
                // Without the V2 height the network's own height for this release decides, as on mainnet.
                Globals.MajorVerHeight = h1;
                Assert.Equal(priorMajor + 1, Globals.MinimumPeerMajorVersion(h1));
                Assert.Equal(priorMajor + 1, Globals.MinimumPeerMajorVersion(h1 + 1_000_000));
                Globals.MajorVerHeight = long.MaxValue;
                Assert.Equal(Globals.PriorMajorVer, Globals.MinimumPeerMajorVersion(h1 + 1_000_000));
            }
            finally { Globals.MajorVerHeight = priorMajorVerHeight; Globals.MajorVer = priorMajor; }
        }

        /// <summary>
        /// A network whose V2 height is set runs the release that names its major version: a V2 height set without the
        /// version bump would let two builds that disagree on the messages peer with each other.
        /// </summary>
        [Fact]
        public void V2Height_IsSetOnlyWithItsMajorVersion_OnEveryNetwork()
        {
            foreach (var (testnet, name) in new[] { (false, (string?)null), (true, null), (true, "marigold") })
            {
                Globals.IsTestNet = testnet;
                Globals.IsCustomTestNet = false;
                if (testnet) StartTestnetNode(new Config.Config { TestNet = true, TestNetName = name });
                else Globals.ApplyNetworkHeights();
                if (Globals.SlashableMessageV2Height != long.MaxValue)
                    Assert.InRange(Globals.SlashableMessageV2MajorVer, 1, Globals.MajorVer);
            }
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

        /// <summary>
        /// From VaultAccountingV3Height the fee kept back for a sweep is part of what an owner may spend; until SweepAndStepAgreeHeight it
        /// depends on the order a key's coins are read in, which can differ on a node restored from a snapshot. The second must
        /// never come after the first: between the two, nodes could work out a different figure. (The custom testnet has
        /// passed both, the second later.)
        /// </summary>
        [Fact]
        public void TheSweepsAgreedOrder_StartsNoLaterThanTheVaultFiguresThatNeedIt_OnMainnetAndTestnet()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.True(Globals.SweepAndStepAgreeHeight <= Globals.VaultAccountingV3Height, "mainnet");

            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.False(Globals.IsCustomTestNet);
            Assert.True(Globals.SweepAndStepAgreeHeight <= Globals.VaultAccountingV3Height, "testnet");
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
