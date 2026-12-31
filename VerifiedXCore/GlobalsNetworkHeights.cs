namespace VerifiedXCore
{
    public static partial class Globals
    {
        /// <summary>
        /// Sets every per-network activation height (and the network-specific lists) from <see cref="IsTestNet"/>. The one
        /// place they are set: Program.cs calls it at startup and the Warden calls it too, so the two can never disagree.
        /// </summary>
        public static void ApplyNetworkHeights()
        {
            //Globals.IsCustomTestNet = true;
            Globals.V4Height = Globals.IsTestNet ? 1 : MainnetV4Height;
            Globals.V2ValHeight = Globals.IsTestNet ? 0 : MainnetV2ValHeight;
            Globals.SpecialBlockHeight = Globals.IsTestNet ? 2000 : MainnetSpecialBlockHeight;
            Globals.GenesisValidator = Globals.IsTestNet ? "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC" : MainnetGenesisValidator;
            Globals.TXHeightRule5 = Globals.IsTestNet ? 1 : Globals.TXHeightRule5;
            Globals.VbtcPrivacyDisableHeight = Globals.IsTestNet ? 1 : MainnetVbtcPrivacyDisableHeight;
            Globals.V2WithdrawalExpiryFixHeight = Globals.IsTestNet ? 1 : MainnetV2WithdrawalExpiryFixHeight;
            Globals.V2WithdrawalOwnerAddBackFixHeight = Globals.IsTestNet ? 1 : MainnetV2WithdrawalOwnerAddBackFixHeight;
            Globals.VbtcLegacyTransferBypassFixHeight = Globals.IsTestNet ? 1 : MainnetVbtcLegacyTransferBypassFixHeight;
            Globals.V2TransferMultiHeight = Globals.IsTestNet ? 1 : MainnetV2TransferMultiHeight;
            Globals.BridgeBurnBindingHeight = Globals.IsTestNet ? 1 : MainnetBridgeBurnBindingHeight;
            Globals.BridgeIntraBlockGuardHeight = Globals.IsTestNet ? 1 : MainnetBridgeIntraBlockGuardHeight;
            Globals.WithdrawalEscrowHeight = Globals.IsTestNet ? 1 : MainnetWithdrawalEscrowHeight;
            // Testnet restarted from genesis on 2026-10-22 (the move to the VFX signet): the rules that were active on the
            // old chain start at block 1. The bonds and the Bitcoin attestation are staged at 300/400 (Globals.FundLossAuditTestnetHeight).
            Globals.VbtcWithdrawalConcurrencyHeight = Globals.IsTestNet ? 1 : Globals.VbtcWithdrawalConcurrencyHeight;
            Globals.VbtcCancellationVoteRulesHeight = Globals.IsTestNet ? 1 : Globals.VbtcCancellationVoteRulesHeight;
            Globals.VbtcV2DkgAttestationHeight = Globals.IsTestNet ? 1 : Globals.VbtcV2DkgAttestationHeight;
            Globals.VbtcV1RetirementHeight = Globals.IsTestNet ? 1 : Globals.VbtcV1RetirementHeight;
            Globals.VbtcVaultTxSizeHeight = Globals.IsTestNet ? 1 : Globals.VbtcVaultTxSizeHeight;
            // Fund-loss audit (Oct 2026): one activation for all its rules (Globals.FundLossAuditTestnetHeight, 400 since the 2026-10-22 reset).
            Globals.PrivateTxSupplyRulesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.PrivateTxSupplyRulesHeight;
            Globals.AddressFreezeHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.AddressFreezeHeight;
            Globals.SaleCompleteContractRulesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.SaleCompleteContractRulesHeight;
            Globals.SaleListingKeyHeight = Globals.IsTestNet ? Globals.SaleListingKeyTestnetHeight : Globals.SaleListingKeyHeight;
            Globals.ReserveRecoverRulesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.ReserveRecoverRulesHeight;
            Globals.VaultRewriteRulesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.VaultRewriteRulesHeight;
            Globals.VaultBurnRuleHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.VaultBurnRuleHeight;
            Globals.PathAuditRulesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.PathAuditRulesHeight;
            // Testnet blocks 399 and 400 (devnet's are set in ApplyCustomTestNetHeights).
            Globals.PathAuditRulesTimesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.PathAuditRulesTimesHeight;
            Globals.PathAuditRulesPriorBlockTime = Globals.IsTestNet ? 1_792_730_900L : Globals.PathAuditRulesPriorBlockTime;
            Globals.PathAuditRulesBlockTime = Globals.IsTestNet ? 1_792_730_913L : Globals.PathAuditRulesBlockTime;
            Globals.ContractBodyLimitsHeight = Globals.IsTestNet ? Globals.ContractBodyLimitsTestnetHeight : Globals.ContractBodyLimitsHeight;
            Globals.JsonCommentDataRuleHeight = Globals.IsTestNet ? Globals.JsonCommentDataRuleTestnetHeight : Globals.JsonCommentDataRuleHeight;
            Globals.WithdrawalDestinationRecheckHeight = Globals.IsTestNet ? Globals.WithdrawalDestinationRecheckTestnetHeight : Globals.WithdrawalDestinationRecheckHeight;
            Globals.EvolveSpecificNeedsContractHeight = Globals.IsTestNet ?Globals.EvolveSpecificNeedsContractTestnetHeight : Globals.EvolveSpecificNeedsContractHeight;
            Globals.BridgeVoidKeepsLocksHeight = Globals.IsTestNet ? Globals.BridgeVoidKeepsLocksTestnetHeight : Globals.BridgeVoidKeepsLocksHeight;
            Globals.BridgeFailKeepsLocksHeight = Globals.IsTestNet ? Globals.BridgeFailKeepsLocksTestnetHeight : Globals.BridgeFailKeepsLocksHeight;
            Globals.VaultMinimumPositionHeight = Globals.IsTestNet ? Globals.VaultMinimumPositionTestnetHeight : Globals.VaultMinimumPositionHeight;
            Globals.VaultRemainderMinimumHeight = Globals.IsTestNet ? Globals.VaultRemainderMinimumTestnetHeight : Globals.VaultRemainderMinimumHeight;
            Globals.RawDataVerbatimHeight = Globals.IsTestNet ? Globals.RawDataVerbatimTestnetHeight : Globals.RawDataVerbatimHeight;
            Globals.ContractBodyKeySpellingHeight = Globals.IsTestNet ? Globals.ContractBodyKeySpellingTestnetHeight : Globals.ContractBodyKeySpellingHeight;
            Globals.ContractRunLimitsHeight = Globals.IsTestNet ? Globals.ContractRunLimitsTestnetHeight : Globals.ContractRunLimitsHeight;
            Globals.BridgeLockMinimumHeight = Globals.IsTestNet ? Globals.BridgeLockMinimumTestnetHeight : Globals.BridgeLockMinimumHeight;
            Globals.VaultLedgerHeight = Globals.IsTestNet ? Globals.VaultLedgerTestnetHeight : Globals.VaultLedgerHeight;
            Globals.BridgeAllocationsArrayHeight = Globals.IsTestNet ? Globals.BridgeAllocationsArrayTestnetHeight : Globals.BridgeAllocationsArrayHeight;
            Globals.ExitPartTakeoverHeight = Globals.IsTestNet ? Globals.ExitPartTakeoverTestnetHeight : Globals.ExitPartTakeoverHeight;
            Globals.BridgeBurnRefundHeight = Globals.IsTestNet ? Globals.BridgeBurnRefundTestnetHeight : Globals.BridgeBurnRefundHeight;
            Globals.ExitMinPayoutHeight = Globals.IsTestNet ? Globals.ExitMinPayoutTestnetHeight : Globals.ExitMinPayoutHeight;
            Globals.ExitPartRefundHeight = Globals.IsTestNet ? Globals.ExitPartRefundTestnetHeight : Globals.ExitPartRefundHeight;
            Globals.ExitPartUnpaidRefundHeight = Globals.IsTestNet ? Globals.ExitPartUnpaidRefundTestnetHeight : Globals.ExitPartUnpaidRefundHeight;
            Globals.BridgeExitFullReferenceHeight = Globals.IsTestNet ? Globals.BridgeExitFullReferenceTestnetHeight : Globals.BridgeExitFullReferenceHeight;
            Globals.OrphanedPaymentBookingHeight = Globals.IsTestNet ? Globals.OrphanedPaymentBookingTestnetHeight : Globals.OrphanedPaymentBookingHeight;
            Globals.StrictBookingAttestationsHeight = Globals.IsTestNet ? Globals.StrictBookingAttestationsTestnetHeight : Globals.StrictBookingAttestationsHeight;
            Globals.PaymentNamedExactlyHeight = Globals.IsTestNet ? Globals.PaymentNamedExactlyTestnetHeight : Globals.PaymentNamedExactlyHeight;
            Globals.PaymentBookingsPerBlockHeight = Globals.IsTestNet ? Globals.PaymentBookingsPerBlockTestnetHeight : Globals.PaymentBookingsPerBlockHeight;
            Globals.TokenIconFormatHeight = Globals.IsTestNet ? Globals.TokenIconFormatTestnetHeight : Globals.TokenIconFormatHeight;
            Globals.CanonicalReadsHeight = Globals.IsTestNet ? Globals.CanonicalReadsTestnetHeight : Globals.CanonicalReadsHeight;
            Globals.CanonicalSignatureHeight = Globals.IsTestNet ? Globals.CanonicalSignatureTestnetHeight : Globals.CanonicalSignatureHeight;
            Globals.ReplacementRealSizeHeight = Globals.IsTestNet ? Globals.ReplacementRealSizeTestnetHeight : Globals.ReplacementRealSizeHeight;
            Globals.DownloadCertificateHeight = Globals.IsTestNet ? Globals.DownloadCertificateTestnetHeight : Globals.DownloadCertificateHeight;
            Globals.VreeRungReplaceHeight = Globals.IsTestNet ? Globals.VreeRungReplaceTestnetHeight : Globals.VreeRungReplaceHeight;
            Globals.RekeyDueTimeHeight = Globals.IsTestNet ? Globals.RekeyDueTimeTestnetHeight : Globals.RekeyDueTimeHeight;
            Globals.ExitShareGivenBackHeight = Globals.IsTestNet ? Globals.ExitShareGivenBackTestnetHeight : Globals.ExitShareGivenBackHeight;
            Globals.RekeyDueTimeBackfillHeight = Globals.IsTestNet ? Globals.RekeyDueTimeBackfillTestnetHeight : Globals.RekeyDueTimeBackfillHeight;
            Globals.KeyAbovePairHeight = Globals.IsTestNet ? Globals.KeyAbovePairTestnetHeight : Globals.KeyAbovePairHeight;
            Globals.WithdrawalUniqueIdUnpaddedHeight = Globals.IsTestNet ? Globals.WithdrawalUniqueIdUnpaddedTestnetHeight : Globals.WithdrawalUniqueIdUnpaddedHeight;
            Globals.ExitBurnerRequiredHeight = Globals.IsTestNet ? Globals.ExitBurnerRequiredTestnetHeight : Globals.ExitBurnerRequiredHeight;
            Globals.SalePaymentsReadAsAppliedHeight = Globals.IsTestNet ? Globals.SalePaymentsReadAsAppliedTestnetHeight : Globals.SalePaymentsReadAsAppliedHeight;
            Globals.BridgeAllocationsDrawnHeight = Globals.IsTestNet ? Globals.BridgeAllocationsDrawnTestnetHeight : Globals.BridgeAllocationsDrawnHeight;
            Globals.SiblingKeyHeight = Globals.IsTestNet ? Globals.SiblingKeyTestnetHeight : Globals.SiblingKeyHeight;
            Globals.SignerEndorsementHeight = Globals.IsTestNet ? Globals.SignerEndorsementTestnetHeight : Globals.SignerEndorsementHeight;
            Globals.SignerSetCapHeight = Globals.IsTestNet ? Globals.SignerSetCapTestnetHeight : Globals.SignerSetCapHeight;
            Globals.DepositMaturityHeight = Globals.IsTestNet ? Globals.DepositMaturityTestnetHeight : Globals.DepositMaturityHeight;
            Globals.RewindMustDivergeHeight = Globals.IsTestNet ? Globals.RewindMustDivergeTestnetHeight : Globals.RewindMustDivergeHeight;
            Globals.ExitReopenFromVoidingBlockHeight = Globals.IsTestNet ? Globals.ExitReopenFromVoidingBlockTestnetHeight : Globals.ExitReopenFromVoidingBlockHeight;
            Globals.BtcTxMoneyRangeHeight = Globals.IsTestNet ? Globals.BtcTxMoneyRangeTestnetHeight : Globals.BtcTxMoneyRangeHeight;
            Globals.BtcHeaderLimitsHeight = Globals.IsTestNet ? Globals.BtcHeaderLimitsTestnetHeight : Globals.BtcHeaderLimitsHeight;
            Globals.FreezeRecreatedCoinHeight = Globals.IsTestNet ? Globals.FreezeRecreatedCoinTestnetHeight : Globals.FreezeRecreatedCoinHeight;
            Globals.ShownPaymentHoldsItsCoinsHeight = Globals.IsTestNet ? Globals.ShownPaymentHoldsItsCoinsTestnetHeight : Globals.ShownPaymentHoldsItsCoinsHeight;
            Globals.RekeyEligibleBeforeBlockHeight = Globals.IsTestNet ? Globals.RekeyEligibleBeforeBlockTestnetHeight : Globals.RekeyEligibleBeforeBlockHeight;
            Globals.CertificateCheckBoundHeight = Globals.IsTestNet ? Globals.CertificateCheckBoundTestnetHeight : Globals.CertificateCheckBoundHeight;
            Globals.RetiredKeyHealthHeight = Globals.IsTestNet ? Globals.RetiredKeyHealthTestnetHeight : Globals.RetiredKeyHealthHeight;
            Globals.DataEdgeWhitespaceHeight = Globals.IsTestNet ? Globals.DataEdgeWhitespaceTestnetHeight : Globals.DataEdgeWhitespaceHeight;
            Globals.DataDatesAsTextHeight = Globals.IsTestNet ? Globals.DataDatesAsTextTestnetHeight : Globals.DataDatesAsTextHeight;
            Globals.VaultShortfallSharedFromStartHeight = Globals.IsTestNet ? Globals.VaultShortfallSharedFromStartTestnetHeight : Globals.VaultShortfallSharedFromStartHeight;
            Globals.BridgeVaultKeyFloorHeight = Globals.IsTestNet ? Globals.BridgeVaultKeyFloorTestnetHeight : Globals.BridgeVaultKeyFloorHeight;
            Globals.RekeyCeremonyTimeHeight = Globals.IsTestNet ? Globals.RekeyCeremonyTimeTestnetHeight : Globals.RekeyCeremonyTimeHeight;
            Globals.VaultKeyPairHeight = Globals.IsTestNet ? Globals.VaultKeyPairTestnetHeight : Globals.VaultKeyPairHeight;
            Globals.PoolUnlockCreditsAddressHeight = Globals.IsTestNet ? Globals.PoolUnlockCreditsAddressTestnetHeight : Globals.PoolUnlockCreditsAddressHeight;
            Globals.BridgeLockEvmAddressHeight = Globals.IsTestNet ? Globals.BridgeLockEvmAddressTestnetHeight : Globals.BridgeLockEvmAddressHeight;
            Globals.WithdrawalOwnScriptAttributionHeight = Globals.IsTestNet ? Globals.WithdrawalOwnScriptAttributionTestnetHeight : Globals.WithdrawalOwnScriptAttributionHeight;
            Globals.BridgeAllocationsSignableHeight = Globals.IsTestNet ? Globals.BridgeAllocationsSignableTestnetHeight : Globals.BridgeAllocationsSignableHeight;
            Globals.BridgeLockPartMinimumHeight = Globals.IsTestNet ? Globals.BridgeLockPartMinimumTestnetHeight : Globals.BridgeLockPartMinimumHeight;
            Globals.VrfMixHeight = Globals.IsTestNet ? Globals.VrfMixTestnetHeight : Globals.VrfMixHeight;
            Globals.ReserveRecoverReadsEveryRowHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.ReserveRecoverReadsEveryRowHeight;
            Globals.VbtcEnvelopeRulesHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.VbtcEnvelopeRulesHeight;
            Globals.ReserveNonTransferAmountHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.ReserveNonTransferAmountHeight;
            Globals.FeeBelowOneVfxHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.FeeBelowOneVfxHeight;
            Globals.OneMovePerContractHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.OneMovePerContractHeight;
            Globals.VrfSeedHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.VrfSeedHeight;
            Globals.TxHashGuardByTimeHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.TxHashGuardByTimeHeight;
            Globals.DataOwnerBoundHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.DataOwnerBoundHeight;
            Globals.TokenTransferRecipientFirstHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.TokenTransferRecipientFirstHeight;
            Globals.AdnrNameGrammarHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.AdnrNameGrammarHeight;
            Globals.TokenMintRulesHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.TokenMintRulesHeight;
            Globals.BlockTransactionCapHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.BlockTransactionCapHeight;
            Globals.FractionalAmountRehashHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.FractionalAmountRehashHeight;
            Globals.RecipientNetworkByteHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.RecipientNetworkByteHeight;
            Globals.VoteTopicRulesHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.VoteTopicRulesHeight;
            Globals.TopicAddDeterministicHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.TopicAddDeterministicHeight;
            Globals.LegacyNameReservedHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.LegacyNameReservedHeight;
            Globals.EvolveRulesHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.EvolveRulesHeight;
            Globals.ShieldSpendsNothingHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.ShieldSpendsNothingHeight;
            Globals.SignerAgeFromEpochZeroHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.SignerAgeFromEpochZeroHeight;
            Globals.ContractPayloadArrayHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.ContractPayloadArrayHeight;
            Globals.BtcNameOneRecordPerAddressHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.BtcNameOneRecordPerAddressHeight;
            Globals.BtcNameSignerOwnsAddressHeight = Globals.IsTestNet ? Globals.LedgerRulesBatchTestnetHeight : Globals.BtcNameSignerOwnsAddressHeight;
            Globals.ValidatorBondHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight - 1 : Globals.ValidatorBondHeight;
            Globals.ValidatorBondGrandfatherHeight = Globals.IsTestNet ? Globals.BitcoinAttestationObserveTestnetHeight : Globals.ValidatorBondGrandfatherHeight;
            Globals.SeatPopulationHeight = Globals.IsTestNet ? Globals.SeatPopulationTestnetHeight : Globals.SeatPopulationHeight;
            Globals.SeatAnchorHeight = Globals.IsTestNet ? Globals.SeatAnchorTestnetHeight : Globals.SeatAnchorHeight;
            Globals.SeatAnchorAgeHeight = Globals.IsTestNet ? Globals.SeatAnchorAgeTestnetHeight : Globals.SeatAnchorAgeHeight;
            Globals.SeatRolesHeight = Globals.IsTestNet ? Globals.SeatRolesTestnetHeight : Globals.SeatRolesHeight;
            Globals.CeremonyStartSignedHeight = Globals.IsTestNet ? Globals.CeremonyStartSignedTestnetHeight : Globals.CeremonyStartSignedHeight;
            Globals.SlashableMessageV2Height = Globals.IsTestNet ? Globals.SlashableMessageV2TestnetHeight : Globals.SlashableMessageV2Height;
            Globals.SlashableMessageV2MajorVer = Globals.IsTestNet ? Globals.SlashableMessageV2MajorVerTestnet : Globals.SlashableMessageV2MajorVer;
            Globals.EvidenceRecordHeight = Globals.IsTestNet ? Globals.EvidenceRecordTestnetHeight : Globals.EvidenceRecordHeight;
            Globals.ReleaseProofHeight = Globals.IsTestNet ? Globals.ReleaseProofTestnetHeight : Globals.ReleaseProofHeight;
            Globals.SlashBurnHeight = Globals.IsTestNet ? Globals.SlashBurnTestnetHeight : Globals.SlashBurnHeight;
            Globals.ElectionSlashBurnHeight = Globals.IsTestNet ? Globals.ElectionSlashBurnTestnetHeight : Globals.ElectionSlashBurnHeight;
            Globals.SlashEjectionCapHeight = Globals.IsTestNet ? Globals.SlashEjectionCapTestnetHeight : Globals.SlashEjectionCapHeight;
            // The evidence window: the same on mainnet and the live testnet, whatever a custom testnet set before.
            Globals.SigningRecordBlocks = Globals.SigningRecordStandardBlocks;
            Globals.DrawnCommitteeHeight = Globals.IsTestNet ? Globals.DrawnCommitteeTestnetHeight : Globals.DrawnCommitteeHeight;
            Globals.FinalityVoteHeight = Globals.IsTestNet ? Globals.FinalityVoteTestnetHeight : Globals.FinalityVoteHeight;
            Globals.FinalityEnforceHeight = Globals.IsTestNet ? Globals.FinalityEnforceTestnetHeight : Globals.FinalityEnforceHeight;
            Globals.FinalitySlashBurnHeight = Globals.IsTestNet ? Globals.FinalitySlashBurnTestnetHeight : Globals.FinalitySlashBurnHeight;
            Globals.UnsweptResponseHeight = Globals.IsTestNet ? Globals.UnsweptResponseTestnetHeight : Globals.UnsweptResponseHeight;
            Globals.StaggerMoveOnHeight = Globals.IsTestNet ? Globals.StaggerMoveOnTestnetHeight : Globals.StaggerMoveOnHeight;
            Globals.MigrateFirstHeight = Globals.IsTestNet ? Globals.MigrateFirstTestnetHeight : Globals.MigrateFirstHeight;
            Globals.KeyShareHoldHeight = Globals.IsTestNet ? Globals.KeyShareHoldTestnetHeight : Globals.KeyShareHoldHeight;
            Globals.TrustModelRepairHeight = Globals.IsTestNet ? Globals.TrustModelRepairTestnetHeight : Globals.TrustModelRepairHeight;
            Globals.SaleBuyerCapHeight = Globals.IsTestNet ? Globals.SaleBuyerCapTestnetHeight : Globals.SaleBuyerCapHeight;
            Globals.ContractReadLimitsHeight = Globals.IsTestNet ? Globals.ContractReadLimitsTestnetHeight : Globals.ContractReadLimitsHeight;
            Globals.BridgeUnpayableBurnRefundHeight = Globals.IsTestNet ? Globals.BridgeUnpayableBurnRefundTestnetHeight : Globals.BridgeUnpayableBurnRefundHeight;
            Globals.VaultFiguresHeight = Globals.IsTestNet ? Globals.VaultFiguresTestnetHeight : Globals.VaultFiguresHeight;
            Globals.SharedCoinReplacementHeight = Globals.IsTestNet ? Globals.SharedCoinReplacementTestnetHeight : Globals.SharedCoinReplacementHeight;
            Globals.VaultBlockTotalExactHeight = Globals.IsTestNet ? Globals.VaultBlockTotalExactTestnetHeight : Globals.VaultBlockTotalExactHeight;
            Globals.VaultUidBoundHeight = Globals.IsTestNet ? Globals.VaultUidBoundTestnetHeight : Globals.VaultUidBoundHeight;
            Globals.TakeoverPayoutBoundHeight = Globals.IsTestNet ? Globals.TakeoverPayoutBoundTestnetHeight : Globals.TakeoverPayoutBoundHeight;
            Globals.SignedPaymentSettlesHeight = Globals.IsTestNet ? Globals.SignedPaymentSettlesTestnetHeight : Globals.SignedPaymentSettlesHeight;
            Globals.SignedExitPaymentSettlesHeight = Globals.IsTestNet ? Globals.SignedExitPaymentSettlesTestnetHeight : Globals.SignedExitPaymentSettlesHeight;
            Globals.PaymentsOnOtherCoinsHeight = Globals.IsTestNet ? Globals.PaymentsOnOtherCoinsTestnetHeight : Globals.PaymentsOnOtherCoinsHeight;
            Globals.ConsumedBurnExitRefundHeight = Globals.IsTestNet ? Globals.ConsumedBurnExitRefundTestnetHeight : Globals.ConsumedBurnExitRefundHeight;
            Globals.CoinBacksHeight = Globals.IsTestNet ? Globals.CoinBacksTestnetHeight : Globals.CoinBacksHeight;
            Globals.DepthAtCreditHeight = Globals.IsTestNet ? Globals.DepthAtCreditTestnetHeight : Globals.DepthAtCreditHeight;
            Globals.ReplacedKeyCoinsHeight = Globals.IsTestNet ? Globals.ReplacedKeyCoinsTestnetHeight : Globals.ReplacedKeyCoinsHeight;
            Globals.VaultFeesBookedHeight = Globals.IsTestNet ? Globals.VaultFeesBookedTestnetHeight : Globals.VaultFeesBookedHeight;
            Globals.VaultChangingHandsHeight = Globals.IsTestNet ? Globals.VaultChangingHandsTestnetHeight : Globals.VaultChangingHandsHeight;
            Globals.SweepRateRingHeight = Globals.IsTestNet ? Globals.SweepRateRingTestnetHeight : Globals.SweepRateRingHeight;
            Globals.MembershipChainStartRequiredHeight = Globals.IsTestNet ? Globals.MembershipChainStartRequiredTestnetHeight : Globals.MembershipChainStartRequiredHeight;
            Globals.RekeyFloorStepHeight = Globals.IsTestNet ? Globals.RekeyFloorStepTestnetHeight : Globals.RekeyFloorStepHeight;
            Globals.CheckBlockHealthHeight = Globals.IsTestNet ? Globals.CheckBlockHealthTestnetHeight : Globals.CheckBlockHealthHeight;
            Globals.RekeyPackageHashRecordedHeight = Globals.IsTestNet ? Globals.RekeyPackageHashRecordedTestnetHeight : Globals.RekeyPackageHashRecordedHeight;
            Globals.StoredReadBudgetHeight = Globals.IsTestNet ? Globals.StoredReadBudgetTestnetHeight : Globals.StoredReadBudgetHeight;
            Globals.NftSaleFieldBoundHeight = Globals.IsTestNet ? Globals.NftSaleFieldBoundTestnetHeight : Globals.NftSaleFieldBoundHeight;
            Globals.MembershipUncarriedReplaceHeight = Globals.IsTestNet ? Globals.MembershipUncarriedReplaceTestnetHeight : Globals.MembershipUncarriedReplaceHeight;
            Globals.AttestationOutageSuspendHeight = Globals.IsTestNet ? Globals.AttestationOutageSuspendTestnetHeight : Globals.AttestationOutageSuspendHeight;
            Globals.CsReportV3RulesHeight = Globals.IsTestNet ? Globals.CsReportV3RulesTestnetHeight : Globals.CsReportV3RulesHeight;
            Globals.StalledReportEvidenceHeight = Globals.IsTestNet ? Globals.StalledReportEvidenceTestnetHeight : Globals.StalledReportEvidenceHeight;
            Globals.CommitmentFormatV3Height = Globals.IsTestNet ? Globals.CommitmentFormatV3TestnetHeight : Globals.CommitmentFormatV3Height;
            Globals.ExitHolderControlHeight = Globals.IsTestNet ? Globals.ExitHolderControlTestnetHeight : Globals.ExitHolderControlHeight;
            Globals.ExpiredExitRefundHeight = Globals.IsTestNet ? Globals.ExpiredExitRefundTestnetHeight : Globals.ExpiredExitRefundHeight;
            Globals.TokenEntryBoundHeight = Globals.IsTestNet ? Globals.TokenEntryBoundTestnetHeight : Globals.TokenEntryBoundHeight;
            Globals.ContractTextBoundHeight = Globals.IsTestNet ? Globals.ContractTextBoundTestnetHeight : Globals.ContractTextBoundHeight;
            Globals.ExitCancelBeforePinHeight = Globals.IsTestNet ? Globals.ExitCancelBeforePinTestnetHeight : Globals.ExitCancelBeforePinHeight;
            Globals.WithdrawalMinimumHeight = Globals.IsTestNet ? Globals.WithdrawalMinimumTestnetHeight : Globals.WithdrawalMinimumHeight;
            Globals.MoveClosedOnChangeOfHandsHeight = Globals.IsTestNet ? Globals.MoveClosedOnChangeOfHandsTestnetHeight : Globals.MoveClosedOnChangeOfHandsHeight;
            Globals.HeldRowsTurnHeight = Globals.IsTestNet ? Globals.HeldRowsTurnTestnetHeight : Globals.HeldRowsTurnHeight;
            Globals.OwnerChangeTypesHeight = Globals.IsTestNet ? Globals.OwnerChangeTypesTestnetHeight : Globals.OwnerChangeTypesHeight;
            Globals.StoredReadOncePerBlockHeight = Globals.IsTestNet ? Globals.StoredReadOncePerBlockTestnetHeight : Globals.StoredReadOncePerBlockHeight;
            Globals.ContractTextReadCountHeight = Globals.IsTestNet ? Globals.ContractTextReadCountTestnetHeight : Globals.ContractTextReadCountHeight;
            Globals.CoinsInValueOrderHeight = Globals.IsTestNet ? Globals.CoinsInValueOrderTestnetHeight : Globals.CoinsInValueOrderHeight;
            Globals.BlockWriteLimitHeight = Globals.IsTestNet ? Globals.BlockWriteLimitTestnetHeight : Globals.BlockWriteLimitHeight;
            Globals.MembershipRunFormHeight = Globals.IsTestNet ? Globals.MembershipRunFormTestnetHeight : Globals.MembershipRunFormHeight;
            Globals.KeyClassRecordedHeight = Globals.IsTestNet ? Globals.KeyClassRecordedTestnetHeight : Globals.KeyClassRecordedHeight;
            Globals.MarkedReportCountsOnHeight = Globals.IsTestNet ? Globals.MarkedReportCountsOnTestnetHeight : Globals.MarkedReportCountsOnHeight;
            Globals.SeatReturnsUnpacedHeight = Globals.IsTestNet ? Globals.SeatReturnsUnpacedTestnetHeight : Globals.SeatReturnsUnpacedHeight;
            Globals.SeatRollCallHeight = Globals.IsTestNet ? Globals.SeatRollCallTestnetHeight : Globals.SeatRollCallHeight;
            Globals.KeyHoldersBySeatHeight = Globals.IsTestNet ? Globals.KeyHoldersBySeatTestnetHeight : Globals.KeyHoldersBySeatHeight;
            Globals.FinalityLeastVotesHeight = Globals.IsTestNet ? Globals.FinalityLeastVotesTestnetHeight : Globals.FinalityLeastVotesHeight;
            Globals.FinalityVotersRenewedHeight = Globals.IsTestNet ? Globals.FinalityVotersRenewedTestnetHeight : Globals.FinalityVotersRenewedHeight;
            Globals.EarlyTermEndHeight = Globals.IsTestNet ? Globals.EarlyTermEndTestnetHeight : Globals.EarlyTermEndHeight;
            Globals.RecoveryTokensNamedHeight = Globals.IsTestNet ? Globals.RecoveryTokensNamedTestnetHeight : Globals.RecoveryTokensNamedHeight;
            Globals.RecoveryOverflowStaysHeight = Globals.IsTestNet ? Globals.RecoveryOverflowStaysTestnetHeight : Globals.RecoveryOverflowStaysHeight;
            Globals.RecoverySameAccountHeight = Globals.IsTestNet ? Globals.RecoverySameAccountTestnetHeight : Globals.RecoverySameAccountHeight;
            Globals.CallBackCostHeight = Globals.IsTestNet ? Globals.CallBackCostTestnetHeight : Globals.CallBackCostHeight;
            Globals.DrawByKeyHeight = Globals.IsTestNet ? Globals.DrawByKeyTestnetHeight : Globals.DrawByKeyHeight;
            Globals.SignedReserveWaitHeight = Globals.IsTestNet ? Globals.SignedReserveWaitTestnetHeight : Globals.SignedReserveWaitHeight;
            Globals.VoterBalanceAlwaysHeight = Globals.IsTestNet ? Globals.VoterBalanceAlwaysTestnetHeight : Globals.VoterBalanceAlwaysHeight;
            Globals.VoteIsTopicVoteHeight = Globals.IsTestNet ? Globals.VoteIsTopicVoteTestnetHeight : Globals.VoteIsTopicVoteHeight;
            Globals.BtcEventProofHeight = Globals.IsTestNet ? Globals.BtcEventProofTestnetHeight : Globals.BtcEventProofHeight;
            Globals.CheckpointFoldHeight = Globals.IsTestNet ? Globals.CheckpointFoldTestnetHeight : Globals.CheckpointFoldHeight;
            Globals.WithdrawalMatchBudgetHeight = Globals.IsTestNet ? Globals.WithdrawalMatchBudgetTestnetHeight : Globals.WithdrawalMatchBudgetHeight;
            Globals.WithdrawalWorkInTurnsHeight = Globals.IsTestNet ? Globals.WithdrawalWorkInTurnsTestnetHeight : Globals.WithdrawalWorkInTurnsHeight;
            Globals.CoinWaitsCountedHeight = Globals.IsTestNet ? Globals.CoinWaitsCountedTestnetHeight : Globals.CoinWaitsCountedHeight;
            Globals.SweepsInTurnHeight = Globals.IsTestNet ? Globals.SweepsInTurnTestnetHeight : Globals.SweepsInTurnHeight;
            Globals.ExitFeeWorkHeight = Globals.IsTestNet ? Globals.ExitFeeWorkTestnetHeight : Globals.ExitFeeWorkHeight;
            Globals.ReserveSettlementHeight = Globals.IsTestNet ? Globals.ReserveSettlementTestnetHeight : Globals.ReserveSettlementHeight;
            Globals.ContractSendsPerReadHeight = Globals.IsTestNet ? Globals.ContractSendsPerReadTestnetHeight : Globals.ContractSendsPerReadHeight;
            Globals.OutageRowsBoundHeight = Globals.IsTestNet ? Globals.OutageRowsBoundTestnetHeight : Globals.OutageRowsBoundHeight;
            Globals.CommitmentAccumulatorHeight = Globals.IsTestNet ? Globals.CommitmentAccumulatorTestnetHeight : Globals.CommitmentAccumulatorHeight;
            Globals.BaseListReferenceRuleHeight = Globals.IsTestNet ? Globals.BaseListReferenceRuleTestnetHeight : Globals.BaseListReferenceRuleHeight;
            Globals.CeremonyLivenessHeight = Globals.IsTestNet ? Globals.CeremonyLivenessTestnetHeight : Globals.CeremonyLivenessHeight;
            Globals.ContractBlockReadBudgetHeight = Globals.IsTestNet ? Globals.ContractBlockReadBudgetTestnetHeight : Globals.ContractBlockReadBudgetHeight;
            Globals.BackingFourInputsHeight = Globals.IsTestNet ? Globals.BackingFourInputsTestnetHeight : Globals.BackingFourInputsHeight;
            Globals.KeptSeatsHoldJoinsHeight = Globals.IsTestNet ? Globals.KeptSeatsHoldJoinsTestnetHeight : Globals.KeptSeatsHoldJoinsHeight;
            Globals.CeremonyStopCountsLeavingHeight = Globals.IsTestNet ? Globals.CeremonyStopCountsLeavingTestnetHeight : Globals.CeremonyStopCountsLeavingHeight;
            Globals.VaultPinBudgetHeight = Globals.IsTestNet ? Globals.VaultPinBudgetTestnetHeight : Globals.VaultPinBudgetHeight;
            Globals.StoredBodyReadCountHeight = Globals.IsTestNet ? Globals.StoredBodyReadCountTestnetHeight : Globals.StoredBodyReadCountHeight;
            Globals.ClockedReturnReferenceHeight = Globals.IsTestNet ? Globals.ClockedReturnReferenceTestnetHeight : Globals.ClockedReturnReferenceHeight;
            Globals.ExitClockTimeAwayHeight = Globals.IsTestNet ? Globals.ExitClockTimeAwayTestnetHeight : Globals.ExitClockTimeAwayHeight;
            Globals.SameBlockReadsHeight = Globals.IsTestNet ? Globals.SameBlockReadsTestnetHeight : Globals.SameBlockReadsHeight;
            Globals.VaultAccountingV3Height = Globals.IsTestNet ? Globals.VaultAccountingV3TestnetHeight : Globals.VaultAccountingV3Height;
            Globals.BridgeBurnOutcomeHeight = Globals.IsTestNet ? Globals.BridgeBurnOutcomeTestnetHeight : Globals.BridgeBurnOutcomeHeight;
            Globals.BaseBurnFloorHeight = Globals.IsTestNet ? Globals.BaseBurnFloorTestnetHeight : Globals.BaseBurnFloorHeight;
            Globals.ExpectedGenesisHash = Globals.IsTestNet ? Globals.TestnetGenesisHash : Globals.MainnetGenesisHash;
            Globals.BaseBurnFloorBlock = Globals.IsTestNet ? Globals.BaseBurnFloorTestnetBlock : Globals.BaseBurnFloorBlock;
            Globals.ReportV3RemainderRulesHeight = Globals.IsTestNet ? Globals.ReportV3RemainderRulesTestnetHeight : Globals.ReportV3RemainderRulesHeight;
            Globals.BlockHashV2Height = Globals.IsTestNet ? Globals.BlockHashV2TestnetHeight : Globals.BlockHashV2Height;
            Globals.TransactionsAsWrittenHeight = Globals.IsTestNet ? Globals.TransactionsAsWrittenTestnetHeight : Globals.TransactionsAsWrittenHeight;
            Globals.S3CVaultMoveHeight = Globals.IsTestNet ? Globals.S3CVaultMoveTestnetHeight : Globals.S3CVaultMoveHeight;
            Globals.BridgeGiveBackMinimumHeight = Globals.IsTestNet ? Globals.BridgeGiveBackMinimumTestnetHeight : Globals.BridgeGiveBackMinimumHeight;
            Globals.SweepAndStepAgreeHeight = Globals.IsTestNet ? Globals.SweepAndStepAgreeTestnetHeight : Globals.SweepAndStepAgreeHeight;
            Globals.BtcOwnNodeRequiredHeight = Globals.IsTestNet ? Globals.BtcOwnNodeRequiredTestnetHeight : Globals.BtcOwnNodeRequiredHeight;
            Globals.SaleEntriesPaymentsOnlyHeight = Globals.IsTestNet ? Globals.SaleEntriesPaymentsOnlyTestnetHeight : Globals.SaleEntriesPaymentsOnlyHeight;
            Globals.RewriteRuleTypesHeight = Globals.IsTestNet ? Globals.RewriteRuleTypesTestnetHeight : Globals.RewriteRuleTypesHeight;
            Globals.VaultMadeWithinInputsHeight = Globals.IsTestNet ? Globals.VaultMadeWithinInputsTestnetHeight : Globals.VaultMadeWithinInputsHeight;
            Globals.UnplannableBurnRefundHeight = Globals.IsTestNet ? Globals.UnplannableBurnRefundTestnetHeight : Globals.UnplannableBurnRefundHeight;
            Globals.PrivateTxContractsNamedHeight = Globals.IsTestNet ? Globals.PrivateTxContractsNamedTestnetHeight : Globals.PrivateTxContractsNamedHeight;
            Globals.NftPurchaseKeyCapHeight = Globals.IsTestNet ? Globals.NftPurchaseKeyCapTestnetHeight : Globals.NftPurchaseKeyCapHeight;
            Globals.WithdrawalGateBlockHeightHeight = Globals.IsTestNet ? Globals.WithdrawalGateBlockHeightTestnetHeight : Globals.WithdrawalGateBlockHeightHeight;
            Globals.CommitmentDefaultFieldsHeight = Globals.IsTestNet ? Globals.CommitmentDefaultFieldsTestnetHeight : Globals.CommitmentDefaultFieldsHeight;
            Globals.BridgeLockIdClaimHeight = Globals.IsTestNet ? Globals.BridgeLockIdClaimTestnetHeight : Globals.BridgeLockIdClaimHeight;
            Globals.TransferInputsCapHeight = Globals.IsTestNet ? Globals.TransferInputsCapTestnetHeight : Globals.TransferInputsCapHeight;
            Globals.ShieldContractsNamedHeight = Globals.IsTestNet ? Globals.ShieldContractsNamedTestnetHeight : Globals.ShieldContractsNamedHeight;
            Globals.PrivateTxEntryLimitsHeight = Globals.IsTestNet ? Globals.PrivateTxEntryLimitsTestnetHeight : Globals.PrivateTxEntryLimitsHeight;
            Globals.TransparentContractsNamedHeight = Globals.IsTestNet ? Globals.TransparentContractsNamedTestnetHeight : Globals.TransparentContractsNamedHeight;
            Globals.TypeDefinedFieldsHeight = Globals.IsTestNet ? Globals.TypeDefinedFieldsTestnetHeight : Globals.TypeDefinedFieldsHeight;
            // END v2 testnet
            // The draw's and finality's clocks: the same on mainnet and the live testnet, whatever a custom testnet set before.
            Globals.CommitteeSeedLagBitcoinBlocks = Globals.CommitteeSeedLagStandardBitcoinBlocks;
            Globals.CommitteeSeedDeadlineBlocks = Globals.CommitteeSeedDeadlineStandardBlocks;
            Globals.FinalityEpochBlocks = Globals.FinalityEpochStandardBlocks;
            Globals.PinnedCheckpoints = (Globals.IsTestNet ? Globals.PinnedCheckpointsTestnet : Globals.PinnedCheckpointsMainnet).ToList();
            Globals.CheckpointPins = (Globals.IsTestNet ? Globals.CheckpointPinsTestnet : Globals.CheckpointPinsMainnet).ToList();
            Globals.BaseBridgeV6Height = Globals.IsTestNet ? Globals.BaseBridgeV6TestnetHeight : Globals.BaseBridgeV6Height;
            Globals.SaleStartBidRulesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.SaleStartBidRulesHeight;
            Globals.SalePaymentSharesHeight = Globals.IsTestNet ? Globals.SalePaymentSharesTestnetHeight : Globals.SalePaymentSharesHeight;
            Globals.BridgeVoteOncePerCasterHeight = Globals.IsTestNet ? Globals.BridgeVoteOncePerCasterTestnetHeight : Globals.BridgeVoteOncePerCasterHeight;
            Globals.BridgeExitCarriesTotalsHeight = Globals.IsTestNet ? Globals.BridgeExitCarriesTotalsTestnetHeight : Globals.BridgeExitCarriesTotalsHeight;
            Globals.BridgeVotesBoundToAttemptHeight = Globals.IsTestNet ? Globals.BridgeVotesBoundToAttemptTestnetHeight : Globals.BridgeVotesBoundToAttemptHeight;
            Globals.CanonicalInputHeight = Globals.IsTestNet ? Globals.CanonicalInputTestnetHeight : Globals.CanonicalInputHeight;
            Globals.WithdrawalUniqueIdRulesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.WithdrawalUniqueIdRulesHeight;
            Globals.RoyaltyRewriteRulesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.RoyaltyRewriteRulesHeight;
            Globals.ReserveTokenRulesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.ReserveTokenRulesHeight;
            Globals.ForgedVfxBurnHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.ForgedVfxBurnHeight;
            if (Globals.IsTestNet) Globals.ForgedVfxBurns.Clear(); // the forged VFX exists on mainnet only
            // Privacy stage 2 on testnet: with the fund-loss rules (reset 2026-10-13 from 1,099,400, which had passed).
            Globals.PrivateTxProofRulesHeight = Globals.IsTestNet ? Globals.FundLossAuditTestnetHeight : Globals.PrivateTxProofRulesHeight;
            Globals.PlonkCurrentRulesHeight = Globals.IsTestNet ? Globals.PlonkCurrentRulesTestnetHeight : Globals.PlonkCurrentRulesHeight;
            Globals.PlonkKeyBoundRulesHeight = Globals.IsTestNet ? Globals.PlonkKeyBoundRulesTestnetHeight : Globals.PlonkKeyBoundRulesHeight;
            Globals.StrictDataReaderHeight = Globals.IsTestNet ? Globals.StrictDataReaderTestnetHeight : Globals.StrictDataReaderHeight;
            // Bitcoin attestation (plan 8.4): observe from the tip of 2026-10-13, record with the fund-loss rules, enforce three days later.
            Globals.BitcoinAttestationObserveHeight = Globals.IsTestNet ? Globals.BitcoinAttestationObserveTestnetHeight : Globals.BitcoinAttestationObserveHeight;
            Globals.BitcoinAttestationRecordHeight = Globals.IsTestNet ? Globals.BitcoinAttestationRecordTestnetHeight : Globals.BitcoinAttestationRecordHeight;
            Globals.BitcoinAttestationHeight = Globals.IsTestNet ? Globals.BitcoinAttestationTestnetHeight : Globals.BitcoinAttestationHeight;
            Globals.VreeActivationHeight = Globals.IsTestNet ? Globals.VreeActivationTestnetHeight : Globals.VreeActivationHeight;
            Globals.BaseBridgeV4Height = Globals.IsTestNet ? Globals.BaseBridgeV4TestnetHeight : Globals.BaseBridgeV4Height;
            Globals.BaseCasterCatchUpHeight = Globals.IsTestNet ? BaseCasterCatchUpTestnetHeight : Globals.BaseCasterCatchUpHeight;
            // The membership chain: its height and the record it starts from go together (Globals.MembershipAnchorRecordHash).
            Globals.MembershipChainHeight = Globals.IsTestNet ? Globals.MembershipChainTestnetHeight : Globals.MembershipChainHeight;
            Globals.MembershipAnchorRecordHash = Globals.IsTestNet ? Globals.MembershipAnchorRecordHashTestnet : Globals.MembershipAnchorRecordHash;
            Globals.MembershipAnchorRecordJson = Globals.IsTestNet ? "" : Globals.MembershipAnchorRecordJson; // testnet's chain started long before
            if (Globals.IsTestNet) Globals.ShieldedSupplyCorrections.Clear(); // the testnet pool was never forged against
            Globals.ChainEpochList = Services.ChainEpochs.Parse(Globals.IsTestNet ? Globals.ChainEpochsTestnet : Globals.ChainEpochsMainnet);
            Globals.SlashCorrections = Globals.IsTestNet ? Globals.SlashCorrectionsTestnet : Globals.SlashCorrectionsMainnet;
            Globals.SlashResumes = Globals.IsTestNet ? Globals.SlashResumesTestnet : Globals.SlashResumesMainnet;
            if (Globals.IsCustomTestNet) ApplyCustomTestNetHeights();
            // A bridge exit names the Base address that burned only from ExitPartRefundHeight, and from
            // VaultShortfallSharedFromStartHeight an exit part's unpaid share is refunded to that address: the second is
            // never before the first, on any network.
            Globals.VaultShortfallSharedFromStartHeight = Math.Max(Globals.VaultShortfallSharedFromStartHeight, Globals.ExitPartRefundHeight);
            // The roles read the seats only once the seats are kept, evidence names messages only in the form that names
            // the chain, and the Base list is the seats only once the roles read them: on any network.
            Globals.SeatRolesHeight = Math.Max(Globals.SeatRolesHeight, Globals.SeatPopulationHeight);
            Globals.EvidenceRecordHeight = Math.Max(Globals.EvidenceRecordHeight, Globals.SlashableMessageV2Height);
            // Evidence is read with its dates as text and signed in the canonical form: never before either rule.
            Globals.EvidenceRecordHeight = Math.Max(Globals.EvidenceRecordHeight, Globals.CanonicalSignatureHeight);
            Globals.EvidenceRecordHeight = Math.Max(Globals.EvidenceRecordHeight, Globals.DataDatesAsTextHeight);
            // A release proof is checked only on the text that carries it, nothing burns before it is recorded, and an
            // election record burns only once an attestation does: on any network. Nothing burns before the release proof
            // judges released re-signs either, nor where the membership chain does not judge the block: the record checks
            // that keep a slashed address off a committee read the chain's records, so the burn is above the block that
            // starts the chain.
            Globals.ReleaseProofHeight = Math.Max(Globals.ReleaseProofHeight, Globals.SlashableMessageV2Height);
            Globals.SlashBurnHeight = Math.Max(Math.Max(Globals.SlashBurnHeight, Globals.EvidenceRecordHeight), Math.Max(Globals.ReleaseProofHeight,
                Globals.MembershipChainHeight == long.MaxValue ? long.MaxValue : Globals.MembershipChainHeight + 1));
            // Roles end for an address no bond held as of a block's parent, so the burn is at least two blocks above the one
            // that seeds the bonds: at or below it every caster reads unbonded, and one block above it a bond released at its
            // first look reads differently while the block is judged and when it is rebuilt.
            Globals.SlashBurnHeight = Math.Max(Globals.SlashBurnHeight,
                Globals.ValidatorBondHeight >= long.MaxValue - 2 ? long.MaxValue : Globals.ValidatorBondHeight + 2);
            // No offence burns without the ejection cap: every burn height is at or above it, on any network.
            Globals.SlashBurnHeight = Math.Max(Globals.SlashBurnHeight, Globals.SlashEjectionCapHeight);
            Globals.ElectionSlashBurnHeight = Math.Max(Globals.ElectionSlashBurnHeight, Globals.SlashEjectionCapHeight);
            Globals.ElectionSlashBurnHeight = Math.Max(Globals.ElectionSlashBurnHeight, Globals.SlashBurnHeight);
            // The key-share hold lengthens the evidence-window hold, so it starts no earlier; and it holds a leaving seat only
            // while its keys move, so it starts no earlier than a leaving seat migrating first: on any network.
            Globals.KeyShareHoldHeight = Math.Max(Globals.KeyShareHoldHeight, Math.Max(Globals.SlashBurnHeight, Globals.MigrateFirstHeight));
            // A committee is drawn only from seats the roles read, under the membership chain and the election that ratifies
            // it; votes are cast by the seats, name the chain and can be evidence; nothing acts on finality before it is
            // recorded, and a finality vote burns only once an attestation does: on any network.
            Globals.DrawnCommitteeHeight = Math.Max(Globals.DrawnCommitteeHeight, Math.Max(Globals.SeatRolesHeight, Math.Max(Globals.MembershipChainHeight, Globals.VreeActivationHeight)));
            Globals.FinalityVoteHeight = Math.Max(Globals.FinalityVoteHeight, Math.Max(Globals.SeatRolesHeight, Math.Max(Globals.SlashableMessageV2Height, Globals.EvidenceRecordHeight)));
            Globals.FinalityEnforceHeight = Math.Max(Globals.FinalityEnforceHeight, Globals.FinalityVoteHeight);
            // Suspended seats are no voters from the enforce height: from there few voters could decide. On mainnet, which has no finality
            // yet, never without the rule against that.
            Globals.FinalityLeastVotesHeight = Globals.IsTestNet ? Math.Max(Globals.FinalityLeastVotesHeight, Globals.FinalityEnforceHeight) : Globals.FinalityEnforceHeight;
            // A booking names its payment exactly from the first one a network takes, and a block carries a few of them. Not on testnet,
            // which took bookings before these rules.
            if (!Globals.IsTestNet)
            {
                Globals.PaymentNamedExactlyHeight = Math.Min(Globals.PaymentNamedExactlyHeight, Globals.OrphanedPaymentBookingHeight);
                Globals.PaymentBookingsPerBlockHeight = Math.Min(Globals.PaymentBookingsPerBlockHeight, Globals.OrphanedPaymentBookingHeight);
            }
            // A signed payment settles its withdrawal by a booking, and a booking of a payment the chain keeps: on any network.
            Globals.SignedPaymentSettlesHeight = Math.Max(Globals.SignedPaymentSettlesHeight, Math.Max(Globals.OrphanedPaymentBookingHeight, Globals.VreeActivationHeight));
            // And one signed for a bridge exit: the exit's part waits for its booking as a voided one does, and is signed for under its whole burn id.
            Globals.SignedExitPaymentSettlesHeight = Math.Max(Globals.SignedExitPaymentSettlesHeight,
                Math.Max(Globals.SignedPaymentSettlesHeight, Math.Max(Globals.ExitPartTakeoverHeight, Globals.BridgeExitFullReferenceHeight)));
            // An exit whose burn is consumed has its open parts refunded instead of being failed, by the rules that refund a part and that
            // hold a reopened part until its voiding spend is buried: on any network.
            Globals.ConsumedBurnExitRefundHeight = Math.Max(Globals.ConsumedBurnExitRefundHeight,
                Math.Max(Globals.ExitPartRefundHeight, Math.Max(Globals.ExitPartUnpaidRefundHeight, Globals.ExitPartTakeoverHeight)));
            // From the payout bound a payment signed at a fee the chain has no raise for is not taken for its withdrawal's own. On
            // mainnet, which does not have the bound yet, never without the rules that book such a payment, a withdrawal's or an exit's,
            // nor before finality, under which hardly any request or raise is lost after its payment is signed.
            if (!Globals.IsTestNet)
                Globals.TakeoverPayoutBoundHeight = Math.Max(Globals.TakeoverPayoutBoundHeight, Math.Max(Globals.SignedExitPaymentSettlesHeight, Globals.FinalityEnforceHeight));
            // The seats' roll call replaces how a finality outage is judged, tells who is online by the finality votes heard, and
            // brings suspended seats back at once; the attestation outage, which also reads what the committee carried, has
            // ended by then: on any network.
            Globals.SeatRollCallHeight = Math.Max(Globals.SeatRollCallHeight, Math.Max(Globals.FinalityEnforceHeight,
                Math.Max(Globals.SeatReturnsUnpacedHeight, Globals.BtcEventProofHeight)));
            // The seats in force vote after a whole exit time without a final checkpoint only where few voters never decide for all the seats,
            // and where the roll call tells a seat that had no vote yet from one that stopped voting: without it such seats were
            // suspended at every second change point, and a few others could keep them out of the voters. On mainnet, which has no
            // finality yet, together with the later of the two.
            Globals.FinalityVotersRenewedHeight = Math.Max(Globals.IsTestNet ? Globals.FinalityVotersRenewedHeight : 0, Math.Max(Globals.FinalityLeastVotesHeight, Globals.SeatRollCallHeight));
            // A term is ended early on the proof the roll call's votes give, and only a drawn committee always has one. A node that goes over to
            // the elected branch must let go of the committee records of the branch it leaves: on any network.
            Globals.EarlyTermEndHeight = Math.Max(Globals.EarlyTermEndHeight, Math.Max(Globals.MembershipUncarriedReplaceHeight,
                Math.Max(Globals.SeatRollCallHeight, Globals.DrawnCommitteeHeight)));
            // A reserve's payments wait for checkpoints a third of the seats alone cannot sign, and only once the electors can end the term of a
            // committee whose dates the validators do not sign: on any network.
            Globals.SignedReserveWaitHeight = Math.Max(Globals.SignedReserveWaitHeight, Math.Max(Globals.EarlyTermEndHeight, Globals.FinalityLeastVotesHeight));
            // A key's holders count by the roll call only once it is taken, an S3C key is told apart from CeremonyLivenessHeight,
            // a seat's sign of life as a block found it is kept from SweepAndStepAgreeHeight, and who asked to leave is told from
            // MigrateFirstHeight (without it a leaving seat would count for its keys to its exit point). And only once the electors can end
            // the term of a committee that leaves out what keeps seats on their keys (EarlyTermEndHeight): on any network.
            Globals.KeyHoldersBySeatHeight = Math.Max(Globals.KeyHoldersBySeatHeight, Math.Max(Math.Max(Globals.EarlyTermEndHeight, Globals.MigrateFirstHeight),
                Math.Max(Globals.CeremonyLivenessHeight, Globals.SweepAndStepAgreeHeight)));
            Globals.FinalitySlashBurnHeight = Math.Max(Globals.FinalitySlashBurnHeight, Math.Max(Globals.FinalityVoteHeight, Globals.SlashBurnHeight));
            Globals.FinalitySlashBurnHeight = Math.Max(Globals.FinalitySlashBurnHeight, Globals.SlashEjectionCapHeight);
            Globals.BaseBridgeV6Height = Math.Max(Globals.BaseBridgeV6Height, Globals.SeatRolesHeight);
            Globals.BaseListReferenceRuleHeight = Math.Max(Globals.BaseListReferenceRuleHeight, Globals.BaseBridgeV6Height);
            // The floor rides on the seats' attestation, which a payout needs only from the roles height.
            Globals.BaseBurnFloorHeight = Math.Max(Globals.BaseBurnFloorHeight, Globals.SeatRolesHeight);
            // Matching counts for the block's budget, and large vaults are matched in passes, only once there is a budget and coins are
            // read in value order: on any network.
            Globals.WithdrawalMatchBudgetHeight = Math.Max(Globals.WithdrawalMatchBudgetHeight, Math.Max(Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight));
            // What a block leaves of either goes on by the block's budget and in the order of the rows' tags, both kept from that height: on any network.
            Globals.WithdrawalWorkInTurnsHeight = Math.Max(Globals.WithdrawalWorkInTurnsHeight, Globals.WithdrawalMatchBudgetHeight);
            // Counted apart from the block's budget, and what it has no room for waits its turn among the held rows, kept from that height: on any network.
            Globals.CoinWaitsCountedHeight = Math.Max(Globals.CoinWaitsCountedHeight, Globals.WithdrawalMatchBudgetHeight);
            // Each sweep reads the largest coins first. Unused places are absent from the commitment.
            Globals.SweepsInTurnHeight = Math.Max(Globals.SweepsInTurnHeight, Math.Max(Globals.CoinsInValueOrderHeight, Globals.CommitmentDefaultFieldsHeight));
            Globals.ExitFeeWorkHeight = Math.Max(Math.Max(Globals.ExitFeeWorkHeight, Globals.CommitmentDefaultFieldsHeight), Math.Max(Globals.CoinsInValueOrderHeight, Globals.ExitHolderControlHeight));
            // On mainnet the rules that keep a recovery's, a token credit's and every other bounded row's writes within a row's size limit start no later
            // than an incomplete apply stops the chain (it holds the slashing digest from EvidenceRecordHeight): a write that
            // failed between the two would stop it for good. (Testnet and Marigold set them together or already run both.)
            if (!Globals.IsTestNet)
            {
                Globals.CsReportV3RulesHeight = Math.Min(Globals.CsReportV3RulesHeight, Globals.EvidenceRecordHeight);
                Globals.TokenEntryBoundHeight = Math.Min(Globals.TokenEntryBoundHeight, Globals.EvidenceRecordHeight);
                Globals.ContractTextBoundHeight = Math.Min(Globals.ContractTextBoundHeight, Globals.EvidenceRecordHeight);
                // The other rules that bound a state row's size: an NFT's purchase keys by count and length, a sale's fields
                // (its cancelled buyers among them), and a watched vault's ledger moved to one row per holder (the contract
                // row held every holder). The NFT bounds also start with the report-v3 rules, so the next mainnet release
                // carries them, and the field bound no later than the listing-key rule, from which cancelled buyers are kept.
                Globals.NftPurchaseKeyCapHeight = Math.Min(Globals.NftPurchaseKeyCapHeight, Math.Min(Globals.EvidenceRecordHeight, Globals.CsReportV3RulesHeight));
                Globals.NftSaleFieldBoundHeight = Math.Min(Globals.NftSaleFieldBoundHeight,
                    Math.Min(Math.Min(Globals.EvidenceRecordHeight, Globals.CsReportV3RulesHeight), Globals.SaleListingKeyHeight));
                Globals.VaultLedgerHeight = Math.Min(Globals.VaultLedgerHeight, Globals.EvidenceRecordHeight);
            }
            // What a block writes is counted by rows, a holder's position one of them, so only once the ledgers have left their contracts;
            // and a recovery goes on from block to block by the rules that move its parts, each of which it needs: on any network.
            Globals.BlockWriteLimitHeight = Math.Max(Globals.BlockWriteLimitHeight, Math.Max(Globals.VaultLedgerHeight,
                Math.Max(Globals.CsReportV3RulesHeight, Math.Max(Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight))));
            Globals.ReserveSettlementHeight = Math.Max(Globals.ReserveSettlementHeight, Math.Max(Globals.BlockWriteLimitHeight, Globals.SignedReserveWaitHeight));
            // A block's root has one spelling for each amount, so it starts no earlier than a transaction's own hash takes only that one: on any network.
            Globals.TransactionsAsWrittenHeight = Math.Max(Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight);
            // A correction or resume list this node cannot apply as every node does (a malformed entry, one at or below the
            // burn height) stops it here, as unreadable chain epochs do.
            Services.SlashCorrections.Validate(Globals.SlashCorrections, Globals.SlashBurnHeight);
            Services.SlashResumes.Validate(Globals.SlashResumes, Globals.SlashBurnHeight);
        }

        /// <summary>
        /// The block by which every rule is active on a custom testnet (Marigold). Such a chain starts from genesis, so
        /// the heights the live testnet staged later (7,400, 107,700, 152,000, 205,615: that chain was already running)
        /// start here instead: the last of the genesis-staged heights (bonds 399, fund-loss rules 400, Bitcoin
        /// attestation 401). The heights at or below it keep their testnet values. VrfSeedHeight here puts the first
        /// epoch's anchor at block 301: a validator produces from 401 only if registered before block 301.
        /// </summary>
        public const long CustomTestNetRulesHeight = BitcoinAttestationTestnetHeight;

        /// <summary>
        /// Rules added after Marigold was already running take effect from this later block, not from
        /// <see cref="CustomTestNetRulesHeight"/>: a rule dated before the chain's tip would judge blocks that were
        /// produced under the old rules, so a node syncing Marigold from block 0 would refuse its own history. 8,500 was
        /// about 1,950 blocks past the tip (6,549) when the input-format rules reached devnet on 2026-11-24, room to
        /// upgrade every Marigold node first.
        /// </summary>
        public const long CustomTestNetInputRulesHeight = 8500;

        /// <summary>
        /// Rules added once Marigold had passed <see cref="CustomTestNetInputRulesHeight"/> take effect from this block: dated
        /// 8,500 they would judge blocks Marigold mined before its nodes ran them, and a node syncing from block 0 would
        /// refuse, or apply differently, its own history. Set on 2026-11-27 with Marigold's tip about 25,000, room to
        /// upgrade every Marigold node first.
        /// </summary>
        public const long CustomTestNetLateRulesHeight = 30_000;

        /// <summary>
        /// Rules added once Marigold had passed <see cref="CustomTestNetLateRulesHeight"/> take effect from this block, for the
        /// same reason: a rule dated before the tip would judge blocks mined before the nodes ran it. Set on 2026-12-01 with
        /// Marigold's tip at 51,143, room to upgrade every Marigold node first.
        /// </summary>
        public const long CustomTestNetDecemberRulesHeight = 60_000;


        /// <summary>
        /// Marigold's height for the rules of the Bitcoin attestation batch of December 2026: above its tip on the day they
        /// merge (Marigold passed CustomTestNetDecemberRulesHeight with them still open), so no block mined before the nodes
        /// ran them is judged by them. Set on 2026-12-04: Marigold's tip was 59,456 late on 2026-12-03 and moves about 5,000 a
        /// day; checked against the tip on merge day.
        /// </summary>
        public const long CustomTestNetDecemberLateRulesHeight = 80_000;

        /// <summary>
        /// Marigold's height for the follow-up rules of 2026-12-05: above its tip on the day they merge (Marigold nears
        /// CustomTestNetDecemberLateRulesHeight before they can be on every node), so no block mined before the nodes ran
        /// them is judged by them. Marigold's tip was 59,456 late on 2026-12-03 and moves about 5,000 a day; checked against
        /// the tip on merge day.
        /// </summary>
        public const long CustomTestNetFollowUpRulesHeight = 100_000;

        /// <summary>
        /// <see cref="BaseCasterCatchUpHeight"/> on the live testnet: unset until the release that carries it, then the first
        /// epoch boundary (a multiple of 7,200) a couple of days past the tip, so the contract's signers upgrade first.
        /// </summary>
        public const long BaseCasterCatchUpTestnetHeight = 266_400L;

        /// <summary>
        /// <see cref="BaseCasterCatchUpHeight"/> on a custom testnet: an epoch boundary (5 x 7,200) ahead of Marigold's tip when
        /// it was set, so every signer runs the rule before the first boundary it governs.
        /// </summary>
        public const long CustomTestNetBaseCasterCatchUpHeight = 36_000;

        /// <summary>
        /// The membership chain on the live testnet (MembershipChain): from 261,100, with the release's other rules, and
        /// <see cref="MembershipAnchorRecordHashTestnet"/> pinned the same day.
        /// </summary>
        public const long MembershipChainTestnetHeight = 261_100L;

        /// <summary>
        /// The record the live testnet's membership chain starts from (see Globals.MembershipAnchorRecordHash): record 198, a
        /// Promotion in force from 230,351. Read 2026-11-30 from every testnet node with a validator API (the three seeds and
        /// twelve validators), all on the same sequence and hash; the head since 230,351, about four days; the last elected
        /// term (record 147) ended at the rotation at 201,127, so no term is open.
        /// </summary>
        public const string MembershipAnchorRecordHashTestnet = "a0dbf7253d9dc45efd51924b1d4047bf5543e746a90e402b27aab0fc80ea9ae7";

        /// <summary>
        /// The membership chain on Marigold. Until <see cref="CustomTestNetMembershipAnchorRecordHash"/> is pinned the chain's
        /// rules do not start here at any height; once it is, the chain starts at the first block that carries it, which every
        /// producer holding the anchor makes (MembershipChain.AttachPending). Not to be raised: the drawn committees and the
        /// rules that follow them take the later of their own height and this one (ApplyNetworkHeights), and they are active
        /// on Marigold already.
        /// </summary>
        public const long CustomTestNetMembershipChainHeight = 60_000;

        /// <summary>
        /// The record Marigold's membership chain starts from. Empty: not started. Pinned on release day, and before
        /// Globals.MembershipChainStartRequiredHeight (MembershipChain.NotStartedRefusal) is reached:
        /// <list type="bullet">
        /// <item>the newest ScheduledRotation (or election) every node reports (valapi GetMembershipRecord on the seeds and a
        /// sample of validators, the same sequence and hash): Marigold starts a term every 600 blocks, so every record is
        /// inside one, and the chain reads no record below its anchor;</item>
        /// <item>recent: the block that starts the chain carries the anchor and every record after it, at most
        /// MembershipChain.MaxActivationRunRecords, and a record past that count could not be carried later.</item>
        /// </list>
        /// Read 2026-12-12 at tip 117,417: head record 209 (Promotion, from 117,120) on all three seeds, after rotation 208.
        /// </summary>
        public const string CustomTestNetMembershipAnchorRecordHash = "";

        /// <summary>
        /// <see cref="ExitPartUnpaidRefundHeight"/> on Marigold. Added with Marigold's tip about 46,100 (2026-11-30, about
        /// 7,000 blocks a day), so a later block again: 72,000 leaves a few days to upgrade every Marigold node first. Move it
        /// if the devnet is near it before the rollout.
        /// </summary>
        public const long CustomTestNetExitPartUnpaidRefundHeight = 72_000;

        /// <summary>
        /// <see cref="VaultRemainderMinimumHeight"/> on Marigold. Added with Marigold's tip about 111,500 on 11 December 2026,
        /// so a later block again: 120,000 leaves about a day (7,200 blocks a day) to upgrade every Marigold node first. Move
        /// it if the devnet is near it before the rollout.
        /// </summary>
        public const long CustomTestNetVaultRemainderMinimumHeight = 123_000;

        /// <summary>
        /// Marigold's height for the trust-model rules (the seats, slashing, drawn committees and finality, the Base V6
        /// contract, and the key and exit rules after them): released 10 Dec 2026 at Marigold's tip 106,536, about three
        /// hours ahead.
        /// </summary>
        public const long CustomTestNetTrustModelRulesHeight = 107_500;
        /// <summary>
        /// Marigold's height for the burns (Globals.SlashBurnHeight, ElectionSlashBurnHeight, FinalitySlashBurnHeight): a day
        /// (7,200 blocks) after its trust-model height, so the rules run a day before anything is burned. The key-share hold
        /// starts no earlier than the burn (ApplyNetworkHeights), so it is here too.
        /// </summary>
        public const long CustomTestNetSlashBurnRulesHeight = CustomTestNetTrustModelRulesHeight + 7_200;
        /// <summary>
        /// The major version of the release that sets Marigold's trust-model heights (Globals.SlashableMessageV2MajorVer):
        /// from its V2 height a peer must run it, and below it the previous major is still a peer.
        /// </summary>
        public const int CustomTestNetSlashableMessageV2MajorVer = 11;
        /// <summary>
        /// Marigold's seat anchor (Globals.SeatAnchorHeight): its tip on the day the trust-model heights were released, a block
        /// already mined. Without it Marigold took the live testnet's 0, no bond was funded by it, and the first P was empty:
        /// the first drawn term would have lapsed with no seats to elect its successor.
        /// </summary>
        public const long CustomTestNetSeatAnchorHeight = 106_536;
        /// <summary>
        /// Marigold's height for bonds funded by its seat anchor counting as aged (Globals.SeatAnchorAgeHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, a seat change point after its first seats, for the same reason. Move it with
        /// the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetSeatAnchorAgeHeight = 259_300;
        /// <summary>
        /// Marigold's heights for the seats and the rules built on them (Globals.SeatPopulationHeight and the five beside
        /// it). Set to Marigold's trust-model height.
        /// </summary>
        public const long CustomTestNetSeatPopulationHeight = CustomTestNetTrustModelRulesHeight;
        public const long CustomTestNetSeatRolesHeight = CustomTestNetTrustModelRulesHeight;
        public const long CustomTestNetCeremonyStartSignedHeight = CustomTestNetTrustModelRulesHeight;
        public const long CustomTestNetSlashableMessageV2Height = CustomTestNetTrustModelRulesHeight;
        public const long CustomTestNetEvidenceRecordHeight = CustomTestNetTrustModelRulesHeight;
        public const long CustomTestNetBaseBridgeV6Height = CustomTestNetTrustModelRulesHeight;
        /// <summary>
        /// Marigold's slashing heights (Globals.ReleaseProofHeight, SlashBurnHeight, ElectionSlashBurnHeight): the release proof
        /// at its trust-model height, the burns at its burn height.
        /// </summary>
        public const long CustomTestNetReleaseProofHeight = CustomTestNetTrustModelRulesHeight;
        public const long CustomTestNetSlashBurnHeight = CustomTestNetSlashBurnRulesHeight;
        public const long CustomTestNetElectionSlashBurnHeight = CustomTestNetSlashBurnRulesHeight;
        /// <summary>
        /// Marigold's corrections (Globals.SlashCorrections), for the drill: pinned in the release that runs it, above its
        /// SlashBurnHeight. Empty. Set only here (and by the tests).
        /// </summary>
        public static IReadOnlyList<Services.SlashCorrection> CustomTestNetSlashCorrections { get; internal set; } = Array.Empty<Services.SlashCorrection>();
        /// <summary>
        /// Marigold's height for the ejection cap (Globals.SlashEjectionCapHeight): its attestation burn height, read from that
        /// constant so the cap moves with it. No burn height is ever below the cap, so Marigold's three burn heights stay
        /// where they are set.
        /// </summary>
        public const long CustomTestNetSlashEjectionCapHeight = CustomTestNetSlashBurnHeight;
        /// <summary>Marigold's resumes (Globals.SlashResumes), for a pause drill: pinned in the release that runs it. Empty. Set only here (and by the tests).</summary>
        public static IReadOnlyList<Services.SlashResume> CustomTestNetSlashResumes { get; internal set; } = Array.Empty<Services.SlashResume>();
        /// <summary>
        /// Marigold's heights for drawn committees and finality (Globals.DrawnCommitteeHeight, FinalityVoteHeight,
        /// FinalityEnforceHeight, FinalitySlashBurnHeight): its trust-model height, the finality burn at its burn height.
        /// </summary>
        public const long CustomTestNetDrawnCommitteeHeight = CustomTestNetTrustModelRulesHeight;
        public const long CustomTestNetFinalityVoteHeight = CustomTestNetTrustModelRulesHeight;
        public const long CustomTestNetFinalityEnforceHeight = CustomTestNetTrustModelRulesHeight;
        public const long CustomTestNetFinalitySlashBurnHeight = CustomTestNetSlashBurnRulesHeight;
        /// <summary>Marigold's height for the response to a key a departed holder still has a share of (Globals.UnsweptResponseHeight): its trust-model height.</summary>
        public const long CustomTestNetUnsweptResponseHeight = CustomTestNetTrustModelRulesHeight;
        /// <summary>Marigold's height for the stagger moving on past a stuck pick (Globals.StaggerMoveOnHeight): its trust-model height.</summary>
        public const long CustomTestNetStaggerMoveOnHeight = CustomTestNetTrustModelRulesHeight;
        /// <summary>Marigold's height for a leaving seat migrating first (Globals.MigrateFirstHeight): its trust-model height.</summary>
        public const long CustomTestNetMigrateFirstHeight = CustomTestNetTrustModelRulesHeight;
        /// <summary>Marigold's height for the key-share hold of an exited bond (Globals.KeyShareHoldHeight): its burn height, as the hold starts no earlier than the burn.</summary>
        public const long CustomTestNetKeyShareHoldHeight = CustomTestNetSlashBurnRulesHeight;
        /// <summary>
        /// Marigold's height for the strict booking attestations (Globals.StrictBookingAttestationsHeight): a seat change point
        /// (107,500 + 32 x 600), about two days past Marigold's tip on 11 December 2026, so every node runs the rule before it.
        /// </summary>
        public const long CustomTestNetStrictBookingAttestationsHeight = 126_700;
        /// <summary>
        /// Marigold's height for the trust model's repairs (Globals.TrustModelRepairHeight): the trust model already ran there
        /// without them, so they start above the blocks made before them. A seat change point (107,500 + 9 x 600), four change
        /// points past Marigold's tip of 110,422 on 11 December 2026 at 17:53 UTC, so every node is rolled one caster at a
        /// time between change points before it.
        /// </summary>
        public const long CustomTestNetTrustModelRepairHeight = 112_900;
        /// <summary>
        /// Marigold's height for the rules answering ChainSecurity's second report (December 2026): above its tip on the
        /// day they merge, so no block mined before every node ran them is judged by them. Marigold's tip was 110,422 on
        /// 11 December 2026 and moves about 5,000 a day; checked against the tip on merge day.
        /// </summary>
        public const long CustomTestNetReportV2RulesHeight = 135_000;
        public const long CustomTestNetSecondCheckRulesHeight = 145_000;
        /// <summary>
        /// The rules answering the third report of the outside review (Version 3): one height on Marigold for all of them.
        /// Set on 20 December 2026 from Marigold's tip (about 171,000, some 290 blocks an hour), so every node runs them
        /// before the block they start at, ahead of the testnet release at 420,700. A seat change point (107,500 + 110 x 600).
        /// </summary>
        public const long CustomTestNetReportV3RulesHeight = 173_500;
        /// <summary>
        /// The report-v3 follow-up rules merged on 20 December 2026 after the build Marigold rolled to that morning
        /// (StoredBodyReadCountHeight, ClockedReturnReferenceHeight, KeptSeatsHoldJoinsHeight, BackingFourInputsHeight, and
        /// CeremonyStopCountsLeavingHeight, VaultPinBudgetHeight): at
        /// <see cref="CustomTestNetReportV3RulesHeight"/> the blocks from 173,500 until every node ran them were made without
        /// them. A placeholder above Marigold's tip, to be set from the tip on the day the build carrying them rolls out. A
        /// seat change point (107,500 + 155 x 600), as two of them act at change points.
        /// </summary>
        public const long CustomTestNetReportV3FollowUpRulesHeight = 200_500;
        /// <summary>
        /// The first group of rules answering the fourth report of the outside review (Version 4) on Marigold.
        /// Provisional: set from Marigold's tip on the day the build carrying them rolls out. A seat change point
        /// (107,500 + 205 x 600).
        /// </summary>
        public const long CustomTestNetReportV4RulesHeight = 230_500;
        /// <summary>Marigold starts the withdrawal matching budget separately, after the first group of rules.</summary>
        public const long CustomTestNetWithdrawalMatchBudgetHeight = 245_000;
        /// <summary>Marigold's provisional height for planning sweeps in turn, to be checked before rollout.</summary>
        public const long CustomTestNetSweepsInTurnHeight = 259_300;
        /// <summary>Marigold's provisional height for counting exit fees by part and raising them in turns.</summary>
        public const long CustomTestNetExitFeeWorkHeight = 259_300;
        public const long CustomTestNetReserveSettlementHeight = 259_300;
        /// <summary>
        /// Marigold's height for the least number of finality votes (Globals.FinalityLeastVotesHeight): about two days (7,200 blocks a
        /// day) after <see cref="CustomTestNetReportV4RulesHeight"/>, to upgrade every Marigold node first. Move it if the devnet
        /// is near it before the rollout. A seat change point (107,500 + 229 x 600).
        /// </summary>
        public const long CustomTestNetFinalityLeastVotesHeight = 244_900;
        /// <summary>
        /// Marigold's height for signed payments settling their withdrawals (Globals.SignedPaymentSettlesHeight): that of
        /// <see cref="CustomTestNetFinalityLeastVotesHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetSignedPaymentSettlesHeight = 244_900;
        /// <summary>
        /// Marigold's height for the seats in force voting after a whole exit time without a final checkpoint
        /// (Globals.FinalityVotersRenewedHeight): about two days after <see cref="CustomTestNetFinalityLeastVotesHeight"/>, to upgrade every
        /// Marigold node first. Move it if the devnet is near it before the rollout. A seat change point (107,500 + 253 x 600).
        /// </summary>
        public const long CustomTestNetFinalityVotersRenewedHeight = 259_300;
        /// <summary>
        /// Marigold's height for the limit on what a block makes the nodes write (Globals.BlockWriteLimitHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetBlockWriteLimitHeight = 259_300;
        /// <summary>
        /// Marigold's height for counting what a block reads to tell how long coins wait (Globals.CoinWaitsCountedHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetCoinWaitsCountedHeight = 259_300;
        /// <summary>
        /// Marigold's height for blocks that commit to their transactions as they are written (Globals.TransactionsAsWrittenHeight):
        /// about two days after <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, to upgrade every Marigold node first. Move it with
        /// the tip on the day the build rolls out. A seat change point (107,500 + 277 x 600).
        /// </summary>
        public const long CustomTestNetTransactionsAsWrittenHeight = 273_700;
        /// <summary>
        /// Marigold's height for the form of the records in a membership run (Globals.MembershipRunFormHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetMembershipRunFormHeight = 259_300;
        /// <summary>Marigold's provisional height for recovery to the same account. Check against the tip before rollout.</summary>
        public const long CustomTestNetRecoverySameAccountHeight = 259_300;
        /// <summary>
        /// Marigold's height for vault key rows keeping their vault's class (Globals.KeyClassRecordedHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetKeyClassRecordedHeight = 259_300;
        /// <summary>
        /// Marigold's height for what a CallBack() costs and leaves (Globals.CallBackCostHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetCallBackCostHeight = 259_300;
        /// <summary>
        /// Marigold's height for the draw of block makers by their keys (Globals.DrawByKeyHeight): unset. Every caster there needs the build before it, so
        /// it is set, ahead of the tip, on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetDrawByKeyHeight = long.MaxValue;
        /// <summary>
        /// Marigold's height for reserve payments that wait between signed checkpoints (Globals.SignedReserveWaitHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetSignedReserveWaitHeight = 259_300;
        /// <summary>
        /// Marigold's height for a voter's balance being asked for in every block (Globals.VoterBalanceAlwaysHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetVoterBalanceAlwaysHeight = 259_300;
        /// <summary>
        /// Marigold's height for votes that are a TopicVote() (Globals.VoteIsTopicVoteHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetVoteIsTopicVoteHeight = 259_300;
        /// <summary>
        /// Marigold's height for signed payments settling their bridge exits (Globals.SignedExitPaymentSettlesHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetSignedExitPaymentSettlesHeight = 259_300;
        /// <summary>
        /// Marigold's height for withdrawals whose transactions spend different coins (Globals.PaymentsOnOtherCoinsHeight): about two days
        /// after <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, to upgrade every Marigold node first. Move it with the tip on the
        /// day the build rolls out. A seat change point (107,500 + 277 x 600).
        /// </summary>
        public const long CustomTestNetPaymentsOnOtherCoinsHeight = 273_700;
        /// <summary>
        /// Marigold's height for payment bookings naming their payment exactly (Globals.PaymentNamedExactlyHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetPaymentNamedExactlyHeight = 259_300;
        /// <summary>
        /// Marigold's height for the payment bookings a block carries (Globals.PaymentBookingsPerBlockHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetPaymentBookingsPerBlockHeight = 259_300;
        /// <summary>
        /// Marigold's height for paying shares back and closing withdrawals in turns (Globals.WithdrawalWorkInTurnsHeight): that of
        /// <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason. Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetWithdrawalWorkInTurnsHeight = 259_300;
        /// <summary>
        /// Marigold's height for refunding the open parts of an exit whose burn is consumed instead of failing it
        /// (Globals.ConsumedBurnExitRefundHeight): that of <see cref="CustomTestNetFinalityVotersRenewedHeight"/>, for the same reason.
        /// Move it with the tip on the day the build rolls out.
        /// </summary>
        public const long CustomTestNetConsumedBurnExitRefundHeight = 259_300;
        /// <summary>
        /// Marigold's height for the limits on reading a transaction's contract bodies (Globals.ContractReadLimitsHeight).
        /// Added with Marigold's tip about 111,500 on 11 December 2026, so a later block again: 120,000 leaves about a day
        /// (7,200 blocks a day) to upgrade every Marigold node first. Move it if the devnet is near it before the rollout.
        /// </summary>
        public const long CustomTestNetContractReadLimitsHeight = 123_000;
        /// <summary>
        /// Marigold's change points come every 600 blocks, so a term's seed must be fixed nearer and ready sooner (its signet
        /// is mined by the farm); its checkpoints come every 10 blocks so finality can be soaked in hours.
        /// </summary>
        public const long CustomTestNetCommitteeSeedLagBitcoinBlocks = 2L;
        public const long CustomTestNetCommitteeSeedDeadlineBlocks = 60L;
        public const long CustomTestNetFinalityEpochBlocks = 10L;

        /// <summary>
        /// Marigold runs the seats on a short clock, so a seat's age, the join pace and the change points can be soaked in
        /// days, not months: two days of age, a change point every 600 blocks, the join pace counted over two days. The
        /// live testnet and mainnet keep the real values.
        /// </summary>
        public const long CustomTestNetSeatAgeBlocks = 14_400L;
        public const long CustomTestNetSeatChangePointBlocks = 600L;
        public const long CustomTestNetSeatJoinWindowBlocks = 14_400L;
        /// <summary>On the same short clock: suspended after half a day of silence, an exit two days after that.</summary>
        public const long CustomTestNetSeatSuspendBlocks = 3_600L;
        public const long CustomTestNetSeatSuspendedExitBlocks = 14_400L;
        /// <summary>On the same short clock: a holder silent for 1,200 blocks counts as gone, a re-key is given 2,400, the move to the pair ends after 14,400.</summary>
        public const long CustomTestNetSeatWatchBlocks = 1_200L;
        public const long CustomTestNetRekeyBudgetBlocks = 2_400L;
        public const long CustomTestNetPairMoveLastBlocks = 14_400L;
        /// <summary>The signing record's window on the same short clock: one change point.</summary>
        public const long CustomTestNetSigningRecordBlocks = 600L;

        /// <summary>
        /// The custom testnet's heights, over the testnet ones. Config.ProcessConfig selects a custom testnet after
        /// Program.cs and the Warden first apply the heights, so it applies them again once it has.
        /// </summary>
        private static void ApplyCustomTestNetHeights()
        {
            const long h = CustomTestNetRulesHeight;
            // The devnet chain's blocks 399 and 400 (Globals.PathAuditRulesPriorBlockTime): its path-audit rules start at 400 as on testnet.
            Globals.PathAuditRulesPriorBlockTime = 1_795_472_868L;
            Globals.PathAuditRulesBlockTime = 1_795_472_874L;
            Globals.TXHeightRule3 = h;
            // Testnet 7,400 (LedgerRulesBatchTestnetHeight)
            Globals.ReserveRecoverReadsEveryRowHeight = h;
            Globals.VbtcEnvelopeRulesHeight = h;
            Globals.ReserveNonTransferAmountHeight = h;
            Globals.FeeBelowOneVfxHeight = h;
            Globals.OneMovePerContractHeight = h;
            Globals.VrfSeedHeight = h;
            Globals.TxHashGuardByTimeHeight = h;
            Globals.DataOwnerBoundHeight = h;
            Globals.TokenTransferRecipientFirstHeight = h;
            Globals.AdnrNameGrammarHeight = h;
            Globals.TokenMintRulesHeight = h;
            Globals.BlockTransactionCapHeight = h;
            Globals.FractionalAmountRehashHeight = h;
            Globals.RecipientNetworkByteHeight = h;
            Globals.VoteTopicRulesHeight = h;
            Globals.TopicAddDeterministicHeight = h;
            Globals.LegacyNameReservedHeight = h;
            Globals.EvolveRulesHeight = h;
            Globals.ShieldSpendsNothingHeight = h;
            Globals.SignerAgeFromEpochZeroHeight = h;
            Globals.ContractPayloadArrayHeight = h;
            Globals.BtcNameOneRecordPerAddressHeight = h;
            Globals.BtcNameSignerOwnsAddressHeight = h;
            // Testnet 107,700
            Globals.VreeActivationHeight = h;
            // Testnet 152,000
            Globals.ContractBodyLimitsHeight = h;
            Globals.EvolveSpecificNeedsContractHeight = h;
            Globals.BridgeVoidKeepsLocksHeight = h;
            // Testnet 205,615
            Globals.SaleListingKeyHeight = h;
            Globals.JsonCommentDataRuleHeight = h;
            Globals.WithdrawalDestinationRecheckHeight = h;
            Globals.BridgeFailKeepsLocksHeight = h;
            Globals.VaultMinimumPositionHeight = h;
            Globals.SalePaymentSharesHeight = h;
            Globals.BridgeVoteOncePerCasterHeight = h;
            Globals.BridgeExitCarriesTotalsHeight = h;
            Globals.PlonkCurrentRulesHeight = h;
            // Not yet on the live testnet. Added while Marigold was running, so from a later block (see above).
            Globals.CanonicalInputHeight = CustomTestNetInputRulesHeight;
            Globals.RawDataVerbatimHeight = CustomTestNetInputRulesHeight;
            Globals.StrictDataReaderHeight = CustomTestNetInputRulesHeight;
            Globals.ContractBodyKeySpellingHeight = CustomTestNetInputRulesHeight;
            Globals.ContractRunLimitsHeight = CustomTestNetInputRulesHeight;
            Globals.VrfMixHeight = CustomTestNetInputRulesHeight;
            Globals.BridgeLockMinimumHeight = CustomTestNetLateRulesHeight;
            Globals.BridgeAllocationsArrayHeight = CustomTestNetLateRulesHeight;
            Globals.ExitPartTakeoverHeight = CustomTestNetLateRulesHeight;
            Globals.BridgeBurnRefundHeight = CustomTestNetLateRulesHeight;
            Globals.ExitMinPayoutHeight = CustomTestNetLateRulesHeight;
            Globals.ExitPartRefundHeight = CustomTestNetLateRulesHeight;
            Globals.ExitPartUnpaidRefundHeight = CustomTestNetExitPartUnpaidRefundHeight;
            Globals.BridgeExitFullReferenceHeight = CustomTestNetDecemberRulesHeight;
            Globals.OrphanedPaymentBookingHeight = CustomTestNetDecemberRulesHeight;
            Globals.StrictBookingAttestationsHeight = CustomTestNetStrictBookingAttestationsHeight;
            Globals.CanonicalReadsHeight = CustomTestNetReportV2RulesHeight;
            Globals.CanonicalSignatureHeight = CustomTestNetDecemberRulesHeight;
            Globals.ReplacementRealSizeHeight = CustomTestNetDecemberRulesHeight;
            Globals.DownloadCertificateHeight = CustomTestNetDecemberRulesHeight;
            Globals.VreeRungReplaceHeight = CustomTestNetDecemberRulesHeight;
            Globals.RekeyDueTimeHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.ExitShareGivenBackHeight = CustomTestNetFollowUpRulesHeight;
            Globals.RekeyDueTimeBackfillHeight = CustomTestNetFollowUpRulesHeight;
            Globals.KeyAbovePairHeight = CustomTestNetFollowUpRulesHeight;
            Globals.WithdrawalUniqueIdUnpaddedHeight = CustomTestNetFollowUpRulesHeight;
            Globals.ExitBurnerRequiredHeight = CustomTestNetFollowUpRulesHeight;
            Globals.SalePaymentsReadAsAppliedHeight = CustomTestNetFollowUpRulesHeight;
            Globals.BridgeAllocationsDrawnHeight = CustomTestNetFollowUpRulesHeight;
            Globals.SiblingKeyHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.SignerEndorsementHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.SignerSetCapHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.DepositMaturityHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.RewindMustDivergeHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.ExitReopenFromVoidingBlockHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.BtcTxMoneyRangeHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.BtcHeaderLimitsHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.FreezeRecreatedCoinHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.ShownPaymentHoldsItsCoinsHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.RekeyEligibleBeforeBlockHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.CertificateCheckBoundHeight = CustomTestNetDecemberRulesHeight;
            Globals.RetiredKeyHealthHeight = CustomTestNetDecemberRulesHeight;
            Globals.DataEdgeWhitespaceHeight = CustomTestNetDecemberRulesHeight;
            Globals.DataDatesAsTextHeight = CustomTestNetDecemberRulesHeight;
            Globals.VaultShortfallSharedFromStartHeight = CustomTestNetDecemberRulesHeight;
            Globals.BridgeVaultKeyFloorHeight = CustomTestNetDecemberRulesHeight;
            Globals.RekeyCeremonyTimeHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.VaultKeyPairHeight = CustomTestNetDecemberLateRulesHeight;
            Globals.PoolUnlockCreditsAddressHeight = CustomTestNetLateRulesHeight;
            Globals.BridgeLockEvmAddressHeight = CustomTestNetLateRulesHeight;
            Globals.WithdrawalOwnScriptAttributionHeight = CustomTestNetLateRulesHeight;
            Globals.VaultLedgerHeight = CustomTestNetLateRulesHeight;
            Globals.PlonkKeyBoundRulesHeight = CustomTestNetLateRulesHeight;
            Globals.BridgeVotesBoundToAttemptHeight = CustomTestNetLateRulesHeight;
            Globals.BridgeAllocationsSignableHeight = CustomTestNetLateRulesHeight;
            Globals.BridgeLockPartMinimumHeight = CustomTestNetLateRulesHeight;
            Globals.VaultRemainderMinimumHeight = CustomTestNetVaultRemainderMinimumHeight;
            Globals.BaseCasterCatchUpHeight = CustomTestNetBaseCasterCatchUpHeight;
            Globals.MembershipChainHeight = CustomTestNetMembershipChainHeight;
            Globals.MembershipAnchorRecordHash = CustomTestNetMembershipAnchorRecordHash;
            Globals.MembershipAnchorRecordJson = "";                                // none shipped on the custom testnet
            Globals.SeatAnchorHeight = CustomTestNetSeatAnchorHeight;
            Globals.SeatAnchorAgeHeight = CustomTestNetSeatAnchorAgeHeight;
            Globals.SeatPopulationHeight = CustomTestNetSeatPopulationHeight;
            Globals.SeatRolesHeight = CustomTestNetSeatRolesHeight;
            Globals.CeremonyStartSignedHeight = CustomTestNetCeremonyStartSignedHeight;
            Globals.SlashableMessageV2Height = CustomTestNetSlashableMessageV2Height;
            Globals.SlashableMessageV2MajorVer = CustomTestNetSlashableMessageV2MajorVer;
            Globals.EvidenceRecordHeight = CustomTestNetEvidenceRecordHeight;
            Globals.ReleaseProofHeight = CustomTestNetReleaseProofHeight;
            Globals.SlashBurnHeight = CustomTestNetSlashBurnHeight;
            Globals.ElectionSlashBurnHeight = CustomTestNetElectionSlashBurnHeight;
            Globals.SlashEjectionCapHeight = CustomTestNetSlashEjectionCapHeight;
            Globals.DrawnCommitteeHeight = CustomTestNetDrawnCommitteeHeight;
            Globals.FinalityVoteHeight = CustomTestNetFinalityVoteHeight;
            Globals.FinalityEnforceHeight = CustomTestNetFinalityEnforceHeight;
            Globals.FinalitySlashBurnHeight = CustomTestNetFinalitySlashBurnHeight;
            Globals.UnsweptResponseHeight = CustomTestNetUnsweptResponseHeight;
            Globals.StaggerMoveOnHeight = CustomTestNetStaggerMoveOnHeight;
            Globals.MigrateFirstHeight = CustomTestNetMigrateFirstHeight;
            Globals.KeyShareHoldHeight = CustomTestNetKeyShareHoldHeight;
            Globals.TrustModelRepairHeight = CustomTestNetTrustModelRepairHeight;
            Globals.SaleBuyerCapHeight = CustomTestNetReportV2RulesHeight;
            Globals.ContractReadLimitsHeight = CustomTestNetContractReadLimitsHeight;
            Globals.BridgeUnpayableBurnRefundHeight = CustomTestNetReportV2RulesHeight;
            Globals.VaultFiguresHeight = CustomTestNetReportV2RulesHeight;
            Globals.SharedCoinReplacementHeight = CustomTestNetReportV2RulesHeight;
            Globals.VaultBlockTotalExactHeight = CustomTestNetReportV2RulesHeight;
            Globals.TokenIconFormatHeight = CustomTestNetReportV2RulesHeight;
            Globals.VaultUidBoundHeight = CustomTestNetReportV2RulesHeight;
            Globals.TakeoverPayoutBoundHeight = CustomTestNetReportV2RulesHeight;
            Globals.CoinBacksHeight = CustomTestNetReportV2RulesHeight;
            Globals.DepthAtCreditHeight = CustomTestNetReportV2RulesHeight;
            Globals.ReplacedKeyCoinsHeight = CustomTestNetReportV2RulesHeight;
            Globals.VaultFeesBookedHeight = CustomTestNetReportV2RulesHeight;
            Globals.VaultChangingHandsHeight = CustomTestNetReportV2RulesHeight;
            Globals.SweepRateRingHeight = CustomTestNetReportV2RulesHeight;
            Globals.MembershipChainStartRequiredHeight = CustomTestNetReportV2RulesHeight;
            Globals.RekeyFloorStepHeight = CustomTestNetReportV2RulesHeight;
            Globals.CheckBlockHealthHeight = CustomTestNetReportV2RulesHeight;
            Globals.RekeyPackageHashRecordedHeight = CustomTestNetReportV2RulesHeight;
            Globals.StoredReadBudgetHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.NftSaleFieldBoundHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.MembershipUncarriedReplaceHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.AttestationOutageSuspendHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.CsReportV3RulesHeight = CustomTestNetReportV3RulesHeight;
            Globals.StalledReportEvidenceHeight = CustomTestNetReportV3RulesHeight;
            Globals.CommitmentFormatV3Height = CustomTestNetReportV3RulesHeight;
            Globals.ExitHolderControlHeight = CustomTestNetReportV3RulesHeight;
            Globals.ExpiredExitRefundHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.TokenEntryBoundHeight = CustomTestNetReportV3FollowUpRulesHeight; // a rule for writes Marigold already makes
            Globals.ExitCancelBeforePinHeight = CustomTestNetReportV3FollowUpRulesHeight; // a tightening of a rule Marigold already runs
            Globals.WithdrawalMinimumHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.MoveClosedOnChangeOfHandsHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.HeldRowsTurnHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.OwnerChangeTypesHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.StoredReadOncePerBlockHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.OutageRowsBoundHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.CommitmentAccumulatorHeight = CustomTestNetReportV3RulesHeight;
            Globals.BaseListReferenceRuleHeight = CustomTestNetReportV3RulesHeight;
            Globals.CeremonyLivenessHeight = CustomTestNetReportV3RulesHeight;
            Globals.ContractBlockReadBudgetHeight = CustomTestNetReportV3RulesHeight;
            Globals.BackingFourInputsHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.KeptSeatsHoldJoinsHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.CeremonyStopCountsLeavingHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.VaultPinBudgetHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.StoredBodyReadCountHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.ClockedReturnReferenceHeight = CustomTestNetReportV3FollowUpRulesHeight;
            Globals.VaultAccountingV3Height = CustomTestNetReportV3RulesHeight;
            Globals.BridgeBurnOutcomeHeight = CustomTestNetReportV3RulesHeight;
            Globals.BaseBurnFloorHeight = CustomTestNetReportV3RulesHeight;
            Globals.ExpectedGenesisHash = Globals.CustomTestNetGenesisHash;
            Globals.BaseBurnFloorBlock = 0;                                        // the rule live, no burn below it on the custom testnet
            Globals.ReportV3RemainderRulesHeight = CustomTestNetReportV3RulesHeight;
            Globals.BlockHashV2Height = CustomTestNetReportV3RulesHeight;
            Globals.S3CVaultMoveHeight = CustomTestNetReportV3RulesHeight;
            Globals.NoPlanRefundWaitBlocks = 600;                                // a shorter wait on the custom testnet
            Globals.BridgeGiveBackMinimumHeight = CustomTestNetReportV3RulesHeight;
            Globals.SweepAndStepAgreeHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.SaleEntriesPaymentsOnlyHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.RewriteRuleTypesHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.VaultMadeWithinInputsHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.UnplannableBurnRefundHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.PrivateTxContractsNamedHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.NftPurchaseKeyCapHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.WithdrawalGateBlockHeightHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.CommitmentDefaultFieldsHeight = CustomTestNetSecondCheckRulesHeight;
            Globals.BridgeLockIdClaimHeight = CustomTestNetReportV3RulesHeight;
            Globals.TransferInputsCapHeight = CustomTestNetReportV3RulesHeight;
            Globals.ShieldContractsNamedHeight = CustomTestNetReportV3RulesHeight;
            Globals.PrivateTxEntryLimitsHeight = CustomTestNetReportV3RulesHeight;
            Globals.TransparentContractsNamedHeight = CustomTestNetReportV3RulesHeight;
            Globals.TypeDefinedFieldsHeight = CustomTestNetReportV3RulesHeight;
            Globals.ContractTextBoundHeight = CustomTestNetReportV4RulesHeight;
            Globals.ContractTextReadCountHeight = CustomTestNetReportV4RulesHeight;
            Globals.CoinsInValueOrderHeight = CustomTestNetReportV4RulesHeight;
            Globals.MarkedReportCountsOnHeight = CustomTestNetReportV4RulesHeight;
            Globals.SeatReturnsUnpacedHeight = CustomTestNetReportV4RulesHeight;
            Globals.SeatRollCallHeight = CustomTestNetReportV4RulesHeight;
            Globals.EarlyTermEndHeight = CustomTestNetReportV4RulesHeight;
            Globals.FinalityLeastVotesHeight = CustomTestNetFinalityLeastVotesHeight;
            Globals.SignedPaymentSettlesHeight = CustomTestNetSignedPaymentSettlesHeight;
            Globals.FinalityVotersRenewedHeight = CustomTestNetFinalityVotersRenewedHeight;
            Globals.BlockWriteLimitHeight = CustomTestNetBlockWriteLimitHeight;
            Globals.MembershipRunFormHeight = CustomTestNetMembershipRunFormHeight;
            Globals.KeyClassRecordedHeight = CustomTestNetKeyClassRecordedHeight;
            Globals.SignedExitPaymentSettlesHeight = CustomTestNetSignedExitPaymentSettlesHeight;
            Globals.PaymentsOnOtherCoinsHeight = CustomTestNetPaymentsOnOtherCoinsHeight;
            Globals.PaymentNamedExactlyHeight = CustomTestNetPaymentNamedExactlyHeight;
            Globals.PaymentBookingsPerBlockHeight = CustomTestNetPaymentBookingsPerBlockHeight;
            Globals.ConsumedBurnExitRefundHeight = CustomTestNetConsumedBurnExitRefundHeight;
            Globals.RecoveryTokensNamedHeight = CustomTestNetReportV4RulesHeight;
            Globals.RecoveryOverflowStaysHeight = CustomTestNetReportV4RulesHeight;
            Globals.RecoverySameAccountHeight = CustomTestNetRecoverySameAccountHeight;
            Globals.CallBackCostHeight = CustomTestNetCallBackCostHeight;
            Globals.DrawByKeyHeight = CustomTestNetDrawByKeyHeight;
            Globals.SignedReserveWaitHeight = CustomTestNetSignedReserveWaitHeight;
            Globals.VoterBalanceAlwaysHeight = CustomTestNetVoterBalanceAlwaysHeight;
            Globals.VoteIsTopicVoteHeight = CustomTestNetVoteIsTopicVoteHeight;
            Globals.BtcEventProofHeight = CustomTestNetReportV4RulesHeight;
            Globals.CheckpointFoldHeight = CustomTestNetReportV4RulesHeight;
            Globals.WithdrawalMatchBudgetHeight = CustomTestNetWithdrawalMatchBudgetHeight;
            Globals.WithdrawalWorkInTurnsHeight = CustomTestNetWithdrawalWorkInTurnsHeight;
            Globals.CoinWaitsCountedHeight = CustomTestNetCoinWaitsCountedHeight;
            Globals.TransactionsAsWrittenHeight = CustomTestNetTransactionsAsWrittenHeight;
            Globals.SweepsInTurnHeight = CustomTestNetSweepsInTurnHeight;
            Globals.ExitFeeWorkHeight = CustomTestNetExitFeeWorkHeight;
            Globals.ReserveSettlementHeight = CustomTestNetReserveSettlementHeight;
            Globals.ContractSendsPerReadHeight = CustomTestNetReportV4RulesHeight;
            // END v2 marigold
            Globals.BaseBridgeV6Height = CustomTestNetBaseBridgeV6Height;
            Globals.SeatAgeBlocks = CustomTestNetSeatAgeBlocks;
            Globals.SeatChangePointBlocks = CustomTestNetSeatChangePointBlocks;
            Globals.SeatJoinWindowBlocks = CustomTestNetSeatJoinWindowBlocks;
            Globals.SeatSuspendBlocks = CustomTestNetSeatSuspendBlocks;
            Globals.SeatSuspendedExitBlocks = CustomTestNetSeatSuspendedExitBlocks;
            Globals.SeatWatchBlocks = CustomTestNetSeatWatchBlocks;
            Globals.RekeyBudgetBlocks = CustomTestNetRekeyBudgetBlocks;
            Globals.PairMoveLastBlocks = CustomTestNetPairMoveLastBlocks;
            Globals.SigningRecordBlocks = CustomTestNetSigningRecordBlocks;
            Globals.CommitteeSeedLagBitcoinBlocks = CustomTestNetCommitteeSeedLagBitcoinBlocks;
            Globals.CommitteeSeedDeadlineBlocks = CustomTestNetCommitteeSeedDeadlineBlocks;
            Globals.FinalityEpochBlocks = CustomTestNetFinalityEpochBlocks;
            Globals.PinnedCheckpoints = new List<Services.PinnedCheckpoint>(); // a custom testnet's own pins, if ever, come with its release
            Globals.CheckpointPins = new List<Services.CheckpointPin>();
            // A custom testnet's epochs come from its configuration: the farm raises the epoch when it rolls the chain back.
            Globals.ChainEpochList = Services.ChainEpochs.Parse(Globals.CustomTestNetChainEpochs);
            Globals.SlashCorrections = CustomTestNetSlashCorrections;
            Globals.SlashResumes = CustomTestNetSlashResumes;
        }
    }
}
