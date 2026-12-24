using System.Collections.Concurrent;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Read-only views of vBTC V2 contracts built from chain data only: the state trei, the contract code stored in it, and
    /// the withdrawal tables every node writes while applying blocks. API routes that answer for ANY address or contract -
    /// web wallets through Spyglass, raw-transaction builders - use these. The local VBTCContractV2 table holds only the
    /// contracts this node's own wallet owns or holds, so a route that required it failed for every other user.
    /// </summary>
    public static class VBTCChainView
    {
        public sealed class Vault
        {
            public SmartContractStateTrei State { get; init; } = null!;
            /// <summary>The vault's key and holders. Its display texts are empty here (<see cref="ForMemory"/>): read them from the contract's code.</summary>
            public TokenizationV2Feature Feature { get; init; } = null!;
            /// <summary>For display, at most <see cref="MaxDisplayChars"/> characters, as the description.</summary>
            public string Name { get; init; } = "";
            public string Description { get; init; } = "";
            public string SmartContractUID => State.SmartContractUID;
            public string OwnerAddress => State.OwnerAddress;
        }

        // Decompiling runs the contract code, so the parsed feature is cached per contract, keyed on its code digest, and apart for a read
        // whose runs have limits and one whose runs have none (VBTCService.ReadIsRunLimited): code that catches a limit can answer otherwise.
        private static readonly ConcurrentDictionary<(string Uid, bool RunLimited), (string Digest, TokenizationV2Feature? Feature, string Name, string Description)> _cache = new();

        /// <summary>
        /// By contract, held while its code is run without run limits, as the apply of a vault made before Globals.ContractRunLimitsHeight ran
        /// it: what it answered is then there for all who waited, however many ask at once after a start. A block waits for that contract alone.
        /// </summary>
        private static readonly ConcurrentDictionary<string, object> _readingWithoutLimits = new(StringComparer.Ordinal);

        /// <summary>
        /// Held besides by such a read that no block makes, for a request or a transaction offered to this node: it runs one of them at a
        /// time, whatever contracts it is asked for.
        /// </summary>
        private static readonly object _ownReadWithoutLimits = new();

        /// <summary>The most characters of a vault's name, and of its description, a node keeps in memory.</summary>
        internal const int MaxDisplayChars = 4096;

        /// <summary>
        /// The feature without the texts no reader of this view uses (asset name and ticker, image, ceremony id, linked
        /// contract): an entry is kept in memory for every vault on chain.
        /// </summary>
        private static TokenizationV2Feature? ForMemory(TokenizationV2Feature? feature)
        {
            if (feature == null) return null;
            feature.AssetName = feature.AssetTicker = feature.ImageBase = feature.CeremonyId = "";
            feature.LinkedContractUID = null;
            return feature;
        }

        /// <summary>
        /// Whether the vault on chain under a UID is the one this node's wallet made under it: same owner, and the group key
        /// of the wallet's own key ceremony. The key compared is the one the vault was created with, which a later re-key
        /// does not change. A UID is not tied to whoever ran its first ceremony, so a vault found under it is checked.
        /// </summary>
        public static bool IsVaultOf(Vault vault, VBTCContractV2 local) =>
            !string.IsNullOrEmpty(local.OwnerAddress) && string.Equals(vault.OwnerAddress, local.OwnerAddress, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(local.FrostGroupPublicKey)
            && string.Equals(vault.Feature.FrostGroupPublicKey, local.FrostGroupPublicKey, StringComparison.OrdinalIgnoreCase);

        /// <summary>The on-chain vault, or null when the contract is not in the state trei or is not a vBTC V2 contract.</summary>
        public static Vault? GetVault(string? scUID) =>
            string.IsNullOrEmpty(scUID) ? null : FromState(SmartContractStateTrei.GetSmartContractState(scUID));

        /// <summary>
        /// The vault in <paramref name="state"/>, or null when it is none. One the chain watches is what the apply of its creation read, to
        /// every reader on every node: which read of it a node happens to make first, after a start say, is not for a block to depend on, and
        /// code that catches a limit can answer a read with other limits otherwise. So its code is run here with the limits of the block it
        /// was made in and no read budget, whoever asks. Of any other contract a block reads what an apply there reads.
        /// </summary>
        public static Vault? FromState(SmartContractStateTrei? state) => FromState(state, out _);

        /// <summary>As <see cref="FromState(SmartContractStateTrei?)"/>. <paramref name="read"/>: whether the code was read or fails each time, so that null says it is no vault's.</summary>
        internal static Vault? FromState(SmartContractStateTrei? state, out bool read)
        {
            read = false;
            if (state == null || string.IsNullOrEmpty(state.SmartContractUID) || string.IsNullOrEmpty(state.ContractData))
                return null;
            var made = VBTCService.WatchedSince(state.SmartContractUID);
            // One definition of "a vault" for every reader (deposit address, signers, registration for watching). A watched one is known.
            if ((made == null || VBTCService.JudgedBelowTheTextCount) && !VBTCService.IsVbtcV2Contract(state))
                return null;

            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(state.ContractData)));
            var forABlock = VerifiedXCore.Services.ContractClock.BlockHeight != null; // (ContractReadScope.InBlock is so at admission too, below Globals.StoredReadBudgetHeight)
            var failureKey = VBTCService.FailureKey("view", state.SmartContractUID, digest); // by who asks: a block takes no failure of this node's own reads
            using var asMade = made is long height ? VerifiedXCore.Services.ContractClock.ForBlock(null, height) : null;
            var key = (state.SmartContractUID, VBTCService.ReadIsRunLimited);
            if (!_cache.TryGetValue(key, out var entry) || entry.Digest != digest)
            {
                if (key.ReadIsRunLimited)
                {
                    if (!ReadCode(state, key, digest, failureKey, out entry)) return null;
                }
                else
                {
                    var reading = _readingWithoutLimits.GetOrAdd(state.SmartContractUID, _ => new object());
                    lock (forABlock ? reading : _ownReadWithoutLimits)
                    lock (reading)
                        if ((!_cache.TryGetValue(key, out entry) || entry.Digest != digest) && !ReadCode(state, key, digest, failureKey, out entry)) return null;
                }
            }

            read = true;
            return entry.Feature == null ? null : new Vault { State = state, Feature = entry.Feature, Name = entry.Name, Description = entry.Description };
        }

        /// <summary>
        /// Runs the contract's code and keeps what it says; false when it cannot be read now. It is a vault's by the rule its creation was
        /// applied under (VBTCService.IsVbtcV2Contract), asked again here: a judgement below Globals.ContractTextReadCountHeight that found no
        /// vault let a watched one's code be replaced. Code that reads the clock then says nothing that can be kept: it is no vault's. Nor is
        /// code that fails each time, or whose text can never be read. That is told from a failure of this node (its memory, a race) by trying
        /// again, three times in all, and is held for a while only (VBTCService.DecompileFailureHoldMs; code run within a read budget, at
        /// admission, is not held for failing there). A lack of memory is never taken for the code's failure, nor remembered; a fault of the
        /// disk that lasts is passed on.
        /// </summary>
        private static bool ReadCode(SmartContractStateTrei state, (string Uid, bool RunLimited) key, string digest, string failureKey, out (string Digest, TokenizationV2Feature? Feature, string Name, string Description) entry)
        {
            entry = (digest, null, "", "");
            if (VBTCService.DecompileFailureHeld(failureKey)) return true; // it failed each time: not run again until the hold lapses
            var plain = VBTCService.RuleHeight >= Globals.PathAuditRulesHeight;
            Exception? fault = null;
            var why = plain ? VerifiedXCore.Services.LedgerIntegrityRules.NotTimelessBecauseReadAgain(state.ContractData, out fault) : null;
            if (why != null && fault == null)
            {
                if (why == VerifiedXCore.Services.LedgerIntegrityRules.CannotBeRead) VBTCService.HoldDecompileFailure(failureKey); else _cache[key] = entry;
                return true;
            }
            for (int tries = 1, failed = 0; ; tries++)
            {
                try
                {
                    using var asApplied = VerifiedXCore.Trillium.ContractReadScope.InBlock ? VerifiedXCore.Trillium.ContractReadScope.Suspend() : null;
                    var sc = SmartContractMain.GenerateSmartContractInMemory(state.ContractData);
                    var raw = plain && !VerifiedXCore.Services.LedgerIntegrityRules.VaultCodeIsPlain(sc) ? null
                        : sc?.Features?.FirstOrDefault(f => f != null && f.FeatureName == FeatureName.TokenizationV2)?.FeatureFeatures;
                    var feature = raw as TokenizationV2Feature ?? (raw == null ? null : JsonConvert.DeserializeObject<TokenizationV2Feature>(raw.ToString() ?? ""));
                    entry = (digest, ForMemory(feature), TokenAccount.Cut(sc?.Name ?? "", MaxDisplayChars), TokenAccount.Cut(sc?.Description ?? "", MaxDisplayChars));
                    VBTCService.DecompileSucceeded(failureKey);
                    if (fault == null) _cache[key] = entry; // (else this node could not read the text, which might say otherwise)
                    return true;
                }
                catch (Exception ex) when (tries < 3 || !VBTCService.DecompileFaultIsNodeLocal(ex))
                {
                    // (A limit of this node's own reads is no failure of the code: a block's apply reads without it.)
                    if (ex is VerifiedXCore.Trillium.ContractReadLimitException) return false;
                    if (!VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) failed++;
                    if (tries < 3) continue;
                    if (failed < 3) return false;
                    if (VerifiedXCore.Trillium.ContractReadScope.InBlock || !VerifiedXCore.Trillium.ContractReadScope.IsOpen) VBTCService.HoldDecompileFailure(failureKey);
                    return true;
                }
            }
        }

        /// <summary>Every vBTC V2 contract on chain.</summary>
        public static List<Vault> AllVaults() =>
            (SmartContractStateTrei.GetSCST()?.FindAll() ?? Enumerable.Empty<SmartContractStateTrei>())
                .Select(FromState).Where(v => v != null).Select(v => v!).ToList();

        /// <summary>The vBTC V2 contracts on chain that <paramref name="address"/> owns or has ledger rows on.</summary>
        public static List<Vault> VaultsFor(string address)
        {
            if (string.IsNullOrEmpty(address)) return new List<Vault>();
            return (SmartContractStateTrei.GetSCST()?.FindAll() ?? Enumerable.Empty<SmartContractStateTrei>())
                .Where(s => s.OwnerAddress == address
                         || VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Names(s, address))
                .Select(FromState).Where(v => v != null).Select(v => v!).ToList();
        }

        /// <summary>The vBTC V2 contracts on chain owned by <paramref name="address"/>.</summary>
        public static List<Vault> VaultsOwnedBy(string address) =>
            string.IsNullOrEmpty(address) ? new List<Vault>()
                : (SmartContractStateTrei.GetSCST()?.Find(s => s.OwnerAddress == address) ?? Enumerable.Empty<SmartContractStateTrei>())
                    .Select(FromState).Where(v => v != null).Select(v => v!).ToList();

        // ── Withdrawals (tables written by every node from mined REQUEST / COMPLETE / CANCEL transactions) ─────────────

        /// <summary>Mined withdrawal rows for a contract (rows with no request hash exist only on the API node that served them).</summary>
        public static List<VBTCWithdrawalRequest> MinedWithdrawals(string scUID) =>
            (VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb() is { } requests ? VBTCWithdrawalRequest.RowsOfContract(requests, scUID) : new List<VBTCWithdrawalRequest>()) // in the scan's order (rounds 33, 34)
                .Where(x => !string.IsNullOrEmpty(x.TransactionHash))
                .OrderBy(x => x.RequestBlockHeight).ThenBy(x => x.Timestamp).ToList();

        /// <summary>The contract's withdrawal that is still open (not completed, not expired), if any.</summary>
        public static VBTCWithdrawalRequest? ActiveWithdrawal(string scUID)
        {
            // A vault the chain watches: a request is open until consensus closes it (paid, void, expired unpinned,
            // cancelled). A pinned one does not age out: it is still going to be paid.
            if (Attestation.BtcAttestBalance.IsAttestedVault(scUID))
                return MinedWithdrawals(scUID).LastOrDefault(r => !r.IsCompleted);

            var height = Globals.LastBlock?.Height ?? 0;
            var now = TimeUtil.GetTime();
            return MinedWithdrawals(scUID).LastOrDefault(r => VBTCWithdrawalRequest.IsStillBlocking(r, height, now));
        }

        public static bool HasActiveWithdrawal(string scUID) => ActiveWithdrawal(scUID) != null;

        /// <summary>
        /// The contract's withdrawal status as the local record tracks it (Requested while open, Cancellation_Requested while a
        /// cancellation vote is pending, Completed after the last one completed, None otherwise), derived from chain data.
        /// </summary>
        public static VBTCWithdrawalStatus WithdrawalStatus(string scUID)
        {
            var active = ActiveWithdrawal(scUID);
            if (active != null)
                return VBTCWithdrawalCancellation.HasPendingCancellation(active.TransactionHash, TimeUtil.GetTime(), scUID)
                    ? VBTCWithdrawalStatus.Cancellation_Requested
                    : active.Status == VBTCWithdrawalStatus.None ? VBTCWithdrawalStatus.Requested : active.Status;
            var last = MinedWithdrawals(scUID).LastOrDefault();
            return last != null && last.Status == VBTCWithdrawalStatus.Completed ? VBTCWithdrawalStatus.Completed : VBTCWithdrawalStatus.None;
        }

        /// <summary>
        /// Completed withdrawals of a contract. The completing transaction and its time are recorded on the row from this
        /// release on; for older rows they come from this node's local record when it has one, else they are empty.
        /// </summary>
        public static List<VBTCWithdrawalHistory> WithdrawalHistory(string scUID, VBTCContractV2? local = null) =>
            MinedWithdrawals(scUID).Where(r => r.Status == VBTCWithdrawalStatus.Completed).Select(r =>
            {
                var known = local?.WithdrawalHistory?.FirstOrDefault(h => h.RequestHash == r.TransactionHash);
                return new VBTCWithdrawalHistory
                {
                    RequestHash = r.TransactionHash,
                    CompletionHash = r.CompletionTxHash ?? known?.CompletionHash ?? "",
                    BTCTransactionHash = r.BTCTxHash ?? known?.BTCTransactionHash ?? "",
                    Amount = r.Amount,
                    BTCDestination = r.BTCDestination,
                    RequestTime = r.Timestamp,
                    CompletionTime = r.CompletionTimestamp ?? known?.CompletionTime ?? 0,
                    FeeRate = r.FeeRate,
                };
            }).ToList();

        /// <summary>
        /// The contract's withdrawals that were closed without being paid: cancelled, expired before a Bitcoin
        /// transaction was fixed, made void by another spend of their coins, or released by their requester. Each was
        /// refunded in vBTC. The history above lists payments only, so these were shown nowhere once closed.
        /// </summary>
        public static List<object> WithdrawalsClosedWithoutPayment(string scUID) =>
            MinedWithdrawals(scUID).Where(r => r.IsCompleted && r.Status != VBTCWithdrawalStatus.Completed).Select(r =>
            {
                var attested = Attestation.BtcAttestStore.Withdrawal(Attestation.BtcWithdrawals.RefOf(r.TransactionHash, scUID));
                // A released withdrawal is refunded its amount less the Bitcoin fee of its release (round 18: the full
                // amount was shown, and a wallet reconciling from this list would credit the fee too). The transaction that
                // closed it is a release, or its own payment to an address that became the vault's; either way its fee.
                var releaseFee = attested?.State == Attestation.VaultWithdrawalState.Released
                    ? Math.Min(Math.Max(attested.Pins.FirstOrDefault(p => p.Txid == attested.SettledTxid)?.FeeSats ?? 0, 0), attested.AmountSats) : 0;
                return (object)new
                {
                    RequestHash = r.TransactionHash,
                    r.Amount,
                    Refunded = r.Amount - releaseFee / Attestation.BtcAttestBalance.SatsPerBtc,
                    r.BTCDestination,
                    RequestTime = r.Timestamp,
                    r.RequestBlockHeight,
                    r.FeeRate,
                    Outcome = attested != null ? attested.State.ToString() : r.Status.ToString(),
                    Why = attested?.WaitingReason,
                    ClosedAtBlock = attested?.ClosedAtVfxHeight,
                };
            }).ToList();
    }
}
