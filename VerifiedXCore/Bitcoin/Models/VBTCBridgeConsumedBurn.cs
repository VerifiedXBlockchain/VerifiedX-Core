using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>
    /// Consensus-state registry of Base burn transaction hashes that have already been redeemed by
    /// a VFX bridge unlock. A burn is single-use: once a VBTC_V2_BRIDGE_POOL_UNLOCK (or any other
    /// unlock/exit) has been applied for it, no further unlock may reference the same hash.
    /// Replicated on every node through block application; included in state snapshots.
    /// </summary>
    public class VBTCBridgeConsumedBurn
    {
        public int Id { get; set; }
        /// <summary>Normalized (lowercase, no 0x) Base burn tx hash.</summary>
        public string BaseBurnTxHash { get; set; } = string.Empty;
        public string TxType { get; set; } = string.Empty;
        public string VfxTxHash { get; set; } = string.Empty;
        public long BlockHeight { get; set; }
        public long Timestamp { get; set; }
        /// <summary>The block that last wrote the row (StateWriteContext.StampHeight): the snapshot copies the rows changed since a slot's height.</summary>
        public long LastModifiedHeight { get; set; }

        public const string CollectionName = "rsrv_vbtc_bridge_consumed_burns";

        public static ILiteCollection<VBTCBridgeConsumedBurn> GetCollection()
        {
            var c = DbContext.DB_VBTCWithdrawalRequests.GetCollection<VBTCBridgeConsumedBurn>(CollectionName);
            c.EnsureIndex(x => x.BaseBurnTxHash, true);
            return c;
        }

        public static string Normalize(string? hash)
        {
            var h = (hash ?? string.Empty).Trim().ToLowerInvariant();
            if (h.StartsWith("0x", StringComparison.Ordinal)) h = h[2..];
            return h;
        }

        /// <summary>
        /// Whether two normalized burn ids name the same burn, or may: the same id, or a transaction's hash and one of its
        /// burns named by position (BaseBridgeService.BurnId). Redeemed under one spelling, a burn is not redeemed again
        /// under the other (#277).
        /// </summary>
        internal static bool Overlaps(string a, string b)
        {
            if (a == b) return true;
            var ca = a.IndexOf(':');
            var cb = b.IndexOf(':');
            if (ca < 0 && cb >= 0) return b[..cb] == a;
            if (cb < 0 && ca >= 0) return a[..ca] == b;
            return false;
        }

        /// <summary>Whether the burn is recorded as redeemed. A store that cannot be read throws a <see cref="NodeStateFaultException"/>: never "not redeemed".</summary>
        public static bool IsConsumed(string? hash) =>
            DbContext.DB_VBTCWithdrawalRequests != null // no store at all (a tool or a test that never opened the databases) holds nothing
            && NodeStateFaultException.OnRead("the record of redeemed burns", () => IsConsumedOrThrow(hash));

        /// <summary><see cref="IsConsumed"/> for a caller that must tell "not consumed" from "could not be read": a failed read throws.</summary>
        internal static bool IsConsumedOrThrow(string? hash)
        {
            var n = Normalize(hash);
            if (n.Length == 0) return false;
            var c = GetCollection();
            if (c.FindOne(x => x.BaseBurnTxHash == n) != null) return true;
            var colon = n.IndexOf(':');
            if (colon >= 0)
            {
                var bare = n[..colon];
                return c.FindOne(x => x.BaseBurnTxHash == bare) != null;
            }
            var positioned = n + ":";
            return c.Exists(x => x.BaseBurnTxHash.StartsWith(positioned));
        }

        /// <summary>
        /// True if this burn hash has been redeemed by ANY bridge path: the consumed registry,
        /// an EXIT_TO_BTC record, or a lock finalized with this ExitBurnTxHash.
        /// </summary>
        public static bool IsBurnUsedAnywhere(string? hash)
        {
            var n = Normalize(hash);
            if (n.Length == 0 || DbContext.DB_VBTCWithdrawalRequests == null) return false; // no store at all holds nothing
            if (IsConsumed(n)) return true;
            // A store that cannot be read throws (NodeStateFaultException.OnRead): "unused" is an answer only from stores read in full.
            // A FAILED exit restored its locks and paid nothing: the burn is still redeemable.
            if (NodeStateFaultException.OnRead("the bridge exit records", () => VBTCBridgeBtcExitState.GetCollection().FindAll().Any(x => Overlaps(Normalize(x.BaseBurnTxHash), n) && !x.IsFailedRecord)))
                return true;
            // Only the locks an exit drew (a non-empty ExitBurnTxHash, read from its index): a lock never drawn, a holder's
            // one-satoshi ones included, cannot match, and reading them all made every exit's check grow with the bridge.
            if (NodeStateFaultException.OnRead("the bridge locks", () => VBTCBridgeLockState.GetCollection().Find(LiteDB.Query.GT(nameof(VBTCBridgeLockState.ExitBurnTxHash), ""))
                    .Any(x => !string.IsNullOrEmpty(x.ExitBurnTxHash) && Overlaps(Normalize(x.ExitBurnTxHash), n))))
                return true;
            return false;
        }

        /// <summary>
        /// The VFX block that holds the burn's redemption as <see cref="IsBurnUsedAnywhere"/> finds it, or null when no record
        /// does (<see cref="RedeemedAtHeights"/> for one burn). A store that cannot be read throws, as there.
        /// </summary>
        public static long? RedeemedAtHeight(string? hash) =>
            RedeemedAtHeights(new[] { hash ?? "" }).TryGetValue(hash ?? "", out var at) ? at : null;

        /// <summary>
        /// For each of <paramref name="hashes"/> the chain holds as redeemed (<see cref="IsBurnUsedAnywhere"/>), the VFX block
        /// that holds it: the highest height among the records that hold it, each the higher of its own block and its write
        /// height, so at or above the block that put it in its current state. A redemption removed and mined again in a later
        /// block reads at the later one. The exit records and the drawn locks are read once for all of them, the redeemed burns
        /// by their index. Keyed by each hash as given; one the chain holds no redemption of is absent. A store that cannot be
        /// read throws.
        /// </summary>
        public static Dictionary<string, long> RedeemedAtHeights(IEnumerable<string> hashes)
        {
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            var ids = hashes.Distinct(StringComparer.Ordinal).Select(h => (Id: h, N: Normalize(h))).Where(x => x.N.Length > 0).ToList();
            if (ids.Count == 0 || DbContext.DB_VBTCWithdrawalRequests == null) return result;
            void Take(string id, long h) => result[id] = Math.Max(result.TryGetValue(id, out var a) ? a : 0, Math.Max(0, h));

            // Which of the burns a stored id names, as Overlaps judges: the same id, its bare transaction hash, or one of its
            // burns named by position.
            var byId = ids.ToLookup(x => x.N, x => x.Id, StringComparer.Ordinal);
            var byBare = ids.Where(x => x.N.Contains(':')).ToLookup(x => x.N[..x.N.IndexOf(':')], x => x.Id, StringComparer.Ordinal);
            IEnumerable<string> Named(string stored)
            {
                var r = Normalize(stored);
                if (r.Length == 0) return Enumerable.Empty<string>();
                var named = byId[r].Concat(byBare[r]);
                var colon = r.IndexOf(':');
                return colon >= 0 ? named.Concat(byId[r[..colon]]) : named;
            }

            NodeStateFaultException.OnRead("the record of redeemed burns", () =>
            {
                var c = GetCollection();
                foreach (var (id, n) in ids)
                {
                    var colon = n.IndexOf(':');
                    var bare = colon >= 0 ? n[..colon] : null;
                    var positioned = n + ":";
                    foreach (var x in c.Find(x => x.BaseBurnTxHash == n)
                                 .Concat(bare != null ? c.Find(x => x.BaseBurnTxHash == bare) : c.Find(x => x.BaseBurnTxHash.StartsWith(positioned))))
                        Take(id, Math.Max(x.BlockHeight, x.LastModifiedHeight));
                }
                return true;
            });
            NodeStateFaultException.OnRead("the bridge exit records", () =>
            {
                foreach (var x in VBTCBridgeBtcExitState.GetCollection().FindAll().Where(x => !x.IsFailedRecord))
                    foreach (var id in Named(x.BaseBurnTxHash))
                        Take(id, Math.Max(x.ExitVfxHeight, x.LastModifiedHeight));
                return true;
            });
            NodeStateFaultException.OnRead("the bridge locks", () =>
            {
                foreach (var x in VBTCBridgeLockState.GetCollection().Find(LiteDB.Query.GT(nameof(VBTCBridgeLockState.ExitBurnTxHash), ""))
                             .Where(x => !string.IsNullOrEmpty(x.ExitBurnTxHash)))
                    foreach (var id in Named(x.ExitBurnTxHash!))
                        Take(id, x.LastModifiedHeight);
                return true;
            });
            return result;
        }

        public static bool TryMarkConsumed(string? hash, string txType, string vfxTxHash, long blockHeight)
        {
            var n = Normalize(hash);
            if (n.Length == 0) return false;
            try
            {
                var c = GetCollection();
                if (c.FindOne(x => x.BaseBurnTxHash == n) != null) return false;
                c.Insert(new VBTCBridgeConsumedBurn
                {
                    BaseBurnTxHash = n,
                    TxType = txType,
                    VfxTxHash = vfxTxHash ?? string.Empty,
                    BlockHeight = blockHeight,
                    Timestamp = TimeUtil.GetTime(),
                    LastModifiedHeight = StateWriteContext.StampHeight,
                });
                return true;
            }
            catch (Exception ex)
            {
                // A fault of this node's storage stops it as a failed apply, as the other bridge writers do; the caller still sees false.
                StateData.NoteApplyStepFailed(blockHeight, ex);
                ErrorLogUtility.LogError($"VBTCBridgeConsumedBurn.TryMarkConsumed failed for {n}: {ex.Message}", "VBTCBridgeConsumedBurn");
                return false;
            }
        }
    }
}
