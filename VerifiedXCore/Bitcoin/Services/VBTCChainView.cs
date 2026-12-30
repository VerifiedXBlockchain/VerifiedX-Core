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
            /// <summary>Whether the feature holds the proof in short, not the contract's own text (<see cref="ProofOnChain"/>).</summary>
            internal bool ProofInShort { get; init; }
            /// <summary>For display, at most <see cref="MaxDisplayChars"/> characters, as the description.</summary>
            public string Name { get; init; } = "";
            public string Description { get; init; } = "";
            public string SmartContractUID => State.SmartContractUID;
            public string OwnerAddress => State.OwnerAddress;
        }

        // Decompiling runs the contract code, so the parsed feature is cached per contract, keyed on its code digest, and apart for a read
        // whose runs have limits and one whose runs have none (VBTCService.ReadIsRunLimited): code that catches a limit can answer otherwise.
        // Kept for every contract asked for and never dropped: blocks go over all vaults, and none may run their code again for it. So each entry
        // is bounded, whatever its code answers (ForMemory).
        private static readonly ConcurrentDictionary<(string Uid, bool RunLimited), Entry> _cache = new();

        /// <param name="ProofInShort">Whether the proof is not the contract's own text.</param>
        /// <param name="InShort">Whether any of the texts the key's row is made of is not (<see cref="GetVaultAsWritten"/>).</param>
        private sealed record Entry(string Digest, TokenizationV2Feature? Feature, string Name, string Description, bool ProofInShort = false, bool InShort = false)
        {
            /// <summary>About what the entry's texts take in memory.</summary>
            public long Bytes => VBTCService.VaultFactsBytes(Feature?.DepositAddress, Feature?.ValidatorAddressesSnapshot)
                + 2L * (Digest.Length + Name.Length + Description.Length + (Feature?.FrostGroupPublicKey?.Length ?? 0) + (Feature?.DKGProof?.Length ?? 0));
        }

        /// <summary>The most an entry weighs: the texts <see cref="ForMemory"/> leaves of a vault, its display texts and its digest.</summary>
        internal static readonly long MostEntryBytes = VBTCService.VaultFactsBytes(null, null)
            + FROST.FrostDkgAttestation.MostNamesKept * (VBTCService.VaultFactsBytes(null, new[] { "" }) - VBTCService.VaultFactsBytes(null, null) + 2L * FROST.FrostDkgAttestation.MaxNameChars)
            + 2L * (FROST.FrostDkgAttestation.MostProofChars(FROST.FrostDkgAttestation.MaxParticipants) + 2 * FROST.FrostDkgAttestation.MaxValueChars + 2 * MaxDisplayChars + 64);

        private static bool Kept((string Uid, bool RunLimited) key, string digest, out Entry entry) => _cache.TryGetValue(key, out entry!) && entry.Digest == digest;

        /// <summary>Tests only: what is kept of a contract, in bytes; null when nothing is.</summary>
        internal static long? KeptForTests(string uid) =>
            _cache.TryGetValue((uid, true), out var kept) || _cache.TryGetValue((uid, false), out kept) ? kept.Bytes : null;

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
        /// What is kept of a vault, and what every reader of it gets but the apply of its creation (<see cref="GetVaultAsWritten"/>): the feature
        /// without the texts no reader uses (asset name and ticker, image, ceremony id, linked contract), each holder named once, and no text
        /// longer than a key ceremony's. An entry is kept in memory for every vault on chain, and code can answer with any number of names and
        /// any amount of padding, which its creation's check need not have seen. A list that is not kept as it is written is in the canonical
        /// order, as a wallet's record keeps it (VBTCContractV2.RecordedValidators) and the signers read it. An address is trimmed before it is cut,
        /// as the apply reads it. The proof's readers parse it; an answer that shows one vault's proof gives the contract's own text
        /// (<see cref="ProofOnChain"/>).
        /// </summary>
        private static Entry ForMemory(Entry read)
        {
            ShorteningForTests?.Invoke();
            var made = read.Feature!;
            const int most = FROST.FrostDkgAttestation.MostNamesKept, longest = FROST.FrostDkgAttestation.MaxNameChars, value = FROST.FrostDkgAttestation.MaxValueChars;
            var names = made.ValidatorAddressesSnapshot;
            var each = names?.Distinct(StringComparer.Ordinal).ToList();
            var tooMuch = each != null && (each.Count > most || each.Any(n => n?.Length > longest));
            if (tooMuch || each?.Count != names?.Count)
            {
                names = FROST.FrostDkgAttestation.Canonical(each!.Select(n => TokenAccount.Cut(n, longest)));
                // Of too many names the addresses stay first: a holder that votes or signs is one of them.
                if (names.Count > most)
                    names = FROST.FrostDkgAttestation.Canonical(names.Where(AddressValidateUtility.IsAddressAmongNames).Concat(names).Distinct(StringComparer.Ordinal).Take(most));
            }
            var kept = new TokenizationV2Feature
            {
                AssetName = "", AssetTicker = "", ImageBase = "", CeremonyId = "", LinkedContractUID = null,
                DepositAddress = made.DepositAddress?.Length > value ? TokenAccount.Cut(made.DepositAddress.Trim(), value) : made.DepositAddress!,
                FrostGroupPublicKey = TokenAccount.Cut(made.FrostGroupPublicKey, value), ValidatorAddressesSnapshot = names!,
                DKGProof = FROST.FrostDkgAttestation.ProofToKeep(made.DKGProof)!,
                Version = made.Version, RequiredThreshold = made.RequiredThreshold, ProofBlockHeight = made.ProofBlockHeight, IsS3C = made.IsS3C,
            };
            var proofInShort = kept.DKGProof != made.DKGProof;
            return read with
            {
                Feature = kept, ProofInShort = proofInShort,
                InShort = proofInShort || tooMuch || kept.DepositAddress != made.DepositAddress || kept.FrostGroupPublicKey != made.FrostGroupPublicKey,
            };
        }

        /// <summary><see cref="ForMemory"/>, tried three times; null when this node lacks the memory for it each time (<paramref name="lack"/>).</summary>
        private static Entry? Shortened(Entry read, out Exception? lack)
        {
            lack = null;
            if (read.Feature == null) return read;
            for (var tries = 1; ; tries++)
                try { return ForMemory(read); }
                catch (OutOfMemoryException ex) { if (tries >= 3) { lack = ex; return null; } }
        }

        /// <summary>Tests only: runs as a vault's texts are about to be shortened.</summary>
        internal static Action? ShorteningForTests;

        // Keep the original display fields of a few recent vaults separately, keyed by the exact feature kept for
        // this code and its run limits. Two generations, each with at most eight entries and 2 MiB of display text.
        private static readonly TwoGenerationCache<TokenizationV2Feature, TokenizationV2Feature> _details =
            new(8, 2 * 1024 * 1024, f => 2L * ((f.DKGProof?.Length ?? 0) + (f.DepositAddress?.Length ?? 0)
                + (f.FrostGroupPublicKey?.Length ?? 0) + (f.LinkedContractUID?.Length ?? 0)), ReferenceEqualityComparer.Instance);

        internal static TokenizationV2Feature? KeptDetails(SmartContractStateTrei state)
        {
            using (AsMade(VBTCService.WatchedSince(state.SmartContractUID)))
            {
                if (!_cache.TryGetValue((state.SmartContractUID, VBTCService.ReadIsRunLimited), out var entry)
                    || !entry.ProofInShort || entry.Digest != DigestOf(state.ContractData)) return null;
                if (_details.TryGet(entry.Feature!, out var details)) return details;
            }
            // The short entry can outlast its proof. Restore the caller's clock before reading the code again.
            return FromState(state, out _, out _, asWritten: true)?.Feature;
        }

        /// <summary>The proof as written, read again only if the longer text is no longer kept.</summary>
        internal static string? ProofOnChain(Vault vault) =>
            !vault.ProofInShort ? vault.Feature.DKGProof
            : _details.TryGet(vault.Feature, out var details) ? details.DKGProof
            : (FromState(vault.State, out _, out _, asWritten: true) ?? throw new InvalidOperationException("The vault's key ceremony proof cannot be read now. Ask again.")).Feature.DKGProof;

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
        /// The on-chain vault with the texts as its code gives them, for the apply of its creation: the row of its key holds them, and is the
        /// same on every node whatever a node keeps in memory. Its code is run for it unless what is kept is as written.
        /// </summary>
        internal static Vault? GetVaultAsWritten(string? scUID) =>
            string.IsNullOrEmpty(scUID) ? null : FromState(SmartContractStateTrei.GetSmartContractHeader(scUID)?.WithoutLedger(), out _, out _, asWritten: true);

        /// <summary>
        /// The vault in <paramref name="state"/>, or null when it is none. One the chain watches is what the apply of its creation read, to
        /// every reader on every node: which read of it a node happens to make first, after a start say, is not for a block to depend on, and
        /// code that catches a limit can answer a read with other limits otherwise. So its code is run here with the limits of the block it
        /// was made in and no read budget, whoever asks. Of any other contract a block reads what an apply there reads.
        /// </summary>
        public static Vault? FromState(SmartContractStateTrei? state) => FromState(state, out _, out _);

        /// <summary><see cref="FromState(SmartContractStateTrei?)"/>. <paramref name="failed"/>: null because a read of the code failed, which a later one may not.</summary>
        internal static Vault? FromState(SmartContractStateTrei? state, out bool failed) => FromState(state, out failed, out _);

        /// <summary>
        /// As <see cref="FromState(SmartContractStateTrei?, out bool)"/>. <paramref name="read"/>: whether the code was read or fails each time, so that
        /// null says it is no vault's. Code that fails each time is both, until it is asked again.
        /// <paramref name="asWritten"/>: with the texts as the code gives them (<see cref="GetVaultAsWritten"/>, <see cref="ProofOnChain"/>); what is
        /// kept of them is what is kept for any reader.
        /// </summary>
        internal static Vault? FromState(SmartContractStateTrei? state, out bool failed, out bool read, bool asWritten = false)
        {
            failed = read = false;
            if (state == null || string.IsNullOrEmpty(state.SmartContractUID) || string.IsNullOrEmpty(state.ContractData))
                return null;
            var made = VBTCService.WatchedSince(state.SmartContractUID);
            // One definition of "a vault" for every reader (deposit address, signers, registration for watching). A watched one is known.
            if ((made == null || VBTCService.JudgedBelowTheTextCount) && !VBTCService.IsVbtcV2Contract(state, out failed))
                return null;

            var digest = DigestOf(state.ContractData);
            var forABlock = VerifiedXCore.Services.ContractClock.BlockHeight != null; // (ContractReadScope.InBlock is so at admission too, below Globals.StoredReadBudgetHeight)
            // By who asks: a block takes no failure of this node's own reads, nor of those for a transaction offered to it.
            var failureKey = VBTCService.FailureKey(forABlock || VerifiedXCore.Trillium.ContractReadScope.ReadsForItself ? "view" : "view offered", state.SmartContractUID, digest);
            var forItself = VerifiedXCore.Trillium.ContractReadScope.ForItself;
            using var asMade = AsMade(made);
            var key = (state.SmartContractUID, VBTCService.ReadIsRunLimited);
            bool Have(out Entry kept) => Kept(key, digest, out kept) && !(asWritten && kept.InShort);
            if (!Have(out var entry))
            {
                // For a request: a few are read at a time. Waited for before the contract's lock, which a block can wait for.
                using var place = VerifiedXCore.Trillium.ContractRequestReads.Place(forItself);
                if (key.ReadIsRunLimited)
                {
                    if (!Have(out entry) && !ReadCode(state, key, digest, failureKey, forItself, asWritten, out entry, out failed)) return null;
                }
                else
                {
                    var reading = _readingWithoutLimits.GetOrAdd(state.SmartContractUID, _ => new object());
                    lock (forABlock ? reading : _ownReadWithoutLimits)
                    lock (reading)
                        if (!Have(out entry) && !ReadCode(state, key, digest, failureKey, forItself, asWritten, out entry, out failed)) return null;
                }
            }

            read = true;
            return entry.Feature == null ? null : new Vault { State = state, Feature = entry.Feature, ProofInShort = entry.ProofInShort, Name = entry.Name, Description = entry.Description };
        }

        /// <summary>The limits a watched vault's code is run with: those of the block it was made in (<paramref name="made"/>: VBTCService.WatchedSince).</summary>
        private static IDisposable? AsMade(long? made) => made is long height ? VerifiedXCore.Services.ContractClock.ForBlock(null, height) : null;

        /// <summary>
        /// Runs the contract's code and keeps what it says; false when it cannot be read now. It is a vault's by the rule its creation was
        /// applied under (VBTCService.IsVbtcV2Contract), asked again here: a judgement below Globals.ContractTextReadCountHeight that found no
        /// vault let a watched one's code be replaced. Code that reads the clock then says nothing that can be kept: it is no vault's. Nor is
        /// code that fails each time, or whose text can never be read. That is told from a failure of this node (its memory, a race) by trying
        /// again, three times in all, and is held for a while only (VBTCService.DecompileFailureHoldMs), for reads of its kind. A lack of memory
        /// is never taken for the code's failure, nor remembered; one that lasts is passed on, as a fault of the disk is, and answers nothing
        /// (SmartContractMain.GenerateSmartContractInMemory). It is "not now" only to a read of this node's own, and for a vault made before
        /// Globals.ContractRunLimitsHeight: its code runs without limits, and code put in its place could take more than any node has.
        /// <paramref name="failed"/>: the answer is a failure, which a later read may not have.
        /// </summary>
        private static bool ReadCode(SmartContractStateTrei state, (string Uid, bool RunLimited) key, string digest, string failureKey, bool forItself, bool asWritten, out Entry entry, out bool failed)
        {
            entry = new Entry(digest, null, "", "");
            failed = true;
            if (VBTCService.DecompileFailureHeld(failureKey)) return true; // it failed each time: not run again until the hold lapses
            var plain = VBTCService.RuleHeight >= Globals.PathAuditRulesHeight;
            Exception? fault = null;
            var why = plain ? VerifiedXCore.Services.LedgerIntegrityRules.NotTimelessBecauseReadAgain(state.ContractData, out fault) : null;
            if (why != null && fault == null)
            {
                failed = why == VerifiedXCore.Services.LedgerIntegrityRules.CannotBeRead;
                if (failed) VBTCService.HoldDecompileFailure(failureKey); else _cache[key] = entry;
                return true;
            }
            for (int tries = 1, own = 0; ; tries++)
            {
                try
                {
                    using var asApplied = VerifiedXCore.Trillium.ContractReadScope.InBlock ? VerifiedXCore.Trillium.ContractReadScope.Suspend(forItself) : null;
                    var sc = SmartContractMain.GenerateSmartContractInMemory(state.ContractData);
                    var raw = plain && !VerifiedXCore.Services.LedgerIntegrityRules.VaultCodeIsPlain(sc) ? null
                        : sc?.Features?.FirstOrDefault(f => f != null && f.FeatureName == FeatureName.TokenizationV2)?.FeatureFeatures;
                    var feature = raw as TokenizationV2Feature ?? (raw == null ? null : JsonConvert.DeserializeObject<TokenizationV2Feature>(raw.ToString() ?? ""));
                    entry = new Entry(digest, feature, TokenAccount.Cut(sc?.Name ?? "", MaxDisplayChars), TokenAccount.Cut(sc?.Description ?? "", MaxDisplayChars));
                    var kept = Shortened(entry, out var lack);
                    // Blocks judge by the texts as they are kept, so no reader gets them longer because this node had no memory to shorten
                    // them: that is a lack of memory as in the read itself. The apply has all it asks for, and a later read keeps it.
                    if (!asWritten) entry = kept ?? throw VerifiedXCore.Services.LedgerIntegrityRules.CodeNotRead(lack!);
                    VBTCService.DecompileSucceeded(failureKey);
                    if (fault == null && kept != null)
                    {
                        if (kept.ProofInShort && feature != null)
                            _details.Set(kept.Feature!, new TokenizationV2Feature
                            {
                                DepositAddress = feature.DepositAddress, FrostGroupPublicKey = feature.FrostGroupPublicKey,
                                RequiredThreshold = feature.RequiredThreshold, DKGProof = feature.DKGProof, ProofBlockHeight = feature.ProofBlockHeight,
                                IsS3C = feature.IsS3C, LinkedContractUID = feature.LinkedContractUID,
                            });
                        _cache[key] = kept;
                    }
                    failed = false;
                    return true;
                }
                catch (NodeStateFaultException ex) when (forItself && VerifiedXCore.Services.LedgerIntegrityRules.IsLackOfMemory(ex)) { return false; } // (read three times by then)
                catch (Exception ex) when (ex is not NodeStateFaultException && (tries < 3 || !VBTCService.DecompileFaultIsNodeLocal(ex)))
                {
                    // (A limit of this node's own reads is no failure of the code: a block's apply reads without it.)
                    if (ex is VerifiedXCore.Trillium.ContractReadLimitException) { failed = false; return false; }
                    if (!VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) own++;
                    if (tries < 3) continue;
                    if (own < 3) return false;
                    VBTCService.HoldDecompileFailure(failureKey);
                    return true;
                }
            }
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
            /// <summary>
            /// How long, in all, the reads of one request may have waited for their turn: that is no time of its share, but its caller waits
            /// for it too. What was read by then is kept, and asking again gets further. (Tests lower it.)
            /// </summary>
            internal static int MostWaitedMs = 15_000;

            /// <summary>This process's clock for it. It decides only how far an answer gets. (Tests move it.)</summary>
            internal static Func<long> ClockMs = () => Environment.TickCount64;

            /// <summary><see cref="ClockMs"/>, but it stands still while a read of the request waits for its turn (ContractRequestReads).</summary>
            private static long NowMs() => ClockMs() - VerifiedXCore.Trillium.ContractRequestReads.WaitedMs;

            /// <summary>How long, in all, an answer that is given in parts waits for Bitcoin servers: its caller waits for it too.</summary>
            internal const int MostServerMs = 40_000;

            private readonly int _mostMs;
            private readonly bool _inParts;
            private long _serverMs;
            private long _from = NowMs();
            private long _chars;
            private bool _begun;

            public PassShare(int mostMs = MostMs, bool inParts = false) => (_mostMs, _inParts) = (mostMs, inParts);

            /// <summary>
            /// The share for what an answer does with each vault an address has: anyone can name an address on their vault.
            /// <paramref name="inParts"/>: the next answer goes on where this one ends. (A plan starts over: one that ended for its waits for
            /// Bitcoin servers would never be made for an owner of many vaults.)
            /// </summary>
            public static PassShare OfItsVaults(bool inParts) => new(MostMsItsVaults, inParts);
            internal const int MostMsItsVaults = 5_000;

            /// <summary>Waits for a Bitcoin server's answer, which costs this node nothing and does not count: an owner of many vaults waits for many.</summary>
            public async Task<T> NotCounting<T>(Task<T> answer)
            {
                var from = NowMs();
                try { return await answer; }
                finally
                {
                    var waited = NowMs() - from;
                    _from += waited;
                    _serverMs += waited;
                }
            }

            /// <summary>Counts the text of a vault the answer gives.</summary>
            public void Give(Vault vault) => _chars += 1_000 + vault.Name.Length + vault.Description.Length
                + (vault.Feature.DKGProof?.Length ?? 0) + (vault.Feature.ValidatorAddressesSnapshot?.Sum(a => (a?.Length ?? 0) + 3L) ?? 0);

            /// <summary>Whether the pass was ended by what asking again gets past, not by how much there is to go over: its reads waited too long for others', or its caller went away.</summary>
            public bool CutShort { get; private set; }

            /// <summary>Whether the answer goes on to another contract. The first always is: an answer that found nothing used up would never get further.</summary>
            public bool Another()
            {
                var gone = VerifiedXCore.Trillium.ContractRequestReads.CallerGone;
                CutShort = gone || (_begun && VerifiedXCore.Trillium.ContractRequestReads.WaitedMs >= MostWaitedMs);
                if (gone) return false; // nobody is there to ask again
                var more = !_begun || (!CutShort && NowMs() - _from < _mostMs && _chars < MostChars && (!_inParts || _serverMs < MostServerMs));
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
        /// How far the answers for an address have got (<see cref="VaultsFor"/>), kept while one answer is not enough: in each of its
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
        /// contract's document, over those with a ledger. While the ledgers are moved, one after the other, a contract's holders are in one of
        /// the two places, so both are gone over, the documents first: one that moves meanwhile is found in the second. A vault the chain
        /// watches is known as one without its code; the others are read.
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
            var lists = of.Item3 ? new[] { HeldOnMovedLedgers(address), OwnedBy(address) } : new[] { HeldInDocuments(address), HeldOnMovedLedgers(address), OwnedBy(address) };
            string[] FromTheFirst() => lists.Select(_ => "").ToArray();
            var found = before?.Found.ToArray() ?? FromTheFirst();
            var read = before?.Read.ToArray() ?? FromTheFirst();
            var failedAt = before?.FailedAtMs;
            var vaults = before == null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(before.Vaults, StringComparer.Ordinal);
            if (before is { All: true } && failedAt != null && PassShare.ClockMs() - failedAt >= ReadFailedAgainMs) (read, failedAt) = (FromTheFirst(), null);

            var toRead = lists.Select((_, i) => read[i] != found[i]).ToArray();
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
        internal static bool AnswerKept(SmartContractHeader contract)
        {
            if (string.IsNullOrEmpty(contract.ContractData)) return true;
            if (!VBTCService.VaultAnswerKept(contract)) return false;
            if (!VBTCService.IsVbtcV2ContractHeader(contract)) return true;
            using var asMade = AsMade(VBTCService.WatchedSince(contract.SmartContractUID));
            return Kept((contract.SmartContractUID, VBTCService.ReadIsRunLimited), DigestOf(contract.ContractData), out _);
        }

        // ── Withdrawals (tables written by every node from mined REQUEST / COMPLETE / CANCEL transactions) ─────────────

        /// <summary>Mined withdrawal rows for a contract (rows with no request hash exist only on the API node that served them).</summary>
        public static List<VBTCWithdrawalRequest> MinedWithdrawals(string scUID) =>
            (VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb() is { } requests ? VBTCWithdrawalRequest.RowsOfContract(requests, scUID) : new List<VBTCWithdrawalRequest>()) // in the scan's order (rounds 33, 34)
                .Where(x => !string.IsNullOrEmpty(x.TransactionHash))
                .OrderBy(x => x.RequestBlockHeight).ThenBy(x => x.Timestamp).ToList();

        /// <summary>The contract's withdrawal that is still open (not completed, not expired), if any.</summary>
        public static VBTCWithdrawalRequest? ActiveWithdrawal(string scUID) => ActiveWithdrawal(scUID, MinedWithdrawals(scUID));

        /// <summary>As above, of the contract's <see cref="MinedWithdrawals"/> that the caller has read.</summary>
        internal static VBTCWithdrawalRequest? ActiveWithdrawal(string scUID, List<VBTCWithdrawalRequest> mined)
        {
            // A vault the chain watches: a request is open until consensus closes it (paid, void, expired unpinned,
            // cancelled). A pinned one does not age out: it is still going to be paid.
            if (Attestation.BtcAttestBalance.IsAttestedVault(scUID))
                return mined.LastOrDefault(r => !r.IsCompleted);

            var height = Globals.LastBlock?.Height ?? 0;
            var now = TimeUtil.GetTime();
            return mined.LastOrDefault(r => VBTCWithdrawalRequest.IsStillBlocking(r, height, now));
        }

        public static bool HasActiveWithdrawal(string scUID) => ActiveWithdrawal(scUID) != null;

        /// <summary>
        /// The contract's withdrawal status as the local record tracks it (Requested while open, Cancellation_Requested while a
        /// cancellation vote is pending, Completed after the last one completed, None otherwise), derived from chain data.
        /// </summary>
        public static VBTCWithdrawalStatus WithdrawalStatus(string scUID) => WithdrawalStatus(scUID, MinedWithdrawals(scUID));

        /// <summary>As above, of the contract's <see cref="MinedWithdrawals"/> that the caller has read.</summary>
        internal static VBTCWithdrawalStatus WithdrawalStatus(string scUID, List<VBTCWithdrawalRequest> mined)
        {
            var active = ActiveWithdrawal(scUID, mined);
            if (active != null)
                return VBTCWithdrawalCancellation.HasPendingCancellation(active.TransactionHash, TimeUtil.GetTime(), scUID)
                    ? VBTCWithdrawalStatus.Cancellation_Requested
                    : active.Status == VBTCWithdrawalStatus.None ? VBTCWithdrawalStatus.Requested : active.Status;
            var last = mined.LastOrDefault();
            return last != null && last.Status == VBTCWithdrawalStatus.Completed ? VBTCWithdrawalStatus.Completed : VBTCWithdrawalStatus.None;
        }

        /// <summary>
        /// Completed withdrawals of a contract. The completing transaction and its time are recorded on the row from this
        /// release on; for older rows they come from this node's local record when it has one, else they are empty.
        /// </summary>
        public static List<VBTCWithdrawalHistory> WithdrawalHistory(string scUID, VBTCContractV2? local = null) => HistoryOf(Completed(MinedWithdrawals(scUID)), local);

        /// <summary>Those of a contract's <see cref="MinedWithdrawals"/> that were completed.</summary>
        internal static List<VBTCWithdrawalRequest> Completed(List<VBTCWithdrawalRequest> mined) => mined.Where(r => r.Status == VBTCWithdrawalStatus.Completed).ToList();

        /// <summary><see cref="WithdrawalHistory"/> for completed withdrawals that the caller has read.</summary>
        internal static List<VBTCWithdrawalHistory> HistoryOf(IEnumerable<VBTCWithdrawalRequest> completed, VBTCContractV2? local) =>
            completed.Select(r =>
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
