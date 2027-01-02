using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System;
using System.IO;
using System.Linq;
using System.Text;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Service for vBTC V2 (MPC-based tokenized Bitcoin) operations
    /// </summary>
    public class VBTCService
    {
        /// <summary>vBTC amounts are denominated in BTC and settle in satoshis: 8 decimal places.</summary>
        public const int VbtcDecimalPlaces = 8;

        /// <summary>
        /// VX-01: consensus amount rule shared by every vBTC V2 transaction that moves value
        /// (transfer, withdrawal request, bridge lock). Returns null when valid, else the rejection
        /// reason. A non-positive amount is never meaningful: on the withdrawal escrow path a
        /// negative amount inverted the debit into an unbacked credit (mint).
        /// </summary>
        public static string? GetVbtcAmountError(decimal? amount, string context)
        {
            if (!amount.HasValue || amount.Value <= 0M)
                return $"Amount must be greater than zero for {context}.";
            if (amount.Value != Math.Round(amount.Value, VbtcDecimalPlaces))
                return $"Amount cannot have more than {VbtcDecimalPlaces} decimal places for {context}.";
            return null;
        }

        /// <summary>
        /// Virtual size of the smallest withdrawal transaction BitcoinTransactionService builds: one Taproot key-path
        /// input and two outputs (destination + change) = 57.5 + 2 × 43 + 10.5 vB.
        /// </summary>
        public const int MinWithdrawalTxVBytes = 154;

        /// <summary>Dust limit of a Taproot output: Bitcoin nodes do not relay a smaller one.</summary>
        public const long TaprootDustSats = 330;

        /// <summary>
        /// The smallest bridge lock, in sats: the smallest withdrawal from a vault the chain watches (the smallest withdrawal
        /// transaction's fee at 1 sat/vB, and a payout of at least <see cref="Attestation.BtcCanonicalWithdrawal.DustSats"/>).
        /// Each lock costs every node a mint attestation and a record of its own, whatever its amount.
        /// </summary>
        public const long MinBridgeLockSats = MinWithdrawalTxVBytes + Attestation.BtcCanonicalWithdrawal.DustSats;

        /// <summary>
        /// A bridge lock's minimum from Globals.BridgeLockPartMinimumHeight: the smallest part a vault pays in an exit to
        /// Bitcoin (BtcWithdrawals.MinExitPartSats: 154 vbytes at 10 sat/vB, borne through four fee doublings (x16), plus dust), so a
        /// fresh lock can pay one exit part by itself. Written out: a consensus value does not move with the exit rules.
        /// </summary>
        public const long MinBridgeLockPartSats = 25_186;

        /// <summary>
        /// Consensus rule (VbtcWithdrawalConcurrencyHeight), shared with the wallet paths so both give the same message:
        /// a withdrawal pays its Bitcoin fee out of the amount, so the amount must cover the fee of the smallest withdrawal
        /// transaction at the request's own fee rate and still leave a relayable payout. Uses only the request's fields, so
        /// every node agrees. A request that passes can still need more inputs (and fee) when the vault's coins are small;
        /// that request fails at signing and blocks no one but its requester.
        /// </summary>
        /// <param name="minPayoutSats">The smallest payout: <see cref="TaprootDustSats"/> for the consensus rule; a request
        /// builder passes the vault's own (<see cref="MinWithdrawalPayoutSats"/>).</param>
        public static string? GetWithdrawalFeeFloorError(decimal amount, long feeRate, string context, long minPayoutSats = TaprootDustSats)
        {
            if (feeRate <= 0 || amount <= 0M)
                return null; // the amount and fee-rate rules report these
            var minFeeSats = (decimal)feeRate * MinWithdrawalTxVBytes;
            var payoutSats = amount * 100_000_000M - minFeeSats;
            if (payoutSats >= minPayoutSats)
                return null;
            var minAmount = (minFeeSats + minPayoutSats) / 100_000_000M;
            return $"{context}: {amount:0.########} BTC cannot pay a Bitcoin withdrawal at {feeRate} sat/vB. The smallest withdrawal transaction costs {minFeeSats:0} sats in fees and the payout must be at least {minPayoutSats} sats, so the minimum at this fee rate is {minAmount:0.########} BTC. Raise the amount or lower the fee rate.";
        }

        /// <summary>
        /// What a request builder checks before it returns a withdrawal to sign, so it never hands out one the chain refuses: from
        /// Globals.WithdrawalMinimumHeight a watched vault gives at least Attestation.BtcWithdrawals.MinRequestSats (the block
        /// rule, BtcWithdrawals.Refusal), and the amount covers the fee floor at the vault's own payout minimum.
        /// </summary>
        public static string? WithdrawalRequestFloorError(decimal amount, long feeRate, string context, string? scUID)
        {
            var sats = (long)(amount * Attestation.BtcAttestBalance.SatsPerBtc);
            if (amount > 0M && (Globals.LastBlock?.Height ?? 0) + 1 >= Globals.WithdrawalMinimumHeight
                && sats < Attestation.BtcWithdrawals.MinRequestSats && Attestation.BtcAttestBalance.IsAttestedVault(scUID))
                return $"{context}: a withdrawal takes at least {Attestation.BtcWithdrawals.MinRequestSats} sats from each vault it draws on; this one takes {sats} sats.";
            return GetWithdrawalFeeFloorError(amount, feeRate, context, MinWithdrawalPayoutSats(scUID));
        }

        /// <summary>
        /// The smallest payout a withdrawal from this vault may leave after the fee: a vault the chain watches refuses a
        /// request that leaves less than <see cref="Attestation.BtcCanonicalWithdrawal.DustSats"/> (BtcWithdrawals.Refusal),
        /// a legacy vault's send path <see cref="TaprootDustSats"/>. The request builders check against it, so they do not
        /// build a request that its own vault then refuses.
        /// </summary>
        public static long MinWithdrawalPayoutSats(string? scUID) =>
            Attestation.BtcAttestBalance.IsAttestedVault(scUID) ? Attestation.BtcCanonicalWithdrawal.DustSats : TaprootDustSats;

        /// <summary>
        /// Balance-endpoint view of the escrow a holder has in open withdrawal requests on one contract: the total, the
        /// part in requests past the 360-block window (recoverable only by cancelling), and one entry per request so a
        /// wallet can offer Complete, or Cancel for an expired or unpayable one.
        /// </summary>
        public static (decimal EscrowedAmount, decimal ExpiredEscrowAmount, List<object> Requests) DescribeEscrowedWithdrawals(string address, string scUID)
        {
            var height = Globals.LastBlock?.Height ?? 0;
            var now = TimeUtil.GetTime();
            decimal total = 0M, expired = 0M;
            var requests = new List<object>();
            foreach (var r in VBTCWithdrawalRequest.GetOpenEscrowedRequests(address, scUID))
            {
                // A vault the chain watches: consensus closes and refunds a request that was never pinned, and a pinned
                // one stays open until Bitcoin pays it. Nothing "expires and waits to be cancelled" there.
                var watched = Attestation.BtcVaultView.Row(scUID, r.TransactionHash);
                var isExpired = watched == null && !VBTCWithdrawalRequest.IsStillBlocking(r, height, now);
                total += r.Amount;
                if (isExpired)
                    expired += r.Amount;
                requests.Add(new
                {
                    RequestHash = r.TransactionHash,
                    r.Amount,
                    r.BTCDestination,
                    r.FeeRate,
                    r.RequestBlockHeight,
                    // On a watched vault only a request still waiting for coins runs out; once its Bitcoin transaction is fixed it does not.
                    // A waiting watched request can be kept past its window for a takeover: the height consensus closes it at (round 18).
                    ExpiresAtHeight = watched != null
                        ? (watched.State != Attestation.VaultWithdrawalState.Waiting ? (long?)null : Attestation.BtcWithdrawals.ExpiresAtVfxHeight(watched))
                        : r.RequestBlockHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS,
                    Expired = isExpired,
                    Unpayable = watched == null && GetUnpayableWithdrawalMessage(r) != null,
                    // On a watched vault, a held withdrawal whose cancel is taken and closes it at its vault's turn (from WithdrawalMatchBudgetHeight).
                    CancellationPending = watched == null
                        ? VBTCWithdrawalCancellation.HasPendingCancellation(r.TransactionHash, now, scUID)
                        : watched.State == Attestation.VaultWithdrawalState.Waiting && watched.CancelRequestedAtVfxHeight != null,
                    Attested = watched != null,
                    AttestedState = watched?.State.ToString(),
                    BitcoinTxid = watched?.State == Attestation.VaultWithdrawalState.Held ? null : watched?.Pins.LastOrDefault(p => !p.Dead)?.Txid,
                });
            }
            return (total, expired, requests);
        }

        /// <summary>Prefix of the message for a withdrawal request that can never be paid (see GetUnpayableWithdrawalMessage).</summary>
        public const string UnpayableWithdrawalMarker = "[UNPAYABLE-WITHDRAWAL]";

        /// <summary>
        /// Null when the request can be paid; otherwise why not and how to recover. Applies to requests of any height:
        /// ones mined before the fee floor existed can be below it, and completing them fails on every attempt.
        /// </summary>
        public static string? GetUnpayableWithdrawalMessage(VBTCWithdrawalRequest? request)
        {
            if (request == null || request.IsCompleted || request.Amount <= 0)
                return null;
            var feeRate = request.FeeRate != 0 ? request.FeeRate : 10; // CompleteWithdrawal's default
            var floorError = GetWithdrawalFeeFloorError(request.Amount, feeRate, "This withdrawal");
            if (floorError == null)
                return null;
            var escrowed = VBTCWithdrawalRequest.EscrowAppliesTo(request.RequestBlockHeight)
                ? $" to refund the {request.Amount:0.########} vBTC held in escrow"
                : "";
            return $"{UnpayableWithdrawalMarker} Withdrawal {request.TransactionHash} can never be paid, so completing it will keep failing. {floorError} " +
                   $"Cancel it instead: a withdrawal-cancel transaction from {request.RequestorAddress} asks the contract's validators to vote{escrowed}.";
        }

        /// <summary>True once withdrawal concurrency and the fee floor apply to a transaction at <paramref name="height"/>.</summary>
        public static bool WithdrawalConcurrencyActive(long height) => height >= Globals.VbtcWithdrawalConcurrencyHeight;

        /// <summary>Height a transaction submitted now would be mined at (local gates and mempool admission).</summary>
        public static long NextBlockHeight => (Globals.LastBlock?.Height ?? 0) + 1;

        /// <summary>
        /// The height a height-gated reading of a contract is made at: the block being validated or applied
        /// (<see cref="ContractClock.BlockHeight"/>), else the next block. The tip alone was wrong in a state rebuild at
        /// startup (no tip loaded: every block read under the old rule) and in a rebuild while running (every block read
        /// under the new one), and one block late while a block is applied (the tip has already moved to it).
        /// </summary>
        public static long RuleHeight => VerifiedXCore.Services.ContractClock.BlockHeight ?? _storedTipRuleHeight.Value ?? NextBlockHeight;

        /// <summary>
        /// The height after the stored tip, for work that reads contracts at startup before the tip is loaded into memory
        /// (<see cref="BackfillLocalVBTCContracts"/>): there the tip is not yet known, and the next block would read as height 0.
        /// </summary>
        private static readonly System.Threading.AsyncLocal<long?> _storedTipRuleHeight = new();

        /// <summary>
        /// The height a contract's active-request gate and a requester's repeat cooldown judge a withdrawal request at, given
        /// the height of the block that carries it (null: the next block, for admission and the wallet's checks). From
        /// <see cref="Globals.WithdrawalGateBlockHeightHeight"/> that block's own height; below it the height before, the tip
        /// those blocks were judged at live, so a replay judges them alike whatever this node's tip is.
        /// </summary>
        public static long WithdrawalGateHeight(long? blockHeight)
        {
            var height = blockHeight ?? NextBlockHeight;
            return height >= Globals.WithdrawalGateBlockHeightHeight ? height : height - 1;
        }

        // Keyed by SmartContractUID, and by RunLimited: whether each run was within ContractRunLimits.Contract (ReadIsRunLimited). A limit
        // makes a fault that some built-ins catch, and the code runs on to an answer it does not give without it, so neither
        // kind of read takes the other's answer. The stored digest guards against a (never expected) change of
        // ContractData under the same UID. Decompiling runs a Trillium REPL, so this is cached.
        // Budgeted: the answer was read within a budget (VerifiedXCore.Trillium.ContractReadScope), or without running the code.
        // An answer read without one is not taken by a read held to one, which can stop where that finished.
        // PastLimit: the read went past what one may count, in a block below Globals.ContractTextReadCountHeight (ContractReadUnits.PastLimit).
        // Its answer is taken by the judgement of a transaction in such a block only: anywhere else that read is stopped
        // (ContractReadBudget.Holds), and a read without a budget, an apply's, may be answered otherwise.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Uid, bool RunLimited), (string DataDigest, bool Plain, bool Budgeted, bool IsV2, bool PastLimit)> _vbtcV2ContractCache = new();

        /// <summary>
        /// Whether a read now runs each run within ContractRunLimits.Contract: everywhere but a block below
        /// Globals.ContractRunLimitsHeight (as <see cref="VerifiedXCore.Trillium.ContractRunLimits.For(long?)"/>).
        /// </summary>
        internal static bool ReadIsRunLimited =>
            !(VerifiedXCore.Services.ContractClock.BlockHeight is long judged && judged < Globals.ContractRunLimitsHeight);

        /// <summary>
        /// The key a decompile failure of a read now is counted and held under: one for the reads this node makes for itself
        /// (ContractReadScope.ReadsForItself), one for a block's with the run limits, one for a block's without them. The same code can
        /// fail in one and not in another, whatever the fault says of it: a limit's own can be caught by the code, which then fails on
        /// what it was left with. So a block takes no failure of this node's own reads. (A transaction's offered to it are kept with a
        /// block's; <see cref="VBTCChainView.FromState(SmartContractStateTrei?)"/> keeps them apart.)
        /// </summary>
        internal static string FailureKey(string kind, string uid, string digest) =>
            kind + "|" + uid + "|" + digest + (VerifiedXCore.Trillium.ContractReadScope.ReadsForItself ? "|own" : ReadIsRunLimited ? "" : "|no run limits");

        /// <summary>
        /// VX-01: consensus definition of "a vBTC V2 contract" — the contract code stored in the
        /// state trei (available on ALL nodes) declares the TokenizationV2 feature. The tokenization
        /// ledger machinery (transfer, withdrawal, bridge lock) must only ever operate on such a
        /// contract; before this check any minted smart contract (e.g. an NFT) was accepted as a
        /// target. S3C contracts carry the same feature (IsS3C flag) and pass. Missing or
        /// undecompilable contract data is NOT a vBTC V2 contract.
        ///
        /// From Globals.PathAuditRulesHeight the code must also be plain (LedgerIntegrityRules.VaultCodeIsPlain): the
        /// feature alone, and nothing that reads the clock, so the answer cannot differ between nodes or change later.
        /// </summary>
        // ReadAt: the chain height the code was handed when it failed, or null when it was handed none.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Count, long LastAtMs, long? ReadAt)> _decompileFailures = new(StringComparer.Ordinal);

        /// <summary>How long a decompile failure taken as its answer is kept before the code is decompiled again.</summary>
        internal const long DecompileFailureHoldMs = 60_000;

        /// <summary>This process's clock for <see cref="DecompileFailureHoldMs"/> (tests move it). It decides only when a failure is asked again.</summary>
        internal static Func<long> DecompileClockMs = () => Environment.TickCount64;

        /// <summary>
        /// Whether a decompile that threw is now taken as its answer: on the third failure for the same code, each within
        /// <see cref="DecompileFailureHoldMs"/> of the one before. The answer is held for that long and never cached with the
        /// contract's: a failure kept for the life of the process let a fault of a few milliseconds (memory pressure, a race in
        /// the decompiler) make one node treat a real vault as none until it restarted, and refuse the blocks the network took.
        /// Code that always throws is decompiled at most three times in each hold.
        /// A failure of code that was handed a chain height (<paramref name="readAt"/>) counts, and is held, for that height
        /// alone: code that fails at one height may run at another, and a failure counted at another height starts the count again.
        /// A failure of a read within a budget (VerifiedXCore.Trillium.ContractReadScope) is not counted: a held one is for reads without,
        /// a block's apply among them, and the same code may not fail there.
        /// </summary>
        internal static bool DecompileFailureSettled(string key, long? readAt = null)
        {
            if (VerifiedXCore.Trillium.ContractReadScope.IsOpen) return false;
            var now = DecompileClockMs();
            return _decompileFailures.AddOrUpdate(key, _ => (1, now, readAt),
                (_, held) => now - held.LastAtMs > DecompileFailureHoldMs || held.ReadAt != readAt ? (1, now, readAt) : (held.Count + 1, now, readAt)).Count >= 3;
        }

        /// <summary>
        /// Holds a failure met three times in a row at once, as <see cref="DecompileFailureSettled"/> does on the third, whatever scope is
        /// open: for a caller whose key tells apart who reads.
        /// </summary>
        internal static void HoldDecompileFailure(string key) => _decompileFailures[key] = (3, DecompileClockMs(), null);

        /// <summary>
        /// Whether a failure settled by <see cref="DecompileFailureSettled"/> is still held: answered without decompiling again.
        /// A failure settled at a height is held only while the code would be handed that height again (<paramref name="heightNow"/>).
        /// </summary>
        internal static bool DecompileFailureHeld(string key, long? heightNow = null) =>
            _decompileFailures.TryGetValue(key, out var held) && held.Count >= 3 && DecompileClockMs() - held.LastAtMs <= DecompileFailureHoldMs
            && (held.ReadAt == null || held.ReadAt == heightNow);

        /// <summary>Whether <see cref="VBTCChainView.FromState(SmartContractStateTrei?)"/> answers for the contract with a failure that is held, and runs nothing.</summary>
        internal static bool VaultFailureHeld(SmartContractHeader contract)
        {
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(contract.ContractData ?? "")));
            return DecompileFailureHeld(FailureKey("v2", contract.SmartContractUID, digest)) || DecompileFailureHeld(FailureKey("view", contract.SmartContractUID, digest));
        }

        /// <summary>The code decompiled: failures before it were passing ones and count no more.</summary>
        internal static void DecompileSucceeded(string key) => _decompileFailures.TryRemove(key, out _);

        /// <summary>
        /// A decompile that failed for a reason of this node, not of the code: its disk, or what was told as such a fault already
        /// (NodeStateFaultException: the code's text could not be read, or the memory to run it was not there). (A runner that is reset creates and
        /// deletes its submissions folder, and two at once race on it: access denied, wrapped by the meta-command's reflection
        /// call. A read makes a new one instead.) Passed on rather than answered "not a vault", which left a vault created
        /// in a block unwatched on this node alone, silently: in a block's apply the step fails and the block is flagged
        /// (StateData.NoteApplyStepFailed); in validation the block is not taken now and is asked again. Code that fails on
        /// every node (bad encoding, an interpreter error, running out of memory where no limit bounds what it takes:
        /// LedgerIntegrityRules.RunFaultIsThisNodes) is still answered "not a vault": flagging it let one cheap transaction
        /// mark every node's state failed (round 32).
        /// </summary>
        internal static bool DecompileFaultIsNodeLocal(Exception? ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
                if ((e is System.IO.IOException && e is not System.IO.EndOfStreamException) || e is UnauthorizedAccessException || e is NodeStateFaultException)
                    return true;
            return false;
        }

        /// <summary>
        /// Whether this wallet keeps a vBTC V2 vault record it already has (the backfill's clean-up): unless the chain settles that
        /// the contract is no vault (<see cref="IsVbtcV2Contract"/>). A body whose code the chain does not take as a vault's (it
        /// reads the clock, say) is an ordinary contract, and a record of it would only take this node's disk and scans. A read
        /// that fails keeps the record. A new record is made only by <see cref="WalletMayCreateVaultRecord(string?, string?)"/>.
        /// </summary>
        public static bool WalletKeepsVaultRecord(string? scUID) =>
            !string.IsNullOrEmpty(scUID) && WalletKeepsVaultRecord(scUID, SmartContractStateTrei.GetSmartContractHeader(scUID)?.ContractData);

        /// <summary>
        /// Whether this wallet may create a vBTC V2 vault record for a contract: only on the definite answer that the chain reads it
        /// as a vault (<see cref="IsVbtcV2Contract"/>), within a read budget of the wallet's own. A read that fails, or code whose
        /// text could not be read, creates nothing: a later backfill adds the record once the code reads. An existing record is
        /// judged by <see cref="WalletKeepsVaultRecord(string?, string?)"/>, which keeps it on a failed read.
        /// </summary>
        public static bool WalletMayCreateVaultRecord(string? scUID) =>
            !string.IsNullOrEmpty(scUID) && WalletMayCreateVaultRecord(scUID, SmartContractStateTrei.GetSmartContractHeader(scUID)?.ContractData);

        /// <summary><see cref="WalletMayCreateVaultRecord(string?)"/> for a contract whose stored code the caller has.</summary>
        public static bool WalletMayCreateVaultRecord(string? scUID, string? contractData) => ChainVaultForRecord(scUID, contractData) != null;

        /// <summary>
        /// The vault a wallet record is filled from: the chain's own code for <paramref name="scUID"/>, read within the wallet's
        /// budget, when the chain reads it as a vault (<see cref="WalletMayCreateVaultRecord(string?, string?)"/>) and it names
        /// that id; null otherwise. Never the wallet's own copy, which can be of another contract whose code gave this id.
        /// </summary>
        public static SmartContractMain? ChainVaultForRecord(string? scUID) =>
            string.IsNullOrEmpty(scUID) ? null : ChainVaultForRecord(scUID, SmartContractStateTrei.GetSmartContractHeader(scUID)?.ContractData);

        /// <summary><see cref="ChainVaultForRecord(string?)"/> for a contract whose stored code (the chain's) the caller has.</summary>
        public static SmartContractMain? ChainVaultForRecord(string? scUID, string? contractData)
        {
            if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(contractData)) return null;
            try
            {
                using var scope = VerifiedXCore.Trillium.ContractReadScope.IsOpen ? null : VerifiedXCore.Trillium.ContractReadScope.Begin(RuleHeight, VerifiedXCore.Trillium.ContractReadScope.ForItself);
                if (!IsVbtcV2Contract(new SmartContractStateTrei { SmartContractUID = scUID, ContractData = contractData })) return null;
                var vault = SmartContractMain.ReadStored(scUID, contractData);
                return vault != null && string.Equals(vault.SmartContractUID, scUID, StringComparison.Ordinal)
                    && vault.Features?.Exists(f => f != null && f.FeatureName == FeatureName.TokenizationV2) == true ? vault : null;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not tell whether contract {scUID} is a vault; no wallet record is made for it now: {ex.Message}",
                    "VBTCService.WalletMayCreateVaultRecord()");
                return null;
            }
        }

        /// <summary><see cref="WalletKeepsVaultRecord(string?)"/> for a contract whose stored code the caller has.</summary>
        public static bool WalletKeepsVaultRecord(string? scUID, string? contractData)
        {
            if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(contractData)) return false;
            try
            {
                // The wallet's own read is held to a budget of its own, as a restore's is (AccountData.ReadForRestore); one the
                // budget stops is kept as a failed read, below.
                using var scope = VerifiedXCore.Trillium.ContractReadScope.IsOpen ? null : VerifiedXCore.Trillium.ContractReadScope.Begin(RuleHeight, VerifiedXCore.Trillium.ContractReadScope.ForItself);
                if (IsVbtcV2Contract(new SmartContractStateTrei { SmartContractUID = scUID, ContractData = contractData })) return true;
                // "Not a vault" is taken only as a settled answer: one the check keeps. A read that failed (whatever the reason,
                // running out of memory included) answers no without keeping it, and the record stays until it reads.
                if (NotAVaultSettled(scUID, contractData)) return false;
                ErrorLogUtility.LogError($"Could not read whether contract {scUID} is a vault; its wallet record is kept.", "VBTCService.WalletKeepsVaultRecord()");
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Could not tell whether contract {scUID} is a vault; its wallet record is kept: {ex.Message}",
                    "VBTCService.WalletKeepsVaultRecord()");
                return true;
            }
        }

        /// <summary>
        /// Whether the backfill may remove a vault record whose contract the chain does not read as a vault: only when that
        /// answer comes of what the code is (not of a read of its text that failed, which a fault of this node can cause), and
        /// the record holds nothing this node alone has (withdrawal history or an open withdrawal, the FROST package, the
        /// creating transaction), which nothing could bring back.
        /// </summary>
        /// <summary>Tests only: runs between reading a local vault and writing fields from that read.</summary>
        internal static Action<string>? BeforeRecordWriteForTests;

        /// <summary>What a vault read from its code (SmartContractMain.GenerateSmartContractInMemory) says of itself; the read makes it as this class.</summary>
        internal static TokenizationV2Feature? VaultFeature(SmartContractMain vault) =>
            vault.Features?.FirstOrDefault(f => f != null && f.FeatureName == FeatureName.TokenizationV2)?.FeatureFeatures as TokenizationV2Feature;

        /// <summary>
        /// Whether a wallet record says what the chain's vault says of itself, both in the form a record keeps them: its deposit
        /// address, validators (each once), key, threshold, S3C setting and linked contract, and no proof.
        /// </summary>
        private static bool RecordMatchesVault(VBTCContractV2 record, SmartContractMain vault)
        {
            var tknz = VaultFeature(vault);
            return tknz != null
                // As sets: every reader takes the names as a set (the signers' identifiers come from the sorted list), and a record
                // written from the vault itself, or of a vault this node made, may hold them in another order.
                && FROST.FrostDkgAttestation.Canonical(VBTCContractV2.RecordedValidators(record.ValidatorAddressesSnapshot))
                    .SequenceEqual(FROST.FrostDkgAttestation.Canonical(VBTCContractV2.RecordedValidators(tknz.ValidatorAddressesSnapshot)), StringComparer.Ordinal)
                && record.RequiredThreshold == tknz.RequiredThreshold
                && record.ProofBlockHeight == tknz.ProofBlockHeight
                && string.Equals(record.DepositAddress, VBTCContractV2.RecordedText(tknz.DepositAddress), StringComparison.Ordinal)
                && string.Equals(record.FrostGroupPublicKey, VBTCContractV2.RecordedText(tknz.FrostGroupPublicKey), StringComparison.Ordinal)
                && string.IsNullOrEmpty(record.DKGProof) // a record keeps none (VBTCContractV2.RecordedValidators)
                && record.IsS3C == tknz.IsS3C
                && string.Equals(record.LinkedContractUID ?? "", VBTCContractV2.RecordedLinkedId(tknz.LinkedContractUID) ?? "", StringComparison.Ordinal);
        }

        private static bool RecordMayBeRemoved(VBTCContractV2? record, string contractData)
        {
            if (record == null) return false;
            if (LedgerIntegrityRules.NotTimelessBecause(contractData) == LedgerIntegrityRules.CannotBeRead) return false;
            return (record.WithdrawalHistory == null || record.WithdrawalHistory.Count == 0)
                && record.WithdrawalStatus == VBTCWithdrawalStatus.None
                && record.ActiveWithdrawalRequestHash == null && record.ActiveWithdrawalAmount == null && record.WithdrawalRequestBlock == null
                && string.IsNullOrEmpty(record.ActiveWithdrawalBTCDestination)
                && string.IsNullOrEmpty(record.FrostPubkeyPackage)
                && string.IsNullOrEmpty(record.CreateTxHash);
        }

        /// <summary>Whether <see cref="IsVbtcV2Contract"/> keeps the answer "not a vault" for this contract's code under the rule it reads by now.</summary>
        private static bool NotAVaultSettled(string scUID, string contractData) =>
            // Not when the answer came of a read of the text that failed (LedgerIntegrityRules.CannotBeRead): that says nothing of
            // what the code is, and may come of a fault of this node.
            LedgerIntegrityRules.NotTimelessBecause(contractData) != LedgerIntegrityRules.CannotBeRead
            && _vbtcV2ContractCache.TryGetValue((scUID, ReadIsRunLimited), out var kept) && !kept.IsV2 && kept.Plain == RuleHeight >= Globals.PathAuditRulesHeight
            && kept.DataDigest == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(contractData)));

        /// <summary>The same check from a contract's header (it reads only the UID and the code).</summary>
        public static bool IsVbtcV2ContractHeader(SmartContractHeader? header) => header != null && IsVbtcV2Contract(header.CodeOnly());

        /// <summary>The same check from a contract's header (it reads only the UID and the code).</summary>
        public static bool IsVbtcV1ContractHeader(SmartContractHeader? header) => header != null && IsVbtcV1Contract(header.CodeOnly());

        /// <summary>
        /// From <see cref="Globals.ContractTextReadCountHeight"/> a vault the chain watches is known without its code being read: it was
        /// read as one when its creation was applied, with the TokenizationV2 feature and no other, and neither its code nor the contract
        /// goes away (LedgerIntegrityRules.VaultCodeUnchanged, VaultNotBurned). Outside a block it is known so at every height: what a
        /// transaction or this node asks of it does not wait on a read that its code may be too much for.
        /// </summary>
        internal static bool IsKnownVault(string? scUID, long height) =>
            (height >= Globals.ContractTextReadCountHeight || !VerifiedXCore.Trillium.ContractReadScope.InBlock) && Attestation.BtcAttestBalance.IsAttestedVault(scUID);

        /// <summary>
        /// The height of the block whose apply found this contract to be a vault for the chain to watch, by the key it was made with; null
        /// for a contract the chain does not watch (as BtcAttestBalance.IsAttestedVault).
        /// </summary>
        internal static long? WatchedSince(string? scUID) =>
            string.IsNullOrEmpty(scUID) || DbContext.DB_BtcAttest == null ? null
                : Attestation.VaultKeyCheckReads.FirstKey(scUID)?.CreatedAtVfxHeight;

        /// <summary>
        /// Whether a transaction is being judged within a read budget in a block below <see cref="Globals.ContractTextReadCountHeight"/>. There
        /// that read says whether a contract is a vault, a watched one too, and what <see cref="VaultFactsOf"/> gives of it, as it did on every
        /// node that judged it so.
        /// </summary>
        internal static bool JudgedBelowTheTextCount => VerifiedXCore.Trillium.ContractReadScope.IsOpen && !VerifiedXCore.Trillium.ContractReadBudget.Holds;

        /// <summary>
        /// Code whose V2 check was stopped, by digest, in a read this node made for itself (ContractReadScope.ReadsForItself): no vault to
        /// this node, and not read for that again, however many lists it is in. Never taken by a judgement or an apply.
        /// </summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<string, bool> _overReadLimits = new(4_096, StringComparer.Ordinal);

        public static bool IsVbtcV2Contract(SmartContractStateTrei? scState) => IsVbtcV2Contract(scState, out _);

        /// <summary><see cref="IsVbtcV2Contract(SmartContractStateTrei?)"/>. <paramref name="failed"/>: the answer is a read that failed, which a later one may not.</summary>
        internal static bool IsVbtcV2Contract(SmartContractStateTrei? scState, out bool failed) => IsVbtcV2Contract(scState, out failed, out _);

        /// <summary>
        /// <see cref="IsVbtcV2Contract(SmartContractStateTrei?, out bool)"/>. <paramref name="mayPass"/>: it failed, and maybe for a reason of this node
        /// (its memory; a held failure does not say of what), so that says nothing of the code. Otherwise a failure is the code's own.
        /// </summary>
        internal static bool IsVbtcV2Contract(SmartContractStateTrei? scState, out bool failed, out bool mayPass)
        {
            failed = mayPass = false;
            if (scState == null || string.IsNullOrEmpty(scState.SmartContractUID) || string.IsNullOrEmpty(scState.ContractData))
                return false;
            if (IsKnownVault(scState.SmartContractUID, RuleHeight)) return true;

            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(scState.ContractData)));
            var plain = RuleHeight >= Globals.PathAuditRulesHeight;
            // While a transaction is judged under the read budget the code is read within it: an answer read without one,
            // and a held failure, are not taken (a read the budget stops refuses the transaction on every node).
            var budgeted = VerifiedXCore.Trillium.ContractReadScope.IsOpen;
            var runLimited = ReadIsRunLimited;
            var failureKey = FailureKey("v2", scState.SmartContractUID, digest);
            if (_vbtcV2ContractCache.TryGetValue((scState.SmartContractUID, runLimited), out var cached) && cached.DataDigest == digest && cached.Plain == plain
                && (cached.Budgeted || !budgeted) && !(cached.PastLimit && !JudgedBelowTheTextCount))
                return cached.IsV2;
            // From Globals.StoredReadOncePerBlockHeight a body is read once in a block for this check too, whichever contract
            // names it: a later check there takes the first answer (a failure's too, which is not cached), and runs nothing.
            var checkKey = V2CheckKey(plain, digest);
            var onceKey = VerifiedXCore.Services.LedgerIntegrityRules.StoredReadOnce() ? checkKey : null;
            if (onceKey != null && VerifiedXCore.Trillium.ContractReadWork.TryAnswered(onceKey, out var answered) && answered is bool knownV2)
                return knownV2;
            // At admission a failure is this judgement's answer to its end, so no later rule reads the code again.
            if (VerifiedXCore.Trillium.ContractReadWork.CheckFailed(checkKey))
                return false;
            var forItself = VerifiedXCore.Trillium.ContractReadScope.ReadsForItself;
            if (forItself && _overReadLimits.TryGet(checkKey, out _))
                return false;

            bool isV2;
            SmartContractMain? scMain;
            VerifiedXCore.Trillium.ContractReadUnits units;
            var heightBefore = VerifiedXCore.Services.ContractClock.HeightNow();
            var mark = VerifiedXCore.Services.ContractClock.HeightMark;
            try
            {
                // Under the rule the text is judged first, and code that is not timeless is not run at all: what it
                // answers once it may not answer again (a per-process table, the clock), and the answer is cached.
                if (plain && !VerifiedXCore.Services.LedgerIntegrityRules.ContractCodeIsTimeless(scState.ContractData, out var fault))
                {
                    if (fault == null) _vbtcV2ContractCache[(scState.SmartContractUID, runLimited)] = (digest, plain, true, false, false);
                    failed = mayPass = fault != null;
                    return false;
                }
                if (!budgeted && DecompileFailureHeld(failureKey))
                {
                    failed = mayPass = true;
                    return false; // a settled failure, until its hold lapses
                }
                scMain = SmartContractMain.GenerateSmartContractInMemory(scState.ContractData, out units);
                isV2 = scMain?.Features?.Any(f => f != null && f.FeatureName == FeatureName.TokenizationV2) == true;
                if (isV2 && plain)
                    isV2 = VerifiedXCore.Services.LedgerIntegrityRules.VaultCodeIsPlain(scMain);
            }
            catch (VerifiedXCore.Trillium.ContractReadLimitException) when (forItself)
            {
                _overReadLimits.Set(checkKey, true);
                return false;
            }
            catch (Exception ex) when (!DecompileFaultIsNodeLocal(ex) && ex is not VerifiedXCore.Trillium.ContractReadLimitException)
            {
                ErrorLogUtility.LogError($"IsVbtcV2Contract: contract {scState.SmartContractUID} could not be decompiled: {ex.Message}",
                    "VBTCService.IsVbtcV2Contract()");
                DecompileFailureSettled(failureKey);
                if (onceKey != null) VerifiedXCore.Trillium.ContractReadWork.NoteFirstRead(onceKey, 0, false);
                VerifiedXCore.Trillium.ContractReadWork.NoteCheckFailed(checkKey);
                failed = true;
                mayPass = VerifiedXCore.Services.LedgerIntegrityRules.TextFaultIsThisNodes(ex, scState.ContractData);
                return false; // not cached: asked again next time, or once a settled failure's hold lapses
            }

            DecompileSucceeded(failureKey);
            _vbtcV2ContractCache[(scState.SmartContractUID, runLimited)] = (digest, plain, budgeted, isV2, units.PastLimit);
            if (isV2 && plain) KeepVaultFacts(digest, budgeted, runLimited, scMain);
            // The same read answers the V1 check, which counts it where it takes the answer: the code is not run again for that.
            if (plain && budgeted) KeepV1Answer(scState.SmartContractUID, digest, mark, heightBefore, budgeted, runLimited, DeclaresVbtcV1(scMain), units);
            if (onceKey != null) VerifiedXCore.Trillium.ContractReadWork.NoteFirstRead(onceKey, 0, isV2);
            return isV2;
        }

        /// <summary>The key a V2 check of the code with this digest is kept under, in a block or a judgement at admission.</summary>
        private static string V2CheckKey(bool plain, string digest) => $"v2|{plain}|{digest}";

        /// <summary>Whether <see cref="IsVbtcV2Contract"/> has an answer for the contract that it can give on this flow without running its code.</summary>
        internal static bool VaultAnswerKept(SmartContractHeader header)
        {
            if (IsKnownVault(header.SmartContractUID, RuleHeight)) return true;
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(header.ContractData)));
            var plain = RuleHeight >= Globals.PathAuditRulesHeight;
            return (_vbtcV2ContractCache.TryGetValue((header.SmartContractUID, ReadIsRunLimited), out var kept) && kept.Plain == plain && kept.DataDigest == digest
                    && (kept.Budgeted || !VerifiedXCore.Trillium.ContractReadScope.IsOpen)
                    && !(kept.PastLimit && !JudgedBelowTheTextCount))
                || VerifiedXCore.Trillium.ContractReadWork.CheckFailed(V2CheckKey(plain, digest));
        }

        /// <summary>
        /// What a vault's code says of the vault, from the read that found it to be one. Holders: each named once, in the order
        /// the code first names it. Every reader of them asks only whether there are any and who is among them
        /// (<see cref="ResolveContractSnapshot"/>), which a name given again does not change.
        /// HoldersLeftOut: kept without its holders, too many to keep (<see cref="MaxKeptVaultFactsBytes"/>); Holders is then null, and
        /// only a reader of them (<see cref="VaultFactsOf"/> with withHolders) reads the code again for them.
        /// </summary>
        private sealed record VaultFacts(bool Budgeted, bool IsS3C, string? DepositAddress, string[]? Holders, bool HoldersLeftOut = false);

        /// <summary>
        /// The most bytes of vault facts one generation of <see cref="_vaultFacts"/> holds (both together: twice this). Facts
        /// that alone weigh more than <see cref="MaxKeptVaultFactsBytes"/> are kept without their holders, which are read again when asked.
        /// </summary>
        internal const long VaultFactsBytesPerGeneration = 16L * 1024 * 1024;

        /// <summary>
        /// The most a vault's facts weigh and are kept (<see cref="VaultFactsBytes"/>): its key ceremony's most holders
        /// (FrostDkgAttestation.MaxParticipants), each named in up to 64 characters, and a deposit address of up to 256.
        /// A vault created under the ceremony rules (FrostDkgAttestation.Validate) never weighs more.
        /// </summary>
        internal const long MaxKeptVaultFactsBytes = FactsOverheadBytes + StringOverheadBytes + 2 * 256 + VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants * (HolderOverheadBytes + 2 * 64);

        private const long FactsOverheadBytes = 64, StringOverheadBytes = 32, HolderOverheadBytes = 8 + StringOverheadBytes;

        /// <summary>About what the facts take in memory: each text's characters (two bytes each) and its object, and a holder's place in the list.</summary>
        internal static long VaultFactsBytes(string? depositAddress, IReadOnlyCollection<string?>? holders) =>
            FactsOverheadBytes + StringOverheadBytes + 2L * (depositAddress?.Length ?? 0)
            + (holders == null ? 0 : holders.Sum(h => HolderOverheadBytes + 2L * (h?.Length ?? 0)));

        /// <summary>
        /// The facts of vaults read before, by the digest of their code and whether its runs had limits, as for the V2 cache: a vault's code is plain (LedgerIntegrityRules.VaultCodeIsPlain),
        /// so it says the same every time, and one lock, vote or transfer after another does not run it again to be told.
        /// Bounded in bytes as well as in entries.
        /// </summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<(string Digest, bool RunLimited), VaultFacts> _vaultFacts =
            new(1_024, VaultFactsBytesPerGeneration, f => VaultFactsBytes(f.DepositAddress, f.Holders) is var bytes && bytes <= MaxKeptVaultFactsBytes ? bytes : long.MaxValue);

        /// <summary>Tests only: how many vault facts are kept, and what they weigh.</summary>
        internal static (int Entries, long Bytes) KeptVaultFactsForTests()
        {
            var kept = _vaultFacts.ValuesForTests();
            return (kept.Count, kept.Sum(f => VaultFactsBytes(f.DepositAddress, f.Holders)));
        }

        /// <summary>Tests only: the bytes a generation of the table holds at most (<see cref="VaultFactsBytesPerGeneration"/>).</summary>
        internal static long VaultFactsWeightPerGenerationForTests
        {
            get => _vaultFacts.WeightPerGeneration;
            set => _vaultFacts.WeightPerGeneration = value;
        }

        /// <summary>Tests only: forgets every vault's kept facts, as a start does.</summary>
        internal static void ForgetVaultFactsForTests() => _vaultFacts.Clear();

        private static VaultFacts? KeepVaultFacts(string digest, bool budgeted, bool runLimited, SmartContractMain? scMain)
        {
            if (scMain?.Features?.FirstOrDefault(f => f != null && f.FeatureName == FeatureName.TokenizationV2)?.FeatureFeatures is not TokenizationV2Feature feature)
                return null;
            var facts = new VaultFacts(budgeted, feature.IsS3C, feature.DepositAddress, feature.ValidatorAddressesSnapshot?.Distinct(StringComparer.Ordinal).ToArray());
            // Too heavy to keep whole: kept without its holders, which only a reader of them reads again.
            _vaultFacts.Set((digest, runLimited), VaultFactsBytes(facts.DepositAddress, facts.Holders) > MaxKeptVaultFactsBytes ? facts with { Holders = null, HoldersLeftOut = true } : facts);
            return facts;
        }

        /// <summary>
        /// What the code of a vault with plain code says of it, its code run only when that is not kept (taken by the V2 cache's
        /// own terms); null for any other contract, whose code a caller reads for itself as before. Of a vault the chain watches it is what
        /// the apply of its creation read (<see cref="VBTCChainView.FromState"/>), but where a judgement goes by its own read
        /// (<see cref="JudgedBelowTheTextCount"/>).
        /// </summary>
        private static VaultFacts? VaultFactsOf(SmartContractStateTrei scState, bool withHolders = false)
        {
            if (RuleHeight < Globals.PathAuditRulesHeight || !IsVbtcV2Contract(scState)) return null;
            if (!JudgedBelowTheTextCount && Attestation.BtcAttestBalance.IsAttestedVault(scState.SmartContractUID))
                // Code that is no vault's names nobody who signs for it: nothing is bridged from it, as from an S3C vault. Code this node could not
                // run now (its memory) is not taken for that: a valid lock is not refused for it.
                return VBTCChainView.FromState(scState, out _, out var read)?.Feature is { } made
                    ? new VaultFacts(false, made.IsS3C, made.DepositAddress, made.ValidatorAddressesSnapshot?.Distinct(StringComparer.Ordinal).ToArray())
                    : new VaultFacts(false, read, null, null);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(scState.ContractData)));
            var known = IsKnownVault(scState.SmartContractUID, RuleHeight);
            var (budgeted, runLimited) = (VerifiedXCore.Trillium.ContractReadScope.IsOpen, ReadIsRunLimited);
            if (_vaultFacts.TryGet((digest, runLimited), out var kept) && (known || kept.Budgeted || !budgeted) && !(withHolders && kept.HoldersLeftOut)) return kept;
            return KeepVaultFacts(digest, budgeted && !known, runLimited, SmartContractMain.ReadStored(scState));
        }

        // ReadAt: the chain height the code was handed when it answered (an evolving contract), or null when it was handed
        // none. An answer read at one height is not the answer at another: a block is judged at the block before it, a
        // transaction outside a block at this node's tip.
        // The key, Budgeted: as for the V2 cache. Units.PastLimit too, but that only judgements ask this check, so a block below
        // Globals.ContractTextReadCountHeight takes such an answer.
        // Units: what the read spent, counted again when the answer is taken from here (LedgerIntegrityRules.CountStoredRead,
        // from Globals.StoredBodyReadCountHeight), so a node that kept the answer sums a block as one that reads it.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Uid, bool RunLimited), (string DataDigest, long? ReadAt, bool Budgeted, bool IsV1, VerifiedXCore.Trillium.ContractReadUnits Units)> _vbtcV1ContractCache = new();

        /// <summary>
        /// NEW-28: a legacy V1 vBTC (arbiter tokenization) contract - the code stored in the state trei declares the
        /// Tokenization feature and not TokenizationV2 (a V2 vault is never treated as V1). Same reading as
        /// <see cref="IsVbtcV2Contract"/>; missing or undecompilable contract data is not a V1 contract.
        /// </summary>
        public static bool IsVbtcV1Contract(SmartContractStateTrei? scState) => IsVbtcV1Contract(scState, out _, out _);

        /// <summary>
        /// <see cref="IsVbtcV1Contract(SmartContractStateTrei?)"/>. <paramref name="failed"/>: the answer is a read that failed, which a later one may not,
        /// one a limit of this node's own reads stopped too. <paramref name="mayPass"/>: as for V2.
        /// </summary>
        internal static bool IsVbtcV1Contract(SmartContractStateTrei? scState, out bool failed, out bool mayPass)
        {
            failed = mayPass = false;
            if (scState == null || string.IsNullOrEmpty(scState.SmartContractUID) || string.IsNullOrEmpty(scState.ContractData))
                return false;

            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(scState.ContractData)));
            // The same reading as a vault's from Globals.PathAuditRulesHeight: code that is not timeless is never a V1
            // contract, and is not run to ask. (Not cached under the rule: the cache has no place for which rule answered.)
            if (RuleHeight >= Globals.PathAuditRulesHeight && !VerifiedXCore.Services.LedgerIntegrityRules.ContractCodeIsTimeless(scState.ContractData, out var fault, digest))
            {
                failed = mayPass = fault != null;
                VerifiedXCore.Services.LedgerIntegrityRules.CountParsedOnly(scState.ContractData, digest);
                return false;
            }
            var budgeted = VerifiedXCore.Trillium.ContractReadScope.IsOpen; // as for V2
            var runLimited = ReadIsRunLimited;
            var failureKey = FailureKey("v1", scState.SmartContractUID, digest);
            // From Globals.StoredReadOncePerBlockHeight a timeless body is read once in a block, whichever contract names it: a
            // later check there takes the answer the first gave (a failure's too), and runs and counts nothing.
            var onceKey = RuleHeight >= Globals.PathAuditRulesHeight ? VerifiedXCore.Services.LedgerIntegrityRules.V1ReadKey(digest) : null;
            if (onceKey != null && VerifiedXCore.Services.LedgerIntegrityRules.StoredReadOnce()
                && VerifiedXCore.Trillium.ContractReadWork.TryAnswered(onceKey, out var answered) && answered is bool knownV1)
                return knownV1;
            if (_vbtcV1ContractCache.TryGetValue((scState.SmartContractUID, runLimited), out var cached) && cached.DataDigest == digest
                && (cached.ReadAt == null || cached.ReadAt == VerifiedXCore.Services.ContractClock.HeightNow())
                && (cached.Budgeted || !budgeted) && !(cached.Units.PastLimit && VerifiedXCore.Trillium.ContractReadBudget.Holds))
            {
                VerifiedXCore.Services.LedgerIntegrityRules.CountStoredRead(cached.Units, onceKey, cached.IsV1);
                return cached.IsV1;
            }

            var heightBefore = VerifiedXCore.Services.ContractClock.HeightNow();
            // A settled failure is held for the height the code failed at (or every height, when it was handed none): the
            // answer at another height is the code's own there.
            if (!budgeted && DecompileFailureHeld(failureKey, heightBefore))
            {
                failed = mayPass = true;
                return false; // a settled failure, until its hold lapses
            }
            var mark = VerifiedXCore.Services.ContractClock.HeightMark;
            bool isV1;
            VerifiedXCore.Trillium.ContractReadUnits units = default;
            // The stored body this reads counts toward the block's read work (from Globals.StoredBodyReadCountHeight), as the
            // rewrite rules' and a sale completion's reads do: each read had a budget, but nothing bounded a block of them.
            var forItself = VerifiedXCore.Trillium.ContractReadScope.ReadsForItself;
            try { isV1 = DeclaresVbtcV1(SmartContractMain.GenerateSmartContractInMemory(scState.ContractData, out units)); }
            catch (VerifiedXCore.Trillium.ContractReadLimitException) when (forItself)
            {
                failed = true;
                return false; // as for V2
            }
            catch (Exception ex) when (!DecompileFaultIsNodeLocal(ex) && ex is not VerifiedXCore.Trillium.ContractReadLimitException) // a fault of this node's disk is passed on, as for V2
            {
                // Counted only when it was read at one height, as an answer is kept (below).
                var failedAt = VerifiedXCore.Services.ContractClock.HeightHandedSince(mark);
                if (failedAt == null || (failedAt == heightBefore && VerifiedXCore.Services.ContractClock.HeightNow() == heightBefore))
                    DecompileFailureSettled(failureKey, failedAt);
                VerifiedXCore.Services.LedgerIntegrityRules.CountStoredRead(units, onceKey, false); // the work a failed read spent counts too
                failed = true;
                mayPass = VerifiedXCore.Services.LedgerIntegrityRules.TextFaultIsThisNodes(ex, scState.ContractData);
                return false; // not cached: asked again next time, or once a settled failure's hold lapses
            }
            DecompileSucceeded(failureKey);
            VerifiedXCore.Services.LedgerIntegrityRules.CountStoredRead(units, onceKey, isV1);

            KeepV1Answer(scState.SmartContractUID, digest, mark, heightBefore, budgeted, runLimited, isV1, units);
            return isV1;
        }

        /// <summary>Keeps what a read begun at <paramref name="mark"/> and <paramref name="heightBefore"/> says of the V1 check, when it was read at one height: outside a block the tip can move while the code runs.</summary>
        private static void KeepV1Answer(string scUID, string digest, long mark, long heightBefore, bool budgeted, bool runLimited, bool isV1, VerifiedXCore.Trillium.ContractReadUnits units)
        {
            var readAt = VerifiedXCore.Services.ContractClock.HeightHandedSince(mark);
            if (readAt == null || (readAt == heightBefore && VerifiedXCore.Services.ContractClock.HeightNow() == heightBefore))
                _vbtcV1ContractCache[(scUID, runLimited)] = (digest, readAt, budgeted, isV1, units);
        }

        /// <summary>NEW-28: the decompiled contract carries the V1 Tokenization feature and no TokenizationV2 feature.</summary>
        public static bool DeclaresVbtcV1(SmartContractMain? scMain) =>
            scMain?.Features?.Any(f => f != null && f.FeatureName == FeatureName.Tokenization) == true
            && scMain.Features.Any(f => f != null && f.FeatureName == FeatureName.TokenizationV2) == false;

        /// <summary>
        /// Spendable transparent vBTC for <paramref name="fromAddress"/> on contract <paramref name="scUid"/>:
        /// owner = BTC deposit balance + tokenization ledger; non-owner = ledger only (matches <see cref="TransferVBTC"/>).
        /// </summary>
        /// <summary>
        /// Owner ledger component for transparent vBTC balance math:
        /// SUM of ALL tokenization ledger rows involving the owner (so transfer debits and bridge
        /// locks stay debited — the BTC never left the deposit address for those), PLUS an add-back
        /// of completed withdrawal amounts, whose burn rows are already reflected in the ElectrumX
        /// deposit balance and would otherwise be double-counted.
        /// Owner available = ElectrumX deposit balance + this value.
        /// </summary>
        /// <param name="feesFromHeight">The block the sweep-fee rule is judged at, when <paramref name="currentHeight"/> is not one
        /// (a caller that reads the ledger as of every height).</param>
        public static decimal GetOwnerLedgerBalance(SmartContractStateTrei scState, string ownerAddress, long currentHeight, long? feesFromHeight = null)
        {
            decimal ledgerBalance = 0M;
            ledgerBalance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scState, ownerAddress);

            // From VaultFiguresHeight a watched vault's completed withdrawals are one total kept in state, not every completed
            // request the vault ever had (read on every owner figure, and so on every retry of every waiting request).
            ledgerBalance += Attestation.VaultFigures.CompletedBtc(scState.SmartContractUID, currentHeight)
                             ?? VBTCWithdrawalRequest.GetCompletedWithdrawalAmount(ownerAddress, scState.SmartContractUID, currentHeight);

            // Ex-owner correction (tester MTI#9), same activation as the all-requesters add-back above. That add-back makes
            // the owner's figure equal to "deposit minus what every other address holds on the ledger", and it assumes no
            // other address holds less than zero - true for holders, whose spends are checked against their rows. It is not
            // true for a former owner: the debits it made while it owned the vault (transfers out, withdrawals) stay on its
            // address when ownership moves, so its rows sum below zero and the new owner was credited with them - e.g. a
            // former owner's 0.0055 withdrawal counted as the new owner's spendable vBTC, and a transfer of it was admitted.
            // Such an address holds nothing (it cannot spend either: its own balance is that same negative sum), so it counts
            // as zero. Every spendable figure on the contract then adds up to the deposit. Block validation trusts the
            // producer for owner debits, so this changes what nodes admit and report, not which blocks are valid.
            if (currentHeight >= Globals.V2WithdrawalOwnerAddBackFixHeight)
                ledgerBalance += NegativeNonOwnerPositions(scState, ownerAddress);

            // A vault the chain watches: Bitcoin it paid out for bridge exits is added back, as a completed withdrawal
            // is. The vBTC behind an exit was debited when it was locked for the bridge. So is the Bitcoin fee of a
            // release, which its requester paid out of its refund.
            if (Attestation.BtcAttestBalance.IsAttestedVault(scState.SmartContractUID))
            {
                ledgerBalance += Attestation.BtcAttestBalance.OwnerAddBackBtc(scState.SmartContractUID);
                // From Globals.VaultFeesBookedHeight, less the fees the vault's sweeps will pay (BtcWithdrawals.SweepFeesAhead): they
                // fall on the owner's figure, so the owner cannot spend them first. Here, where every owner debit's check reads.
                if ((feesFromHeight ?? currentHeight) >= Globals.VaultFeesBookedHeight)
                    ledgerBalance -= Attestation.BtcWithdrawals.SweepFeesAhead(scState.SmartContractUID, null, feesFromHeight ?? currentHeight) / Attestation.BtcAttestBalance.SatsPerBtc;
            }

            return ledgerBalance;
        }

        /// <summary>
        /// The owner's spendable vBTC on a vault whose Bitcoin is attested: the attested coins plus the owner ledger
        /// (docs/PLAN-vBTC-Bitcoin-Attestation.md, 4.2). Read from state only; the same on every node.
        /// </summary>
        /// <remarks>From Globals.VaultFeesBookedHeight less the fees the vault's sweeps will pay (in <see cref="GetOwnerLedgerBalance"/>).</remarks>
        /// <param name="feesFromHeight">The block the sweep-fee rule is judged at, when <paramref name="currentHeight"/> is not one
        /// (a caller that reads the ledger as of every height).</param>
        public static decimal AttestedOwnerSpendable(SmartContractStateTrei scState, string ownerAddress, long currentHeight, long? feesFromHeight = null) =>
            Attestation.BtcAttestBalance.DepositBtc(scState.SmartContractUID) + GetOwnerLedgerBalance(scState, ownerAddress, currentHeight, feesFromHeight);

        /// <summary>
        /// The sum of the ledger positions below zero held by addresses other than <paramref name="ownerAddress"/> (a former
        /// owner's leftover owner-era debits). Each address's position is computed exactly as its own balance is: the sum
        /// of the rows it appears in. Returns zero or less.
        /// </summary>
        public static decimal NegativeNonOwnerPositions(SmartContractStateTrei scState, string ownerAddress) =>
            VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.NegativePositionsExcept(scState, ownerAddress);

        /// <summary>
        /// The address to deposit to: for a vault the chain watches, its newest key's (a re-key retires the earlier
        /// ones; their coins are swept, and once a retired key's holders leave, a deposit to it can never be moved
        /// while it still counts as the vault's Bitcoin; fifth review, round 16). Otherwise <paramref name="fallback"/>.
        /// </summary>
        public static string? CurrentDepositAddress(string? scUID, string? fallback)
        {
            if (!string.IsNullOrEmpty(scUID) && Attestation.BtcAttestBalance.IsAttestedVault(scUID)
                && Attestation.BtcAttestStore.ScriptRowForVault(scUID)?.DepositAddress is { Length: > 0 } current)
                return current;
            return fallback;
        }

        /// <summary>
        /// Deposit address for a vBTC contract: the local VBTCContractV2 record when present, else
        /// decompiled from the contract code stored in the state trei — available on ALL nodes, so
        /// owner balances resolve correctly on casters/remote nodes with no local record.
        /// </summary>
        public static string? ResolveDepositAddress(SmartContractStateTrei scState, VBTCContractV2? contract)
        {
            if (!string.IsNullOrEmpty(contract?.DepositAddress))
                return contract.DepositAddress;

            if (string.IsNullOrEmpty(scState?.ContractData))
                return null;

            try
            {
                if (VaultFactsOf(scState) is { } facts) return facts.DepositAddress;
                var scMainDecompile = SmartContractMain.ReadStored(scState);
                if (scMainDecompile?.Features != null)
                {
                    var tknzFeature = scMainDecompile.Features
                        .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                        .Select(x => x.FeatureFeatures)
                        .FirstOrDefault();

                    if (tknzFeature is TokenizationV2Feature tknz)
                        return tknz.DepositAddress;
                }
            }
            catch (Exception decompileEx)
            {
                ErrorLogUtility.LogError($"Failed to decompile contract {scState.SmartContractUID} for deposit address: {decompileEx.Message}",
                    "VBTCService.ResolveDepositAddress()");
            }
            return null;
        }

        /// <summary>
        /// A vault deposit address's balance for display: a fresh Electrum answer (saved to the local contract
        /// record), or when no server answers the last known value with Stale set. A failed lookup used to be shown,
        /// and saved, as zero.
        /// </summary>
        /// <param name="share">For a pass over vaults: its share, in which the wait for a Bitcoin server does not count.</param>
        public static async Task<(decimal Balance, bool Stale)> GetDepositBalanceForDisplay(string depositAddress, VBTCContractV2? local, string? scUID = null, VBTCChainView.PassShare? share = null)
        {
            // A vault the chain watches: what is shown is what consensus counts, the vault's attested coins. No
            // Electrum server is asked, and the figure is never stale (it is the chain's own).
            if (Attestation.BtcAttestBalance.IsAttestedVault(scUID))
            {
                var attested = Attestation.BtcAttestBalance.DepositBtc(scUID!);
                if (local != null && local.Balance != attested)
                {
                    local.Balance = attested;
                    VBTCContractV2.SaveScannedBalance(local);
                }
                return (attested, false);
            }

            var asked = DepositBalanceLookup.GetConfirmedBalanceAsync(depositAddress);
            var answer = await (share?.NotCounting(asked) ?? asked);
            if (!answer.Answered)
                return (DepositBalanceLookup.LastKnownBalance(depositAddress) ?? local?.Balance ?? 0M, true);

            if (local != null && local.Balance != answer.ConfirmedBtc)
            {
                local.Balance = answer.ConfirmedBtc;
                VBTCContractV2.SaveScannedBalance(local);
            }
            return (answer.ConfirmedBtc, false);
        }

        /// <summary>
        /// Spendable transparent vBTC. For a vault owner that includes the deposit address's confirmed BTC; when no
        /// Electrum server answers, success is false with <see cref="VbtcOwnerDeposit.UnverifiableReason"/> and the
        /// balance is the ledger alone (a lower bound). With success and that reason, there is so much in any case, and
        /// there may be more: a withdrawal may have left the vault already.
        /// </summary>
        /// <param name="share">For a pass over vaults: its share, in which the waits for a Bitcoin server do not count.</param>
        /// <param name="mayBeMore">Told how much more there may be.</param>
        /// <param name="failed">Told what ended the look-up without an answer, for a caller that takes a fault of this node otherwise than a balance of 0.</param>
        public static async Task<(bool success, decimal availableBalance, string? error)> TryGetAvailableTransparentVbtcBalance(string scUid, string fromAddress, long? blockHeight = null,
            VBTCChainView.PassShare? share = null, Action<decimal>? mayBeMore = null, Action<Exception>? failed = null)
        {
            try
            {
                var scState = SmartContractStateTrei.GetSmartContractState(scUid);
                if (scState == null)
                {
                    return (false, 0M, $"Smart contract state not found: {scUid}");
                }

                // Calculate ledger balance from tokenization TXes (consensus data, available on all nodes)
                decimal ledgerBalance = 0M;
                ledgerBalance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.ReceivedPlusSent(scState, fromAddress);

                // A vault the chain watches: owner and deposit both come from state, never from this node's wallet
                // records or from Electrum.
                if (Attestation.BtcAttestBalance.IsAttestedVault(scState.SmartContractUID))
                {
                    if (scState.OwnerAddress != fromAddress)
                        return (true, ledgerBalance, null);
                    return (true, AttestedOwnerSpendable(scState, fromAddress, blockHeight ?? NextBlockHeight), null);
                }

                // Determine owner address and deposit address.
                // Try local DB first; fall back to State Trei + in-memory decompile for remote nodes.
                string? ownerAddress = null;
                string? depositAddress = null;

                var vbtcContract = VBTCContractV2.GetContract(scUid);
                if (vbtcContract != null)
                {
                    ownerAddress = vbtcContract.OwnerAddress;
                    depositAddress = vbtcContract.DepositAddress;
                }
                else
                {
                    // Remote node fallback: owner address from State Trei, deposit address from contract code
                    ownerAddress = scState.OwnerAddress;
                    depositAddress = ResolveDepositAddress(scState, null);
                }

                bool isOwner = !string.IsNullOrEmpty(ownerAddress) && ownerAddress == fromAddress;

                if (!isOwner)
                {
                    // Non-owner: balance is purely from the tokenization ledger (works on all nodes)
                    return (true, ledgerBalance, null);
                }

                // Owner: must verify actual BTC deposit balance to prevent inflation.
                // Full ledger sum (transfer debits and bridge locks stay debited) plus an add-back
                // of completed withdrawals whose burn rows the ElectrumX balance already reflects.
                ledgerBalance = GetOwnerLedgerBalance(scState, fromAddress, blockHeight ?? NextBlockHeight);

                // The deposit address's confirmed BTC. When no Electrum server answers the caller is told so: a
                // failed lookup used to read as a zero deposit, or as the local cache, and either could be wrong.
                // The balance returned with that error is the ledger alone, a lower bound (a deposit is never
                // negative), which the same-block debit guard uses at block proposal.
                decimal btcDepositBalance = 0M;
                string? open = null;
                if (!string.IsNullOrEmpty(depositAddress))
                {
                    // Fund-loss audit item 8: a Completed withdrawal whose Bitcoin transaction has not confirmed is
                    // still in that confirmed balance, so its add-back (inside ledgerBalance) is taken out again.
                    var deposit = await VbtcOwnerDeposit.ReadAsync(scUid, blockHeight ?? NextBlockHeight, depositAddress, share);
                    if (!deposit.Balance.Answered)
                        return (false, ledgerBalance, VbtcOwnerDeposit.UnverifiableReason);
                    btcDepositBalance = deposit.Btc;
                    if (deposit.MayHaveLeft > 0M) open = VbtcOwnerDeposit.UnverifiableReason;
                    mayBeMore?.Invoke(deposit.MayHaveLeft);
                }

                return (true, btcDepositBalance + ledgerBalance, open);
            }
            catch (Exception ex)
            {
                failed?.Invoke(ex);
                return (false, 0M, ApiErrorText.For(ex));
            }
        }

        #region Deposit Balance Scanning

        /// <summary>
        /// Scan all owned vBTC V2 contracts' deposit addresses via Electrum
        /// and update the local Balance field. Called on startup and periodically.
        /// Mirrors the v1 pattern where the owner scans their own deposit address.
        /// </summary>
        public static Task ScanVBTCV2Balances() => ScanVBTCV2Balances(ScanSingleContractBalance);

        internal static async Task ScanVBTCV2Balances(Func<VBTCContractV2, Task<decimal>> scan)
        {
            try
            {
                var accounts = AccountData.GetAccounts();
                if (accounts == null) return;

                var allAddresses = accounts.FindAll().Select(a => a.Address).ToList();

                // Reserve (xRBX) accounts can own vBTC V2 contracts — include them or their
                // deposit-address Balance cache is never refreshed.
                var reserveAccounts = ReserveAccount.GetReserveAccounts();
                if (reserveAccounts != null)
                    allAddresses.AddRange(reserveAccounts.Select(r => r.Address));

                if (!allAddresses.Any()) return;

                var owners = allAddresses.ToHashSet(StringComparer.Ordinal);
                foreach (var record in VBTCContractV2.GetContractsOf(owners))
                    await scan(record);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error scanning vBTC V2 balances: {ex.Message}", "VBTCService.ScanVBTCV2Balances()");
            }
        }

        /// <summary>
        /// Scan a single contract's deposit address via Electrum and update local balance.
        /// </summary>
        public static Task<decimal> ScanSingleContractBalance(VBTCContractV2 contract) =>
            ScanSingleContractBalance(contract, BitcoinTransactionService.GetTaprootUTXOs);

        internal static async Task<decimal> ScanSingleContractBalance(VBTCContractV2 contract, Func<string, Task<UtxoLookupResult>> lookup)
        {
            try
            {
                if (string.IsNullOrEmpty(contract.DepositAddress))
                    return 0M;

                // A vault the chain watches: its balance is its attested coins, which the chain already holds. No
                // Electrum server is asked (and a deposit counts when consensus counts it, not when a server first sees it).
                if (Attestation.BtcAttestBalance.IsAttestedVault(contract.SmartContractUID))
                {
                    var attested = Attestation.BtcAttestBalance.DepositBtc(contract.SmartContractUID);
                    if (contract.Balance != attested)
                    {
                        contract.Balance = attested;
                        VBTCContractV2.SaveScannedBalance(contract);
                    }
                    return attested;
                }

                var utxoLookup = await lookup(contract.DepositAddress);
                if (!utxoLookup.Success)
                {
                    // Inconclusive lookup (data sources unreachable) — never overwrite the cached
                    // balance with 0 on a failed lookup; keep the last known value.
                    ErrorLogUtility.LogError($"UTXO lookup inconclusive for {contract.SmartContractUID}; keeping cached balance {contract.Balance}: {utxoLookup.Error}",
                        "VBTCService.ScanSingleContractBalance()");
                    return contract.Balance;
                }

                decimal btcBalance = 0M;

                if (utxoLookup.Utxos.Any())
                {
                    // Sum all UTXO values (in satoshis) and convert to BTC
                    ulong totalSatoshis = 0;
                    foreach (var utxo in utxoLookup.Utxos)
                    {
                        totalSatoshis += utxo.Value;
                    }
                    btcBalance = totalSatoshis * BitcoinTransactionService.SatoshiMultiplier;
                }

                // Update contract balance locally
                if (contract.Balance != btcBalance)
                {
                    contract.Balance = btcBalance;
                    VBTCContractV2.SaveScannedBalance(contract);
                    SCLogUtility.Log($"Updated vBTC V2 balance for {contract.SmartContractUID}: {btcBalance} BTC", 
                        "VBTCService.ScanSingleContractBalance()");
                }

                return btcBalance;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error scanning contract {contract.SmartContractUID}: {ex.Message}", 
                    "VBTCService.ScanSingleContractBalance()");
                return contract.Balance;
            }
        }

        /// <summary>
        /// Background loop that periodically scans vBTC V2 deposit balances.
        /// Runs initial scan on startup, then every 5 minutes.
        /// </summary>
        public static async Task VBTCV2BalanceScanLoop()
        {
            try
            {
                // Wait for startup to complete before first scan
                await Task.Delay(TimeSpan.FromSeconds(30));

                LogUtility.Log("Starting vBTC V2 deposit balance scan loop", "VBTCService.VBTCV2BalanceScanLoop()");

                while (true)
                {
                    try
                    {
                        await ScanVBTCV2Balances();
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Error in balance scan loop iteration: {ex.Message}", "VBTCService.VBTCV2BalanceScanLoop()");
                    }

                    // Wait 5 minutes between scans
                    await Task.Delay(TimeSpan.FromMinutes(5));
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Fatal error in balance scan loop: {ex.Message}", "VBTCService.VBTCV2BalanceScanLoop()");
            }
        }

        #endregion

        /// <summary>
        /// Transfer ownership of a vBTC V2 contract to another address
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <param name="toAddress">New owner address</param>
        /// <param name="backupURL">Optional backup URL</param>
        /// <returns>JSON result</returns>
        public static async Task<string> TransferOwnership(string scUID, string toAddress, string? backupURL = "")
        {
            try
            {
                // Get vBTC V2 contract
                var vbtcContract = VBTCContractV2.GetContract(scUID);

                if (vbtcContract == null)
                    return await SCLogUtility.LogAndReturn($"Failed to find vBTC V2 contract: {scUID}", "VBTCService.TransferOwnership()", false);

                // Get smart contract
                var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);

                if (sc == null)
                    return await SCLogUtility.LogAndReturn($"Failed to find Smart Contract Data: {scUID}", "VBTCService.TransferOwnership()", false);

                // A copy whose texts are not whole, or one without the vault's feature (a copy made from a received transfer's code
                // does not read it): the vault's features are the chain's. The transfer of the former carries the chain's code
                // (SmartContractService.TransferSmartContract).
                var features = sc.TextsOnChain || sc.Features?.Exists(f => f?.FeatureName == FeatureName.TokenizationV2) != true
                    ? ChainVaultForRecord(scUID)?.Features : sc.Features;
                if (features == null)
                    return await SCLogUtility.LogAndReturn($"Contract has no features: {scUID}", "VBTCService.TransferOwnership()", false);

                // Get TokenizationV2 feature
                var tknzFeature = features.Where(x => x.FeatureName == FeatureName.TokenizationV2).Select(x => x.FeatureFeatures).FirstOrDefault();

                if (tknzFeature == null)
                    return await SCLogUtility.LogAndReturn($"Contract missing a TokenizationV2 feature: {scUID}", "VBTCService.TransferOwnership()", false);

                var tknz = (TokenizationV2Feature)tknzFeature;

                if (tknz == null)
                    return await SCLogUtility.LogAndReturn($"Token feature error: {scUID}", "VBTCService.TransferOwnership()", false);

                // Get smart contract state
                var scState = SmartContractStateTrei.GetSmartContractState(sc.SmartContractUID);

                if (scState == null)
                    return await SCLogUtility.LogAndReturn($"SC State Missing: {scUID}", "VBTCService.TransferOwnership()", false);

                // Normalize destination up front so all checks (incl. xRBX rules) see the
                // resolved address, not an ADNR name.
                toAddress = toAddress.Replace(" ", "").ToAddressNormalize();

                // Check owner account exists. Reserve (xRBX) owners resolve through the
                // reserve store and exit on the reserve lifecycle (unlock delay + callback).
                var account = AccountData.GetSingleAccount(scState.OwnerAddress);
                var rAccount = scState.OwnerAddress.StartsWith("xRBX") ? ReserveAccount.GetReserveAccountSingle(scState.OwnerAddress) : null;

                if (account == null && rAccount == null)
                    return await SCLogUtility.LogAndReturn($"Owner address account not found.", "VBTCService.TransferOwnership()", false);

                bool isReserveOwner = rAccount != null;
                VerifiedXCore.EllipticCurve.PrivateKey? reserveKey = null;
                int reserveUnlockHours = 0;
                if (isReserveOwner)
                {
                    if (toAddress.StartsWith("xRBX"))
                        return await SCLogUtility.LogAndReturn("Reserve-held vBTC contracts can only be transferred to a normal VFX address.", "VBTCService.TransferOwnership()", false);

                    if (!ReserveAccount.TryGetActiveUnlock(scState.OwnerAddress, out var rAUK)) // VX-14: expiry enforced
                        return await SCLogUtility.LogAndReturn("Reserve account is not unlocked. Please unlock it first.", "VBTCService.TransferOwnership()", false);

                    reserveUnlockHours = rAUK!.UnlockTimeHours;
                    reserveKey = rAccount.GetPrivKey;
                }

                // Validate balance > 0 (including state trei tokenization TXs)
                //0 balance check remove for ownership transfers

                if (Globals.VBTCDefaultAssetOnly)
                {
                    // Step over beacons: default image only, nothing to upload.
                    var response = await SendAndAnswer(null, "NA");
                    SCLogUtility.Log($"SC Process Completed in CLI (beacon-free). SCUID: {sc.SmartContractUID}", "VBTCService.TransferOwnership()");
                    return response;
                }

                // Check beacons exist
                if (!Globals.Beacons.Any())
                    return await SCLogUtility.LogAndReturn("Error - You do not have any beacons stored.", "VBTCService.TransferOwnership()", false);

                if (!Globals.Beacon.Values.Where(x => x.IsConnected).Any())
                {
                    var beaconConnectionResult = await BeaconUtility.EstablishBeaconConnection(true, false);
                    if (!beaconConnectionResult)
                    {
                        return await SCLogUtility.LogAndReturn("Error - You failed to connect to any beacons.", "VBTCService.TransferOwnership()", false);
                    }
                }

                var connectedBeacon = Globals.Beacon.Values.Where(x => x.IsConnected).FirstOrDefault();
                if (connectedBeacon == null)
                    return await SCLogUtility.LogAndReturn("Error - You have lost connection to beacons. Please attempt to resend.", "VBTCService.TransferOwnership()", false);

                var localAddress = AccountData.GetSingleAccount(toAddress);

                // Get assets and MD5 list
                var assets = await NFTAssetFileUtility.GetAssetListFromSmartContract(sc);
                var md5List = await MD5Utility.GetMD5FromSmartContract(sc);

                SCLogUtility.Log($"Sending the following assets for upload: {md5List}", "VBTCService.TransferOwnership()");

                // Upload to beacon if recipient is not local
                bool result = false;
                if (localAddress == null)
                {
                    result = await P2PClient.BeaconUploadRequest(connectedBeacon, assets, sc.SmartContractUID, toAddress, md5List).WaitAsync(new TimeSpan(0, 0, 10));
                    SCLogUtility.Log($"SC Beacon Upload Request Completed. SCUID: {sc.SmartContractUID}", "VBTCService.TransferOwnership()");
                }
                else
                {
                    result = true;
                }

                if (result == true)
                {
                    // Create asset queue item
                    var aqResult = AssetQueue.CreateAssetQueueItem(sc.SmartContractUID, toAddress, connectedBeacon.Beacons.BeaconLocator, md5List, assets,
                        AssetQueue.TransferType.Upload);
                    SCLogUtility.Log($"SC Asset Queue Items Completed. SCUID: {sc.SmartContractUID}", "VBTCService.TransferOwnership()");

                    if (aqResult)
                    {
                        // Transfer smart contract via standard transfer mechanism
                        var success = await SendAndAnswer(connectedBeacon, md5List);
                        SCLogUtility.Log($"SC Process Completed in CLI. SCUID: {sc.SmartContractUID}. Response: {success}", "VBTCService.TransferOwnership()");
                        return success;
                    }
                    else
                    {
                        return await SCLogUtility.LogAndReturn($"Failed to add upload to Asset Queue - TX terminated. Data: scUID: {sc.SmartContractUID} | toAddress: {toAddress} | Locator: {connectedBeacon.Beacons.BeaconLocator} | MD5List: {md5List} | backupURL: {backupURL}", "VBTCService.TransferOwnership()", false);
                    }
                }
                else
                {
                    return await SCLogUtility.LogAndReturn($"Beacon upload failed. Result was : {result}", "VBTCService.TransferOwnership()", false);
                }

                // Sent first, then answered: what was sent, or why it was not.
                async Task<string> SendAndAnswer(BeaconNodeInfo? beacon, string md5)
                {
                    var sent = await SmartContractService.SentOrUploading(uploaded =>
                        SmartContractService.TransferSmartContract(sc, toAddress, beacon, md5, backupURL, isReserveOwner, reserveKey, reserveUnlockHours, TransactionType.TKNZ_TX, uploaded));
                    return sent is not { } done ? JsonConvert.SerializeObject(new { Success = true, Message = SmartContractService.StillUploadingWords, Relayed = false, RelayStatus = SmartContractService.UploadingStatus })
                        : done.Tx is { } tx ? JsonConvert.SerializeObject(new { Success = true, Message = "vBTC V2 contract transfer transaction has been sent." + (isReserveOwner ? " It comes from a reserve account: its unlock delay applies, and it can be called back until then." : ""), Hash = tx.Hash })
                        : JsonConvert.SerializeObject(new { Success = false, Message = done.Why });
                }
            }
            catch (Exception ex)
            {
                return await SCLogUtility.LogAndReturn($"Unknown Error: {ApiErrorText.For(ex)}", "VBTCService.TransferOwnership()", false);
            }
        }

        /// <summary>
        /// Transfer vBTC V2 tokens from one address to another
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <param name="fromAddress">Sender address</param>
        /// <param name="toAddress">Recipient address</param>
        /// <param name="amount">Amount to transfer</param>
        /// <returns>Transaction hash if successful</returns>
        public static async Task<(bool, string)> TransferVBTC(string scUID, string fromAddress, string toAddress, decimal amount)
        {
            try
            {
                // Get account and validate. Reserve (xRBX) senders resolve through the
                // reserve-account store and go out on the reserve lifecycle (unlock delay,
                // callback, recovery) — their only permitted destination is a normal VFX address.
                bool isReserveAccount = fromAddress.StartsWith("xRBX");
                var account = !isReserveAccount ? AccountData.GetSingleAccount(fromAddress) : null;
                var rAccount = isReserveAccount ? ReserveAccount.GetReserveAccountSingle(fromAddress) : null;
                if (account == null && rAccount == null)
                {
                    SCLogUtility.Log($"Account not found: {fromAddress}", "VBTCService.TransferVBTC()");
                    return (false, $"Account not found: {fromAddress}");
                }

                // Normalize before any destination checks so an ADNR name resolving to a
                // reserve address can't slip past the pre-flight (consensus still catches it).
                toAddress = toAddress.ToAddressNormalize();

                long? unlockTime = null;
                if (isReserveAccount)
                {
                    if (toAddress.StartsWith("xRBX"))
                        return (false, "Reserve accounts cannot send vBTC to another Reserve Account.");

                    if (ReserveAccount.TryGetActiveUnlock(fromAddress, out var rAUK)) // VX-14: expiry enforced
                        unlockTime = TimeUtil.GetReserveTime(rAUK!.UnlockTimeHours);
                    else
                        return (false, "Reserve account is no longer unlocked. Please unlock again.");
                }

                var balResult = await TryGetAvailableTransparentVbtcBalance(scUID, fromAddress);
                if (!balResult.success)
                {
                    SCLogUtility.Log(balResult.error ?? "Balance lookup failed", "VBTCService.TransferVBTC()");
                    return (false, balResult.error ?? "Could not resolve vBTC transparent balance.");
                }

                var availableBalance = balResult.availableBalance;
                if (isReserveAccount)
                    availableBalance -= ReserveTransactions.GetPendingVBTCTransferTotal(fromAddress, scUID);

                if (availableBalance < amount)
                {
                    SCLogUtility.Log($"Insufficient balance. Available: {availableBalance}, Requested: {amount}", "VBTCService.TransferVBTC()");
                    return (false, $"Insufficient balance. Available: {availableBalance}, Requested: {amount}");
                }

                toAddress = toAddress.ToAddressNormalize();

                // Create transaction data
                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "TransferVBTCV2()",
                    ContractUID = scUID,
                    FromAddress = fromAddress,
                    ToAddress = toAddress,
                    Amount = amount
                });

                // Build transaction
                var tokenTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = fromAddress,
                    ToAddress = toAddress,
                    Amount = 0.0M, // No VFX transferred, only vBTC
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(fromAddress),
                    TransactionType = TransactionType.VBTC_V2_TRANSFER,
                    Data = txData,
                    UnlockTime = unlockTime
                };

                tokenTx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tokenTx);

                // Build and sign transaction
                tokenTx.Build();
                var txHash = tokenTx.Hash;
                var privateKey = !isReserveAccount ? account.GetPrivKey : rAccount.GetPrivKey;
                var publicKey = !isReserveAccount ? account.PublicKey : rAccount.PublicKey;

                if (privateKey == null)
                {
                    SCLogUtility.Log($"Private key was null for account {fromAddress}", "VBTCService.TransferVBTC()");
                    return (false, $"Private key was null for account {fromAddress}");
                }

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(txHash, privateKey, publicKey);
                if (signature == "ERROR")
                {
                    SCLogUtility.Log($"TX Signature Failed. SCUID: {scUID}", "VBTCService.TransferVBTC()");
                    return (false, $"TX Signature Failed. SCUID: {scUID}");
                }

                tokenTx.Signature = signature;

                // Verify transaction
                var result = await TransactionValidatorService.VerifyTX(tokenTx);
                if (result.Item1)
                {
                    string? notSent;
                    if (isReserveAccount)
                    {
                        // Reserve dispatch keeps the reserve balance bookkeeping consistent.
                        // noLockUp: true — VFX Amount is 0, only the fee moves.
                        notSent = await VerifiedXCore.Services.WalletService.SendReserveTransaction(tokenTx, rAccount, true);
                    }
                    else
                    {
                        notSent = await TransactionData.SendOwn(tokenTx, fromAddress, tokenTx.Fee + tokenTx.Amount);
                    }
                    if (notSent != null)
                        return (false, TransactionData.NotSentMessage(tokenTx, notSent));
                    SCLogUtility.Log($"vBTC V2 Transfer TX Success. SCUID: {scUID}, TxHash: {tokenTx.Hash}", "VBTCService.TransferVBTC()");
                    return (true, tokenTx.Hash);
                }
                else
                {
                    SCLogUtility.Log($"vBTC V2 Transfer TX Verify Failed: {scUID}. Result: {result.Item2}", "VBTCService.TransferVBTC()");
                    return (false, $"TX Verify Failed: {result.Item2}");
                }
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 Transfer Error: {ex.Message}", "VBTCService.TransferVBTC()");
                return (false, $"Error: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// Data.Function marker for a vBTC V2 multi-contract transfer. Distinct from the dead
        /// legacy "TransferVBTCMulti()" TKNZ-era name so the two shapes can never collide.
        /// </summary>
        public const string MultiTransferFunction = "TransferVBTCMultiV2()";

        /// <summary>
        /// Consensus cap on Inputs entries in one multi-contract transfer. The 30kb TX size cap
        /// also bounds it, but an explicit count is deterministic and cheap to check.
        /// </summary>
        public const int MaxMultiTransferInputs = 25;

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string ScUid, decimal Amount)[]> _outflowsByData = new(StringComparer.Ordinal);
        /// <summary>The same, read by the strict Data reader (from Globals.StrictDataReaderHeight).</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string ScUid, decimal Amount)[]> _strictOutflowsByData = new(StringComparer.Ordinal);

        /// <summary>Data longer than this is read each time, not remembered (an honest 25-input transfer is about 3 KB).</summary>
        internal const int MaxRememberedOutflowData = 4096;

        internal static bool RemembersOutflowsOf(string data) => _outflowsByData.ContainsKey(data);
        /// <summary>Transaction bodies whose outflows are remembered now (the memory log).</summary>
        internal static int OutflowsRemembered => _outflowsByData.Count + _strictOutflowsByData.Count;

        /// <summary>
        /// A vBTC transfer's outflows, read from its data (a pure function of it, remembered by the data's text: bounded,
        /// cleared at 50,000). Admission, proposal and block validation read every pending or approved same-sender
        /// transfer again for each one (vBTC types escape the per-sender cap): about 15 million parses for a proposal of
        /// 1,400 transfers over a full mempool (fifth review, round 35). A new list each call. Only data up to
        /// <see cref="MaxRememberedOutflowData"/> is remembered: a transfer refused after this read (an overspend) left its
        /// data here, and padded to the transaction cap 50,000 of them held about 3 GB (round 36).
        /// <para>
        /// Per-contract vBTC outflows of a committed/candidate VBTC_V2_TRANSFER, for overspend
        /// accounting: multi-shaped Data (multi Function, no top-level ContractUID) yields one
        /// entry per input; anything else yields the single-shape (ContractUID, Amount) pair.
        /// A hybrid Data (multi Function PLUS top-level ContractUID) deliberately parses as
        /// single — that matches how pre-gate nodes validate/apply it, and post-gate the
        /// validator rejects the hybrid shape outright. Empty list on parse failure.
        /// </para>
        /// <para>
        /// Read at <paramref name="height"/> (the block being validated, or the next block at admission when null): from
        /// Globals.StrictDataReaderHeight with the strict Data reader, as the validator and the apply read the transfer.
        /// </para>
        /// </summary>
        public static List<(string ScUid, decimal Amount)> GetVbtcV2TransferOutflows(Transaction tx, long? height = null)
        {
            if (tx == null || tx.TransactionType != TransactionType.VBTC_V2_TRANSFER || string.IsNullOrEmpty(tx.Data))
                return new List<(string, decimal)>();
            var strict = ConsensusData.IsStrict(height ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            var remembered = strict ? _strictOutflowsByData : _outflowsByData;
            if (tx.Data.Length > MaxRememberedOutflowData)
                return ReadVbtcV2TransferOutflows(tx, strict);
            if (remembered.TryGetValue(tx.Data, out var known))
                return known.ToList();
            var read = ReadVbtcV2TransferOutflows(tx, strict);
            if (remembered.Count >= 50_000)
                remembered.Clear();
            remembered[tx.Data] = read.ToArray();
            return read;
        }

        /// <summary>
        /// What the given transfers draw on each vault, each amount in the order the transfers and their outflows come.
        /// A check of one transfer against its sender's others reads every other transfer once here, not once for each
        /// vault the checked transfer draws on.
        /// </summary>
        internal static Dictionary<string, List<decimal>> TransferOutflowsByVault(IEnumerable<Transaction> transfers, long? height = null)
        {
            var byVault = new Dictionary<string, List<decimal>>(StringComparer.Ordinal);
            foreach (var transfer in transfers)
            {
                foreach (var (scUid, amount) in GetVbtcV2TransferOutflows(transfer, height))
                {
                    if (!byVault.TryGetValue(scUid, out var drawn))
                        byVault[scUid] = drawn = new List<decimal>();
                    drawn.Add(amount);
                }
            }
            return byVault;
        }

        /// <summary>
        /// Mempool admission (node-local): why a vBTC transfer's Data is too long to wait in the pool, or null. A
        /// transfer's Data names at most <see cref="MaxMultiTransferInputs"/> vaults and is about 3,000 characters then,
        /// however it is spaced; longer Data is padding. Outflows are remembered only for Data up to
        /// <see cref="MaxRememberedOutflowData"/>, so every waiting transfer's outflows are read once, and a check of a
        /// transfer against its sender's waiting ones does not parse them all again.
        /// </summary>
        internal static string? PaddedTransferRefusal(Transaction tx) =>
            tx.TransactionType == TransactionType.VBTC_V2_TRANSFER && tx.Data != null && tx.Data.Length > MaxRememberedOutflowData
                ? $"A vBTC transfer's data is at most {MaxRememberedOutflowData} characters."
                : null;

        private static long _outflowReads;
        /// <summary>How many times a transfer's Data was parsed for its outflows (not answered from what is remembered).</summary>
        internal static long OutflowReads => Interlocked.Read(ref _outflowReads);

        private static List<(string ScUid, decimal Amount)> ReadVbtcV2TransferOutflows(Transaction tx, bool strict)
        {
            var outflows = new List<(string, decimal)>();
            Interlocked.Increment(ref _outflowReads);
            try
            {
                if (tx.TransactionType != TransactionType.VBTC_V2_TRANSFER || string.IsNullOrEmpty(tx.Data))
                    return outflows;

                var jobj = strict ? ConsensusData.Read(tx.Data) as JObject ?? throw new JsonReaderException("Data is not a JSON object.") : TextReads.ObjectParse(tx.Data);
                var function = jobj["Function"]?.ToObject<string>();
                var scUID = jobj["ContractUID"]?.ToObject<string>();

                if (function == MultiTransferFunction && string.IsNullOrEmpty(scUID))
                {
                    var inputs = jobj["Inputs"] is { } inputsToken ? (strict ? ConsensusData.ToObject<List<VBTCV2MultiTransferInput>>(inputsToken) : inputsToken.ToObject<List<VBTCV2MultiTransferInput>>()) : null;
                    if (inputs != null)
                    {
                        foreach (var input in inputs)
                        {
                            if (!string.IsNullOrEmpty(input.SCUID) && input.Amount > 0)
                                outflows.Add((input.SCUID, input.Amount));
                        }
                    }
                    return outflows;
                }

                var amount = jobj["Amount"]?.ToObject<decimal?>();
                if (!string.IsNullOrEmpty(scUID) && amount.HasValue && amount.Value > 0)
                    outflows.Add((scUID, amount.Value));
            }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { } // that one is this node's own, and the answer is kept
            return outflows;
        }

        /// <summary>
        /// Per-contract vBTC this sender already has committed in UNMINED transfers sitting in the
        /// local mempool. Both preflights (node-side plan and caller-supplied Inputs) subtract this
        /// so a wallet is never handed a signable TX that the mempool double-spend guard will
        /// reject on submit — the chain is safe either way, but an exchange firing a second multi
        /// before the first mines would otherwise read that rejection as a bug.
        /// </summary>
        public static Dictionary<string, decimal> GetPendingVbtcTransferOutflowsByContract(string fromAddress)
        {
            var pendingByContract = new Dictionary<string, decimal>();
            try
            {
                var pool = TransactionData.GetPool();
                var pendingTxs = pool.Find(x => x.FromAddress == fromAddress && x.TransactionType == TransactionType.VBTC_V2_TRANSFER).ToList();
                foreach (var ptx in pendingTxs)
                {
                    foreach (var (scUid, amt) in GetVbtcV2TransferOutflows(ptx))
                    {
                        pendingByContract.TryGetValue(scUid, out var cur);
                        pendingByContract[scUid] = cur + amt;
                    }
                }
            }
            catch { }
            return pendingByContract;
        }

        /// <summary>
        /// Nonce for a raw (offline-signed) TX. The node's <c>GetNextNonce</c> is mempool-aware, so
        /// sequential build→submit→build is safe on its own; but two builds issued BEFORE either is
        /// submitted both receive the same nonce, and an exchange pipeline will do exactly that. A
        /// caller may therefore supply its own counter. It must not be BELOW the server's next
        /// nonce (that TX could never mine); a gap above it is allowed — whether the chain accepts
        /// an out-of-order nonce at submit is the chain's rule, not this preflight's.
        /// Pure so the rule is unit-testable.
        /// </summary>
        public static (bool Ok, long Nonce, string Error) ResolveRawNonce(long serverNextNonce, long? requestedNonce)
        {
            if (!requestedNonce.HasValue)
                return (true, serverNextNonce, string.Empty);

            if (requestedNonce.Value < serverNextNonce)
                return (false, serverNextNonce, $"Nonce {requestedNonce.Value} is below the next valid nonce for this address ({serverNextNonce}); a lower nonce can never mine.");

            return (true, requestedNonce.Value, string.Empty);
        }

        /// <summary>A plan takes the fewest vaults that cover it (each costs a Bitcoin transaction or an input); with some not read yet, one of them may be larger.</summary>
        private const string MayTakeFewer = "The amount may take fewer vaults than were found so far.";

        /// <summary>What a plan that found too little adds when this node has not gone over everything the address owns or holds (<see cref="VBTCChainView.VaultsFor"/>).</summary>
        private static string NotAllRead(bool allRead) =>
            allRead ? "" : " This node has not read every contract of the address yet: try again in a moment, or name the contracts and amounts to use (the raw transaction routes take them).";

        /// <summary>
        /// Gives <paramref name="take"/> the vaults <paramref name="address"/> owns or holds a balance on that are not frozen, each with how
        /// to find what the address can spend of it: a frozen vault can pay nothing, and with it in a plan the whole transaction would be
        /// refused. Until the plan's share is used up (<see cref="VBTCChainView.PassShare.OfItsVaults"/>, and one for the code it runs).
        /// Returns whether every contract of the address was read, which asking again gets further with, and what a plan that found too
        /// little says of the vaults it did not go over.
        /// </summary>
        private static async Task<(bool AllRead, string NotGoneOver)> ForEachVaultThatCanPay(string address, Func<string, Func<Task<(bool success, decimal availableBalance, string? error)>>, Task> take)
        {
            var vaults = VBTCChainView.VaultsFor(address, out var allRead);
            var (share, codeReads) = (VBTCChainView.PassShare.OfItsVaults(inParts: false), new VBTCChainView.PassShare());
            using var pass = ElectrumCheckScope.Enter(ElectrumCheckScope.Current); // what its vaults' withdrawals name is read within one allowance
            // (From the enforcement height on a vault whose balance a Bitcoin server knows is frozen.)
            var deposits = Attestation.BtcLegacyFreeze.Active(NextBlockHeight) ? null : new DepositsAhead(address, vaults, share);
            var (over, unverified) = (0, 0);
            foreach (var scUid in vaults)
            {
                if (!share.Another())
                {
                    if (share.CutShort) return (false, NotAllRead(false));
                    return (allRead, NotAllRead(allRead) + $" The address has more vaults than one plan goes over ({over} of {vaults.Count}): name the contracts and amounts to use (the raw transaction routes take them).");
                }
                over++;
                var unread = new List<string>();
                var frozen = Attestation.BtcLegacyFreeze.IsFrozen(scUid, NextBlockHeight, unread);
                if (unread.Count > 0)
                {
                    if (!codeReads.Another()) { allRead = false; continue; }
                    frozen = Attestation.BtcLegacyFreeze.IsFrozen(scUid, NextBlockHeight);
                }
                if (deposits != null) await deposits.BeforeAsync(scUid);
                if (!frozen) await take(scUid, async () =>
                {
                    var balance = await TryGetAvailableTransparentVbtcBalance(scUid, address, null, share);
                    if (VbtcOwnerDeposit.IsUnverifiable(balance.error)) unverified++;
                    return balance;
                });
            }
            return (allRead, NotAllRead(allRead) + (unverified == 0 ? "" : $" The Bitcoin of {unverified} of the address's vaults could not be verified yet: try again in a moment."));
        }

        /// <summary>
        /// Greedy allocation of a total transfer across the sender's spendable contracts: largest
        /// available first (deterministic tie-break on SCUID) so the TX uses the fewest inputs.
        /// Availability matches the single-transfer preflight, minus incomplete withdrawals and any
        /// outflows already pending in the local mempool, so we never craft a TX our own overspend
        /// guards would reject.
        ///
        /// Candidate discovery reads the LOCAL VBTCContractV2 table, so it only sees contracts this
        /// node knows about. Callers serving a REMOTE signer (the raw/offline endpoints) should let
        /// the wallet supply its own Inputs and validate them with
        /// <see cref="ValidateTransferAllocations"/>, which reads the state trei and therefore works
        /// for any contract on any node.
        /// </summary>
        public static async Task<(bool Ok, string Error, List<VBTCV2MultiTransferInput> Allocations)> BuildTransferAllocationPlan(
            string fromAddress, decimal totalAmount)
        {
            var allocations = new List<VBTCV2MultiTransferInput>();
            // Allocate greedily across spendable contracts: largest available first so the TX
            // uses the fewest inputs (deterministic tie-break on SCUID). Availability matches
            // the single-transfer preflight, minus incomplete withdrawals and any outflows
            // already pending in the local mempool so we never craft a TX our own
            // overspend guards would reject.
            var pendingByContract = GetPendingVbtcTransferOutflowsByContract(fromAddress);

            var candidates = new List<(string ScUid, decimal Available)>();
            // The address's contracts from chain state: the local VBTCContractV2 table holds only this node's wallet's
            // contracts, so for a web wallet served by another node (raw builders) its balances were invisible.
            var (allRead, notGoneOver) = await ForEachVaultThatCanPay(fromAddress, async (scUid, spendable) =>
            {
                var balResult = await spendable();
                if (!balResult.success)
                    return;

                var available = balResult.availableBalance;
                available -= VBTCWithdrawalRequest.GetIncompleteWithdrawalAmount(fromAddress, scUid);
                if (pendingByContract.TryGetValue(scUid, out var pendingOut))
                    available -= pendingOut;

                available = Math.Round(available, 8);
                if (available > 0)
                    candidates.Add((scUid, available));
            });

            if (!candidates.Any())
                return (false, "No spendable vBTC balance found for this address." + notGoneOver, allocations);

            candidates = candidates
                .OrderByDescending(c => c.Available)
                .ThenBy(c => c.ScUid, StringComparer.Ordinal)
                .ToList();

            allocations = new List<VBTCV2MultiTransferInput>();
            var remaining = totalAmount;
            foreach (var candidate in candidates)
            {
                if (remaining <= 0)
                    break;

                var useAmount = Math.Round(Math.Min(remaining, candidate.Available), 8);
                if (useAmount < 0.00000001M)
                    continue;

                allocations.Add(new VBTCV2MultiTransferInput { SCUID = candidate.ScUid, Amount = useAmount });
                remaining -= useAmount;
            }

            if (remaining > 0)
            {
                var totalAvailable = candidates.Sum(c => c.Available);
                return (false, $"Insufficient combined vBTC balance. Available: {totalAvailable}, Requested: {totalAmount}" + notGoneOver, allocations);
            }
            if (!allRead && allocations.Count > 1)
                return (false, MayTakeFewer + NotAllRead(allRead), allocations);
            return (true, string.Empty, allocations);
        }

        /// <summary>
        /// Preflight for CALLER-SUPPLIED transfer allocations (the raw/offline flow, where the
        /// remote wallet knows its own holdings and this node may hold no local record of those
        /// contracts). Mirrors the consensus rules in TransactionValidatorService so the wallet
        /// learns the problem before it signs, and reads balances from the STATE TREI — available on
        /// every node, unlike the local contract table <see cref="BuildTransferAllocationPlan"/>
        /// enumerates.
        /// </summary>
        public static async Task<(bool Ok, string Error)> ValidateTransferAllocations(
            string fromAddress, List<VBTCV2MultiTransferInput>? inputs, decimal totalAmount)
        {
            if (inputs == null || !inputs.Any())
                return (false, "Inputs cannot be empty for multi-contract vBTC transfer.");

            if (inputs.Count > MaxMultiTransferInputs)
                return (false, $"Multi-contract vBTC transfer exceeds the maximum of {MaxMultiTransferInputs} inputs.");

            if (LedgerIntegrityRules.HasDuplicateContract(inputs.Select(x => x.SCUID)))
                return (false, "Multi-contract vBTC transfer inputs must reference distinct contracts.");

            decimal sum = 0M;
            foreach (var input in inputs)
            {
                if (string.IsNullOrEmpty(input.SCUID))
                    return (false, "Input SCUID cannot be null for multi-contract vBTC transfer.");
                if (input.Amount <= 0)
                    return (false, "Input amounts must be greater than zero for multi-contract vBTC transfer.");
                if (input.Amount != Math.Round(input.Amount, 8))
                    return (false, "Input amounts cannot have more than 8 decimal places for multi-contract vBTC transfer.");
                sum += input.Amount;
            }

            if (totalAmount != sum)
                return (false, "TotalAmount must equal the sum of input amounts for multi-contract vBTC transfer.");

            // Same availability the node-side plan uses: state balance, minus incomplete
            // withdrawals, minus what this sender already has pending in the local mempool.
            var pendingByContract = GetPendingVbtcTransferOutflowsByContract(fromAddress);

            foreach (var input in inputs)
            {
                if (SmartContractStateTrei.GetSmartContractState(input.SCUID) == null)
                    return (false, $"vBTC V2 contract not found in state trei: {input.SCUID}");

                // NEW-10: the exact stored UID, as consensus requires (the preflight said Success for an upper-case alias).
                var inexact = LedgerIntegrityRules.InexactReference(input.SCUID);
                if (inexact != null)
                    return (false, inexact);

                var balResult = await TryGetAvailableTransparentVbtcBalance(input.SCUID, fromAddress);
                if (!balResult.success)
                    return (false, balResult.error ?? $"Balance lookup failed for contract {input.SCUID}.");

                if (Attestation.BtcLegacyFreeze.IsFrozen(input.SCUID, NextBlockHeight))
                    return (false, $"No vBTC can be transferred from {input.SCUID}: the vault is frozen.");

                var available = balResult.availableBalance - VBTCWithdrawalRequest.GetIncompleteWithdrawalAmount(fromAddress, input.SCUID);
                if (pendingByContract.TryGetValue(input.SCUID, out var pendingOut))
                    available -= pendingOut;

                if (available < input.Amount)
                    return (false, $"Insufficient vBTC balance for transfer input {input.SCUID}. Available: {available}, Requested: {input.Amount}"
                        + (pendingOut > 0 ? $" ({pendingOut} already pending in mempool)" : string.Empty));
            }

            return (true, string.Empty);
        }

        /// <summary>
        /// The signed Data payload of a multi-contract TRANSFER. Shared by the local wallet path and
        /// the raw/offline builder so both produce the identical on-chain shape — if these ever
        /// diverge, an offline-signed TX validates differently from a locally signed one.
        /// </summary>
        public static string BuildMultiTransferTxData(
            string fromAddress, string toAddress, decimal totalAmount, List<VBTCV2MultiTransferInput> allocations)
            => JsonConvert.SerializeObject(new
            {
                Function = MultiTransferFunction,
                FromAddress = fromAddress,
                ToAddress = toAddress,
                TotalAmount = totalAmount,
                Inputs = allocations
            });

        /// <summary>
        /// Transfer a total vBTC V2 amount to one recipient, auto-allocated across every contract
        /// the sender holds spendable balance on, as ONE transaction (one nonce, one fee).
        /// Falls back to the plain single-contract path when one contract covers the amount.
        /// Reserve (xRBX) senders are not supported — the reserve deferred-apply lifecycle is
        /// keyed on the single-contract shape.
        /// </summary>
        public static async Task<(bool Success, string Result, List<VBTCV2MultiTransferInput>? Allocations)> TransferVBTCMulti(string fromAddress, string toAddress, decimal totalAmount)
        {
            try
            {
                if (fromAddress.StartsWith("xRBX"))
                    return (false, "Reserve accounts cannot use multi-contract vBTC transfers. Send from a single contract instead.", null);

                if (totalAmount <= 0)
                    return (false, "Amount must be greater than zero.", null);

                if (totalAmount != Math.Round(totalAmount, 8))
                    return (false, "Amount cannot have more than 8 decimal places.", null);

                var account = AccountData.GetSingleAccount(fromAddress);
                if (account == null)
                    return (false, $"Account not found: {fromAddress}", null);

                toAddress = toAddress.ToAddressNormalize();

                var (planOk, planError, allocations) = await BuildTransferAllocationPlan(fromAddress, totalAmount);
                if (!planOk)
                    return (false, planError, null);


                if (allocations.Count == 1)
                {
                    // One contract covers it — use the plain single-contract path (works even
                    // before the multi activation height, and keeps the on-chain shape simple).
                    var singleResult = await TransferVBTC(allocations[0].SCUID, fromAddress, toAddress, totalAmount);
                    return (singleResult.Item1, singleResult.Item2, allocations);
                }

                if (Globals.LastBlock.Height + 1 < Globals.V2TransferMultiHeight)
                    return (false, "Multi-contract vBTC transfers are not active on this network yet. Send from a single contract instead.", null);

                if (allocations.Count > MaxMultiTransferInputs)
                    return (false, $"Transfer would require {allocations.Count} contract inputs (max {MaxMultiTransferInputs}). Send a smaller amount or split it across several transactions.", null);

                var txData = BuildMultiTransferTxData(fromAddress, toAddress, totalAmount, allocations);

                var tokenTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = fromAddress,
                    ToAddress = toAddress,
                    Amount = 0.0M, // No VFX transferred, only vBTC
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(fromAddress),
                    TransactionType = TransactionType.VBTC_V2_TRANSFER,
                    Data = txData
                };

                tokenTx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tokenTx);

                tokenTx.Build();
                var privateKey = account.GetPrivKey;
                if (privateKey == null)
                    return (false, $"Private key was null for account {fromAddress}", null);

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(tokenTx.Hash, privateKey, account.PublicKey);
                if (signature == "ERROR")
                    return (false, "TX Signature Failed.", null);

                tokenTx.Signature = signature;

                var result = await TransactionValidatorService.VerifyTX(tokenTx);
                if (result.Item1)
                {
                    if (await TransactionData.SendOwn(tokenTx, fromAddress, tokenTx.Fee + tokenTx.Amount) is { } notSent)
                        return (false, TransactionData.NotSentMessage(tokenTx, notSent), null);

                    SCLogUtility.Log($"vBTC V2 Multi Transfer TX Success. Inputs: {allocations.Count}, TxHash: {tokenTx.Hash}", "VBTCService.TransferVBTCMulti()");
                    return (true, tokenTx.Hash, allocations);
                }

                SCLogUtility.Log($"vBTC V2 Multi Transfer TX Verify Failed: {result.Item2}", "VBTCService.TransferVBTCMulti()");
                return (false, $"TX Verify Failed: {result.Item2}", null);
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 Multi Transfer Error: {ex.Message}", "VBTCService.TransferVBTCMulti()");
                return (false, $"Error: {ApiErrorText.For(ex)}", null);
            }
        }

        /// <summary>
        /// Request withdrawal of vBTC to Bitcoin address.
        /// Any address with a vBTC balance in the contract can request a withdrawal — not just the owner.
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <param name="requestorAddress">Address requesting withdrawal (any address with a vBTC balance)</param>
        /// <param name="btcAddress">Bitcoin destination address</param>
        /// <param name="amount">Amount to withdraw</param>
        /// <param name="feeRate">Bitcoin fee rate (sats/vB)</param>
        /// <returns>Withdrawal request transaction hash</returns>
        public static async Task<(bool, string)> RequestWithdrawal(string scUID, string requestorAddress, string btcAddress, decimal amount, int feeRate)
        {
            try
            {
                // Reserve-held vBTC is locked: consensus denies xRBX withdrawal requests.
                // Fail here with the real reason instead of a generic account-not-found.
                if (requestorAddress.StartsWith("xRBX"))
                    return (false, "Reserve accounts cannot request BTC withdrawals. Move the vBTC to a normal VFX address first.");

                // VX-01: fail fast with the consensus rule's own message.
                var amountError = GetVbtcAmountError(amount, "vBTC V2 withdrawal request");
                if (amountError != null)
                    return (false, amountError);
                if (feeRate <= 0)
                    return (false, "FeeRate must be greater than zero for vBTC V2 withdrawal request.");

                var concurrencyActive = WithdrawalConcurrencyActive(NextBlockHeight);
                if (concurrencyActive)
                {
                    var floorError = WithdrawalRequestFloorError(amount, feeRate, "vBTC V2 withdrawal request", scUID);
                    if (floorError != null)
                        return (false, floorError);
                }

                // Get account and validate
                var account = AccountData.GetSingleAccount(requestorAddress);
                if (account == null)
                {
                    SCLogUtility.Log($"Account not found: {requestorAddress}", "VBTCService.RequestWithdrawal()");
                    return (false, $"Account not found: {requestorAddress}");
                }

                // FIND-003 FIX: Check if THIS USER already has an active withdrawal request (per-user tracking).
                // From VbtcWithdrawalConcurrencyHeight a holder may have several open (each escrowed; the pending
                // check below keeps them within the balance) — an exchange pays many customers from one address.
                var existingRequest = concurrencyActive ? null : VBTCWithdrawalRequest.GetActiveRequest(requestorAddress, scUID);
                if (existingRequest != null)
                {
                    SCLogUtility.Log($"Active withdrawal already exists for user {requestorAddress}. Request Hash: {existingRequest.TransactionHash}", "VBTCService.RequestWithdrawal()");
                    return (false, $"You already have an active withdrawal request. Complete it before starting a new one. Request Hash: {existingRequest.TransactionHash}");
                }

                var balResult = await TryGetAvailableTransparentVbtcBalance(scUID, requestorAddress);
                if (!balResult.success)
                {
                    SCLogUtility.Log(balResult.error ?? "Balance lookup failed", "VBTCService.RequestWithdrawal()");
                    return (false, balResult.error ?? "Could not resolve vBTC transparent balance.");
                }

                if (balResult.availableBalance < amount)
                {
                    SCLogUtility.Log($"Insufficient balance. Available: {balResult.availableBalance}, Requested: {amount}", "VBTCService.RequestWithdrawal()");
                    return (false, $"Insufficient balance. Available: {balResult.availableBalance}, Requested: {amount}");
                }

                btcAddress = btcAddress.ToBTCAddressNormalize();

                // Create transaction data
                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCWithdrawalRequest()",
                    ContractUID = scUID,
                    RequestorAddress = requestorAddress,
                    BTCAddress = btcAddress,
                    Amount = amount,
                    FeeRate = feeRate
                });

                // Build transaction — FromAddress and ToAddress are both the requestor's address
                var withdrawalTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = requestorAddress,
                    ToAddress = requestorAddress, // The address of the balance owner requesting withdrawal
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(requestorAddress),
                    TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    Data = txData
                };

                withdrawalTx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(withdrawalTx);

                // Build and sign transaction
                withdrawalTx.Build();
                var txHash = withdrawalTx.Hash;
                
                var privateKey = account.GetPrivKey;
                var publicKey = account.PublicKey;

                if (privateKey == null)
                {
                    SCLogUtility.Log($"Private key was null for account {requestorAddress}", "VBTCService.RequestWithdrawal()");
                    return (false, $"Private key was null for account {requestorAddress}");
                }

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(txHash, privateKey, publicKey);
                if (signature == "ERROR")
                {
                    SCLogUtility.Log($"TX Signature Failed. SCUID: {scUID}", "VBTCService.RequestWithdrawal()");
                    return (false, $"TX Signature Failed. SCUID: {scUID}");
                }

                withdrawalTx.Signature = signature;

                // Verify transaction
                var result = await TransactionValidatorService.VerifyTX(withdrawalTx);
                if (result.Item1 && concurrencyActive)
                    result = CheckPendingWithdrawalDebits(withdrawalTx);
                if (result.Item1)
                {
                    if (await TransactionData.SendOwn(withdrawalTx, requestorAddress, withdrawalTx.Fee + withdrawalTx.Amount) is { } notSent)
                        return (false, TransactionData.NotSentMessage(withdrawalTx, notSent));
                    SCLogUtility.Log($"vBTC V2 Withdrawal Request TX Success. SCUID: {scUID}, TxHash: {withdrawalTx.Hash}", "VBTCService.RequestWithdrawal()");
                    return (true, withdrawalTx.Hash);
                }
                else
                {
                    SCLogUtility.Log($"vBTC V2 Withdrawal Request TX Verify Failed: {scUID}. Result: {result.Item2}", "VBTCService.RequestWithdrawal()");
                    return (false, $"TX Verify Failed: {result.Item2}");
                }
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 Withdrawal Request Error: {ex.Message}", "VBTCService.RequestWithdrawal()");
                return (false, $"Error: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// Local wallet admission: this request together with the requester's other pending transactions must not
        /// debit more than it holds on any contract (the same SameBlockDebitGuard rule peers apply at admission).
        /// With several requests allowed open at once, two requests from one wallet can otherwise both pass VerifyTX,
        /// which reads committed state only.
        /// </summary>
        private static (bool, string) CheckPendingWithdrawalDebits(Transaction withdrawalTx)
        {
            try
            {
                var pending = TransactionData.GetPool().Find(x => x.FromAddress == withdrawalTx.FromAddress && x.Hash != withdrawalTx.Hash).ToList();
                var (ok, reason) = SameBlockDebitGuard.CheckAgainstPending(withdrawalTx, pending);
                return ok ? (true, string.Empty) : (false, $"Together with this address's pending transactions the withdrawal exceeds its balance: {reason}");
            }
            catch (Exception ex)
            {
                return (false, $"Pending-balance check failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Data.Function marker for a vBTC V2 multi-contract withdrawal request. Distinct from the
        /// single-shape "VBTCWithdrawalRequest()" so the two can never collide.
        /// </summary>
        public const string MultiWithdrawalFunction = "VBTCWithdrawalRequestMultiV2()";

        /// <summary>
        /// Consensus cap on Inputs entries in one multi-contract withdrawal request. Lower than the
        /// transfer cap on purpose: every input is a separate FROST ceremony AND a separate Bitcoin
        /// transaction with its own miner fee, so a wide fan-out is expensive for the user and slow
        /// to settle. The 30kb TX size cap also bounds it, but an explicit count is deterministic.
        /// </summary>
        public const int MaxMultiWithdrawalInputs = 10;

        /// <summary>
        /// Per-contract vBTC outflows of a committed/candidate VBTC_V2_WITHDRAWAL_REQUEST, for the
        /// per-contract mempool conflict guard and local availability math: multi-shaped Data
        /// (multi Function, no top-level ContractUID) yields one entry per input; anything else
        /// yields the single-shape (ContractUID, Amount) pair. A hybrid Data (multi Function PLUS
        /// top-level ContractUID) deliberately parses as single — that matches how pre-gate nodes
        /// validate/apply it, and post-gate the validator rejects the hybrid shape outright.
        /// Empty list on parse failure. Mirrors <see cref="GetVbtcV2TransferOutflows"/>. From
        /// <see cref="Globals.SameBlockReadsHeight"/> (judged at <paramref name="height"/>, the tip + 1 when not given) read as
        /// the request's own rules read it. With <paramref name="asWritten"/> every string is kept as written at any height: for
        /// what a node decides for itself, never for a verdict on a block.
        /// </summary>
        public static List<(string ScUid, decimal Amount)> GetVbtcV2WithdrawalOutflows(Transaction tx, long? height = null, bool asWritten = false)
        {
            var judged = height ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            var outflows = new List<(string, decimal)>();
            try
            {
                if (tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST || string.IsNullOrEmpty(tx.Data))
                    return outflows;

                var jobj = asWritten ? ConsensusData.ParseObjectNoDates(tx.Data)
                    : judged >= Globals.SameBlockReadsHeight ? ConsensusData.ParseObjectNoDates(tx.Data, judged) : TextReads.ObjectParse(tx.Data);
                var function = jobj["Function"]?.ToObject<string>();
                var scUID = jobj["ContractUID"]?.ToObject<string>();

                if (function == MultiWithdrawalFunction && string.IsNullOrEmpty(scUID))
                {
                    var inputs = jobj["Inputs"]?.ToObject<List<VBTCV2MultiWithdrawalInput>>();
                    if (inputs != null)
                    {
                        foreach (var input in inputs)
                        {
                            if (!string.IsNullOrEmpty(input.SCUID) && input.Amount > 0)
                                outflows.Add((input.SCUID, input.Amount));
                        }
                    }
                    return outflows;
                }

                var amount = jobj["Amount"]?.ToObject<decimal?>();
                if (!string.IsNullOrEmpty(scUID) && amount.HasValue && amount.Value > 0)
                    outflows.Add((scUID, amount.Value));
            }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { } // that one is this node's own, and the answer is kept
            return outflows;
        }

        /// <summary>
        /// Request withdrawal of a total vBTC amount to ONE Bitcoin address, auto-allocated across
        /// every contract the requestor holds spendable balance on, as a single VFX transaction
        /// (one nonce, one VFX fee). Falls back to the plain single-contract path when one contract
        /// covers the amount.
        ///
        /// Each allocated contract is a separate Bitcoin vault, so completion later pays out one
        /// Bitcoin transaction per contract (see <see cref="CompleteWithdrawalMulti"/>) — the user
        /// pays N miner fees and the payout can settle partially. That is the deliberate trade for
        /// keeping one vault per Bitcoin transaction, which FROST authorization requires.
        /// Reserve (xRBX) requestors are not supported — consensus denies them withdrawals outright.
        /// </summary>
        public static async Task<(bool Success, string Result, List<VBTCV2MultiWithdrawalInput>? Allocations)> RequestWithdrawalMulti(
            string requestorAddress, string btcAddress, decimal totalAmount, int feeRate)
        {
            try
            {
                if (requestorAddress.StartsWith("xRBX"))
                    return (false, "Reserve accounts cannot request BTC withdrawals. Move the vBTC to a normal VFX address first.", null);

                if (totalAmount <= 0)
                    return (false, "Amount must be greater than zero.", null);

                if (totalAmount != Math.Round(totalAmount, 8))
                    return (false, "Amount cannot have more than 8 decimal places.", null);

                if (feeRate <= 0)
                    return (false, "Fee rate must be greater than zero.", null);

                var account = AccountData.GetSingleAccount(requestorAddress);
                if (account == null)
                    return (false, $"Account not found: {requestorAddress}", null);

                btcAddress = btcAddress.ToBTCAddressNormalize();

                var currentHeight = Globals.LastBlock?.Height ?? 0;

                var (planOk, planError, allocations) = await BuildWithdrawalAllocationPlan(requestorAddress, totalAmount);
                if (!planOk)
                    return (false, planError, null);

                // Every allocation is its own Bitcoin transaction paying its own fee.
                var multiConcurrencyActive = WithdrawalConcurrencyActive(NextBlockHeight);
                if (multiConcurrencyActive)
                {
                    foreach (var allocation in allocations)
                    {
                        var floorError = WithdrawalRequestFloorError(allocation.Amount, feeRate, $"Withdrawal share from contract {allocation.SCUID}", allocation.SCUID);
                        if (floorError != null)
                            return (false, $"{floorError} (The total was split across {allocations.Count} contracts; each share pays its own Bitcoin fee.)", allocations);
                    }
                }

                if (allocations.Count == 1)
                {
                    // One vault covers it — use the plain single-contract path (keeps the on-chain
                    // shape simple).
                    var singleResult = await RequestWithdrawal(allocations[0].SCUID, requestorAddress, btcAddress, totalAmount, feeRate);
                    return (singleResult.Item1, singleResult.Item2, allocations);
                }

                if (allocations.Count > MaxMultiWithdrawalInputs)
                    return (false, $"Withdrawal would require {allocations.Count} contract inputs (max {MaxMultiWithdrawalInputs}). Withdraw a smaller amount or split it across several requests.", null);

                var txData = BuildMultiWithdrawalTxData(requestorAddress, btcAddress, totalAmount, feeRate, allocations);

                var withdrawalTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = requestorAddress,
                    ToAddress = requestorAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(requestorAddress),
                    TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    Data = txData
                };

                withdrawalTx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(withdrawalTx);
                withdrawalTx.Build();

                var privateKey = account.GetPrivKey;
                var publicKey = account.PublicKey;
                if (privateKey == null)
                    return (false, $"Private key was null for account {requestorAddress}", null);

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(withdrawalTx.Hash, privateKey, publicKey);
                if (signature == "ERROR")
                    return (false, "TX Signature Failed.", null);

                withdrawalTx.Signature = signature;

                var result = await TransactionValidatorService.VerifyTX(withdrawalTx);
                if (result.Item1 && multiConcurrencyActive)
                    result = CheckPendingWithdrawalDebits(withdrawalTx);
                if (result.Item1)
                {
                    if (await TransactionData.SendOwn(withdrawalTx, requestorAddress, withdrawalTx.Fee + withdrawalTx.Amount) is { } notSent)
                        return (false, TransactionData.NotSentMessage(withdrawalTx, notSent), null);

                    SCLogUtility.Log($"vBTC V2 Multi Withdrawal Request TX Success. Inputs: {allocations.Count}, TxHash: {withdrawalTx.Hash}", "VBTCService.RequestWithdrawalMulti()");
                    return (true, withdrawalTx.Hash, allocations);
                }

                SCLogUtility.Log($"vBTC V2 Multi Withdrawal Request TX Verify Failed: {result.Item2}", "VBTCService.RequestWithdrawalMulti()");
                return (false, $"TX Verify Failed: {result.Item2}", null);
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 Multi Withdrawal Request Error: {ex.Message}", "VBTCService.RequestWithdrawalMulti()");
                return (false, $"Error: {ApiErrorText.For(ex)}", null);
            }
        }

        /// <summary>
        /// Greedy allocation of a total withdrawal across the contracts this address can actually
        /// withdraw from right now: largest available balance first (deterministic tie-break on
        /// SCUID) so the withdrawal uses the fewest vaults — and therefore the fewest Bitcoin
        /// transactions and miner fees. Before VbtcWithdrawalConcurrencyHeight, contracts consensus
        /// would reject the requestor on (an active request on the contract, the repeat-request
        /// cooldown, a request already pending in our mempool) are skipped; from it, the requester's
        /// own pending requests are subtracted from what each contract has left for it instead.
        ///
        /// Candidate discovery reads the LOCAL VBTCContractV2 table, so this only sees contracts
        /// this node knows about. Callers serving a remote signer (the raw/offline endpoints)
        /// should let that wallet supply its own Inputs and validate them with
        /// <see cref="ValidateWithdrawalAllocations"/>, which reads the state trei and therefore
        /// works for any contract on any node.
        /// </summary>
        public static async Task<(bool Ok, string Error, List<VBTCV2MultiWithdrawalInput> Allocations)> BuildWithdrawalAllocationPlan(
            string requestorAddress, decimal totalAmount)
        {
            var allocations = new List<VBTCV2MultiWithdrawalInput>();
            var currentHeight = WithdrawalGateHeight(null);
            var concurrencyActive = WithdrawalConcurrencyActive(NextBlockHeight);

            // Before VbtcWithdrawalConcurrencyHeight any pending request locks its contract (skip those). From it,
            // only this requester's own pending requests matter, and they reduce what the contract has left for it.
            var pendingContracts = new HashSet<string>(StringComparer.Ordinal);
            var ownPendingByContract = new Dictionary<string, decimal>(StringComparer.Ordinal);
            try
            {
                var pool = TransactionData.GetPool();
                foreach (var ptx in pool.Find(x => x.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST).ToList())
                {
                    foreach (var (scUid, amt) in GetVbtcV2WithdrawalOutflows(ptx))
                    {
                        pendingContracts.Add(scUid);
                        if (ptx.FromAddress == requestorAddress)
                            ownPendingByContract[scUid] = (ownPendingByContract.TryGetValue(scUid, out var sum) ? sum : 0M) + amt;
                    }
                }
            }
            catch { }

            var candidates = new List<(string ScUid, decimal Available)>();
            // The address's contracts from chain state: the local VBTCContractV2 table holds only this node's wallet's
            // contracts, so for a web wallet served by another node (raw builders) its balances were invisible.
            var (allRead, notGoneOver) = await ForEachVaultThatCanPay(requestorAddress, async (scUid, spendable) =>
            {
                if (!concurrencyActive)
                {
                    if (pendingContracts.Contains(scUid))
                        return;
                    if (VBTCWithdrawalRequest.HasActiveContractRequest(scUid, currentHeight, includeLocalOnlyRows: true))
                        return;
                    if (VBTCWithdrawalRequest.IsRequestorInRepeatCooldown(requestorAddress, scUid, currentHeight))
                        return;
                }

                var balResult = await spendable();
                if (!balResult.success)
                    return;

                var available = Math.Round(balResult.availableBalance - (concurrencyActive && ownPendingByContract.TryGetValue(scUid, out var ownPending) ? ownPending : 0M), 8);
                if (available > 0)
                    candidates.Add((scUid, available));
            });

            if (!candidates.Any())
                return (false, "No spendable vBTC balance found for this address." + notGoneOver, allocations);

            candidates = candidates
                .OrderByDescending(c => c.Available)
                .ThenBy(c => c.ScUid, StringComparer.Ordinal)
                .ToList();

            var remaining = totalAmount;
            foreach (var candidate in candidates)
            {
                if (remaining <= 0)
                    break;

                var useAmount = Math.Round(Math.Min(remaining, candidate.Available), 8);
                if (useAmount < 0.00000001M)
                    continue;

                allocations.Add(new VBTCV2MultiWithdrawalInput { SCUID = candidate.ScUid, Amount = useAmount });
                remaining -= useAmount;
            }

            if (remaining > 0)
            {
                var totalAvailable = candidates.Sum(c => c.Available);
                return (false, $"Insufficient combined vBTC balance. Available: {totalAvailable}, Requested: {totalAmount}" + notGoneOver, allocations);
            }
            if (!allRead && allocations.Count > 1)
                return (false, MayTakeFewer + NotAllRead(allRead), allocations);

            return (true, string.Empty, allocations);
        }

        /// <summary>
        /// Preflight for CALLER-SUPPLIED allocations (the raw/offline flow, where the remote wallet
        /// knows its own holdings and this node may hold no local record of those contracts). Mirrors
        /// the consensus rules in TransactionValidatorService so the wallet learns the problem before
        /// it signs, and reads balances from the STATE TREI — available on every node, unlike the
        /// local contract table <see cref="BuildWithdrawalAllocationPlan"/> enumerates.
        /// </summary>
        public static async Task<(bool Ok, string Error)> ValidateWithdrawalAllocations(
            string requestorAddress, List<VBTCV2MultiWithdrawalInput>? inputs, decimal totalAmount, int feeRate = 0)
        {
            var concurrencyActive = WithdrawalConcurrencyActive(NextBlockHeight);
            if (inputs == null || !inputs.Any())
                return (false, "Inputs cannot be empty for multi-contract vBTC withdrawal.");

            if (inputs.Count > MaxMultiWithdrawalInputs)
                return (false, $"Multi-contract vBTC withdrawal exceeds the maximum of {MaxMultiWithdrawalInputs} inputs.");

            if (LedgerIntegrityRules.HasDuplicateContract(inputs.Select(x => x.SCUID)))
                return (false, "Multi-contract vBTC withdrawal inputs must reference distinct contracts.");

            decimal sum = 0M;
            foreach (var input in inputs)
            {
                if (string.IsNullOrEmpty(input.SCUID))
                    return (false, "Input SCUID cannot be null for multi-contract vBTC withdrawal.");
                if (input.Amount <= 0)
                    return (false, "Input amounts must be greater than zero for multi-contract vBTC withdrawal.");
                if (input.Amount != Math.Round(input.Amount, 8))
                    return (false, "Input amounts cannot have more than 8 decimal places for multi-contract vBTC withdrawal.");
                if (concurrencyActive)
                {
                    var floorError = WithdrawalRequestFloorError(input.Amount, feeRate, $"Multi-contract vBTC withdrawal input {input.SCUID}", input.SCUID);
                    if (floorError != null)
                        return (false, floorError);
                }
                sum += input.Amount;
            }

            if (totalAmount != sum)
                return (false, "TotalAmount must equal the sum of input amounts for multi-contract vBTC withdrawal.");

            var currentHeight = WithdrawalGateHeight(null);

            foreach (var input in inputs)
            {
                if (SmartContractStateTrei.GetSmartContractState(input.SCUID) == null)
                    return (false, $"vBTC V2 contract not found in state trei: {input.SCUID}");

                // NEW-10: the exact stored UID, as consensus requires (the preflight said Success for an upper-case alias).
                var inexact = LedgerIntegrityRules.InexactReference(input.SCUID);
                if (inexact != null)
                    return (false, inexact);

                if (!concurrencyActive && VBTCWithdrawalRequest.HasActiveContractRequest(input.SCUID, currentHeight, includeLocalOnlyRows: false))
                    return (false, $"A withdrawal is already in progress for contract {input.SCUID}; try again once it completes.");

                if (!concurrencyActive && VBTCWithdrawalRequest.IsRequestorInRepeatCooldown(requestorAddress, input.SCUID, currentHeight))
                    return (false, $"Requestor {requestorAddress} is in the repeat-request cooldown for contract {input.SCUID}.");

                var balResult = await TryGetAvailableTransparentVbtcBalance(input.SCUID, requestorAddress);
                if (!balResult.success)
                    return (false, balResult.error ?? $"Balance lookup failed for contract {input.SCUID}.");

                if (balResult.availableBalance < input.Amount)
                    return (false, $"Insufficient vBTC balance for withdrawal input {input.SCUID}. Available: {balResult.availableBalance}, Requested: {input.Amount}");

                if (Attestation.BtcLegacyFreeze.IsFrozen(input.SCUID, NextBlockHeight))
                    return (false, $"No vBTC can be withdrawn from {input.SCUID}: the vault is frozen.");
            }

            return (true, string.Empty);
        }

        /// <summary>
        /// The signed Data payload of a multi-contract withdrawal REQUEST. Shared by the local
        /// wallet path and the raw/offline builder so both produce the identical on-chain shape —
        /// if these ever diverge, an offline-signed TX validates differently from a locally signed
        /// one. UniqueId is carried so a RequestWithdrawalRaw pre-registration row is UPDATED at
        /// mine time rather than duplicated; validators ignore fields they do not know.
        /// </summary>
        public static string BuildMultiWithdrawalTxData(
            string requestorAddress, string btcAddress, decimal totalAmount, int feeRate,
            List<VBTCV2MultiWithdrawalInput> allocations, string? uniqueId = null)
            => JsonConvert.SerializeObject(new
            {
                Function = MultiWithdrawalFunction,
                RequestorAddress = requestorAddress,
                BTCAddress = btcAddress,
                TotalAmount = totalAmount,
                FeeRate = feeRate,
                Inputs = allocations,
                UniqueId = !string.IsNullOrEmpty(uniqueId) ? uniqueId : null
            });

        /// <summary>Per-contract outcome of a multi-contract withdrawal completion.</summary>
        public class MultiWithdrawalCompletionResult
        {
            public string SmartContractUID { get; set; } = "";
            public decimal Amount { get; set; }
            /// <summary>The share is paid (as <see cref="Paid"/>). False while it is being paid: a caller that records a payout on it records none early.</summary>
            public bool Success { get; set; }
            /// <summary>
            /// The share's payment is recorded (its transaction is <see cref="BTCTxHash"/>): on a vault the chain watches,
            /// Bitcoin has confirmed it; on an older vault, its Bitcoin transaction was sent and its completion recorded
            /// (Status Pending_BTC on the call that sent it). The field the single-contract completion answers with.
            /// </summary>
            public bool Paid { get; set; }
            /// <summary>
            /// Where the share stands, in the words of the single-contract completion: Completed, Pending_BTC (an older
            /// vault's share sent by this call), Awaiting_BTC_Confirmation (its Bitcoin transaction is fixed:
            /// <see cref="PinnedBTCTransactionHash"/>), Awaiting_BTC_Transaction (waiting for the vault's coins), Closed
            /// (refunded), Failed (retry it), or Unknown (no such request).
            /// </summary>
            public string Status { get; set; } = "";
            public string? VFXTxHash { get; set; }
            /// <summary>The Bitcoin transaction that paid the share; null until it is paid.</summary>
            public string? BTCTxHash { get; set; }
            /// <summary>
            /// A share being paid: the Bitcoin transaction fixed for it, which pays it once Bitcoin confirms it. Until then
            /// a fee raise can replace it or a release give it up, so it is named apart from <see cref="BTCTxHash"/>.
            /// </summary>
            public string? PinnedBTCTransactionHash { get; set; }
            public string? ErrorMessage { get; set; }
            /// <summary>True when the contract's share was already completed before this call.</summary>
            public bool AlreadyComplete { get; set; }
            /// <summary>
            /// The share is not paid yet and nothing is wrong: its Bitcoin transaction is being fixed, signed or confirmed
            /// (a vault the chain watches), or awaits its first confirmation; ask again later. Success is false until
            /// Bitcoin has paid.
            /// </summary>
            public bool BeingPaid { get; set; }
            /// <summary>
            /// The share was closed without being paid (cancelled, expired, void, released) and its vBTC returned to
            /// the requester. It will never be paid: not a success, and not something to retry.
            /// </summary>
            public bool Refunded { get; set; }
        }

        /// <summary>
        /// The Status of a share this call tried to complete. A watched vault's share that succeeds was completed by
        /// Bitcoin. An older vault's share that succeeds had its Bitcoin transaction sent by this call, so it is
        /// Pending_BTC, as the single-contract completion answers.
        /// </summary>
        internal static string ShareStatus(bool success, bool watched, bool beingPaid, string? pinned) =>
            success ? (watched ? "Completed" : "Pending_BTC")
            : !beingPaid ? "Failed" : pinned != null ? "Awaiting_BTC_Confirmation" : "Awaiting_BTC_Transaction";

        /// <summary>
        /// Complete every outstanding share of a (possibly multi-contract) withdrawal request, and say where each stands.
        /// A share on a vault the chain watches needs nothing: its Bitcoin transaction is fixed by the chain, signed by
        /// the vault's signers and completed when Bitcoin confirms it, so it is reported (paid, or being paid with its
        /// pinned transaction). A share on an older vault runs its own FROST ceremony, broadcasts its own Bitcoin
        /// transaction and mines its own VBTC_V2_WITHDRAWAL_COMPLETE.
        ///
        /// Deliberately NOT all-or-nothing, mirroring the bridge BTC-exit executor: one vault's
        /// ceremony failing (unreachable validators, Electrum blip, thin UTXO set) must not strand
        /// the vaults that can pay. Failed shares stay open and are simply retried by calling this
        /// again — each share is independently pinned, so a retry re-signs the identical Bitcoin
        /// transaction rather than racing a second one.
        /// </summary>
        public static async Task<(bool AllSucceeded, List<MultiWithdrawalCompletionResult> Results)> CompleteWithdrawalMulti(
            string withdrawalRequestHash)
        {
            var results = new List<MultiWithdrawalCompletionResult>();

            var rows = VBTCWithdrawalRequest.GetAllByTransactionHash(withdrawalRequestHash);
            if (!rows.Any())
            {
                results.Add(new MultiWithdrawalCompletionResult
                {
                    Success = false,
                    Status = "Unknown",
                    ErrorMessage = $"Withdrawal request not found for hash: {withdrawalRequestHash}"
                });
                return (false, results);
            }

            foreach (var row in rows)
            {
                if (row.IsCompleted)
                {
                    // IsCompleted also marks a share that was closed and refunded. Only Completed was paid: reporting
                    // the other as a success told a caller polling this route that Bitcoin had been sent when none was.
                    var paid = row.Status == VBTCWithdrawalStatus.Completed;
                    results.Add(new MultiWithdrawalCompletionResult
                    {
                        SmartContractUID = row.SmartContractUID,
                        Amount = row.Amount,
                        Success = paid,
                        Paid = paid,
                        Status = paid ? "Completed" : "Closed",
                        AlreadyComplete = paid,
                        Refunded = !paid,
                        BTCTxHash = paid ? row.BTCTxHash : null,
                        ErrorMessage = paid ? null : $"This share was closed without being paid ({row.Status}); its vBTC was returned to the requester. No Bitcoin was or will be sent for it.",
                    });
                    continue;
                }

                try
                {
                    var (success, vfxTxHash, btcTxHash, error, _) = await CompleteWithdrawal(row.SmartContractUID, withdrawalRequestHash);
                    var beingPaid = !success && Attestation.BtcVaultView.IsInTheChainsHands(error);
                    // Being paid on a fixed transaction: the service names it (a watched vault's pin, or a reclaim
                    // awaiting its first confirmation); waiting for the vault's coins, it names none.
                    var pinned = beingPaid && !string.IsNullOrEmpty(btcTxHash) ? btcTxHash : null;

                    results.Add(new MultiWithdrawalCompletionResult
                    {
                        SmartContractUID = row.SmartContractUID,
                        Amount = row.Amount,
                        Success = success,
                        Paid = success,
                        Status = ShareStatus(success, Attestation.BtcAttestBalance.IsAttestedVault(row.SmartContractUID), beingPaid, pinned),
                        VFXTxHash = success ? vfxTxHash : null,
                        BTCTxHash = success ? btcTxHash : null,
                        PinnedBTCTransactionHash = pinned,
                        ErrorMessage = success ? null : error,
                        BeingPaid = beingPaid,
                    });

                    if (!success && !Attestation.BtcVaultView.IsInTheChainsHands(error))
                    {
                        SCLogUtility.Log($"Multi withdrawal share failed for contract {row.SmartContractUID} of request {withdrawalRequestHash}: {error}. Other shares continue; retry this one by calling CompleteWithdrawalMulti again.",
                            "VBTCService.CompleteWithdrawalMulti()");
                    }
                }
                catch (Exception ex)
                {
                    results.Add(new MultiWithdrawalCompletionResult
                    {
                        SmartContractUID = row.SmartContractUID,
                        Amount = row.Amount,
                        Success = false,
                        Status = "Failed",
                        ErrorMessage = $"Error: {ex.Message}"
                    });
                }
            }

            var allSucceeded = results.All(r => r.Success);
            SCLogUtility.Log($"Multi withdrawal completion for {withdrawalRequestHash}: {results.Count(r => r.Success)}/{results.Count} share(s) paid.",
                "VBTCService.CompleteWithdrawalMulti()");

            return (allSucceeded, results);
        }

        /// <summary>
        /// Complete withdrawal by coordinating FROST signing and broadcasting Bitcoin transaction
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <param name="withdrawalRequestHash">Hash of withdrawal request transaction</param>
        /// <returns>Completion transaction hash and Bitcoin transaction hash</returns>
        public static async Task<(bool Success, string VFXTxHash, string BTCTxHash, string ErrorMessage, FROST.Models.FrostCeremonyOutcome? Ceremony)> CompleteWithdrawal(
            string scUID, string withdrawalRequestHash,
            decimal? delegatedAmount = null, string? delegatedBTCDestination = null, int? delegatedFeeRate = null,
            bool signOnly = false,
            FROST.Models.PreSignedLeaderAuth? preSignedAuth = null)
        {
            try
            {
                // A vault the chain watches: the vault's signers pay a withdrawal on their own and Bitcoin completes
                // it. Nothing is signed or sent from here; the caller is told where the withdrawal stands.
                if (Attestation.BtcAttestBalance.IsAttestedVault(scUID))
                {
                    var stands = Attestation.BtcVaultView.Completion(scUID, withdrawalRequestHash);
                    return (stands.Success, stands.VfxTxHash, stands.BtcTxHash, stands.Success ? "" : stands.Message, null);
                }

                // A vault the chain does not watch: its signers refuse every withdrawal of it, so no ceremony is started.
                if (FROST.FrostSigningAuthorization.UnwatchedVaultRefusal(scUID) is { } unwatched)
                {
                    SCLogUtility.Log($"Withdrawal {withdrawalRequestHash} on {scUID} is not signed: {unwatched}", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, string.Empty, unwatched, null);
                }

                // Unified MPC: Any VFX wallet owner can now coordinate FROST signing directly.
                // The leader check in FrostStartup.cs has been relaxed to accept any valid VFX
                // signature, and FrostMPCService signs with AddressSignature (owner's key).

                // Get contract — try local DB first, fall back to State Trei for remote validators
                var vbtcContract = VBTCContractV2.GetContract(scUID);
                bool hasLocalContract = vbtcContract != null;

                // If local DB doesn't have the contract (e.g. remote validator node), reconstruct
                // the needed data from the State Trei + SmartContractMain which all nodes share.
                string depositAddress = null;
                int totalRegisteredValidators = 0;
                long lastValidatorActivityBlock = 0;
                List<string> snapshotAddresses = null; // DKG participant addresses from the contract

                if (vbtcContract != null)
                {
                    depositAddress = vbtcContract.DepositAddress;
                    totalRegisteredValidators = vbtcContract.TotalRegisteredValidators;
                    lastValidatorActivityBlock = vbtcContract.LastValidatorActivityBlock;
                    
                    // Try to get snapshot from local contract first
                    // If not available locally, we'll try State Trei below
                }
                
                // Always try to resolve the snapshot from State Trei (authoritative source for DKG participants)
                {
                    var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                    if (scStateTreiRec != null && !string.IsNullOrEmpty(scStateTreiRec.ContractData))
                    {
                        try
                        {
                            var scMainDecompile = SmartContractMain.ReadStored(scStateTreiRec);
                            if (scMainDecompile?.Features != null)
                            {
                                var tknzFeature = scMainDecompile.Features
                                    .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                                    .Select(x => x.FeatureFeatures)
                                    .FirstOrDefault();

                                if (tknzFeature is TokenizationV2Feature tknz)
                                {
                                    // Each name once: the chain compares the list with the key ceremony's participants as a set.
                                    snapshotAddresses = VBTCContractV2.RecordedValidators(tknz.ValidatorAddressesSnapshot);
                                    
                                    // If we didn't have a local contract, fill in from State Trei
                                    if (vbtcContract == null)
                                    {
                                        depositAddress = tknz.DepositAddress;
                                        totalRegisteredValidators = snapshotAddresses.Count;
                                        lastValidatorActivityBlock = tknz.ProofBlockHeight;
                                        SCLogUtility.Log($"Resolved from State Trei — DepositAddress: {depositAddress}, Validators: {totalRegisteredValidators}, ActivityBlock: {lastValidatorActivityBlock}", "VBTCService.CompleteWithdrawal()");
                                    }
                                }
                            }
                        }
                        catch (Exception decompileEx)
                        {
                            SCLogUtility.Log($"Failed to decompile contract from State Trei: {decompileEx.Message}", "VBTCService.CompleteWithdrawal()");
                        }
                    }
                    else if (vbtcContract == null)
                    {
                        SCLogUtility.Log($"Smart contract state not found in State Trei and no local contract: {scUID}", "VBTCService.CompleteWithdrawal()");
                        return (false, string.Empty, string.Empty, $"vBTC V2 contract not found in local DB or State Trei: {scUID}", null);
                    }
                }

                if (string.IsNullOrEmpty(depositAddress))
                {
                    SCLogUtility.Log($"Deposit address is empty for contract: {scUID}", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, string.Empty, $"Deposit address not found for contract: {scUID}", null);
                }

                // FIND-003 FIX: Look up withdrawal request using per-user tracking.
                // VBTCWithdrawalRequest is a local DB record — remote validators may not have it if
                // StateData hasn't saved it yet or if the TX was processed differently on that node.
                // When the local lookup fails, fall back to delegated params passed from the requesting node.
                // Contract-scoped: a multi-contract REQUEST mints one row per input under this same
                // hash, and this call completes exactly ONE of them (its own Bitcoin transaction).
                var withdrawalRequest = VBTCWithdrawalRequest.GetByTransactionHash(withdrawalRequestHash, scUID);
                var isTransientRequest = withdrawalRequest == null; // synthesized rows have no DB home for pinned-build persistence
                if (withdrawalRequest == null)
                {
                    // Check if we have delegated withdrawal details from the requesting node
                    if (delegatedAmount.HasValue && delegatedAmount.Value > 0 && !string.IsNullOrEmpty(delegatedBTCDestination))
                    {
                        SCLogUtility.Log($"Withdrawal request not in local DB for hash: {withdrawalRequestHash}. Using delegated params: Amount={delegatedAmount.Value}, Dest={delegatedBTCDestination}, FeeRate={delegatedFeeRate}", 
                            "VBTCService.CompleteWithdrawal()");
                        
                        // Create a transient withdrawal request from delegated data (not saved to DB)
                        withdrawalRequest = new VBTCWithdrawalRequest
                        {
                            TransactionHash = withdrawalRequestHash,
                            SmartContractUID = scUID,
                            Amount = delegatedAmount.Value,
                            BTCDestination = delegatedBTCDestination,
                            FeeRate = delegatedFeeRate ?? 10,
                            IsCompleted = false,
                            Status = VBTCWithdrawalStatus.Requested
                        };
                    }
                    else
                    {
                        SCLogUtility.Log($"Withdrawal request not found for hash: {withdrawalRequestHash} and no delegated params provided", "VBTCService.CompleteWithdrawal()");
                        return (false, string.Empty, string.Empty, $"Withdrawal request not found for hash: {withdrawalRequestHash}", null);
                    }
                }

                // Validate the request is not already completed
                if (withdrawalRequest.IsCompleted)
                {
                    SCLogUtility.Log($"Withdrawal request already completed: {withdrawalRequestHash}", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, string.Empty, $"Withdrawal request already completed: {withdrawalRequestHash}", null);
                }

                if (!await FROST.FrostSigningAuthorization.WaitForRequestToSettleAsync(withdrawalRequest.RequestBlockHeight))
                    return (false, string.Empty, string.Empty, "The node is closing: nothing was signed. Complete the withdrawal again once it runs.", null);

                // Reclaim deferral (VbtcWithdrawalConcurrencyHeight): this withdrawal's tx took back coins of a
                // withheld transaction, which could still replace it until it confirms, so its COMPLETE waits.
                if (!signOnly && !isTransientRequest && !string.IsNullOrEmpty(withdrawalRequest.CompleteAfterBtcTxId))
                {
                    var (deferredAction, deferredMessage) = await ResolveDeferredCompletion(withdrawalRequest, depositAddress);
                    if (deferredAction == DeferredCompletionAction.Submit)
                        return await SubmitWithdrawalCompletion(scUID, withdrawalRequestHash, withdrawalRequest,
                            withdrawalRequest.Amount, withdrawalRequest.BTCDestination, withdrawalRequest.CompleteAfterBtcTxId!, vbtcContract);
                    if (deferredAction == DeferredCompletionAction.Wait)
                        return (false, string.Empty, withdrawalRequest.CompleteAfterBtcTxId!, deferredMessage, null);
                    // Rebuild: our tx lost to the withheld one (which paid ITS withdrawal); build a new one below.
                }

                // A request whose amount cannot cover the smallest withdrawal tx at its own fee rate can never be
                // paid (the builder refuses it on every attempt). Say so now, and point at the only way out.
                // Requests mined before VbtcWithdrawalConcurrencyHeight's fee floor can be like this.
                if (!isTransientRequest)
                {
                    var unpayable = GetUnpayableWithdrawalMessage(withdrawalRequest);
                    if (unpayable != null)
                    {
                        SCLogUtility.Log($"Withdrawal {withdrawalRequestHash} on {scUID} can never be paid; not starting a ceremony.", "VBTCService.CompleteWithdrawal()");
                        return (false, string.Empty, string.Empty, unpayable, null);
                    }
                }

                // ============================================================
                // FROST INTEGRATION: Execute Bitcoin Withdrawal Transaction
                // ============================================================
                
                SCLogUtility.Log($"Starting FROST withdrawal for contract {scUID}", "VBTCService.CompleteWithdrawal()");

                // Get validators for FROST signing — use the contract's DKG snapshot (only those validators
                // hold FROST key shares), filtered by the registry (to get IPs) and reachability probe.
                var allRegistryValidators = VBTCValidatorRegistry.GetActiveValidators();
                if (allRegistryValidators == null || !allRegistryValidators.Any())
                {
                    SCLogUtility.Log($"No active validators in registry for FROST signing", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, string.Empty, "No active validators in registry for FROST signing", null);
                }

                // Filter to only validators from the contract's DKG snapshot (they hold the key shares)
                List<VBTCValidator> snapshotValidators;
                if (snapshotAddresses != null && snapshotAddresses.Any())
                {
                    var snapshotSet = new HashSet<string>(snapshotAddresses);
                    snapshotValidators = allRegistryValidators.Where(v => snapshotSet.Contains(v.ValidatorAddress)).ToList();
                    SCLogUtility.Log($"[FROST Signing] Filtered to {snapshotValidators.Count} snapshot validators " +
                        $"(from {allRegistryValidators.Count} registry, {snapshotAddresses.Count} in snapshot)", "VBTCService.CompleteWithdrawal()");
                }
                else
                {
                    // Fallback: no snapshot — use PUBLIC validators only (§7.2: never pull S3C
                    // validators into a legacy public contract).
                    snapshotValidators = VBTCValidatorRegistry.GetPublicValidators();
                    SCLogUtility.Log($"[FROST Signing] WARNING: No snapshot addresses found for contract {scUID}. " +
                        $"Using all {allRegistryValidators.Count} registry validators (legacy fallback)", "VBTCService.CompleteWithdrawal()");
                }

                if (!snapshotValidators.Any())
                {
                    SCLogUtility.Log($"No snapshot validators found in registry for FROST signing. " +
                        $"Snapshot had {snapshotAddresses?.Count ?? 0} addresses but none matched active registry.", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, string.Empty, "No DKG snapshot validators are currently active in the registry", null);
                }

                // Probe reachability — only contact validators that are actually online
                var validators = await FrostMPCService.ProbeValidatorReachability(snapshotValidators);
                if (!validators.Any())
                {
                    SCLogUtility.Log($"No reachable validators for FROST signing (0/{snapshotValidators.Count} responded to health check)", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, string.Empty, $"No reachable validators for FROST signing (0/{snapshotValidators.Count} snapshot validators online)", null);
                }

                // Use the snapshot total (not registry total) for threshold calculation
                int snapshotTotal = snapshotAddresses?.Count ?? totalRegisteredValidators;

                // Calculate DYNAMIC adjusted threshold based on validator availability
                int adjustedThreshold = VBTCThresholdCalculator.CalculateAdjustedThreshold(
                    snapshotTotal,
                    validators.Count,
                    lastValidatorActivityBlock,
                    Globals.LastBlock.Height
                );
                
                // Calculate required validators based on adjusted threshold
                int requiredValidators = VBTCThresholdCalculator.CalculateRequiredValidators(adjustedThreshold, validators.Count);
                
                // Log threshold information
                string thresholdInfo = VBTCThresholdCalculator.GetThresholdExplanation(
                    snapshotTotal,
                    validators.Count,
                    lastValidatorActivityBlock,
                    Globals.LastBlock.Height
                );
                SCLogUtility.Log($"Threshold calculation (snapshot-based): {thresholdInfo}", "VBTCService.CompleteWithdrawal()");
                
                if (validators.Count < requiredValidators)
                {
                    SCLogUtility.Log($"Insufficient reachable validators. Have: {validators.Count}, Need: {requiredValidators} " +
                        $"(Adjusted threshold: {adjustedThreshold}%, Snapshot: {snapshotTotal})", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, string.Empty, $"Insufficient reachable validators. Have: {validators.Count}, Need: {requiredValidators} (Adjusted threshold: {adjustedThreshold}%)", null);
                }

                // Withdrawal details come from THIS request's row (keyed by request hash + contract). The contract's
                // single Active* slot holds whichever request was mined last, so with several requests open on one
                // contract it would pay this withdrawal with another holder's amount and destination. It is only a
                // fallback for a row that carries no details.
                decimal withdrawalAmount;
                string btcDestination;

                if (withdrawalRequest.Amount > 0 && !string.IsNullOrEmpty(withdrawalRequest.BTCDestination))
                {
                    withdrawalAmount = withdrawalRequest.Amount;
                    btcDestination = withdrawalRequest.BTCDestination;
                }
                else if (hasLocalContract
                    && vbtcContract!.ActiveWithdrawalRequestHash == withdrawalRequestHash
                    && vbtcContract.ActiveWithdrawalAmount.HasValue && vbtcContract.ActiveWithdrawalAmount.Value > 0
                    && !string.IsNullOrEmpty(vbtcContract.ActiveWithdrawalBTCDestination))
                {
                    SCLogUtility.Log($"Withdrawal request row has no details; using the contract's Active* fields for this same request. Amount: {vbtcContract.ActiveWithdrawalAmount}, Dest: {vbtcContract.ActiveWithdrawalBTCDestination}",
                        "VBTCService.CompleteWithdrawal()");
                    withdrawalAmount = vbtcContract.ActiveWithdrawalAmount.Value;
                    btcDestination = vbtcContract.ActiveWithdrawalBTCDestination;
                }
                else
                {
                    SCLogUtility.Log($"Invalid withdrawal details in both contract and request record", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, string.Empty, "Invalid withdrawal details — amount/destination not found in contract or request record", null);
                }
                long feeRate = withdrawalRequest.FeeRate != 0 ? withdrawalRequest.FeeRate : 10; // Default fee rate (sats/vB) - TODO: Get from withdrawal request

                // ── FIND-028 retry determinism ─────────────────────────────────────────────
                // If a previous attempt already announced a tx for this withdrawal, reuse it
                // verbatim (validators allow idempotent same-sighash re-signs). A rebuild that
                // selects a different equal-value UTXO — or a different input order — changes
                // the sighashes and is correctly refused by the validators' sighash pin.
                string? pinnedUnsignedTxHex = null;
                List<PinnedWithdrawalCoin>? pinnedCoins = null;
                HashSet<string>? preferredOutpoints = null;

                if (!string.IsNullOrEmpty(withdrawalRequest.PinnedUnsignedTxHex) && !string.IsNullOrEmpty(withdrawalRequest.PinnedCoinsJson))
                {
                    var parsedPinnedCoins = JsonConvert.DeserializeObject<List<PinnedWithdrawalCoin>>(withdrawalRequest.PinnedCoinsJson);
                    if (parsedPinnedCoins is { Count: > 0 })
                    {
                        // Stale-pin escape: reuse only while ≥1 pinned outpoint is still unspent.
                        // If ALL are gone, the pinned tx either CONFIRMED (this withdrawal is
                        // already paid — never sign another tx for it) or was conflicted away
                        // (safe to rebuild fresh). Inconclusive lookups → reuse (always safe) —
                        // including an UNKNOWN confirmation answer: rebuilding on "Electrum couldn't
                        // tell" produced a non-conflicting tx that pin-holding validators 409'd.
                        var pinLookup = await BitcoinTransactionService.GetTaprootUTXOs(depositAddress);
                        var anyPinnedUnspent = pinLookup.Success && parsedPinnedCoins.Any(c =>
                            pinLookup.Utxos.Any(u => $"{u.TxHash}:{u.TxPos}".ToLowerInvariant() == c.ToOutpointKey()));

                        // The pinned transaction's own id: LastSignedBtcTxId is written only after a broadcast reported
                        // success, so a broadcast that timed out but went through left it empty and the paid withdrawal
                        // read as "conflicted away" (rebuilt, and the rebuild refused by the validators holding the pin).
                        var pinnedTxId = PinnedTxIdOf(withdrawalRequest.PinnedUnsignedTxHex, withdrawalRequest.LastSignedBtcTxId);
                        int? pinnedTxConfirmations = string.IsNullOrEmpty(pinnedTxId) ? null : 0; // no id at all: unknown, so reuse
                        if (pinLookup.Success && !anyPinnedUnspent && !string.IsNullOrEmpty(pinnedTxId))
                        {
                            // "Paid" submits the completion, which no block validation re-asks Bitcoin about: two hosts
                            // must agree. One host alone reads as unknown, so the pinned transaction is reused (not rebuilt).
                            pinnedTxConfirmations = await BitcoinTransactionService.GetAgreedConfirmations(pinnedTxId);
                        }

                        var disposition = DecidePinnedTxDisposition(pinLookup.Success, anyPinnedUnspent, pinnedTxConfirmations);
                        switch (disposition)
                        {
                            case PinnedReuseDecision.ReusePinned:
                                pinnedUnsignedTxHex = withdrawalRequest.PinnedUnsignedTxHex;
                                pinnedCoins = parsedPinnedCoins;
                                SCLogUtility.Log($"Reusing pinned unsigned tx for withdrawal {withdrawalRequestHash} ({parsedPinnedCoins.Count} input(s)).", "VBTCService.CompleteWithdrawal()");
                                break;

                            case PinnedReuseDecision.AlreadyPaid:
                                SCLogUtility.Log($"Withdrawal {withdrawalRequestHash} already paid on-chain as {pinnedTxId} ({pinnedTxConfirmations} conf) — refusing to sign a second tx.", "VBTCService.CompleteWithdrawal()");
                                // Paid, but its completion never reached the chain (the coordinator stopped between
                                // broadcast and COMPLETE). Nothing is signed again: record the completion with the
                                // confirmed transaction. This is also where a cancellation rejected for a signed,
                                // confirmed transaction ends.
                                if (!signOnly && !isTransientRequest && !string.IsNullOrEmpty(pinnedTxId))
                                {
                                    SCLogUtility.Log($"Submitting the completion of withdrawal {withdrawalRequestHash} for confirmed Bitcoin tx {pinnedTxId}.", "VBTCService.CompleteWithdrawal()");
                                    return await SubmitWithdrawalCompletion(scUID, withdrawalRequestHash, withdrawalRequest, withdrawalAmount, btcDestination, pinnedTxId, vbtcContract);
                                }
                                return (false, string.Empty, pinnedTxId ?? string.Empty,
                                    $"{AlreadyPaidMarker} The previously signed Bitcoin tx {pinnedTxId} for this withdrawal is already confirmed on-chain — this withdrawal is paid. Record its completion with GetRawCompleteWithdrawalTxData (BTCTransactionHash = {pinnedTxId}) instead of re-signing.", null);

                            case PinnedReuseDecision.RebuildFresh:
                                SCLogUtility.Log($"Pinned tx for withdrawal {withdrawalRequestHash} was conflicted away on-chain (all pinned outpoints spent, {pinnedTxId ?? "n/a"} known-unconfirmed) — clearing pin and rebuilding.", "VBTCService.CompleteWithdrawal()");
                                withdrawalRequest.PinnedUnsignedTxHex = null;
                                withdrawalRequest.PinnedCoinsJson = null;
                                if (!isTransientRequest)
                                    ClearPinnedBuild(withdrawalRequestHash, scUID, deferredToo: false);
                                break;
                        }
                    }
                }

                var concurrencyActive = WithdrawalConcurrencyActive(NextBlockHeight);
                HashSet<string>? excludedOutpoints = null;
                HashSet<string> liveOutpoints = new HashSet<string>();
                HashSet<string> reclaimOutpoints = new HashSet<string>();
                // A reclaim build is never made for a delegated/bridge-exit call (no row to carry the deferral).
                var allowReclaim = !isTransientRequest;
                // A reused pinned build keeps the reclaim intent it was built with.
                var isReclaim = pinnedUnsignedTxHex != null && withdrawalRequest.CompleteAfterConfirmation;

                if (pinnedUnsignedTxHex == null && concurrencyActive)
                {
                    // Concurrency: build only from coins no other withdrawal's signed tx holds (validators refuse
                    // the rest). Coins of a withheld tx (reclaimable) are held back too, and used only if the free
                    // coins cannot cover this withdrawal.
                    var (pinsAnswered, pins) = await FrostMPCService.FetchContractPins(scUID, validators);
                    var otherPins = pins.Where(p => !string.Equals(p.WithdrawalRequestHash, withdrawalRequestHash, StringComparison.OrdinalIgnoreCase)).ToList();
                    liveOutpoints = otherPins.Where(p => !p.Reclaimable).SelectMany(p => p.Outpoints).ToHashSet();
                    reclaimOutpoints = otherPins.Where(p => p.Reclaimable).SelectMany(p => p.Outpoints).Where(o => !liveOutpoints.Contains(o)).ToHashSet();
                    excludedOutpoints = liveOutpoints.Concat(reclaimOutpoints).ToHashSet();
                    if (!pinsAnswered)
                        SCLogUtility.Log($"No validator served /frost/pins for {scUID}; building without exclusions (a refusal will name held coins).", "VBTCService.CompleteWithdrawal()");
                    else if (excludedOutpoints.Count > 0)
                        SCLogUtility.Log($"Excluding {excludedOutpoints.Count} coin(s) held by {otherPins.Count} other withdrawal(s) on {scUID} ({reclaimOutpoints.Count} reclaimable).", "VBTCService.CompleteWithdrawal()");
                }
                else if (pinnedUnsignedTxHex == null)
                {
                    // Conflict-preference: if an EARLIER request for this contract left a pinned,
                    // unresolved tx behind, prefer its outpoints so our new tx conflicts with any
                    // outstanding validator pin (the condition under which a different withdrawal
                    // is allowed to sign — and the guarantee that at most one tx ever confirms).
                    var priorPinned = VBTCWithdrawalRequest.GetLatestPinnedForContract(scUID);
                    if (priorPinned != null && priorPinned.TransactionHash != withdrawalRequestHash && !string.IsNullOrEmpty(priorPinned.PinnedCoinsJson))
                    {
                        var priorCoins = JsonConvert.DeserializeObject<List<PinnedWithdrawalCoin>>(priorPinned.PinnedCoinsJson);
                        if (priorCoins is { Count: > 0 })
                        {
                            preferredOutpoints = priorCoins.Select(c => c.ToOutpointKey()).ToHashSet();
                            SCLogUtility.Log($"Preferring {preferredOutpoints.Count} outpoint(s) pinned by prior request {priorPinned.TransactionHash} for contract {scUID}.", "VBTCService.CompleteWithdrawal()");
                        }
                    }
                }

                // Execute FROST withdrawal (build + sign; broadcast only if not signOnly)
                // Use the withdrawal requestor's address as the FROST coordinator/leader —
                // they already proved token ownership during the withdrawal request step.
                var coordinatorAddress = withdrawalRequest.RequestorAddress;
                SCLogUtility.Log($"Executing FROST withdrawal: {withdrawalAmount} BTC to {btcDestination} (signOnly={signOnly}, coordinator={coordinatorAddress})", "VBTCService.CompleteWithdrawal()");

                Task<(bool Success, string TxHash, string SignedTxHex, string ErrorMessage, FROST.Models.FrostCeremonyOutcome? Ceremony)> RunWithdrawal(
                    HashSet<string>? preferred, HashSet<string>? excluded, bool reclaimBuild) =>
                    BitcoinTransactionService.ExecuteFROSTWithdrawal(
                        depositAddress,
                        btcDestination,
                        withdrawalAmount,
                        feeRate,
                        scUID,
                        validators,
                        adjustedThreshold,
                        broadcast: !signOnly,
                        coordinatorAddress: coordinatorAddress,
                        withdrawalRequestHash: withdrawalRequestHash,  // FIND-028: Validator-side dedup
                        preSignedAuth: preSignedAuth,
                        pinnedUnsignedTxHex: pinnedUnsignedTxHex,
                        pinnedCoins: pinnedCoins,
                        persistPinnedBuild: isTransientRequest ? null : (hex, coins) => PersistPinnedBuild(withdrawalRequestHash, scUID, hex, coins, reclaimBuild),
                        preferredOutpoints: preferred,
                        excludedOutpoints: excluded,
                        onSigned: isTransientRequest ? null : (txid, hex) =>
                        {
                            // Before broadcast: a coordinator that dies after broadcasting still waits for the
                            // confirmation on restart, and one that dies before can rebroadcast.
                            if (reclaimBuild || isReclaim)
                                PersistDeferredCompletion(withdrawalRequestHash, scUID, txid, hex);
                        });

                var btcResult = await RunWithdrawal(preferredOutpoints, excludedOutpoints, reclaimBuild: false);

                // Free coins cannot cover it but a withheld tx's coins can: take those back. Validators sign this only
                // for pins they also find reclaimable, and COMPLETE waits for this tx to confirm (the withheld tx could
                // otherwise replace it after this withdrawal completed).
                if (!btcResult.Success && pinnedUnsignedTxHex == null && allowReclaim && reclaimOutpoints.Count > 0
                    && btcResult.ErrorMessage.Contains(BitcoinTransactionService.PinnedCoinsShortfallMarker))
                {
                    SCLogUtility.Log($"Free coins cannot cover withdrawal {withdrawalRequestHash}; reclaiming {reclaimOutpoints.Count} coin(s) of withheld transaction(s) on {scUID}.", "VBTCService.CompleteWithdrawal()");
                    isReclaim = true;
                    btcResult = await RunWithdrawal(reclaimOutpoints, liveOutpoints, reclaimBuild: true);
                    if (!btcResult.Success)
                        isReclaim = false;
                }

                if (!btcResult.Success)
                {
                    SCLogUtility.Log($"Bitcoin transaction failed: {btcResult.ErrorMessage}", "VBTCService.CompleteWithdrawal()");

                    // Local-only observability: record what/when/why the last signing attempt failed
                    // on the stored request. Never touches IsCompleted/Status=Completed semantics.
                    RecordSigningFailureOnRequest(withdrawalRequestHash, scUID, btcResult.Ceremony);

                    return (false, string.Empty, string.Empty, $"Bitcoin transaction failed: {btcResult.ErrorMessage}", btcResult.Ceremony);
                }

                string btcTxHash = btcResult.TxHash;
                string signedTxHex = btcResult.SignedTxHex;
                SCLogUtility.Log($"FROST signing successful. TxHash: {btcTxHash}, SignedTxHex length: {signedTxHex?.Length ?? 0}", "VBTCService.CompleteWithdrawal()");

                // Persist the signed BTC txid on the stored request (local-only). If the caller dies
                // between signing and completion, this is the only durable pointer to the outstanding
                // signed transaction — a future watcher can use it to detect an out-of-band broadcast.
                PersistSignedBtcTxId(withdrawalRequestHash, scUID, btcTxHash);

                // signOnly mode: Return the signed TX hex without broadcasting or creating VFX TX.
                // The caller (wallet node) will handle broadcast and VFX completion TX. A reclaim build is
                // recorded on the row (CompleteAfterBtcTxId): the raw COMPLETE builder waits for its confirmation.
                if (signOnly)
                {
                    SCLogUtility.Log($"signOnly mode: returning signed TX hex to caller. TxHash: {btcTxHash}" + (isReclaim ? " (reclaim: complete after it confirms)" : ""), "VBTCService.CompleteWithdrawal()");
                    return (true, string.Empty, signedTxHex, string.Empty, null);
                }

                if (isReclaim)
                {
                    SCLogUtility.Log($"Reclaim tx {btcTxHash} broadcast for withdrawal {withdrawalRequestHash}; COMPLETE deferred until it confirms.", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, btcTxHash, AwaitingConfirmationMessage(btcTxHash, "broadcast"), null);
                }

                return await SubmitWithdrawalCompletion(scUID, withdrawalRequestHash, withdrawalRequest, withdrawalAmount, btcDestination, btcTxHash, vbtcContract);
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 Withdrawal Complete Error: {ex.Message}", "VBTCService.CompleteWithdrawal()");
                return (false, string.Empty, string.Empty, $"Error: {ApiErrorText.For(ex)}", null);
            }
        }

        /// <summary>
        /// Coins of the contract that other withdrawals' signed transactions hold, as the contract's validators report
        /// them: Live (never spend) and Reclaimable (withheld; spend only when the free coins cannot cover the
        /// withdrawal). The same split CompleteWithdrawal builds with, for callers that must predict its build
        /// (PrepareCompleteWithdrawalRaw). Empty sets before VbtcWithdrawalConcurrencyHeight.
        /// </summary>
        public static async Task<(HashSet<string> Live, HashSet<string> Reclaimable)> GetHeldCoins(string scUID, string withdrawalRequestHash)
        {
            var live = new HashSet<string>();
            var reclaimable = new HashSet<string>();
            if (!WithdrawalConcurrencyActive(NextBlockHeight))
                return (live, reclaimable);
            try
            {
                var scState = SmartContractStateTrei.GetSmartContractState(scUID);
                if (scState == null || string.IsNullOrEmpty(scState.ContractData))
                    return (live, reclaimable);
                var feature = SmartContractMain.ReadStored(scState)?.Features?
                    .Where(x => x.FeatureName == FeatureName.TokenizationV2).Select(x => x.FeatureFeatures).FirstOrDefault() as TokenizationV2Feature;
                var snapshot = new HashSet<string>(feature?.ValidatorAddressesSnapshot ?? new List<string>());
                var validators = VerifiedXCore.Bitcoin.FROST.UnlistedSeats.WithListed()
                    .Where(v => snapshot.Count == 0 || snapshot.Contains(v.ValidatorAddress)).ToList();

                var (_, pins) = await FrostMPCService.FetchContractPins(scUID, validators);
                var others = pins.Where(p => !string.Equals(p.WithdrawalRequestHash, withdrawalRequestHash, StringComparison.OrdinalIgnoreCase)).ToList();
                live = others.Where(p => !p.Reclaimable).SelectMany(p => p.Outpoints).ToHashSet();
                reclaimable = others.Where(p => p.Reclaimable).SelectMany(p => p.Outpoints).Where(o => !live.Contains(o)).ToHashSet();
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"Held-coin lookup failed for {scUID}: {ex.Message}", "VBTCService.GetHeldCoins()");
            }
            return (live, reclaimable);
        }

        /// <summary>Prefix of the result for a withdrawal whose Bitcoin tx confirmed but whose completion a web wallet must still record.</summary>
        public const string AlreadyPaidMarker = "[ALREADY-PAID]";

        /// <summary>Prefix of the CompleteWithdrawal result for a reclaim tx whose COMPLETE waits for its confirmation.</summary>
        public const string AwaitingConfirmationMarker = "[AWAITING-BTC-CONFIRMATION]";

        private static string AwaitingConfirmationMessage(string btcTxHash, string state) =>
            $"{AwaitingConfirmationMarker} Bitcoin transaction {btcTxHash} {state}. It takes back coins a withheld withdrawal was holding, so this withdrawal is completed on VFX only after it confirms (a node wallet does this automatically; otherwise call CompleteWithdrawal again).";

        public enum DeferredCompletionAction { Submit, Wait, Rebuild }

        /// <summary>
        /// Next step for a reclaim withdrawal whose COMPLETE waits for its own tx (CompleteAfterBtcTxId): submit once
        /// it confirms (two hosts); wait while it is in a mempool (two hosts; rebroadcasting the stored signed tx when fewer
        /// know it); rebuild when it can never confirm (the withheld tx won: an input is spent by a transaction proven
        /// confirmed against the attested headers), whatever a server says of the reclaim itself — the fields
        /// are then cleared, and validators allow a new tx on the same evidence.
        /// </summary>
        internal static async Task<(DeferredCompletionAction Action, string Message)> ResolveDeferredCompletion(VBTCWithdrawalRequest row, string depositAddress)
        {
            var txid = row.CompleteAfterBtcTxId!;

            if (HasPendingCompletion(row.TransactionHash, row.SmartContractUID))
                return (DeferredCompletionAction.Wait, $"The completion for withdrawal {row.TransactionHash} is already in the mempool.");

            // The completion is submitted only once two hosts have the reclaim in a block: one server's word submitted it
            // while the withheld transaction could still replace the reclaim, and the completion then stood unpaid.
            var seen = await BitcoinTransactionService.GetTransactionConfirmationsCorroborated(txid);
            if (seen.Confirmed >= BitcoinTransactionService.ConfirmationAgreementRequired)
                return (DeferredCompletionAction.Submit, string.Empty);

            // Whether it can never confirm is read from the attested Bitcoin view, whatever a server says of the reclaim
            // itself; and it waits in a mempool only as two hosts say. One server's answer alone held off the rebuild.
            var coins = string.IsNullOrEmpty(row.PinnedCoinsJson)
                ? new List<PinnedWithdrawalCoin>()
                : JsonConvert.DeserializeObject<List<PinnedWithdrawalCoin>>(row.PinnedCoinsJson) ?? new List<PinnedWithdrawalCoin>();
            var (verdict, detail) = await BitcoinTransactionService.GetOutpointSpendVerdict(depositAddress, coins.Select(c => c.ToOutpointKey()), txid);
            if (verdict == BitcoinTransactionService.OutpointSpendVerdict.SpentByConfirmed)
            {
                SCLogUtility.Log($"Reclaim tx {txid} for withdrawal {row.TransactionHash} can never confirm ({detail}); rebuilding.", "VBTCService.ResolveDeferredCompletion()");
                row.CompleteAfterConfirmation = false;
                row.CompleteAfterBtcTxId = null;
                row.DeferredSignedTxHex = null;
                row.PinnedUnsignedTxHex = null;
                row.PinnedCoinsJson = null;
                ClearPinnedBuild(row.TransactionHash, row.SmartContractUID, deferredToo: true);
                return (DeferredCompletionAction.Rebuild, string.Empty);
            }

            if (seen.Known >= BitcoinTransactionService.ConfirmationAgreementRequired)
                return (DeferredCompletionAction.Wait, AwaitingConfirmationMessage(txid, "is in the mempool, waiting for its first confirmation"));

            // Known to fewer than two hosts: never broadcast (coordinator died after signing), evicted, or replaced.
            if (!string.IsNullOrEmpty(row.DeferredSignedTxHex) && verdict == BitcoinTransactionService.OutpointSpendVerdict.NotSpentByConfirmed)
            {
                var rebroadcast = await BitcoinTransactionService.BroadcastTransaction(NBitcoin.Transaction.Parse(row.DeferredSignedTxHex, Globals.BTCNetwork));
                return (DeferredCompletionAction.Wait, AwaitingConfirmationMessage(txid, rebroadcast.Success ? "was not seen by two Electrum hosts and has been rebroadcast" : $"was not seen by two Electrum hosts; rebroadcast failed ({rebroadcast.ErrorMessage})"));
            }

            return (DeferredCompletionAction.Wait, AwaitingConfirmationMessage(txid, $"is not known to two Electrum hosts yet ({detail})"));
        }

        /// <summary>True when a WITHDRAWAL_COMPLETE for this request and contract is already in the local mempool.</summary>
        private static bool HasPendingCompletion(string withdrawalRequestHash, string scUID)
        {
            try
            {
                return TransactionData.GetPool().Find(x => x.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE).ToList()
                    .Any(x =>
                    {
                        try
                        {
                            var j = JObject.Parse(x.Data);
                            return j["WithdrawalRequestHash"]?.ToObject<string>() == withdrawalRequestHash && j["ContractUID"]?.ToObject<string>() == scUID;
                        }
                        catch { return false; }
                    });
            }
            catch { return false; }
        }

        /// <summary>
        /// Signs and submits the VFX WITHDRAWAL_COMPLETE for a withdrawal whose Bitcoin tx is out (and, for a reclaim,
        /// confirmed). Signed by the requester's local account.
        /// </summary>
        private static async Task<(bool Success, string VFXTxHash, string BTCTxHash, string ErrorMessage, FROST.Models.FrostCeremonyOutcome? Ceremony)> SubmitWithdrawalCompletion(
            string scUID, string withdrawalRequestHash, VBTCWithdrawalRequest withdrawalRequest,
            decimal withdrawalAmount, string btcDestination, string btcTxHash, VBTCContractV2? vbtcContract)
        {
            try
            {
                var hasLocalContract = vbtcContract != null;

                // Use validator address or first available account for transaction creation
                string fromAddress = withdrawalRequest.RequestorAddress;

                var account = AccountData.GetSingleAccount(fromAddress);
                if (account == null)
                {
                    SCLogUtility.Log($"Account not found: {fromAddress}", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, btcTxHash, $"Account not found: {fromAddress}", null);
                }

                // Create transaction data (use resolved withdrawal details, not contract Active* fields which may be null)
                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCWithdrawalComplete()",
                    ContractUID = scUID,
                    WithdrawalRequestHash = withdrawalRequestHash,
                    BTCTransactionHash = btcTxHash,
                    Amount = withdrawalAmount,
                    Destination = btcDestination
                });

                // Build transaction — self-transaction by the validator recording the withdrawal completion
                var completionTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = fromAddress,
                    ToAddress = fromAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(fromAddress),
                    TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE,
                    Data = txData
                };

                // BURN-EXIT FIX: Bridge/withdrawal-complete transactions MUST remain fee-free.
                // The previous call to FeeCalcService.CalculateTXFee(...) was overwriting Fee = 0.0M
                // with a non-zero value which broke consensus on fee-free TX types and caused
                // validator balance checks to reject casters that don't have a funded wallet.
                completionTx.Fee = 0M.ToNormalizeDecimal();

                // Build and sign transaction
                completionTx.Build();
                var txHash = completionTx.Hash;
                
                var privateKey = account.GetPrivKey;
                var publicKey = account.PublicKey;

                if (privateKey == null)
                {
                    SCLogUtility.Log($"Private key was null for account {fromAddress}", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, btcTxHash, $"Private key was null for account {fromAddress}", null);
                }

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(txHash, privateKey, publicKey);
                if (signature == "ERROR")
                {
                    SCLogUtility.Log($"TX Signature Failed. SCUID: {scUID}", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, btcTxHash, $"TX Signature Failed. SCUID: {scUID}", null);
                }

                completionTx.Signature = signature;

                // Verify transaction
                var result = await TransactionValidatorService.VerifyTX(completionTx);
                if (result.Item1)
                {
                    // The Bitcoin is out. A completion this node's own mempool refuses goes nowhere, and the withdrawal stays open
                    // until it is completed again: said so, and not answered as completed with the hash of a transaction nobody has.
                    if (await TransactionData.SendOwn(completionTx, fromAddress, completionTx.Fee + completionTx.Amount) is { } notSent)
                    {
                        SCLogUtility.Log($"vBTC V2 Withdrawal Complete TX not sent. SCUID: {scUID}, BTCTxHash: {btcTxHash}: {notSent}", "VBTCService.CompleteWithdrawal()");
                        return (false, string.Empty, btcTxHash, $"The withdrawal's Bitcoin transaction {btcTxHash} was sent, but its completion is not recorded: {notSent.TrimEnd('.')}. Complete the withdrawal again to record it; it is not paid a second time.", null);
                    }

                    // Phase 5: Update activity tracking after successful withdrawal (only if local contract exists)
                    if (hasLocalContract && vbtcContract != null)
                        RecordValidatorActivity(vbtcContract, Globals.LastBlock.Height);
                    
                    SCLogUtility.Log($"vBTC V2 Withdrawal Complete TX Success. SCUID: {scUID}, TxHash: {completionTx.Hash}, BTCTxHash: {btcTxHash}", "VBTCService.CompleteWithdrawal()");
                    return (true, completionTx.Hash, btcTxHash, string.Empty, null);
                }
                else
                {
                    SCLogUtility.Log($"vBTC V2 Withdrawal Complete TX Verify Failed: {scUID}. Result: {result.Item2}", "VBTCService.CompleteWithdrawal()");
                    return (false, string.Empty, btcTxHash, $"TX Verify Failed: {result.Item2}", null);
                }
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 Withdrawal Complete Error: {ex.Message}", "VBTCService.CompleteWithdrawal()");
                return (false, string.Empty, string.Empty, $"Error: {ApiErrorText.For(ex)}", null);
            }
        }

        internal static void RecordValidatorActivity(VBTCContractV2 contract, long height)
        {
            contract.LastValidatorActivityBlock = height;
            VBTCContractV2.SaveValidatorActivity(contract);
            SCLogUtility.Log($"Updated LastValidatorActivityBlock to {height}", "VBTCService.CompleteWithdrawal()");
        }

        /// <summary>
        /// Local-only observability write: stamps the stored withdrawal request with the last
        /// signing failure's code/session/time. Purely informational for UIs and support — never
        /// touches IsCompleted or completion Status values (those are consensus-adjacent).
        /// </summary>
        private static void RecordSigningFailureOnRequest(string withdrawalRequestHash, string scUID, FROST.Models.FrostCeremonyOutcome? ceremony)
        {
            try
            {
                VBTCWithdrawalRequest.UpdateLocalFields(withdrawalRequestHash, scUID, storedRequest =>
                {
                    storedRequest.LastSigningFailureCode = ceremony?.FailureCode.ToString() ?? "Unknown";
                    storedRequest.LastSigningFailureAt = TimeUtil.GetTime();
                    storedRequest.LastSigningSessionId = ceremony?.SessionId ?? string.Empty;
                });
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"Failed to record signing failure on request {withdrawalRequestHash}: {ex.Message}", "VBTCService.RecordSigningFailureOnRequest()");
            }
        }

        /// <summary>
        /// What to do with a withdrawal's previously-pinned (announced) unsigned tx.
        /// </summary>
        public enum PinnedReuseDecision
        {
            /// <summary>Re-sign the identical pinned tx (idempotent under the validators' sighash pin).</summary>
            ReusePinned,
            /// <summary>The pinned tx confirmed — this withdrawal is already paid; never sign another tx for it.</summary>
            AlreadyPaid,
            /// <summary>The pinned tx was definitively conflicted away — safe to clear the pin and build fresh.</summary>
            RebuildFresh
        }

        /// <summary>
        /// FIND-028 stale-pin escape, as a pure function (no I/O) so the rule is unit-testable.
        /// The critical case: pinned outpoints all gone + confirmation lookup UNKNOWN (null) must
        /// REUSE, not rebuild. The old code collapsed "Electrum couldn't answer" into confs==0 and
        /// rebuilt a fresh NON-conflicting tx — which validators holding the pin correctly 409
        /// (FIND-028), deadlocking the withdrawal until their pin cleared. Reuse is always safe:
        /// re-signing the identical tx is idempotent under the validators' sighash rules.
        /// </summary>
        /// <summary>
        /// The id of a pinned withdrawal transaction, from its unsigned bytes: the vault's inputs are Taproot, and an id
        /// does not cover the witness, so the signed transaction has this id. Falls back to the id recorded at signing.
        /// </summary>
        internal static string? PinnedTxIdOf(string? pinnedUnsignedTxHex, string? lastSignedBtcTxId)
        {
            if (!string.IsNullOrEmpty(pinnedUnsignedTxHex))
            {
                try { return NBitcoin.Transaction.Parse(pinnedUnsignedTxHex, Globals.BTCNetwork ?? NBitcoin.Network.Main).GetHash().ToString(); }
                catch { }
            }
            return string.IsNullOrEmpty(lastSignedBtcTxId) ? null : lastSignedBtcTxId;
        }

        public static PinnedReuseDecision DecidePinnedTxDisposition(bool utxoLookupSucceeded, bool anyPinnedOutpointUnspent, int? pinnedTxConfirmations)
        {
            // Inconclusive UTXO view, or the pinned tx can still confirm as-is → reuse it verbatim.
            if (!utxoLookupSucceeded || anyPinnedOutpointUnspent)
                return PinnedReuseDecision.ReusePinned;

            if (pinnedTxConfirmations >= 1)
                return PinnedReuseDecision.AlreadyPaid;

            // All pinned outpoints spent, and no server could say whether OUR tx is what spent them
            // → unknown; keep reusing until a definitive answer arrives.
            if (pinnedTxConfirmations == null)
                return PinnedReuseDecision.ReusePinned;

            // Definitive: outpoints gone AND the pinned tx is known-unconfirmed → conflicted away.
            return PinnedReuseDecision.RebuildFresh;
        }

        /// <summary>
        /// Local-only: drops the stored request's pinned build (and its deferred completion), on the row as it is now. A
        /// request object held across a Bitcoin lookup may predate the row's cancellation or completion; saving it whole
        /// wrote its old status back over the closed row.
        /// </summary>
        private static void ClearPinnedBuild(string withdrawalRequestHash, string scUID, bool deferredToo)
        {
            try
            {
                VBTCWithdrawalRequest.UpdateLocalFields(withdrawalRequestHash, scUID, storedRequest =>
                {
                    storedRequest.PinnedUnsignedTxHex = null;
                    storedRequest.PinnedCoinsJson = null;
                    if (deferredToo)
                    {
                        storedRequest.CompleteAfterConfirmation = false;
                        storedRequest.CompleteAfterBtcTxId = null;
                        storedRequest.DeferredSignedTxHex = null;
                    }
                });
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"Failed to clear pinned build on request {withdrawalRequestHash}: {ex.Message}", "VBTCService.ClearPinnedBuild()");
            }
        }

        /// <summary>
        /// FIND-028: persist the exact unsigned tx (and its coins) about to be announced to the
        /// validators, so any retry re-signs the identical sighashes instead of rebuilding.
        /// Written BEFORE the first announce; local-only, never consensus-read.
        /// </summary>
        private static void PersistPinnedBuild(string withdrawalRequestHash, string scUID, string unsignedTxHex, List<PinnedWithdrawalCoin> coins, bool reclaimBuild = false)
        {
            try
            {
                VBTCWithdrawalRequest.UpdateLocalFields(withdrawalRequestHash, scUID, storedRequest =>
                {
                    storedRequest.PinnedUnsignedTxHex = unsignedTxHex;
                    storedRequest.PinnedCoinsJson = JsonConvert.SerializeObject(coins);
                    // A retry reuses this exact tx, so it must keep waiting for confirmation too.
                    storedRequest.CompleteAfterConfirmation = reclaimBuild;
                    storedRequest.CompleteAfterBtcTxId = null;
                    storedRequest.DeferredSignedTxHex = null;
                });
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"Failed to persist pinned build on request {withdrawalRequestHash}: {ex.Message}", "VBTCService.PersistPinnedBuild()");
            }
        }

        /// <summary>
        /// Reclaim: record the signed tx this withdrawal's COMPLETE waits for (txid) and its signed hex (rebroadcast
        /// after a crash). Written before broadcast. Local-only, never consensus-read.
        /// </summary>
        private static void PersistDeferredCompletion(string withdrawalRequestHash, string scUID, string btcTxId, string signedTxHex)
        {
            try
            {
                VBTCWithdrawalRequest.UpdateLocalFields(withdrawalRequestHash, scUID, storedRequest =>
                {
                    storedRequest.CompleteAfterConfirmation = true;
                    storedRequest.CompleteAfterBtcTxId = btcTxId;
                    storedRequest.DeferredSignedTxHex = signedTxHex;
                });
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"Failed to persist deferred completion on request {withdrawalRequestHash}: {ex.Message}", "VBTCService.PersistDeferredCompletion()");
            }
        }

        /// <summary>
        /// Local-only: persist the signed BTC txid on the stored request so a signed-but-unbroadcast
        /// transaction remains traceable if the caller (e.g. a web wallet) dies before completing.
        /// </summary>
        private static void PersistSignedBtcTxId(string withdrawalRequestHash, string scUID, string btcTxHash)
        {
            try
            {
                if (string.IsNullOrEmpty(btcTxHash))
                    return;

                VBTCWithdrawalRequest.UpdateLocalFields(withdrawalRequestHash, scUID, storedRequest => storedRequest.LastSignedBtcTxId = btcTxHash);
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"Failed to persist signed BTC txid on request {withdrawalRequestHash}: {ex.Message}", "VBTCService.PersistSignedBtcTxId()");
            }
        }

        /// <summary>
        /// Cancel an active withdrawal request for a vBTC V2 contract.
        /// Only the original requestor can cancel their own withdrawal.
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <param name="requestorAddress">Address that originally requested the withdrawal</param>
        /// <param name="withdrawalRequestHash">Hash of the withdrawal request transaction to cancel</param>
        /// <returns>Success flag and message</returns>
        public static async Task<(bool, string)> CancelWithdrawal(string scUID, string requestorAddress, string withdrawalRequestHash)
        {
            try
            {
                // Get account and validate
                var account = AccountData.GetSingleAccount(requestorAddress);
                if (account == null)
                {
                    SCLogUtility.Log($"Account not found: {requestorAddress}", "VBTCService.CancelWithdrawal()");
                    return (false, $"Account not found: {requestorAddress}");
                }

                // Verify the withdrawal request exists and belongs to this user. Contract-scoped:
                // a multi-contract request has one row per contract under this hash, and a cancel
                // targets exactly one of them.
                var existingRequest = VBTCWithdrawalRequest.GetByTransactionHash(withdrawalRequestHash, scUID);
                if (existingRequest == null)
                {
                    SCLogUtility.Log($"Withdrawal request not found: {withdrawalRequestHash}", "VBTCService.CancelWithdrawal()");
                    return (false, $"Withdrawal request not found: {withdrawalRequestHash}");
                }

                if (existingRequest.RequestorAddress != requestorAddress)
                {
                    SCLogUtility.Log($"Requestor address mismatch. Expected: {existingRequest.RequestorAddress}, Got: {requestorAddress}", "VBTCService.CancelWithdrawal()");
                    return (false, "Only the original withdrawal requestor can cancel this withdrawal.");
                }

                if (existingRequest.IsCompleted)
                {
                    SCLogUtility.Log($"Withdrawal already completed/cancelled: {withdrawalRequestHash}", "VBTCService.CancelWithdrawal()");
                    return (false, "Cannot cancel an already completed or cancelled withdrawal.");
                }

                // Create transaction data
                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCWithdrawalCancel()",
                    ContractUID = scUID,
                    WithdrawalRequestHash = withdrawalRequestHash
                });

                // Build transaction — self-transaction from the requestor
                var cancelTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = requestorAddress,
                    ToAddress = requestorAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(requestorAddress),
                    TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
                    Data = txData
                };

                cancelTx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(cancelTx);

                // Build and sign transaction
                cancelTx.Build();
                var txHash = cancelTx.Hash;

                var privateKey = account.GetPrivKey;
                var publicKey = account.PublicKey;

                if (privateKey == null)
                {
                    SCLogUtility.Log($"Private key was null for account {requestorAddress}", "VBTCService.CancelWithdrawal()");
                    return (false, $"Private key was null for account {requestorAddress}");
                }

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(txHash, privateKey, publicKey);
                if (signature == "ERROR")
                {
                    SCLogUtility.Log($"TX Signature Failed. SCUID: {scUID}", "VBTCService.CancelWithdrawal()");
                    return (false, $"TX Signature Failed. SCUID: {scUID}");
                }

                cancelTx.Signature = signature;

                // Verify transaction
                var result = await TransactionValidatorService.VerifyTX(cancelTx);
                if (result.Item1)
                {
                    // A validator does not take the cancellation of a withdrawal it signed a payment for: said here, not after it was sent.
                    if (VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.CancellationRefusal(cancelTx) is { } signedFor) return (false, signedFor);
                    if (await TransactionData.SendOwn(cancelTx, requestorAddress, cancelTx.Fee + cancelTx.Amount) is { } notSent)
                        return (false, TransactionData.NotSentMessage(cancelTx, notSent));
                    SCLogUtility.Log($"vBTC V2 Withdrawal Cancel TX Success. SCUID: {scUID}, TxHash: {cancelTx.Hash}", "VBTCService.CancelWithdrawal()");
                    return (true, cancelTx.Hash);
                }
                else
                {
                    SCLogUtility.Log($"vBTC V2 Withdrawal Cancel TX Verify Failed: {scUID}. Result: {result.Item2}", "VBTCService.CancelWithdrawal()");
                    return (false, $"TX Verify Failed: {result.Item2}");
                }
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 Withdrawal Cancel Error: {ex.Message}", "VBTCService.CancelWithdrawal()");
                return (false, $"Error: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// The unsigned transaction that raises the Bitcoin fee of a pinned withdrawal on a watched vault
        /// (VBTC_V2_COIN_PIN; see Attestation.BtcWithdrawals.FeeBump). Shared by the wallet route, which signs it with a
        /// key this node holds, and by the raw route, whose caller signs the hash.
        /// </summary>
        /// <param name="release">Give the withdrawal up instead (Attestation.BtcWithdrawals.Escape): the transaction
        /// fixed returns the withdrawal's coins to the vault, and the requester is refunded, less its Bitcoin fee, when
        /// Bitcoin shows it.</param>
        public static Transaction BuildWithdrawalFeeBumpTx(string scUID, string requestorAddress, string withdrawalRequestHash, long feeRate, bool release = false)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = requestorAddress,
                ToAddress = requestorAddress,
                Amount = 0.0M,
                Fee = 0.0M,
                Nonce = AccountStateTrei.GetNextNonce(requestorAddress),
                TransactionType = TransactionType.VBTC_V2_COIN_PIN,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = release ? Attestation.BtcWithdrawals.ReleaseFunction : Attestation.BtcWithdrawals.FeeBumpFunction,
                    ContractUID = scUID,
                    WithdrawalRequestHash = withdrawalRequestHash,
                    FeeRate = feeRate,
                }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            return tx;
        }

        /// <summary>
        /// Raise the Bitcoin fee of a pinned withdrawal that is not confirming, signed by the requester's account on
        /// this node. The replacement spends the same coins and the higher fee comes out of the withdrawal's amount.
        /// </summary>
        public static Task<(bool, string)> BumpWithdrawalFee(string scUID, string requestorAddress, string withdrawalRequestHash, long feeRate) =>
            SendWithdrawalFeeBump(scUID, requestorAddress, withdrawalRequestHash, feeRate, release: false);

        /// <summary>
        /// Give up a pinned withdrawal that is not confirming, signed by the requester's account on this node. The chain
        /// fixes a transaction that returns the withdrawal's coins to the vault; when Bitcoin shows it the vBTC is
        /// refunded, less that transaction's fee. If a payment of the withdrawal confirms first it is paid as usual.
        /// </summary>
        public static Task<(bool, string)> ReleaseWithdrawal(string scUID, string requestorAddress, string withdrawalRequestHash, long feeRate) =>
            SendWithdrawalFeeBump(scUID, requestorAddress, withdrawalRequestHash, feeRate, release: true);

        private static async Task<(bool, string)> SendWithdrawalFeeBump(string scUID, string requestorAddress, string withdrawalRequestHash, long feeRate, bool release)
        {
            try
            {
                var account = AccountData.GetSingleAccount(requestorAddress);
                if (account == null)
                    return (false, $"Account not found: {requestorAddress}");

                var bumpTx = BuildWithdrawalFeeBumpTx(scUID, requestorAddress, withdrawalRequestHash, feeRate, release);
                var privateKey = account.GetPrivKey;
                if (privateKey == null)
                    return (false, $"Private key was null for account {requestorAddress}");
                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(bumpTx.Hash, privateKey, account.PublicKey);
                if (signature == "ERROR")
                    return (false, $"TX Signature Failed. SCUID: {scUID}");
                bumpTx.Signature = signature;

                var result = await TransactionValidatorService.VerifyTX(bumpTx);
                if (!result.Item1)
                {
                    SCLogUtility.Log($"vBTC V2 withdrawal {(release ? "release" : "fee bump")} refused: {scUID} / {withdrawalRequestHash}. Result: {result.Item2}", "VBTCService.BumpWithdrawalFee()");
                    return (false, result.Item2);
                }
                if (await TransactionData.SendOwn(bumpTx, requestorAddress, bumpTx.Fee + bumpTx.Amount) is { } notSent)
                    return (false, TransactionData.NotSentMessage(bumpTx, notSent));
                SCLogUtility.Log($"vBTC V2 withdrawal {(release ? "release" : "fee bump")} sent. SCUID: {scUID}, withdrawal: {withdrawalRequestHash}, fee rate: {feeRate}, TxHash: {bumpTx.Hash}", "VBTCService.BumpWithdrawalFee()");
                return (true, bumpTx.Hash);
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 withdrawal fee bump error: {ex.Message}", "VBTCService.BumpWithdrawalFee()");
                return (false, $"Error: {ApiErrorText.For(ex)}");
            }
        }

        #region S3C vault move (Attestation.BtcVaultKeys.S3CMove)

        /// <summary>
        /// The unsigned move request of an S3C vault (VBTC_V2_S3C_VAULT_MOVE), from its owner. Shared by the wallet route,
        /// which signs it with a key this node holds, and by the raw route, whose caller signs the hash.
        /// </summary>
        public static Transaction BuildS3CVaultMoveTx(string scUID, string ownerAddress, IEnumerable<string> to)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = ownerAddress,
                ToAddress = ownerAddress,
                Amount = 0.0M,
                Fee = 0.0M,
                Nonce = AccountStateTrei.GetNextNonce(ownerAddress),
                TransactionType = TransactionType.VBTC_V2_S3C_VAULT_MOVE,
                Data = Attestation.BtcVaultKeys.MoveData(scUID, to),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            return tx;
        }

        /// <summary>Opens the move of an S3C vault's key, signed by its owner's account on this node.</summary>
        public static async Task<(bool, string)> RequestS3CVaultMove(string scUID, string ownerAddress, IEnumerable<string> to)
        {
            try
            {
                var account = AccountData.GetSingleAccount(ownerAddress);
                if (account?.GetPrivKey is not { } privateKey) return (false, $"This node does not hold the key for {ownerAddress}.");
                var tx = BuildS3CVaultMoveTx(scUID, ownerAddress, to);
                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, privateKey, account.PublicKey);
                if (signature == "ERROR") return (false, $"TX Signature Failed. SCUID: {scUID}");
                tx.Signature = signature;
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                if (!ok) return (false, why);
                if (await TransactionData.SubmitOwnTransaction(tx, ownerAddress, tx.Fee + tx.Amount, waitForAPeer: true) is { } notTaken) return (false, notTaken);
                SCLogUtility.Log($"S3C vault move requested. SCUID: {scUID}, owner: {ownerAddress}, TxHash: {tx.Hash}", "VBTCService.RequestS3CVaultMove()");
                return (true, tx.Hash);
            }
            catch (Exception ex) { return (false, $"Error: {ApiErrorText.For(ex)}"); }
        }

        /// <summary>
        /// Leads the key ceremony that moves an S3C vault whose move is open, as its owner, among the S3C validators this node
        /// is configured with (S3C pool), and submits the re-key the chain then records. The old key's holders sweep its coins
        /// to the new key once it is recorded; if too few of them are left to sign, nothing can move them.
        /// </summary>
        /// <param name="preSigned">
        /// For a wallet that signs elsewhere (VBTCController.ExecuteS3CVaultMoveRaw): the owner's signed start, share
        /// distribution and delegation of this ceremony (UID <paramref name="keyUid"/>) to this node's single-use coordinator key.
        /// </param>
        /// <summary>
        /// A move's ceremony runs with exactly the <paramref name="named"/> S3C validators its request names, or not at all: the
        /// chain takes its key only from that set. A participant that failed a recent ceremony is kept rather than left out, and
        /// an attempt that loses one ends the run with this reason instead of running again with fewer.
        /// </summary>
        internal static string? S3CMoveShortfall(int named, int participants) =>
            participants == named ? null : $"A move is made by exactly the {named} S3C validators its request names.";

        public static async Task<(bool, string)> LeadS3CVaultMove(string scUID, string ownerAddress,
            VerifiedXCore.Bitcoin.FROST.Models.PreSignedLeaderAuth? preSigned = null, string? keyUid = null)
        {
            try
            {
                if (preSigned == null && AccountData.GetSingleAccount(ownerAddress)?.GetPrivKey == null) return (false, $"This node does not hold the key for {ownerAddress}.");
                var vault = VBTCChainView.GetVault(scUID);
                if (vault == null || !vault.Feature.IsS3C) return (false, $"{scUID} is not an S3C vault in state.");
                if (!string.Equals(vault.OwnerAddress, ownerAddress, StringComparison.Ordinal)) return (false, "Only the vault's owner moves its key.");
                var key = Attestation.BtcAttestStore.ScriptRowForVault(scUID);
                if (key == null || !(key.MoveRequestedAtVfxHeight > 0) || key.RekeyDueSinceVfxHeight <= 0)
                    return (false, "No move of this vault is open: send its move request first and wait until it is mined.");
                if (!string.Equals(key.MoveRequestedBy, ownerAddress, StringComparison.Ordinal))
                    return (false, "This move was opened by an earlier owner of the vault: send a move request of your own first.");
                // The UID the chain reserved for the vault's next key; a pre-signed ceremony runs once, under the UID its owner signed for.
                if (keyUid != null && !keyUid.StartsWith(Attestation.BtcVaultKeys.NextKeyHex(key) + ":", StringComparison.Ordinal))
                    return (false, "The ceremony's UID is not the one the chain fixed for this vault's next key.");
                // Only the owner of this open move can use its preparation.
                if (preSigned != null)
                {
                    if (keyUid == null) return (false, "A prepared move requires its ceremony ID.");
                    if (FROST.Models.FrostDkgLeaderAuth.StartSignedActive(NextBlockHeight))
                    {
                        var waiting = FROST.FrostCoordinatorKeys.Peek(keyUid);
                        if (waiting == null) return (false, "No coordinator key is waiting for this ceremony: call PrepareS3CVaultMoveRaw again (a key is kept for an hour).");
                        if (string.IsNullOrEmpty(preSigned.DelegationSignature) || !VerifiedXCore.Services.SignatureService.VerifySignature(ownerAddress,
                                FROST.Models.FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, keyUid, waiting.Address),
                                preSigned.DelegationSignature))
                            return (false, "Invalid delegation signature");
                        preSigned.Coordinator = waiting;
                    }
                    else preSigned.DelegationSignature = null;
                }
                // Exactly the S3C validators the move request named, where the registry has them.
                var named = new HashSet<string>(key.MoveTo ?? new List<string>(), StringComparer.Ordinal);
                var validators = await FrostMPCService.ProbeValidatorReachability(VBTCValidatorRegistry.GetActiveValidators().Where(v => named.Contains(v.ValidatorAddress)).ToList());
                if (validators.Count != named.Count)
                    return (false, $"{named.Count - validators.Count} of the {named.Count} S3C validators the move names cannot be reached; the ceremony needs all of them.");
                // Leave the preparation in place while a named validator is unavailable.
                if (preSigned != null && !FROST.FrostCoordinatorKeys.TakeMove(keyUid!, preSigned.Coordinator, DateTime.UtcNow))
                    return (false, "This ceremony's coordinator key was taken by another request.");
                var run = await FrostMPCService.CoordinateDKGCeremony(keyUid ?? Attestation.BtcVaultKeys.NewKeyUid(key, ownerAddress), ownerAddress, validators,
                    VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.RekeyThresholdPercent, // an S3C key signs at the re-key share, pair rule or not
                    preSignedAuths: preSigned == null ? null : new List<VerifiedXCore.Bitcoin.FROST.Models.PreSignedLeaderAuth> { preSigned },
                    // Exactly the named set or nothing: a remembered failure or a rerun must not leave one out.
                    participantShortfall: n => S3CMoveShortfall(named.Count, n),
                    rekeyOf: scUID, newContractUid: () => Attestation.BtcVaultKeys.NewKeyUid(key, ownerAddress));
                var result = run.Result;
                if (result == null || string.IsNullOrEmpty(run.ContractUID)) return (false, run.Error ?? "the key ceremony did not complete");
                var resultError = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.CeremonyResultError(run.ContractUID!, result.GroupPublicKey, result.TaprootAddress, result.DKGProof,
                    result.ParticipantAddresses, true, ownerAddress, rekeyOf: scUID);
                if (resultError != null) return (false, resultError);
                var rekey = new Attestation.BtcRekey { ContractUID = scUID, DKGProof = result.DKGProof ?? "" };
                var tx = Attestation.BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, rekey.ToCanonicalJson());
                var (ok, why) = await Attestation.BtcReportService.SubmitAsync(tx, waitForAPeer: true);
                return ok ? (true, tx.Hash) : (false, why);
            }
            catch (Exception ex) { return (false, $"Error: {ApiErrorText.For(ex)}"); }
        }

        #endregion

        #region Bridge Lock / Unlock Transactions

        /// <summary>
        /// Create and broadcast a VBTC_V2_BRIDGE_LOCK transaction on the VFX chain.
        /// This deducts the vBTC balance in the State Trei so all nodes see the lock.
        /// </summary>
        /// <param name="scUID">Smart contract UID of the vBTC contract</param>
        /// <param name="ownerAddress">VFX address that owns the vBTC being locked</param>
        /// <param name="amount">Amount of vBTC to lock (in BTC, e.g. 0.001)</param>
        /// <param name="evmDestination">EVM address on Base to receive vBTC.b</param>
        /// <param name="lockIdOverride">Optional; default is a new GUID (format N). Must be unique on-chain.</param>
        /// <returns>(Success, TxHashOrError, LockId)</returns>
        /// <summary>
        /// S3C §6.3: resolve a contract's IsS3C flag — local record first, else state-trei
        /// decompile (works on any node; used by the consensus bridge-lock rejection too).
        /// </summary>
        public static bool ResolveContractIsS3C(string scUID) =>
            ResolveContractIsS3C(scUID, SmartContractStateTrei.GetSmartContractState(scUID));

        /// <summary>As <see cref="ResolveContractIsS3C(string)"/>, from the contract's state already read by the caller
        /// (null: not on chain).</summary>
        public static bool ResolveContractIsS3C(string scUID, SmartContractStateTrei? scState)
        {
            // Chain state first: block validation asks this (the bridge-lock refusal), and a record in this node's
            // own wallet tables (which anyone could have a public node write, before the contract existed) must not
            // decide what a block is. The local record answers only for a contract that is not on chain yet.
            var judging = VerifiedXCore.Trillium.ContractReadScope.ReadsForTheChain;
            try
            {
                if (scState != null && !string.IsNullOrEmpty(scState.ContractData))
                {
                    if (VaultFactsOf(scState) is { } facts) return facts.IsS3C;
                    var scMain = SmartContractMain.ReadStored(scState);
                    var tknz = scMain?.Features?
                        .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                        .Select(x => x.FeatureFeatures)
                        .FirstOrDefault() as TokenizationV2Feature;
                    if (tknz != null) return tknz.IsS3C;
                }
                if (scState != null) return false;
            }
            // A fault of this node where a transaction is judged or a block applied is no answer, and is passed on. What this node asks for itself is answered.
            catch (Exception ex) when (!(judging && ex is NodeStateFaultException))
            {
                // A contract that is on chain and cannot be read is not answered for from this node's own records.
                if (scState != null) return false;
            }
            var local = VBTCContractV2.GetContract(scUID);
            return local != null && local.IsS3C;
        }

        /// <summary>
        /// S3C §7.4/§8: resolve a contract's DKG validator snapshot — state-trei decompile (works on any
        /// node), the local record only for a contract not on chain yet. Empty list if none (legacy no-snapshot).
        /// <paramref name="localIfNotOnChain"/> false: chain state only. A contract with no state row may also be one
        /// that was burned, which this node's own record cannot tell apart.
        /// </summary>
        public static List<string> ResolveContractSnapshot(string scUID, bool localIfNotOnChain = true)
        {
            // Chain state first: who may vote on a cancellation, and the share that decides it, are read from here by
            // block validation, and a record in this node's own wallet tables must not decide what a block is.
            var judging = VerifiedXCore.Trillium.ContractReadScope.ReadsForTheChain;
            try
            {
                var scState = SmartContractStateTrei.GetSmartContractState(scUID);
                if (scState != null && !string.IsNullOrEmpty(scState.ContractData))
                {
                    // With its holders: a kept entry left without them (HoldersLeftOut) is never taken for a vault that has none.
                    if (VaultFactsOf(scState, withHolders: true) is { HoldersLeftOut: false } facts)
                    {
                        if (facts.Holders != null) return new List<string>(facts.Holders);
                    }
                    else
                    {
                        var scMain = SmartContractMain.ReadStored(scState);
                        var tknz = scMain?.Features?
                            .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                            .Select(x => x.FeatureFeatures)
                            .FirstOrDefault() as TokenizationV2Feature;
                        if (tknz?.ValidatorAddressesSnapshot != null) return tknz.ValidatorAddressesSnapshot;
                    }
                }
                // A later key of a watched vault (plan 8.8) is no contract: its holders are recorded with it.
                var key = Attestation.BtcVaultKeys.KeyRow(scUID);
                if (key != null && key.Generation > 0) return Attestation.BtcVaultKeys.Holders(key);
                if (scState != null) return new List<string>();
            }
            catch (Exception ex) when (!(judging && ex is NodeStateFaultException)) // (as in ResolveContractIsS3C)
            {
                // A contract that is on chain and cannot be read is not answered for from this node's own records.
                if (SmartContractStateTrei.GetSmartContractState(scUID) != null) return new List<string>();
            }
            if (!localIfNotOnChain) return new List<string>();
            var local = VBTCContractV2.GetContract(scUID);
            if (local != null && local.ValidatorAddressesSnapshot != null && local.ValidatorAddressesSnapshot.Count > 0)
                return local.ValidatorAddressesSnapshot;
            return new List<string>();
        }

        /// <summary>
        /// S3C §7.4: the eligible cancellation-voter set for a contract. Snapshot validators if the
        /// contract has a DKG snapshot; else the public validators (legacy fallback). The 75%
        /// denominator is this set's Count (FULL snapshot — dead members still count). Used
        /// identically by TransactionValidatorService (eligibility) and StateData (denominator).
        /// </summary>
        /// <remarks>
        /// With <paramref name="asOfHeight"/> (consensus: the block before the transaction's) the legacy fallback is the
        /// public set as of that height, read from committed blocks; without it, the node's current view (display).
        /// </remarks>
        public static HashSet<string> ResolveCancellationVoterSet(string scUID, long? asOfHeight = null)
        {
            // Chain state only: a vault with withdrawals to cancel is on chain, or was and has been burned.
            var snapshot = ResolveContractSnapshot(scUID, localIfNotOnChain: false);
            if (snapshot.Count > 0)
                return new HashSet<string>(snapshot);
            var publicSet = asOfHeight is long h
                ? VBTCValidatorRegistry.GetActiveValidatorsAt(h).Where(v => !v.IsS3C)
                : VBTCValidatorRegistry.GetPublicValidators();
            return new HashSet<string>(publicSet.Select(v => v.ValidatorAddress));
        }

        /// <summary>One bridge lock of this wallet is put in the mempool and recorded at a time (<see cref="CreateBridgeLockTx"/>).</summary>
        private static readonly SemaphoreSlim OneBridgeLockAtATime = new(1, 1);

        /// <param name="pooled">Told the lock's id and transaction hash as soon as this node's mempool has it, before its peers are
        /// asked: what records the lock, so the next request already finds its amount taken.</param>
        public static async Task<(bool Success, string TxHashOrError, string LockId)> CreateBridgeLockTx(
            string scUID, string ownerAddress, decimal amount, string evmDestination, string? lockIdOverride = null, Action<string, string>? pooled = null)
        {
            try
            {
                // Reserve-held vBTC is locked: consensus denies xRBX bridge locks.
                if (ownerAddress.StartsWith("xRBX"))
                    return (false, "Reserve accounts cannot bridge vBTC. Move the vBTC to a normal VFX address first.", string.Empty);

                var account = AccountData.GetSingleAccount(ownerAddress);
                if (account == null)
                {
                    SCLogUtility.Log($"Account not found: {ownerAddress}", "VBTCService.CreateBridgeLockTx()");
                    return (false, $"Account not found: {ownerAddress}", string.Empty);
                }

                // S3C §6.3: vBTC.b bridge is not available for S3C contracts (client-side gate;
                // also consensus-enforced at TX validation). Companion path (§5) is the route.
                if (ResolveContractIsS3C(scUID))
                    return (false, "vBTC.b bridge is not available for S3C contracts. Withdraw to your own public companion contract to bridge.", string.Empty);

                // Validate balance (subtract local bridge reservations not yet reflected in state trei)
                var balResult = await TryGetAvailableTransparentVbtcBalance(scUID, ownerAddress);
                if (!balResult.success)
                {
                    SCLogUtility.Log(balResult.error ?? "Balance lookup failed", "VBTCService.CreateBridgeLockTx()");
                    return (false, balResult.error ?? "Could not resolve vBTC transparent balance.", string.Empty);
                }

                var reservedLocal = BridgeLockRecord.GetLockedAmount(ownerAddress, scUID);
                var spendable = balResult.availableBalance - reservedLocal;
                if (spendable < amount)
                {
                    SCLogUtility.Log($"Insufficient balance. Available: {spendable} (raw: {balResult.availableBalance}, local bridge reserve: {reservedLocal}), Requested: {amount}", "VBTCService.CreateBridgeLockTx()");
                    return (false, $"Insufficient balance. Available: {spendable} BTC, Requested: {amount}", string.Empty);
                }

                // Auto-derive Base address from VFX key if evmDestination not provided
                if (string.IsNullOrWhiteSpace(evmDestination))
                    evmDestination = ValidatorEthKeyService.DeriveBaseAddressFromAccount(ownerAddress);

                // Validate EVM destination
                if (string.IsNullOrWhiteSpace(evmDestination) || !evmDestination.StartsWith("0x") || evmDestination.Length != 42)
                {
                    return (false, "Invalid EVM destination address. Must be 0x-prefixed, 42 characters.", string.Empty);
                }

                // Last before the lock is made: it debits the holder at once, and only a mint on Base gives that back. Not
                // made while the Base contract's own signers cannot mint it (BaseMintReadiness).
                if (await BaseMintReadiness.RefusalAsync() is { } cannotMint)
                {
                    SCLogUtility.Log($"vBTC V2 Bridge Lock not made: {cannotMint}", "VBTCService.CreateBridgeLockTx()");
                    return (false, cannotMint, string.Empty);
                }

                var lockId = string.IsNullOrWhiteSpace(lockIdOverride) ? Guid.NewGuid().ToString("N") : lockIdOverride.Trim();
                long amountSats = (long)(amount * 100_000_000M);

                // Create transaction data
                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeLock()",
                    ContractUID = scUID,
                    LockId = lockId,
                    Amount = amount,
                    AmountSats = amountSats,
                    EvmDestination = evmDestination
                });

                // Build transaction (self-TX: from=to=owner, amount=0 VFX)
                var lockTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = ownerAddress,
                    ToAddress = ownerAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(ownerAddress),
                    TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                    Data = txData
                };

                lockTx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(lockTx);

                // Build and sign
                lockTx.Build();
                var txHash = lockTx.Hash;
                var privateKey = account.GetPrivKey;
                var publicKey = account.PublicKey;

                if (privateKey == null)
                {
                    SCLogUtility.Log($"Private key was null for account {ownerAddress}", "VBTCService.CreateBridgeLockTx()");
                    return (false, $"Private key was null for account {ownerAddress}", string.Empty);
                }

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(txHash, privateKey, publicKey);
                if (signature == "ERROR")
                {
                    SCLogUtility.Log($"TX Signature Failed. SCUID: {scUID}", "VBTCService.CreateBridgeLockTx()");
                    return (false, $"TX Signature Failed. SCUID: {scUID}", string.Empty);
                }

                lockTx.Signature = signature;

                // Verify transaction
                var result = await TransactionValidatorService.VerifyTX(lockTx);
                if (result.Item1)
                {
                    // Into the mempool first: a lock it does not take (its sender has the most locks waiting it allows) is
                    // not recorded in the wallet, charged or sent, and the caller is told.
                    // What other requests have recorded since the balance was read above counts too, and nothing comes between that
                    // look and this one's own record: two requests for one balance were both answered as made when the second came
                    // while the first waited for its peers, and only one could be mined.
                    string? notSent;
                    await OneBridgeLockAtATime.WaitAsync();
                    try
                    {
                        var reservedNow = BridgeLockRecord.GetLockedAmount(ownerAddress, scUID);
                        notSent = balResult.availableBalance - reservedNow < amount
                            ? $"Insufficient balance. Available: {balResult.availableBalance - reservedNow} BTC, Requested: {amount} (another bridge lock was made meanwhile)"
                            : await TransactionData.PoolOwnTransaction(lockTx, ownerAddress, lockTx.Fee + lockTx.Amount, () => pooled?.Invoke(lockId, lockTx.Hash));
                    }
                    finally { OneBridgeLockAtATime.Release(); }
                    if (notSent != null)
                    {
                        TransactionData.NoteNotSent(lockTx, notSent);
                        SCLogUtility.Log($"vBTC V2 Bridge Lock TX not admitted to the mempool: {scUID}: {notSent}", "VBTCService.CreateBridgeLockTx()");
                        return (false, notSent, string.Empty);
                    }
                    await TransactionData.RelayOwn(lockTx, pooled: true); // the mempool has it: it is made, whatever the peers answer
                    SCLogUtility.Log($"vBTC V2 Bridge Lock TX Success. SCUID: {scUID}, TxHash: {lockTx.Hash}, LockId: {lockId}", "VBTCService.CreateBridgeLockTx()");
                    return (true, lockTx.Hash, lockId);
                }
                else
                {
                    SCLogUtility.Log($"vBTC V2 Bridge Lock TX Verify Failed: {scUID}. Result: {result.Item2}", "VBTCService.CreateBridgeLockTx()");
                    return (false, $"TX Verify Failed: {result.Item2}", string.Empty);
                }
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 Bridge Lock Error: {ex.Message}", "VBTCService.CreateBridgeLockTx()");
                return (false, $"Error: {ApiErrorText.For(ex)}", string.Empty);
            }
        }

        /// <summary>
        /// Polls until this lock's <see cref="VBTCBridgeLockState"/> exists (lock included in a block) or the timeout elapses.
        /// Used before relay mint on Base so the VFX lock is consensus-valid. The row must be one
        /// <paramref name="ownerAddress"/> locked (its signed sender): another address may have taken the same lock id first,
        /// and its lock is not this one (false at once). Any of the owner's own transactions for the id counts, a lock sent
        /// again under the same id included.
        /// </summary>
        public static async Task<bool> WaitForBridgeLockInStateAsync(string lockId, string ownerAddress, int timeoutMs = 120_000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (VBTCBridgeLockState.GetByLockId(lockId) is { } stored)
                    return IsOwnersLock(stored, ownerAddress);
                var rec = BridgeLockRecord.GetByLockId(lockId);
                if (rec?.VfxLockConfirmedOnChain == true)
                    return true;
                await Task.Delay(400);
            }
            return VBTCBridgeLockState.GetByLockId(lockId) is { } last && IsOwnersLock(last, ownerAddress);
        }

        /// <summary>Whether a stored lock was locked by <paramref name="ownerAddress"/>.</summary>
        internal static bool IsOwnersLock(VBTCBridgeLockState stored, string ownerAddress) =>
            string.Equals(stored.OwnerAddress, ownerAddress, StringComparison.Ordinal);

        /// <summary>
        /// Create and broadcast a VBTC_V2_BRIDGE_UNLOCK transaction on the VFX chain.
        /// This restores the vBTC balance after a burn on Base has been detected.
        /// Called by the user's node when it detects its own ExitBurned event on Base.
        /// </summary>
        /// <param name="scUID">Smart contract UID of the vBTC contract</param>
        /// <param name="ownerAddress">VFX address that originally locked the vBTC</param>
        /// <param name="lockId">The lock ID being unlocked</param>
        /// <param name="amount">Amount being unlocked</param>
        /// <param name="exitBurnTxHash">The Base transaction hash of the burnForExit call</param>
        /// <returns>(Success, TxHashOrError)</returns>
        public static async Task<(bool Success, string TxHashOrError)> CreateBridgeUnlockTx(
            string scUID, string ownerAddress, string lockId, decimal amount, string exitBurnTxHash,
            IReadOnlyList<CasterConsensusVote>? casterConsensusVotes = null)
        {
            try
            {
                var account = AccountData.GetSingleAccount(ownerAddress);
                if (account == null)
                {
                    SCLogUtility.Log($"Account not found: {ownerAddress}", "VBTCService.CreateBridgeUnlockTx()");
                    return (false, $"Account not found: {ownerAddress}");
                }

                long amountSats = (long)(amount * 100_000_000M);

                // Create transaction data
                object payload = new
                {
                    Function = "VBTCBridgeUnlock()",
                    ContractUID = scUID,
                    LockId = lockId,
                    Amount = amount,
                    AmountSats = amountSats,
                    ExitBurnTxHash = exitBurnTxHash,
                    CasterConsensusVotes = casterConsensusVotes
                };
                var txData = JsonConvert.SerializeObject(payload);

                // Build transaction (self-TX: from=to=owner, amount=0 VFX)
                var unlockTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = ownerAddress,
                    ToAddress = ownerAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(ownerAddress),
                    TransactionType = TransactionType.VBTC_V2_BRIDGE_UNLOCK,
                    Data = txData
                };

                unlockTx.Fee = VerifiedXCore.Services.LedgerIntegrityRules.SpellForNextBlock(0M, legacy: 0.00M);

                // Build and sign
                unlockTx.Build();
                var txHash = unlockTx.Hash;
                var privateKey = account.GetPrivKey;
                var publicKey = account.PublicKey;

                if (privateKey == null)
                {
                    SCLogUtility.Log($"Private key was null for account {ownerAddress}", "VBTCService.CreateBridgeUnlockTx()");
                    return (false, $"Private key was null for account {ownerAddress}");
                }

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(txHash, privateKey, publicKey);
                if (signature == "ERROR")
                {
                    SCLogUtility.Log($"TX Signature Failed. SCUID: {scUID}", "VBTCService.CreateBridgeUnlockTx()");
                    return (false, $"TX Signature Failed. SCUID: {scUID}");
                }

                unlockTx.Signature = signature;

                // Verify transaction
                var result = await TransactionValidatorService.VerifyTX(unlockTx);
                if (result.Item1)
                {
                    using var send = NodeShutdown.BeginSend();
                    await TransactionData.AddTxToWallet(unlockTx, true);
                    await AccountData.UpdateLocalBalance(ownerAddress, unlockTx.Fee + unlockTx.Amount);
                    await TransactionData.AddToPool(unlockTx);
                    await P2PClient.SendTXMempool(unlockTx);
                    SCLogUtility.Log($"vBTC V2 Bridge Unlock TX Success. SCUID: {scUID}, TxHash: {unlockTx.Hash}, LockId: {lockId}", "VBTCService.CreateBridgeUnlockTx()");
                    return (true, unlockTx.Hash);
                }
                else
                {
                    SCLogUtility.Log($"vBTC V2 Bridge Unlock TX Verify Failed: {scUID}. Result: {result.Item2}", "VBTCService.CreateBridgeUnlockTx()");
                    return (false, $"TX Verify Failed: {result.Item2}");
                }
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 Bridge Unlock Error: {ex.Message}", "VBTCService.CreateBridgeUnlockTx()");
                return (false, $"Error: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// Broadcast <see cref="TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC"/> after a Base <c>burnForBTCExit</c> is agreed by casters.
        /// V3: Now includes FIFO allocation plan and per-contract BTC withdrawal records so
        /// <see cref="StateData.ApplyVBTCBridgeExitToBTC"/> can apply partial unlocks to each lock.
        /// </summary>
        public static async Task<(bool Success, string TxHashOrError)> CreateBridgeExitToBTCTx(
            string ownerAddress,
            decimal totalAmount,
            string btcDestination,
            string baseBurnTxHash,
            List<PoolUnlockAllocation> allocations,
            List<BtcExitWithdrawalRecord>? btcWithdrawals = null,
            IReadOnlyList<CasterConsensusVote>? casterConsensusVotes = null,
            long minPayoutSats = 0,
            string baseBurner = "")
        {
            try
            {
                var account = AccountData.GetSingleAccount(ownerAddress);
                if (account == null)
                    return (false, $"Account not found: {ownerAddress}");

                var totalAmountSats = (long)(totalAmount * 100_000_000M);
                var firstAlloc = allocations?.FirstOrDefault();
                var dataObject = new
                {
                    Function = "VBTCBridgeExitToBTC()",
                    // Backward-compatible fields required by TransactionValidatorService
                    ContractUID = firstAlloc?.SmartContractUID ?? "",
                    LockId = firstAlloc?.LockId ?? "",
                    Amount = totalAmount,
                    AmountSats = totalAmountSats,
                    // V3 fields
                    TotalAmount = totalAmount,
                    TotalAmountSats = totalAmountSats,
                    BtcDestination = btcDestination,
                    BaseBurnTxHash = baseBurnTxHash,
                    Allocations = allocations,
                    BtcWithdrawals = btcWithdrawals,
                    CasterConsensusVotes = casterConsensusVotes
                };
                var txData = JsonConvert.SerializeObject(dataObject);
                // The holder's least payout (Globals.ExitMinPayoutHeight) and the Base address that burned
                // (Globals.ExitPartRefundHeight), as the votes are bound to them.
                if (minPayoutSats > 0 || !string.IsNullOrWhiteSpace(baseBurner))
                {
                    var withMore = JObject.FromObject(dataObject);
                    if (minPayoutSats > 0) withMore["MinPayoutSats"] = minPayoutSats;
                    if (!string.IsNullOrWhiteSpace(baseBurner)) withMore["BaseBurner"] = baseBurner.Trim().ToLowerInvariant();
                    txData = withMore.ToString(Formatting.None);
                }

                // One transaction of this address waits at a time once nonces are enforced (AccountStateTrei.NonceForOwnTransaction).
                var (ownNonce, waits) = AccountStateTrei.NonceForOwnTransaction(ownerAddress);
                if (waits != null)
                    return (false, waits);

                var tx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = ownerAddress,
                    ToAddress = ownerAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = ownNonce,
                    TransactionType = TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC,
                    Data = txData
                };
                tx.Fee = VerifiedXCore.Services.LedgerIntegrityRules.SpellForNextBlock(0M, legacy: 0.00M);
                tx.Build();
                var privateKey = account.GetPrivKey;
                var publicKey = account.PublicKey;
                if (privateKey == null)
                    return (false, "Private key was null");
                tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, privateKey, publicKey);
                if (tx.Signature == "ERROR")
                    return (false, "TX Signature Failed");

                var result = await TransactionValidatorService.VerifyTX(tx);
                if (!result.Item1)
                    return (false, $"TX Verify Failed: {result.Item2}");

                if (await TransactionData.SubmitOwnTransaction(tx, ownerAddress, tx.Fee + tx.Amount) is { } notSent)
                    return (false, notSent);
                return (true, tx.Hash);
            }
            catch (Exception ex)
            {
                return (false, $"Error: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// Broadcast <see cref="TransactionType.VBTC_V2_BRIDGE_BURN_REFUND"/> after the casters agreed that a Base burn VFX
        /// cannot pay is refunded (Globals.BridgeBurnRefundHeight): a self-transaction of the handler caster, fee 0, amount 0.
        /// </summary>
        public static async Task<(bool Success, string TxHashOrError)> CreateBridgeBurnRefundTx(
            string ownerAddress,
            string baseBurnTxHash,
            string baseBurner,
            long amountSats,
            string reason,
            IReadOnlyList<CasterConsensusVote>? casterConsensusVotes,
            string? destination = null)
        {
            try
            {
                var account = AccountData.GetSingleAccount(ownerAddress);
                if (account == null)
                    return (false, $"Account not found: {ownerAddress}");

                // A refund for a destination no exit can pay names that destination (Globals.BridgeUnpayableBurnRefundHeight).
                var txData = destination == null
                    ? JsonConvert.SerializeObject(new
                    {
                        Function = "VBTCBridgeBurnRefund()",
                        BaseBurnTxHash = baseBurnTxHash,
                        BaseBurner = (baseBurner ?? "").Trim().ToLowerInvariant(),
                        AmountSats = amountSats,
                        Reason = reason,
                        CasterConsensusVotes = casterConsensusVotes
                    })
                    : JsonConvert.SerializeObject(new
                    {
                        Function = "VBTCBridgeBurnRefund()",
                        BaseBurnTxHash = baseBurnTxHash,
                        BaseBurner = (baseBurner ?? "").Trim().ToLowerInvariant(),
                        AmountSats = amountSats,
                        Reason = reason,
                        Destination = destination,
                        CasterConsensusVotes = casterConsensusVotes
                    });

                // One transaction of this address waits at a time once nonces are enforced (AccountStateTrei.NonceForOwnTransaction).
                var (ownNonce, waits) = AccountStateTrei.NonceForOwnTransaction(ownerAddress);
                if (waits != null)
                    return (false, waits);

                var tx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = ownerAddress,
                    ToAddress = ownerAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = ownNonce,
                    TransactionType = TransactionType.VBTC_V2_BRIDGE_BURN_REFUND,
                    Data = txData
                };
                tx.Fee = VerifiedXCore.Services.LedgerIntegrityRules.SpellForNextBlock(0M, legacy: 0.00M);
                tx.Build();
                var privateKey = account.GetPrivKey;
                if (privateKey == null)
                    return (false, "Private key was null");
                tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, privateKey, account.PublicKey);
                if (tx.Signature == "ERROR")
                    return (false, "TX Signature Failed");

                var result = await TransactionValidatorService.VerifyTX(tx);
                if (!result.Item1)
                    return (false, $"TX Verify Failed: {result.Item2}");

                if (await TransactionData.SubmitOwnTransaction(tx, ownerAddress, tx.Fee + tx.Amount) is { } notSent)
                    return (false, notSent);
                return (true, tx.Hash);
            }
            catch (Exception ex)
            {
                return (false, $"Error: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// Broadcast <see cref="TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE"/> after the caster has
        /// FROST-signed and broadcast the Bitcoin withdrawal for a <c>burnForBTCExit</c>.
        /// This is the consensus-critical second half of the BTC-exit flow — it is what causes
        /// <see cref="StateData.ApplyVBTCBridgeExitToBTCComplete"/> to mark the pending
        /// <see cref="VBTCBridgeBtcExitState"/> row as complete.
        /// Runs entirely on the caster — signer is the caster's validator address, Fee is 0, self-TX.
        /// </summary>
        /// <param name="signerAddress">Caster / validator VFX address (must have a local account).</param>
        /// <param name="baseBurnTxHash">The Base <c>burnForBTCExit</c> transaction hash (32-byte hex).</param>
        /// <param name="btcTxHash">The broadcasted Bitcoin withdrawal transaction hash.</param>
        public static async Task<(bool Success, string TxHashOrError)> CreateBridgeExitToBTCCompleteTx(
            string signerAddress,
            string baseBurnTxHash,
            string btcTxHash,
            List<BtcExitWithdrawalRecord>? btcWithdrawals = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(signerAddress))
                    return (false, "Signer address is required for bridge exit to BTC complete.");
                if (string.IsNullOrWhiteSpace(baseBurnTxHash))
                    return (false, "BaseBurnTxHash is required for bridge exit to BTC complete.");
                if (string.IsNullOrWhiteSpace(btcTxHash))
                    return (false, "BtcTxHash is required for bridge exit to BTC complete.");

                var account = AccountData.GetSingleAccount(signerAddress);
                if (account == null)
                {
                    SCLogUtility.Log($"Account not found for signer: {signerAddress}", "VBTCService.CreateBridgeExitToBTCCompleteTx()");
                    return (false, $"Account not found: {signerAddress}");
                }

                var privateKey = account.GetPrivKey;
                var publicKey = account.PublicKey;
                if (privateKey == null)
                {
                    SCLogUtility.Log($"Private key was null for account {signerAddress}", "VBTCService.CreateBridgeExitToBTCCompleteTx()");
                    return (false, $"Private key was null for account {signerAddress}");
                }

                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeExitToBTCComplete()",
                    BaseBurnTxHash = baseBurnTxHash.Trim(),
                    BtcTxHash = btcTxHash.Trim(),
                    BtcWithdrawals = btcWithdrawals
                });

                // One transaction of this address waits at a time once nonces are enforced (AccountStateTrei.NonceForOwnTransaction).
                var (ownNonce, waits) = AccountStateTrei.NonceForOwnTransaction(signerAddress);
                if (waits != null)
                    return (false, waits);

                // Self-TX signed by the caster. Fee = 0 (enforced by validator). Amount = 0.
                var completionTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = signerAddress,
                    ToAddress = signerAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = ownNonce,
                    TransactionType = TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE,
                    Data = txData
                };

                // Do NOT call FeeCalcService.CalculateTXFee here — bridge TXs must remain fee-free.
                completionTx.Fee = VerifiedXCore.Services.LedgerIntegrityRules.SpellForNextBlock(0M, legacy: 0.00M);
                completionTx.Build();

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(completionTx.Hash, privateKey, publicKey);
                if (signature == "ERROR")
                {
                    SCLogUtility.Log($"TX signature failed for bridge exit-to-BTC complete. BurnHash: {baseBurnTxHash}", "VBTCService.CreateBridgeExitToBTCCompleteTx()");
                    return (false, "TX Signature Failed");
                }

                completionTx.Signature = signature;

                var result = await TransactionValidatorService.VerifyTX(completionTx);
                if (!result.Item1)
                {
                    SCLogUtility.Log($"Bridge exit-to-BTC complete TX verify failed: {result.Item2}. BurnHash: {baseBurnTxHash}, BtcTxHash: {btcTxHash}",
                        "VBTCService.CreateBridgeExitToBTCCompleteTx()");
                    return (false, $"TX Verify Failed: {result.Item2}");
                }

                if (await TransactionData.SubmitOwnTransaction(completionTx, signerAddress, completionTx.Fee + completionTx.Amount) is { } notSent)
                    return (false, notSent);

                SCLogUtility.Log(
                    $"vBTC V2 Bridge Exit-to-BTC Complete TX broadcast. TxHash: {completionTx.Hash}, BurnHash: {baseBurnTxHash}, BtcTxHash: {btcTxHash}",
                    "VBTCService.CreateBridgeExitToBTCCompleteTx()");

                return (true, completionTx.Hash);
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"Bridge exit-to-BTC complete error: {ex.Message}", "VBTCService.CreateBridgeExitToBTCCompleteTx()");
                return (false, $"Error: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// Broadcast <see cref="TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL"/> when FROST signing
        /// fails for one or more lock allocations during a BTC exit. This transaction:
        /// (1) Reverses the partial unlocks for the failed locks (restores their RemainingAmount).
        /// (2) Blacklists those locks so they are never selected for future FIFO allocations.
        /// (3) Allows the burn to be retried with different locks.
        /// </summary>
        /// <param name="signerAddress">Caster / validator VFX address.</param>
        /// <param name="baseBurnTxHash">The original Base burn transaction hash.</param>
        /// <param name="exitTxHash">The EXIT_TO_BTC transaction hash that reserved the locks.</param>
        /// <param name="failedAllocations">The allocations whose contracts failed FROST signing.</param>
        /// <param name="reason">Human-readable reason for the failure.</param>
        public static async Task<(bool Success, string TxHashOrError)> CreateBridgeExitToBTCFailTx(
            string signerAddress,
            string baseBurnTxHash,
            string exitTxHash,
            List<PoolUnlockAllocation> failedAllocations,
            string reason)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(signerAddress))
                    return (false, "Signer address is required for bridge exit fail TX.");
                if (string.IsNullOrWhiteSpace(baseBurnTxHash))
                    return (false, "BaseBurnTxHash is required for bridge exit fail TX.");
                if (failedAllocations == null || failedAllocations.Count == 0)
                    return (false, "FailedAllocations must contain at least one allocation.");

                var account = AccountData.GetSingleAccount(signerAddress);
                if (account == null)
                    return (false, $"Account not found: {signerAddress}");

                var privateKey = account.GetPrivKey;
                var publicKey = account.PublicKey;
                if (privateKey == null)
                    return (false, $"Private key was null for account {signerAddress}");

                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeExitToBTCFail()",
                    BaseBurnTxHash = baseBurnTxHash.Trim(),
                    ExitTxHash = exitTxHash?.Trim() ?? "",
                    FailedAllocations = failedAllocations,
                    Reason = reason
                });

                // One transaction of this address waits at a time once nonces are enforced (AccountStateTrei.NonceForOwnTransaction).
                var (ownNonce, waits) = AccountStateTrei.NonceForOwnTransaction(signerAddress);
                if (waits != null)
                    return (false, waits);

                var failTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = signerAddress,
                    ToAddress = signerAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = ownNonce,
                    TransactionType = TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL,
                    Data = txData
                };

                failTx.Fee = VerifiedXCore.Services.LedgerIntegrityRules.SpellForNextBlock(0M, legacy: 0.00M);
                failTx.Build();

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(failTx.Hash, privateKey, publicKey);
                if (signature == "ERROR")
                    return (false, "TX Signature Failed");

                failTx.Signature = signature;

                var result = await TransactionValidatorService.VerifyTX(failTx);
                if (!result.Item1)
                    return (false, $"TX Verify Failed: {result.Item2}");

                if (await TransactionData.SubmitOwnTransaction(failTx, signerAddress, failTx.Fee + failTx.Amount) is { } notSent)
                    return (false, notSent);

                SCLogUtility.Log(
                    $"vBTC V2 Bridge Exit-to-BTC FAIL TX broadcast. TxHash: {failTx.Hash}, BurnHash: {baseBurnTxHash}, " +
                    $"FailedLocks: {failedAllocations.Count}, Reason: {reason}",
                    "VBTCService.CreateBridgeExitToBTCFailTx()");

                return (true, failTx.Hash);
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"Bridge exit-to-BTC fail error: {ex.Message}", "VBTCService.CreateBridgeExitToBTCFailTx()");
                return (false, $"Error: {ApiErrorText.For(ex)}");
            }
        }

        #endregion

        #region Backfill Local V2 Contract Records

        /// <summary>
        /// Startup/on-demand backfill: ensures local SmartContract + VBTCContractV2 records exist for
        /// every vBTC V2 contract in the state trei that a local account owns or holds a ledger balance
        /// on. Covers transfers received before receive-time record creation existed. Idempotent
        /// (all saves are insert-only), so it is safe to run every boot or via ResyncVBTCContracts.
        ///
        /// How many contracts an address has, and what their code does, is up to whoever sends them. So it runs behind whoever starts it, by
        /// itself, a step at a time with a rest after each (<see cref="ContractsOfThisWalletAsync"/>), one at a time.
        /// What it settles is kept (<see cref="LocalVaultCheck"/>), and the code is not run again for it.
        /// </summary>
        public static async Task<(int Scanned, int LocalInvolvement, int Created, int SkippedExisting)> BackfillLocalVBTCContracts()
        {
            var backfill = BackfillFromNow(asked: false);
            await backfill.Done;
            return (backfill.Scanned, backfill.LocalInvolvement, backfill.Created, backfill.SkippedExisting);
        }

        /// <summary>
        /// For a request: a backfill begun after it was asked for, waited for no longer than <see cref="BackfillRequestWaitMs"/>. One that is
        /// not done by then goes on by itself. It reads code again that could not be read a while ago, however long that is to be left alone.
        /// </summary>
        internal static async Task<Backfill> ResyncLocalVBTCContracts()
        {
            var backfill = BackfillFromNow(asked: true);
            await Task.WhenAny(backfill.Done, Task.Delay(BackfillRequestWaitMs));
            return backfill;
        }

        /// <summary>One backfill, and what it has done so far.</summary>
        internal sealed class Backfill
        {
            public int Scanned, LocalInvolvement, Created, SkippedExisting;
            /// <summary>The contracts whose code could not be read, now or not long ago: they are looked at again another time.</summary>
            public int NotRead;
            /// <summary>It was asked for by a request.</summary>
            public bool Asked;
            /// <summary>It has its list of contracts, or soon will: what comes now may not be in it.</summary>
            public bool Begun;
            /// <summary>It went over every contract; false while it goes on, and when a fault of this node ended it.</summary>
            public volatile bool Whole;
            public Task Done = Task.CompletedTask;
        }

        /// <summary>How long a step of the backfill goes on for (one contract at least), and for how many times as long nothing is read after it: a quarter of one core at most.</summary>
        internal const int BackfillStepMs = 250, BackfillRestFactor = 3;
        /// <summary>The longest rest after a step. The machine may have slept during the step: that is no work to rest from for hours.</summary>
        internal const int BackfillLongestRestMs = 60_000;
        /// <summary>What was worked since the last rest, by one pass or by some short ones: asked for one after the other, they rest as well. (One pass at a time writes it; tests set it.)</summary>
        internal static long BackfillWorkedMs;
        /// <summary>How long a request waits for a backfill. (Tests lower it.)</summary>
        internal static int BackfillRequestWaitMs = 5_000;
        /// <summary>This process's clock for the backfill's steps. (Tests move it.)</summary>
        internal static Func<long> BackfillClockMs = () => Environment.TickCount64;
        /// <summary>The rest after a step. (Tests watch it.)</summary>
        internal static Func<TimeSpan, Task> BackfillRest = Task.Delay;

        private static readonly object _backfillGate = new();
        private static Backfill _lastBackfill = new() { Begun = true };

        /// <summary>A backfill that has not begun yet: the one that waits for its turn, or a new one, after the one that runs.</summary>
        private static Backfill BackfillFromNow(bool asked)
        {
            lock (_backfillGate)
            {
                var before = _lastBackfill;
                if (before.Begun)
                {
                    var next = _lastBackfill = new Backfill();
                    // Without the caller's flow: it is no part of a request that began it.
                    using System.Threading.AsyncFlowControl? noFlow = System.Threading.ExecutionContext.IsFlowSuppressed() ? null : System.Threading.ExecutionContext.SuppressFlow();
                    next.Done = Task.Run(async () =>
                    {
                        await before.Done;
                        lock (_backfillGate) next.Begun = true;
                        await BackfillAsync(next);
                    });
                }
                _lastBackfill.Asked |= asked;
                return _lastBackfill;
            }
        }

        /// <summary>The addresses of this wallet, its reserve accounts' among them.</summary>
        private static HashSet<string> BackfillAddresses()
        {
            var localAddresses = AccountData.GetAccounts()?.FindAll().Select(x => x.Address).ToHashSet() ?? new HashSet<string>();

            // Reserve (xRBX) accounts can own and hold vBTC V2 — a wallet holding vBTC
            // only on reserve addresses previously backfilled nothing after a restore.
            var reserveAccountsBackfill = ReserveAccount.GetReserveAccounts();
            if (reserveAccountsBackfill != null)
            {
                foreach (var r in reserveAccountsBackfill)
                    localAddresses.Add(r.Address);
            }
            localAddresses.RemoveWhere(string.IsNullOrEmpty);
            return localAddresses;
        }

        /// <summary>
        /// The contracts <paramref name="local"/> own or hold a ledger balance on, with the address it was found by (null: its ledger is in its
        /// document, and names one of them). Found by the addresses, not by going over every contract. Null for each row read that is none of
        /// them, and after each address, so that who goes over it can stop there.
        /// </summary>
        private static IEnumerable<(SmartContractHeader Contract, string? Address)?> InvolvedIn(HashSet<string> local)
        {
            foreach (var (_, contract) in SmartContractStateTrei.WithLedgerByChange(""))
                yield return VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.NamesAny(contract, local) && SmartContractStateTrei.GetSmartContractHeader(contract.SmartContractUID) is { } header ? (header, null) : null;
            foreach (var address in local)
            {
                foreach (var (_, contract) in SmartContractStateTrei.OwnedByChange(address, ""))
                    yield return contract == null ? null : (contract, address);
                foreach (var (_, uid) in VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.MovedLedgersNaming(address, ""))
                    yield return uid != null && SmartContractStateTrei.GetSmartContractHeader(uid) is { } header ? (header, address) : null;
                yield return null;
            }
        }

        /// <summary>
        /// The contracts of this wallet's addresses, each read as it is asked for, those the chain watches as vaults first: whoever sent the
        /// others does not hold those up. What is done with one is inside the same unit of <see cref="DbBackgroundWork"/> as its read. After a
        /// step (<see cref="BackfillStepMs"/>) it rests outside, and it waits while the stores are closed or the state is replaced, and before a
        /// contract's code is run for a block being judged or applied, as a request's read does (ContractRequestReads). A state that was taken
        /// back or replaced is gone over again from the first.
        /// </summary>
        private static async IAsyncEnumerable<(SmartContractStateTrei Contract, HashSet<string> LocalAddresses, BackfillLook Look)> ContractsOfThisWalletAsync(Backfill progress)
        {
            static (object? Store, long TimesTakenBack) StateNow() => (DbContext.DB_SmartContractStateTrei, StateData.TimesTakenBack);
            static async Task<DbBackgroundWork.Scope> UnitAsync()
            {
                while (true)
                {
                    var unit = DbBackgroundWork.Enter();
                    if (unit.Entered && !StateTreiStatusService.IsBeingReplaced()) return unit;
                    unit.Dispose();
                    await Task.Delay(500);
                }
            }
            long from = 0; // (what it waits for before a unit is no work)
            async Task RestAsync()
            {
                if (BackfillWorkedMs < BackfillStepMs) return;
                await BackfillRest(TimeSpan.FromMilliseconds(Math.Min(BackfillWorkedMs * BackfillRestFactor, BackfillLongestRestMs)));
                BackfillWorkedMs = 0;
            }

            for (var again = true; again;)
            {
                again = false;
                (progress.Scanned, progress.LocalInvolvement, progress.SkippedExisting, progress.NotRead) = (0, 0, 0, 0);
                HashSet<string> local;
                (object?, long) state;
                using (await UnitAsync())
                {
                    from = BackfillClockMs();
                    (state, local) = (StateNow(), BackfillAddresses());
                    BackfillWorkedMs += BackfillClockMs() - from;
                }
                await RestAsync();
                if (local.Count == 0)
                {
                    SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: skipped — no local accounts.", "VBTCService.BackfillLocalVBTCContracts()");
                    yield break;
                }
                SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: starting — local accounts: {local.Count}", "VBTCService.BackfillLocalVBTCContracts()");

                var found = new Dictionary<long, (bool Watched, List<string> By)>();
                using (var involved = InvolvedIn(local).GetEnumerator())
                    for (var more = true; more && !again;)
                    {
                        using (await UnitAsync())
                        {
                            from = BackfillClockMs();
                            if (!state.Equals(StateNow())) again = true;
                            else if ((more = involved.MoveNext()) && involved.Current is var (contract, address))
                            {
                                if (!found.TryGetValue(contract.Id, out var known))
                                    found[contract.Id] = known = (VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(contract.SmartContractUID), new List<string>(1));
                                if (address != null) known.By.Add(address);
                            }
                            BackfillWorkedMs += BackfillClockMs() - from;
                        }
                        await RestAsync();
                    }

                foreach (var (id, (_, by)) in found.OrderBy(f => f.Value.Watched ? 0 : 1).ThenBy(f => f.Key))
                {
                    if (again) break;
                    for (bool done = false, gaveWay = false; !done; gaveWay = true)
                    {
                        done = true;
                        using (await UnitAsync())
                        {
                            from = BackfillClockMs();
                            if (!state.Equals(StateNow())) again = true;
                            // As it is now: it may have been sent on while the ones before were read.
                            else if (SmartContractStateTrei.GetSCST()?.FindById(id) is { } contract && (local.Contains(contract.OwnerAddress ?? "")
                                || (contract.LedgerMoved == true && by.Count > 0 ? by.Any(a => VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Names(contract, a))
                                    : VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.NamesAny(contract, local))))
                            {
                                var look = BackfillLook.At(contract.SmartContractUID, progress.Asked);
                                if (!gaveWay && look is { Stands: false } && VerifiedXCore.Trillium.ContractReadScope.BlockAtWork) done = false;
                                else if (look != null) yield return (contract, local, look);
                                else progress.NotRead++;
                            }
                            BackfillWorkedMs += BackfillClockMs() - from;
                        }
                        for (var since = Environment.TickCount64; !done && VerifiedXCore.Trillium.ContractReadScope.BlockAtWork
                            && Environment.TickCount64 - since < VerifiedXCore.Trillium.ContractRequestReads.GivesWayMs;) await Task.Delay(10);
                    }
                    await RestAsync();
                }
                // No record is made while the state is replaced: if that began with the last contract, they are gone over again as well.
                if (!again) using (await UnitAsync()) again = !state.Equals(StateNow());
            }
        }

        /// <summary>
        /// What the backfill goes by for a contract: the wallet's record of it, what an answer kept for it must be of
        /// (<see cref="LocalVaultCheck.DigestOf"/>), whether it was looked at before and nothing changed, and whether its code could not be
        /// read then.
        /// </summary>
        private sealed record BackfillLook(VBTCContractV2? Record, string Of, bool Stands, bool Failed)
        {
            /// <summary>Null (logged) when the contract's rows could not be read: the pass goes on with the next.</summary>
            public static BackfillLook? At(string? scUid, bool asked)
            {
                if (string.IsNullOrWhiteSpace(scUid)) return new(null, "", false, false);
                try
                {
                    ReadAtTheStoredTip();
                    var (record, watched) = (VBTCContractV2.GetContract(scUid), VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(scUid));
                    var of = LocalVaultCheck.DigestOf(SmartContractStateTrei.GetSmartContractHeader(scUid)?.ContractData, record, watched);
                    // (Not for a vault the chain watches that has no record here: it is one.)
                    var failed = false;
                    return new(record, of, (record != null || !watched) && LocalVaultCheck.Stands(scUid, of, asked, out failed), failed);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"VBTC-TRACE [6-Backfill]: backfill failed for SCUID: {scUid}. Error: {ex.Message}", "VBTCService.BackfillLocalVBTCContracts()");
                    return null;
                }
            }
        }

        /// <summary>
        /// <see cref="ChainVaultForRecord(string?, string?)"/> for a wallet that is brought in line with the state again, where it has no record
        /// yet: null where it has one, and where the contract was looked at before and nothing changed (<see cref="LocalVaultCheck"/>). Its code is
        /// not run for either, and what is settled of it is kept, as the backfill does.
        /// </summary>
        internal static SmartContractMain? VaultWithoutRecord(string scUid, string? contractData)
        {
            var look = LookAtCode(scUid, contractData);
            if (look is { Record: not null } or { Stands: true }) return null;
            var vault = ChainVaultForRecord(scUid, contractData);
            // (Only what is settled. That its code cannot be read is for the read of its copy to keep: ReadWithoutCopy.)
            if (vault == null && look != null && NotAVaultSettled(scUid, contractData!)) LocalVaultCheck.Keep(scUid, look.Of, settled: true);
            return vault;
        }

        /// <summary>
        /// The contract read for a wallet that is brought in line with the state again and has no copy of it (AccountData.ReadForRestore). Null
        /// where its code could not be read before and it is too early to read it again: a read that fails is kept, as the backfill does,
        /// unless the fault is this node's own, which passes: no other pass brings the contract when the wait is over.
        /// </summary>
        internal static SmartContractMain? ReadWithoutCopy(string scUid, string contractData)
        {
            var look = LookAtCode(scUid, contractData);
            if (look is { Failed: true }) return null;
            try { return AccountData.ReadForRestore(scUid, contractData); }
            catch (Exception ex) when (look != null && !DecompileFaultIsNodeLocal(ex))
            {
                LocalVaultCheck.Keep(scUid, look.Of, settled: false);
                throw;
            }
        }

        /// <summary>What was found before of a contract whose code the caller has; null for one that is not the first the state has under its id, of which the answers are.</summary>
        private static BackfillLook? LookAtCode(string scUid, string? contractData) =>
            !string.IsNullOrEmpty(contractData) && string.Equals(SmartContractStateTrei.GetSmartContractHeader(scUid)?.ContractData, contractData, StringComparison.Ordinal)
                ? BackfillLook.At(scUid, asked: false) : null;

        /// <summary>
        /// Before the tip is loaded (at startup), contracts are read on this flow at the height after the stored tip, as they will be once it
        /// is, not as at height 0.
        /// </summary>
        private static void ReadAtTheStoredTip() =>
            _storedTipRuleHeight.Value = (Globals.LastBlock?.Height ?? -1) < 0 && BlockchainData.GetLastBlock() is { } stored ? stored.Height + 1 : null;

        private static async Task BackfillAsync(Backfill progress)
        {
            try
            {
                await foreach (var (scState, localAddresses, look) in ContractsOfThisWalletAsync(progress))
                {
                    bool? settled = null; // whether there is nothing to do for the contract, or its code could not be read; null: not kept
                    try
                    {
                        ReadAtTheStoredTip();
                        progress.Scanned++;
                        if (string.IsNullOrWhiteSpace(scState.SmartContractUID) || string.IsNullOrWhiteSpace(scState.ContractData))
                        {
                            SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: SKIP (empty-contract-data) — SCUID: '{scState.SmartContractUID}'", "VBTCService.BackfillLocalVBTCContracts()");
                            continue;
                        }

                        var isLocalOwner = localAddresses.Contains(scState.OwnerAddress);
                        progress.LocalInvolvement++;

                        if (look.Stands)
                        {
                            if (look.Failed)
                            {
                                progress.NotRead++;
                                SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: SKIP (could not be read before, tried again later) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                            }
                            if (look.Record != null) progress.SkippedExisting++;
                            continue;
                        }

                        // A vault the wallet has spent all of: no record is kept of it (StartupService.UpdateSCOwnership), so none is made.
                        if (look.Record == null && !isLocalOwner && VBTCContractV2.HasLocalClaim(scState.SmartContractUID) == false)
                        {
                            SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: SKIP (nothing left on it) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                            continue;
                        }

                        if (look.Record != null)
                        {
                            // A record kept before the wallet asked the chain (see WalletKeepsVaultRecord): one for a contract that
                            // is no vault goes; the contract itself stays in the wallet.
                            // Judged by the contract's code as the chain reads it (the header: the first state row of its UID), not
                            // by this row's, which a later row under the same UID may be.
                            var chainCode = SmartContractStateTrei.GetSmartContractHeader(scState.SmartContractUID)?.ContractData;
                            if (!string.IsNullOrEmpty(chainCode) && !WalletKeepsVaultRecord(scState.SmartContractUID, chainCode))
                            {
                                if (RecordMayBeRemoved(VBTCContractV2.GetContract(scState.SmartContractUID), chainCode))
                                {
                                    BeforeRecordWriteForTests?.Invoke(scState.SmartContractUID);
                                    // Removed only if it still holds nothing of this node's own as the store removes it: a withdrawal
                                    // saved since the look above (another request) keeps it.
                                    if (VBTCContractV2.DeleteContractIfItHoldsNoNodeData(scState.SmartContractUID))
                                        SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: REMOVED (not-a-vault-on-chain) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                                    else
                                        SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: KEPT (not-a-vault-on-chain, but it holds this node's own data now, or could not be removed) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                                }
                                else
                                {
                                    settled = NotAVaultSettled(scState.SmartContractUID, chainCode);
                                    SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: KEPT (not-a-vault-on-chain, but the answer is not certain or the record holds this node's own data) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                                }
                                continue;
                            }
                            // A record an earlier build wrote with a proof, a list that repeats names or an overlong text is brought
                            // to the form a record keeps, from its own fields, once (a record of a vault this node made too).
                            var asItWas = true;
                            if (VBTCContractV2.GetContract(scState.SmartContractUID) is { } unbounded && !VBTCContractV2.IsBounded(unbounded))
                            {
                                asItWas = false;
                                BeforeRecordWriteForTests?.Invoke(scState.SmartContractUID);
                                if (VBTCContractV2.KeepBounded(unbounded.Id))
                                    SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: BOUNDED (proof dropped, each name once) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                            }
                            // A record filled from another contract (a wallet copy whose code gave this vault's id) is filled again
                            // from the vault as the chain has it, when it holds nothing of this node's own.
                            var heldVault = string.IsNullOrEmpty(chainCode) ? null : ChainVaultForRecord(scState.SmartContractUID, chainCode);
                            if (heldVault != null
                                && VBTCContractV2.GetContract(scState.SmartContractUID) is { } held && !RecordMatchesVault(held, heldVault))
                            {
                                // In place, the vault's own fields only: what this node keeps in the record (withdrawals) stays, also
                                // one saved meanwhile by another request. A record of a vault this node made or expects (its creating
                                // transaction or FROST package is there) is never written: its key is what this node expects.
                                BeforeRecordWriteForTests?.Invoke(scState.SmartContractUID);
                                if (VaultFeature(heldVault) is { } chainFeature && VBTCContractV2.SetVaultFieldsFrom(scState.SmartContractUID, chainFeature))
                                    SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: REFILLED (record differed from the chain's vault) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                                else
                                    ErrorLogUtility.LogError($"The vault record of {scState.SmartContractUID} differs from the chain's vault and was kept as it is (this node made or expects it, or the write failed).", "VBTCService.BackfillLocalVBTCContracts()");
                                continue;
                            }
                            if (asItWas) settled = heldVault != null;
                            progress.SkippedExisting++;
                            SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: SKIP (already-exists) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                            continue; // record already present; logo handled by the startup logo sweep
                        }

                        // Prefer the locally-saved SC record; if it is missing OR lacks the V2 feature
                        // (stale/partial save), decompile the authoritative state-trei contract data.
                        // The contract as the chain reads it: its header (the first state row of its UID), not this row, which a
                        // later row under the same UID may be.
                        var chainCodeForRecord = SmartContractStateTrei.GetSmartContractHeader(scState.SmartContractUID)?.ContractData;
                        if (string.IsNullOrEmpty(chainCodeForRecord) || !string.Equals(chainCodeForRecord, scState.ContractData, StringComparison.Ordinal))
                        {
                            SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: SKIP (not-the-contract's-first-state-row) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                            continue;
                        }
                        var scMain = SmartContractMain.SmartContractData.GetSmartContract(scState.SmartContractUID);
                        if (scMain?.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) != true)
                            scMain = SmartContractMain.ReadStored(scState);

                        if (scMain == null)
                        {
                            settled = false;
                            SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: SKIP (decompile-failed) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                            continue;
                        }

                        if (scMain.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) != true)
                        {
                            settled = true;
                            SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: SKIP (no-V2-feature) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                            continue;
                        }

                        // The record is filled from the vault as the chain has it, not from this wallet's copy, which can be of
                        // another contract whose code gave this id.
                        if (ChainVaultForRecord(scState.SmartContractUID, scState.ContractData) is not { } chainVault)
                        {
                            settled = NotAVaultSettled(scState.SmartContractUID, scState.ContractData);
                            SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: SKIP (not-a-vault-on-chain) — SCUID: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                            continue;
                        }

                        // While its code was read, the state may have begun to be replaced (the records are put back with it: the pass
                        // goes over them again), and blocks went on: the owner is who it is now.
                        if (StateTreiStatusService.IsBeingReplaced()) continue;
                        // None: the block that made the contract was taken back, and there is nothing to keep a record of.
                        if (SmartContractStateTrei.GetSmartContractHeader(scState.SmartContractUID)?.OwnerAddress is not { } ownerNow) continue;

                        SmartContractMain.SmartContractData.SaveReadCopy(scMain, scState.SmartContractUID, scState.ContractData);

                        BeforeRecordWriteForTests?.Invoke(scState.SmartContractUID);
                        if (localAddresses.Contains(ownerNow))
                        {
                            await VBTCContractV2.SaveSmartContract(chainVault, null, ownerNow);
                        }
                        else
                        {
                            // FIND-001: the holder param is deliberately ignored — this creates
                            // the single canonical record (owner = minter); balances live in the
                            // state trei, so which local address triggered the backfill is moot.
                            await VBTCContractV2.SaveSmartContractTransfer(chainVault, localAddresses.First());
                        }

                        if (VBTCContractV2.PruneLocalRecordsIfNoClaim(scState.SmartContractUID)) continue; // sent on meanwhile

                        if (Globals.VBTCDefaultAssetOnly)
                            await NFTAssetFileUtility.AssociateDefaultVBTCLogo(scState.SmartContractUID);

                        progress.Created++;
                        SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: backfilled local vBTC V2 contract record: {scState.SmartContractUID}", "VBTCService.BackfillLocalVBTCContracts()");
                    }
                    catch (Exception scEx)
                    {
                        settled = false;
                        ErrorLogUtility.LogError($"VBTC-TRACE [6-Backfill]: backfill failed for SCUID: {scState.SmartContractUID}. Error: {scEx.Message}", "VBTCService.BackfillLocalVBTCContracts()");
                    }
                    finally
                    {
                        if (settled == false) progress.NotRead++;
                        if (settled != null && look.Of.Length > 0) LocalVaultCheck.Keep(scState.SmartContractUID, look.Of, settled.Value);
                    }
                }

                progress.Whole = true;
                SCLogUtility.Log($"VBTC-TRACE [6-Backfill]: complete — state records scanned: {progress.Scanned}, with local involvement: {progress.LocalInvolvement}, records created: {progress.Created}, skipped existing: {progress.SkippedExisting}", "VBTCService.BackfillLocalVBTCContracts()");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCService.BackfillLocalVBTCContracts()");
            }
        }

        #endregion
    }
}
