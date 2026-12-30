using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// Validator-side authorization for a FROST signing ceremony start.
    ///
    /// A validator must never contribute a signature share over a sighash it cannot tie to a
    /// legitimate, consensus-recorded spend. This class rebuilds the BIP341 sighash from the
    /// unsigned transaction and prevouts the coordinator supplies, and checks that:
    ///   1. the supplied MessageHash / AllInputSighashes are exactly what that transaction hashes to;
    ///   2. every input spends the contract's own Taproot deposit address;
    ///   3. every output pays either the authorized destination (bounded by the authorized amount)
    ///      or change back to the deposit address — nothing else;
    ///   4. the authorized destination/amount come from a consensus record: the VFX withdrawal
    ///      request (user withdrawals) or the VFX EXIT_TO_BTC record (bridge exits);
    ///   5. the leader is the withdrawal owner, a registered vBTC validator, or a known caster.
    ///
    /// Prevout values/scripts are self-enforcing: if the coordinator lies about them, the
    /// resulting signature is invalid for the real UTXO and the transaction can never confirm.
    /// </summary>
    public static class FrostSigningAuthorization
    {
        public const string BtcExitPrefix = "btcexit_";

        internal const string NonCanonicalReference = "WithdrawalRequestHash must be written exactly as the chain records the payment";

        /// <summary>
        /// Whether <paramref name="uid"/> names a vault or a key exactly as the chain records it. A UID that names nothing
        /// this node knows passes: the rules that follow refuse it for that.
        /// </summary>
        internal static bool IsUidAsRecorded(string? uid)
        {
            if (string.IsNullOrEmpty(uid)) return true;
            try
            {
                if (VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(uid) is { } key)
                    return string.Equals(key.KeyUID, uid, StringComparison.Ordinal) || string.Equals(key.SmartContractUID, uid, StringComparison.Ordinal);
                var recorded = VerifiedXCore.Models.SmartContractStateTrei.GetSmartContractHeader(uid)?.SmartContractUID;
                return recorded == null || string.Equals(recorded, uid, StringComparison.Ordinal);
            }
            catch { return true; } // state that cannot be read names nothing: the rules that follow refuse the start
        }

        public static (bool Ok, string Reason) Authorize(FrostSigningStartRequest request)
        {
            try
            {
                if (request == null) return (false, "Empty request");
                if (string.IsNullOrWhiteSpace(request.SmartContractUID)) return (false, "SmartContractUID required");
                if (string.IsNullOrWhiteSpace(request.WithdrawalRequestHash)) return (false, "WithdrawalRequestHash required");
                if (string.IsNullOrWhiteSpace(request.MessageHash)) return (false, "MessageHash required");
                if (string.IsNullOrWhiteSpace(request.UnsignedTxHex)) return (false, "UnsignedTxHex required");
                if (request.Prevouts == null || request.Prevouts.Count == 0) return (false, "Prevouts required");
                if (request.AllInputSighashes == null || request.AllInputSighashes.Count == 0) return (false, "AllInputSighashes required");
                if (string.IsNullOrWhiteSpace(request.LeaderAddress)) return (false, "LeaderAddress required");
                if (UnwatchedVaultRefusal(request.SmartContractUID) is { } unwatched) return (false, unwatched);

                // ── 1. Parse the transaction and bind the announced sighashes to it ────────────
                NBitcoin.Transaction tx;
                try { tx = NBitcoin.Transaction.Parse(request.UnsignedTxHex, Globals.BTCNetwork); }
                catch (Exception ex) { return (false, $"UnsignedTxHex unparseable: {ApiErrorText.For(ex)}"); }

                var inputCount = tx.Inputs.Count;
                if (inputCount == 0 || tx.Outputs.Count == 0) return (false, "Transaction must have inputs and outputs");
                if (request.Prevouts.Count != inputCount) return (false, "Prevouts count does not match transaction inputs");
                if (request.AllInputSighashes.Count != inputCount) return (false, "AllInputSighashes count does not match transaction inputs");
                if (request.InputCount > 0 && request.InputCount != inputCount) return (false, "InputCount does not match transaction inputs");
                if (request.InputIndex < 0 || request.InputIndex >= inputCount) return (false, "InputIndex out of range");

                var spentOutputs = new TxOut[inputCount];
                for (int i = 0; i < inputCount; i++)
                {
                    var p = request.Prevouts[i];
                    if (p == null || string.IsNullOrWhiteSpace(p.TxId) || string.IsNullOrWhiteSpace(p.ScriptPubKeyHex) || p.ValueSats == 0)
                        return (false, $"Prevout {i} incomplete");

                    var inp = tx.Inputs[i].PrevOut;
                    if (!string.Equals(inp.Hash.ToString(), p.TxId, StringComparison.OrdinalIgnoreCase) || inp.N != p.Vout)
                        return (false, $"Prevout {i} does not match transaction input outpoint");

                    spentOutputs[i] = new TxOut(Money.Satoshis((long)p.ValueSats), Script.FromHex(p.ScriptPubKeyHex));
                }

                var precomputed = tx.PrecomputeTransactionData(spentOutputs);
                for (int i = 0; i < inputCount; i++)
                {
                    var execData = new TaprootExecutionData(i) { SigHash = TaprootSigHash.Default };
                    var sighash = Convert.ToHexString(tx.GetSignatureHashTaproot(precomputed, execData).ToBytes()).ToLowerInvariant();
                    if (!string.Equals(sighash, request.AllInputSighashes[i]?.Trim(), StringComparison.OrdinalIgnoreCase))
                        return (false, $"AllInputSighashes[{i}] does not match the transaction");
                }

                if (!string.Equals(request.AllInputSighashes[request.InputIndex], request.MessageHash.Trim(), StringComparison.OrdinalIgnoreCase))
                    return (false, "MessageHash does not match the sighash of the requested input");

                var txId = tx.GetHash().ToString();
                if (!string.IsNullOrWhiteSpace(request.BtcTxId) && !string.Equals(request.BtcTxId.Trim(), txId, StringComparison.OrdinalIgnoreCase))
                    return (false, "BtcTxId does not match the transaction");

                var (derivedTxId, derivedOutpoints) = DeriveTxBinding(tx);
                if (request.TxInputOutpoints != null && request.TxInputOutpoints.Count > 0)
                {
                    var announced = request.TxInputOutpoints.Select(o => (o ?? "").Trim().ToLowerInvariant()).ToList();
                    if (announced.Count != derivedOutpoints.Count || !announced.SequenceEqual(derivedOutpoints))
                        return (false, "TxInputOutpoints do not match the transaction");
                }

                // The contract-level outpoint pin (the non-expiring double-payout backstop) and the pin
                // reconciler key off these two fields. They are DERIVED from the transaction here so a
                // leader cannot disable the pin by simply omitting them.
                request.TxInputOutpoints = derivedOutpoints;
                request.BtcTxId = derivedTxId;

                // ── 2. Every input must spend the contract's own deposit address ───────────────
                // A vault the chain watches can have more than one key (plan 8.8): the session names the key it signs
                // with by that key's UID (the vault's own UID for its first key), every input must be held under that
                // key, and everything else below is judged for the vault the key belongs to.
                var watchedKey = Attestation.BtcVaultKeys.KeyRow(request.SmartContractUID);
                var vaultUid = VaultOf(request.SmartContractUID);
                var depositAddress = watchedKey?.DepositAddress ?? ResolveDepositAddress(request.SmartContractUID);
                if (string.IsNullOrWhiteSpace(depositAddress)) return (false, "Contract deposit address could not be resolved");

                Script depositScript;
                try { depositScript = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(depositAddress, Globals.BTCNetwork).ScriptPubKey; }
                catch (Exception ex) { return (false, $"Contract deposit address invalid: {ApiErrorText.For(ex)}"); }

                for (int i = 0; i < inputCount; i++)
                {
                    if (spentOutputs[i].ScriptPubKey != depositScript)
                        return (false, $"Input {i} does not spend the contract deposit address");
                }

                // A vault the chain watches: each coin's value is the one state holds. The sighashes commit to it, and
                // the first start's sighashes are the ones every later start is held to.
                if (watchedKey != null)
                {
                    for (int i = 0; i < inputCount; i++)
                    {
                        var prev = tx.Inputs[i].PrevOut;
                        var coin = Attestation.BtcAttestStore.Coin(Attestation.BtcAttestStore.OutpointKey(prev.Hash.ToString(), prev.N));
                        if (coin == null || coin.SmartContractUID != vaultUid || coin.ValueSats != spentOutputs[i].Value.Satoshi)
                            return (false, $"Prevout {i} is not the value the chain holds for this vault's coin");
                    }
                }

                // ── 3. Resolve the authorized spend intent from consensus state ────────────────
                string destination;
                long maxDestinationSats;
                bool leaderIsOwner = false;
                long? maxFeeSats = null; // an unwatched vault: the builder's fee for this transaction (below)
                bool isBridgeExit = false;
                bool leaderIsVaultSignerOfPinned = false;
                bool pinnedRelease = false;
                string? pinnedDestinationScriptHex = null; // a watched vault: the script state holds for the pinned payment

                // The tracker, the durable evidence, the session and the pins all key on this string as sent, so it
                // must be the one spelling the chain names the payment by: one payment, one key.
                var wrh = request.WithdrawalRequestHash;
                if (wrh != wrh.Trim()) return (false, NonCanonicalReference);
                if (wrh.StartsWith(BtcExitPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    isBridgeExit = true;
                    var (exit, capSats, exitReason) = ResolveBtcExitForContract(wrh, vaultUid, txId);
                    if (exit == null) return (false, exitReason);
                    if (exit.IsComplete) return (false, "Bridge exit already completed");
                    if (watchedKey == null && ExitNotSettled(exit) is { } exitUnsettled) return (false, exitUnsettled);
                    if (!string.Equals(wrh, Attestation.BtcWithdrawals.ExitSigningReference(exit, vaultUid), StringComparison.Ordinal))
                        return (false, NonCanonicalReference);
                    destination = exit.BtcDestination;
                    // Cap at THIS contract's share of the exit, never the whole exit amount.
                    maxDestinationSats = capSats;
                    if (watchedKey == null) maxFeeSats = BitcoinTransactionService.WithdrawalFeeSats(inputCount, LegacyExitFeeRate);

                    // A vault the chain watches: only the transaction consensus pinned for this vault's part of the exit
                    // is signed, and any signer of the vault may lead (as for a withdrawal, below).
                    if (watchedKey != null)
                    {
                        var (pinned, pinReason) = Attestation.BtcWithdrawals.MaySignExit(exit, vaultUid, txId);
                        if (!pinned) return (false, pinReason);
                        pinnedDestinationScriptHex = Attestation.BtcWithdrawals.ExitDestinationScriptOf(exit, vaultUid);
                        leaderIsVaultSignerOfPinned = Attestation.BtcWithdrawalSigner.SignersOf(request.SmartContractUID)
                            .Contains(request.LeaderAddress, StringComparer.Ordinal);
                    }
                }
                else if (Attestation.BtcWithdrawals.IsSweepReference(wrh))
                {
                    // A sweep: a replaced key's coins moving to the vault's current key, fixed by rule. Any holder of the
                    // key being signed with may lead; the transaction is the pinned one and pays only the vault.
                    if (watchedKey == null) return (false, "A sweep is signed only for a vault the chain watches");
                    var (pinned, pinReason) = Attestation.BtcWithdrawals.MaySignSweep(wrh, vaultUid, txId);
                    if (!pinned) return (false, pinReason);
                    var sweep = Attestation.BtcAttestStore.Withdrawal(wrh)!;
                    if (!string.Equals(wrh, sweep.Ref, StringComparison.Ordinal)) return (false, NonCanonicalReference);
                    pinnedDestinationScriptHex = sweep.DestinationScriptHex;
                    destination = Attestation.BtcAttestStore.ScriptRow(sweep.DestinationScriptHex)?.DepositAddress ?? "";
                    maxDestinationSats = sweep.AmountSats;
                    leaderIsVaultSignerOfPinned = Attestation.BtcWithdrawalSigner.SignersOf(request.SmartContractUID)
                        .Contains(request.LeaderAddress, StringComparer.Ordinal);
                }
                else
                {
                    // Contract-scoped: a multi-contract withdrawal opens one row per vault under
                    // one REQUEST hash, and this ceremony signs exactly one vault's transaction.
                    // The hash alone would return an arbitrary sibling (wrong amount cap, and
                    // IsWithdrawalSignable would reject on the contract mismatch), and a
                    // cancellation filed against another vault's share would block this one.
                    if (WithdrawalNoLongerSignable(wrh, vaultUid) is { } notNow) return (false, notNow);
                    var wr = VBTCWithdrawalRequest.GetByTransactionHash(wrh, vaultUid);
                    var pendingCancellation = VBTCWithdrawalCancellation.HasPendingCancellationOrUnreadable(
                        wrh, VerifiedXCore.Utilities.TimeUtil.GetTime(), vaultUid);
                    var (signable, signableReason) = IsWithdrawalSignable(wr, vaultUid, pendingCancellation);
                    if (!signable) return (false, signableReason);
                    if (!string.Equals(wrh, wr!.TransactionHash, StringComparison.Ordinal)) return (false, NonCanonicalReference);
                    destination = wr.BTCDestination;
                    maxDestinationSats = (long)(wr.Amount * 100_000_000M);
                    leaderIsOwner = string.Equals(wr.RequestorAddress, request.LeaderAddress, StringComparison.Ordinal);
                    // An unwatched vault: any transaction within the bounds was signed, so one built from the same coins
                    // that paid the destination a few sats burned the rest as fee (#188). It pays the fee the builder sets
                    // at the request's rate (VBTCService.CompleteWithdrawal), and takes the whole amount from the vault.
                    if (!Attestation.BtcAttestBalance.IsAttestedVault(wr.SmartContractUID))
                        maxFeeSats = BitcoinTransactionService.WithdrawalFeeSats(inputCount, wr.FeeRate != 0 ? wr.FeeRate : 10);

                    // A vault the chain watches: consensus has fixed the one transaction that pays this withdrawal,
                    // before anyone signed. A share is given for that transaction and for no other, so "nothing is
                    // pinned" means "no signature exists", which is what expiry and cancellation rely on. And since
                    // no other transaction can be signed, any signer of the vault may lead the ceremony.
                    if (Attestation.BtcAttestBalance.IsAttestedVault(wr.SmartContractUID))
                    {
                        var (pinned, pinReason) = Attestation.BtcWithdrawals.MaySign(wrh, wr.SmartContractUID, txId);
                        if (!pinned) return (false, pinReason);
                        // The requester gave the withdrawal up: consensus fixed a transaction that returns its coins to
                        // the vault and pays nobody.
                        pinnedRelease = Attestation.BtcWithdrawals.IsPinnedRelease(wrh, wr.SmartContractUID, txId);
                        pinnedDestinationScriptHex = Attestation.BtcWithdrawals.DestinationScriptOf(wrh, wr.SmartContractUID);
                        leaderIsVaultSignerOfPinned = Attestation.BtcWithdrawalSigner.SignersOf(request.SmartContractUID)
                            .Contains(request.LeaderAddress, StringComparer.Ordinal);
                    }
                }

                // On a watched vault the destination is the script consensus built the pinned transaction with, so
                // this check and the transaction cannot disagree over how an address is read.
                Script destinationScript;
                try
                {
                    destinationScript = pinnedDestinationScriptHex != null
                        ? Script.FromHex(pinnedDestinationScriptHex)
                        : VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(destination, Globals.BTCNetwork).ScriptPubKey;
                }
                catch (Exception ex) { return (false, $"Authorized destination invalid: {ApiErrorText.For(ex)}"); }

                // ── 4. Outputs: destination (bounded) or change to the vault, nothing else ─────
                //      AND the vault's total cost (destination + miner fee) must fit the authorization.
                // Back to the vault means to any of its keys on a watched vault: change of a payment fixed before a
                // re-key goes to the key it was fixed under, a release after it to the current one.
                bool VaultChange(Script script) => watchedKey != null
                    ? Attestation.BtcAttestStore.HasScript(vaultUid, script.ToHex(), ignoreCase: true)
                    : script == depositScript;
                var (destinationSats, changeSats, outputsReason) = pinnedDestinationScriptHex != null
                    ? ReadPinnedOutputs(tx, destinationScript, VaultChange, pinnedRelease)
                    : ReadOutputsByScript(tx, destinationScript, VaultChange);
                if (outputsReason != null) return (false, outputsReason);
                long inputSats = 0;
                foreach (var so in spentOutputs) inputSats += so.Value.Satoshi;

                var (boundsOk, boundsReason) = CheckSpendBounds(inputSats, destinationSats, changeSats, maxDestinationSats, pinnedRelease, maxFeeSats);
                if (!boundsOk) return (false, boundsReason);

                // ── 5. Leader: the withdrawal owner for user withdrawals; a committee caster for exits ─
                var (leaderOk, leaderReason) = IsLeaderAllowed(isBridgeExit, leaderIsOwner || leaderIsVaultSignerOfPinned,
                    IsCommitteeCaster(request.LeaderAddress) || (isBridgeExit && leaderIsVaultSignerOfPinned));
                if (!leaderOk) return (false, leaderReason);

                return (true, "");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"FrostSigningAuthorization error: {ex}", "FrostSigningAuthorization.Authorize");
                return (false, $"Authorization error: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// A transaction consensus pinned (its id was matched to the pinned one before this is read), read as the chain's
        /// builder lays it out: the payment first, to the authorized destination, then change to the vault; a release pays
        /// only the vault. Read by script instead, a payment to one of the vault's own addresses (an address a re-key made
        /// the vault's after the withdrawal was asked for) was counted with the change, or the change with the payment,
        /// and the transaction was refused: the coin it held stayed held, for good once its fee rate could not be raised.
        /// </summary>
        internal static (long DestinationSats, long ChangeSats, string? Reason) ReadPinnedOutputs(NBitcoin.Transaction tx, Script destinationScript, IReadOnlyCollection<Script> vaultScripts, bool release) =>
            ReadPinnedOutputs(tx, destinationScript, vaultScripts.Contains, release);

        private static (long DestinationSats, long ChangeSats, string? Reason) ReadPinnedOutputs(NBitcoin.Transaction tx, Script destinationScript, Func<Script, bool> vaultChange, bool release)
        {
            long destinationSats = 0, changeSats = 0;
            for (var i = 0; i < tx.Outputs.Count; i++)
            {
                var o = tx.Outputs[i];
                if (i == 0 && !release)
                {
                    if (o.ScriptPubKey != destinationScript)
                        return (0, 0, "The transaction's first output is not the authorized destination");
                    destinationSats += o.Value.Satoshi;
                }
                else if (vaultChange(o.ScriptPubKey)) changeSats += o.Value.Satoshi;
                else return (0, 0, "Transaction pays an output that is neither the authorized destination nor vault change");
            }
            return (destinationSats, changeSats, null);
        }

        /// <summary>A transaction nothing pinned (a vault the chain does not watch): each output is read by its script.</summary>
        private static (long DestinationSats, long ChangeSats, string? Reason) ReadOutputsByScript(NBitcoin.Transaction tx, Script destinationScript, Func<Script, bool> vaultChange)
        {
            long destinationSats = 0, changeSats = 0;
            foreach (var o in tx.Outputs)
            {
                if (o.ScriptPubKey == destinationScript) destinationSats += o.Value.Satoshi;
                else if (vaultChange(o.ScriptPubKey)) changeSats += o.Value.Satoshi;
                else return (0, 0, "Transaction pays an output that is neither the authorized destination nor vault change");
            }
            return (destinationSats, changeSats, null);
        }

        /// <summary>
        /// The transaction a withdrawal's signing record is kept under on this validator
        /// (<see cref="Services.FrostWithdrawalSigningTracker"/>). On a vault the chain does not watch there is none:
        /// the validator itself holds each withdrawal to one Bitcoin transaction. On a watched vault consensus fixes
        /// which transactions may be signed, and a fee bump pins a second one on the same coins; the signer keeps one
        /// record per pinned transaction, so the replacement can be signed and two ceremonies do not disturb each other.
        /// </summary>
        public static string? SigningScope(string? scUID, string? btcTxId) =>
            !string.IsNullOrEmpty(btcTxId) && Attestation.BtcVaultKeys.KeyRow(scUID) != null ? btcTxId.Trim().ToLowerInvariant() : null;

        /// <summary>
        /// Who may lead a ceremony. A USER withdrawal is led only by its owner: every legitimate
        /// coordinator path sets the requester as leader, and letting any registered validator lead
        /// would let them sign-and-withhold a competing transaction, pinning the contract (FIND-028)
        /// and stalling the owner's withdrawal indefinitely. A BRIDGE EXIT is led by the handler
        /// caster, so the leader must be a committee caster.
        /// </summary>
        public static (bool Ok, string Reason) IsLeaderAllowed(bool isBridgeExit, bool leaderIsOwner, bool leaderIsCommitteeCaster)
        {
            if (isBridgeExit)
                return leaderIsCommitteeCaster ? (true, "") : (false, "Bridge exit signing must be led by a committee caster");
            return leaderIsOwner ? (true, "") : (false, "Withdrawal signing must be led by the withdrawal owner");
        }

        /// <summary>Confirmations of a Bitcoin transaction (null: no Electrum server answered). Replaced in tests.</summary>
        public static Func<string, Task<int?>> ParentConfirmations { get; set; } =
            async txid => (await BitcoinTransactionService.GetTransactionConfirmationsResilient(txid)).Confirmations;

        /// <summary>
        /// Why this validator does not give a share now because an input of a vault the chain does not watch spends a coin
        /// whose transaction is not confirmed on Bitcoin, or null. Such a coin can be replaced away (RBF), and the payment
        /// with it, after the withdrawal is settled. The builder no longer picks one, but a build saved before that, or a
        /// transaction its leader built itself, still reached the signers. A watched vault's inputs are attested coins.
        /// No answer is a refusal; the leader asks again on its next attempt.
        /// </summary>
        public static async Task<string?> UnconfirmedInputToSign(string? scUID, IReadOnlyList<string>? outpoints)
        {
            if (string.IsNullOrEmpty(scUID) || Attestation.BtcVaultKeys.KeyRow(scUID) != null || Attestation.BtcAttestBalance.IsAttestedVault(scUID))
                return null;
            if (outpoints == null || outpoints.Count == 0)
                return "the transaction names no inputs";
            foreach (var parent in outpoints.Select(o => (o ?? "").Split(':')[0]).Distinct(StringComparer.Ordinal))
            {
                int? confirmations;
                try { confirmations = await ParentConfirmations(parent); }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Confirmation lookup for {parent} failed: {ex.Message}", "FrostSigningAuthorization.UnconfirmedInputToSign()");
                    confirmations = null;
                }
                if (confirmations == null)
                    return $"could not establish that input transaction {parent} is confirmed on Bitcoin (no Electrum server knows it, or none answered)";
                if (confirmations < 1)
                    return $"input transaction {parent} is not confirmed on Bitcoin yet; a withdrawal spends confirmed coins only";
            }
            return null;
        }

        /// <summary>
        /// Why this validator is not to give a share now, or null. What it signs is judged from its own chain: a vault the
        /// chain does not watch from its withdrawal store, cancellations and exits, a watched one from the transaction
        /// state fixed for the payment. Either is only as current as its chain: after a snapshot restore, a resync, a fork
        /// recovery (its download phase too) or while far behind, a withdrawal refunded or a pin taken away by a rewind
        /// since reads as it was. So it signs only with its chain synced, not resyncing or recovering, and its tip recent.
        /// (Not "no block being downloaded": that is held every time a peer is a block ahead, and a share refused at Round 2
        /// fails the whole ceremony. A few blocks behind, a cancellation being voted on is already seen, and refused.) A
        /// watched vault's signer used to be exempt, so one still recovering from a rewind gave its share.
        /// </summary>
        public static string? NotAtNetworkHeightToSign(string? scUID)
        {
            if (string.IsNullOrEmpty(scUID)) return null;
            return NodeNotAtNetworkHeight();
        }

        /// <summary>
        /// Why a vault the chain watches is not to have a share given now for <paramref name="txid"/> under
        /// <paramref name="reference"/> (a withdrawal's request hash, an exit's signing reference or a sweep's), or null:
        /// the payment, or the transaction state fixed for it, is no longer in state as it was when the session opened. A
        /// rewind deeper than the chain's own reorg bound (a fork resolution that restores a snapshot, a stall recovery,
        /// an operator's rollback) takes away the request and its pin while sessions opened for them live on; a share
        /// given then could pay on Bitcoin a withdrawal that no longer exists on VFX. Asked just
        /// before Round 2 gives the share, with the rule sign/start applies: the transaction is the live one fixed for
        /// the payment, and its block has settled. Null for a vault the chain does not watch (its own rules apply).
        /// </summary>
        public static string? WatchedPaymentNoLongerPinned(string reference, string scUID, string? txid)
        {
            if (string.IsNullOrEmpty(reference) || string.IsNullOrEmpty(scUID)) return null;
            var vaultUid = VaultOf(scUID);
            if (Attestation.BtcVaultKeys.KeyRow(scUID) == null && !Attestation.BtcAttestBalance.IsAttestedVault(vaultUid)) return null;
            if (string.IsNullOrEmpty(txid)) return "No Bitcoin transaction is named for this session; nothing may be signed for it";
            (bool Ok, string Reason) pinned;
            if (Attestation.BtcWithdrawals.IsSweepReference(reference))
                pinned = Attestation.BtcWithdrawals.MaySignSweep(reference, vaultUid, txid);
            else if (reference.StartsWith(BtcExitPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var (exit, _, why) = ResolveBtcExitForContract(reference, vaultUid, txid);
                pinned = exit == null ? (false, $"The bridge exit is no longer recorded for the vault in state ({why})") : Attestation.BtcWithdrawals.MaySignExit(exit, vaultUid, txid);
            }
            else
            {
                if (VBTCWithdrawalRequest.GetByTransactionHash(reference, vaultUid) == null)
                    return "The withdrawal request is no longer recorded for the vault; nothing may be signed for it";
                pinned = Attestation.BtcWithdrawals.MaySign(reference, vaultUid, txid);
            }
            return pinned.Ok ? null : pinned.Reason;
        }

        /// <summary>
        /// Why a share is not to leave now that its record is written, or null: a restore is running or failed (<see cref="SignedRequestCarry.StateIsNotWhole"/>), or one that ended since
        /// took the payment of a vault the chain watches or its transaction away (<see cref="WatchedPaymentNoLongerPinned"/>). A restore says that it runs before it marks this validator's records
        /// (<see cref="SignedRequestCarry.HoldAbove"/>), so one that says nothing here finds this record when it marks them.
        /// </summary>
        public static string? RewoundWhileSigning(string reference, string scUID, string? txid) =>
            SignedRequestCarry.StateIsNotWhole()
                ? "This validator is going back to an earlier block, or its state is not whole; no share is given"
                : WatchedPaymentNoLongerPinned(reference, scUID, txid);

        /// <summary>
        /// Why this validator opens no signing session now, for a vault of any kind, or null. A Bitcoin transaction it
        /// helps sign is final, and what it signs for (a pinned withdrawal, an exit's part, a sweep, a request) is read
        /// from its own chain, which is not: an automatic rewind onto the majority's branch has no depth limit, and takes
        /// the record with it while the signature stays. So a session is opened only by a node that would also sign a
        /// mint on Base (<see cref="Services.BaseBridgeAttestationService.NotReadyToAttest"/>): at the network's height,
        /// not stalled, and not holding another chain than the majority of its peers. A signer of a watched vault used to
        /// give its share in any of those states. Judged when a session is opened only: a session already open keeps
        /// <see cref="NotAtNetworkHeightToSign"/> for its share, because a share refused at Round 2 fails the whole ceremony.
        /// </summary>
        public static string? NotReadyToStartSigning() => Services.BaseBridgeAttestationService.NotReadyToAttest();

        /// <summary>Why this node is not at the network's height (see <see cref="NotAtNetworkHeightToSign"/>), or null.</summary>
        public static string? NodeNotAtNetworkHeight()
        {
            string? why = null;
            var tip = Globals.LastBlock;
            if (!Globals.IsChainSynced) why = "chain not synced";
            else if (Globals.IsResyncing) why = "node is resyncing";
            else if (VerifiedXCore.Utilities.ForkRecoveryUtility.IsRecoveryInProgress) why = "fork recovery in progress";
            else if (Globals.StopAllTimers) why = "timers stopped";
            else if (tip == null || tip.Height <= 0) why = "no tip block";
            else if (VerifiedXCore.Utilities.TimeUtil.GetTime() - tip.Timestamp > VBTCCancellationVoteService.MAX_TIP_AGE_SECONDS)
                why = $"tip block {tip.Height} is {VerifiedXCore.Utilities.TimeUtil.GetTime() - tip.Timestamp}s old";
            return why == null ? null : $"This validator is not at the network's height ({why}); signing resumes when it is";
        }

        /// <summary>
        /// Why a withdrawal (not a bridge exit or a sweep) is not to have a share given for it now, or null: the withdrawal
        /// store is being rebuilt (a row put back reads "requested" until the rebuild brings it to how its withdrawal
        /// ended), its cancellation was approved (it was refunded, whatever its row reads), or its row is closed. Asked
        /// when a ceremony starts and again just before Round 2 gives the share: a signing session lives longer than a
        /// cancellation vote waits for a ceremony to end.
        /// </summary>
        /// <summary>
        /// The vault a key belongs to: a vault the chain watches has one UID per key (its own UID for its first key), and
        /// a signing session names the key. Any other UID is a vault's own. Every check that asks about a vault's
        /// withdrawals or exits maps its UID here first, so a session's key UID and the vault's UID give one answer.
        /// </summary>
        public static string VaultOf(string uid) => Attestation.BtcVaultKeys.VaultOf(uid) is { Length: > 0 } vault ? vault : uid;

        public static string? WithdrawalNoLongerSignable(string wrh, string vaultUid)
        {
            vaultUid = VaultOf(vaultUid); // a session names its key; the withdrawal is the vault's
            if (VBTCWithdrawalStoreRebuildService.IsRunning)
                return "The withdrawal store is being rebuilt; signing resumes when it finishes";
            if (VBTCWithdrawalCancellation.GetCancellationsFor(wrh, vaultUid).Any(c => c.IsProcessed && c.IsApproved))
                return "Withdrawal request was cancelled and refunded";
            var row = VBTCWithdrawalRequest.GetByTransactionHash(wrh, vaultUid);
            if (row != null && (row.IsCompleted || row.Status == VBTCWithdrawalStatus.Completed || row.Status == VBTCWithdrawalStatus.Cancelled))
                return IsWithdrawalSignable(row, vaultUid).Reason;
            if (UnwatchedVaultRefusal(vaultUid) is { } unwatched) return unwatched;
            // A row a rewind past the reorg bound took away after the ceremony started: the withdrawal no longer exists
            // here, on any kind of vault. sign/start refuses a missing row the same way.
            if (row == null) return IsWithdrawalSignable(null, vaultUid).Reason;
            // A vault the chain watches has its own wait, on the pin (BtcWithdrawalSigner.SettleBlocks).
            if (Attestation.BtcAttestBalance.IsAttestedVault(vaultUid)) return null;
            return RequestNotSettled(wrh, row.RequestBlockHeight, Globals.LastBlock?.Height ?? -1, BlockHoldsRequest);
        }

        /// <summary>
        /// For tests of the rules that sit behind <see cref="UnwatchedVaultRefusal"/> (reference spellings, the signed txid,
        /// an exit's state, Round 2 readiness), written over vaults the chain does not watch: such a vault is judged by them
        /// as before. Never set outside tests.
        /// </summary>
        internal static bool UnwatchedVaultsSignedForTests;

        /// <summary>
        /// Why this validator signs nothing for <paramref name="uid"/>, a vault the chain does not watch (no key of it is in
        /// <see cref="Attestation.BtcVaultKeys"/>), or null for a watched vault or key. Such a vault has been frozen since
        /// <see cref="Globals.BitcoinAttestationHeight"/>: the chain completes none of its withdrawals and records none of its
        /// exits, and no transaction is fixed in state for it, so a share given for one would pay out Bitcoin the chain does
        /// not settle. No withdrawal or exit of it is signed, at sign/start or before Round 2, and no ceremony is started
        /// for one; a store that cannot be read refuses as well. A signer's rule with no height: every network running this
        /// build is past the attestation height, and a signing check holds at whatever height the node is.
        /// </summary>
        public static string? UnwatchedVaultRefusal(string? uid)
        {
            const string Refused = "is not watched by the chain; this validator signs no withdrawal or exit for it";
            if (string.IsNullOrWhiteSpace(uid)) return "No vault named; this validator signs no withdrawal or exit for it";
            if (UnwatchedVaultsSignedForTests) return null;
            try
            {
                return Attestation.BtcVaultKeys.KeyRow(uid) != null ? null : $"Vault {uid} {Refused}";
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Watched-vault lookup for {uid} failed: {ex.Message}", "FrostSigningAuthorization.UnwatchedVaultRefusal");
                return $"Whether vault {uid} is watched could not be read; this validator signs nothing for it now";
            }
        }

        /// <summary>
        /// How far below the tip a withdrawal request's block must be before a share is given for it: past any reorg the
        /// chain makes on its own (<see cref="VerifiedXCore.Utilities.ForkChoiceUtility.MAX_REORG_DEPTH"/>). A request in a block that
        /// is later replaced could otherwise be signed and paid on Bitcoin before its VFX side reverts. A signer's rule,
        /// not a block's: no node has to agree on it, and it holds for a vault once that vault's threshold of signers run it.
        /// </summary>
        public const int WithdrawalSigningDepth = VerifiedXCore.Utilities.ForkChoiceUtility.MAX_REORG_DEPTH + 2;
        /// <summary>Tests only, as BtcWithdrawalSigner.SettleBlocksOverride: tests of other rules have signers act in the block after the request.</summary>
        internal static int? SigningDepthOverride;

        /// <summary>Whether this node's block at a height holds a transaction. Test seam.</summary>
        internal static Func<long, string, bool> BlockHoldsRequest = (height, hash) =>
            VerifiedXCore.Data.BlockchainData.GetBlockByHeight(height)?.Transactions?.Any(t => string.Equals(t.Hash, hash, StringComparison.Ordinal)) == true;

        /// <summary>
        /// Pure: why a share is not given yet for the request in the block at <paramref name="requestHeight"/>, or null. Its depth
        /// alone is not enough: it must still be on this node's chain by hash, or a reorg between the two checks passes. A row
        /// with no mined height says nothing about its block and is judged by the rest of the rules.
        /// </summary>
        internal static string? RequestNotSettled(string wrh, long requestHeight, long tipHeight, Func<long, string, bool> blockHoldsRequest)
        {
            if (requestHeight <= 0 || SigningDepthOverride == 0) return null;
            if (tipHeight - requestHeight < (SigningDepthOverride ?? WithdrawalSigningDepth))
                return $"Withdrawal request is in block {requestHeight}, {Math.Max(0, tipHeight - requestHeight)} below the tip; signing starts at {WithdrawalSigningDepth} blocks";
            if (VerifiedXCore.Services.Finality.BitcoinActRefusal(requestHeight) is { } notFinal) return notFinal;
            return blockHoldsRequest(requestHeight, wrh) ? null : $"Withdrawal request is no longer in block {requestHeight} of this chain";
        }

        /// <summary>
        /// The leader of a ceremony waits for the request to settle rather than start one every signer refuses: a completion
        /// called as soon as a request is mined (an exchange, the S3C bridge) takes about two and a half minutes longer, and
        /// does not fail. It stops waiting if the chain is not moving and leaves the answer to the signers. False once the node is
        /// closing: no ceremony is to begin then.
        /// </summary>
        internal static async Task<bool> WaitForRequestToSettleAsync(long requestHeight, int maxSeconds = 300)
        {
            // From the finality enforce height the signers wait for the request's block to be final, which takes longer.
            if ((Globals.LastBlock?.Height ?? 0) + 1 >= Globals.FinalityEnforceHeight) maxSeconds = Math.Max(maxSeconds, VerifiedXCore.Services.Finality.WaitSeconds);
            for (var waited = 0; waited < maxSeconds; waited += 2)
            {
                var tip = Globals.LastBlock?.Height ?? -1;
                if (requestHeight <= 0 || tip < requestHeight
                    || (tip - requestHeight >= WithdrawalSigningDepth && VerifiedXCore.Services.Finality.BitcoinActRefusal(requestHeight) == null)) break;
                if (!await VerifiedXCore.Services.NodeShutdown.WaitAsync(TimeSpan.FromSeconds(2))) break;
            }
            return !VerifiedXCore.Services.NodeShutdown.Begun;
        }

        /// <summary>
        /// A withdrawal may be signed only while it is plainly open: not completed, not cancelled,
        /// and with NO cancellation vote in progress. Signing during a pending cancellation is the
        /// "sign, cancel, then broadcast" double-pay: vBTC is only burned at completion, so a held
        /// signed transaction plus an approved cancellation pays the user twice.
        /// </summary>
        public static (bool Ok, string Reason) IsWithdrawalSignable(VBTCWithdrawalRequest? wr, string scUID, bool hasPendingCancellation = false)
        {
            if (wr == null) return (false, "Withdrawal request not found in consensus state");
            if (!string.Equals(wr.SmartContractUID, scUID, StringComparison.Ordinal))
                return (false, "Withdrawal request belongs to a different contract");
            if (wr.IsCompleted || wr.Status == VBTCWithdrawalStatus.Completed) return (false, "Withdrawal request already completed");
            if (wr.Status == VBTCWithdrawalStatus.Cancelled) return (false, "Withdrawal request was cancelled");
            // The cancel tx marks Cancellation_Requested on the owner's LOCAL contract record, not on
            // this consensus row, so the row status alone is not enough — the consensus cancellation
            // record (present on every node) is the authoritative signal.
            if (hasPendingCancellation || wr.Status == VBTCWithdrawalStatus.Cancellation_Requested)
                return (false, "Withdrawal request has a cancellation vote in progress; refusing to sign");
            if (string.IsNullOrWhiteSpace(wr.BTCDestination) || wr.Amount <= 0) return (false, "Withdrawal request has no destination/amount");
            return (true, "");
        }

        /// <summary>
        /// The vault's total cost for a transaction is inputs minus change back to the vault, which
        /// equals destination + miner fee. That WHOLE cost must fit inside the authorized amount.
        /// Checking only the destination output would let a tiny authorized payout burn the entire
        /// vault as fee (inputs = whole vault, 1-sat payout, no change).
        /// </summary>
        /// <summary>
        /// Bitcoin dust limit for a P2TR change output. The transaction builder folds sub-dust change
        /// into the fee, so a legitimate withdrawal whose vault UTXOs exceed the amount by less than
        /// dust has vault cost = amount + that remainder. Allow exactly that much slack and no more.
        /// </summary>
        public const long DUST_TOLERANCE_SATS = 546;

        /// <param name="releaseToVault">The transaction is a release fixed by consensus for a watched vault: it pays
        /// nobody and returns everything but its fee to the vault. The fee is still held within the authorized amount.</param>
        /// <summary>The fee rate an unwatched vault's bridge exit is built at (BurnExitConsensusService: delegatedFeeRate).</summary>
        public const long LegacyExitFeeRate = 10;

        public static (bool Ok, string Reason) CheckSpendBounds(long inputSats, long destinationSats, long changeSats, long maxSats, bool releaseToVault = false, long? maxFeeSats = null)
        {
            if (maxSats <= 0) return (false, "No authorized amount");
            if (inputSats <= 0) return (false, "Transaction has no input value");
            if (releaseToVault && destinationSats != 0) return (false, "A release pays nobody; this transaction pays the destination");
            if (!releaseToVault && destinationSats <= 0) return (false, "Transaction does not pay the authorized destination");
            if (changeSats < 0) return (false, "Negative change");

            var fee = inputSats - destinationSats - changeSats;
            if (fee < 0) return (false, "Transaction outputs exceed inputs");
            if (destinationSats > maxSats) return (false, "Transaction pays more than the authorized amount");

            var vaultCost = inputSats - changeSats; // destination + fee
            if (vaultCost > maxSats + DUST_TOLERANCE_SATS)
                return (false, $"Transaction spends {vaultCost} sats from the vault (destination {destinationSats} + fee {fee}) but only {maxSats} sats are authorized");

            // An unwatched vault's transaction as its builder makes it: the fee its rate sets (change below dust falls to
            // the fee), and the whole amount out of the vault, so the fee comes out of the payout and nothing else.
            if (maxFeeSats is long feeCap)
            {
                if (fee > feeCap + DUST_TOLERANCE_SATS)
                    return (false, $"Transaction pays {fee} sats fee; the withdrawal's fee rate allows {feeCap}");
                if (vaultCost < maxSats)
                    return (false, $"Transaction takes {vaultCost} sats from the vault for a {maxSats}-sat payment; the payout is short");
            }

            return (true, "");
        }

        /// <summary>
        /// Verifies a round message carries the session leader's replayed start signature.
        /// Reads X-Frost-Leader / X-Frost-Timestamp / X-Frost-Signature headers.
        /// </summary>
        /// <remarks>
        /// What costs no signature check is judged first: a legacy vault's session takes its rounds from the endpoint that
        /// started it only, and the start signature itself, checked when the session was opened, is matched as it was
        /// sent. Only another spelling of it, and a watched vault's Round 2 body signature, are checked, and those that do
        /// not verify are counted by their source (<see cref="FrostSignatureChecks"/>).
        /// </remarks>
        public static bool VerifyLeaderHeaders(Microsoft.AspNetCore.Http.HttpContext context, SigningSession session, out string reason, string? round2Body = null, bool round2Manifest = false)
        {
            reason = "";
            var leader = context.Request.Headers["X-Frost-Leader"].ToString();
            var tsRaw = context.Request.Headers["X-Frost-Timestamp"].ToString();
            var sig = context.Request.Headers["X-Frost-Signature"].ToString();

            if (string.IsNullOrWhiteSpace(leader) || string.IsNullOrWhiteSpace(tsRaw) || string.IsNullOrWhiteSpace(sig))
            { reason = "Leader auth headers required"; return false; }
            if (!long.TryParse(tsRaw, out var ts)) { reason = "Invalid X-Frost-Timestamp"; return false; }
            if (!string.Equals(leader, session.LeaderAddress, StringComparison.Ordinal)) { reason = "Leader mismatch for session"; return false; }
            if (ts != session.LeaderStartTimestamp) { reason = "Timestamp does not match session start"; return false; }
            var watched = !string.IsNullOrEmpty(session.StartContentSignature);
            if (!watched && !SameLeaderEndpoint(session.LeaderRemoteIp, NormalizeRemoteIp(context.Connection.RemoteIpAddress)))
            { reason = "Round message did not come from the endpoint that started the session"; return false; }

            var source = FrostSignatureChecks.OfHeldSession(context, session.LeaderRemoteIp, session);
            var msg = $"{session.SessionId}.{leader}.{ts}";
            // A signature other than the one the session holds is checked within the leader's count for the session too, so a
            // leader signing its headers afresh for each request is counted whether or not they verify.
            if (!string.Equals(sig, session.LeaderStartSignature, StringComparison.Ordinal) && !Checked(source, leader, msg, sig, out reason, "Invalid leader signature", session))
                return false;
            if (watched)
            {
                // A watched vault's session: from any address, but Round 2 carries the leader's signature over its own body
                // (the nonce set it commits this signer's share to). Reading shares changes nothing.
                if (round2Body == null) return true;
                var bodySig = context.Request.Headers[FrostDkgLeaderAuth.SigningContentHeader].ToString();
                if (string.IsNullOrEmpty(bodySig)) { reason = "This session's Round 2 is signed by its leader"; return false; }
                // A manifest is signed under its own text, so neither form's signature passes for the other.
                var signedText = round2Manifest ? FrostDkgLeaderAuth.SigningRound2ManifestMessage(session.SessionId, round2Body) : FrostDkgLeaderAuth.SigningRound2Message(session.SessionId, round2Body);
                return Checked(source, leader, signedText, bodySig, out reason, "This session's Round 2 is signed by its leader", session);
            }
            return true;
        }

        /// <summary>Whether <paramref name="signature"/> is <paramref name="signer"/>'s over <paramref name="message"/>, within <paramref name="source"/>'s counts (<see cref="FrostSignatureChecks.Checked"/>).</summary>
        internal static bool Checked(FrostSignatureChecks.Source source, string signer, string message, string signature, out string reason, string refusal, object? session = null) =>
            FrostSignatureChecks.Checked(source, signer, message, signature, out reason, refusal, session);

        /// <summary>Canonical string form of a remote address (IPv4-mapped IPv6 collapsed); "" when unknown.</summary>
        public static string NormalizeRemoteIp(System.Net.IPAddress? ip)
        {
            if (ip == null) return "";
            try { return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString(); }
            catch { return ip.ToString(); }
        }

        /// <summary>
        /// Round/abort messages must come from the endpoint that started the session. Exact match on
        /// the normalized address; two unknown endpoints (in-process test host) compare equal.
        /// </summary>
        public static bool SameLeaderEndpoint(string? recorded, string? current) =>
            string.Equals(recorded ?? "", current ?? "", StringComparison.Ordinal);

        public static string? ResolveDepositAddressForContract(string scUID) => ResolveDepositAddress(scUID);

        private static string? ResolveDepositAddress(string scUID)
        {
            try
            {
                // A later key of a watched vault (plan 8.8) is no contract: its address is recorded with it.
                var key = Attestation.BtcVaultKeys.KeyRow(scUID);
                if (key != null && key.Generation > 0 && string.Equals(key.KeyUID, scUID, StringComparison.Ordinal))
                    return key.DepositAddress;

                var local = VBTCContractV2.GetContract(scUID);
                if (local != null && !string.IsNullOrWhiteSpace(local.DepositAddress))
                    return local.DepositAddress;

                var st = SmartContractStateTrei.GetSmartContractState(scUID);
                if (st == null || string.IsNullOrEmpty(st.ContractData)) return null;
                var sc = SmartContractMain.ReadStored(st);
                var feature = sc?.Features?
                    .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                    .Select(x => x.FeatureFeatures)
                    .FirstOrDefault();
                return feature is TokenizationV2Feature t ? t.DepositAddress : null;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"ResolveDepositAddress({scUID}) failed: {ex.Message}", "FrostSigningAuthorization");
                return null;
            }
        }

        /// <summary>
        /// Why a signing start's signer list is refused, or null. Every entry is an address named once. On a vault the
        /// chain watches each is a holder of its key as state has them, or of the key ceremony this validator's share
        /// came from (<paramref name="storedOrder"/>). A vault the chain does not watch has no holder list in state to
        /// hold a start to. The list is refused, not trimmed: it is part of what the leader signed.
        /// </summary>
        public static string? SignerListRefusal(IReadOnlyCollection<string>? signers, string scUID, IReadOnlyCollection<string>? storedOrder)
        {
            if (signers == null || signers.Count == 0) return "SignerAddresses is empty";
            if (signers.Any(string.IsNullOrWhiteSpace)) return "SignerAddresses holds an empty entry";
            if (signers.Distinct(StringComparer.Ordinal).Count() != signers.Count) return "SignerAddresses names a signer more than once";
            var key = Attestation.BtcVaultKeys.KeyRow(scUID);
            if (key == null) return null;
            var holders = new HashSet<string>(Attestation.BtcVaultKeys.Holders(key), StringComparer.Ordinal);
            if (storedOrder != null) holders.UnionWith(storedOrder);
            return signers.All(holders.Contains) ? null : "SignerAddresses names an address that holds no share of this vault's key";
        }

        /// <summary>Txid and lowercase "txid:vout" outpoints of every input, in input order.</summary>
        public static (string TxId, List<string> Outpoints) DeriveTxBinding(NBitcoin.Transaction tx)
        {
            var outpoints = tx.Inputs.Select(x => $"{x.PrevOut.Hash}:{x.PrevOut.N}".ToLowerInvariant()).ToList();
            return (tx.GetHash().ToString().ToLowerInvariant(), outpoints);
        }

        /// <summary>
        /// Why a bridge exit's share is no longer given: the reference names no exit on this contract any more, the
        /// exit was completed or failed after its ceremony started (sign/start judged it while it was open), or, on a
        /// vault the chain does not watch, its EXIT_TO_BTC is not settled. Null while the exit is still open.
        /// </summary>
        public static string? BridgeExitNoLongerSignable(string reference, string scUID, string? txid = null)
        {
            scUID = VaultOf(scUID); // a session names its key; the exit draws on the vault
            var (exit, _, reason) = ResolveBtcExitForContract(reference, scUID, txid);
            if (exit == null) return reason;
            if (exit.IsFailedRecord) return "Bridge exit has failed";
            if (exit.IsComplete) return "Bridge exit already completed";
            if (UnwatchedVaultRefusal(scUID) is { } unwatched) return unwatched;
            // A vault the chain watches has its own wait, on the pin (BtcWithdrawalSigner.SettleBlocks).
            return Attestation.BtcAttestBalance.IsAttestedVault(scUID) ? null : ExitNotSettled(exit);
        }

        /// <summary>
        /// An exit's EXIT_TO_BTC waits for the same depth as a withdrawal request: a reorg that drops it after its Bitcoin
        /// is signed has the FAIL and re-exit pay the same burn again from another vault. An exit recorded before
        /// ExitVfxHeight was kept has no height and is judged by the rest of the rules. Nor is one signed while a refund of its
        /// burn is held over a rewind.
        /// </summary>
        internal static string? ExitNotSettled(VBTCBridgeBtcExitState exit) =>
            SignedRequestCarry.GivenBackRefusal(exit.BaseBurnTxHash) ?? RequestNotSettled(exit.ExitTxHash, exit.ExitVfxHeight, Globals.LastBlock?.Height ?? -1, BlockHoldsRequest);

        /// <summary>
        /// Bridge exit signings use a synthetic reference "btcexit_{burnHash[..16]}_{scUID[..8]}"
        /// (see BurnExitConsensusService.ExecuteBtcExit). Resolve it to the consensus-recorded exit
        /// AND bind it to the declared contract: the contract must be one the exit actually draws
        /// on, and the signing is capped at that contract's own allocation. Without this, a leader
        /// could point contract B's validators at contract A's pending exit and drain B's vault to
        /// the exit destination.
        /// <para>The reference keeps a prefix of the burn's hash, and two burns can share one. Of several such exits
        /// the one meant is the one whose part on this vault state fixed <paramref name="txid"/> on (the transaction
        /// being signed); with no such part (a vault the chain does not watch, or a caller with no transaction), the
        /// one still open that draws on this vault. More than one left is refused.</para>
        /// </summary>
        public static (VBTCBridgeBtcExitState? Exit, long CapSats, string Reason) ResolveBtcExitForContract(string syntheticHash, string scUID, string? txid = null)
        {
            if (string.IsNullOrWhiteSpace(scUID)) return (null, 0, "SmartContractUID required for bridge exit signing");
            scUID = VaultOf(scUID); // the reference and the allocations name the vault, whichever of its keys signs
            if (string.IsNullOrWhiteSpace(syntheticHash) || !syntheticHash.StartsWith(BtcExitPrefix, StringComparison.OrdinalIgnoreCase))
                return (null, 0, "Not a bridge exit reference");

            var parts = syntheticHash.Substring(BtcExitPrefix.Length).Split('_');
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                return (null, 0, "Bridge exit reference must be btcexit_{burnPrefix}_{contractPrefix}");

            var burnPrefix = parts[0];
            var scPrefix = parts[1];
            if (!scUID.StartsWith(scPrefix, StringComparison.Ordinal))
                return (null, 0, "Bridge exit reference contract prefix does not match the declared contract");

            var candidates = VBTCBridgeBtcExitState.FindByBurnHashPrefix(burnPrefix);
            // An exit named by its whole burn id is not what a shorter reference names: a burn made to share an earlier
            // exit's prefix is another payment under another reference.
            if (Services.BaseBridgeService.CanonicalBurnId(burnPrefix) == null)
                candidates = candidates.Where(e => !Attestation.BtcWithdrawals.NamedByWholeBurn(e)).ToList();
            if (candidates.Count == 0) return (null, 0, "No on-chain EXIT_TO_BTC record matches this bridge exit signing");
            if (candidates.Count > 1)
            {
                var onVault = candidates.Where(e => ContractAllocationSats(e, scUID) > 0).ToList();
                var fixedOn = string.IsNullOrWhiteSpace(txid)
                    ? new List<VBTCBridgeBtcExitState>()
                    : onVault.Where(e => Attestation.BtcWithdrawals.TxidsOfExitPart(e, scUID).Contains(txid.Trim(), StringComparer.OrdinalIgnoreCase)).ToList();
                candidates = fixedOn.Count > 0 ? fixedOn : onVault.Where(e => !e.IsComplete && !e.IsFailedRecord).ToList();
                if (candidates.Count == 0) return (null, 0, "No open bridge exit that shares this burn prefix draws on this contract");
                if (candidates.Count > 1) return (null, 0, "Ambiguous bridge exit reference (multiple exits share the burn prefix)");
            }

            var exit = candidates[0];
            var cap = ContractAllocationSats(exit, scUID);
            if (cap <= 0) return (null, 0, $"EXIT_TO_BTC record does not allocate anything from contract {scUID}");
            return (exit, cap, "");
        }

        /// <summary>
        /// The Bitcoin transactions state holds for the other exits a reference could name on this vault: the ones fixed
        /// on their parts of it, and the ones they were paid by. A record this validator keeps of signing one of them is
        /// that exit's, and says nothing about the payment being signed now. Empty when the reference names no one exit.
        /// </summary>
        public static HashSet<string> TxidsOfOtherExits(string reference, string scUID, string? txid)
        {
            var theirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            scUID = VaultOf(scUID);
            var (exit, _, _) = ResolveBtcExitForContract(reference, scUID, txid);
            if (exit == null) return theirs;
            // Every exit whose burn shares the short prefix: a record under the short reference and one under a whole
            // burn id count as the same payment's when one burn part begins the other (FrostSignedWithdrawalEvidence.SamePayment).
            var burnPart = Services.BaseBridgeService.BurnSigningPrefix(reference.Substring(BtcExitPrefix.Length).Split('_')[0]);
            foreach (var other in VBTCBridgeBtcExitState.FindByBurnHashPrefix(burnPart))
            {
                if (VBTCBridgeBtcExitState.NormalizeBurn(other.BaseBurnTxHash) == VBTCBridgeBtcExitState.NormalizeBurn(exit.BaseBurnTxHash)) continue;
                theirs.UnionWith(Attestation.BtcWithdrawals.TxidsOfExitPart(other, scUID));
                if (!other.IsFailedRecord && !string.IsNullOrWhiteSpace(other.BtcTxHash))
                    theirs.UnionWith(other.BtcTxHash.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            return theirs;
        }

        /// <summary>
        /// How many sats of an exit are drawn from <paramref name="scUID"/>, from the allocation plan
        /// recorded at apply time. Returns 0 when the contract is not part of the exit or the record
        /// has no plan (pre-upgrade record; refused).
        /// </summary>
        public static long ContractAllocationSats(VBTCBridgeBtcExitState exit, string scUID)
        {
            if (exit == null || string.IsNullOrWhiteSpace(scUID)) return 0;
            var exitSats = exit.AmountSats > 0 ? exit.AmountSats : (long)(exit.Amount * 100_000_000M);

            if (!string.IsNullOrWhiteSpace(exit.AllocationsJson))
            {
                List<PoolUnlockAllocation>? allocs;
                try { allocs = JsonConvert.DeserializeObject<List<PoolUnlockAllocation>>(exit.AllocationsJson); }
                catch { return 0; }
                if (allocs == null) return 0;

                // A part is signed only for what applying this exit drew from its lock: the single-lock shape drew nothing,
                // and a part whose lock was gone or already freed (an alias unlock in the same block, below the path-audit
                // rules) was skipped at apply but kept in the plan, so the vault paid Bitcoin with no lock drawn behind it. A
                // row from before this record: an exit on vaults the chain watches drew every part; any other is not signed.
                List<PoolUnlockAllocation>? drawnParts;
                if (exit.DrawnAllocationsJson == null)
                {
                    if (!Attestation.BtcWithdrawals.IsWatchedExit(exit)) return 0;
                    drawnParts = allocs.Where(x => x != null).ToList();
                }
                else
                {
                    try { drawnParts = JsonConvert.DeserializeObject<List<PoolUnlockAllocation>>(exit.DrawnAllocationsJson); }
                    catch { return 0; }
                    if (drawnParts == null) return 0;
                }
                var undrawn = drawnParts.Where(x => x != null).ToList();

                decimal sum = 0M;
                var drawn = new HashSet<string>(StringComparer.Ordinal);
                foreach (var a in allocs)
                {
                    if (a == null || a.UnlockAmount <= 0M) continue;
                    // Each part is a lock as its own record names it, and its vault is the lock's. A lock named by an
                    // alias ("L1 ", "l1": the lookup trims and ignores case) or named twice drew nothing the second time
                    // when the exit was applied, so the exit asks for more than its locks gave up: it is not signed.
                    var held = VBTCBridgeLockState.GetByLockId(a.LockId ?? "");
                    if (held == null || !string.Equals(a.LockId, held.LockId, StringComparison.Ordinal) || !drawn.Add(held.LockId))
                        return 0;
                    var live = undrawn.FindIndex(d => string.Equals(d.LockId, a.LockId, StringComparison.Ordinal) && d.UnlockAmount == a.UnlockAmount);
                    if (live < 0) return 0; // asks for more than its locks gave up: not signed
                    undrawn.RemoveAt(live);
                    if (string.Equals(held.SmartContractUID, scUID, StringComparison.Ordinal))
                        sum += a.UnlockAmount;
                }
                var sats = (long)(sum * 100_000_000M);
                return Math.Min(sats, exitSats);
            }

            // Records written before the allocation plan was recorded cannot be bound to a contract:
            // the lock list only says WHICH locks, not how much of each this exit drew, so any cap
            // derived from it over-pays a partially drawn contract. Refuse (fail closed). Operators:
            // such an in-flight exit is recovered through the stuck-exit FAIL + re-exit path, which
            // writes a record with a plan.
            return 0;
        }


        /// <summary>
        /// Whether a bridge exit's leader is a caster of the committee in the signed membership record for the next block:
        /// the committee whose votes the exit carries and that elects its handler. The node's own list of casters
        /// (<see cref="IsKnownCaster"/>) also holds every caster it has heard of, so a caster that had left the committee
        /// could still lead an exit's signing, and pin or withhold it (#274, C-184).
        /// </summary>
        internal static bool IsCommitteeCaster(string? address) =>
            !string.IsNullOrEmpty(address)
            && BridgeCasterConsensus.CountingCommitteeForHeight((Globals.LastBlock?.Height ?? 0) + 1).Contains(address); // a slashed, exited or unbonded caster leads nothing

        internal static bool IsKnownCaster(string address)
        {
            if (Globals.BootstrapCasterAddresses.Contains(address)) return true;
            if (Globals.BlockCasters.Any(p => string.Equals(p.ValidatorAddress, address, StringComparison.Ordinal))) return true;
            lock (Globals.KnownCastersLock) // the lock the list is rebuilt under (round 25)
            {
                return Globals.KnownCasters.Any(c => string.Equals(c.Address, address, StringComparison.Ordinal));
            }
        }

        /// <summary>
        /// Whether a signing ceremony is led by neither a holder of the key nor a caster: a withdrawal's requester. On a
        /// key the chain watches the holders sign its transaction without it; an older vault's withdrawal has its owner as
        /// its only leader. Both are counted against their own vault and no other
        /// (<see cref="FrostSessionStorage.MAX_REQUESTER_LED_SIGNING_SESSIONS_PER_VAULT"/>): in one share for every
        /// vault, four addresses could keep every older vault's owner out until those vaults freeze (fifth review, round
        /// 25), and counted with the key holders instead, a few owners' addresses took the holders' room.
        /// </summary>
        /// <remarks>
        /// A holder of the key that is not one of the room's leaders for its key's class is counted as a requester too
        /// (<see cref="LeadsInTheHoldersRoom"/>). The holders' and casters' room is sized by those leaders (eight places
        /// each): former validators that kept a share could lead there as well, and enough of them filled it, so every
        /// later start led by a holder or a caster was refused on that validator. With only the leaders and casters in it,
        /// the room is full only when every one of them holds its eight, so a leader with fewer always has a place.
        /// </remarks>
        internal static bool LedByRequester(string? leaderAddress, string? keyUid) =>
            !string.IsNullOrEmpty(leaderAddress) && keyUid != null
            && !(Attestation.BtcWithdrawalSigner.SignersOf(keyUid).Contains(leaderAddress, StringComparer.Ordinal) && LeadsInTheHoldersRoom(leaderAddress, keyUid))
            && !IsKnownCaster(leaderAddress);

        /// <summary>
        /// Whether the address is one of the holders' room's leaders for the class of <paramref name="keyUid"/> (the set the
        /// room is sized by, FrostDkgAttestation.SigningLeadersAtTip): a seat for a public key or a re-key's key, an active S3C
        /// validator for an S3C vault's key; below SeatRolesHeight an active validator, for either.
        /// </summary>
        internal static bool LeadsInTheHoldersRoom(string address, string keyUid)
        {
            // Read at the tip from the chain, synced or not: the room's own count does not turn every holder into a requester
            // while this node catches up.
            try
            {
                if (Globals.LastBlock == null) return false;
                var leaders = FrostDkgAttestation.SigningLeadersAtTip();
                return (IsS3CKey(keyUid) ? leaders.S3CHolders : leaders.PublicHolders).Contains(address);
            }
            catch { return false; }
        }

        /// <summary>
        /// A key of an S3C vault: its own first key, or one its owner moved it to (BtcVaultKeys.S3CMove), whose holders are S3C
        /// validators. A public vault's keys, its re-keys included, are public. Below the move height no S3C vault has a key
        /// past its first, so this is what generation 0 alone said before.
        /// </summary>
        private static bool IsS3CKey(string keyUid)
        {
            var row = Attestation.BtcVaultKeys.KeyRow(keyUid);
            return Services.VBTCChainView.GetVault(row?.SmartContractUID ?? keyUid)?.Feature?.IsS3C == true;
        }
    }
}
