using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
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
        /// The most withdrawals a block carries, counted by <see cref="CountOf"/>: well past what Bitcoin can pay in a block's time,
        /// and about as many requests on one vault each as a producer's 1 MB holds.
        /// </summary>
        public const int MaxWithdrawalsPerBlock = 1_000;

        /// <summary>
        /// The withdrawals a transaction records, fixes again or closes, one per vault or lock it draws on: a request's inputs, a
        /// bridge exit's allocations; one for a request on one vault, a raise, release or cancellation of one, a holder's control of
        /// its exit and a payment booked against a request; 0 for any other transaction. Read as the block's application reads Data. One that
        /// cannot be read counts as one: its own rules refuse it.
        /// </summary>
        public static int CountOf(Transaction tx)
        {
            var list = tx.TransactionType switch
            {
                TransactionType.VBTC_V2_WITHDRAWAL_REQUEST => "Inputs",
                TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC => "Allocations",
                TransactionType.VBTC_V2_COIN_PIN or TransactionType.VBTC_V2_WITHDRAWAL_CANCEL or TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL
                    or TransactionType.VBTC_V2_PAYMENT_BOOKED => "",
                _ => null,
            };
            if (list == null) return 0;
            if (list.Length == 0 || string.IsNullOrWhiteSpace(tx.Data)) return 1;
            try { return Math.Max(1, (ConsensusData.ParseObjectNoDates(tx.Data)[list] as JArray)?.Count ?? 1); }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException or FormatException or OverflowException) { return 1; }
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

        /// <summary>
        /// What a producer takes of <paramref name="chosen"/>, in the order given: everything that asks for no withdrawal, and of
        /// the rest as many as <see cref="Over"/> allows. Those of the priority lane first (a burn on Base waits on each exit), then
        /// one of every sender's in turn, the senders in an order the height draws: neither an address that sorts first nor one with
        /// many requests keeps the others out of block after block. A sender with a transaction left out has its later ones left
        /// out too, so none is left with a gap. What is left out stays in the pool.
        /// </summary>
        public static List<Transaction> Within(List<Transaction> chosen, long height)
        {
            if (!Over(chosen, height)) return chosen;
            var turnOf = new Dictionary<string, string>(StringComparer.Ordinal);
            var sent = new Dictionary<string, int>(StringComparer.Ordinal);
            var asking = new List<(Transaction Tx, int Count, string Sender, int Round, string Turn)>();
            foreach (var tx in chosen)
            {
                var count = CountOf(tx);
                if (count == 0) continue;
                var sender = LedgerIntegrityRules.ProposalCutSender(tx) ?? tx.Hash ?? ""; // those without a sender each on its own
                if (!turnOf.TryGetValue(sender, out var turn)) turnOf[sender] = turn = BtcWithdrawals.TurnOf($"{height}|{sender}");
                sent[sender] = sent.TryGetValue(sender, out var round) ? ++round : round = 0;
                asking.Add((tx, count, sender, round, turn));
            }

            var taken = new HashSet<Transaction>(ReferenceEqualityComparer.Instance);
            var cut = new HashSet<string>(StringComparer.Ordinal);
            var room = MaxWithdrawalsPerBlock;
            foreach (var ask in asking.OrderBy(a => MempoolSizeUtility.InPriorityLane(a.Tx) ? 0 : 1)
                         .ThenBy(a => a.Round).ThenBy(a => a.Turn, StringComparer.Ordinal))
            {
                if (cut.Contains(ask.Sender)) continue;
                if (taken.Count > 0 && ask.Count > room) { cut.Add(ask.Sender); continue; }
                taken.Add(ask.Tx);
                room -= ask.Count;
            }

            var gone = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<Transaction>(chosen.Count);
            foreach (var tx in chosen)
            {
                var sender = LedgerIntegrityRules.ProposalCutSender(tx);
                if (sender != null && gone.Contains(sender)) continue;
                if (CountOf(tx) > 0 && !taken.Contains(tx))
                {
                    if (sender != null) gone.Add(sender);
                    continue;
                }
                kept.Add(tx);
            }
            return kept;
        }
    }
}
