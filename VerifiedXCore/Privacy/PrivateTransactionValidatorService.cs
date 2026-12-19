using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Privacy
{
    public static class PrivateTransactionValidatorService
    {
        public static async Task<(bool ok, string message)> VerifyPrivateTX(
            Transaction txRequest,
            bool blockDownloads,
            bool blockVerify,
            bool twSkipVerify,
            Dictionary<string, long>? processedNonces,
            bool skipPlonkProofVerification = false,
            long? blockHeight = null,
            long? blockTimestamp = null)
        {
            _ = twSkipVerify;

            if (txRequest.Data != null && txRequest.Data.Length > Globals.MaxPrivateTxDataSize)
                return (false, $"Private transaction Data exceeds MaxPrivateTxDataSize ({Globals.MaxPrivateTxDataSize}).");

            var blockTime = LedgerIntegrityRules.BlockTime(blockHeight, blockTimestamp);
            if (blockTime != null)
            {
                if (LedgerIntegrityRules.TimestampOutsideItsBlock(txRequest, blockTime.Value))
                    return (false, LedgerIntegrityRules.TimestampOutsideItsBlockMessage);
            }
            else if (!blockDownloads)
            {
                var stale = await TransactionData.IsTxTimestampStale(txRequest, allowHistorical: false);
                if (stale)
                    return (false, "The timestamp of this transaction is too old or too far in the future.");
            }

            var admission = blockHeight == null && !blockVerify && !blockDownloads; // measured as a block will carry it
            if (!await TransactionValidatorService.VerifyTXSize(admission ? TransactionValidatorService.AsCarriedInABlock(txRequest) : txRequest))
                return (false, "This transactions is too large. Max size allowed is 30 kb.");

            var txExist = Globals.MemBlocks.ContainsKey(txRequest.Hash);
            if (txExist)
            {
                var mempool = TransactionData.GetPool();
                if (mempool.Count() > 0)
                {
                    mempool.DeleteManySafe(x => x.Hash == txRequest.Hash);
                    TransactionData.ReleasePrivateMempoolNullifiersForTx(txRequest.Hash);
                }
                return (false, TransactionValidatorService.TX_ALREADY_SENT_REASON);
            }

            if (txRequest.FromAddress.StartsWith("xRBX") || txRequest.ToAddress.StartsWith("xRBX"))
                return (false, "Privacy transactions cannot involve reserve (xRBX) addresses.");

            if (!PrivateTxPayloadCodec.TryDecode(txRequest.Data, out var payload, out var decErr))
                return (false, decErr ?? "Invalid private payload.");

            if (!payload!.TryValidateStructure(out var structErr))
                return (false, structErr ?? "Invalid private payload structure.");

            // Fund-loss audit item 1 (stage 2): the shape proofs require (nothing in the reset block; note hashes on every
            // output; two notes spent; the dummy note at most once). Block validation judges at the block's height.
            var proofRulesHeight = blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            // A downloaded block skips the root and proof checks only before the proof-rules epoch, as history the validators
            // of its time judged. In the epoch it is judged as a live block: a caster's catch-up block (tip + 1) and the
            // download loop both pass blockDownloads, and one caster could have a proof-less, made-up-root unshield committed.
            var skipHistoricalPrivacyChecks = blockDownloads && !PrivacyEpoch.ProofRulesActive(proofRulesHeight);
            var proofShapeError = PrivateTxProofRules.Check(txRequest, payload, proofRulesHeight);
            if (proofShapeError != null)
                return (false, proofShapeError);
            // From ShieldSpendsNothingHeight in a block, and at admission at every height.
            if ((proofRulesHeight >= Globals.ShieldSpendsNothingHeight || (blockHeight == null && !blockVerify && !blockDownloads))
                && PrivateTxProofRules.ShieldSpendsNothing(txRequest, payload) is { } shieldSpends)
                return (false, shieldSpends);
            if (proofRulesHeight >= Globals.PathAuditRulesHeight && EncodingRefusal(txRequest, payload) is { } encoding)
                return (false, encoding);
            // At most two notes spent and two made. Before the proof rules nothing bounded them but the Data cap: a
            // transfer from the pool (no proof, no sender, its fee paid by the pool) carried about 100 made-up outputs,
            // fifty a block put about 5,000 leaves a block into the pool at no cost, and every node's work per private
            // transaction grows with the pool (fifth review, round 33). Admission at every height (wallets make at most
            // two of each); blocks from the path-audit height.
            if ((blockHeight == null || proofRulesHeight >= Globals.PathAuditRulesHeight)
                && (payload.Outs.Count > MaxNotesPerSide || payload.NullsB64.Count > MaxNotesPerSide))
                return (false, TooManyNotesReason);

            if (payload.NullsB64.Count > 0)
            {
                foreach (var n in payload.NullsB64)
                {
                    if (string.IsNullOrWhiteSpace(n))
                        return (false, "Nullifier entry is empty.");
                    // In the epoch the public dummy's nullifier is spent by every single-note spend and never recorded; one
                    // recorded before the epoch (any pre-epoch transaction could carry it) refused every such spend from the
                    // epoch on (fifth review, round 32).
                    if (PrivacyEpoch.ProofRulesActive(proofRulesHeight) && PrivacyEpoch.IsDummyNullifier(n))
                        continue;
                    if (NullifierService.IsNullifierSpentInDb(n, payload.Asset, height: proofRulesHeight))
                        return (false, "Nullifier already spent on-chain.");
                }
            }

            if (!string.IsNullOrWhiteSpace(payload.FeeInputNullifierB64)
                && NullifierService.IsNullifierSpentInDb(payload.FeeInputNullifierB64, "VFX", height: proofRulesHeight))
                return (false, "VFX fee nullifier already spent on-chain.");

            if (!string.IsNullOrWhiteSpace(payload.Kind) && !ExpectedKindMatches(txRequest.TransactionType, payload.Kind))
                return (false, "PrivateTxPayload kind does not match transaction type.");

            if (PrivateTransactionTypes.IsTransparentShield(txRequest.TransactionType))
            {
                var shield = await ValidateTransparentShield(txRequest, payload!, processedNonces, blockHeight, blockDownloads || blockVerify);
                if (!shield.ok)
                    return shield;
            }
            else if (PrivateTransactionTypes.IsZkAuthorizedPrivate(txRequest.TransactionType))
            {
                var zk = ValidateZkPrivate(txRequest, payload!);
                if (!zk.ok)
                    return zk;
                // Fund-loss audit item 1 (stage 1): supply floor, required nullifier/root, outer fields bound to the
                // payload. Block validation judges at the block's own height; admission at the height it would mine into.
                var judgedAt = blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
                // Scanned history, on every path that judges it (download, height sync, peer catch-up): live blocks are
                // always above the scanned height, so 8.x producers' blocks are never judged by it (rounds 18-20).
                if (judgedAt <= PrivateTxSupplyRules.UnshieldBindingScannedThrough
                    && PrivateTxSupplyRules.OuterFieldsError(txRequest, payload!) is { } historicalOuter)
                    return (false, historicalOuter);
                var supplyRules = PrivateTxSupplyRules.Check(txRequest, payload!, judgedAt);
                if (!supplyRules.ok)
                    return supplyRules;
                var merkle = ValidatePayloadMerkleRootRecency(payload!, skipHistoricalPrivacyChecks);
                if (!merkle.ok)
                    return merkle;
                var feeMerkle = ValidateVfxFeeTreeMerkleRootRecency(payload!, skipHistoricalPrivacyChecks);
                if (!feeMerkle.ok)
                    return feeMerkle;
            }
            else
            {
                return (false, "Unknown private transaction type.");
            }

            if (!ValidateVbtcPayloadFields(txRequest.TransactionType, payload, out var vbtcErr))
                return (false, vbtcErr ?? "Invalid vBTC private payload.");

            // Before the proof-rules height blocks do not judge proofs (round 32), but an 8.x node with its parameters loaded
            // still does and refuses a bad one: this node does not admit a proof it would not judge, so it never proposes a
            // block those nodes refuse. Wallets attach none before the height.
            if (blockHeight == null && !PrivacyEpoch.ProofRulesActive(proofRulesHeight)
                && (!string.IsNullOrWhiteSpace(payload.ProofB64) || !string.IsNullOrWhiteSpace(payload.FeeProofB64)))
                return (false, PreEpochProofAdmissionReason);

            // This node's wallet makes proofs only under the library's current rules, which blocks apply from
            // Globals.PlonkCurrentRulesHeight; until then it admits no proof, so it never proposes one a block refuses.
            if (blockHeight == null && PrivacyEpoch.ProofRulesActive(proofRulesHeight) && !PlonkProofVerifier.UsesCurrentRules(proofRulesHeight)
                && (!string.IsNullOrWhiteSpace(payload.ProofB64) || !string.IsNullOrWhiteSpace(payload.FeeProofB64)))
                return (false, CurrentRulesPendingReason);

            if (!skipPlonkProofVerification)
            {
                var plonk = PlonkProofVerifier.TryValidatePrivateProofs(txRequest, payload!, skipHistoricalPrivacyChecks, proofRulesHeight);
                if (!plonk.ok)
                    return (false, plonk.message);
            }

            if (!VerifyPrivateHash(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)))
                return (false, "This transactions hash is not equal to the private hash.");

            if (PrivateTransactionTypes.IsTransparentShield(txRequest.TransactionType))
            {
                // The transparent transaction's check, low s included (TransactionValidatorService.SignatureError).
                if (TransactionValidatorService.SignatureError(txRequest) is { } shieldSignatureError)
                    return (false, shieldSignatureError);
            }
            else
            {
                if (txRequest.Signature != PrivacyConstants.PlonkSignatureSentinel)
                    return (false, "Private ZK transaction must use PLONK signature sentinel until proof verification is wired.");
            }

            if (!blockDownloads && !blockVerify && payload.NullsB64.Count > 0)
            {
                if (!MempoolNullifierTracker.TryRegisterForMempool(txRequest.Hash, payload.Asset, payload.NullsB64, out var mErr, proofRulesHeight))
                    return (false, mErr ?? "Mempool nullifier conflict.");
            }

            if (!blockDownloads && !blockVerify
                && (txRequest.TransactionType == TransactionType.VBTC_V2_UNSHIELD || txRequest.TransactionType == TransactionType.VBTC_V2_PRIVATE_TRANSFER)
                && !string.IsNullOrWhiteSpace(payload.FeeInputNullifierB64))
            {
                if (!MempoolNullifierTracker.TryRegisterForMempool(txRequest.Hash, "VFX", new[] { payload.FeeInputNullifierB64 }, out var feeMempoolErr, proofRulesHeight))
                    return (false, feeMempoolErr ?? "Mempool VFX fee nullifier conflict.");
            }

            return (true, "Transaction has been verified.");
        }

        /// <summary>Notes a private transaction may spend, and make (consensus: not the wallets' configurable limits).</summary>
        internal const int MaxNotesPerSide = 2;

        internal const string TooManyNotesReason = "A private transaction spends at most two notes and makes at most two.";

        /// <summary>Contracts an unshield or private transfer may name in its Data (from Globals.PrivateTxContractsNamedHeight):
        /// an honest one names one at most, the pool it spends from.</summary>
        internal const int MaxContractsNamed = 4;

        internal static string TooManyContractsNamedReason =>
            $"A private transaction authorized by its proof names at most {MaxContractsNamed} contracts.";

        /// <summary>Why a shield naming more contracts than <see cref="MaxContractsNamed"/> is refused (from
        /// Globals.ShieldContractsNamedHeight): an honest one names one at most, the vault it shields from.</summary>
        internal static string TooManyShieldContractsNamedReason =>
            $"A shield names at most {MaxContractsNamed} contracts.";

        internal const string PreEpochProofAdmissionReason = "Before the proof-rules height a private transaction carries no proof.";

        internal static string CurrentRulesPendingReason =>
            $"Private transactions are paused for a network upgrade and resume at block {Globals.PlonkCurrentRulesHeight}.";

        private static bool ValidateVbtcPayloadFields(TransactionType t, PrivateTxPayload payload, out string? err)
        {
            err = null;
            if (t == TransactionType.VBTC_V2_SHIELD)
            {
                if (string.IsNullOrWhiteSpace(payload.VbtcContractUid))
                {
                    err = "VBTC_V2_SHIELD requires vbtc_uid in payload.";
                    return false;
                }
                if (payload.VbtcTransparentAmount is not > 0)
                {
                    err = "VBTC_V2_SHIELD requires positive vbtc_amt in payload.";
                    return false;
                }
            }
            if (t == TransactionType.VBTC_V2_UNSHIELD)
            {
                if (string.IsNullOrWhiteSpace(payload.VbtcContractUid))
                {
                    err = "VBTC_V2_UNSHIELD requires vbtc_uid in payload.";
                    return false;
                }
                if (payload.VbtcTransparentAmount is not > 0)
                {
                    err = "VBTC_V2_UNSHIELD requires positive vbtc_amt in payload.";
                    return false;
                }
            }
            if (t == TransactionType.VBTC_V2_PRIVATE_TRANSFER)
            {
                if (string.IsNullOrWhiteSpace(payload.VbtcContractUid))
                {
                    err = "VBTC_V2_PRIVATE_TRANSFER requires vbtc_uid in payload.";
                    return false;
                }
            }
            if (t is TransactionType.VBTC_V2_UNSHIELD or TransactionType.VBTC_V2_PRIVATE_TRANSFER)
            {
                if (string.IsNullOrWhiteSpace(payload.FeeInputNullifierB64))
                {
                    err = "vBTC private transactions require a VFX fee input nullifier (fee must be paid in VFX).";
                    return false;
                }
            }
            if (t is TransactionType.VBTC_V2_SHIELD or TransactionType.VBTC_V2_UNSHIELD or TransactionType.VBTC_V2_PRIVATE_TRANSFER)
            {
                if (!VbtcPrivacyAsset.MatchesContract(payload.Asset, payload.VbtcContractUid))
                {
                    err = "PrivateTxPayload asset must equal VBTC:{vbtc_uid} for vBTC privacy transactions.";
                    return false;
                }
            }
            return true;
        }

        private static bool ExpectedKindMatches(TransactionType t, string kind)
        {
            var k = kind.Trim().ToLowerInvariant();
            return t switch
            {
                TransactionType.VFX_SHIELD or TransactionType.VBTC_V2_SHIELD => k is "shield" or "t2z",
                TransactionType.VFX_UNSHIELD or TransactionType.VBTC_V2_UNSHIELD => k is "unshield" or "z2t",
                TransactionType.VFX_PRIVATE_TRANSFER or TransactionType.VBTC_V2_PRIVATE_TRANSFER => k is "private_transfer" or "z2z",
                _ => true
            };
        }

        private static (bool ok, string message) ValidatePayloadMerkleRootRecency(PrivateTxPayload payload, bool blockDownloads)
        {
            if (blockDownloads)
                return (true, "");

            if (string.IsNullOrWhiteSpace(payload.MerkleRootB64))
                return (true, "");

            try
            {
                var st = ShieldedPoolService.GetState(payload.Asset);
                if (st == null || string.IsNullOrEmpty(st.CurrentMerkleRoot))
                    return (false, "Private payload merkle_root is set but shielded pool has no Merkle state for this asset.");

                if (!string.Equals(st.CurrentMerkleRoot.Trim(), payload.MerkleRootB64.Trim(), StringComparison.Ordinal))
                    return (false, "Private payload merkle_root does not match the current shielded pool Merkle root.");

                // Recency vs chain tip requires anchoring roots per block height (Phase 3). Globals.MaxMerkleRootAge reserved for that.
                return (true, "");
            }
            catch
            {
                return (false, "Could not verify Merkle root recency against DB_Privacy.");
            }
        }

        private static (bool ok, string message) ValidateVfxFeeTreeMerkleRootRecency(PrivateTxPayload payload, bool blockDownloads)
        {
            if (blockDownloads)
                return (true, "");
            if (string.IsNullOrWhiteSpace(payload.FeeInputNullifierB64))
                return (true, "");

            try
            {
                var st = ShieldedPoolService.GetState("VFX");
                if (st == null || string.IsNullOrEmpty(st.CurrentMerkleRoot))
                    return (false, "VFX fee leg is present but shielded pool has no Merkle state for VFX.");

                if (string.IsNullOrWhiteSpace(payload.FeeTreeMerkleRoot))
                    return (false, "VFX fee leg requires fee_tree_merkle_root.");

                if (!string.Equals(st.CurrentMerkleRoot.Trim(), payload.FeeTreeMerkleRoot.Trim(), StringComparison.Ordinal))
                    return (false, "fee_tree_merkle_root does not match the current VFX shielded pool Merkle root.");

                return (true, "");
            }
            catch
            {
                return (false, "Could not verify fee_tree_merkle_root against DB_Privacy.");
            }
        }

        private static async Task<(bool ok, string message)> ValidateTransparentShield(
            Transaction txRequest,
            PrivateTxPayload payload,
            Dictionary<string, long>? processedNonces,
            long? blockHeight,
            bool blockContext)
        {
            if (txRequest.FromAddress == "Coinbase_BlkRwd" || txRequest.FromAddress == "Coinbase_TrxFees")
                return (false, "Invalid private shield from address.");

            if (!AddressValidateUtility.ValidateAddress(txRequest.FromAddress))
                return (false, "From Address failed to validate");

            if (txRequest.ToAddress != PrivacyConstants.ShieldedPoolAddress)
                return (false, "Shield transaction ToAddress must be Shielded_Pool.");

            if (Globals.LastBlock.Height > Globals.TXHeightRule1
                && txRequest.TransactionType != TransactionType.VBTC_V2_SHIELD
                && txRequest.Amount <= 0.0M)
                return (false, "Amount cannot be less than or equal to zero.");

            if (txRequest.TransactionType == TransactionType.VFX_SHIELD
                && Globals.LastBlock.Height > Globals.TXHeightRule1
                && txRequest.Amount < Globals.MinShieldAmountVFX)
                return (false, $"VFX shield amount must be at least {Globals.MinShieldAmountVFX}.");

            if (txRequest.TransactionType == TransactionType.VBTC_V2_SHIELD)
            {
                var frozenVault = VerifiedXCore.Bitcoin.Attestation.BtcLegacyFreeze.Refusal(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
                if (frozenVault != null)
                    return (false, frozenVault);
                if (txRequest.Amount != 0.0M)
                    return (false, "VBTC shield must carry token amount in Data payload; transparent Amount must be 0.");
                if (Globals.LastBlock.Height > Globals.TXHeightRule1
                    && payload.VbtcTransparentAmount is not > 0)
                    return (false, "VBTC shield requires positive vbtc_amt in payload.");
                if (Globals.LastBlock.Height > Globals.TXHeightRule1
                    && payload.VbtcTransparentAmount < Globals.MinShieldAmountVBTC)
                    return (false, $"VBTC shield vbtc_amt must be at least {Globals.MinShieldAmountVBTC}.");

                // Mined shields from a vault owner are not re-checked: the owner's balance includes the Bitcoin
                // deposit, and Electrum is never asked during block validation (the producer checked it). Non-owner
                // balances are ledger-only and are still checked.
                // A vault whose Bitcoin is attested is the exception to that: its owner's balance is in state.
                var shieldVault = SmartContractStateTrei.GetSmartContractState(payload.VbtcContractUid ?? "");
                var ownerInBlock = blockContext
                    && shieldVault?.OwnerAddress == txRequest.FromAddress
                    && !VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(shieldVault?.SmartContractUID);

                if (!ownerInBlock
                    && !string.IsNullOrWhiteSpace(payload.VbtcContractUid)
                    && payload.VbtcTransparentAmount is > 0)
                {
                    var vbtcBalResult = await VerifiedXCore.Bitcoin.Services.VBTCService.TryGetAvailableTransparentVbtcBalance(
                            payload.VbtcContractUid,
                            txRequest.FromAddress,
                            blockHeight);
                    if (!vbtcBalResult.success)
                        return (false, vbtcBalResult.error ?? "Could not resolve vBTC transparent balance for shield.");

                    if (payload.VbtcTransparentAmount.Value > vbtcBalResult.availableBalance)
                        return (false, $"Insufficient transparent vBTC for shield. Available: {vbtcBalResult.availableBalance}, requested: {payload.VbtcTransparentAmount.Value}.");
                }
            }

            if (txRequest.Fee <= 0)
                return (false, "Fee cannot be less than or equal to zero.");

            if (Globals.LastBlock.Height > Globals.TXHeightRule2 && txRequest.Fee < Globals.MinFeePerKB)
                return (false, "Fee cannot be less than 0.000003 VFX");

            var from = StateData.GetSpecificAccountStateTrei(txRequest.FromAddress);
            if (from == null)
                return (false, "This is a new account with no balance, or your wallet does not have all the blocks in the chain.");

            if (from.Balance < txRequest.Amount + txRequest.Fee)
                return (false, "The balance of this account is less than the amount being sent.");

            if (Globals.LastBlock.Height > Globals.TXHeightRule4
                && txRequest.FromAddress != "Coinbase_BlkRwd"
                && txRequest.FromAddress != "Coinbase_TrxFees")
            {
                long expectedNonce;
                if (processedNonces != null && processedNonces.ContainsKey(txRequest.FromAddress))
                    expectedNonce = processedNonces[txRequest.FromAddress];
                else
                    expectedNonce = from.Nonce;

                if (txRequest.Nonce != expectedNonce)
                    return (false, $"Invalid transaction nonce. Expected: {expectedNonce}, Received: {txRequest.Nonce}");

                if (processedNonces != null)
                    processedNonces[txRequest.FromAddress] = expectedNonce + 1;
            }

            return (true, "");
        }

        internal static (bool ok, string message) ValidateZkPrivate(Transaction txRequest, PrivateTxPayload payload)
        {
            if (txRequest.Fee != 0)
                return (false, "Private ZK transactions must have Fee 0 (fee is burned inside the proof in later phases).");

            if (txRequest.Nonce != 0)
                return (false, "Private ZK transactions must have Nonce 0.");

            if (txRequest.FromAddress != PrivacyConstants.ShieldedPoolAddress)
                return (false, "Private ZK transactions must use FromAddress Shielded_Pool.");

            if (txRequest.TransactionType == TransactionType.VFX_UNSHIELD
                || txRequest.TransactionType == TransactionType.VFX_PRIVATE_TRANSFER
                || txRequest.TransactionType == TransactionType.VBTC_V2_UNSHIELD
                || txRequest.TransactionType == TransactionType.VBTC_V2_PRIVATE_TRANSFER)
            {
                if (payload.Fee != Globals.PrivateTxFixedFee)
                    return (false, $"Private ZK payload fee must equal fixed fee {Globals.PrivateTxFixedFee}.");
            }

            switch (txRequest.TransactionType)
            {
                case TransactionType.VFX_UNSHIELD:
                    if (txRequest.ToAddress == PrivacyConstants.ShieldedPoolAddress)
                        return (false, "Unshield recipient must be a transparent address.");
                    if (!AddressValidateUtility.ValidateAddress(txRequest.ToAddress))
                        return (false, "To Address failed to validate");
                    if (Globals.LastBlock.Height > Globals.TXHeightRule1 && txRequest.Amount <= 0.0M)
                        return (false, "Unshield amount must be positive.");
                    break;

                case TransactionType.VFX_PRIVATE_TRANSFER:
                    if (txRequest.ToAddress != PrivacyConstants.ShieldedPoolAddress)
                        return (false, "Private transfer must send to Shielded_Pool.");
                    if (txRequest.Amount != 0.0M)
                        return (false, "Private transfer transparent Amount must be 0.");
                    break;

                case TransactionType.VBTC_V2_UNSHIELD:
                    if (txRequest.ToAddress == PrivacyConstants.ShieldedPoolAddress)
                        return (false, "vBTC unshield recipient must be a transparent address.");
                    if (!AddressValidateUtility.ValidateAddress(txRequest.ToAddress))
                        return (false, "To Address failed to validate");
                    if (txRequest.Amount != 0.0M)
                        return (false, "vBTC unshield transparent Amount must be 0.");
                    break;

                case TransactionType.VBTC_V2_PRIVATE_TRANSFER:
                    if (txRequest.ToAddress != PrivacyConstants.ShieldedPoolAddress)
                        return (false, "vBTC private transfer must send to Shielded_Pool.");
                    if (txRequest.Amount != 0.0M)
                        return (false, "vBTC private transfer transparent Amount must be 0.");
                    break;
            }

            return (true, "");
        }

        /// <summary>
        /// From the path-audit rules: every nullifier, root, commitment and note hash in its one Base64 spelling, a
        /// transaction's nullifiers distinct (the public dummy apart), and amounts in whole satoshis. Spent nullifiers are
        /// compared as text while proofs read their bytes: a nullifier spelled again (a space inside, the last character's
        /// unused bits) spent one note twice, in one transaction or in later ones; a fraction of a satoshi was credited but
        /// not proven (fifth review, round 19).
        /// </summary>
        internal static string? EncodingRefusal(Transaction tx, PrivateTxPayload payload)
        {
            // A VFX private transaction names the VFX pool exactly. The proof does not cover the asset and the privacy
            // store ignores case, while every duplicate guard compares the text: "vfx", "Vfx"... spent one note once per
            // spelling in a block; and one naming a vBTC pool was judged against that pool's supply and paid in VFX
            // (fifth review, round 20).
            if ((tx.TransactionType == TransactionType.VFX_SHIELD || tx.TransactionType == TransactionType.VFX_UNSHIELD
                    || tx.TransactionType == TransactionType.VFX_PRIVATE_TRANSFER)
                && !string.Equals(payload.Asset, "VFX", StringComparison.Ordinal))
                return "A VFX private transaction's asset is \"VFX\".";
            static bool Canonical(string? s)
            {
                if (string.IsNullOrEmpty(s)) return true;
                try { return Convert.ToBase64String(Convert.FromBase64String(s)) == s; } catch { return false; }
            }
            var fields = new List<string?>(payload.NullsB64 ?? new List<string>())
            {
                payload.FeeInputNullifierB64, payload.MerkleRootB64, payload.FeeTreeMerkleRoot, payload.FeeOutputNoteHashB64,
            };
            foreach (var o in payload.Outs ?? new List<PrivateShieldedOutput>()) { fields.Add(o.CommitmentB64); fields.Add(o.NoteHashB64); }
            if (fields.Any(f => !Canonical(f)))
                return "A private transaction's nullifiers, roots, commitments and note hashes are each in their one Base64 spelling.";
            var spent = (payload.NullsB64 ?? new List<string>()).Where(n => !PrivacyEpoch.IsDummyNullifier(n)).ToList();
            if (spent.Count != spent.Distinct(StringComparer.Ordinal).Count())
                return "A private transaction spends each note once.";
            foreach (var amount in new decimal?[] { tx.Amount, payload.TransparentAmount, payload.VbtcTransparentAmount, payload.Fee })
                if (amount is { } a && a != Math.Round(a, 8))
                    return "A private transaction's amounts are whole satoshis (8 decimal places).";
            return null;
        }

        internal static bool VerifyPrivateHash(Transaction txRequest, long height)
        {
            var probe = new Transaction
            {
                Timestamp = txRequest.Timestamp,
                FromAddress = txRequest.FromAddress,
                ToAddress = txRequest.ToAddress,
                Amount = txRequest.Amount,
                Fee = txRequest.Fee,
                Nonce = txRequest.Nonce,
                TransactionType = txRequest.TransactionType,
                Data = txRequest.Data,
                UnlockTime = txRequest.UnlockTime
            };
            probe.BuildPrivate(height); // a shield's fee is in its hash from ShieldFeeSignedHeight (round 18)
            return probe.Hash == txRequest.Hash;
        }
    }
}
