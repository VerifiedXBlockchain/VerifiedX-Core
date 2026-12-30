using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Block-scan-based vBTC validator registry.
    /// Replaces the old persistent LiteDB approach with on-demand scanning of the last N blocks.
    /// 
    /// Validators send HEARTBEAT TXs every ~500 blocks, so scanning the last 1000 blocks
    /// guarantees we see every active validator at least once (REGISTER or HEARTBEAT).
    /// EXIT TXs within the window mark validators as inactive.
    /// 
    /// Results are cached per tip (its height and hash) — the 1000-block scan runs at most once per new block.
    /// </summary>
    public static class VBTCValidatorRegistry
    {
        /// <summary>
        /// How many blocks to scan for validator lifecycle TXs.
        /// At ~10s/block, 1000 blocks ≈ 2.8 hours — covers 2 full heartbeat cycles (500 blocks each).
        /// </summary>
        public const int SCAN_WINDOW = 1000;

        // Cached result + the tip it was computed at: by its hash too, another block can take its place at the same height
        private static List<VBTCValidator>? _cachedValidators;
        private static (long Height, string? Hash) _cachedAt = (-1, null);
        private static readonly object _cacheLock = new object();

        /// <summary>
        /// Returns the current active validator set by scanning the last 1000 blocks
        /// for REGISTER, HEARTBEAT, and EXIT transactions.
        /// Cached per tip — recomputed only when a new block arrives, or another one takes the last one's place.
        /// </summary>
        public static List<VBTCValidator> GetActiveValidators()
        {
            if (!Globals.IsChainSynced)
                return new List<VBTCValidator>();

            var last = Globals.LastBlock;
            var tip = (last.Height, last.Hash);

            lock (_cacheLock)
            {
                if (_cachedValidators != null && _cachedAt == tip)
                    return _cachedValidators;
            }

            var validators = ScanBlocks(tip.Height, out var of);
            if (of == null || of != tip.Hash) return validators; // for this answer only (ScanBlocks)

            lock (_cacheLock)
            {
                _cachedValidators = validators;
                _cachedAt = tip;
            }

            return validators;
        }

        /// <summary>
        /// NEW-26: the active set as of a given height, derived from committed blocks only (no IsChainSynced gate, no
        /// wall clock) - deterministic on every node, including one replaying history. Consensus uses this; the cached
        /// GetActiveValidators() above returns nothing until the node is synced.
        /// </summary>
        public static List<VBTCValidator> GetActiveValidatorsAt(long height)
        {
            if (height < 0) return new List<VBTCValidator>();
            // One cached scan per (height, block hash at that height): admission checks many transactions against the same
            // tip, and a rollback that replaces the block changes the key.
            var tipHash = BlockchainData.StoredBlockHashAt(height); // the hash alone, as the block gives it: the whole block is not read for it
            if (string.IsNullOrEmpty(tipHash)) return ScanBlocks(height, out _, consensus: true); // no committed block to key on: never cached
            var cached = _atHeightCache; // a reference: read and replaced atomically
            if (cached != null && cached.Height == height && cached.Hash == tipHash)
                return cached.Validators.Select(Copy).ToList();
            var scanned = ScanBlocks(height, out var of, consensus: true);
            if (of == tipHash && !IsReadingAside) _atHeightCache = new AtHeight(height, tipHash, scanned.Select(Copy).ToList());
            return scanned;
        }

        private static readonly System.Threading.AsyncLocal<bool> _readingAside = new();

        /// <summary>
        /// Whether reads in this flow leave the single-entry caches of the live chain's reads as they are (a matching entry
        /// is still read; none is stored): set by <see cref="ReadingAside"/>, for reads at heights the live chain is not at.
        /// </summary>
        internal static bool IsReadingAside => _readingAside.Value;

        /// <summary>Marks this flow as reading aside (<see cref="IsReadingAside"/>) until the result is disposed.</summary>
        internal static IDisposable ReadingAside()
        {
            var prior = _readingAside.Value;
            _readingAside.Value = true;
            return new RestoreReadingAside(prior);
        }

        private sealed class RestoreReadingAside : IDisposable
        {
            private readonly bool _prior;
            public RestoreReadingAside(bool prior) => _prior = prior;
            public void Dispose() => _readingAside.Value = _prior;
        }

        /// <summary>
        /// The validators with a REGISTER or HEARTBEAT in the <paramref name="window"/> blocks up to <paramref name="height"/>
        /// and no EXIT after it, from committed blocks only (as <see cref="GetActiveValidatorsAt"/>, over a longer window).
        /// </summary>
        public static List<VBTCValidator> GetValidatorsSeenWithin(long height, int window) =>
            height < 0 ? new List<VBTCValidator>() : ScanBlocks(height, out _, consensus: true, windowBlocks: window);

        private sealed record AtHeight(long Height, string Hash, List<VBTCValidator> Validators);
        private static volatile AtHeight? _atHeightCache;

        private static VBTCValidator Copy(VBTCValidator v) =>
            Newtonsoft.Json.JsonConvert.DeserializeObject<VBTCValidator>(Newtonsoft.Json.JsonConvert.SerializeObject(v))!;

        /// <summary>
        /// Looks up a single validator by address from the active set.
        /// Returns null if the validator is not found or not active.
        /// </summary>
        public static VBTCValidator? GetValidator(string address)
        {
            if (string.IsNullOrEmpty(address))
                return null;
            return GetActiveValidators().FirstOrDefault(v => v.ValidatorAddress == address);
        }

        /// <summary>
        /// One validator from the active set as of <paramref name="height"/> (committed blocks only, as
        /// <see cref="GetActiveValidatorsAt"/>): the lookup for consensus. <see cref="GetValidator"/> answers "nobody" on a
        /// node that is still catching up, swallows database errors, and reads the node's tip rather than the block judged.
        /// </summary>
        public static VBTCValidator? GetValidatorAt(string? address, long height)
        {
            if (string.IsNullOrEmpty(address)) return null;
            return GetActiveValidatorsAt(height).FirstOrDefault(v => v.ValidatorAddress == address);
        }

        /// <summary>The height whose active set judges a transaction: the block before its block, or before the next block at admission.</summary>
        public static long SetHeightFor(long? blockHeight) => (blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) - 1;

        /// <summary>
        /// S3C (§3.2): the exclusion point for ALL public ceremony/selection sites — the active
        /// set minus S3C validators. GetActiveValidators() stays inclusive for auth/consensus.
        /// With no S3C validators on-chain this returns the identical set as today.
        /// </summary>
        public static List<VBTCValidator> GetPublicValidators()
            => GetActiveValidators().Where(v => !v.IsS3C).ToList();

        /// <summary>
        /// NEW-26 (follow-up): whether an address holds the validator balance (5,000 VFX) in committed state now.
        /// Registration and heartbeat check the balance only at admission and nothing locks it, so one balance moved from
        /// address to address kept many registrations active. Counting only validators funded at the same moment makes N
        /// such validators cost N x 5,000 held at once. At block validation, committed state is the state after the
        /// previous block, so the answer is the same on every node.
        /// </summary>
        public static bool HoldsValidatorBalance(string? address) => HoldsValidatorBalance(address, 0M);

        /// <summary>
        /// <see cref="HoldsValidatorBalance(string?)"/> with <paramref name="addedBack"/> counted on the balance: what the
        /// current block's evidence burned from it, so the answer is the one the block's parent gives (ValidatorBond.FundedBefore).
        /// </summary>
        public static bool HoldsValidatorBalance(string? address, decimal addedBack)
        {
            if (string.IsNullOrEmpty(address)) return false;
            // No catch: this answer decides who is in a signer set and whose bond is funded. A database error read as
            // "does not hold it" gave this node other sets than the network's without a word; thrown, it fails the
            // block step or the transaction that asked, and the node is flagged.
            var account = StateData.GetSpecificAccountStateTrei(address);
            // Exact key: LiteDB lookups ignore case, so a case variant would read another address's balance.
            return account != null && string.Equals(account.Key, address, StringComparison.Ordinal)
                && account.Balance + addedBack >= VerifiedXCore.Services.ValidatorService.ValidatorRequiredAmount();
        }

        /// <summary>NEW-26 (follow-up): the validators that hold the validator balance now (see HoldsValidatorBalance).</summary>
        public static List<VBTCValidator> FundedOnly(IEnumerable<VBTCValidator> validators)
            => validators.Where(v => v != null && HoldsValidatorBalance(v.ValidatorAddress)).ToList();

        /// <summary>
        /// Returns the count of currently active validators.
        /// </summary>
        public static int GetActiveValidatorCount()
        {
            return GetActiveValidators().Count;
        }

        /// <summary>
        /// Invalidate the cache so the next call to GetActiveValidators() rescans.
        /// Call this if you need a fresh view before the next block arrives.
        /// </summary>
        public static void InvalidateCache()
        {
            lock (_cacheLock)
            {
                _cachedAt = (-1, null);
                _cachedValidators = null;
            }
        }

        /// <summary>Tests only: every set kept in memory is let go, the sets at heights and the blocks' summaries too (as at a restart).</summary>
        internal static void ForgetForTests()
        {
            InvalidateCache();
            _atHeightCache = null;
            _summaries.Clear();
        }

        /// <summary>
        /// Scans the last SCAN_WINDOW blocks for validator lifecycle transactions
        /// and builds a map of active validators.
        /// </summary>
        /// <param name="consensus">
        /// The scan decides consensus state (a signer set, the bonds, a ceremony's participants): a block that cannot
        /// be read is then an error to its caller, not an empty answer. A node that read "no validators" where its
        /// peers read forty held other state than they did and nothing said so.
        /// </param>
        /// <summary>A block's validator transactions, with the hashes that place it in the chain.</summary>
        private sealed record BlockSummary(string? Hash, string? PrevHash, List<Transaction> Transactions);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, BlockSummary> _summaries = new();
        private static volatile WeakReference? _summariesOf; // the open store they were read from
        [ThreadStatic] private static long _blocksReadOnThisThread;
        private static long _widestWindow = SCAN_WINDOW, _widestAskedAt, _highestAsked;

        /// <summary>Block summaries kept (tests).</summary>
        internal static int KeptSummariesForTests => _summaries.Count;

        /// <summary>Forgets the kept summaries and the windows asked (tests).</summary>
        internal static void ResetWindowForTests()
        {
            _summaries.Clear();
            (_widestWindow, _widestAskedAt, _highestAsked) = (SCAN_WINDOW, 0, 0);
        }

        /// <summary>Called when a scan read the block at a height from the store (tests).</summary>
        internal static Action<long>? BlockReadForTests;

        /// <summary>Blocks this thread read from the store to scan (tests).</summary>
        internal static long BlocksReadOnThisThread => _blocksReadOnThisThread;

        private static bool IsValidatorTx(Transaction tx) =>
            tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER
            || tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT
            || tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT;

        /// <summary>
        /// The window's blocks, oldest first, as their validator transactions. Every scan read every block of the window
        /// whole (up to 1,000; tens of seconds when they are full, and full blocks cost a few VFX), and a scan ran for each
        /// new height asked (fifth review, round 33). A block's summary is kept and reused while the block above it names
        /// its hash as its previous one, and the top block's while the store gives the same hash at its height: two heights asked
        /// in turn (a request at the tip while a block's transactions are applied) read the top block whole each time. Any
        /// other is read from the store.
        /// </summary>
        private static List<BlockSummary?> WindowOf(long scanFrom, long currentHeight)
        {
            var store = DbContext.DB;
            if (!ReferenceEquals(_summariesOf?.Target, store)) // kept of another store than the one now open
            {
                _summaries.Clear();
                _summariesOf = new WeakReference(store);
            }
            var window = new List<BlockSummary?>();
            var expected = BlockchainData.StoredBlockHashAt(currentHeight);
            for (long h = currentHeight; h >= scanFrom; h--)
            {
                BlockSummary? summary;
                if (expected != null && _summaries.TryGetValue(h, out var known) && known.Hash == expected)
                    summary = known;
                else
                {
                    var block = BlockchainData.GetBlockByHeight(h);
                    _blocksReadOnThisThread++;
                    BlockReadForTests?.Invoke(h);
                    summary = block == null ? null : new BlockSummary(block.Hash, block.PrevHash,
                        block.Transactions?.Where(IsValidatorTx).ToList() ?? new List<Transaction>());
                    if (summary != null && !string.IsNullOrEmpty(summary.Hash))
                        _summaries[h] = summary;
                    else
                        _summaries.TryRemove(h, out _);
                }
                window.Add(summary);
                expected = string.IsNullOrEmpty(summary?.PrevHash) ? null : summary!.PrevHash;
            }
            // Kept for the widest window asked so far, up to the highest block asked: a scan of the last SCAN_WINDOW blocks
            // otherwise dropped what a longer one (the days a Base seat is judged over, read at the tip) reuses at the
            // next block, and that one read its whole window from the store again.
            // A window no scan asked for over the last SCAN_WINDOW blocks is let go: the kept summaries shrink to what is
            // still read, instead of keeping the widest window ever asked for as long as the node runs.
            var asked = currentHeight - scanFrom;
            _highestAsked = Math.Max(_highestAsked, currentHeight);
            if (asked >= _widestWindow) (_widestWindow, _widestAskedAt) = (asked, Math.Max(_widestAskedAt, currentHeight));
            else if (_highestAsked - _widestAskedAt > SCAN_WINDOW) (_widestWindow, _widestAskedAt) = (Math.Max(SCAN_WINDOW, asked), _highestAsked);
            var keepFrom = currentHeight - _widestWindow - SCAN_WINDOW;
            var keepTo = _highestAsked + SCAN_WINDOW;
            foreach (var old in _summaries.Keys.Where(k => k < keepFrom || k > keepTo).ToList())
                _summaries.TryRemove(old, out _);
            window.Reverse();
            return window;
        }

        /// <summary>
        /// The validator transactions (register, heartbeat, exit) in the <paramref name="window"/> blocks up to
        /// <paramref name="height"/>, oldest first, from committed blocks and the same kept summaries the scans read. For
        /// displays: nothing here is consensus.
        /// </summary>
        internal static List<(long Height, Transaction Tx)> ValidatorTxsWithin(long height, int window)
        {
            var result = new List<(long, Transaction)>();
            if (height < 0) return result;
            var scanFrom = Math.Max(0, height - window);
            var summaries = WindowOf(scanFrom, height);
            for (long h = scanFrom; h <= height; h++)
                foreach (var tx in summaries[(int)(h - scanFrom)]?.Transactions ?? new List<Transaction>())
                    result.Add((h, tx));
            return result;
        }

        /// <summary>
        /// The hash of the block <paramref name="window"/> ends with, or null when blocks were taken away or replaced while it was read. Where
        /// each block is the one the block above it names, none was. Else, as on a node that misses a block, each height is asked again, from
        /// the top down, as blocks come back from the lowest up: the store still holds the same block there, or still none.
        /// </summary>
        private static string? TopOf(long scanFrom, List<BlockSummary?> window)
        {
            var top = window.Count == 0 ? null : window[^1]?.Hash;
            var chain = !string.IsNullOrEmpty(top);
            for (var i = window.Count - 2; chain && i >= 0; i--)
                chain = !string.IsNullOrEmpty(window[i]?.Hash) && window[i]!.Hash == window[i + 1]!.PrevHash;
            for (var i = window.Count - 1; !chain && i >= 0; i--)
                if (BlockchainData.StoredBlockHashAt(scanFrom + i) != window[i]?.Hash) return null;
            return top;
        }

        /// <param name="of">
        /// The hash of the block the answer is the active set of, or null when there is none, blocks were taken away or replaced while the scan
        /// went through them (<see cref="TopOf"/>), or the scan failed. The answer is kept under this hash or not at all: blocks taken away
        /// during the scan and put back after it left a set without their transactions under the right hash.
        /// </param>
        private static List<VBTCValidator> ScanBlocks(long currentHeight, out string? of, bool consensus = false, int windowBlocks = SCAN_WINDOW)
        {
            of = null;
            var scanFrom = Math.Max(0, currentHeight - windowBlocks);
            var validatorMap = new Dictionary<string, VBTCValidator>();

            try
            {
                var window = WindowOf(scanFrom, currentHeight);
                for (long h = scanFrom; h <= currentHeight; h++)
                {
                    var summary = window[(int)(h - scanFrom)];
                    if (summary == null || summary.Transactions.Count == 0)
                        continue;

                    foreach (var tx in summary.Transactions)
                    {
                        if (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER)
                            ProcessRegister(tx, h, validatorMap);
                        else if (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)
                            ProcessHeartbeat(tx, h, validatorMap);
                        else if (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT)
                            ProcessExit(tx, h, validatorMap);
                    }
                }
                of = TopOf(scanFrom, window);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error scanning blocks for validator state: {ex}",
                    "VBTCValidatorRegistry.ScanBlocks()");
                if (consensus) throw;
            }

            // Return only validators that are active (registered/heartbeated and not exited)
            return validatorMap.Values
                .Where(v => v.IsActive)
                .ToList();
        }

        /// <summary>
        /// Derives a Base (Ethereum) address from a VFX public key.
        /// Returns empty string if derivation fails.
        /// </summary>
        private static string DeriveBaseAddressFromPublicKey(string? publicKey)
        {
            if (string.IsNullOrEmpty(publicKey))
                return string.Empty;
            try
            {
                return ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(publicKey);
            }
            catch
            {
                return string.Empty;
            }
        }

        // ── Each kept transaction read once ───────────────────────────────────────────────────────────────

        /// <summary>
        /// What one register, heartbeat or exit says, read once from the transaction a kept block summary holds: every scan
        /// parsed every validator transaction of its window again, on every block, and so did each display that reads the
        /// window. A pure function of the transaction (its data and type): the height a scan is asked at only picks which
        /// of the two IsS3C readings applies, as before. The memo lives as long as the transaction object, so a summary
        /// dropped (a fork, the window moving) takes it along, and a restart reads again from the blocks.
        /// </summary>
        private sealed record ValidatorRead(string? Address, string? IpAddress, string? FrostPublicKey, string BaseAddress, long? RegistrationBlockHeight,
            string? Signature, bool? S3CStrict, bool? S3CTyped, string? S3CTypedError, long? ExitBlockHeight, string? Error);

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Transaction, System.Collections.Concurrent.ConcurrentDictionary<string, object?>> _readOnce = new();
        [ThreadStatic] private static long _readsOnThisThread;
        /// <summary>Validator transactions this thread read (parsed) (tests).</summary>
        internal static long ReadsOnThisThread => _readsOnThisThread;
        /// <summary>Reads every transaction afresh, as without the memo (tests).</summary>
        internal static bool MemoOffForTests;

        /// <summary>
        /// <paramref name="read"/> of <paramref name="tx"/>, worked out once per transaction object and <paramref name="what"/>.
        /// For the transactions the window's kept summaries hold (<see cref="ValidatorTxsWithin"/>); <paramref name="read"/>
        /// must be a pure function of the transaction and give an immutable value.
        /// </summary>
        internal static T ReadOnce<T>(Transaction tx, string what, Func<T> read)
        {
            if (MemoOffForTests) { _readsOnThisThread++; return read(); }
            var memo = _readOnce.GetValue(tx, _ => new System.Collections.Concurrent.ConcurrentDictionary<string, object?>(StringComparer.Ordinal));
            return (T)memo.GetOrAdd(what, _ => { _readsOnThisThread++; return read(); })!;
        }

        private static ValidatorRead Read(Transaction tx, bool register) => ReadOnce(tx, register ? "register" : "heartbeat", () =>
        {
            string? address = null, ip = null, frost = null, baseAddress = "", signature = null;
            long? registeredAt = null;
            try
            {
                var jobj = JObject.Parse(tx.Data);
                address = jobj["ValidatorAddress"]?.ToObject<string>();
                if (string.IsNullOrEmpty(address)) return new ValidatorRead(null, null, null, "", null, null, null, null, null, null, null);
                ip = jobj["IPAddress"]?.ToObject<string>();
                frost = jobj["FrostPublicKey"]?.ToObject<string>();
                baseAddress = jobj["BaseAddress"]?.ToObject<string>() ?? "";
                if (register)
                {
                    registeredAt = jobj["RegistrationBlockHeight"]?.ToObject<long>();
                    signature = jobj["Signature"]?.ToObject<string>();
                }
                // §3.4: null when absent → must NOT downgrade. From the rule a JSON boolean only (as the seats read it); below
                // it a typed read, which can throw (the transaction is then passed over).
                var strict = VerifiedXCore.Utilities.ConsensusData.StrictBool(jobj["IsS3C"]);
                bool? typed = null;
                string? typedError = null;
                try { typed = jobj["IsS3C"]?.ToObject<bool?>(); }
                catch (Exception ex) when (!StateData.IsOutOfMemory(ex)) { typedError = ex.Message; }
                // Use explicit BaseAddress from TX data; fall back to derivation from public key
                if (string.IsNullOrEmpty(baseAddress))
                    baseAddress = DeriveBaseAddressFromPublicKey(frost);
                return new ValidatorRead(address, ip, frost, baseAddress, registeredAt, signature, strict, typed, typedError, null, null);
            }
            catch (Exception ex) when (!StateData.IsOutOfMemory(ex)) // this node's own, and kept for as long as the block is in the window
            {
                return new ValidatorRead(address, null, null, "", null, null, null, null, null, null, ex.Message);
            }
        });

        private static ValidatorRead ReadExit(Transaction tx) => ReadOnce(tx, "exit", () =>
        {
            string? address = null;
            try
            {
                var jobj = JObject.Parse(tx.Data);
                address = jobj["ValidatorAddress"]?.ToObject<string>();
                if (string.IsNullOrEmpty(address)) return new ValidatorRead(null, null, null, "", null, null, null, null, null, null, null);
                return new ValidatorRead(address, null, null, "", null, null, null, null, null, jobj["ExitBlockHeight"]?.ToObject<long>(), null);
            }
            catch (Exception ex) when (!StateData.IsOutOfMemory(ex)) // this node's own, and kept for as long as the block is in the window
            {
                return new ValidatorRead(address, null, null, "", null, null, null, null, null, null, ex.Message);
            }
        });

        /// <summary>The transaction's IsS3C as the scan reads it at <paramref name="blockHeight"/>; false when it is passed over.</summary>
        private static bool S3CAt(ValidatorRead read, long blockHeight, out bool? isS3C, out string? error)
        {
            error = null;
            if (blockHeight >= Globals.CsReportV3RulesHeight) { isS3C = read.S3CStrict; return true; }
            isS3C = read.S3CTyped;
            error = read.S3CTypedError;
            return error == null;
        }

        private static void ProcessRegister(Transaction tx, long blockHeight, Dictionary<string, VBTCValidator> map)
        {
            var read = Read(tx, register: true);
            var s3cRead = S3CAt(read, blockHeight, out var isS3C, out var s3cError);
            if (read.Error != null || !s3cRead)
            {
                ErrorLogUtility.LogError($"Error processing REGISTER TX in block scan: {read.Error ?? s3cError}",
                    "VBTCValidatorRegistry.ProcessRegister()");
                return;
            }
            if (string.IsNullOrEmpty(read.Address)) return;
            var validatorAddress = read.Address;
            var ipAddress = read.IpAddress ?? "";
            var frostPublicKey = read.FrostPublicKey ?? "";
            var baseAddress = read.BaseAddress;

            if (map.TryGetValue(validatorAddress, out var existing))
            {
                // Update if this block is newer
                if (blockHeight >= existing.LastHeartbeatBlock)
                {
                    existing.LastHeartbeatBlock = blockHeight;
                    existing.IsActive = true;
                    if (isS3C.HasValue) existing.IsS3C = isS3C.Value;   // §3.4 present-only
                    if (!string.IsNullOrEmpty(ipAddress)) existing.IPAddress = ipAddress;
                    if (!string.IsNullOrEmpty(frostPublicKey))
                        existing.FrostPublicKey = frostPublicKey;
                    if (!string.IsNullOrEmpty(baseAddress))
                        existing.BaseAddress = baseAddress;
                }
            }
            else
            {
                map[validatorAddress] = new VBTCValidator
                {
                    ValidatorAddress = validatorAddress,
                    IPAddress = ipAddress,
                    FrostPublicKey = frostPublicKey,
                    RegistrationBlockHeight = read.RegistrationBlockHeight ?? blockHeight,
                    LastHeartbeatBlock = blockHeight,
                    IsActive = true,
                    RegistrationSignature = read.Signature,
                    RegisterTransactionHash = tx.Hash,
                    BaseAddress = baseAddress,
                    IsS3C = isS3C ?? false
                };
            }
        }

        private static void ProcessHeartbeat(Transaction tx, long blockHeight, Dictionary<string, VBTCValidator> map)
        {
            var read = Read(tx, register: false);
            var s3cRead = S3CAt(read, blockHeight, out var isS3C, out var s3cError);
            if (read.Error != null || !s3cRead)
            {
                ErrorLogUtility.LogError($"Error processing HEARTBEAT TX in block scan: {read.Error ?? s3cError}",
                    "VBTCValidatorRegistry.ProcessHeartbeat()");
                return;
            }
            if (string.IsNullOrEmpty(read.Address)) return;
            var validatorAddress = read.Address;
            var ipAddress = read.IpAddress;
            var frostPublicKey = read.FrostPublicKey;
            var baseAddress = read.BaseAddress;

            if (map.TryGetValue(validatorAddress, out var existing))
            {
                if (blockHeight >= existing.LastHeartbeatBlock)
                {
                    if (!string.IsNullOrEmpty(ipAddress)) existing.IPAddress = ipAddress;
                    existing.IsActive = true;
                    if (isS3C.HasValue) existing.IsS3C = isS3C.Value;   // §3.4 present-only
                    existing.LastHeartbeatBlock = blockHeight;
                    if (!string.IsNullOrEmpty(frostPublicKey))
                        existing.FrostPublicKey = frostPublicKey;
                    if (!string.IsNullOrEmpty(baseAddress))
                        existing.BaseAddress = baseAddress;
                }
            }
            else
            {
                // Validator may have registered before our scan window — create from heartbeat
                map[validatorAddress] = new VBTCValidator
                {
                    ValidatorAddress = validatorAddress,
                    IPAddress = ipAddress ?? "",
                    FrostPublicKey = frostPublicKey ?? "",
                    RegistrationBlockHeight = blockHeight,
                    LastHeartbeatBlock = blockHeight,
                    IsActive = true,
                    RegisterTransactionHash = tx.Hash,
                    BaseAddress = baseAddress,
                    IsS3C = isS3C ?? false
                };
            }
        }

        private static void ProcessExit(Transaction tx, long blockHeight, Dictionary<string, VBTCValidator> map)
        {
            var read = ReadExit(tx);
            if (read.Error != null)
            {
                ErrorLogUtility.LogError($"Error processing EXIT TX in block scan: {read.Error}",
                    "VBTCValidatorRegistry.ProcessExit()");
                return;
            }
            if (string.IsNullOrEmpty(read.Address)) return;
            var validatorAddress = read.Address;
            var exitBlockHeight = read.ExitBlockHeight ?? blockHeight;

            if (map.TryGetValue(validatorAddress, out var existing))
            {
                // Only apply exit if it's after the last heartbeat/register
                if (blockHeight >= existing.LastHeartbeatBlock)
                {
                    existing.IsActive = false;
                    existing.ExitTransactionHash = tx.Hash;
                    existing.ExitBlockHeight = exitBlockHeight;
                }
            }
            else
            {
                // EXIT without a prior REGISTER/HEARTBEAT in window — record as inactive
                map[validatorAddress] = new VBTCValidator
                {
                    ValidatorAddress = validatorAddress,
                    IsActive = false,
                    ExitTransactionHash = tx.Hash,
                    ExitBlockHeight = exitBlockHeight,
                    LastHeartbeatBlock = blockHeight
                };
            }
        }
    }
}