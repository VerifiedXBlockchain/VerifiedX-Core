using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.BrowserWalletServices
{
    public static class WalletVbtcService
    {
        public static object GetBitcoinAccounts()
        {
            var accounts = BitcoinAccount.GetBitcoinAccounts();
            if (accounts == null || !accounts.Any())
                return Array.Empty<object>();

            return accounts.Select(a => new
            {
                address = a.Address,
                adnr = a.ADNR,
                balance = a.Balance,
                isValidating = a.IsValidating,
                linkedEvmAddress = a.LinkedEvmAddress
            }).ToList();
        }

        /// <summary>
        /// The address's vBTC contracts, its own first, as many as can be gone over in a set time: <paramref name="next"/> is null, or what to give as
        /// <paramref name="after"/> for those that are left.
        /// </summary>
        public static List<object> GetVBTCContracts(string address, out long? next, long after = 0)
        {
            var share = Bitcoin.Services.VBTCChainView.PassShare.OfItsVaults(inParts: true);
            var (resultList, held) = (new List<object>(), new List<object>());
            var seen = new HashSet<string>();
            var reporting = Bitcoin.Attestation.BtcReportDelay.VaultsByOneLook();
            next = null;

            foreach (var (id, scState) in SmartContractStateTrei.GetvBTCSmartContracts(address, after))
            {
                if (!share.Another()) { next = after; break; }
                after = id;
                if (scState == null) continue;
                bool isOwner = scState.OwnerAddress == address;

                decimal ledgerBalance = 0M;
                if (isOwner)
                {
                    // Owner ledger: full sum + completed-withdrawal add-back. Transfer debits and
                    // bridge locks stay debited; only withdrawal burns (already reflected in the
                    // deposit address balance) are cancelled out.
                    ledgerBalance = Bitcoin.Services.VBTCService.GetOwnerLedgerBalance(scState, address, Globals.LastBlock?.Height ?? 0);
                }
                else ledgerBalance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scState, address);

                decimal totalBalance = ledgerBalance;
                string depositAddress = "";

                // A vault the chain watches: the owner's deposit is the vault's Bitcoin as the chain records it, on
                // any node, with or without a local record. Other vaults: the balance this wallet last saw.
                var kind = Bitcoin.Attestation.BtcVaultView.KindOf(scState.SmartContractUID);
                if (isOwner)
                {
                    var contract = VBTCContractV2.GetContract(scState.SmartContractUID);
                    if (contract != null)
                    {
                        depositAddress = VBTCContractV2.RecordedText(contract.DepositAddress) ?? "";
                        totalBalance = contract.Balance + ledgerBalance;
                    }
                    if (kind.Attested)
                    {
                        totalBalance = Bitcoin.Attestation.BtcAttestBalance.DepositBtc(scState.SmartContractUID) + ledgerBalance;
                        // The newest key's address, ahead of the local record's (written at creation; round 16).
                        depositAddress = Bitcoin.Attestation.BtcAttestStore.ScriptRowForVault(scState.SmartContractUID)?.DepositAddress ?? depositAddress;
                    }
                }

                // Reserve sends defer the ledger debit until unlock. Keep `balance` GROSS
                // (matching VBTCController's Balance/AvailableBalance convention) and expose
                // the in-flight amount + net spendable separately.
                decimal pendingReserveSends = address.StartsWith("xRBX")
                    ? ReserveTransactions.GetPendingVBTCTransferTotal(address, scState.SmartContractUID)
                    : 0M;

                if (!seen.Add(scState.SmartContractUID))
                    continue;

                // Escrow in open withdrawal requests is already out of the balance; an expired unpaid one
                // comes back only by cancelling it.
                var (escrowedAmount, expiredEscrowAmount, _) = Bitcoin.Services.VBTCService.DescribeEscrowedWithdrawals(address, scState.SmartContractUID);

                // Keep the row visible while an exit is in flight — a non-owner sending its
                // whole balance would otherwise vanish for the 24h window. Same for escrow.
                if (totalBalance > 0M || isOwner || pendingReserveSends > 0M || escrowedAmount > 0M)
                {
                    var contract = VBTCContractV2.GetContract(scState.SmartContractUID);
                    // Withdrawal state from the withdrawal table with the 360-block expiry applied: the local
                    // record's fields are never cleared when a request expires.
                    var withdrawals = Bitcoin.Services.VBTCChainView.MinedWithdrawals(scState.SmartContractUID);
                    var active = Bitcoin.Services.VBTCChainView.ActiveWithdrawal(scState.SmartContractUID, withdrawals);
                    (isOwner ? resultList : held).Add(new
                    {
                        scUID = scState.SmartContractUID,
                        ownerAddress = scState.OwnerAddress,
                        depositAddress = depositAddress,
                        balance = totalBalance,
                        availableBalance = totalBalance - pendingReserveSends,
                        pendingReserveSends = pendingReserveSends,
                        ledgerBalance = ledgerBalance,
                        isOwner = isOwner,
                        withdrawalStatus = Bitcoin.Services.VBTCChainView.WithdrawalStatus(scState.SmartContractUID, withdrawals).ToString(),
                        activeWithdrawalAmount = active?.Amount ?? 0M,
                        activeWithdrawalDest = active?.BTCDestination ?? "",
                        escrowedWithdrawalAmount = escrowedAmount,
                        expiredEscrowAmount = expiredEscrowAmount,
                        // Bitcoin attestation: a watched vault needs no "Complete" (its signers pay withdrawals), can
                        // have several withdrawals open, and lists this address's open ones; a legacy vault carries
                        // the freeze notice.
                        attested = kind.Attested,
                        legacy = kind.Legacy,
                        freezeHeight = kind.FreezeHeight,
                        frozen = kind.Frozen,
                        vaultNote = kind.Note,
                        // Whether Bitcoin's reports are late, by what this node last heard of Bitcoin (null for a legacy vault).
                        bitcoinReporting = reporting(scState.SmartContractUID),
                        openWithdrawals = OpenWithdrawalsOf(scState.SmartContractUID, address),
                        proofBlockHeight = contract?.ProofBlockHeight ?? 0,
                        totalValidators = contract?.TotalRegisteredValidators ?? 0,
                        requiredThreshold = contract?.RequiredThreshold ?? 0,
                        // S3C §1/§5.4 disclosure: surface IsS3C (resolved via state trei so transferees
                        // holding no local record still see it) + the companion back-pointer for grouping.
                        isS3C = Bitcoin.Services.VBTCService.ResolveContractIsS3C(scState.SmartContractUID),
                        linkedContractUID = VBTCContractV2.RecordedLinkedId(contract?.LinkedContractUID)
                    });
                }
            }

            return resultList.Concat(held).ToList();
        }

        public static async Task<(bool success, string message)> RequestWithdrawal(
            string scUID, string ownerAddress, string btcAddress, decimal amount, int feeRate)
        {
            var result = await Bitcoin.Services.VBTCService.RequestWithdrawal(scUID, ownerAddress, btcAddress, amount, feeRate);
            return (result.Item1, result.Item2);
        }

        /// <summary>This address's open withdrawals on a watched vault, as the wallet page lists them (empty for any other vault).</summary>
        private static List<object> OpenWithdrawalsOf(string scUID, string address)
        {
            if (!Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(scUID)) return new List<object>();
            return Bitcoin.Attestation.WithdrawalsInShort.ForAList(scUID, w => !w.IsBridgeExit && w.Requester == address)
                .Select(found =>
                {
                    var (w, says) = found;
                    var pinned = w.State == Bitcoin.Attestation.VaultWithdrawalState.Pinned;
                    var held = w.State == Bitcoin.Attestation.VaultWithdrawalState.Held;
                    return (object)new
                    {
                        requestHash = w.RequestHash,
                        requester = w.Requester,
                        state = held ? "waiting for its payment to be confirmed" : !pinned ? "waiting for coins" : says.NewestIsRelease ? "being given up, awaiting Bitcoin" : "awaiting Bitcoin",
                        amount = w.AmountSats / Bitcoin.Attestation.BtcAttestBalance.SatsPerBtc,
                        feeRate = says.Pays ?? w.FeeRate,
                        bitcoinTxid = held ? null : says.NewestTxid,
                        waitingFor = pinned ? null : w.WaitingReason,
                        canCancel = !pinned && !held,
                        canRaiseFee = pinned && Bitcoin.Attestation.BtcWithdrawals.HasRoomForPayment(says) && !says.LiveRelease,
                        canRelease = pinned && Bitcoin.Attestation.BtcWithdrawals.HasRoomForRelease(says),
                        releasing = pinned && says.LiveRelease,
                    };
                }).ToList();
        }

        /// <summary>Raise the Bitcoin fee of a pinned withdrawal (watched vaults), signed by the requester's account on this node.</summary>
        public static async Task<(bool success, string message)> BumpWithdrawalFee(string scUID, string requestorAddress, string requestHash, long feeRate)
        {
            var (ok, result) = await Bitcoin.Services.VBTCService.BumpWithdrawalFee(scUID, requestorAddress, requestHash, feeRate);
            return ok
                ? (true, $"Fee raised to {feeRate} sat/vB. The replacement Bitcoin transaction is fixed when this is mined ({result}); the extra fee comes out of the amount paid.")
                : (false, result);
        }

        /// <summary>Give up a pinned withdrawal (watched vaults), signed by the requester's account on this node.</summary>
        public static async Task<(bool success, string message)> ReleaseWithdrawal(string scUID, string requestorAddress, string requestHash, long feeRate)
        {
            var (ok, result) = await Bitcoin.Services.VBTCService.ReleaseWithdrawal(scUID, requestorAddress, requestHash, feeRate);
            return ok
                ? (true, $"Release sent ({result}). When it is mined a Bitcoin transaction returning the withdrawal's coins to the vault is fixed at {feeRate} sat/vB; the vBTC comes back, less that transaction's fee, once Bitcoin has confirmed it.")
                : (false, result);
        }

        /// <summary>Where a withdrawal from a watched vault stands (null for any other vault or an unknown request).</summary>
        public static object? GetWithdrawalPin(string scUID, string requestHash) =>
            Bitcoin.Attestation.BtcVaultView.Withdrawal(scUID, requestHash);

        public static async Task<(bool success, string message, string? vfxTxHash, string? btcTxHash)> CompleteWithdrawal(
            string scUID, string requestHash)
        {
            // A vault the chain watches: nothing is completed by hand. The wallet is told where the withdrawal
            // stands; "being paid" is not an error.
            if (Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(scUID))
            {
                var stands = Bitcoin.Attestation.BtcVaultView.Completion(scUID, requestHash);
                var beingPaid = Bitcoin.Attestation.BtcVaultView.IsInTheChainsHands(stands.Message);
                var text = stands.Message
                    .Replace(Bitcoin.Services.VBTCService.AwaitingConfirmationMarker, "")
                    .Replace(Bitcoin.Attestation.BtcVaultView.WaitingForPinMarker, "").Trim();
                return (stands.Success || beingPaid, text,
                    string.IsNullOrEmpty(stands.VfxTxHash) ? null : stands.VfxTxHash, string.IsNullOrEmpty(stands.BtcTxHash) ? null : stands.BtcTxHash);
            }

            var result = await Bitcoin.Services.VBTCService.CompleteWithdrawal(scUID, requestHash);
            if (result.Success)
                return (true, "Withdrawal completed!", result.VFXTxHash, result.BTCTxHash);
            else
                return (false, result.ErrorMessage, null, null);
        }

        public static async Task<(bool success, string message)> CancelWithdrawal(
            string scUID, string ownerAddress, string requestHash)
        {
            var result = await Bitcoin.Services.VBTCService.CancelWithdrawal(scUID, ownerAddress, requestHash);
            return (result.Item1, result.Item2);
        }

        public static object GetWithdrawStatus(string scUID)
        {
            if (VBTCContractV2.GetContract(scUID) == null && Bitcoin.Services.VBTCChainView.GetVault(scUID) == null)
                return new { success = false, message = "Contract not found" };

            // From the withdrawal table with the 360-block expiry applied (the local record never clears).
            var active = Bitcoin.Services.VBTCChainView.ActiveWithdrawal(scUID);
            return new
            {
                success = true,
                status = Bitcoin.Services.VBTCChainView.WithdrawalStatus(scUID).ToString(),
                amount = active?.Amount ?? 0M,
                destination = active?.BTCDestination ?? "",
                requestHash = active?.TransactionHash ?? "",
                attested = Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(scUID),
                withdrawal = active == null ? null : Bitcoin.Attestation.BtcVaultView.Withdrawal(scUID, active.TransactionHash),
                bitcoinReporting = Bitcoin.Attestation.BtcReportDelay.Vault(scUID)
            };
        }

        public static async Task<(bool success, string message)> TransferVBTC(
            string scUID, string fromAddress, string toAddress, decimal amount)
        {
            var addrValid = AddressValidateUtility.ValidateAddress(toAddress);
            if (!addrValid)
                return (false, "Invalid destination VFX address.");

            var result = await Bitcoin.Services.VBTCService.TransferVBTC(scUID, fromAddress, toAddress, amount);
            return (result.Item1, result.Item2);
        }

        /// <summary>
        /// Bridge vBTC to Base as vBTC.b (ERC-20). 
        /// User-driven: creates lock TX on VFX, collects validator attestations, 
        /// and submits mintWithProof on Base using the user's own ETH key (user pays gas).
        /// </summary>
        public static async Task<object> BridgeToBase(string scUID, string ownerAddress, decimal amount, string evmDestination)
        {
            try
            {
                var result = await Bitcoin.Services.UserBridgeMintService.ExecuteBridgeToBase(scUID, ownerAddress, amount, evmDestination);

                if (result.Success)
                {
                    return new
                    {
                        success = true,
                        message = result.Message,
                        lockId = result.LockId,
                        amount = amount,
                        evmDestination = evmDestination,
                        contractAddress = Bitcoin.Services.BaseBridgeService.ContractAddress,
                        chainId = Bitcoin.Services.BaseBridgeService.BaseChainId
                    };
                }
                else
                {
                    return new { success = false, message = result.Message };
                }
            }
            catch (Exception ex)
            {
                return new { success = false, message = $"Error bridging to Base: {ApiErrorText.For(ex)}" };
            }
        }

        /// <summary>
        /// Retry a failed or timed-out bridge mint for a specific lock ID.
        /// </summary>
        public static async Task<object> RetryBridgeMint(string lockId, string ownerAddress)
        {
            try
            {
                var result = await Bitcoin.Services.UserBridgeMintService.RetryMintForLock(lockId, ownerAddress);
                return new { success = result.Success, message = result.Message };
            }
            catch (Exception ex)
            {
                return new { success = false, message = $"Error retrying mint: {ApiErrorText.For(ex)}" };
            }
        }

        /// <summary>
        /// Force retry a stuck bridge mint. Reconstructs the local BridgeLockRecord from on-chain
        /// consensus state if missing, skips the wait-for-confirmation step, and goes straight to
        /// collecting validator attestations and submitting mintWithProof on Base.
        /// </summary>
        public static async Task<object> ForceRetryBridgeMint(string lockId, string ownerAddress)
        {
            try
            {
                var result = await Bitcoin.Services.UserBridgeMintService.ForceRetryMintForLock(lockId, ownerAddress);
                return new { success = result.Success, message = result.Message };
            }
            catch (Exception ex)
            {
                return new { success = false, message = $"Error force-retrying mint: {ApiErrorText.For(ex)}" };
            }
        }

        /// <summary>
        /// Pre-flight info for the Bridge to Base modal.
        /// Returns derived Base address, ETH balance, vBTC.b balance, available vBTC, and bridge config status.
        /// </summary>
        public static async Task<object> GetBridgePreflight(string ownerAddress, string scUID)
        {
            try
            {
                // Derive Base address from the VFX key
                var derivedBaseAddress = Bitcoin.Services.ValidatorEthKeyService.DeriveBaseAddressFromAccount(ownerAddress);
                var hasDerivedAddress = !string.IsNullOrEmpty(derivedBaseAddress);

                // Bridge config status
                var bridgeConfigured = Bitcoin.Services.BaseBridgeService.IsBridgeConfigured;
                var canReadEth = Bitcoin.Services.BaseBridgeService.CanReadEth;
                var canReadVbtc = Bitcoin.Services.BaseBridgeService.CanReadVbtcToken;
                var networkName = Bitcoin.Services.BaseBridgeService.BaseNetworkDisplayName;
                var chainId = Bitcoin.Services.BaseBridgeService.BaseChainId;
                var contractAddress = Bitcoin.Services.BaseBridgeService.ContractAddress;

                // Fetch vBTC available balance on VFX side
                decimal availableVbtc = 0M;
                string vbtcError = null;
                try
                {
                    var balResult = await Bitcoin.Services.VBTCService.TryGetAvailableTransparentVbtcBalance(scUID, ownerAddress);
                    if (balResult.success)
                    {
                        // Subtract local bridge reserves not yet confirmed on-chain
                        var reserved = Bitcoin.Models.BridgeLockRecord.GetLockedAmount(ownerAddress, scUID);
                        availableVbtc = balResult.availableBalance - reserved;
                        if (availableVbtc < 0) availableVbtc = 0;
                    }
                    else
                    {
                        vbtcError = balResult.error;
                    }
                }
                catch (Exception ex)
                {
                    vbtcError = ex.Message;
                }

                // Fetch ETH balance on Base for the derived address
                decimal? ethBalance = null;
                string ethError = null;
                if (hasDerivedAddress && canReadEth)
                {
                    try
                    {
                        var ethResult = await Bitcoin.Services.BaseBridgeService.GetEthBalanceAsync(derivedBaseAddress);
                        if (ethResult.Success)
                            ethBalance = ethResult.BalanceEth;
                        else
                            ethError = ethResult.Message;
                    }
                    catch (Exception ex) { ethError = ex.Message; }
                }

                // Fetch vBTC.b balance on Base for the derived address
                decimal? vbtcBBalance = null;
                string vbtcBError = null;
                if (hasDerivedAddress && canReadVbtc)
                {
                    try
                    {
                        var tokResult = await Bitcoin.Services.BaseBridgeService.GetBaseBalance(derivedBaseAddress);
                        if (tokResult.Success)
                            vbtcBBalance = tokResult.Balance;
                        else
                            vbtcBError = tokResult.Message;
                    }
                    catch (Exception ex) { vbtcBError = ex.Message; }
                }

                return new
                {
                    success = true,
                    // VFX side
                    ownerAddress = ownerAddress,
                    scUID = scUID,
                    availableVbtc = availableVbtc,
                    vbtcError = vbtcError,
                    // Derived Base address
                    derivedBaseAddress = derivedBaseAddress ?? "",
                    hasDerivedAddress = hasDerivedAddress,
                    // Base balances
                    ethBalance = ethBalance,
                    ethError = ethError,
                    vbtcBBalance = vbtcBBalance,
                    vbtcBError = vbtcBError,
                    // Config
                    bridgeConfigured = bridgeConfigured,
                    canReadEth = canReadEth,
                    canReadVbtc = canReadVbtc,
                    networkName = networkName,
                    chainId = chainId,
                    contractAddress = contractAddress
                };
            }
            catch (Exception ex)
            {
                return new { success = false, message = $"Preflight error: {ApiErrorText.For(ex)}" };
            }
        }

        /// <summary>
        /// Get the status of a bridge lock by lockId.
        /// Returns the BridgeLockRecord including attestation progress and status.
        /// </summary>
        public static object GetBridgeLockStatus(string lockId)
        {
            try
            {
                var record = BridgeLockRecord.GetByLockId(lockId);
                if (record == null)
                    return new { success = false, message = $"Bridge lock not found: {lockId}" };

                var sigCount = record.ValidatorSignatures?.Count ?? 0;
                // A V6 mint (TM-B2) names the lock's VFX block, and takes its signatures in ascending signer order only.
                var v6 = VerifiedXCore.Bitcoin.Services.VbtcbTypedData.ExpectedVersion((Globals.LastBlock?.Height ?? 0) + 1) == VerifiedXCore.Bitcoin.Services.VbtcbTypedData.MessageVersionV6;
                var lockBlock = v6 ? VerifiedXCore.Bitcoin.Services.BaseMintV6.LockBlock(record.LockId) : null;

                return new
                {
                    success = true,
                    lockId = record.LockId,
                    scUID = record.SmartContractUID,
                    ownerAddress = record.OwnerAddress,
                    amount = record.Amount,
                    amountSats = record.AmountSats,
                    evmDestination = record.EvmDestination,
                    status = record.Status.ToString(),
                    vfxLockTxHash = record.VfxLockTxHash,
                    vfxLockConfirmedOnChain = record.VfxLockConfirmedOnChain,
                    vfxLockBlockHeight = record.VfxLockBlockHeight,
                    baseTxHash = record.BaseTxHash,
                    exitBurnTxHash = record.ExitBurnTxHash,
                    signaturesCollected = sigCount,
                    requiredSignatures = record.RequiredSignatures,
                    mintNonce = record.MintNonce,
                    signatures = record.ValidatorSignatures,
                    messageVersion = v6 ? VerifiedXCore.Bitcoin.Services.VbtcbTypedData.MessageVersionV6 : VerifiedXCore.Bitcoin.Services.VbtcbTypedData.MessageVersion,
                    mintVfxHeight = lockBlock?.Height,
                    mintVfxBlockHash = lockBlock == null ? null : "0x" + lockBlock.Value.Hash.ToLowerInvariant(),
                    signaturesInSignerOrder = record.ValidatorSignatures == null ? null : VerifiedXCore.Bitcoin.Services.BaseMintV6.InSignerOrder(record.ValidatorSignatures),
                    createdAtUtc = record.CreatedAtUtc,
                    relayedAtUtc = record.RelayedAtUtc,
                    finalizedAtUtc = record.FinalizedAtUtc,
                    errorMessage = record.ErrorMessage
                };
            }
            catch (Exception ex)
            {
                return new { success = false, message = $"Error retrieving bridge lock status: {ApiErrorText.For(ex)}" };
            }
        }
    }
}
