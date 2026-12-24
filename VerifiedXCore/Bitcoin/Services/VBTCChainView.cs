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
            /// <summary>The contract's state; without its ledger when it comes from a pass (<see cref="ForEachVault"/>).</summary>
            public SmartContractStateTrei State { get; init; } = null!;
            /// <summary>The vault's key and holders. Its display texts are empty here (<see cref="ForMemory"/>): read them from the contract's code.</summary>
            public TokenizationV2Feature Feature { get; init; } = null!;
            /// <summary>For display, at most <see cref="MaxDisplayChars"/> characters, as the description.</summary>
            public string Name { get; init; } = "";
            public string Description { get; init; } = "";
            public string SmartContractUID => State.SmartContractUID;
            public string OwnerAddress => State.OwnerAddress;
        }

        // Decompiling runs the contract code, so the parsed feature is cached per contract, keyed on its code digest.
        private static readonly ConcurrentDictionary<string, (string Digest, TokenizationV2Feature? Feature, string Name, string Description)> _cache = new();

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

        public static Vault? FromState(SmartContractStateTrei? state) => FromState(state, out _);

        /// <summary><see cref="FromState(SmartContractStateTrei?)"/>. <paramref name="failed"/>: null because a read of the code failed, which a later one may not.</summary>
        internal static Vault? FromState(SmartContractStateTrei? state, out bool failed)
        {
            failed = false;
            if (state == null || string.IsNullOrEmpty(state.SmartContractUID) || string.IsNullOrEmpty(state.ContractData))
                return null;
            // One definition of "a vault" for every reader (deposit address, signers, registration for watching).
            if (!VBTCService.IsVbtcV2Contract(state, out failed))
                return null;

            var digest = DigestOf(state.ContractData);
            if (!_cache.TryGetValue(state.SmartContractUID, out var entry) || entry.Digest != digest)
            {
                if (VBTCService.DecompileFailureHeld("view|" + state.SmartContractUID + "|" + digest))
                {
                    failed = true;
                    return null; // a settled failure, until its hold lapses
                }
                TokenizationV2Feature? feature = null;
                string name = "", description = "";
                try
                {
                    var sc = SmartContractMain.ReadStored(state);
                    var raw = sc?.Features?.FirstOrDefault(f => f != null && f.FeatureName == FeatureName.TokenizationV2)?.FeatureFeatures;
                    feature = raw as TokenizationV2Feature ?? (raw == null ? null : JsonConvert.DeserializeObject<TokenizationV2Feature>(raw.ToString() ?? ""));
                    name = sc?.Name ?? "";
                    description = sc?.Description ?? "";
                }
                catch (Exception ex) when (!VBTCService.DecompileFaultIsNodeLocal(ex))
                {
                    // (A limit of this node's own reads is no failure of the code: a block's apply reads without it.)
                    failed = ex is not VerifiedXCore.Trillium.ContractReadLimitException;
                    if (failed) VBTCService.DecompileFailureSettled("view|" + state.SmartContractUID + "|" + digest);
                    return null; // not cached: asked again next time, or once a settled failure's hold lapses
                }
                VBTCService.DecompileSucceeded("view|" + state.SmartContractUID + "|" + digest);
                entry = (digest, ForMemory(feature), TokenAccount.Cut(name, MaxDisplayChars), TokenAccount.Cut(description, MaxDisplayChars));
                _cache[state.SmartContractUID] = entry;
            }

            return entry.Feature == null ? null : new Vault { State = state, Feature = entry.Feature, Name = entry.Name, Description = entry.Description };
        }

        private static string DigestOf(string code) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(code)));

        /// <summary>
        /// What one answer may take of a pass over contracts. How many there are, and what their code does, is up to whoever makes
        /// them: one read has limits of its own (Trillium.ContractReadBudget), and this is the limit of all that an answer makes.
        /// </summary>
        internal sealed class PassShare
        {
            /// <summary>The time an answer goes on for.</summary>
            internal const int MostMs = 1_000;
            /// <summary>The text of the vaults an answer gives: a key ceremony's proof and its holders can be a few hundred thousand characters.</summary>
            internal const long MostChars = 8_000_000;

            /// <summary>This process's clock for it. It decides only how far an answer gets. (Tests move it.)</summary>
            internal static Func<long> ClockMs = () => Environment.TickCount64;

            private readonly long _from = ClockMs();
            private long _chars;
            private bool _begun;

            /// <summary>Counts the text of a vault the answer gives.</summary>
            public void Give(Vault vault) => _chars += 1_000 + vault.Name.Length + vault.Description.Length
                + (vault.Feature.DKGProof?.Length ?? 0) + (vault.Feature.ValidatorAddressesSnapshot?.Sum(a => (a?.Length ?? 0) + 3L) ?? 0);

            /// <summary>Whether the answer goes on to another contract. The first always is: an answer that found nothing used up would never get further.</summary>
            public bool Another()
            {
                var more = !_begun || (ClockMs() - _from < MostMs && _chars < MostChars);
                _begun = true;
                return more;
            }
        }

        /// <summary>
        /// Gives <paramref name="take"/> the vBTC V2 contracts on chain made after the contract with the id <paramref name="after"/>, in
        /// the order they were made, or those of them <paramref name="owner"/> owns, until the answer's share is used up
        /// (<see cref="PassShare"/>). Returns the id to go on after, or null when there are no more.
        /// </summary>
        public static long? ForEachVault(string? owner, long after, Action<Vault> take)
        {
            var share = new PassShare();
            foreach (var contract in SmartContractStateTrei.HeadersAfter(after, owner))
            {
                if (!share.Another()) return after;
                if (owner != null && contract.OwnerAddress != owner) continue;
                if (FromState(contract.WithoutLedger()) is { } vault)
                {
                    share.Give(vault);
                    take(vault);
                }
                after = contract.Id;
            }
            return null;
        }

        /// <summary>
        /// The vBTC V2 contracts on chain that <paramref name="address"/> owns or has ledger rows on. Found by the address, not by going
        /// over every contract (from Globals.VaultLedgerHeight; before it the holders are inside each contract's document). A vault the
        /// chain watches is known as one without reading its code. The others an address has are read, and with <paramref name="views"/>
        /// the watched ones first: then <see cref="GetVault"/> runs no code for any that is returned. <paramref name="complete"/> is false
        /// when the answer's share was used up before all were; what was read is kept, so the next answer for the address gets further.
        /// </summary>
        public static List<string> VaultsFor(string? address, out bool complete, bool views = false)
        {
            complete = true;
            var vaults = new List<string>();
            if (string.IsNullOrEmpty(address)) return vaults;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var (unreadWatched, unread) = (new List<string>(), new List<string>());
            // Each with a share of its own: what others send the address, of either kind, does not keep the rest from being found.
            foreach (var contracts in Attestation.VaultLedgerStore.MovedInThisState() ? new[] { Held(address), Owned(address) } : new[] { OwnedOrHeldBeforeTheMove(address) })
            {
                var share = new PassShare();
                foreach (var contract in contracts)
                {
                    if (!share.Another()) { complete = false; break; }
                    if (contract == null || string.IsNullOrEmpty(contract.SmartContractUID) || !seen.Add(contract.SmartContractUID)) continue;
                    var watched = Attestation.BtcAttestBalance.IsAttestedVault(contract.SmartContractUID);
                    if (watched && !views) vaults.Add(contract.SmartContractUID);
                    else if (!AnswerKept(contract)) (watched ? unreadWatched : unread).Add(contract.SmartContractUID);
                    else if (FromState(contract.CodeOnly()) != null) vaults.Add(contract.SmartContractUID);
                }
            }
            var reads = new PassShare();
            foreach (var uid in unreadWatched.Concat(unread))
            {
                if (!reads.Another()) { complete = false; break; }
                if (FromState(SmartContractStateTrei.GetSmartContractHeader(uid)?.CodeOnly()) != null) vaults.Add(uid);
            }
            return vaults;
        }

        private static IEnumerable<SmartContractHeader?> Owned(string address) =>
            SmartContractStateTrei.HeadersAfter(0, address).Select(c => c.OwnerAddress == address ? c : null);

        private static IEnumerable<SmartContractHeader?> Held(string address) =>
            Attestation.VaultLedgerStore.MovedLedgersNaming(address).Select(uid => uid == null ? null : SmartContractStateTrei.GetSmartContractHeader(uid));

        private static IEnumerable<SmartContractHeader?> OwnedOrHeldBeforeTheMove(string address) =>
            SmartContractStateTrei.StatesInOrder().Select(s => s.OwnerAddress == address || Attestation.VaultLedgerStore.Names(s, address)
                ? new SmartContractHeader(s.Id, s.SmartContractUID, s.ContractData, s.MinterAddress, s.OwnerAddress, s.NextOwner, s.IsLocked) : null);

        /// <summary>Whether <see cref="FromState(SmartContractStateTrei?)"/> answers for the contract without running its code.</summary>
        private static bool AnswerKept(SmartContractHeader contract) =>
            string.IsNullOrEmpty(contract.ContractData)
            || (VBTCService.VaultAnswerKept(contract)
                && (!VBTCService.IsVbtcV2ContractHeader(contract)
                    || (_cache.TryGetValue(contract.SmartContractUID, out var kept) && kept.Digest == DigestOf(contract.ContractData))));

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
