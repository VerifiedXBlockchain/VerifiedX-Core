using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NBitcoin;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Fund-loss audit item 8 (validator-local). A vBTC V2 owner's spendable balance is the deposit address's confirmed
    /// BTC plus the owner ledger, which adds back every Completed withdrawal because its escrow debit is already
    /// reflected in the deposit once the Bitcoin transaction confirms. Between the COMPLETE transaction (sent right after
    /// broadcast; it accepts any 64-hex txid) and that confirmation, the deposit still holds the withdrawn coin, so the
    /// owner was overstated by the withdrawn amount - for as long as the owner cared to withhold the Bitcoin
    /// transaction. Block validation never asks Bitcoin (it trusts the producer for owner debits), so the only place
    /// this can be enforced is where validators admit and propose.
    ///
    /// The rule (fourth review) is the accounting identity itself, with nothing the requester chooses in it. The add-back
    /// of a withdrawal is right exactly when the vault's confirmed balance has fallen by at least the withdrawal's
    /// amount. So a Completed withdrawal is added back only when the Bitcoin transaction its COMPLETE names:
    /// <list type="number">
    /// <item>is confirmed;</item>
    /// <item>took at least the withdrawal's amount OUT of the vault: (the vault's coins it spends) minus (what it sends
    /// back to the vault) &gt;= amount. Every withdrawal transaction the validators sign has exactly this shape: the
    /// destination gets amount less the fee, the change (inputs less amount) returns to the vault;</item>
    /// <item>is the withdrawal's: it pays the destination, and the payout plus the Bitcoin fee actually paid covers the
    /// amount (the earlier floor allowed for a fee computed from the request's fee rate, which the requester sets, so
    /// a large rate brought the floor to nothing);</item>
    /// <item>is named by no earlier Completed row (one transaction pays one withdrawal) and is not a bridge exit's
    /// transaction (an exit's outflow is already carried by its lock debit);</item>
    /// <item>is the transaction this validator signed for the withdrawal, when it signed one (its durable signing record,
    /// held by every signer, not only the node that ran the ceremony).</item>
    /// </list>
    /// With 2 and 4 the sum of the amounts added back on a vault never exceeds what has confirmed out of it.
    ///
    /// Anyone who completes a withdrawal names any transaction, so nothing is read about one because it is named. The vault's
    /// own history (<see cref="VaultHistory"/>) says in one answer which transactions pay or spend the vault's address and
    /// which of those are confirmed: one that is not among them, or not confirmed, took nothing out of the vault, and
    /// only the others are read. The balance is then asked of the same server. Without a history (a server gives none that is
    /// too long) each is asked for by its txid, and counts only once it is deep.
    ///
    /// However deep it is, a server that is behind has the coin still in the vault's balance. So the balance of a vault is of a server that was found to
    /// have those withdrawals in its own blocks (<see cref="VaultHistory.Of"/>): by its history, or without one by its answers about each. And as a server's name can
    /// stand for several machines, the machine that gives the balance says its last block with it: that one is no earlier than any of the withdrawals' blocks.
    ///
    /// The transaction body and its inputs' previous transactions are checked against their txids, so a server cannot
    /// make up a body. What follows from a transaction is kept for the life of the process: a check reads so much
    /// (<see cref="LookupAllowance"/>), and the next has less to read. No answer is reported as null: the caller fails closed
    /// exactly as it does when the deposit balance itself cannot be read.
    /// </summary>
    public static class CompletedWithdrawalConfirmation
    {
        /// <summary>What the check needs to know about a Bitcoin transaction. Amounts in satoshis.</summary>
        public sealed class BtcTxFacts
        {
            /// <summary>0 = known and unconfirmed (mempool); &gt;= 1 confirmed.</summary>
            public int Confirmations { get; set; }
            /// <summary>Each input's previous output: who held the coin (null when the script has no address) and its value. Empty while unconfirmed.</summary>
            public List<(string? Address, long Sats)> Inputs { get; } = new();
            /// <summary>Every output, including those with no address (null). Empty while unconfirmed.</summary>
            public List<(string? Address, long Sats)> Outputs { get; } = new();
            /// <summary>Set when the transaction was not examined (see <see cref="MaxInputs"/>); it then counts for nothing.</summary>
            public string? NotExamined { get; set; }
            /// <summary>
            /// The transactions it spends (<see cref="DepositHistory.Short"/>) that were not read, because by the history it was looked up in none
            /// of their coins is the vault's. With any, the facts hold for that history.
            /// </summary>
            public ulong[] NotRead { get; set; } = Array.Empty<ulong>();
            /// <summary>
            /// It counts as unconfirmed, but its coin may be gone from the vault by the time the balance is given, which is asked for later
            /// (<see cref="DepositBalanceLookup.IsSteady"/> says when it is not).
            /// </summary>
            public bool MayHaveLeft { get; set; }

            public long SpentFrom(string? address) => Inputs.Where(i => SameAddress(i.Address, address)).Sum(i => i.Sats);
            public long PaidTo(string? address) => Outputs.Where(o => SameAddress(o.Address, address)).Sum(o => o.Sats);
            /// <summary>The Bitcoin fee actually paid: inputs less outputs.</summary>
            public long FeeSats => Math.Max(0, Inputs.Sum(i => i.Sats) - Outputs.Sum(o => o.Sats));
        }

        /// <summary>
        /// A Completed withdrawal the owner add-back counts. <paramref name="CompletedAt"/> orders rows that name the same
        /// txid; <paramref name="SignedBtcTxId"/> is the transaction this node signed for it, when it signed one.
        /// </summary>
        public sealed record Candidate(string BtcTxId, decimal Amount, string? Destination, string SmartContractUID, long CompletedAt = 0, string? RequestHash = null,
            string? SignedBtcTxId = null);

        /// <summary>Confirmations before a transaction's facts are cached for the process (a reorg deeper than this is not planned for).</summary>
        public const int CacheAfterConfirmations = 6;

        /// <summary>A withdrawal transaction has a handful of inputs; one with more than this is not examined (each input costs a lookup).</summary>
        public const int MaxInputs = 2_000;

        /// <summary>
        /// Bitcoin's nodes pass on no transaction heavier than this, so none that pays a withdrawal is. One that is heavier without
        /// its signatures is not examined. (The txid does not commit to those: a server can say anything about them.)
        /// </summary>
        public const int MaxWeight = 400_000;

        /// <summary>Rounding between the ledger's decimal amount and Bitcoin's satoshis.</summary>
        private const long ToleranceSats = 1;

        /// <summary>The facts for a txid, or null when the servers gave no usable answer. Replaceable for tests.</summary>
        internal static Func<string, Task<BtcTxFacts?>> LookupTransaction = FetchFactsAsync;

        /// <summary>The vault's deposit address from chain state. Replaceable for tests.</summary>
        internal static Func<string, string?> ResolveDepositAddress = scUID => FrostSigningAuthorization.ResolveDepositAddressForContract(scUID);

        private const int MaxServersPerLookup = 3;
        /// <summary>
        /// Facts of CONFIRMED transactions (a confirmed transaction's inputs and outputs never change) that were read in full, by txid,
        /// vault address and destination. Only the facts are cached: every candidate is still judged against its own amount, so
        /// a txid that completed one withdrawal cannot vouch for another (re-audit, 9 Oct 2026).
        /// None is let go. A check has to know all withdrawals of a vault at once, so with room for fewer it would read for ever; and
        /// there is one, of some 150 bytes, for a completed withdrawal on the chain.
        /// </summary>
        private static readonly ConcurrentDictionary<uint256, Sums> _confirmedFacts = new();
        /// <summary>
        /// Transactions that pay the vault and by its history spend none of its coins, by txid and vault address: those they spend that
        /// were not read (<see cref="DepositHistory.Short"/>). Any later history says again whether one of them is the vault's, with nothing
        /// read: a server can leave a deposit out once. None is let go either: each is for a completed withdrawal, with eight bytes an input.
        /// </summary>
        private static readonly ConcurrentDictionary<uint256, ulong[]> _onlyPay = new();
        /// <summary>What was read so far of transactions that are not among those, by txid, vault address and destination: it is what their txids commit to, so it never changes either.</summary>
        private static readonly Kept<Reading> _readings = new();
        /// <summary>For vaults without a history: how many confirmations a transaction had, when, and which server said they are enough. It has no fewer later.</summary>
        private static readonly Kept<Tuple<int, DateTime, string?>> _seen = new();
        /// <summary>
        /// What was found in the blocks of a server: of a withdrawal, how many confirmations it had there (none when it was in no block), in which block, and when. One that was
        /// deep stays so, until the server says a last block from before that one. Anything else is taken until the server has another block, and for
        /// <see cref="FoundTtl"/> at most: a check that ran out of its allowance goes on where the last one was. There is one, of some 120 bytes, for a withdrawal
        /// that did take its amount out of the vault and each server asked about that vault.
        /// </summary>
        private sealed class Blocks
        {
            public int Highest;
            /// <summary>What it said last. 0 when it has shown a later block than that since.</summary>
            public int Last;
            /// <summary>Which of all that were noticed was the last time it was put back to an earlier state. None: 0.</summary>
            public long PutBack;
            /// <summary>
            /// The last blocks it said, each with the number of that time: what it had shown of blocks above, until then, does not count. (It can have shown one that it had not said.) Without those that a
            /// later one, as low or lower, stands for. The lowest and oldest is first.
            /// </summary>
            public readonly List<(long Time, int Height)> Said = new();
            public bool BackSince(long putBacks, int height) => PutBack > putBacks || Said.Exists(s => s.Time > putBacks && s.Height < height);
            public readonly ConcurrentDictionary<uint256, (DateTime AtUtc, int Confirmations, int Height)> Withdrawals = new();
        }
        private static readonly ConcurrentDictionary<string, Blocks> _blocksOf = new(StringComparer.Ordinal);
        internal static TimeSpan FoundTtl = TimeSpan.FromMinutes(10); // (tests lower it)
        internal static TimeSpan SeenTtl = TimeSpan.FromMinutes(10); // (tests lower it)
        /// <summary>The check being made: what it may still read, the vault's history and address, and the destination of the withdrawal it is at.</summary>
        private sealed record Check(LookupAllowance Allowance, VaultHistory History, string? Vault, string? Destination);
        private static readonly AsyncLocal<Check?> _check = new();
        private static readonly ConcurrentDictionary<string, byte> _logged = new(StringComparer.Ordinal);

        internal static void ResetForTests() { _confirmedFacts.Clear(); _onlyPay.Clear(); _readings.Clear(); _seen.Clear(); _blocksOf.Clear(); _logged.Clear(); }

        public static long ToSats(decimal btc) => (long)decimal.Round(btc * 100_000_000M, 0, MidpointRounding.AwayFromZero);

        private static string Txid(string? t) => (t ?? string.Empty).Trim().ToLowerInvariant();
        private static string KeptAs(string txid, string? vault, string? destination) => $"{txid}|{vault}|{destination}";
        private static uint256 HashOf(string text) => new(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        /// <summary>
        /// The Bitcoin transaction this node signed for the withdrawal: its durable signing record (every validator that
        /// contributed a share holds one), else the txid on its own withdrawal row (the node that ran the ceremony). Null
        /// when this node signed nothing for it.
        /// </summary>
        public static string? SignedTxIdFor(string? scUID, string? requestHash, string? rowLastSignedBtcTxId)
        {
            string? evidence = null;
            try
            {
                if (!string.IsNullOrEmpty(scUID) && !string.IsNullOrEmpty(requestHash))
                    evidence = FrostSignedWithdrawalEvidence.Get(scUID, requestHash)?.BtcTxId;
            }
            catch { }
            if (!string.IsNullOrWhiteSpace(evidence)) return Txid(evidence);
            return string.IsNullOrWhiteSpace(rowLastSignedBtcTxId) ? null : Txid(rowLastSignedBtcTxId);
        }

        /// <summary>
        /// Those of <paramref name="among"/> that paid bridge exits (recorded from the chain on every node when the exit
        /// completes). An exit spends the same vaults; its outflow is carried by the exit's lock debit, never by a withdrawal
        /// add-back. Only the exits these transactions paid are read, not every exit there ever was.
        /// </summary>
        public static HashSet<string> BridgeExitTxIds(IEnumerable<string?> among) => VBTCBridgeBtcExitState.TxidsThatPaidAnExit(among.Select(Txid));

        /// <summary>The Completed withdrawals on <paramref name="scUID"/> that the owner add-back counts, with their Bitcoin txids and destinations.</summary>
        public static List<Candidate> Candidates(string scUID, long currentHeight)
        {
            var rows = VBTCWithdrawalRequest.GetCompletedWithdrawalRows(scUID, currentHeight);
            return rows
                .Select(r => new Candidate(r.BTCTxHash ?? string.Empty, r.Amount, r.BTCDestination, scUID, r.CompletionTimestamp ?? r.Timestamp, r.TransactionHash,
                    SignedTxIdFor(scUID, r.TransactionHash, r.LastSignedBtcTxId)))
                .ToList();
        }

        /// <summary>
        /// Sum of the Completed withdrawals on <paramref name="scUID"/> that may not be added back yet (see the class
        /// summary). Null when a lookup had no answer. 0 when there is nothing to check.
        /// </summary>
        /// <param name="depositAddress">The vault's deposit address, for who has it already: finding it can take a run of the vault's code.</param>
        /// <param name="share">For a pass over vaults: its share, in which the lookups do not count.</param>
        /// <param name="history">The vault's history, for who then asks for its balance: the two have to go together.</param>
        public static async Task<decimal?> NotYetCountedAmountAsync(string scUID, long currentHeight, string? depositAddress = null, VBTCChainView.PassShare? share = null, VaultHistory? history = null)
        {
            List<Candidate> candidates;
            string? deposit;
            HashSet<string> exits;
            try
            {
                candidates = Candidates(scUID, currentHeight);
                if (candidates.Count == 0)
                    return 0M;
                deposit = depositAddress ?? ResolveDepositAddress(scUID);
                exits = BridgeExitTxIds(candidates.Select(c => c.BtcTxId));
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Completed-withdrawal candidates for {scUID} could not be read: {ex.Message}", "CompletedWithdrawalConfirmation.NotYetCountedAmountAsync()");
                return null;
            }
            return await NotYetCountedAmountAsync(candidates, deposit, exits, share, history).ConfigureAwait(false);
        }

        /// <summary>
        /// The same, over an explicit candidate list, vault deposit address and set of bridge-exit txids. One Bitcoin
        /// transaction pays one withdrawal: when several completed rows name the same txid, only the earliest completed
        /// one can count; the others never do.
        /// </summary>
        public static async Task<decimal?> NotYetCountedAmountAsync(IEnumerable<Candidate> candidates, string? depositAddress, ISet<string>? bridgeExitTxIds = null, VBTCChainView.PassShare? share = null,
            VaultHistory? history = null)
        {
            var list = candidates.Where(c => c.Amount > 0M).ToList();
            var firstByTxid = list
                .Where(c => Txid(c.BtcTxId).Length > 0)
                .GroupBy(c => Txid(c.BtcTxId), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderBy(c => c.CompletedAt).ThenBy(c => c.RequestHash, StringComparer.Ordinal).First(), StringComparer.Ordinal);

            var check = new Check(LookupAllowance.OfACheck(ElectrumCheckScope.Lookups, depositAddress), history ?? new VaultHistory(depositAddress), depositAddress, null);
            decimal notCounted = 0M, mayHaveLeft = 0M;
            var gone = new List<(string Txid, decimal Amount)>();
            foreach (var c in list)
            {
                var txid = Txid(c.BtcTxId);
                string? why = null;
                if (txid.Length == 0)
                    why = "the completed row names no Bitcoin transaction";
                else if (!ReferenceEquals(firstByTxid[txid], c))
                    why = $"an earlier completed withdrawal ({firstByTxid[txid].RequestHash}) already names {txid}; a transaction pays one withdrawal";
                else if (bridgeExitTxIds != null && bridgeExitTxIds.Contains(txid))
                    why = $"{txid} is a bridge exit's Bitcoin transaction";
                else if (!string.IsNullOrWhiteSpace(c.SignedBtcTxId) && !string.Equals(Txid(c.SignedBtcTxId), txid, StringComparison.Ordinal))
                    why = $"this node signed {Txid(c.SignedBtcTxId)} for the withdrawal; the COMPLETE names {txid}";
                else if (c.Destination?.Length > BoundedDecode.MaxBitcoinAddressChars)
                    why = "the withdrawal's destination is no Bitcoin address"; // nothing can pay it, and nothing is kept under it

                if (why == null)
                {
                    var kept = KeptAs(txid, depositAddress, c.Destination);
                    var facts = _confirmedFacts.TryGetValue(HashOf(kept), out var sums) ? sums.Facts(depositAddress, c.Destination) : null;
                    if (facts == null)
                    {
                        try
                        {
                            _check.Value = check with { Destination = c.Destination };
                            var asked = LookupTransaction(txid);
                            facts = await (share?.NotCounting(asked) ?? asked).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            ErrorLogUtility.LogError($"Lookup of completed withdrawal tx {txid} failed: {ex.Message}", "CompletedWithdrawalConfirmation.NotYetCountedAmountAsync()");
                            facts = null;
                        }
                        if (facts == null)
                            return null; // no answer: the caller fails closed
                        if (facts.Confirmations >= CacheAfterConfirmations && facts.NotRead.Length == 0)
                        {
                            _confirmedFacts[HashOf(kept)] = Sums.Of(facts, depositAddress, c.Destination);
                            _readings.Drop(kept);
                        }
                    }
                    if (facts.Confirmations < 1 && facts.NotExamined == null)
                    {
                        notCounted += c.Amount; // in the mempool, or withheld: the vault still holds the coin
                        if (facts.MayHaveLeft) mayHaveLeft += c.Amount;
                        continue;
                    }
                    if (IsTheWithdrawalsTransaction(facts, c.Destination, depositAddress, c.Amount, out why))
                    {
                        gone.Add((txid, c.Amount));
                        continue;
                    }
                }

                notCounted += c.Amount;
                if (_logged.TryAdd($"{c.SmartContractUID}|{c.RequestHash}|{txid}|{why}", 0))
                    LogUtility.Log($"[VBTC V2] Completed withdrawal {c.RequestHash} on {c.SmartContractUID} ({c.Amount} BTC) is not added back to the owner: {why}.", "CompletedWithdrawalConfirmation");
            }

            // Those have left the vault, but not by every server: the balance has to be of one that has them all in its blocks.
            var of = new Dictionary<string, BalancesFrom>(StringComparer.Ordinal);
            if (gone.Count > 0 && check.History.Used == null)
            {
                var txids = gone.Select(w => w.Txid).ToList();
                var servers = check.History.Servers().Select(s => new OnServer(s, txids)).ToList();
                foreach (var one in servers.Where(s => s.Has.Count == txids.Count))
                    of[one.Server.Label] = one.From;
                if (of.Count == 0)
                {
                    var asked = check.History.GetAsync(check.Allowance);
                    if (ReferenceEquals(await (share?.NotCounting(asked) ?? asked).ConfigureAwait(false), DepositHistory.NoAnswer))
                        return null;
                }
                else if (!of.ContainsKey(servers[0].Server.Label) && servers[0].Lacks == 0)
                {
                    // The best one is asked too, once: balances that are asked for ahead are of it (DepositBalanceLookup.AskAheadAsync).
                    var asked = check.History.AskAsync(servers[0].Server, txids, check.Allowance);
                    await (share?.NotCounting(asked) ?? asked).ConfigureAwait(false);
                }
                if (of.Count == 0 && check.History.Used == null)
                {
                    var asked = OneWithTheMostAsync(check, txids);
                    if (await (share?.NotCounting(asked) ?? asked).ConfigureAwait(false) is not { } most)
                        return null;
                    of[most.Server.Label] = most.From;
                    CountAsThere(gone.Where(w => !most.Has.Contains(w.Txid)));
                }
            }
            if (check.History.Used is { } given)
            {
                CountAsThere(gone.Where(w => given.Heights.GetValueOrDefault(w.Txid) < 1));
                var highest = 0;
                foreach (var (txid, _) in gone)
                {
                    var height = Math.Max(0, given.Heights.GetValueOrDefault(txid));
                    highest = Math.Max(highest, height);
                    Found(given.Server, txid, given.AtUtc, height > 0 ? Math.Max(1, (given.Tip?.Height ?? 0) - height + 1) : 0, height, check.History.PutBacks);
                }
                of[given.Server] = new(given.AtUtc, highest, given.Tip);
            }
            (check.History.MayHaveLeft, check.History.Of) = (mayHaveLeft, of.Count > 0 ? of : null);
            return notCounted;

            void CountAsThere(IEnumerable<(string Txid, decimal Amount)> withdrawals)
            {
                foreach (var (_, amount) in withdrawals)
                    (notCounted, mayHaveLeft) = (notCounted + amount, mayHaveLeft + amount);
            }
        }

        /// <summary>
        /// A server says its last block. False when that is further back than its blocks are ever reorganised: it was put back to an earlier state, and what was found
        /// in its blocks, or is in the histories it gave, is not in them any more (<see cref="PutBackSince"/>).
        /// </summary>
        internal static bool SaidLastBlock(string server, int height)
        {
            var blocks = _blocksOf.GetOrAdd(server, _ => new());
            lock (blocks)
            {
                if (height >= blocks.Highest - ElectrumServerPool.MaxTipLagBlocks)
                {
                    // (Its last blocks are others. In fewer of them there is no withdrawal that was in none.)
                    if (height != blocks.Last)
                        foreach (var one in blocks.Withdrawals.Where(w => w.Value.Height > height
                                || (w.Value.Confirmations < CacheAfterConfirmations && (height > blocks.Last || w.Value.Confirmations > 0))))
                            blocks.Withdrawals.TryRemove(one);
                    blocks.Said.RemoveAll(s => s.Height >= height);
                    blocks.Said.Add((Interlocked.Increment(ref _putBacks), height));
                    if (blocks.Said.Count > MostSaid)
                    {
                        blocks.Said[1] = (blocks.Said[1].Time, blocks.Said[0].Height); // (one for both, that holds for all either does)
                        blocks.Said.RemoveAt(0);
                    }
                    (blocks.Highest, blocks.Last) = (Math.Max(blocks.Highest, height), height);
                    return true;
                }
                blocks.Withdrawals.Clear();
                blocks.Said.Clear();
                (blocks.Highest, blocks.Last) = (height, height);
                blocks.PutBack = Interlocked.Increment(ref _putBacks); // (who has the number from now on finds it there: both are done under the lock)
                return false;
            }
        }

        private const int MostSaid = 16;
        private static long _putBacks;
        /// <summary>How often servers have said their last block by now: it is then that one is noticed that was put back to an earlier state. It tells before from after, which a clock that is set does not.</summary>
        internal static long PutBacks => Volatile.Read(ref _putBacks);

        /// <summary>
        /// Whether it was noticed that a server was put back since there were so many <see cref="PutBacks"/>, or to before a block it had. Then nothing it said until then, or nothing
        /// of that block, goes with a balance it gives: it can have come up again on other blocks.
        /// </summary>
        /// <param name="height">The latest block that counts in what it said; 0 when none does.</param>
        internal static bool PutBackSince(string server, long putBacks, int height = 0)
        {
            if (_blocksOf.GetValueOrDefault(server) is not { } blocks) return false;
            lock (blocks) return blocks.BackSince(putBacks, height);
        }

        /// <summary>
        /// Remembers what was found in a server's blocks (<see cref="Blocks"/>), unless it was put back since the look at the vault began. One that is deep keeps its
        /// first time: the balances since then are without it.
        /// </summary>
        /// <param name="height">The block it was found in; 0 for none. The server has that one, also when it has said none so late yet.</param>
        internal static void Found(string server, string txid, DateTime atUtc, int confirmations, int height, long putBacks)
        {
            var blocks = _blocksOf.GetOrAdd(server, _ => new());
            lock (blocks)
            {
                if (blocks.BackSince(putBacks, height)) return;
                if (height > blocks.Last) (blocks.Highest, blocks.Last) = (Math.Max(blocks.Highest, height), 0);
                blocks.Withdrawals.AddOrUpdate(HashOf(txid), (atUtc, confirmations, height), (_, known) =>
                    known.AtUtc > atUtc || Math.Min(known.Confirmations, confirmations) >= CacheAfterConfirmations ? known : (atUtc, confirmations, height));
            }
        }

        /// <summary>
        /// Without a history: the server that has the most of these withdrawals in its blocks, for the balance. The one that lacks the fewest by now is asked on, the
        /// best of the pool first: one that does not have them is left at the first, and one that got slow for another. Nobody else is asked once one has
        /// them all. Null when none answered, or the allowance is used up.
        /// </summary>
        private static async Task<OnServer?> OneWithTheMostAsync(Check check, IReadOnlyCollection<string> txids)
        {
            var servers = check.History.Servers().Select(s => new OnServer(s, txids)).ToList();
            while (servers.Count > 0)
            {
                var most = servers.OrderBy(s => s.Lacks).ThenByDescending(s => s.AllAsked).First();
                if (most.AllAsked)
                    return most;
                if (!check.Allowance.Another)
                    return null;
                if (!await most.AskNextAsync(check).ConfigureAwait(false))
                    servers.Remove(most);
            }
            return null;
        }

        /// <summary>Which of a vault's withdrawals a server has in the blocks its balances are from: what was found so far, and what it says when it is asked.</summary>
        private sealed class OnServer
        {
            private readonly Queue<string> _notAsked = new();
            private int? _tip;

            public ClientSettings Server { get; }
            public HashSet<string> Has { get; } = new(StringComparer.Ordinal);
            public int Lacks { get; private set; }
            /// <summary>Its balances that are without those it has.</summary>
            public BalancesFrom From { get; private set; }
            public bool AllAsked => _notAsked.Count == 0;

            public OnServer(ClientSettings server, IEnumerable<string> txids)
            {
                Server = server;
                var found = _blocksOf.GetValueOrDefault(server.Label)?.Withdrawals;
                foreach (var txid in txids)
                    if (found != null && found.TryGetValue(HashOf(txid), out var one) && (one.Confirmations >= CacheAfterConfirmations || RunningTime.UtcNow - one.AtUtc < FoundTtl))
                        Take(txid, one.AtUtc, one.Confirmations, one.Height);
                    else
                        _notAsked.Enqueue(txid);
            }

            /// <summary>(One that is not deep there yet can be in a block of a branch that is given up: it takes a history, with its last block, to tell. Until then it counts as not there.)</summary>
            private void Take(string txid, DateTime atUtc, int confirmations, int height)
            {
                if (confirmations < CacheAfterConfirmations) Lacks++;
                else if (Has.Add(txid)) From = new(atUtc > From.AtUtc ? atUtc : From.AtUtc, Math.Max(From.Height, height));
            }

            /// <summary>Asks it about the next one. False when it does not answer.</summary>
            public async Task<bool> AskNextAsync(Check check)
            {
                var txid = _notAsked.Peek();
                if (await PlaceAsync(txid, check.Allowance).ConfigureAwait(false) is not { } place)
                    return false;
                var now = RunningTime.UtcNow;
                Found(Server.Label, txid, now, place.Confirmations, place.Height, check.History.PutBacks);
                Take(_notAsked.Dequeue(), now, place.Confirmations, place.Height);
                return true;
            }

            /// <summary>
            /// How many confirmations the transaction has in the server's own blocks and in which of them it is, none (0, 0) when it is in no block there. Many servers pass the
            /// question for the confirmations on to a node that can be ahead of them. So the block those lead to, counted from the server's own last one, has to have it: when the
            /// two are not in step, it does not. All is asked over one connection, or two machines of one name that are a block apart would not be in step either. Null when it does not answer.
            /// </summary>
            private async Task<(int Confirmations, int Height)?> PlaceAsync(string txid, LookupAllowance allowance)
            {
                (int, int)? place = null;
                await LookupAllowance.AskAsync(allowance, Server, async c =>
                {
                    c.OneConnection = true;
                    return place = await AskAsync(c);
                }).ConfigureAwait(false);
                return place;

                // (An error is an answer too: it does not know the transaction, or has it in another block.)
                async Task<(int, int)?> AskAsync(Client c)
                {
                    if (_tip == null && !await AskLastBlockAsync(c)) return null;
                    // (It may have been asked a moment ago.)
                    var confirmations = _seen.Find(txid) is { } seen && seen.Item3 == Server.Label && RunningTime.UtcNow - seen.Item2 < DepositBalanceLookup.CacheTtl ? seen.Item1 : (int?)null;
                    for (int? tried = null; ;)
                    {
                        if (confirmations == null)
                        {
                            confirmations = await c.GetConfirms(txid);
                            if (!c.LastCallAnswered) return null;
                        }
                        var height = _tip!.Value - confirmations.Value + 1;
                        if (confirmations < 1 || height < 1 || height == tried)
                            return (0, 0);
                        var block = (await c.GetBlockchainTransactionGetMerkle(txid, height)).Height;
                        if (!c.LastCallAnswered) return null;
                        if (block == height) return (confirmations.Value, height);
                        if (tried != null) return (0, 0);
                        // Perhaps a block came between the two questions, or the last block was that of another machine: both once more.
                        (tried, confirmations) = (height, null);
                        if (!await AskLastBlockAsync(c)) return null;
                    }
                }

                // (One that was put back since is left out: what is taken here of what was found in its blocks is from before.)
                async Task<bool> AskLastBlockAsync(Client c)
                {
                    _tip = (await c.GetTip())?.Height;
                    return _tip is { } height && SaidLastBlock(Server.Label, height);
                }
            }
        }

        /// <summary>
        /// Whether a completed withdrawal row other than <paramref name="requestHash"/> already names <paramref name="btcTxHash"/>
        /// (any vault). Validator-local: a COMPLETE that reuses a Bitcoin transaction is refused when the rows are known.
        /// </summary>
        public static bool IsBtcTxidAlreadyUsed(string? btcTxHash, string? requestHash, out string? usedBy)
        {
            usedBy = null;
            if (string.IsNullOrWhiteSpace(btcTxHash)) return false;
            try
            {
                var db = VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb();
                if (db == null) return false;
                var wanted = Txid(btcTxHash);
                var other = VBTCWithdrawalRequest.CompletedRowsNaming(db, wanted)
                    .FirstOrDefault(x => string.Equals(Txid(x.BTCTxHash), wanted, StringComparison.Ordinal)
                                         && !string.Equals(x.TransactionHash, requestHash, StringComparison.Ordinal));
                if (other == null) return false;
                usedBy = other.TransactionHash;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Why this node does not admit a COMPLETE naming <paramref name="btcTxHash"/> for the withdrawal; null when it has no
        /// objection. Admission only (never block acceptance: these read this node's local rows and signing records, and
        /// a fresh or mid-rebuild node must not refuse a block its peers accept). The add-back check above applies the
        /// same conditions to whatever is mined anyway.
        /// </summary>
        public static string? AdmissionRefusal(string? scUID, string? requestHash, string? btcTxHash, string? rowLastSignedBtcTxId)
        {
            var txid = Txid(btcTxHash);
            if (txid.Length == 0) return null;
            if (IsBtcTxidAlreadyUsed(txid, requestHash, out var usedBy))
                return $"Bitcoin transaction {txid} already completed withdrawal {usedBy}; a transaction pays one withdrawal.";
            try
            {
                if (BridgeExitTxIds(new[] { txid }).Contains(txid))
                    return $"Bitcoin transaction {txid} paid a bridge exit; it cannot complete a withdrawal.";
            }
            catch { }
            var signed = SignedTxIdFor(scUID, requestHash, rowLastSignedBtcTxId);
            if (signed != null && !string.Equals(signed, txid, StringComparison.Ordinal))
                return $"This node signed Bitcoin transaction {signed} for withdrawal {requestHash}; the COMPLETE names {txid}.";
            return null;
        }

        /// <summary>
        /// Conditions 2 and 3 of the class summary, on the facts of a confirmed transaction. Nothing here comes from the
        /// request except its amount and destination. Bech32 addresses compare case-insensitively; base58 exactly.
        /// </summary>
        public static bool IsTheWithdrawalsTransaction(BtcTxFacts facts, string? destination, string? depositAddress, decimal amount, out string reason)
        {
            reason = "";
            if (facts == null) { reason = "no transaction facts"; return false; }
            if (facts.NotExamined != null) { reason = facts.NotExamined; return false; }
            if (string.IsNullOrWhiteSpace(depositAddress)) { reason = "the vault's deposit address is unknown"; return false; }
            if (string.IsNullOrWhiteSpace(destination)) { reason = "the withdrawal has no destination"; return false; }
            if (amount <= 0M) { reason = "the withdrawal has no amount"; return false; }

            var amountSats = ToSats(amount);
            var fromVault = facts.SpentFrom(depositAddress);
            if (fromVault <= 0)
            {
                reason = "the transaction does not spend the vault's deposit address";
                return false;
            }
            var leftVault = fromVault - facts.PaidTo(depositAddress);
            if (leftVault < amountSats - ToleranceSats)
            {
                reason = $"the transaction took {leftVault} sats out of the vault; the withdrawal is {amountSats} sats";
                return false;
            }
            if (SameAddress(destination, depositAddress))
            {
                reason = "the withdrawal's destination is the vault itself";
                return false;
            }
            var paid = facts.PaidTo(destination);
            if (paid <= 0)
            {
                reason = "the transaction does not pay the withdrawal's destination";
                return false;
            }
            if (paid + facts.FeeSats < amountSats - ToleranceSats)
            {
                reason = $"the transaction pays the destination {paid} sats and a fee of {facts.FeeSats} sats; the withdrawal is {amountSats} sats";
                return false;
            }
            return true;
        }

        private static string Canon(string a)
        {
            var t = a.Trim();
            var lower = t.ToLowerInvariant();
            return lower.StartsWith("bc1") || lower.StartsWith("tb1") || lower.StartsWith("bcrt1") ? lower : t;
        }

        private static bool SameAddress(string? a, string? b) =>
            !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && string.Equals(Canon(a), Canon(b), StringComparison.Ordinal);

        // ── From Bitcoin transactions to facts ────────────────────────────────────────────────────────────────

        /// <summary>
        /// The facts of <paramref name="tx"/>, given a way to get the transactions its inputs spend. Null when a previous
        /// transaction is missing, is not the one asked for, or lacks the output. Pure: no network.
        /// </summary>
        internal static BtcTxFacts? BuildFacts(NBitcoin.Transaction tx, Func<uint256, NBitcoin.Transaction?> previous, int confirmations, Network network)
        {
            var reading = new Reading(tx, network);
            foreach (var spent in reading.Unread())
                if (!reading.Read(spent, previous(spent), network))
                    return null;
            return reading.Facts(confirmations);
        }

        /// <summary>All that is judged of a deep transaction: what the vault gave and got, what the withdrawal's destination got, and the rest in one.</summary>
        private readonly record struct Sums(long FromVault, long FromOthers, long ToVault, long ToDestination, long ToOthers, string? NotExamined)
        {
            public static Sums Of(BtcTxFacts facts, string? vault, string? destination)
            {
                var (from, to, paid) = (facts.SpentFrom(vault), facts.PaidTo(vault), SameAddress(vault, destination) ? 0 : facts.PaidTo(destination));
                return new(from, facts.Inputs.Sum(i => i.Sats) - from, to, paid, facts.Outputs.Sum(o => o.Sats) - to - paid, facts.NotExamined);
            }

            public BtcTxFacts Facts(string? vault, string? destination) => new()
            {
                Confirmations = CacheAfterConfirmations, NotExamined = NotExamined,
                Inputs = { (vault, FromVault), (null, FromOthers) }, Outputs = { (vault, ToVault), (destination, ToDestination), (null, ToOthers) },
            };
        }

        /// <summary>
        /// What was read of one transaction: what it pays, and of each coin it spends, once the transaction that made the coin was
        /// read, who held it and its value. Several checks can read on at once.
        /// </summary>
        private sealed class Reading
        {
            private readonly string?[] _of;
            private readonly BtcTxFacts _facts = new();
            private readonly (uint256 Txid, uint N)[] _spends = Array.Empty<(uint256, uint)>();
            private readonly bool[] _read = Array.Empty<bool>();

            /// <param name="of">The addresses that matter: what all the others gave, and got, is one row each. None given: every row stands for itself.</param>
            public Reading(NBitcoin.Transaction tx, Network network, params string?[] of)
            {
                _of = of;
                var weight = 4 * tx.WithOptions(TransactionOptions.None).GetSerializedSize();
                if (tx.Inputs.Count > MaxInputs)
                    _facts.NotExamined = $"the transaction has {tx.Inputs.Count} inputs (more than {MaxInputs}); it is not examined";
                else if (weight > MaxWeight)
                    _facts.NotExamined = $"the transaction weighs {weight} without its signatures (more than {MaxWeight}); it is not examined";
                if (_facts.NotExamined != null)
                    return;
                foreach (var o in tx.Outputs)
                    Count(_facts.Outputs, o, network);
                if (tx.IsCoinBase)
                    return;
                _spends = tx.Inputs.Select(i => (i.PrevOut.Hash, i.PrevOut.N)).ToArray();
                _read = new bool[_spends.Length];
            }

            private void Count(List<(string? Address, long Sats)> rows, TxOut coin, Network network)
            {
                var address = coin.ScriptPubKey.GetDestinationAddress(network)?.ToString();
                if (_of.Length > 0)
                {
                    address = Array.Find(_of, a => SameAddress(a, address));
                    var row = rows.FindIndex(r => r.Address == address);
                    if (row >= 0)
                    {
                        rows[row] = (address, rows[row].Sats + coin.Value.Satoshi);
                        return;
                    }
                }
                rows.Add((address, coin.Value.Satoshi));
            }

            public int Rows => _spends.Length;

            /// <summary>The transactions whose coins this one spends and that were not read yet; with <paramref name="history"/>, only those in it.</summary>
            public List<uint256> Unread(DepositHistory? history = null)
            {
                lock (_facts)
                    return _spends.Where((_, i) => !_read[i]).Select(s => s.Txid).Distinct().Where(t => history == null || history.Heights.ContainsKey(t.ToString())).ToList();
            }

            /// <summary>Takes the coins <paramref name="previous"/> made. False when it is missing, is not <paramref name="txid"/>, or lacks one of them.</summary>
            public bool Read(uint256 txid, NBitcoin.Transaction? previous, Network network)
            {
                if (previous == null || previous.GetHash() != txid)
                    return false;
                lock (_facts)
                {
                    for (var i = 0; i < _spends.Length; i++)
                    {
                        if (_read[i] || _spends[i].Txid != txid) continue;
                        if (_spends[i].N >= previous.Outputs.Count) return false;
                        Count(_facts.Inputs, previous.Outputs[(int)_spends[i].N], network);
                        _read[i] = true;
                    }
                }
                return true;
            }

            /// <summary>What is known of it by now.</summary>
            public BtcTxFacts Facts(int confirmations)
            {
                lock (_facts)
                {
                    var facts = new BtcTxFacts { Confirmations = confirmations, NotExamined = _facts.NotExamined, NotRead = Unread().Select(t => DepositHistory.Short(t.ToString())).ToArray() };
                    facts.Inputs.AddRange(_facts.Inputs);
                    facts.Outputs.AddRange(_facts.Outputs);
                    return facts;
                }
            }
        }

        /// <summary>
        /// Values kept for the life of the process, up to so many rows in all, the first kept let go first: whoever names
        /// transactions does not choose how much memory they take. One let go is read again.
        /// </summary>
        private sealed class Kept<T> where T : class
        {
            /// <summary>What a value and its key take besides the rows it has, in rows.</summary>
            private const int RowsOfAny = 10;

            private readonly Dictionary<string, LinkedListNode<(string Key, T Value, int Rows)>> _values = new(StringComparer.Ordinal);
            private readonly LinkedList<(string Key, T Value, int Rows)> _order = new();
            private int _rows;

            public T? Find(string key) { lock (_order) return _values.TryGetValue(key, out var kept) ? kept.Value.Value : null; }

            /// <summary>Keeps <paramref name="value"/>, or gives the one kept already.</summary>
            public T Keep(string key, T value, int rows)
            {
                lock (_order)
                {
                    if (_values.TryGetValue(key, out var kept)) return kept.Value.Value;
                    _values[key] = _order.AddLast((key, value, rows + RowsOfAny));
                    for (_rows += rows + RowsOfAny; _rows > MostRowsKept && _order.Count > 1;)
                        Drop(_order.First!.Value.Key);
                    return value;
                }
            }

            public void Drop(string key)
            {
                lock (_order)
                {
                    if (!_values.Remove(key, out var kept)) return;
                    _order.Remove(kept);
                    _rows -= kept.Value.Rows;
                }
            }

            public int Rows { get { lock (_order) return _rows; } }
            public void Clear() { lock (_order) { _values.Clear(); _order.Clear(); _rows = 0; } }
        }

        /// <summary>
        /// The rows each of the two keeps, some 20 MB: ten for any transaction, and one for each input of one that is being
        /// read or is not deep yet. That is enough for 18,000 withdrawals of the last hour. (Tests lower it.)
        /// </summary>
        internal static int MostRowsKept = 200_000;
        internal static int RowsKeptForTests => Math.Max(_readings.Rows, _seen.Rows);

        // ── Electrum ──────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// One that is not in the vault's history, or not in a block there, is not looked up at all. Else its raw body, once, and
        /// the previous transaction of every input: those in the vault's history first, and when none of their coins was
        /// the vault's, no others. (Without a history: its confirmations from the existing resilient lookup, and only when it
        /// is deep its body and every input.) Each body is from up to <see cref="MaxServersPerLookup"/> distinct servers and
        /// checked against the txid it was asked for. Null on any gap, and when the check's allowance is used up: what was
        /// read until then is kept.
        /// </summary>
        private static async Task<BtcTxFacts?> FetchFactsAsync(string txid)
        {
            var check = _check.Value ?? new Check(LookupAllowance.OfACheck(null, null), new VaultHistory(null), null, null);
            var key = KeptAs(txid, check.Vault, check.Destination);
            var history = await check.History.GetAsync(check.Allowance).ConfigureAwait(false);
            if (ReferenceEquals(history, DepositHistory.NoAnswer))
                return null;
            var onlyPays = HashOf($"{txid}|{check.Vault}");
            int confirmations;
            if (history != null)
            {
                if (!history.Heights.TryGetValue(txid, out var height) || height < 1)
                    return new BtcTxFacts { MayHaveLeft = true };
                confirmations = Math.Max(1, (history.Tip?.Height ?? 0) - height + 1);
                if (_onlyPay.TryGetValue(onlyPays, out var spent) && !spent.Any(history.Lists))
                    return new BtcTxFacts { Confirmations = confirmations, NotRead = spent };
            }
            else
            {
                if (_seen.Find(txid) is not { } seen || (seen.Item1 < CacheAfterConfirmations && RunningTime.UtcNow - seen.Item2 >= SeenTtl))
                {
                    var lookup = await BitcoinTransactionService.GetTransactionConfirmationsResilient(txid, check.Allowance, CacheAfterConfirmations).ConfigureAwait(false);
                    if (lookup.Confirmations == null)
                        return null;
                    _seen.Drop(txid);
                    seen = _seen.Keep(txid, Tuple.Create(lookup.Confirmations.Value, RunningTime.UtcNow, lookup.EnoughBy), 0);
                }
                confirmations = seen.Item1;
                if (confirmations < CacheAfterConfirmations)
                    return new BtcTxFacts { MayHaveLeft = true };
            }

            var network = Globals.BTCNetwork ?? FrostDkgAttestation.ConsensusNetwork;
            var reading = _readings.Find(key);
            if (reading == null)
            {
                var tx = await FetchTransactionAsync(txid, network, check.Allowance).ConfigureAwait(false);
                if (tx == null)
                    return null;
                reading = new Reading(tx, network, check.Vault, check.Destination);
                reading = _readings.Keep(key, reading, reading.Rows);
            }
            if (history != null)
            {
                if (!await ReadAsync(reading.Unread(history)).ConfigureAwait(false))
                    return null;
                var facts = reading.Facts(confirmations);
                if (facts.NotRead.Length > 0 && facts.SpentFrom(check.Vault) == 0)
                {
                    _onlyPay[onlyPays] = facts.NotRead;
                    _readings.Drop(key);
                    return facts;
                }
            }
            return await ReadAsync(reading.Unread()).ConfigureAwait(false) ? reading.Facts(confirmations) : null;

            async Task<bool> ReadAsync(List<uint256> spent)
            {
                foreach (var one in spent)
                    if (!reading.Read(one, await FetchTransactionAsync(one.ToString(), network, check.Allowance).ConfigureAwait(false), network))
                        return false;
                return true;
            }
        }

        /// <summary>
        /// The transaction with this txid from the first of up to <see cref="MaxServersPerLookup"/> distinct servers that
        /// returns a body hashing to it; null otherwise. Any other body is that server's failure, and it is put aside for it. Having
        /// none is not: some servers do not send a very long one. Nor is it one of the three, or the same ones would be asked at every
        /// check and no other ever. Nothing is asked when the allowance is used up, but a look-up that was begun goes on to the
        /// next server, up to the third: a slow one that has nothing does not keep the others from being asked.
        /// </summary>
        private static async Task<NBitcoin.Transaction?> FetchTransactionAsync(string txid, Network network, LookupAllowance allowance)
        {
            if (!allowance.Another)
                return null;
            int asked = 0, withoutIt = 0;
            foreach (var server in ClientService.GetServerCandidates())
            {
                if (asked - withoutIt == MaxServersPerLookup || (asked >= MaxServersPerLookup && !allowance.Another))
                    break;
                asked++;
                var (ok, tx) = await LookupAllowance.AskAsync(allowance, server, async c =>
                {
                    var answer = await c.GetRawTx(txid);
                    if (c.LastCallAnswered && !c.LastCallSucceeded) withoutIt++;
                    if (string.IsNullOrWhiteSpace(answer?.RawTx))
                        return null;
                    var body = NBitcoin.Transaction.Parse(answer.RawTx, network);
                    return string.Equals(body.GetHash().ToString(), txid, StringComparison.OrdinalIgnoreCase) ? body
                        : throw new InvalidDataException($"a body for {txid} that hashes to {body.GetHash()}");
                }).ConfigureAwait(false);
                if (ok && tx != null)
                    return tx;
            }
            return null;
        }
    }
}
