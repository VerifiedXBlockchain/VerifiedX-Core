using Newtonsoft.Json;
using VerifiedXCore.Models;

namespace VerifiedXCore.Utilities
{
    public class MempoolSizeUtility
    {
        /// <summary>
        /// Block space the priority lane may take. It is taken first, out of the same 1 MB as the rest of the pool, so a
        /// block stays within the size peers take a broadcast block at.
        /// </summary>
        public const long PriorityLaneBytes = 1024 * 1024;

        /// <summary>
        /// The transactions whose timing matters to the chain and its funds, in the order the lane takes them: the Bitcoin
        /// report or rewind (the chain's view of Bitcoin waits for it), vault re-keys (a vault whose holders fall below its
        /// threshold first is lost), validator heartbeats and registrations (a validator leaves the active set without
        /// one), reserve Recover() (refused ten minutes after it is signed) and the casters' bridge transactions (an exit
        /// waits on them, and the votes most carry age out within the hour); last a stalled Bitcoin report, which a block
        /// takes only when no report or rewind waits (one report a block: a stalled one taken first, backdated by its sender,
        /// held the report back). Null for every other transaction.
        /// </summary>
        public static int? PriorityLaneRank(Transaction tx) => tx.TransactionType switch
        {
            TransactionType.VBTC_V2_BTC_REPORT or TransactionType.VBTC_V2_BTC_REORG => 0,
            TransactionType.VBTC_V2_BTC_STALLED_REPORT => 5,
            TransactionType.VBTC_V2_VAULT_REKEY or TransactionType.VBTC_V2_PAYMENT_BOOKED => 1,
            TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT or TransactionType.VBTC_V2_VALIDATOR_REGISTER => 2,
            TransactionType.RESERVE when IsRecover(tx) => 3,
            // The casters' bridge transactions: fee-free, sent only by the committee's submitter and bounded by the burns on
            // Base, and the votes most carry age out within the hour (a user's bridge lock pays its own fee and is not among them).
            _ when IsCasterBridgeTransaction(tx) => 3,
            // Taken ahead of the rest of the lane, at most MaxEvidencePerBlock (TakeEvidence).
            TransactionType.VALIDATOR_EVIDENCE => 4,
            _ => null,
        };

        /// <summary>
        /// The most evidence (type 49) a block built here takes. Evidence is fee-free and rated A, so unbounded it could fill a
        /// block for nothing; with none taken first it could wait behind the lane while its window runs. Four: a committee is
        /// at most five casters (CasterDiscoveryService.MaxCasters), so the worst real case, a whole committee signing two
        /// blocks at one height, clears in two blocks, and four a block clears 1,200 offences an hour against a window of
        /// hours. Four of the largest evidence (the 30 KB transaction cap) are 120 KB, an eighth of the 1 MB block; four
        /// attestation evidences (at most 4 KB each in the mempool) are 16 KB. Node-local: a block is judged as before.
        /// </summary>
        public const int MaxEvidencePerBlock = 4;

        /// <summary>
        /// The evidence a block built here takes, before anything else: oldest first, one per offence, at most
        /// <see cref="MaxEvidencePerBlock"/>, within <paramref name="room"/> bytes. Evidence it leaves waits for the next block.
        /// </summary>
        private static List<Transaction> TakeEvidence(IEnumerable<Transaction> eligible, long room, out long bytes)
        {
            var taken = new List<Transaction>();
            var offences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bytes = 0;
            foreach (var tx in eligible.Where(x => x.TransactionType == TransactionType.VALIDATOR_EVIDENCE).OrderBy(x => x.Timestamp))
            {
                if (taken.Count >= MaxEvidencePerBlock) break;
                if (VerifiedXCore.Services.SlashingEvidence.PendingOf(tx) is not { } pending || !offences.Add(pending.Key)) continue;
                var size = JsonConvert.SerializeObject(tx).Length;
                if (bytes + size > room) continue;
                taken.Add(tx);
                bytes += size;
            }
            return taken;
        }

