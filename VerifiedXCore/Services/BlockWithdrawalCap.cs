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
        /// The most withdrawals a block carries, counted by <see cref="InBlock"/>: about as many requests on one vault each as a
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
        /// The most payment bookings a block carries from Globals.PaymentBookingsPerBlockHeight, beside what each counts among the
        /// withdrawals. A booking needs its verdict at once, on what its vault holds and is owed as the one before it left that, and only a
        /// rewind makes a payment need one: five a block are more than 30,000 in the day a withdrawal is held for its booking
        /// (BtcAttestRules.HeldForBookingBlocks).
        /// </summary>
        public const int MaxBookingsPerBlock = 5;

        /// <summary>
        /// The count from the text alone: a request one for each vault it draws on, a cancellation one, a raise, a release,
        /// a holder's control of its exit and a booked payment <see cref="CoinsReadAgainCount"/>, a bridge exit as many or one for
        /// each of its locks when they are more; 0 for any other transaction. Read as the block's application reads Data: only a
        /// request of several vaults has inputs, whatever one on a single vault carries beside, and they are whatever reads as
        /// a list of them, not an array alone. One that cannot be read counts as
        /// the least of its kind: its own rules refuse it.
        /// </summary>
        public static int CountOf(Transaction tx) => tx.TransactionType switch
        {
            TransactionType.VBTC_V2_WITHDRAWAL_REQUEST => Math.Max(LeastOf(tx), ListedIn<VBTCV2MultiWithdrawalInput>(tx.Data, "Inputs", VBTCService.MultiWithdrawalFunction)),
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC => Math.Max(LeastOf(tx), ListedIn<PoolUnlockAllocation>(tx.Data, "Allocations", null)),
            _ => LeastOf(tx),
        };

        // A pool row can predate the exit. Only its text count can be kept. The producer's cut and
        // the two block checks ask the parent state how many parts the holder's rate will act on.
        private static int InBlock(Transaction tx, long height, int? fromText = null)
        {
            var count = fromText ?? CountOf(tx);
            if (height < Globals.ExitFeeWorkHeight || tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL
                || BtcWithdrawals.ParseExitControl(tx.Data, height) is not { Action: BtcWithdrawals.RateAction } rate
                || BtcWithdrawals.LiveExitOf(BaseBridgeService.CanonicalBurnId(rate.BurnHash) ?? "") is not { } exit) return count;

            var parts = FixedWithdrawal.PartsToRaise(exit.ExitTxHash, exit.ExitVfxHeight, rate.FeeRate);
            return Math.Max(count, parts * CoinsReadAgainCount);
        }

        /// <summary>The least a transaction of its kind counts for, 0 for one that is no withdrawal: known without reading its Data.</summary>
        private static int LeastOf(Transaction tx) => tx.TransactionType switch
        {
            TransactionType.VBTC_V2_WITHDRAWAL_REQUEST or TransactionType.VBTC_V2_WITHDRAWAL_CANCEL => 1,
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC or TransactionType.VBTC_V2_COIN_PIN or TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL
                or TransactionType.VBTC_V2_PAYMENT_BOOKED => CoinsReadAgainCount,
            _ => 0,
        };

        /// <summary>Tests only: the characters of Data read to count withdrawals.</summary>
        internal static long DataReadForTests { get; set; }

        /// <summary>How many entries the list named has in a transaction's Data, 0 for none, or when its function is not <paramref name="ofFunction"/> (null: any).</summary>
        private static int ListedIn<T>(string? data, string list, string? ofFunction)
        {
            if (string.IsNullOrWhiteSpace(data)) return 0;
            DataReadForTests += data.Length;
            try
            {
                var read = ConsensusData.ParseObjectNoDates(data);
                if (ofFunction != null && read["Function"]?.ToObject<string?>() != ofFunction) return 0;
                return read[list]?.ToObject<List<T>?>()?.Count ?? 0;
            }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) { return 0; }
        }

        /// <summary>
        /// Whether a block at <paramref name="height"/> with these transactions carries more withdrawals than a block may, or more
        /// payment bookings (<see cref="MaxBookingsPerBlock"/>). One
        /// transaction alone is never too many: whatever it asks for, its own rules allow, and it would otherwise fit no block.
        /// </summary>
        public static bool Over(IEnumerable<Transaction> transactions, long height)
        {
            var bookingsCounted = height >= Globals.PaymentBookingsPerBlockHeight;
            if (height < Globals.CoinsInValueOrderHeight && !bookingsCounted) return false;
            long withdrawals = 0, carriers = 0, bookings = 0;
            foreach (var tx in transactions)
            {
                if (bookingsCounted && IsBooking(tx) && ++bookings > MaxBookingsPerBlock) return true;
                if (height < Globals.CoinsInValueOrderHeight) continue;
                var count = InBlock(tx, height);
                if (count == 0) continue;
                withdrawals += count;
                if (++carriers > 1 && withdrawals > MaxWithdrawalsPerBlock) return true;
            }
            return false;
        }

        /// <summary>Known to this process alone: drawn with it, whose turn it is in a block built here is nobody's to foresee or to arrange.</summary>
        private static readonly string Drawn = Guid.NewGuid().ToString("N");

        private static bool IsBooking(Transaction tx) => tx.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED;

        /// <summary>
        /// <paramref name="transactions"/> with no more payment bookings than a block carries, in the order given: one of every vault's
        /// in turn, the vaults in an order drawn for the height (<see cref="Drawn"/>), and so are a vault's own. A booking has no
        /// sender, so drawn one by one a vault with many would come before the others in most blocks; and one a block built here cannot take
        /// (its requester's balance goes elsewhere in the same block) is not the first of its vault again in the next. The same ones each
        /// time it is asked for a height, so a producer leaves the others out before it checks any. They stay in the pool.
        /// </summary>
        public static List<Transaction> WithBookingsInTurn(List<Transaction> transactions, long height)
        {
            if (height < Globals.PaymentBookingsPerBlockHeight || transactions.Count(IsBooking) <= MaxBookingsPerBlock) return transactions;
            string Turn(string? of) => BtcWithdrawals.TurnOf($"{Drawn}|{height}|{of}");
            var taken = transactions.Where(IsBooking).GroupBy(VaultOfBooking, StringComparer.Ordinal)
                .Select(ofVault => (Turn: Turn(ofVault.Key), Bookings: ofVault.OrderBy(tx => Turn(tx.Hash), StringComparer.Ordinal)))
                .SelectMany(vault => vault.Bookings.Select((tx, round) => (Tx: tx, Round: round, vault.Turn)))
                .OrderBy(b => b.Round).ThenBy(b => b.Turn, StringComparer.Ordinal).Take(MaxBookingsPerBlock).Select(b => b.Tx)
                .ToHashSet<Transaction>(ReferenceEqualityComparer.Instance);
            return transactions.Where(tx => !IsBooking(tx) || taken.Contains(tx)).ToList();
        }

        /// <summary>
        /// The vault a payment booking names, read from its text (a valid one names it exactly as the chain does), which stands for the
        /// sender it does not have. One that names none stands for itself.
        /// </summary>
        internal static string VaultOfBooking(Transaction booking) => MempoolSizeUtility.GroupsOf(booking, 0)[0];

        /// <summary>
        /// What a producer takes of <paramref name="chosen"/>, in the order given: everything that asks for no withdrawal, and of
        /// the rest as many as <see cref="Over"/> allows. Those of the priority lane first (a burn on Base waits on each exit), up to
        /// half while others ask for as much; a little that a sender asked for before its own of the lane goes with it
        /// (<see cref="GoAlong"/>). Then one of every
        /// sender's in turn, the senders in an order drawn for the height (<see cref="Drawn"/>): neither exits, nor an address that
        /// sorts first, nor one made to come first, nor one with many requests keeps the others out of block after block. A sender
        /// with a transaction left out has its later ones left out too, so none is left with a gap (each sender's are given in
        /// nonce order). What is left out stays in the pool. Of payment bookings no more than a block carries are among those the turns
        /// are drawn for (<see cref="WithBookingsInTurn"/>).
        /// </summary>
        public static List<Transaction> Within(List<Transaction> chosen, long height)
        {
            if (!Over(chosen, height)) return chosen;
            chosen = WithBookingsInTurn(chosen, height);
            if (!Over(chosen, height)) return chosen;
            var asking = InTurn(chosen, height).Select(a => (a.Tx, a.Tier, a.Sender, a.Turn, Count: InBlock(a.Tx, height))).ToList();
            // An exit rate that needs the whole block cannot follow even one priority withdrawal.
            // Give it the block when its sender draws first, still respecting that sender's nonce order.
            if (height >= Globals.ExitFeeWorkHeight && asking.MinBy(a => a.Turn, StringComparer.Ordinal) is
                { Count: >= MaxWithdrawalsPerBlock, Tx.TransactionType: TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL } first)
                return WithoutTheRest(chosen, new HashSet<Transaction>(ReferenceEqualityComparer.Instance) { first.Tx });

            var taken = new HashSet<Transaction>(ReferenceEqualityComparer.Instance);
            var cut = new HashSet<string>(StringComparer.Ordinal);
            var room = MaxWithdrawalsPerBlock;
            var laneRoom = room - (int)Math.Min(room / 2, asking.Where(a => a.Tier > 0).Sum(a => (long)a.Count));
            foreach (var ask in asking)
            {
                if (cut.Contains(ask.Sender)) continue;
                if (taken.Count > 0 && ask.Count > (ask.Tier == 0 ? laneRoom : room)) { cut.Add(ask.Sender); continue; }
                taken.Add(ask.Tx);
                room -= ask.Count;
                if (ask.Tier == 0) laneRoom -= ask.Count;
            }
            return WithoutTheRest(chosen, taken);
        }

        /// <summary>How much of a pool's withdrawal Data a producer reads for one block, in characters: a block's worth, whatever the pool holds.</summary>
        public const int PoolDataRead = 1024 * 1024;

        /// <summary>
        /// Draw withdrawals from the approved rows in the same turns as <see cref="Within"/>, keeping their input order.
        /// The size preview assumes every row passes. The proposal draws after the checks and again after a refill.
        /// The priority lane is not cut here and counts for none of it, nor what goes along
        /// with it: of the exits waiting a block's own rules may take a few alone (BridgeIntraBlockGuard: one a lock). No more
        /// Data is read than <see cref="PoolDataRead"/>; those that do not fit in what is left of it wait as if the block were full.
        /// </summary>
        public static List<Transaction> WithinPool(List<Transaction> pool, long height)
        {
            pool = WithBookingsInTurn(pool, height);
            if (height < Globals.CoinsInValueOrderHeight || !pool.Any(t => LeastOf(t) > 0)) return pool;
            var byNonce = pool.OrderBy(t => t.Nonce).ToList();
            var taken = new HashSet<Transaction>(ReferenceEqualityComparer.Instance);
            var cut = new HashSet<string>(StringComparer.Ordinal);
            var (room, unread) = (MaxWithdrawalsPerBlock, (long)PoolDataRead);
            foreach (var ask in InTurn(byNonce, height))
            {
                if (ask.Tier < 2) { taken.Add(ask.Tx); continue; }
                if (cut.Contains(ask.Sender)) continue;
                // The pool's facts have the length and the part of the count that depends only on its text.
                var facts = VerifiedXCore.Data.CandidateFacts.Known(ask.Tx);
                var length = facts?.DataChars ?? ask.Tx.Data?.Length ?? 0;
                if (room <= 0 || length > unread) { cut.Add(ask.Sender); continue; } // a shorter one may still be read
                var count = InBlock(ask.Tx, height, facts?.WithdrawalCount);
                if (count > room && room < MaxWithdrawalsPerBlock)
                {
                    // Only an uncached count actually read text here. Keep that read bounded even in a preview.
                    if (facts == null) unread -= length;
                    cut.Add(ask.Sender);
                    continue;
                }
                unread -= length;
                taken.Add(ask.Tx);
                room -= count;
            }
            if (cut.Count == 0) return pool;
            var kept = new HashSet<Transaction>(WithoutTheRest(byNonce, taken), ReferenceEqualityComparer.Instance);
            return pool.Where(kept.Contains).ToList();
        }

        /// <summary>
        /// The withdrawals among <paramref name="transactions"/> (each sender's in nonce order) in the order they are taken: those
        /// of the priority lane, tier 0; then what another transaction of the lane waits behind (a heartbeat), 1; then the rest, 2.
        /// In a tier one of every sender's after the other. A sender's keep their nonce order, so nothing taken is left out for an
        /// earlier one that was not. No Data is read.
        /// </summary>
        private static List<(Transaction Tx, int Tier, string Sender, string Turn)> InTurn(List<Transaction> transactions, long height)
        {
            var asking = transactions.Where(t => LeastOf(t) > 0).Select(t => (Tx: t, Sender: LedgerIntegrityRules.ProposalCutSender(t))).ToList();
            var (lastExit, lastInLane) = LastInLane(transactions, asking.Select(a => a.Sender).OfType<string>().ToHashSet(StringComparer.Ordinal));
            var turnOf = new Dictionary<string, string>(StringComparer.Ordinal);
            var sent = new Dictionary<string, int>(StringComparer.Ordinal);
            var inTurn = new List<(Transaction Tx, int Tier, string Sender, int Round, string Turn)>(asking.Count);
            foreach (var (tx, from) in asking)
            {
                var sender = from ?? tx.Hash ?? ""; // those without a sender each on its own
                if (!turnOf.TryGetValue(sender, out var turn)) turnOf[sender] = turn = BtcWithdrawals.TurnOf($"{Drawn}|{height}|{sender}");
                sent[sender] = sent.TryGetValue(sender, out var round) ? ++round : round = 0;
                var tier = from == null ? (MempoolSizeUtility.InPriorityLane(tx) ? 0 : 2)
                    : lastExit.TryGetValue(from, out var exit) && tx.Nonce <= exit ? 0 : lastInLane.TryGetValue(from, out var last) && tx.Nonce <= last ? 1 : 2;
                inTurn.Add((tx, tier, sender, round, turn));
            }
            return inTurn.OrderBy(a => a.Tier).ThenBy(a => a.Round).ThenBy(a => a.Turn, StringComparer.Ordinal).Select(a => (a.Tx, a.Tier, a.Sender, a.Turn)).ToList();
        }

        /// <summary>
        /// How many withdrawals a sender may have asked for before its transaction of the priority lane for them to go first with
        /// the lane. With more before it, it waits for them and they for their turns; or one free heartbeat would take any number
        /// of its sender's requests past everybody else's.
        /// </summary>
        public const int GoAlong = 2;

        /// <summary>
        /// The highest nonce of each sender's transactions of the priority lane, of its exits alone and of them all, that no more
        /// than <see cref="GoAlong"/> of its other withdrawals come before.
        /// </summary>
        private static (Dictionary<string, long> Exit, Dictionary<string, long> Any) LastInLane(List<Transaction> transactions, HashSet<string> senders)
        {
            var (exit, any) = (new Dictionary<string, long>(StringComparer.Ordinal), new Dictionary<string, long>(StringComparer.Ordinal));
            var before = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (tx, sender, lane) in transactions.Select(t => (Tx: t, Sender: LedgerIntegrityRules.ProposalCutSender(t))).Where(t => t.Sender != null && senders.Contains(t.Sender))
                         .Select(t => (t.Tx, t.Sender!, Lane: MempoolSizeUtility.InPriorityLane(t.Tx))).OrderBy(t => t.Tx.Nonce).ThenBy(t => t.Lane)) // at one nonce the others first
            {
                var earlier = before.GetValueOrDefault(sender);
                if (!lane) before[sender] = earlier + (LeastOf(tx) > 0 ? 1 : 0);
                else if (earlier <= GoAlong)
                {
                    any[sender] = tx.Nonce;
                    if (LeastOf(tx) > 0) exit[sender] = tx.Nonce;
                }
            }
            return (exit, any);
        }

        /// <summary><paramref name="chosen"/> without the withdrawals that were not <paramref name="taken"/>, nor what their senders sent after them.</summary>
        private static List<Transaction> WithoutTheRest(List<Transaction> chosen, HashSet<Transaction> taken)
        {
            var goneFrom = new Dictionary<string, long>(StringComparer.Ordinal); // the sender's lowest nonce left out
            var kept = new List<Transaction>(chosen.Count);
            foreach (var tx in chosen)
            {
                var sender = LedgerIntegrityRules.ProposalCutSender(tx);
                if (sender != null && goneFrom.TryGetValue(sender, out var left) && tx.Nonce > left) continue;
                if (LeastOf(tx) > 0 && !taken.Contains(tx))
                {
                    if (sender != null) goneFrom.TryAdd(sender, tx.Nonce);
                    continue;
                }
                kept.Add(tx);
            }
            return kept;
        }
    }
}
