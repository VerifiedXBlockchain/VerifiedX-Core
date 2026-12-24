using System.Collections.Concurrent;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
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
        public sealed class PassShare
        {
            /// <summary>The time an answer goes on for.</summary>
            internal const int MostMs = 1_000;
            /// <summary>The text of the vaults an answer gives: a key ceremony's proof and its holders can be a few hundred thousand characters. (Tests lower it.)</summary>
            internal static long MostChars = 8_000_000;

            /// <summary>This process's clock for it. It decides only how far an answer gets. (Tests move it.)</summary>
            internal static Func<long> ClockMs = () => Environment.TickCount64;

            private readonly int _mostMs;
            private long _from = ClockMs();
            private long _chars;
            private bool _begun;

            public PassShare(int mostMs = MostMs) => _mostMs = mostMs;

            /// <summary>The share for what an answer does with each vault an address has: anyone can name an address on their vault.</summary>
            public static PassShare OfItsVaults() => new(MostMsItsVaults);
            internal const int MostMsItsVaults = 5_000;

            /// <summary>Waits for a Bitcoin server's answer, which costs this node nothing and does not count: an owner of many vaults waits for many.</summary>
            public async Task<T> NotCounting<T>(Task<T> answer)
            {
                var from = ClockMs();
                try { return await answer; }
                finally { _from += ClockMs() - from; }
            }

            /// <summary>Counts the text of a vault the answer gives.</summary>
            public void Give(Vault vault) => _chars += 1_000 + vault.Name.Length + vault.Description.Length
                + (vault.Feature.DKGProof?.Length ?? 0) + (vault.Feature.ValidatorAddressesSnapshot?.Sum(a => (a?.Length ?? 0) + 3L) ?? 0);

            /// <summary>Whether the answer goes on to another contract. The first always is: an answer that found nothing used up would never get further.</summary>
            public bool Another()
            {
                var more = !_begun || (ClockMs() - _from < _mostMs && _chars < MostChars);
                _begun = true;
                return more;
            }
        }

        /// <summary>
        /// Gives <paramref name="take"/> the vBTC V2 contracts on chain in the order they were made, or those <paramref name="owner"/> owns
        /// in the order they were last changed, from where an answer before stopped (<paramref name="after"/>: what it returned; null for
        /// the first), until the answer's share is used up (<see cref="PassShare"/>). Returns where to go on, or null when there are no more.
        /// </summary>
        public static string? ForEachVault(string? owner, string? after, Action<Vault> take)
        {
            var share = new PassShare();
            foreach (var (place, contract) in owner == null ? Made(after) : Owned(owner, after))
            {
                if (!share.Another()) return after;
                if (contract != null && FromState(contract.WithoutLedger()) is { } vault)
                {
                    share.Give(vault);
                    take(vault);
                }
                after = place;
            }
            return null;

            static IEnumerable<(string Place, SmartContractHeader? Contract)> Made(string? after) =>
                long.TryParse(string.IsNullOrEmpty(after) ? "0" : after, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
                    ? SmartContractStateTrei.HeadersAfter(id).Select(c => (c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), (SmartContractHeader?)c))
                    : throw new ArgumentException(NotANext);

            static IEnumerable<(string Place, SmartContractHeader? Contract)> Owned(string owner, string? after)
            {
                var place = "";
                if (!string.IsNullOrEmpty(after))
                {
                    try { place = Encoding.UTF8.GetString(BoundedDecode.Hex(after, 1_023)); } catch (FormatException) { }
                    if (ChangeOrder.Compare(place, ChangeOrder.Start(owner)) < 0 || ChangeOrder.Compare(place, ChangeOrder.End(owner)) > 0) throw new ArgumentException(NotANext);
                }
                return SmartContractStateTrei.OwnedByChange(owner, place).Select(c => (Convert.ToHexString(Encoding.UTF8.GetBytes(c.Place)), c.Contract));
            }
        }

        private const string NotANext = "after is not the Next of an answer to this call.";

        /// <summary>
        /// How far the answers for an address have got (<see cref="VaultsFor"/>), kept while one answer is not enough: in each of its two
        /// lists of contracts, the place through which the vaults known without running code were taken, and the one through which the
        /// others were read; and the vaults found.
        /// </summary>
        private sealed record GoneOver((object? Store, long TimesTakenBack, bool LedgersMoved) Of, string[] Found, string[] Read, bool All, long? FailedAtMs, HashSet<string> Vaults);

        private static readonly TwoGenerationCache<string, GoneOver> _goneOver = new(1_024, 200_000, g => 1 + g.Vaults.Count, StringComparer.Ordinal);

        /// <summary>How long after code failed to run the contracts of an address too many for one answer are read again. (Fewer are gone over by every answer.)</summary>
        internal const long ReadFailedAgainMs = 600_000;

        /// <summary>
        /// The vBTC V2 contracts on chain that <paramref name="address"/> owns or has ledger rows on (or did, when an earlier answer got to
        /// them). Found by the address, not by going over every contract; before Globals.VaultLedgerHeight, when the holders are inside each
        /// contract's document, over those with a ledger. A vault the chain watches is known as one without its code; the others are read.
        ///
        /// What anyone sends an address is in its lists too, so an answer has a share for each list, and one for the code it runs
        /// (<see cref="PassShare"/>). When they are used up <paramref name="complete"/> is false, and the next answer goes on from there.
        /// </summary>
        public static List<string> VaultsFor(string? address, out bool complete)
        {
            complete = true;
            if (string.IsNullOrEmpty(address)) return new List<string>();
            // Before anything is read, and in this order (StateData.TimesTakenBack).
            var of = ((object?)DbContext.DB_SmartContractStateTrei, StateData.TimesTakenBack, Attestation.VaultLedgerStore.MovedInThisState());
            var through = StateData.StateAppliedThrough;
            var before = _goneOver.TryGet(address, out var kept) && kept.Of.Equals(of) ? kept : null;
            var lists = new[] { of.Item3 ? HeldOnMovedLedgers(address) : HeldInDocuments(address), OwnedBy(address) };
            var found = before?.Found.ToArray() ?? new[] { "", "" };
            var read = before?.Read.ToArray() ?? new[] { "", "" };
            var failedAt = before?.FailedAtMs;
            var vaults = before == null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(before.Vaults, StringComparer.Ordinal);
            if (before is { All: true } && failedAt != null && PassShare.ClockMs() - failedAt >= ReadFailedAgainMs) (read, failedAt) = (new[] { "", "" }, null);

            var toRead = new[] { read[0] != found[0], read[1] != found[1] };
            for (var i = 0; i < lists.Length; i++)
            {
                var (share, place) = (new PassShare(), found[i]);
                foreach (var contract in lists[i].After(place))
                {
                    if (!share.Another()) { complete = false; break; }
                    if (contract.Uid != null)
                    {
                        if (Attestation.BtcAttestBalance.IsAttestedVault(contract.Uid)) vaults.Add(contract.Uid);
                        else if (contract.Header() is { } header)
                        {
                            if (!AnswerKept(header)) toRead[i] = true;
                            else if (FromState(header.CodeOnly()) != null) vaults.Add(contract.Uid);
                        }
                    }
                    place = contract.Place;
                }
                found[i] = ChangeOrder.Settled(place, lists[i].Whose, through);
            }

            var reads = new PassShare();
            for (var i = 0; i < lists.Length; i++)
            {
                if (!toRead[i]) { read[i] = found[i]; continue; }
                var place = read[i];
                foreach (var contract in lists[i].After(place))
                {
                    if (!reads.Another()) { complete = false; break; }
                    if (contract.Uid != null && !Attestation.BtcAttestBalance.IsAttestedVault(contract.Uid) && contract.Header() is { } header)
                    {
                        if (FromState(header.CodeOnly(), out var failed) != null) vaults.Add(contract.Uid);
                        if (failed) failedAt ??= PassShare.ClockMs();
                    }
                    place = contract.Place;
                }
                read[i] = ChangeOrder.Settled(place, lists[i].Whose, through);
            }

            // Not all of them when the state was being taken back or replaced meanwhile.
            complete &= StateData.TimesTakenBack == of.TimesTakenBack && !VerifiedXCore.Services.StateTreiStatusService.IsBeingReplaced();
            if (before != null || !complete) _goneOver.Set(address, new GoneOver(of, found, read, complete, failedAt, vaults));
            return vaults.ToList();
        }

        /// <summary>A list of an address's contracts, by <see cref="ChangeOrder.After"/>; a null UID for one that is not the address's.</summary>
        private sealed record ContractList(string Whose, Func<string, IEnumerable<(string Place, string? Uid, Func<SmartContractHeader?> Header)>> After);

        private static ContractList OwnedBy(string address) => new(address, place => SmartContractStateTrei.OwnedByChange(address, place)
            .Select(c => (c.Place, c.Contract?.SmartContractUID, (Func<SmartContractHeader?>)(() => c.Contract))));

        private static ContractList HeldOnMovedLedgers(string address) => new(address, place => Attestation.VaultLedgerStore.MovedLedgersNaming(address, place)
            .Select(c => (c.Place, c.ContractUid, (Func<SmartContractHeader?>)(() => SmartContractStateTrei.GetSmartContractHeader(c.ContractUid!)))));

        private static ContractList HeldInDocuments(string address) => new(SmartContractStateTrei.WithLedger, place => SmartContractStateTrei.WithLedgerByChange(place)
            .Select(c => (c.Place, Attestation.VaultLedgerStore.Names(c.Contract, address) ? c.Contract.SmartContractUID : null,
                (Func<SmartContractHeader?>)(() => SmartContractStateTrei.GetSmartContractHeader(c.Contract.SmartContractUID)))));

        /// <summary>Whether <see cref="GetVault"/> answers for the contract without running its code.</summary>
        internal static bool AnswerKept(string scUID) => SmartContractStateTrei.GetSmartContractHeader(scUID) is not { } header || AnswerKept(header);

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
