using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// From Globals.CoinsInValueOrderHeight: how many vault withdrawals one block carries. Each is recorded, debited and tried on
    /// its own by every node that applies the block, and one request may ask several vaults, so they are counted by the vaults they
    /// draw on, beside the transactions (<see cref="LedgerIntegrityRules.OverTransactionCap(int, long)"/>). What each try reads is
    /// bounded apart (BtcWithdrawals.PinCoinReadBudget), and a block's start closes no more requests past their window than this
    /// (BtcWithdrawals.OnBlockStart).
    /// </summary>
    public static class BlockWithdrawalCap
    {
        /// <summary>
        /// The most withdrawals a block carries, counted by <see cref="CountOf"/>: about as many requests on one vault each as a
        /// producer's 1 MB holds, or a hundred raises or exits, no fewer than Bitcoin can take in a block's time.
        /// </summary>
        public const int MaxWithdrawalsPerBlock = 1_000;

        /// <summary>
        /// What a transaction that reads a withdrawal's coins again counts for: a raise or release of one, a holder's control of its
        /// exit, a payment booked against a request, and a bridge exit, fixed and recorded beside its locks. Each is judged and
        /// applied on up to BtcCanonicalWithdrawal.MaxInputs coins, where a request is recorded first and its try counted apart.
        /// </summary>
        public const int CoinsReadAgainCount = 10;

        /// <summary>
        /// The withdrawals a transaction counts for: a request one for each vault it draws on, a cancellation one, a raise, a release,
        /// a holder's control of its exit and a booked payment <see cref="CoinsReadAgainCount"/>, a bridge exit as many or one for
        /// each of its locks when they are more; 0 for any other transaction. Read as the block's application reads Data: only a
        /// request of several vaults has inputs, whatever one on a single vault carries beside, and they are whatever reads as
        /// a list of them, not an array alone. One that cannot be read counts as
        /// the least of its kind: its own rules refuse it.
        /// </summary>
        public static int CountOf(Transaction tx) => tx.TransactionType switch
        {
            TransactionType.VBTC_V2_WITHDRAWAL_REQUEST => Math.Max(1, ListedIn<VBTCV2MultiWithdrawalInput>(tx.Data, "Inputs", VBTCService.MultiWithdrawalFunction)),
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC => Math.Max(CoinsReadAgainCount, ListedIn<PoolUnlockAllocation>(tx.Data, "Allocations", null)),
            TransactionType.VBTC_V2_COIN_PIN or TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL or TransactionType.VBTC_V2_PAYMENT_BOOKED => CoinsReadAgainCount,
            TransactionType.VBTC_V2_WITHDRAWAL_CANCEL => 1,
            _ => 0,
        };

        /// <summary>How many entries the list named has in a transaction's Data, 0 for none, or when its function is not <paramref name="ofFunction"/> (null: any).</summary>
        private static int ListedIn<T>(string? data, string list, string? ofFunction)
        {
            if (string.IsNullOrWhiteSpace(data)) return 0;
            try
            {
                var read = ConsensusData.ParseObjectNoDates(data);
                if (ofFunction != null && read["Function"]?.ToObject<string?>() != ofFunction) return 0;
                return read[list]?.ToObject<List<T>?>()?.Count ?? 0;
            }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) { return 0; }
        }

        /// <summary>
        /// Whether a block at <paramref name="height"/> with these transactions carries more withdrawals than a block may. One
        /// transaction alone is never too many: whatever it asks for, its own rules allow, and it would otherwise fit no block.
        /// </summary>
        public static bool Over(IEnumerable<Transaction> transactions, long height)
        {
            if (height < Globals.CoinsInValueOrderHeight) return false;
            long withdrawals = 0, carriers = 0;
            foreach (var tx in transactions)
            {
                var count = CountOf(tx);
                if (count == 0) continue;
                withdrawals += count;
                if (++carriers > 1 && withdrawals > MaxWithdrawalsPerBlock) return true;
            }
            return false;
        }

        /// <summary>Known to this process alone: drawn with it, whose turn it is in a block built here is nobody's to foresee or to arrange.</summary>
        private static readonly string Drawn = Guid.NewGuid().ToString("N");

        /// <summary>
        /// What a producer takes of <paramref name="chosen"/>, in the order given: everything that asks for no withdrawal, and of
        /// the rest as many as <see cref="Over"/> allows. Those of the priority lane first (a burn on Base waits on each exit), up to
        /// half while others ask for as much; a little that a sender asked for before its own of the lane goes with it
        /// (<see cref="GoesAlongCount"/>). Then one of every
        /// sender's in turn, the senders in an order drawn for the height (<see cref="Drawn"/>): neither exits, nor an address that
        /// sorts first, nor one made to come first, nor one with many requests keeps the others out of block after block. A sender
        /// with a transaction left out has its later ones left out too, so none is left with a gap (each sender's are given in
        /// nonce order). What is left out stays in the pool.
        /// </summary>
        public static List<Transaction> Within(List<Transaction> chosen, long height)
        {
            if (!Over(chosen, height)) return chosen;
            var turnOf = new Dictionary<string, string>(StringComparer.Ordinal);
            var sent = new Dictionary<string, int>(StringComparer.Ordinal);
            var asking = new List<(Transaction Tx, int Tier, int Count, string Sender, int Round, string Turn)>();
            var lastExit = LastInLane(chosen, withdrawals: true);
            var lastInLane = LastInLane(chosen);
            foreach (var tx in chosen)
            {
                var count = CountOf(tx);
                if (count == 0) continue;
                var sender = LedgerIntegrityRules.ProposalCutSender(tx) ?? tx.Hash ?? ""; // those without a sender each on its own
                if (!turnOf.TryGetValue(sender, out var turn)) turnOf[sender] = turn = BtcWithdrawals.TurnOf($"{Drawn}|{height}|{sender}");
                sent[sender] = sent.TryGetValue(sender, out var round) ? ++round : round = 0;
                // The lane's own withdrawals, then what another transaction of the lane waits behind (a heartbeat), then the rest: a
                // sender's in nonce order, so nothing taken is left out for an earlier one that was not.
                asking.Add((tx, GoesWithLane(tx, lastExit) ? 0 : GoesWithLane(tx, lastInLane) ? 1 : 2, count, sender, round, turn));
            }

            var taken = new HashSet<Transaction>(ReferenceEqualityComparer.Instance);
            var cut = new HashSet<string>(StringComparer.Ordinal);
            var room = MaxWithdrawalsPerBlock;
            var laneRoom = room - (int)Math.Min(room / 2, asking.Where(a => a.Tier > 0).Sum(a => (long)a.Count));
            foreach (var ask in asking.OrderBy(a => a.Tier).ThenBy(a => a.Round).ThenBy(a => a.Turn, StringComparer.Ordinal))
            {
                if (cut.Contains(ask.Sender)) continue;
                if (taken.Count > 0 && ask.Count > (ask.Tier == 0 ? laneRoom : room)) { cut.Add(ask.Sender); continue; }
                taken.Add(ask.Tx);
                room -= ask.Count;
                if (ask.Tier == 0) laneRoom -= ask.Count;
            }

            var goneFrom = new Dictionary<string, long>(StringComparer.Ordinal); // the sender's lowest nonce left out
            var kept = new List<Transaction>(chosen.Count);
            foreach (var tx in chosen)
            {
                var sender = LedgerIntegrityRules.ProposalCutSender(tx);
                if (sender != null && goneFrom.TryGetValue(sender, out var left) && tx.Nonce > left) continue;
                if (CountOf(tx) > 0 && !taken.Contains(tx))
                {
                    if (sender != null) goneFrom.TryAdd(sender, tx.Nonce);
                    continue;
                }
                kept.Add(tx);
            }
            return kept;
        }

        /// <summary>
        /// How much a sender may have asked for before its transaction of the priority lane for that to go first with the lane: two
        /// raises, or a few requests. With more before it, it waits for them and they for their turns; or one free heartbeat would
        /// take any number of its sender's requests past everybody else's.
        /// </summary>
        public const int GoesAlongCount = 2 * CoinsReadAgainCount;

        /// <summary>
        /// The highest nonce of each sender's transactions of the priority lane (<paramref name="withdrawals"/>: of its exits
        /// alone) that no more than <see cref="GoesAlongCount"/> of its other withdrawals come before.
        /// </summary>
        private static Dictionary<string, long> LastInLane(List<Transaction> transactions, bool withdrawals = false)
        {
            var last = new Dictionary<string, long>(StringComparer.Ordinal);
            var before = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var tx in transactions.OrderBy(t => t.Nonce).ThenBy(MempoolSizeUtility.InPriorityLane)) // at one nonce the others first
            {
                if (LedgerIntegrityRules.ProposalCutSender(tx) is not { } sender) continue;
                var earlier = before.GetValueOrDefault(sender);
                if (!MempoolSizeUtility.InPriorityLane(tx)) before[sender] = earlier + CountOf(tx);
                else if (earlier <= GoesAlongCount && (!withdrawals || CountOf(tx) > 0)) last[sender] = tx.Nonce;
            }
            return last;
        }

        /// <summary>Whether a transaction goes with the priority lane: it is of the lane, or its sender's of the lane come after it, as <see cref="LastInLane"/> allows.</summary>
        private static bool GoesWithLane(Transaction tx, Dictionary<string, long> lastInLane) =>
            LedgerIntegrityRules.ProposalCutSender(tx) is { } sender ? lastInLane.TryGetValue(sender, out var last) && tx.Nonce <= last : MempoolSizeUtility.InPriorityLane(tx);

        /// <summary>
        /// <see cref="Within"/> of a whole pool, in the pool's order: what a producer leaves out of a block takes none of the
        /// block's space from the rest (MempoolSizeUtility.SizeMempoolDown). The priority lane is not cut here and counts for
        /// none of it, nor what goes along with it: of the exits waiting a block's own rules may take a few alone
        /// (BridgeIntraBlockGuard: one a lock).
        /// </summary>
        public static List<Transaction> WithinPool(List<Transaction> pool, long height)
        {
            if (!Over(pool, height)) return pool;
            var lastInLane = LastInLane(pool);
            var kept = new HashSet<Transaction>(Within(pool.Where(t => !GoesWithLane(t, lastInLane)).OrderBy(t => t.Nonce).ToList(), height), ReferenceEqualityComparer.Instance);
            return pool.Where(t => kept.Contains(t) || GoesWithLane(t, lastInLane)).ToList();
        }
    }
}
