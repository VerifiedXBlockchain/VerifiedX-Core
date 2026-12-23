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
        /// How many times a producer refills one block's cut (<see cref="Refill"/>) after candidates failed when checked and
        /// left the pool: at most 1 MB of candidates each, so the work of one proposal stays within four cuts. Node-local: a
        /// block is judged as before.
        /// </summary>
        public const int MaxRefillsPerBlock = 3;

        /// <summary>The size a candidate counts for, as the cut measures it.</summary>
        public static long CandidateBytes(Transaction tx) => JsonConvert.SerializeObject(tx).Length;

        public static List<Transaction> SizeMempoolDown(List<Transaction> mempoolTxs) => SizeMempoolDown(mempoolTxs, 0, null);

        /// <summary>
        /// More candidates for a block whose earlier candidates left room when checked: the pool's transactions not yet
        /// offered (<paramref name="notOffered"/>), cut as <see cref="SizeMempoolDown(List{Transaction})"/> cuts, into the
        /// room <paramref name="bytesTaken"/> leaves of the 1 MB. No evidence (a block takes at most
        /// <see cref="MaxEvidencePerBlock"/>, from the first cut), and no second priority place for a sender of
        /// <paramref name="laneSendersTaken"/>.
        /// </summary>
        public static List<Transaction> Refill(List<Transaction> notOffered, long bytesTaken, ISet<string> laneSendersTaken) =>
            SizeMempoolDown(notOffered.Where(x => x.TransactionType != TransactionType.VALIDATOR_EVIDENCE).ToList(), bytesTaken, laneSendersTaken);

        private static List<Transaction> SizeMempoolDown(List<Transaction> mempoolTxs, long bytesTaken, ISet<string>? laneSendersTaken)
        {
            var txList = new List<Transaction>();
            long sizeCount = 0;

            var eligible = mempoolTxs.Where(x => x.TransactionRating != null && x.TransactionRating != TransactionRating.F).ToList();

            // The priority lane first, from the same space: within a rating the pool is taken oldest first, and a sender
            // chooses its timestamp, so these could otherwise be kept out of blocks. One per sender (the Bitcoin
            // attestation's sender-less transactions are bounded by their one-per-block rules and validator signatures);
            // what the lane has no room for joins the rest of the pool.
            // Evidence first and bounded (TakeEvidence); evidence it does not take waits for the next block, never joins the
            // rest of the pool.
            var lane = TakeEvidence(eligible, PriorityLaneBytes - bytesTaken, out var laneBytes);
            laneBytes += bytesTaken;
            eligible = eligible.Where(x => x.TransactionType != TransactionType.VALIDATOR_EVIDENCE).ToList();
            var laneSenders = new HashSet<string>(laneSendersTaken ?? new HashSet<string>(), StringComparer.Ordinal);
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            // Stalled reports among themselves: most signers with no credit yet first, then by report hash, never by the
            // timestamp their sender chose.
            var stalledOrder = eligible.Where(x => x.TransactionType == TransactionType.VBTC_V2_BTC_STALLED_REPORT)
                .ToDictionary(x => x, x => StalledOrder(x, next), ReferenceEqualityComparer.Instance);
            foreach (var tx in eligible.Where(InPriorityLane).OrderBy(x => PriorityLaneRank(x))
                         .ThenByDescending(x => stalledOrder.TryGetValue(x, out var o) ? o.Fresh : 0)
                         .ThenBy(x => stalledOrder.TryGetValue(x, out var o) ? o.Hash : "", StringComparer.Ordinal)
                         .ThenBy(x => x.Timestamp))
            {
                if (!VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType) && !laneSenders.Add(tx.FromAddress ?? ""))
                    continue;
                var size = JsonConvert.SerializeObject(tx).Length;
                if (laneBytes + size > PriorityLaneBytes)
                    continue;
                lane.Add(tx);
                laneBytes += size;
            }
            var inLane = new HashSet<Transaction>(lane, ReferenceEqualityComparer.Instance);
            sizeCount = laneBytes; // the rest of the pool fills what the lane left of the 1 MB

            //Sorts the rest of the mempool by rating and then by date received
            var mempoolSorted = eligible.Where(x => !inLane.Contains(x)).OrderBy(x => x.TransactionRating).ThenBy(x => x.Timestamp);

            foreach (var mempoolTx in mempoolSorted)
            {
                var result = VerifyTXSize(mempoolTx, sizeCount);
                if(result.Item1 == true)
                {
                    txList.Add(mempoolTx);
                    sizeCount += result.Item2;
                }
            }

            return lane.Concat(txList).ToList();
        }

        private static (bool, long) VerifyTXSize(Transaction tx, long currentSize)
        {
            var txJsonSize = JsonConvert.SerializeObject(tx);
            var size = Convert.ToInt64(txJsonSize.Length);

            var mempoolSize = Convert.ToInt64(currentSize + size).ToSize(GenericExtensions.SizeUnits.MB);
            
            if (mempoolSize > 1.00M)
            {
                return (false, 0);
            }

            return (true, size);
        }
    }
}