        public static bool InPriorityLane(Transaction tx) => PriorityLaneRank(tx) != null;

        /// <summary>The bridge transactions only a committee caster sends: pool unlocks, exits to Bitcoin, their completions
        /// and failures, and burn refunds.</summary>
        public static bool IsCasterBridgeTransaction(Transaction tx) => tx.TransactionType is TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK
            or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE
            or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL or TransactionType.VBTC_V2_BRIDGE_BURN_REFUND;

        /// <summary>A stalled report's place among the others: the signers it brings with no credit yet, and its report hash.</summary>
        private static (int Fresh, string Hash) StalledOrder(Transaction tx, long height)
        {
            if (!VerifiedXCore.Bitcoin.Attestation.BtcReport.TryParse(tx.Data, out var report, out _) || report == null) return (0, "");
            try { return (VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.FreshSignerCount(report, height), report.Hash()); }
            catch (Exception) { return (0, report.Hash()); }
        }

        private static bool IsRecover(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx.Data)) return false;
            try { return (string?)Newtonsoft.Json.Linq.JObject.Parse(tx.Data)["Function"] == "Recover()"; }
            catch (JsonException) { return false; }
        }

        /// <summary>
        /// The most candidates a producer checks for one block, the first cut and its refills together (<see cref="BlockCut"/>):
        /// what one 1 MB cut of the smallest transactions holds, so that refilling the room of candidates that failed adds no
        /// more checking work than one cut of small transactions already costs. Node-local: a block is judged as before.
        /// Replaceable for tests.
        /// </summary>
        internal static int MaxCandidatesCheckedPerBlock = 2_000;

        /// <summary>
        /// How many of a sender's candidates one proposal may check and not take (they failed and left the pool, wait for a
        /// later block, or were left out by the closing passes) before its later ones wait for the next block unchecked: a
        /// sender whose transactions fail (its balance spent by the block before, its reserve swept) or cannot share a block
        /// costs the producer this many checks, not one for every transaction it sent. Node-local.
        /// </summary>
        public const int MaxLeftOutPerSenderPerBlock = 3;

        /// <summary>
        /// How many of a group's candidates (those naming one contract or token, TransactionData.ProcessTxPool) one proposal may
        /// check and not take before the rest of the group goes behind every candidate of another group: about a hundred
        /// groups, each its own paid contract, to use up <see cref="MaxCandidatesCheckedPerBlock"/>. Node-local.
        /// </summary>
        public const int MaxLeftOutPerGroupPerBlock = 20;

        /// <summary>
        /// The most full checks one proposal gives the candidates put back for their group, all groups together; the rest wait
        /// for a later block. Node-local. Replaceable for tests.
        /// </summary>
        internal static int MaxDeferredChecksPerBlock = 100;

        /// <summary>How many times one proposal refills its cut: its work does not grow with the number of small rows that wait. Node-local.</summary>
        public const int MaxRefillsPerBlock = 16;

        /// <summary>How many times one proposal reads its closing passes between refills; it ends with them once more. Node-local.</summary>
        public const int MaxClosingRunsPerBlock = 8;

        /// <summary>The size a candidate counts for, as the cut measures it.</summary>
        public static long CandidateBytes(Transaction tx) => JsonConvert.SerializeObject(tx).Length;

        public static List<Transaction> SizeMempoolDown(List<Transaction> mempoolTxs) => new BlockCut(mempoolTxs).First();

        /// <summary>
        /// One block's cut of the pool, ordered and measured once. <see cref="First"/> is the 1 MB the block is built from;
        /// <see cref="Refill"/> gives, from the transactions not yet offered and in the same order, more candidates for the
        /// room left once those offered were checked. Each transaction is offered at most once, evidence only in the first
        /// cut (a block takes at most <see cref="MaxEvidencePerBlock"/>), and a sender at most one priority place, counted
        /// only where the place was given (a refill is told which senders' places the block kept).
        /// <para>A reserve with a Recover() waiting offers its Recover() alone: a block carries a Recover() as its reserve's only
        /// transaction, so the reserve's other transactions would only hold room the proposal then leaves empty. They wait.</para>
        /// </summary>
        public sealed class BlockCut
        {
            private readonly List<Transaction> _eligible;
            private readonly List<Transaction> _laneOrder;
            private readonly List<Transaction> _restOrder;
            private readonly Dictionary<Transaction, long> _sizes = new(ReferenceEqualityComparer.Instance);
            private readonly HashSet<Transaction> _offered = new(ReferenceEqualityComparer.Instance);
            /// <summary>The other transactions of reserves with a Recover() waiting, not offered while that Recover() may be taken (<see cref="Release"/>).</summary>
            private readonly Dictionary<string, List<Transaction>> _besideRecover = new(StringComparer.Ordinal);
            private readonly HashSet<Transaction> _withheld = new(ReferenceEqualityComparer.Instance);

            public BlockCut(List<Transaction> mempoolTxs)
            {
                var next = (Globals.LastBlock?.Height ?? 0) + 1;
                _eligible = mempoolTxs.Where(x => x.TransactionRating != null && x.TransactionRating != TransactionRating.F).ToList();
                // Of vault withdrawals no more than the block may carry, before they take its space (Globals.CoinsInValueOrderHeight):
                // the first cut and every refill offer only these.
                _eligible = VerifiedXCore.Services.BlockWithdrawalCap.WithinPool(_eligible, next);
                var rest = _eligible.Where(x => x.TransactionType != TransactionType.VALIDATOR_EVIDENCE).ToList();
                var recovering = new HashSet<string>(rest.Where(x => x.TransactionType == TransactionType.RESERVE && IsRecover(x)).Select(x => x.FromAddress ?? ""), StringComparer.Ordinal);
                foreach (var tx in rest.Where(x => x.FromAddress != null && recovering.Contains(x.FromAddress) && !(x.TransactionType == TransactionType.RESERVE && IsRecover(x))))
                {
                    _withheld.Add(tx);
                    (_besideRecover.TryGetValue(tx.FromAddress!, out var rows) ? rows : _besideRecover[tx.FromAddress!] = new List<Transaction>()).Add(tx);
                }
                // Stalled reports among themselves: most signers with no credit yet first, then by report hash, never by the
                // timestamp their sender chose.
                var stalledOrder = rest.Where(x => x.TransactionType == TransactionType.VBTC_V2_BTC_STALLED_REPORT)
                    .ToDictionary(x => x, x => StalledOrder(x, next), ReferenceEqualityComparer.Instance);
                _laneOrder = rest.Where(InPriorityLane).OrderBy(x => PriorityLaneRank(x))
                    .ThenByDescending(x => stalledOrder.TryGetValue(x, out var o) ? o.Fresh : 0)
                    .ThenBy(x => stalledOrder.TryGetValue(x, out var o) ? o.Hash : "", StringComparer.Ordinal)
                    .ThenBy(x => x.Timestamp).ToList();
                // The rest of the pool taken a sender at a time: each sender's first, then each one's second, and so on, and
                // within a turn by rating and then by date received, so that no sender's second (one of a pair the block
                // cannot take together, a backlog of the earliest dates) comes before another sender's first of any rating.
                // Each private transaction counts as its own sender.
                var turns = new Dictionary<string, int>(StringComparer.Ordinal);
                _restOrder = rest.OrderBy(x => x.TransactionRating).ThenBy(x => x.Timestamp)
                    .Select((x, i) =>
                    {
                        var key = Privacy.PrivateTransactionTypes.CutSender(x) ?? ("#" + x.Hash);
                        var turn = turns.GetValueOrDefault(key);
                        turns[key] = turn + 1;
                        return (Tx: x, Turn: turn, Index: i);
                    })
                    .OrderBy(t => t.Turn).ThenBy(t => t.Tx.TransactionRating).ThenBy(t => t.Index)
                    .Select(t => t.Tx).ToList();
            }

            /// <summary>
            /// The reserve's Recover() will not be taken (it failed, or can no longer be valid): its other transactions, withheld
            /// beside it, are offered by later refills as any others.
            /// </summary>
            public void Release(string reserve)
            {
                if (_besideRecover.Remove(reserve, out var rows))
                    foreach (var tx in rows) _withheld.Remove(tx);
            }

            /// <summary>A transaction's size as the cut measures it, measured once.</summary>
            public long SizeOf(Transaction tx)
            {
                if (!_sizes.TryGetValue(tx, out var size))
                    _sizes[tx] = size = CandidateBytes(tx);
                return size;
            }

            public List<Transaction> First() => Cut(0, int.MaxValue, withEvidence: true, served: null);

            /// <summary>
            /// Candidates not yet offered for the room <paramref name="bytesTaken"/> leaves of the 1 MB, at most
            /// <paramref name="maxRows"/>. A sender of <paramref name="served"/> (one whose priority place the block kept) gets
            /// no second one; any other sender may have one, also when an earlier cut offered it one that the block did not keep.
            /// </summary>
            public List<Transaction> Refill(long bytesTaken, int maxRows, ISet<string>? served = null) =>
                maxRows <= 0 ? new List<Transaction>() : Cut(bytesTaken, maxRows, withEvidence: false, served);

            private List<Transaction> Cut(long bytesTaken, int maxRows, bool withEvidence, ISet<string>? served)
            {
                var laneSenders = new HashSet<string>(served ?? (IEnumerable<string>)Array.Empty<string>(), StringComparer.Ordinal);
                // The priority lane first, from the same space: within a rating the pool is taken oldest first, and a sender
                // chooses its timestamp, so these could otherwise be kept out of blocks. One per sender (the Bitcoin
                // attestation's sender-less transactions are bounded by their one-per-block rules and validator signatures);
                // what the lane has no room for joins the rest of the pool.
                // Evidence first and bounded (TakeEvidence); evidence it does not take waits for the next block, never joins the
                // rest of the pool.
                long laneBytes = 0;
                var lane = withEvidence ? TakeEvidence(_eligible, PriorityLaneBytes, out laneBytes) : new List<Transaction>();
                laneBytes += bytesTaken;
                foreach (var tx in _laneOrder)
                {
                    if (lane.Count >= maxRows) break;
                    if (_offered.Contains(tx) || _withheld.Contains(tx)) continue;
                    var oneASender = !VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType);
                    if (oneASender && laneSenders.Contains(tx.FromAddress ?? ""))
                        continue;
                    var size = SizeOf(tx);
                    if (laneBytes + size > PriorityLaneBytes)
                        continue;
                    if (oneASender) laneSenders.Add(tx.FromAddress ?? "");
                    lane.Add(tx);
                    _offered.Add(tx);
                    laneBytes += size;
                }
                var sizeCount = laneBytes; // the rest of the pool fills what the lane left of the 1 MB
                var txList = new List<Transaction>();
                foreach (var tx in _restOrder)
                {
                    if (lane.Count + txList.Count >= maxRows) break;
                    if (_offered.Contains(tx) || _withheld.Contains(tx)) continue;
                    var size = SizeOf(tx);
                    if (!FitsTheCut(sizeCount, size)) continue;
                    txList.Add(tx);
                    _offered.Add(tx);
                    sizeCount += size;
                }
                foreach (var tx in lane) _offered.Add(tx); // evidence taken
                return lane.Concat(txList).ToList();
            }
        }

        /// <summary>Whether a transaction of <paramref name="size"/> bytes fits after <paramref name="currentSize"/>, as the cut rounds (to 1.00 MB).</summary>
        private static bool FitsTheCut(long currentSize, long size) =>
            Convert.ToInt64(currentSize + size).ToSize(GenericExtensions.SizeUnits.MB) <= 1.00M;
    }
}
