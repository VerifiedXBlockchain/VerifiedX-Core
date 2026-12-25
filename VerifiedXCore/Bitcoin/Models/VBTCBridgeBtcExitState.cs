using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>Consensus record for Base → BTC bridge exits (dedup by Base burn tx hash).</summary>
    public class VBTCBridgeBtcExitState
    {
        [BsonId]
        public string BaseBurnTxHash { get; set; } = string.Empty;

        public string LockId { get; set; } = string.Empty;
        public string SmartContractUID { get; set; } = string.Empty;
        public string OwnerAddress { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public long AmountSats { get; set; }
        public string BtcDestination { get; set; } = string.Empty;
        public string ExitTxHash { get; set; } = string.Empty;
        /// <summary>
        /// The block the exit transaction was applied in (recorded from the Bitcoin attestation recording height on; 0
        /// before). With <see cref="ExitTxHash"/> it names one attempt at this exit, even if a later attempt were to
        /// carry a transaction with the same hash.
        /// </summary>
        public long ExitVfxHeight { get; set; }
        public long CreatedTimestamp { get; set; }
        public bool IsComplete { get; set; }

        /// <summary>
        /// Serialized <see cref="PoolUnlockAllocation"/> list recorded when the EXIT_TO_BTC was
        /// applied: which locks (and therefore which contracts, and how much from each) this exit
        /// draws on. FROST validators use it to cap a per-contract exit signing at that contract's
        /// own allocation. Null on records written before this field existed.
        /// </summary>
        public string? AllocationsJson { get; set; }
        /// <summary>
        /// The parts of <see cref="AllocationsJson"/> that applying this exit actually drew from their locks: the exit is
        /// signed only for these. "[]" for the single-lock shape, which draws no lock; null on rows written before this
        /// field (an exit on vaults the chain watches drew every part; any other such row is not signed).
        /// </summary>
        public string? DrawnAllocationsJson { get; set; }
        public string? BtcTxHash { get; set; }
        /// <summary>
        /// The least payout the holder named on Base, recorded from Globals.ExitMinPayoutHeight (0: none). Each part is first
        /// pinned only on a transaction that pays it at least its share of this (VaultWithdrawalRow.MinPayoutShareSats).
        /// </summary>
        public long MinPayoutSats { get; set; }
        /// <summary>
        /// The Base address that burned, in lower case, recorded from Globals.ExitPartRefundHeight (null before, or when the exit
        /// did not carry it): the recipient of a refund of a part its vault cannot pay. An exit without one keeps waiting.
        /// </summary>
        public string? BaseBurner { get; set; }

        /// <summary>The block that last wrote the row (StateWriteContext.StampHeight): the snapshot copies the rows changed since a slot's height.</summary>
        public long LastModifiedHeight { get; set; }

        public const string CollectionName = "rsrv_vbtc_bridge_btc_exits";
        /// <summary><see cref="BaseBurnTxHash"/> as the database names it: the record's id.</summary>
        internal const string BurnField = "_id";

        public static ILiteCollection<VBTCBridgeBtcExitState> GetCollection()
        {
            return DbContext.DB_VBTCWithdrawalRequests.GetCollection<VBTCBridgeBtcExitState>(CollectionName);
        }

        public const string FailedMarkerPrefix = "FAILED:";

        /// <summary>True when the exit was closed by a FAIL tx (locks restored, no BTC paid).</summary>
        public bool IsFailedRecord => !string.IsNullOrEmpty(BtcTxHash) && BtcTxHash.StartsWith(FailedMarkerPrefix, StringComparison.Ordinal);

        /// <summary>Lowercase, no 0x — the identity of a Base tx hash regardless of how it was written.</summary>
        public static string NormalizeBurn(string? hash)
        {
            var h = (hash ?? string.Empty).Trim().ToLowerInvariant();
            if (h.StartsWith("0x", StringComparison.Ordinal)) h = h.Substring(2);
            return h;
        }

        /// <summary>Tests only: called with each burn the exit records are searched for.</summary>
        internal static Action<string>? SearchedForTests;

        /// <summary>
        /// Exit record for a burn, matched on the NORMALIZED hash. An exact-string match let a
        /// case/0x variant of an already-used burn pass the duplicate check. Read through <see cref="BridgeBurnIndex"/>, so
        /// the exits of other burns are not loaded. Should a burn have two (older checks let a variant through), it is the
        /// first in the order of their ids.
        /// </summary>
        public static VBTCBridgeBtcExitState? GetByBurnHash(string baseBurnTxHash)
        {
            SearchedForTests?.Invoke(baseBurnTxHash);
            var n = NormalizeBurn(baseBurnTxHash);
            if (n.Length == 0 || DbContext.DB_VBTCWithdrawalRequests == null) return null; // no store at all holds nothing
            // A store that cannot be read throws: "no exit recorded" is an answer only from a look-up that ran to its end.
            return NodeStateFaultException.OnRead("the bridge exit records", () =>
                InIdOrder(BridgeBurnIndex.RecordsOf(GetCollection(), BurnField, n).Where(x => NormalizeBurn(x.BaseBurnTxHash) == n)).FirstOrDefault());
        }

        /// <summary>The exits in the order the store holds them, by their ids as the database compares them.</summary>
        private static IEnumerable<VBTCBridgeBtcExitState> InIdOrder(IEnumerable<VBTCBridgeBtcExitState> exits)
        {
            IComparer<string> byId = DbContext.DB_VBTCWithdrawalRequests.Collation;
            return exits.OrderBy(x => x.BaseBurnTxHash, byId);
        }

        /// <summary>Deletes a FAILED record for the burn so a re-exit can create a fresh one. Returns true if one was removed.</summary>
        public static bool DeleteFailedRecord(string baseBurnTxHash)
        {
            var existing = GetByBurnHash(baseBurnTxHash);
            if (existing == null || !existing.IsFailedRecord) return false;
            try
            {
                Attestation.GiveBackLocks.ExitWritten(existing.BaseBurnTxHash);
                var deleted = GetCollection().Delete(existing.BaseBurnTxHash);
                // The snapshot's copy of the row goes with it (a diff copy reads only the rows that remain).
                if (deleted) VerifiedXCore.Models.StateTombstone.Record(VerifiedXCore.Models.StateTombstone.COLL_BRIDGE_EXITS, existing.BaseBurnTxHash);
                return deleted;
            }
            catch (Exception ex)
            {
                // A fault of this node's storage stops it as a failed apply, as the other writers here do; the caller still sees false.
                StateData.NoteApplyStepFailed(StateWriteContext.StampHeight, ex);
                ErrorLogUtility.LogError($"DeleteFailedRecord: exit {existing.BaseBurnTxHash} not removed: {ex.Message}", "VBTCBridgeBtcExitState.DeleteFailedRecord");
                return false;
            }
        }

        /// <summary>
        /// Exits whose BaseBurnTxHash starts with the given prefix (case-insensitive, eight hex digits or more). Used to
        /// resolve the synthetic "btcexit_{burn[..16]}_{sc[..8]}" signing reference back to the
        /// consensus-recorded exit.
        /// </summary>
        public static List<VBTCBridgeBtcExitState> FindByBurnHashPrefix(string burnHashPrefix)
        {
            if (string.IsNullOrWhiteSpace(burnHashPrefix)) return new List<VBTCBridgeBtcExitState>();
            // Normalize both sides: strip an optional 0x so the caster's prefix and the stored
            // hash agree regardless of which convention carried the 0x.
            var p = burnHashPrefix.Trim().ToLowerInvariant();
            if (p.StartsWith("0x")) p = p.Substring(2);
            if (p.Length == 0) return new List<VBTCBridgeBtcExitState>();
            // One of several burns in a transaction is named with its position (BaseBridgeService.BurnSigningPrefix):
            // the hash's prefix and that exact position must both match, and a bare prefix names a bare hash.
            var (prefixHash, prefixPosition) = VerifiedXCore.Bitcoin.Services.BaseBridgeService.SplitBurnId(p);
            // Text that is no hex, or very few digits, names no burn, and up to every exit would be read for it. A reference has
            // 14 hex digits or more; one cut to eight still finds its exit, so that the caller can say it is not written in full.
            if (prefixHash.Length < 8 || !prefixHash.All(Uri.IsHexDigit)) return new List<VBTCBridgeBtcExitState>();
            try
            {
                return InIdOrder(BridgeBurnIndex.RecordsBeginning(GetCollection(), BurnField, prefixHash)
                    .Where(x =>
                    {
                        var h = (x.BaseBurnTxHash ?? "").ToLowerInvariant();
                        if (h.StartsWith("0x")) h = h.Substring(2);
                        var (hash, position) = VerifiedXCore.Bitcoin.Services.BaseBridgeService.SplitBurnId(h);
                        return hash.StartsWith(prefixHash) && position == prefixPosition;
                    }))
                    .ToList();
            }
            catch { return new List<VBTCBridgeBtcExitState>(); }
        }

        public static bool TryInsert(VBTCBridgeBtcExitState rec)
        {
            try
            {
                if (GetByBurnHash(rec.BaseBurnTxHash) != null)
                    return false;
                rec.LastModifiedHeight = StateWriteContext.WriteHeight;
                Attestation.GiveBackLocks.ExitWritten(rec.BaseBurnTxHash);
                GetCollection().Insert(rec);
                return true;
            }
            catch (Exception ex)
            {
                // A fault of this node's storage stops it as a failed apply; the caller still sees false.
                StateData.NoteApplyStepFailed(StateWriteContext.StampHeight, ex);
                ErrorLogUtility.LogError($"TryInsert: exit {rec.BaseBurnTxHash} not written: {ex.Message}", "VBTCBridgeBtcExitState.TryInsert");
                return false;
            }
        }

        private static readonly char[] BetweenTxids = { ',', ';', ' ' };

        /// <summary>The Bitcoin transactions that paid the exit, in lower case: one per vault it drew on. None for one that failed or is not paid yet.</summary>
        internal IEnumerable<string> PaidByTxids() => string.IsNullOrWhiteSpace(BtcTxHash) || IsFailedRecord
            ? Enumerable.Empty<string>()
            : BtcTxHash.Split(BetweenTxids, StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim().ToLowerInvariant());

        /// <summary>
        /// The index on every Bitcoin transaction id in <see cref="BtcTxHash"/> (one key each, as <see cref="PaidByTxids"/> parts
        /// them). An id over 200 characters, or a text of over 16,000 (a completion names at most 200 ids, BridgeTxRules.IsBtcTxIdList),
        /// is under '|long': LiteDB refuses a key over 1,023 bytes, and the record's write with it. A record with no text is
        /// under '-'. A changed expression needs a new name: under this one LiteDB keeps the index it has.
        /// </summary>
        internal const string PaidByIndexExpression = "MAP(SPLIT(IIF(LENGTH($.BtcTxHash) > 0, IIF(LENGTH($.BtcTxHash) <= 16000, REPLACE(REPLACE(LOWER($.BtcTxHash), ';', ','), ' ', ','), '|long'), '-'), ',') => IIF(LENGTH(@) <= 200, TRIM(@), '|long'))";
        internal const string PaidByIndexName = "PaidByBitcoinTx";

        /// <summary>
        /// Those of the Bitcoin transactions <paramref name="txids"/> (lower case) that paid an exit. Read through
        /// <see cref="PaidByIndexExpression"/>, a thousand at a time: the exits other transactions paid, kept for good, are not
        /// loaded. Each record found is judged as it was when all were read, so the answer is the same without the index too.
        /// </summary>
        internal static HashSet<string> TxidsThatPaidAnExit(IEnumerable<string> txids)
        {
            var paid = new HashSet<string>(StringComparer.Ordinal);
            foreach (var some in txids.Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).Chunk(1_000))
            {
                var asked = some.ToHashSet(StringComparer.Ordinal);
                foreach (var exit in GetCollection().Find(BsonExpression.Create(PaidByIndexExpression + " ANY IN @0", new BsonArray(some.Where(t => t.Length <= 200).Append("|long").Select(t => new BsonValue(t))))))
                    paid.UnionWith(exit.PaidByTxids().Where(asked.Contains));
            }
            return paid;
        }

        /// <summary>Alias for <see cref="GetByBurnHash"/> used by FAIL TX handler.</summary>
        public static VBTCBridgeBtcExitState? GetByBurnTxHash(string baseBurnTxHash)
            => GetByBurnHash(baseBurnTxHash);

        public static bool Update(VBTCBridgeBtcExitState rec)
        {
            try
            {
                rec.LastModifiedHeight = StateWriteContext.WriteHeight;
                Attestation.GiveBackLocks.ExitWritten(rec.BaseBurnTxHash);
                return GetCollection().Update(rec);
            }
            catch (Exception ex)
            {
                StateData.NoteApplyStepFailed(StateWriteContext.StampHeight, ex);
                ErrorLogUtility.LogError($"Update: exit {rec.BaseBurnTxHash} not written: {ex.Message}", "VBTCBridgeBtcExitState.Update");
                return false;
            }
        }

        public static void MarkComplete(string baseBurnTxHash, string btcTxHash)
        {
            try
            {
                var c = GetCollection();
                var r = c.FindOne(x => x.BaseBurnTxHash == baseBurnTxHash);
                if (r == null) return;
                r.IsComplete = true;
                r.BtcTxHash = btcTxHash;
                r.LastModifiedHeight = StateWriteContext.WriteHeight;
                Attestation.GiveBackLocks.ExitWritten(r.BaseBurnTxHash);
                c.Update(r);
            }
            catch (Exception ex)
            {
                StateData.NoteApplyStepFailed(StateWriteContext.StampHeight, ex);
                ErrorLogUtility.LogError($"MarkComplete: exit {baseBurnTxHash} not written: {ex.Message}", "VBTCBridgeBtcExitState.MarkComplete");
            }
        }
    }
}
