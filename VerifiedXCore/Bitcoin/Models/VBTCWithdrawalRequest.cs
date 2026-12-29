using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>
    /// Tracks vBTC V2 withdrawal requests for replay attack prevention and audit trail
    /// </summary>
    public class VBTCWithdrawalRequest
    {
        public long Id { get; set; }
        public string RequestorAddress { get; set; }
        public long OriginalRequestTime { get; set; }
        public string OriginalSignature { get; set; }
        public string OriginalUniqueId { get; set; }
        public long Timestamp { get; set; }
        public string SmartContractUID { get; set; }
        public decimal Amount { get; set; }
        public string BTCDestination { get; set; }
        public int FeeRate { get; set; }
        public string TransactionHash { get; set; }
        public bool IsCompleted { get; set; }
        public VBTCWithdrawalStatus Status { get; set; }
        public string? BTCTxHash { get; set; }
        // Informational (not read by consensus): the COMPLETE transaction and its time, so any node can serve a contract's
        // withdrawal history (VBTCChainView), not only the owner's node through its local VBTCContractV2 record.
        public string? CompletionTxHash { get; set; }
        public long? CompletionTimestamp { get; set; }
        // S3C §0: block height the request was mined at (0 = submitted but not yet mined).
        // Drives the per-contract anti-grief expiry in HasActiveContractRequest.
        public long RequestBlockHeight { get; set; }

        // Local-only observability (never consensus-read): what/when/why the last FROST signing
        // attempt for this request failed, and the txid of the last successfully signed BTC tx
        // (traceable even if the caller died before broadcasting/completing).
        public string? LastSigningFailureCode { get; set; }
        public long? LastSigningFailureAt { get; set; }
        public string? LastSigningSessionId { get; set; }
        public string? LastSignedBtcTxId { get; set; }

        // FIND-028 retry determinism (local-only, never consensus-read): the exact unsigned BTC tx
        // (and the coins it spends) first announced to the validators for this withdrawal. Retries
        // MUST reuse this verbatim — a rebuilt tx that selects a different equal-value UTXO or a
        // different input order changes the sighashes, and the validators' per-withdrawal sighash
        // pin correctly refuses it as a second transaction. Set just before the first FROST
        // announce; cleared only when the pinned tx is provably resolved on-chain.
        public string? PinnedUnsignedTxHex { get; set; }
        public string? PinnedCoinsJson { get; set; }

        // Reclaim (local-only, never consensus-read; VbtcWithdrawalConcurrencyHeight): this withdrawal's tx takes back
        // coins of another withdrawal's withheld transaction. Until its own tx confirms the withheld one could still
        // replace it, so COMPLETE is submitted only after that confirmation. Set at build (intent) and at signing
        // (the txid to wait for, and the signed hex so a coordinator that died before broadcasting can rebroadcast).
        public bool CompleteAfterConfirmation { get; set; }
        public string? CompleteAfterBtcTxId { get; set; }
        public string? DeferredSignedTxHex { get; set; }

        /// <summary>
        /// A fixed-length hash of the row's key (requester, UniqueId, contract), equal for two keys exactly when the
        /// database compares each of the three as equal: the index the key is looked up through (<see cref="RowsUnderKey"/>).
        /// Worked out from the three fields whenever the row is written, never set. Local to this node: its value depends
        /// on how this node's database compares strings.
        /// </summary>
        [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public string? RequestKeyHash { get => KeyHashAsStored(RequestorAddress, OriginalUniqueId, SmartContractUID); set { } }

        /// <summary>
        /// Which comparison <see cref="RequestKeyHash"/> was made with (<see cref="KeyHashVersion"/>); none when the hash
        /// could not be made. A row carrying another, or none, is hashed again before the index is read.
        /// </summary>
        [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public string? RequestKeyHashVersion { get => RequestKeyHash == null ? null : KeyHashVersion(); set { } }

        // S3C §0: ~1 hour at ~10s/block; matches the existing 1-hour FROST ceremony TTL.
        public const long EXPIRY_BLOCKS = 360;

        // Wall-clock equivalent of EXPIRY_BLOCKS (~1 hour), used only by the LOCAL per-user gates
        // as a fallback for rows that never got a mined height (RequestBlockHeight == 0) — e.g.
        // rows written by RequestWithdrawalRaw before heights were stamped, or legacy pre-upgrade
        // rows. Wall clock is acceptable here because these gates are local-only, never consensus.
        public const long EXPIRY_SECONDS = 3600;

        /// <summary>
        /// Shared read-time expiry predicate for the LOCAL per-user gates (GetActiveRequest,
        /// GetIncompleteWithdrawalAmount, HasIncompleteRequest). A request stops blocking its
        /// requester once it completes OR ages out of the anti-grief window — the same window after
        /// which the per-contract consensus gate (HasActiveContractRequest) frees the contract for
        /// everyone. Without this, a stalled request (failed FROST ceremony, dead web-wallet
        /// session, node restart) locked its requester out of the contract permanently.
        /// NOT used by consensus paths — HasActiveContractRequest has its own height-only rule.
        /// </summary>
        public static bool IsStillBlocking(VBTCWithdrawalRequest request, long currentHeight, long currentTime)
        {
            if (request.IsCompleted)
                return false;

            if (request.RequestBlockHeight > 0)
                return currentHeight - request.RequestBlockHeight <= EXPIRY_BLOCKS;

            // No mined height recorded — fall back to the request's own timestamp so legacy and
            // local-only rows self-heal instead of blocking forever.
            return currentTime - request.Timestamp <= EXPIRY_SECONDS;
        }

        /// <summary>
        /// The index on a request's contract UID, kept only for UIDs of at most 200 characters (others are indexed as null):
        /// a request keeps the UID as its transaction spelled it, found through the collation, and before the path-audit
        /// rules that spelling had no length; LiteDB refuses a key over 1,023 bytes and the write is lost on a node with a
        /// plain index (round 34).
        /// </summary>
        internal const string ShortUidIndexExpression = "IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, null)";
        internal const string ShortUidIndexName = "SmartContractUIDShort";

        /// <summary>
        /// The rows whose contract UID equals <paramref name="scUID"/> as the database compares it, in the order a full scan
        /// reads them: those the index finds under the UID, those indexed as null (long UIDs) checked one by one; a long
        /// UID asked for is looked for in every row.
        /// </summary>
        public static List<VBTCWithdrawalRequest> RowsOfContract(LiteDB.ILiteCollection<VBTCWithdrawalRequest> col, string? scUID)
        {
            if (scUID == null) return new List<VBTCWithdrawalRequest>();
            var collation = DbContext.DB_VBTCWithdrawalRequests.Collation;
            var candidates = scUID.Length <= 200
                ? col.Find(DbQuery.EQ(ShortUidIndexExpression, scUID)).Concat(col.Find(DbQuery.EQ(ShortUidIndexExpression, LiteDB.BsonValue.Null)))
                : col.FindAll();
            return candidates
                .Where(x => x.SmartContractUID != null && collation.Compare(x.SmartContractUID, scUID) == 0)
                .GroupBy(x => x.Id).Select(g => g.First())
                .OrderBy(x => x.Id)
                .ToList();
        }

        /// <summary>
        /// The contract UID of a Completed row (up to 200 characters), null for every other row. The owner's add-back
        /// reads only Completed rows, while a vault's requested and cancelled rows are never deleted.
        /// </summary>
        internal const string CompletedShortUidIndexExpression = "IIF($.IsCompleted = true AND $.Status = 'Completed' AND LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, null)";
        internal const string CompletedShortUidIndexName = "CompletedSmartContractUIDShort";

        /// <summary>
        /// The Completed rows of <paramref name="scUID"/>, exactly the rows <see cref="RowsOfContract"/> returns that are
        /// Completed, in the same order, without reading the vault's other rows: those the Completed index finds under
        /// the UID, and those indexed as null by the contract index (long UIDs) checked one by one.
        /// </summary>
        public static List<VBTCWithdrawalRequest> CompletedRowsOfContract(LiteDB.ILiteCollection<VBTCWithdrawalRequest> col, string? scUID)
        {
            if (scUID == null) return new List<VBTCWithdrawalRequest>();
            var collation = DbContext.DB_VBTCWithdrawalRequests.Collation;
            var candidates = scUID.Length <= 200
                ? col.Find(DbQuery.EQ(CompletedShortUidIndexExpression, scUID)).Concat(col.Find(DbQuery.EQ(ShortUidIndexExpression, LiteDB.BsonValue.Null)))
                : col.FindAll();
            return candidates
                .Where(x => x.SmartContractUID != null && collation.Compare(x.SmartContractUID, scUID) == 0)
                .Where(x => x.IsCompleted && x.Status == VBTCWithdrawalStatus.Completed)
                .GroupBy(x => x.Id).Select(g => g.First())
                .OrderBy(x => x.Id)
                .ToList();
        }

        /// <summary>
        /// The Bitcoin transaction a completed row names, in lower case ('|long' for a text over 200 characters: LiteDB refuses a
        /// key over 1,023 bytes); null for every other row.
        /// </summary>
        internal const string CompletedTxidIndexExpression = "IIF($.IsCompleted = true, IIF(LENGTH($.BTCTxHash) <= 200, LOWER(TRIM($.BTCTxHash)), '|long'), null)";
        internal const string CompletedTxidIndexName = "CompletedBitcoinTx";

        /// <summary>
        /// The completed rows that may name the Bitcoin transaction <paramref name="txid"/> (lower case), of any vault: read
        /// through <see cref="CompletedTxidIndexExpression"/>, so no other completed row is loaded, and one by one, so no more
        /// than the caller goes over.
        /// </summary>
        internal static IEnumerable<VBTCWithdrawalRequest> CompletedRowsNaming(LiteDB.ILiteCollection<VBTCWithdrawalRequest> col, string txid) =>
            col.Find(DbQuery.In(CompletedTxidIndexExpression, new LiteDB.BsonValue[] { txid.Length <= 200 ? txid : "|long", "|long" }))
                .Where(x => x.IsCompleted && x.BTCTxHash != null);

        /// <summary>The hash of a key none of whose parts is missing is 64 hex digits; a row missing one carries this instead.</summary>
        internal const string NoKeyHash = "-";

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> KeyHashVersions = new();

        /// <summary>
        /// Names the way this node's database compares strings, as far as a key's hash depends on it: the collation, the
        /// version of the comparison data behind it, and the sort keys it gives a few fixed strings. Null when the
        /// platform gives no sort keys.
        /// </summary>
        internal static string? KeyHashVersion()
        {
            var collation = DbContext.DB_VBTCWithdrawalRequests?.Collation;
            if (collation == null) return null;
            var name = collation.ToString();
            if (KeyHashVersions.TryGetValue(name, out var known)) return known;
            try
            {
                {
                    var compare = collation.Culture.CompareInfo;
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    using var bytes = new MemoryStream();
                    void Add(byte[] part) { bytes.Write(BitConverter.GetBytes(part.Length)); bytes.Write(part); }
                    Add(System.Text.Encoding.UTF8.GetBytes($"{collation}|{compare.Version?.FullVersion}|{compare.Version?.SortId}"));
                    foreach (var probe in new[] { "", "a", "A", "Z", "0", "9", ":", "x1", "\u00e9", "\u00df", "\u0130", "\u200d", "\u4e2d" })
                        Add(compare.GetSortKey(probe, collation.SortOptions).KeyData);
                    return KeyHashVersions[name] = "v1" + Convert.ToHexString(sha.ComputeHash(bytes.ToArray()), 0, 8).ToLowerInvariant();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; } // not kept: asked again next time
        }

        /// <summary>
        /// The hash of a key as asked for: SHA-256 over the three parts' sort keys under the database's collation, each
        /// with its length. Two strings have the same sort key exactly when the collation compares them as equal, so two
        /// keys have the same hash exactly when the database's own comparison finds all three parts equal. Null when a
        /// part is missing or the platform gives no sort keys.
        /// </summary>
        internal static string? KeyHash(string? address, string? uniqueId, string? scUID)
        {
            if (string.IsNullOrEmpty(address) || string.IsNullOrEmpty(uniqueId) || string.IsNullOrEmpty(scUID) || KeyHashVersion() == null) return null;
            try
            {
                var collation = DbContext.DB_VBTCWithdrawalRequests.Collation;
                var compare = collation.Culture.CompareInfo;
                using var sha = System.Security.Cryptography.SHA256.Create();
                using var bytes = new MemoryStream();
                foreach (var part in new[] { address, uniqueId, scUID })
                {
                    var key = compare.GetSortKey(part, collation.SortOptions).KeyData;
                    bytes.Write(BitConverter.GetBytes(key.Length));
                    bytes.Write(key);
                }
                return Convert.ToHexString(sha.ComputeHash(bytes.ToArray())).ToLowerInvariant();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }

        /// <summary>
        /// The hash a row is written with: of its three parts as the database stores them (trimmed; an empty one is not
        /// stored), <see cref="NoKeyHash"/> when one is missing. Null only when no hash can be made on this platform.
        /// </summary>
        internal static string? KeyHashAsStored(string? address, string? uniqueId, string? scUID)
        {
            var db = DbContext.DB_VBTCWithdrawalRequests;
            if (db == null || KeyHashVersion() == null) return null;
            string? Stored(string? value) => value == null ? null : db.Mapper.Serialize(typeof(string), value) is { IsString: true } kept ? kept.AsString : null;
            var (a, u, c) = (Stored(address), Stored(uniqueId), Stored(scUID));
            return a == null || u == null || c == null ? NoKeyHash : KeyHash(a, u, c);
        }

        /// <summary>
        /// Creates the indexes on the key's hash and its version, and hashes every row that does not carry this node's
        /// current hash: rows written before the field existed, and rows hashed under another comparison. Called when the
        /// database is opened; <see cref="RowsUnderKey"/> calls it again if it meets such a row later.
        /// </summary>
        internal static void EnsureKeyHashes(LiteDatabase? db)
        {
            if (db == null) return;
            var rows = db.GetCollection(DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS);
            try { if (rows.DropIndex(RetiredKeyIndexName)) { } } catch { }
            rows.EnsureIndex(nameof(RequestKeyHash), "$." + nameof(RequestKeyHash));
            rows.EnsureIndex(nameof(RequestKeyHashVersion), "$." + nameof(RequestKeyHashVersion));
            var version = KeyHashVersion();
            if (version == null) return;
            lock (RowWrite)
            {
                while (true)
                {
                    // The rows whose version sorts before the current one (none at all sorts first) and those after it.
                    var stale = rows.Find(DbQuery.LT("$." + nameof(RequestKeyHashVersion), version), limit: 1000)
                        .Concat(rows.Find(DbQuery.GT("$." + nameof(RequestKeyHashVersion), version), limit: 1000)).ToList();
                    if (stale.Count == 0) break;
                    foreach (var row in stale)
                    {
                        string? Text(string field) => row.TryGetValue(field, out var value) && value.IsString && value.AsString.Length > 0 ? value.AsString : null;
                        var (a, u, c) = (Text(nameof(RequestorAddress)), Text(nameof(OriginalUniqueId)), Text(nameof(SmartContractUID)));
                        row[nameof(RequestKeyHash)] = a == null || u == null || c == null ? NoKeyHash : KeyHash(a, u, c) ?? throw new InvalidOperationException("A request's key could not be hashed.");
                        row[nameof(RequestKeyHashVersion)] = version;
                        rows.Update(row);
                    }
                }
            }
        }

        /// <summary>The index an earlier build kept on the three fields joined; dropped when met.</summary>
        internal const string RetiredKeyIndexName = "RequesterUniqueIdContract";

        /// <summary>Whether every row carries this node's current hash: the first and the last version in the index are the current one (or there is no row).</summary>
        private static bool KeyHashesAreCurrent(LiteDB.ILiteCollection<VBTCWithdrawalRequest> col, string version)
        {
            const string field = "$." + nameof(RequestKeyHashVersion);
            var first = col.Query().OrderBy(field).Select(field).Limit(1).ToList();
            if (first.Count == 0) return true;
            var last = col.Query().OrderByDescending(field).Select(field).Limit(1).ToList();
            bool Current(BsonValue value) => value.IsString && string.Equals(value.AsString, version, StringComparison.Ordinal);
            return Current(first[0][nameof(RequestKeyHashVersion)]) && Current(last[0][nameof(RequestKeyHashVersion)]);
        }

        /// <summary>
        /// The rows whose requester, UniqueId and contract each equal the given one as the database compares it, by Id.
        /// Read through the index on <see cref="RequestKeyHash"/>, so no other row of the requester is loaded, however long
        /// its key: the rows under the key's hash, each then checked field by field. The index is read only while every
        /// row carries this node's current hash; a row that does not is hashed first, and if that cannot be done, or a
        /// part of the key is missing, the rows are found as before the index existed.
        /// </summary>
        public static List<VBTCWithdrawalRequest> RowsUnderKey(LiteDB.ILiteCollection<VBTCWithdrawalRequest> col, string? address, string? uniqueId, string? scUID)
        {
            List<VBTCWithdrawalRequest> Unindexed() =>
                col.Query().Where(x => x.RequestorAddress == address && x.OriginalUniqueId == uniqueId && x.SmartContractUID == scUID)
                    .ToList().OrderBy(x => x.Id).ToList();

            var hash = KeyHash(address, uniqueId, scUID);
            var version = KeyHashVersion();
            if (hash == null || version == null) return Unindexed();
            try
            {
                if (!KeyHashesAreCurrent(col, version))
                {
                    EnsureKeyHashes(DbContext.DB_VBTCWithdrawalRequests);
                    if (!KeyHashesAreCurrent(col, version)) return Unindexed();
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Withdrawal request key hashes: {ex.Message}", "VBTCWithdrawalRequest.RowsUnderKey()");
                return Unindexed();
            }
            var collation = DbContext.DB_VBTCWithdrawalRequests.Collation;
            return col.Find(DbQuery.EQ("$." + nameof(RequestKeyHash), hash))
                // A row without one of the three is stored without the field, and never equalled a value asked for.
                .Where(x => !string.IsNullOrEmpty(x.RequestorAddress) && !string.IsNullOrEmpty(x.OriginalUniqueId) && !string.IsNullOrEmpty(x.SmartContractUID)
                    && collation.Compare(x.RequestorAddress, address) == 0
                    && collation.Compare(x.OriginalUniqueId, uniqueId) == 0
                    && collation.Compare(x.SmartContractUID, scUID) == 0)
                .GroupBy(x => x.Id).Select(g => g.First())
                .OrderBy(x => x.Id)
                .ToList();
        }

        #region Get DB
        public static LiteDB.ILiteCollection<VBTCWithdrawalRequest>? GetVBTCWithdrawalRequestDb()
        {
            try
            {
                var vwr = DbContext.DB_VBTCWithdrawalRequests.GetCollection<VBTCWithdrawalRequest>(DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS);
                return vwr;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()");
                return null;
            }
        }
        #endregion

        #region Get Withdrawal Request by UniqueId
        /// <summary>
        /// Retrieve a withdrawal request by unique ID
        /// Used for replay attack prevention
        /// </summary>
        public static VBTCWithdrawalRequest? GetByUniqueId(string address, string uniqueId, string scUID)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
            {
                ErrorLogUtility.LogError("GetVBTCWithdrawalRequestDb() returned a null value.", "VBTCWithdrawalRequest.GetByUniqueId()");
                return null;
            }

            // By Id: the order the rows were read in before they were indexed (round 33).
            var request = RowsUnderKey(vwrDb, address, uniqueId, scUID).FirstOrDefault();

            return request;
        }
        #endregion

        #region UniqueId reuse (fund-loss audit item 6)
        /// <summary>
        /// Consensus: the reason a request from <paramref name="address"/> on <paramref name="scUID"/> under
        /// <paramref name="uniqueId"/> reuses a key under which a DIFFERENT request was already mined, or null. Local
        /// pre-registration rows (no TransactionHash) and the same request re-validated do not count. Reads mined rows
        /// only, which exist on every node. From Globals.WithdrawalUniqueIdUnpaddedHeight a UniqueId with whitespace at
        /// either end is refused first: the store keeps it trimmed, so it would be filed under another key than the one
        /// looked up here. <paramref name="height"/> is the height the request is judged at (the tip + 1 when not given).
        /// </summary>
        public static string? UniqueIdReuseError(string? address, string? uniqueId, string? scUID, string? requestTxHash, long? height = null)
        {
            if (uniqueId != null && uniqueId != uniqueId.Trim()
                && (height ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.WithdrawalUniqueIdUnpaddedHeight)
                return $"A withdrawal request's UniqueId has no spaces at either end; \"{uniqueId}\" does.";
            if (string.IsNullOrEmpty(address) || string.IsNullOrEmpty(uniqueId) || string.IsNullOrEmpty(scUID))
                return null;
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
                return null;
            var mined = RowsUnderKey(vwrDb, address, uniqueId, scUID)
                .FirstOrDefault(x => !string.IsNullOrEmpty(x.TransactionHash) && !string.Equals(x.TransactionHash, requestTxHash, StringComparison.Ordinal));
            return mined == null ? null : Reused(uniqueId, mined.TransactionHash, scUID);
        }

        private static string Reused(string uniqueId, string hash, string scUID) =>
            $"UniqueId {uniqueId} was already used by withdrawal request {hash} on contract {scUID}; a withdrawal request's UniqueId cannot be reused.";

        /// <summary>One proposal checks the index version once and reads the matching request keys again on each call.
        /// A missing or stale index leaves the decision to the full check, which can also bring the index up to date.</summary>
        internal sealed class ProposalKeys
        {
            private LiteDatabase? _store;
            private ILiteCollection<VBTCWithdrawalRequest>? _current;

            internal string? ReuseError(string address, string uniqueId, string[] vaults, string requestHash, long height)
            {
                if (vaults.Length == 0 || string.IsNullOrEmpty(address) || string.IsNullOrEmpty(uniqueId)) return null;
                if (height >= Globals.WithdrawalUniqueIdUnpaddedHeight && uniqueId != uniqueId.Trim())
                    return UniqueIdReuseError(address, uniqueId, vaults[0], requestHash, height);
                var db = DbContext.DB_VBTCWithdrawalRequests;
                if (db == null) return null;
                if (!ReferenceEquals(db, _store))
                {
                    _store = db;
                    _current = null;
                    if (KeyHashVersion() is { } version && GetVBTCWithdrawalRequestDb() is { } rows && KeyHashesAreCurrent(rows, version))
                        _current = rows;
                }
                if (_current == null) return null;
                var hashes = new BsonValue[vaults.Length];
                for (var i = 0; i < vaults.Length; i++)
                {
                    if (KeyHash(address, uniqueId, vaults[i]) is not { } hash) return null;
                    hashes[i] = hash;
                }
                // As in RowsUnderKey, confirm all three fields using the database comparison.
                var collation = db.Collation;
                var matches = _current.Find(DbQuery.In("$." + nameof(RequestKeyHash), hashes))
                    .Where(r => !string.IsNullOrEmpty(r.TransactionHash) && r.TransactionHash != requestHash
                        && !string.IsNullOrEmpty(r.RequestorAddress) && !string.IsNullOrEmpty(r.OriginalUniqueId)
                        && !string.IsNullOrEmpty(r.SmartContractUID) && collation.Compare(r.RequestorAddress, address) == 0
                        && collation.Compare(r.OriginalUniqueId, uniqueId) == 0)
                    .OrderBy(r => r.Id).ToList();
                foreach (var vault in vaults)
                    if (matches.FirstOrDefault(r => collation.Compare(r.SmartContractUID, vault) == 0) is { } mined)
                        return Reused(uniqueId, mined.TransactionHash, vault);
                return null;
            }
        }

        #endregion

        #region A request already mined
        /// <summary>
        /// Consensus: why a request with this transaction hash may not be mined (again), or null: a row stamped with its
        /// hash exists (mined rows exist on every node; a local pre-registration row carries no hash). Asked of a request
        /// past the transaction age limit, which the hash guard no longer covers. A store that cannot be read refuses.
        /// </summary>
        public static string? MinedRowRefusal(string? txHash)
        {
            if (string.IsNullOrEmpty(txHash)) return "A withdrawal request without a hash cannot be judged.";
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null) return "The withdrawal store cannot be read on this node.";
            return vwrDb.Exists(x => x.TransactionHash == txHash) ? $"Withdrawal request {txHash} is already mined." : null;
        }
        #endregion

        #region Check for Incomplete Requests
        /// <summary>
        /// Check if there are any incomplete withdrawal requests for this address and contract
        /// SECURITY: Prevents multiple simultaneous withdrawals (Hard Requirement #4)
        /// </summary>
        public static bool HasIncompleteRequest(string address, string scUID)
        {
            return HasIncompleteRequest(address, scUID, Globals.LastBlock?.Height ?? 0, TimeUtil.GetTime());
        }

        public static bool HasIncompleteRequest(string address, string scUID, long currentHeight, long currentTime)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
            {
                ErrorLogUtility.LogError("GetVBTCWithdrawalRequestDb() returned a null value.", "VBTCWithdrawalRequest.HasIncompleteRequest()");
                return false;
            }

            var incompleteRequests = vwrDb.Query()
                .Where(x => x.RequestorAddress == address &&
                            x.SmartContractUID == scUID &&
                            !x.IsCompleted)
                .ToList();

            return incompleteRequests.Any(x => IsStillBlocking(x, currentHeight, currentTime));
        }
        #endregion

        #region Per-Contract Active Request Gate (S3C §0)
        /// <summary>
        /// S3C §0: per-CONTRACT active-withdrawal gate (not per-user). Returns true if the
        /// contract has ANY incomplete withdrawal request that still blocks new requests.
        /// A request blocks iff its RequestBlockHeight is unset (0 = submitted, not yet mined —
        /// fail toward locked so it cannot slip the mempool race) OR it is still inside the
        /// EXPIRY_BLOCKS anti-grief window. Older incomplete requests are non-blocking; the
        /// next valid request overwrites them. Stuck requests are recovered via the existing
        /// cancellation vote.
        /// </summary>
        /// <param name="currentHeight">Height to measure expiry against — Globals.LastBlock.Height
        /// at mempool/API time, the block-being-validated's height during block validation
        /// (must be the block height, not the chain tip, so replay stays deterministic).</param>
        /// <param name="includeLocalOnlyRows">True (default) for LOCAL gates (API/bridge). CONSENSUS
        /// callers (mempool/block validation) must pass false: local-only rows (TransactionHash=="",
        /// created by RequestWithdrawalRaw) exist only on the API node that served the call, so a
        /// consensus rule reading them is a fork vector. The exclusion activates at
        /// Globals.V2WithdrawalExpiryFixHeight so historical replay stays byte-identical.</param>
        public static bool HasActiveContractRequest(string scUID, long currentHeight, bool includeLocalOnlyRows = true)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
            {
                ErrorLogUtility.LogError("GetVBTCWithdrawalRequestDb() returned a null value.", "VBTCWithdrawalRequest.HasActiveContractRequest()");
                return false;
            }

            var incompleteRequests = RowsOfContract(vwrDb, scUID).Where(x => !x.IsCompleted).ToList();

            var fixActive = currentHeight >= Globals.V2WithdrawalExpiryFixHeight;

            foreach (var r in incompleteRequests)
            {
                var isLocalOnlyRow = string.IsNullOrEmpty(r.TransactionHash);

                // Consensus callers ignore rows that exist on this node only (fork vector).
                if (fixActive && !includeLocalOnlyRows && isLocalOnlyRow)
                    continue;

                if (r.RequestBlockHeight == 0)
                {
                    // Legacy MINED rows (created before RequestBlockHeight existed) deserialize with
                    // height 0 and would block their contract forever. At/after activation they get a
                    // fixed grace window measured from the activation constant — identical on every
                    // node, no wall clock — then stop blocking permanently. (New mined rows always
                    // stamp a real height via StateData, so they can never be 0.)
                    if (fixActive && !isLocalOnlyRow)
                    {
                        if (currentHeight <= Globals.V2WithdrawalExpiryFixHeight + EXPIRY_BLOCKS)
                            return true;
                        continue;
                    }

                    // Pre-activation (and local-only rows on local gates): fail toward locked so an
                    // unmined request cannot slip the mempool race — byte-identical legacy behavior.
                    return true;
                }

                if (currentHeight - r.RequestBlockHeight <= EXPIRY_BLOCKS)
                    return true;
            }

            return false;
        }
        #endregion

        #region Per-Requestor Repeat-Offense Cooldown
        /// <summary>
        /// Anti-griefing: blocks after an expired-incomplete request during which the SAME requestor
        /// may not open another request on the same contract. Without this, any vBTC holder on a
        /// shared contract could lock all withdrawals indefinitely by requesting, letting the
        /// ceremony fail, and re-requesting the moment the 360-block window expires (~1h lock per
        /// tx fee, repeatable forever). 1080 blocks ≈ 3 windows.
        /// </summary>
        public const long REPEAT_REQUEST_COOLDOWN_BLOCKS = 1080;

        /// <summary>
        /// CONSENSUS RULE (active at/after Globals.V2WithdrawalExpiryFixHeight): true when the
        /// requestor has a prior MINED incomplete request on this contract whose anti-grief window
        /// expired within the last REPEAT_REQUEST_COOLDOWN_BLOCKS. Deterministic — derived solely
        /// from mined data (RequestBlockHeight stamped by StateData on every node) and the supplied
        /// height (block height during block validation, never the chain tip).
        /// </summary>
        public static bool IsRequestorInRepeatCooldown(string requestorAddress, string scUID, long currentHeight)
        {
            if (currentHeight < Globals.V2WithdrawalExpiryFixHeight)
                return false;

            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
            {
                ErrorLogUtility.LogError("GetVBTCWithdrawalRequestDb() returned a null value.", "VBTCWithdrawalRequest.IsRequestorInRepeatCooldown()");
                return false;
            }

            var expiredIncomplete = vwrDb.Query()
                .Where(x => x.RequestorAddress == requestorAddress &&
                            x.SmartContractUID == scUID &&
                            !x.IsCompleted)
                .ToList()
                .OrderBy(x => x.Id)
                .Where(x => x.RequestBlockHeight > 0 && !string.IsNullOrEmpty(x.TransactionHash));

            foreach (var r in expiredIncomplete)
            {
                var expiredAtHeight = r.RequestBlockHeight + EXPIRY_BLOCKS;
                if (currentHeight > expiredAtHeight && currentHeight - expiredAtHeight <= REPEAT_REQUEST_COOLDOWN_BLOCKS)
                    return true;
            }

            return false;
        }
        #endregion

        #region Get Incomplete Withdrawal Amount
        /// <summary>
        /// Gets the total amount of incomplete (pending) withdrawals for an address and smart contract.
        /// This is used to calculate available balance during withdrawal validation.
        /// SECURITY: Prevents spam attack where user could request multiple withdrawals exceeding their balance.
        /// </summary>
        public static decimal GetIncompleteWithdrawalAmount(string address, string scUID)
        {
            return GetIncompleteWithdrawalAmount(address, scUID, Globals.LastBlock?.Height ?? 0, TimeUtil.GetTime());
        }

        /// <summary>
        /// True when the request was mined at/after <see cref="Globals.WithdrawalEscrowHeight"/>: its
        /// amount was debited from the requester's ledger at REQUEST apply, so COMPLETE must not burn
        /// again and pending-balance helpers must not subtract it a second time.
        /// </summary>
        public static bool EscrowAppliesTo(long requestBlockHeight) =>
            requestBlockHeight > 0 && requestBlockHeight >= Globals.WithdrawalEscrowHeight;

        public static decimal GetIncompleteWithdrawalAmount(string address, string scUID, long currentHeight, long currentTime)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
            {
                ErrorLogUtility.LogError("GetVBTCWithdrawalRequestDb() returned a null value.", "VBTCWithdrawalRequest.GetIncompleteWithdrawalAmount()");
                return 0M;
            }

            var incompleteWithdrawals = vwrDb.Query()
                .Where(x => x.RequestorAddress == address &&
                            x.SmartContractUID == scUID &&
                            !x.IsCompleted)
                .ToList()
                .OrderBy(x => x.Id)
                .Where(x => IsStillBlocking(x, currentHeight, currentTime))
                // Escrowed requests are already reflected as ledger debits.
                .Where(x => !EscrowAppliesTo(x.RequestBlockHeight))
                .ToList();

            if (incompleteWithdrawals.Any())
            {
                return incompleteWithdrawals.Sum(x => x.Amount);
            }

            return 0M;
        }
        #endregion

        #region Open Escrowed Requests
        /// <summary>
        /// The requester's mined, still-open requests on the contract whose amount was debited at REQUEST (escrow).
        /// That amount is already out of the ledger balance — PendingWithdrawals does not show it — and after the
        /// request expires unpaid it comes back only through an approved cancellation. Display only.
        /// </summary>
        public static List<VBTCWithdrawalRequest> GetOpenEscrowedRequests(string address, string scUID)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
                return new List<VBTCWithdrawalRequest>();

            return vwrDb.Query()
                .Where(x => x.RequestorAddress == address && x.SmartContractUID == scUID && !x.IsCompleted)
                .ToList()
                .OrderBy(x => x.Id)
                .Where(x => !string.IsNullOrEmpty(x.TransactionHash) && EscrowAppliesTo(x.RequestBlockHeight))
                .OrderBy(x => x.RequestBlockHeight)
                .ToList();
        }
        #endregion

        #region Get Completed Withdrawal Amount
        /// <summary>
        /// Gets the total amount of COMPLETED withdrawals to add back into the OWNER's balance for a
        /// smart contract. Completed withdrawals already reduced the BTC deposit address balance
        /// (ElectrumX reflects them) but only the requestor got a burn row (ToAddress "-") in the
        /// tokenization ledger. The owner's balance is implicit (deposit pot + owner ledger rows), so
        /// EVERY completed withdrawal's pot-shrinkage must be added back — the owner's own (whose burn
        /// row would otherwise double-count against the deposit) AND non-owners' (whose pot-shrinkage
        /// would otherwise be charged to the owner). Transfer debits and bridge locks (same "-" row
        /// shape, but BTC never left the deposit) correctly remain debited.
        /// At/after V2WithdrawalOwnerAddBackFixHeight all completed withdrawals on the contract count;
        /// before it, only rows with RequestorAddress == address (the historical owner-only behavior,
        /// which understated the owner by the sum of non-owner completed withdrawals). The address
        /// parameter is therefore dead post-activation — it must stay for pre-activation determinism,
        /// do NOT "clean it up" without a new height gate.
        /// Known accepted window: a row flips to Completed when the WITHDRAWAL_COMPLETE tx processes,
        /// before the BTC tx confirms and the ElectrumX confirmed pot drops — the owner is transiently
        /// overstated by that amount until confirmation (bounded by the per-contract single-active-
        /// request gate). Withdrawal records are consensus-critical and exist on ALL nodes.
        /// </summary>
        public static decimal GetCompletedWithdrawalAmount(string address, string scUID, long currentHeight)
        {
            var completedWithdrawals = GetCompletedWithdrawalRows(scUID, currentHeight, address);
            return completedWithdrawals.Any() ? completedWithdrawals.Sum(x => x.Amount) : 0M;
        }

        /// <summary>
        /// The Completed rows the owner add-back counts on <paramref name="scUID"/> at <paramref name="currentHeight"/>
        /// (before V2WithdrawalOwnerAddBackFixHeight only <paramref name="requesterFilter"/>'s). Fund-loss audit item 8
        /// reads the same rows to find the ones whose Bitcoin transaction has not confirmed.
        /// </summary>
        public static List<VBTCWithdrawalRequest> GetCompletedWithdrawalRows(string scUID, long currentHeight, string? requesterFilter = null)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
            {
                ErrorLogUtility.LogError("GetVBTCWithdrawalRequestDb() returned a null value.", "VBTCWithdrawalRequest.GetCompletedWithdrawalRows()");
                return new List<VBTCWithdrawalRequest>();
            }

            // Status must be Completed, not merely IsCompleted: cancellation votes
            // (StateData.VoteOnVBTCV2Cancellation), Cancel(), and the cleanup janitor all set
            // IsCompleted=true WITHOUT writing the offsetting burn row this add-back exists to
            // cancel out. Counting those would credit the owner vBTC that no BTC backs.
            var completedWithdrawals = CompletedRowsOfContract(vwrDb, scUID);

            var fixActive = currentHeight >= Globals.V2WithdrawalOwnerAddBackFixHeight;
            if (!fixActive)
                completedWithdrawals = completedWithdrawals.Where(x => x.RequestorAddress == requesterFilter).ToList();

            return completedWithdrawals;
        }
        #endregion

        #region Save Withdrawal Request
        /// <summary>
        /// Save or update a withdrawal request
        /// FIND-005 FIX: Use composite key (RequestorAddress, OriginalUniqueId, SmartContractUID) for uniqueness
        /// Also supports lookup by TransactionHash for FIND-002 multi-user tracking
        /// </summary>
        /// <remarks>
        /// A row that belongs to a different mined request (same requester, UniqueId and contract, another transaction
        /// hash): from WithdrawalUniqueIdRulesHeight the incoming row is inserted on its own (validation refuses the
        /// reuse from there); below it the released rule stands, as every node applied it, and the later request is
        /// written over that row. A replay reproduces the chain's history either way. The store rebuild never applies
        /// the released rule and never guesses at it: <see cref="AnotherMinedRequestsRow"/>.
        /// </remarks>
        /// <param name="neverOverAnotherRequest">A row that belongs to a different mined request (same requester,
        /// UniqueId and contract, another transaction hash) is never the one written to, at any height: the incoming
        /// row is inserted on its own. For the chain recovery from PathAuditRulesHeight, which must only add what is missing.</param>
        public static bool Save(VBTCWithdrawalRequest request, bool update = false, bool neverOverAnotherRequest = false)
        {
            lock (RowWrite)
                return SaveUnderRowLock(request, update, neverOverAnotherRequest);
        }

        /// <summary>A write of a request row that the storage loses (a test's switch): counted as the wrapper would count it.</summary>
        internal static Func<bool>? FailWriteForTests;

        /// <summary>
        /// The row of a different mined request (another transaction hash) under <paramref name="request"/>'s key
        /// (requester, UniqueId, contract), or null. Below WithdrawalUniqueIdRulesHeight a block's apply writes the
        /// request over that row (the released rule, which a replay reproduces). The store rebuild, which only adds what
        /// is missing, never does that and never guesses at what it did: it reports it and the state is rebuilt from the
        /// blocks, which replays the block as every node applied it.
        /// </summary>
        public static VBTCWithdrawalRequest? AnotherMinedRequestsRow(VBTCWithdrawalRequest request)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null || string.IsNullOrEmpty(request.OriginalUniqueId) || string.IsNullOrEmpty(request.TransactionHash)) return null;
            return RowsUnderKey(vwrDb, request.RequestorAddress, request.OriginalUniqueId, request.SmartContractUID)
                .FirstOrDefault(x => !string.IsNullOrEmpty(x.TransactionHash) && !string.Equals(x.TransactionHash, request.TransactionHash, StringComparison.Ordinal));
        }

        /// <summary>
        /// Save, the completion record and UpdateLocalFields each look the row up and write it under this lock, so none
        /// lands between UpdateLocalFields' read and its write (a caller that read a row earlier and passes it to Save
        /// still carries what it read).
        /// </summary>
        private static readonly object RowWrite = new();

        /// <summary>
        /// Changes only this node's own fields of a request row (its pinned build, deferred completion and signing
        /// notes), on the row as it is at that moment: read and written under the row lock, so the status, completion
        /// and everything else the chain decides stay exactly as they are. A wallet path held a row across a Bitcoin
        /// lookup and saved it whole, writing its old status back over a withdrawal cancelled meanwhile.
        /// </summary>
        public static bool UpdateLocalFields(string transactionHash, string scUID, Action<VBTCWithdrawalRequest> change)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null || string.IsNullOrEmpty(transactionHash)) return false;
            lock (RowWrite)
            {
                var row = vwrDb.Query().Where(x => x.TransactionHash == transactionHash && x.SmartContractUID == scUID).ToList().OrderBy(x => x.Id).FirstOrDefault();
                if (row == null) return false;
                change(row);
                // Only these fields are written, in one operation on the row by its id: a row a state rebuild or restore
                // has removed meanwhile (they write outside this lock) is not put back, and one it has rewritten keeps
                // everything but these.
                static BsonValue S(string? v) => v == null ? BsonValue.Null : new BsonValue(v);
                var updated = vwrDb.UpdateMany(
                    BsonExpression.Create(
                        "{ PinnedUnsignedTxHex: @0, PinnedCoinsJson: @1, CompleteAfterConfirmation: @2, CompleteAfterBtcTxId: @3, DeferredSignedTxHex: @4, " +
                        "LastSigningFailureCode: @5, LastSigningFailureAt: @6, LastSigningSessionId: @7, LastSignedBtcTxId: @8 }",
                        S(row.PinnedUnsignedTxHex), S(row.PinnedCoinsJson), new BsonValue(row.CompleteAfterConfirmation), S(row.CompleteAfterBtcTxId), S(row.DeferredSignedTxHex),
                        S(row.LastSigningFailureCode), row.LastSigningFailureAt.HasValue ? new BsonValue(row.LastSigningFailureAt.Value) : BsonValue.Null, S(row.LastSigningSessionId), S(row.LastSignedBtcTxId)),
                    BsonExpression.Create("_id = @0", new BsonValue(row.Id)));
                return updated > 0;
            }
        }

        private static bool SaveUnderRowLock(VBTCWithdrawalRequest request, bool update, bool neverOverAnotherRequest)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
            {
                ErrorLogUtility.LogError("GetVBTCWithdrawalRequestDb() returned a null value.", "VBTCWithdrawalRequest.Save()");
                return false;
            }
            if (FailWriteForTests?.Invoke() == true)
            {
                Extensions.DbExtensions.NoteFailure(DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS);
                return false;
            }

            VBTCWithdrawalRequest? existingRequest = null;
            
            // FIND-002: First try to find by TransactionHash (for multi-user tracking updates).
            // Multi-contract withdrawals mint one row PER CONTRACT under a single REQUEST tx hash,
            // so the hash alone no longer identifies a row — the contract must match too. For a
            // single-contract request (one row per hash) this is identical to the old lookup.
            if (!string.IsNullOrEmpty(request.TransactionHash))
            {
                existingRequest = vwrDb.Query().Where(x => x.TransactionHash == request.TransactionHash &&
                                                     x.SmartContractUID == request.SmartContractUID)
                    .ToList().OrderBy(x => x.Id).FirstOrDefault();
            }
            
            // FIND-005: If not found by TxHash, try composite key (for raw withdrawal flow)
            if (existingRequest == null && !string.IsNullOrEmpty(request.OriginalUniqueId))
            {
                existingRequest = RowsUnderKey(vwrDb, request.RequestorAddress, request.OriginalUniqueId, request.SmartContractUID).FirstOrDefault();

                // Fund-loss audit item 6: a composite-key match upgrades only this node's local pre-registration row
                // (no TransactionHash yet) or the same mined request. A row of a DIFFERENT mined request is that
                // request's row. From WithdrawalUniqueIdRulesHeight such a request is refused by validation, and here
                // the later row is inserted on its own. Below it the released rule stands as every node applied it: the
                // later request is written over the row (status reset, old Amount and destination kept), which a
                // replay must reproduce (no mined request on either chain has reused a UniqueId: it defaults to the
                // request's own hash). This node's own note of a request (no hash yet, inserted, not updated) is refused
                // under a key a mined request holds, at any height, not left as a row nothing will upgrade.
                if (existingRequest != null
                    && !string.IsNullOrEmpty(existingRequest.TransactionHash)
                    && !string.Equals(existingRequest.TransactionHash, request.TransactionHash, StringComparison.Ordinal))
                {
                    if (!update) return false;
                    if (request.RequestBlockHeight >= Globals.WithdrawalUniqueIdRulesHeight || neverOverAnotherRequest) existingRequest = null;
                }
            }

            if (existingRequest != null)
            {
                if (!update)
                    return false;

                // A row with no transaction hash is this node's own note of a request a raw caller announced
                // (RequestWithdrawalRaw). When the request is mined, the row becomes the chain's record of it, and
                // everything the chain decided comes from the mined transaction: the caller may have signed and sent
                // a request with another amount, destination or fee rate under the same UniqueId. Keeping the noted
                // values made this one node refund, add back and (on a watched vault) pin a different Bitcoin
                // transaction from every other node (path audit, 12 October 2026).
                if (string.IsNullOrEmpty(existingRequest.TransactionHash) && !string.IsNullOrEmpty(request.TransactionHash))
                {
                    existingRequest.Amount = request.Amount;
                    existingRequest.BTCDestination = request.BTCDestination;
                    existingRequest.FeeRate = request.FeeRate;
                    existingRequest.Timestamp = request.Timestamp;
                    existingRequest.OriginalRequestTime = request.OriginalRequestTime;
                    existingRequest.OriginalSignature = request.OriginalSignature;
                    // ... and the contract UID as the mined request spells it: the note kept the caller's spelling (found
                    // through the collation), and later exact look-ups by UID (completion) missed the row on this node
                    // only, which then never marked it completed and showed the owner short (fifth review, round 35).
                    existingRequest.SmartContractUID = request.SmartContractUID;
                }

                existingRequest.Status = request.Status;
                existingRequest.TransactionHash = request.TransactionHash;
                existingRequest.IsCompleted = request.IsCompleted;
                existingRequest.BTCTxHash = request.BTCTxHash;
                // S3C §0: persist the mined block height when StateData updates the record at
                // mine time; never zero it back out on later completion/cancellation saves.
                if (request.RequestBlockHeight > 0)
                    existingRequest.RequestBlockHeight = request.RequestBlockHeight;

                // Local-only observability fields — carry forward when set, never blank out.
                if (!string.IsNullOrEmpty(request.LastSigningFailureCode))
                    existingRequest.LastSigningFailureCode = request.LastSigningFailureCode;
                if (request.LastSigningFailureAt.HasValue)
                    existingRequest.LastSigningFailureAt = request.LastSigningFailureAt;
                if (!string.IsNullOrEmpty(request.LastSigningSessionId))
                    existingRequest.LastSigningSessionId = request.LastSigningSessionId;
                if (!string.IsNullOrEmpty(request.LastSignedBtcTxId))
                    existingRequest.LastSignedBtcTxId = request.LastSignedBtcTxId;

                // FIND-028 durable pin: assigned UNCONDITIONALLY, never carried forward. The
                // RebuildFresh disposition clears the pin by saving nulls, so a null-guard here
                // would make that clear a permanent no-op and strand the stale build.
                existingRequest.PinnedUnsignedTxHex = request.PinnedUnsignedTxHex;
                existingRequest.PinnedCoinsJson = request.PinnedCoinsJson;

                // Reclaim deferral travels with the pinned build: same unconditional assignment, so clearing the
                // build clears it too. (The mine-time save passes a fresh row, but nothing is built before mining.)
                existingRequest.CompleteAfterConfirmation = request.CompleteAfterConfirmation;
                existingRequest.CompleteAfterBtcTxId = request.CompleteAfterBtcTxId;
                existingRequest.DeferredSignedTxHex = request.DeferredSignedTxHex;

                return vwrDb.UpdateSafe(existingRequest);
            }
            else
            {
                var id = vwrDb.InsertSafe(request);
                return id != null && !id.IsNull;
            }
        }
        #endregion

        /// <summary>
        /// Records, on a request's row, the transaction that completed it and when (shown by the history routes on any
        /// node). <see cref="Save"/> carries neither field; this writes just these two.
        /// </summary>
        public static void SaveCompletionRecord(string transactionHash, string scUID, string? completionTxHash, long? completionTimestamp)
        {
            try
            {
                lock (RowWrite)
                {
                    var db = GetVBTCWithdrawalRequestDb();
                    var row = db?.Query().Where(x => x.TransactionHash == transactionHash && x.SmartContractUID == scUID).ToList().OrderBy(x => x.Id).FirstOrDefault();
                    if (row == null) return;
                    row.CompletionTxHash = completionTxHash;
                    row.CompletionTimestamp = completionTimestamp;
                    db!.UpdateSafe(row);
                }
            }
            catch (Exception ex)
            {
                VerifiedXCore.Extensions.DbExtensions.NoteFailure(DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS);
                ErrorLogUtility.LogError($"Completion record for withdrawal {transactionHash} on {scUID} could not be written: {ex.Message}", "VBTCWithdrawalRequest.SaveCompletionRecord()");
            }
        }

        #region Complete Withdrawal Request
        /// <summary>
        /// Mark a withdrawal request as completed
        /// </summary>
        public static bool Complete(string address, string uniqueId, string scUID, string txHash, string? btcTxHash = null)
        {
            var request = GetByUniqueId(address, uniqueId, scUID);

            if (request == null)
                return false;

            request.Status = VBTCWithdrawalStatus.Completed;
            request.TransactionHash = txHash;
            request.BTCTxHash = btcTxHash;
            request.IsCompleted = true;

            var result = Save(request, true);
            return result;
        }
        #endregion

        #region Cancel Withdrawal Request
        /// <summary>
        /// Mark a withdrawal request as cancelled
        /// </summary>
        public static bool Cancel(string address, string uniqueId, string scUID)
        {
            var request = GetByUniqueId(address, uniqueId, scUID);

            if (request == null)
                return false;

            request.Status = VBTCWithdrawalStatus.Cancelled;
            request.IsCompleted = true;

            var result = Save(request, true);
            return result;
        }
        #endregion

        #region Get Active Request by Transaction Hash
        /// <summary>
        /// FIND-002 FIX: Get active withdrawal request by transaction hash
        /// Used during withdrawal completion to validate requester
        /// </summary>
        public static VBTCWithdrawalRequest? GetByTransactionHash(string txHash)
        {
            return GetByTransactionHash(txHash, null);
        }

        /// <summary>
        /// Contract-scoped lookup. A multi-contract withdrawal REQUEST mints one row per input
        /// contract, all sharing the REQUEST tx hash, so every per-contract caller (completion,
        /// cancellation, FROST authorization, pin persistence) MUST pass the contract it is acting
        /// on — the hash alone would return an arbitrary sibling row. With scUID null, or on a
        /// single-contract request, this is the historical first-match behavior.
        /// </summary>
        public static VBTCWithdrawalRequest? GetByTransactionHash(string txHash, string? scUID)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
            {
                ErrorLogUtility.LogError("GetVBTCWithdrawalRequestDb() returned a null value.", "VBTCWithdrawalRequest.GetByTransactionHash()");
                return null;
            }

            var rows = vwrDb.Query()
                .Where(x => x.TransactionHash == txHash)
                .ToList()
                .OrderBy(x => x.Id)
                .ToList();

            if (!string.IsNullOrEmpty(scUID))
                return rows.FirstOrDefault(x => x.SmartContractUID == scUID);

            return rows.FirstOrDefault();
        }

        /// <summary>
        /// Every row minted by one REQUEST tx: a single row for a single-contract request, one row
        /// per input contract for a multi-contract request. Ordered by SmartContractUID so
        /// iteration (completion fan-out, status reporting) is deterministic.
        /// </summary>
        public static List<VBTCWithdrawalRequest> GetAllByTransactionHash(string txHash)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
            {
                ErrorLogUtility.LogError("GetVBTCWithdrawalRequestDb() returned a null value.", "VBTCWithdrawalRequest.GetAllByTransactionHash()");
                return new List<VBTCWithdrawalRequest>();
            }

            return vwrDb.Query()
                .Where(x => x.TransactionHash == txHash)
                .ToList()
                .OrderBy(x => x.Id)
                .OrderBy(x => x.SmartContractUID, StringComparer.Ordinal)
                .ToList();
        }
        #endregion

        #region Get Active Request for User and Contract
        /// <summary>
        /// FIND-002 FIX: Get active (incomplete) withdrawal request for a specific user and contract
        /// Used during validation to check if user already has an active request
        /// </summary>
        public static VBTCWithdrawalRequest? GetActiveRequest(string address, string scUID)
        {
            return GetActiveRequest(address, scUID, Globals.LastBlock?.Height ?? 0, TimeUtil.GetTime());
        }

        public static VBTCWithdrawalRequest? GetActiveRequest(string address, string scUID, long currentHeight, long currentTime)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
            {
                ErrorLogUtility.LogError("GetVBTCWithdrawalRequestDb() returned a null value.", "VBTCWithdrawalRequest.GetActiveRequest()");
                return null;
            }

            // Read-time expiry: a stalled request stops blocking its requester after the same
            // anti-grief window the per-contract gate uses, instead of blocking forever.
            var request = vwrDb.Query()
                .Where(x => x.RequestorAddress == address &&
                            x.SmartContractUID == scUID &&
                            !x.IsCompleted)
                .ToList()
                .OrderBy(x => x.Id)
                .FirstOrDefault(x => IsStillBlocking(x, currentHeight, currentTime));

            return request;
        }

        /// <summary>
        /// FIND-028 / contract-pin conflict rule: the most recent request for this contract that
        /// still carries a pinned build (a signed-but-unresolved tx may exist for its outpoints).
        /// New builds for the same contract should prefer those outpoints so the new tx CONFLICTS
        /// with any outstanding validator pin instead of being refused (or double-payable).
        /// </summary>
        public static VBTCWithdrawalRequest? GetLatestPinnedForContract(string scUID)
        {
            var vwrDb = GetVBTCWithdrawalRequestDb();
            if (vwrDb == null)
                return null;

            return RowsOfContract(vwrDb, scUID)
                .Where(x => !string.IsNullOrEmpty(x.PinnedCoinsJson))
                .OrderByDescending(x => x.Timestamp)
                .FirstOrDefault();
        }
        #endregion
    }

    /// <summary>
    /// FIND-028: JSON-serializable snapshot of one input of a pinned withdrawal tx — everything
    /// needed to reconstruct the NBitcoin Coin (and thus the exact BIP341 sighashes) offline,
    /// without refetching raw transactions from Electrum.
    /// </summary>
    public class PinnedWithdrawalCoin
    {
        [VerifiedXCore.Utilities.JsonBound(Bytes = VerifiedXCore.Bitcoin.FROST.FrostRequestBodyLimits.NameBytes)]
        public string TxId { get; set; } = "";
        public uint Vout { get; set; }
        public ulong ValueSats { get; set; }
        [VerifiedXCore.Utilities.JsonBound(Bytes = VerifiedXCore.Bitcoin.FROST.FrostRequestBodyLimits.ReferenceBytes)]
        public string ScriptPubKeyHex { get; set; } = "";

        public NBitcoin.Coin ToCoin()
        {
            var outpoint = new NBitcoin.OutPoint(NBitcoin.uint256.Parse(TxId), Vout);
            var txOut = new NBitcoin.TxOut(
                NBitcoin.Money.Satoshis(ValueSats),
                NBitcoin.Script.FromHex(ScriptPubKeyHex));
            return new NBitcoin.Coin(outpoint, txOut);
        }

        public static PinnedWithdrawalCoin FromCoin(NBitcoin.Coin coin) => new PinnedWithdrawalCoin
        {
            TxId = coin.Outpoint.Hash.ToString(),
            Vout = coin.Outpoint.N,
            ValueSats = (ulong)coin.TxOut.Value.Satoshi,
            ScriptPubKeyHex = coin.TxOut.ScriptPubKey.ToHex()
        };

        /// <summary>Lowercase "txid:vout" — the format the signing tracker pins.</summary>
        public string ToOutpointKey() => $"{TxId}:{Vout}".ToLowerInvariant();
    }
}
