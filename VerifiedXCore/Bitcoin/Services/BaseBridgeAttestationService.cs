using System.Collections.Concurrent;
using System.Numerics;
using System.Text;
using Newtonsoft.Json;
using Nethereum.Util;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using System.Net.Http;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Collects validator ECDSA signatures for VBTCb <c>mintWithProof</c> after a VFX bridge lock confirms.
    /// </summary>
    public static class BaseBridgeAttestationService
    {
        private static readonly ConcurrentDictionary<string, MintAttestationState> Pending = new();

        /// <summary>Keccak256(abi.encodePacked(to, amount, lockId, nonce, chainId, contract)) — matches VBTCb.sol.</summary>
        public static byte[] ConstructMintMessageHash(string to, long amountSats, string lockId, long nonce, long chainId, string contractAddress)
        {
            using var ms = new MemoryStream();
            WriteAddress20(ms, to);
            WriteUint256(ms, new BigInteger(amountSats));
            var lid = Encoding.UTF8.GetBytes(lockId ?? "");
            ms.Write(lid, 0, lid.Length);
            WriteUint256(ms, new BigInteger(nonce));
            WriteUint256(ms, new BigInteger(chainId));
            WriteAddress20(ms, contractAddress);
            return Sha3Keccack.Current.CalculateHash(ms.ToArray());
        }

        internal const string DestinationIsAdminTagReason = "EVM destination begins with a Base admin message tag";
        internal const string ContractOrChainMismatchReason = "Invalid contract or chain id";
        internal const string UnsupportedMessageVersionReason = "Unsupported Base message version";

        /// <summary>The text tags the vBTCb contract's admin messages begin with (ADD_BATCH and REMOVE_BATCH start with ADD and REMOVE).</summary>
        private static readonly byte[][] AdminMessageTags = { Encoding.ASCII.GetBytes("ADD"), Encoding.ASCII.GetBytes("REMOVE"), Encoding.ASCII.GetBytes("UPGRADE") };

        /// <summary>Whether a 0x-prefixed EVM address begins with the bytes of an admin message tag. True for anything unreadable.</summary>
        internal static bool DestinationStartsWithAdminTag(string? evmDestination)
        {
            var hex = (evmDestination ?? "").Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
            byte[] bytes;
            try { bytes = Convert.FromHexString(hex); } catch { return true; }
            return AdminMessageTags.Any(t => bytes.AsSpan().StartsWith(t));
        }

        public static MintAttestationState? GetAttestationState(string lockId) =>
            string.IsNullOrEmpty(lockId) ? null : Pending.TryGetValue(lockId.Trim(), out var s) ? s : null;

        /// <summary>Validator node: verify lock and return hex signature (0x + 130 hex) for mint message.</summary>
        public const string LockInsideReorgWindowReason = "Bridge lock is still inside the reorg window; ask again once its block is deeper";

        /// <summary>
        /// Blocks on top of a lock's block before its mint is signed: three times the deepest automatic reorganisation
        /// (ForkChoiceUtility.MAX_REORG_DEPTH), about six minutes. A deeper reorganisation (onto a majority branch, at any
        /// depth) is not bounded by any depth; <see cref="NotReadyToAttest"/> keeps a node that is on such a branch from
        /// signing at all.
        /// </summary>
        public const int MintAttestationDepth = 3 * VerifiedXCore.Utilities.ForkChoiceUtility.MAX_REORG_DEPTH;

        /// <summary>
        /// Why this validator does not sign a mint now, or null. A lock is read from this node's chain, and vBTCb minted on
        /// Base stays, so only a node at the network's height (synced, not resyncing or recovering, its tip recent) and not
        /// stalled or holding another chain than the majority of its peers attests one: a lock on a branch the network
        /// abandons is the lock a deep reorganisation drops.
        /// </summary>
        public static string? NotReadyToAttest()
        {
            if (VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.NodeNotAtNetworkHeight() is { } notAtHeight)
                return notAtHeight;
            if (VerifiedXCore.Services.ForkDetectionService.IsStalled)
                return "This validator's chain is stalled; signing resumes when it advances again";
            if (VerifiedXCore.Services.ForkDetectionService.ForkStatusText is "Resolving" or "Unresolved")
                return "A majority of this validator's peers holds another chain; signing resumes once it is resolved";
            return null;
        }

        /// <summary>
        /// Whether the block that carried <paramref name="chainLock"/> can still be replaced by an automatic reorganisation
        /// (fewer than MintAttestationDepth blocks on top of it). A row written before the block height was recorded (0) is
        /// not held back: it predates this rule and is long buried.
        /// </summary>
        public static bool InsideReorgWindow(VBTCBridgeLockState chainLock) =>
            chainLock.LockBlockHeight > 0
            && ((Globals.LastBlock?.Height ?? 0) - chainLock.LockBlockHeight < MintAttestationDepth
                || VerifiedXCore.Services.Finality.BitcoinActRefusal(chainLock.LockBlockHeight) != null);

        /// <summary>
        /// The places the lines of a signature given are logged from, apart from the routes' other lines. A log keeps only
        /// so many lines a minute from one place (LogFile.MaxLinesPerSourceAMinute), and anyone can have a request
        /// refused: under one place, refusals used the minute up and the line of a signature given was not written.
        /// </summary>
        internal const string SignedMintLogSource = "BaseBridgeAttestationService.HandleMintAttestationRequest.Signed";
        internal const string SignedRefundLogSource = "BaseBridgeAttestationService.HandleRefundAttestationRequestAsync.Signed";

        public static Task<(bool success, string? signatureHex, string? error)> HandleMintAttestationRequest(MintAttestationRequest request)
        {
            const string TAG = "BaseBridgeAttestationService.HandleMintAttestationRequest";
            try
            {
                if (string.IsNullOrEmpty(Globals.ValidatorAddress))
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: Not a validator node. lockId={request.LockId}", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, "Not a validator node"));
                }

                // No caster-committee condition: the contract counts a signature only from its own validators, so the
                // condition added nothing, and it stopped a contract validator the election had rotated out of the
                // committee from signing (two such and no mint could be made).

                LogUtility.Log($"[BridgeAttest] Processing attestation request: lockId={request.LockId}, evmDest={request.EvmDestination}, amountSats={request.AmountSats}, nonce={request.Nonce}, chainId={request.ChainId}, contract={request.ContractAddress}", TAG);

                var chainLock = VBTCBridgeLockState.GetByLockId(request.LockId);
                if (chainLock == null)
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: Bridge lock NOT FOUND in consensus state. lockId={request.LockId}. The lock TX may not be confirmed yet on this validator.", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, "Bridge lock not found on-chain"));
                }

                LogUtility.Log($"[BridgeAttest] Found lock in consensus state: lockId={chainLock.LockId}, owner={chainLock.OwnerAddress}, evmDest={chainLock.EvmDestination}, amountSats={chainLock.AmountSats}, lockTxHash={chainLock.LockTxHash}", TAG);

                // The lock as it is stored, exactly. The look-up trims the id and ignores case, while Base refuses a repeat
                // only by the exact bytes of the id it is given: "abc", "ABC" and "abc " were signed for one lock, and
                // each minted it again (fourth review, round 12).
                if (!string.Equals(request.LockId, chainLock.LockId, StringComparison.Ordinal))
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: lock id {request.LockId} is not the stored id {chainLock.LockId}", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, "Lock id must be the lock's own id exactly"));
                }

                // Only a lock that can pay exits backs a mint: one minted while blacklisted is supply no lock redeems.
                if (VBTCBridgeLockState.MintRefusal(chainLock) is { } mintRefusal)
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: {mintRefusal}", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, mintRefusal));
                }

                // C-066: vBTCb is minted on Base for good, while the block that carried the lock can still be replaced by
                // a reorganisation: a lock signed at depth one and dropped by a reorg left vBTCb with no lock behind it. No
                // attestation until the lock is MintAttestationDepth deep, and none from a node off the network's chain.
                if (InsideReorgWindow(chainLock))
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: lock {chainLock.LockId} at block {chainLock.LockBlockHeight} is inside the reorg window (tip {Globals.LastBlock?.Height}).", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, LockInsideReorgWindowReason));
                }

                if (!string.Equals(chainLock.EvmDestination?.Trim(), request.EvmDestination?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: EVM destination mismatch. Chain={chainLock.EvmDestination}, Request={request.EvmDestination}", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, "EVM destination mismatch"));
                }

                // A mint message starts with the destination's 20 bytes and the contract's admin messages start with a text
                // tag, under the same signer set and signature scheme. A destination that begins with one of those tags is
                // never signed for, so no mint signature can also read as an admin one.
                if (DestinationStartsWithAdminTag(request.EvmDestination))
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: EVM destination {request.EvmDestination} begins with a Base admin message tag", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, DestinationIsAdminTagReason));
                }

                if (chainLock.AmountSats != request.AmountSats)
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: Amount mismatch. Chain={chainLock.AmountSats}, Request={request.AmountSats}", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, "Amount mismatch"));
                }

                // Only for the contract this node is configured for: a signature over any other address (a contract
                // deployed with the same validators, say) is a mint there that no lock on this chain stands behind.
                if (string.IsNullOrEmpty(request.ContractAddress) || request.ChainId != Globals.BaseEvmChainId
                    || string.IsNullOrEmpty(BaseBridgeService.ContractAddress)
                    || !string.Equals(request.ContractAddress.Trim(), BaseBridgeService.ContractAddress, StringComparison.OrdinalIgnoreCase))
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: Invalid contract or chainId. RequestContract={request.ContractAddress}, ExpectedContract={BaseBridgeService.ContractAddress}, RequestChainId={request.ChainId}, ExpectedChainId={Globals.BaseEvmChainId}", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, ContractOrChainMismatchReason));
                }

                // From Globals.BaseBridgeV6Height only a V6 mint is signed, and before it never one (TM-B2).
                var expectedVersion = VbtcbTypedData.ExpectedVersion((Globals.LastBlock?.Height ?? 0) + 1);
                if (expectedVersion == VbtcbTypedData.MessageVersionV6 ? request.MessageVersion != VbtcbTypedData.MessageVersionV6
                    : request.MessageVersion is not (0 or 3 or VbtcbTypedData.MessageVersion))
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: unsupported message version {request.MessageVersion}. lockId={request.LockId}", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, UnsupportedMessageVersionReason));
                }

                // A V6 mint names the block its lock was mined in: the one this node's chain holds, or it is not signed.
                (long Height, string Hash)? lockBlock = null;
                if (request.MessageVersion == VbtcbTypedData.MessageVersionV6)
                {
                    lockBlock = BaseMintV6.LockBlock(chainLock.LockId);
                    if (lockBlock is not { } held || request.VfxHeight != held.Height
                        || !string.Equals((request.VfxBlockHash ?? "").Replace("0x", "", StringComparison.OrdinalIgnoreCase), held.Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        LogUtility.Log($"[BridgeAttest] REJECT: lock {chainLock.LockId} was not mined in block {request.VfxHeight} ({request.VfxBlockHash}) on this chain.", TAG);
                        return Task.FromResult<(bool, string?, string?)>((false, null, "The mint names another VFX block than the one the lock was mined in."));
                    }
                }

                // Last before the key: a request that is right in itself is signed only by a node on the network's chain.
                if (NotReadyToAttest() is { } notReady)
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: lock {chainLock.LockId}: {notReady}", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, notReady));
                }

                var account = AccountData.GetSingleAccount(Globals.ValidatorAddress);
                if (account == null)
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: Validator account not loaded for {Globals.ValidatorAddress}", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, "Validator account not loaded"));
                }

                var privBytes = KeyParsing.SigningKeyBytesFromStored(account.GetKey);
                if (privBytes == null)
                {
                    LogUtility.Log($"[BridgeAttest] REJECT: the validator key of {Globals.ValidatorAddress} cannot be read", TAG);
                    return Task.FromResult<(bool, string?, string?)>((false, null, ValidatorKeyUnreadable));
                }
                var derivedBaseAddr = ValidatorEthKeyService.DeriveBaseAddressFromAccount(Globals.ValidatorAddress);
                
                LogUtility.Log($"[BridgeAttest] All checks passed. Signing message hash. ValidatorVFX={Globals.ValidatorAddress}, ValidatorBase={derivedBaseAddr}, lockId={request.LockId}", TAG);

                // V4 reads an EIP-712 Mint; the deployed V3 reads the packed hash under the personal-message prefix. Either
                // signature is worthless to the other contract version.
                var typed = request.MessageVersion is VbtcbTypedData.MessageVersion or VbtcbTypedData.MessageVersionV6;
                var hash = BaseMintV6.Digest(request.MessageVersion, request.EvmDestination, request.AmountSats, chainLock.LockId, request.Nonce, request.ChainId, BaseBridgeService.ContractAddress, lockBlock)!;

                LogUtility.Log($"[BridgeAttest] Message hash constructed (v{(typed ? request.MessageVersion : 3)}): 0x{Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 16)}... Params: to={request.EvmDestination}, amount={request.AmountSats}, lockId={request.LockId}, nonce={request.Nonce}, chainId={request.ChainId}, contract={request.ContractAddress}", TAG);

                var sigHex = typed ? ValidatorEthKeyService.SignDigestHex(hash, privBytes) : ValidatorEthKeyService.EthSignMessageHex(hash, privBytes);
                
                LogUtility.Log($"[BridgeAttest] SIGNED successfully. lockId={request.LockId}, sig={sigHex?.Substring(0, Math.Min(20, sigHex?.Length ?? 0))}..., signerBase={derivedBaseAddr}", SignedMintLogSource);

                return Task.FromResult<(bool, string?, string?)>((true, sigHex, null));
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[BridgeAttest] EXCEPTION during attestation for lockId={request?.LockId}: {ex.Message}\n{ex.StackTrace}", TAG);
                return Task.FromResult<(bool, string?, string?)>((false, null, ApiErrorText.For(ex)));
            }
        }

        internal const string RefundNotFoundReason = "Refund not found on-chain";
        internal const string RefundInsideReorgWindowReason = "The refund is still inside the reorg window; ask again once its block is deeper";

        /// <summary>
        /// Validator node: signs the vBTCb contract's Refund(to, amount, burnId) for a refund the chain recorded
        /// (VBTCBridgeRefundState, from Globals.BridgeBurnRefundHeight), as it signs a mint for a lock: the record under the
        /// exact id, at least MintAttestationDepth blocks deep, the recipient and amount it holds, this node's contract and
        /// chain, the typed message (version 4), and only from a node on the network's chain. Returns the hex signature.
        /// </summary>
        public static async Task<(bool success, string? signatureHex, string? error)> HandleRefundAttestationRequestAsync(RefundAttestationRequest request)
        {
            const string TAG = "BaseBridgeAttestationService.HandleRefundAttestationRequestAsync";
            try
            {
                if (request == null) return (false, null, "Payload cannot be null");
                if (string.IsNullOrEmpty(Globals.ValidatorAddress)) return (false, null, "Not a validator node");

                // Exactly as stored: the contract refuses a second refund only by the exact bytes of the id.
                var refund = VBTCBridgeRefundState.Get(request.RefundId);
                if (refund == null || !string.Equals(refund.RefundId, request.RefundId, StringComparison.Ordinal))
                {
                    LogUtility.Log($"[BridgeAttest] REJECT refund: {request.RefundId} not found in consensus state.", TAG);
                    return (false, null, RefundNotFoundReason);
                }
                if (refund.VfxHeight > 0 && ((Globals.LastBlock?.Height ?? 0) - refund.VfxHeight < MintAttestationDepth
                    || VerifiedXCore.Services.Finality.BitcoinActRefusal(refund.VfxHeight) != null))
                    return (false, null, RefundInsideReorgWindowReason);
                if (!string.Equals(refund.BaseBurner, (request.To ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                    return (false, null, "Refund recipient mismatch");
                // No admin-tag check on the recipient: that guards a packed mint message, which an admin message could be
                // read as. A refund is signed only in its typed form (RefundDigest, the versions IsExpected takes), which no
                // admin message shares, and refused for a burner whose address began with a tag its refund was never paid.
                if (refund.AmountSats != request.AmountSats)
                    return (false, null, "Amount mismatch");
                if (string.IsNullOrEmpty(request.ContractAddress) || request.ChainId != Globals.BaseEvmChainId
                    || string.IsNullOrEmpty(BaseBridgeService.ContractAddress)
                    || !string.Equals(request.ContractAddress.Trim(), BaseBridgeService.ContractAddress, StringComparison.OrdinalIgnoreCase))
                    return (false, null, ContractOrChainMismatchReason);
                // V4/V5 before Globals.BaseBridgeV6Height, V6 from it (TM-B2): the refund is the same, its domain the version's.
                if (!VbtcbTypedData.IsExpected(request.MessageVersion, (Globals.LastBlock?.Height ?? 0) + 1))
                    return (false, null, UnsupportedMessageVersionReason);
                if (NotReadyToAttest() is { } notReady)
                    return (false, null, notReady);
                if (FROST.SignedRequestCarry.GiveBackRefusal(refund) is { } paidInBitcoin)
                {
                    LogUtility.Log($"[BridgeAttest] REJECT refund {refund.RefundId}: {paidInBitcoin}", TAG);
                    return (false, null, paidInBitcoin);
                }
                // A refund mints on Base with no VFX lock behind it, and the casters' votes alone recorded it: each validator
                // reads the burn on Base itself before signing. The burner must be the refund's recipient, and the refund
                // the whole burn, or for one part of a split exit (its id the burn's with "#" and the vault) no more than it.
                if (await BurnOnBaseRefusal(refund) is { } notOnBase)
                {
                    LogUtility.Log($"[BridgeAttest] REJECT refund {refund.RefundId}: {notOnBase}", TAG);
                    return (false, null, notOnBase);
                }

                var account = AccountData.GetSingleAccount(Globals.ValidatorAddress);
                if (account == null) return (false, null, "Validator account not loaded");
                var privBytes = KeyParsing.SigningKeyBytesFromStored(account.GetKey);
                if (privBytes == null) return (false, null, ValidatorKeyUnreadable);
                var digest = VbtcbTypedData.RefundDigest(refund.BaseBurner, refund.AmountSats, refund.RefundId, request.ChainId, BaseBridgeService.ContractAddress, request.MessageVersion);
                var sigHex = ValidatorEthKeyService.SignDigestHex(digest, privBytes);
                LogUtility.Log($"[BridgeAttest] Signed refund {refund.RefundId}: to={refund.BaseBurner}, amount={refund.AmountSats}", SignedRefundLogSource);
                return (true, sigHex, null);
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[BridgeAttest] EXCEPTION signing refund {request?.RefundId}: {ex.Message}", TAG);
                return (false, null, ApiErrorText.For(ex));
            }
        }

        /// <summary>Why nothing is signed when the validator's stored key is not a key (a locked wallet's encrypted record).</summary>
        internal const string ValidatorKeyUnreadable = "The validator's key cannot be read (is the wallet locked?)";

        internal const string BurnNotOnBaseReason = "The refund's burn is not a BTC exit burn on Base";
        internal const string BurnDoesNotMatchRefundReason = "The refund does not match its burn on Base";

        private static async Task<string?> BurnOnBaseRefusal(VBTCBridgeRefundState refund)
        {
            // The burn of the kind the reason names, else of the other kind: the chain records a refund under the reason the
            // committee gave, and its votes bind the burn, the amount and the burner, not the kind of exit.
            var vfxExit = BridgeBurnRefundRules.RefundsAVfxExit(refund.Reason);
            var read = await BaseBridgeService.ReadBurnAsync(refund.BaseBurnTxHash, vfxExit);
            if (!read.Ok && !read.NotYet) read = await BaseBridgeService.ReadBurnAsync(refund.BaseBurnTxHash, !vfxExit);
            var (ok, burn, why) = (read.Ok, read.Info, read.Reason);
            if (!ok || burn == null) return $"{BurnNotOnBaseReason}: {why}";
            var wholeBurn = string.Equals(refund.RefundId, refund.BaseBurnTxHash, StringComparison.Ordinal);
            if (!string.Equals(burn.Burner, refund.BaseBurner, StringComparison.OrdinalIgnoreCase)
                || (wholeBurn ? refund.AmountSats != burn.AmountSats : refund.AmountSats > burn.AmountSats))
                return BurnDoesNotMatchRefundReason;
            return null;
        }

        /// <summary>Seconds a lock's collected state is kept for the progress route after it was last collected.</summary>
        internal const long AttestationStateSeconds = 30 * 60;
        /// <summary>The most locks whose collected state is kept at once; past it the oldest go first.</summary>
        internal const int MaxAttestationStates = 2_000;

        /// <summary>
        /// Drops the collected state of locks last collected longer ago than <see cref="AttestationStateSeconds"/>, and
        /// the oldest beyond <see cref="MaxAttestationStates"/>. A lock still being collected is collected again every
        /// round and so stays; one that is ready or minted has its signatures on its lock record. Returns how many went.
        /// </summary>
        internal static int PruneAttestationStates(long now)
        {
            var dropped = 0;
            foreach (var entry in Pending)
                if (now - entry.Value.CreatedAt > AttestationStateSeconds && Pending.TryRemove(entry))
                    dropped++;
            var over = Pending.Count - MaxAttestationStates;
            if (over > 0)
                foreach (var entry in Pending.OrderBy(e => e.Value.CreatedAt).ThenBy(e => e.Key, StringComparer.Ordinal).Take(over).ToList())
                    if (Pending.TryRemove(entry))
                        dropped++;
            return dropped;
        }

        /// <summary>Holds a lock's collected state, and keeps to the limit as it is added: a long backlog collected in one round does not pass it.</summary>
        internal static void Keep(MintAttestationState state)
        {
            Pending[state.LockId] = state;
            if (Pending.Count > MaxAttestationStates) PruneAttestationStates(TimeUtil.GetTime());
        }

        /// <summary>Tests only: how many locks' collected state is held.</summary>
        internal static int AttestationStatesHeld => Pending.Count;

        /// <summary>How long the caster's collector waits for the remaining signers once it has enough signatures.</summary>
        internal static readonly TimeSpan SpareSignaturesWait = TimeSpan.FromSeconds(3);

        /// <summary>Caster: request signatures from active validators over HTTP.</summary>
        public static async Task CollectMintAttestationsForLock(BridgeLockRecord record, int requiredSignatures)
        {
            if (!BaseBridgeService.IsBridgeConfigured || record == null) return;

            // The lock as consensus holds it (ApplyVBTCBridgeLock writes this row after the lock's debit; every validator checks
            // the same row before it signs). The owner's remaining balance said nothing about this lock: the lock is already
            // taken out of it, so a lock of more than half the balance - the whole of it, say - was never collected for.
            var chainLock = VBTCBridgeLockState.GetByLockId(record.LockId);
            if (chainLock == null
                || !string.Equals(chainLock.LockId, record.LockId, StringComparison.Ordinal)
                || chainLock.AmountSats != record.AmountSats
                || !string.Equals(chainLock.OwnerAddress, record.OwnerAddress, StringComparison.Ordinal)
                || !string.Equals(chainLock.SmartContractUID, record.SmartContractUID, StringComparison.Ordinal))
            {
                LogUtility.Log($"[BaseBridgeAttestation] Lock {record.LockId} is not in consensus state as recorded here. Skipping attestation.", "BaseBridgeAttestationService");
                return;
            }

            var contract = BaseBridgeService.ContractAddress;
            var nonce = record.VfxLockBlockHeight > 0 ? record.VfxLockBlockHeight : Globals.LastBlock.Height;
            var state = new MintAttestationState
            {
                LockId = record.LockId,
                SmartContractUID = record.SmartContractUID,
                EvmDestination = record.EvmDestination,
                AmountSats = record.AmountSats,
                Nonce = nonce,
                ChainId = Globals.BaseEvmChainId,
                ContractAddress = contract,
                RequiredSignatures = requiredSignatures,
                CreatedAt = TimeUtil.GetTime(),
                Status = "Pending"
            };
            Keep(state);

            record.MintNonce = nonce;
            record.RequiredSignatures = requiredSignatures;
            record.Status = BridgeLockStatus.AttestationPending;
            BridgeLockRecord.Save(record);

            // Asked in the form the contract reads (MESSAGE_VERSION()), and kept only when it recovers to the validator asked:
            // a signature in the other form, or by another key, is one the contract does not count.
            var view = await BaseBridgeService.ReadSignerViewAsync();
            var expectedVersion = VbtcbTypedData.ExpectedVersion((Globals.LastBlock?.Height ?? 0) + 1);
            if (view == null || (expectedVersion == VbtcbTypedData.MessageVersionV6 ? view.MessageVersion != expectedVersion : view.MessageVersion is not (3 or VbtcbTypedData.MessageVersion)))
            {
                LogUtility.Log($"[BaseBridgeAttestation] Could not read a Base contract version this node collects for (lock {record.LockId}). Retrying next round.", "BaseBridgeAttestationService");
                return;
            }
            var typed = view.MessageVersion is VbtcbTypedData.MessageVersion or VbtcbTypedData.MessageVersionV6;
            var lockBlock = view.MessageVersion == VbtcbTypedData.MessageVersionV6 ? BaseMintV6.LockBlock(record.LockId) : null;
            var hash = BaseMintV6.Digest(view.MessageVersion, record.EvmDestination, record.AmountSats, record.LockId, nonce, Globals.BaseEvmChainId, contract, lockBlock);
            if (hash == null)
            {
                LogUtility.Log($"[BaseBridgeAttestation] Lock {record.LockId}'s VFX block is not known here; a V6 mint names it. Retrying next round.", "BaseBridgeAttestationService");
                return;
            }

            // Everyone the contract counts, validators and casters: it needs both groups (UserBridgeMintService.Enough).
            var validators = UserBridgeMintService.ContractSigners(view);
            var body = JsonConvert.SerializeObject(new MintAttestationRequest
            {
                LockId = record.LockId,
                EvmDestination = record.EvmDestination,
                AmountSats = record.AmountSats,
                Nonce = nonce,
                ChainId = Globals.BaseEvmChainId,
                ContractAddress = contract,
                SmartContractUID = record.SmartContractUID,
                MessageVersion = view.MessageVersion,
                VfxHeight = lockBlock?.Height ?? 0,
                VfxBlockHash = lockBlock?.Hash ?? "",
            });
            var required = Math.Max(requiredSignatures, view.RequiredMintSignatures);
            // Collected apart from the state other threads read, and with a short wait for spare signatures: the ones kept
            // here are the ones the mint is sent with, however much later.
            var collected = new Dictionary<string, string>(state.ValidatorSignatures);
            await UserBridgeMintService.AskSignersAsync(validators, body, hash, typed, collected,
                signed => UserBridgeMintService.Enough(view, required, signed), record.LockId, SpareSignaturesWait);
            state.ValidatorSignatures = collected;

            if (UserBridgeMintService.Enough(view, Math.Max(requiredSignatures, view.RequiredMintSignatures), state.ValidatorSignatures.Keys))
            {
                state.Status = "Ready";
                record.ValidatorSignatures = new Dictionary<string, string>(state.ValidatorSignatures);
                record.Status = BridgeLockStatus.AttestationReady;
                BridgeLockRecord.Save(record);
            }

            Keep(state);
        }

        /// <summary>
        /// Collects attestations for this node's locks still waiting for them. Each lock is collected for while holding its
        /// place (<see cref="UserBridgeMintService.TryHoldMint"/>), as its mint, retries and recheck do, and from the lock as
        /// stored then: a lock whose mint is under way is left to it, and nothing is written from a copy read before a send.
        /// </summary>
        internal static async Task CollectPendingAttestationsAsync(int required)
        {
            foreach (var rec in BridgeLockRecord.GetPendingV2Attestations())
            {
                if (rec.Status == BridgeLockStatus.AttestationReady) continue;
                if (!UserBridgeMintService.TryHoldMint(rec.LockId)) continue;
                try
                {
                    var stored = BridgeLockRecord.GetByLockId(rec.LockId);
                    if (stored?.Status is BridgeLockStatus.Locked or BridgeLockStatus.AttestationPending)
                        await CollectMintAttestationsForLock(stored, required);
                }
                finally { UserBridgeMintService.ReleaseMint(rec.LockId); }
            }
        }

        /// <summary>Background: casters collect attestations for V2 locks that just confirmed on VFX.</summary>
        public static async Task ProcessPendingAttestationsLoop()
        {
            await Task.Delay(20_000);
            // Paused, not ended, while startup sync holds StopAllTimers (PausableLoop).
            await PausableLoop.RunAsync(async () =>
            {
                try
                {
                    PruneAttestationStates(TimeUtil.GetTime());
                    if (Globals.IsBlockCaster && BaseBridgeService.IsBridgeConfigured)
                        await CollectPendingAttestationsAsync(await BaseBridgeService.GetRequiredMintSignaturesFromChainAsync());
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"[BaseBridgeAttestation] {ex.Message}", "BaseBridgeAttestationService.ProcessPendingAttestationsLoop");
                }
            }, 45_000, "BaseBridgeAttestationService.ProcessPendingAttestationsLoop");
        }

        private static void WriteAddress20(MemoryStream ms, string? addr)
        {
            var hex = (addr ?? "").Replace("0x", "", StringComparison.OrdinalIgnoreCase);
            var b = HexByteUtility.HexToByte(hex);
            if (b.Length != 20)
                throw new ArgumentException("Invalid EVM address length");
            ms.Write(b, 0, 20);
        }

        private static void WriteUint256(MemoryStream ms, BigInteger v)
        {
            if (v.Sign < 0) throw new ArgumentOutOfRangeException(nameof(v));
            var raw = v.ToByteArray(); // little-endian, may have leading zero byte for unsigned
            // Strip trailing zero byte that BigInteger adds for positive numbers that have high bit set
            var len = raw.Length;
            if (len > 1 && raw[len - 1] == 0) len--;
            if (len > 32) throw new ArgumentOutOfRangeException(nameof(v));
            // Convert to big-endian, right-aligned in 32 bytes (matches Solidity abi.encodePacked uint256)
            var be = new byte[32];
            for (int i = 0; i < len; i++)
                be[31 - i] = raw[i];
            ms.Write(be, 0, 32);
        }
    }
}
