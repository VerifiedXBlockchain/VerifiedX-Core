using System.Collections.Concurrent;
using System.Globalization;
using NBitcoin;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.ElectrumX
{
    /// <summary>The last block a server said: its height, and by its header its hash and that of the block before it (null when it gave none).</summary>
    public readonly record struct LastBlock(int Height, string? Hash = null, string? Before = null)
    {
        internal static LastBlock? Of(Results.BlockchainHeadersSubscribeResult? said) => said == null ? null
            : Attestation.BtcHeader.TryParse(said.BlockHeader, out var header) ? new(said.Height, header!.Hash, header.PrevHash) : new(said.Height);

        /// <summary>The hash of the block that server has at a height, when it is one of its last two.</summary>
        public string? At(int height) => height == Height ? Hash : height == Height - 1 ? Before : null;

        /// <summary>Whether both servers name the same block at this height or a later one: all blocks up to it are the same too.</summary>
        public bool Shares(LastBlock other, int height) => (Height >= height && Hash is { } last && other.At(Height) == last) || (Height > height && Before is { } before && other.At(Height - 1) == before);
    }

    /// <summary>
    /// A deposit address's confirmed BTC balance, with when its server was asked for it (<see cref="RunningTime"/>) and the last block that server had then (null when it
    /// did not say), or the fact that no server answered.
    /// </summary>
    public readonly record struct DepositBalanceAnswer(bool Answered, decimal ConfirmedBtc, string? Server, bool NoOtherServer, DateTime AtUtc = default, LastBlock? Tip = null)
    {
        public static DepositBalanceAnswer NoAnswer(bool noOtherServer = false) => new(false, 0M, null, noOtherServer);
    }

    /// <summary>
    /// Which balances of a server are without the withdrawals that count as gone from a vault: those asked for after a time, of a machine that had the withdrawals' blocks. The
    /// server's name does not say which machine it was: it can stand for several, and one can be put back to an earlier state.
    /// When Bitcoin forks, two can have different blocks at one height, for a block or two. A machine whose last block is that near to the latest block with one of the withdrawals can be
    /// on the other branch, and so can who showed the withdrawals (<paramref name="Shown"/>, null when it was no history). Then both have to name the same block, that one or a later one.
    /// </summary>
    public readonly record struct BalancesFrom(DateTime AtUtc, int Height, LastBlock? Shown = null)
    {
        /// <summary>The most blocks of a branch that is given up. A machine on a longer one is not told from the others.</summary>
        private const int LongestFork = 2;

        public bool Has(DateTime askedAtUtc, LastBlock? tip) => askedAtUtc >= AtUtc && (tip?.Height ?? 0) >= Height && (Height == 0 || HasTheSameBlock(tip!.Value));

        private bool HasTheSameBlock(LastBlock last)
        {
            if (last.Height >= Height + LongestFork && (Shown?.Height ?? int.MaxValue) >= Height + LongestFork) return true;
            return Shown is { } shown && (shown.Hash == null || last.Hash == null || shown.Shares(last, Height)); // (one that gives no header goes by the height)
        }
    }

    /// <summary>
    /// The transactions of one address, those that pay it and those that spend its coins, as one server has them: the txid (lower
    /// case) with the height of its block, 0 or less while it is in none. With the last block it said right after, over the same connection, and <paramref name="PutBacks"/>, how often servers had said their last block when it was
    /// asked for (<see cref="CompletedWithdrawalConfirmation.PutBackSince"/>).
    /// </summary>
    public sealed record DepositHistory(string Server, DateTime AtUtc, LastBlock? Tip, IReadOnlyDictionary<string, int> Heights, long PutBacks = 0)
    {
        /// <summary>Of a text that is no address on this network: nothing can pay it.</summary>
        public static readonly DepositHistory None = new(string.Empty, DateTime.MinValue, null, new Dictionary<string, int>());
        /// <summary>Not every server was asked, and none of those that were gave one: it is not known whether one does.</summary>
        public static readonly DepositHistory NoAnswer = new(string.Empty, DateTime.MinValue, null, new Dictionary<string, int>());

        private int? _highest;
        /// <summary>The latest block that has one of them; 0 when none does.</summary>
        public int Highest => _highest ??= Heights.Values.Append(0).Max();

        private HashSet<ulong>? _short;

        /// <summary>Whether a transaction with this <see cref="Short"/> txid is in it.</summary>
        public bool Lists(ulong txid) => (_short ??= Heights.Keys.Select(Short).ToHashSet()).Contains(txid);

        /// <summary>The first eight bytes of a txid, enough to tell the transactions of one address apart. 0 for a text that is none.</summary>
        public static ulong Short(string txid) => txid.Length == 64 && ulong.TryParse(txid.AsSpan(0, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var first) ? first : 0;
    }

    /// <summary>
    /// Confirmed balance of one Bitcoin address, as used by the vBTC owner-balance checks and displays. A failed
    /// lookup is reported as such, never as a zero balance. Answers are remembered for <see cref="CacheTtl"/> per
    /// address, so relaying and block building do not re-ask for every transaction on the same vault.
    /// </summary>
    public static class DepositBalanceLookup
    {
        public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

        /// <summary>Bound on each answer of a server, its last block's and the balance's: twice this on the best server's attempt, and again on the fan-out to the others.</summary>
        public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);

        /// <summary>The most addresses whose answers are remembered; past it the oldest answers are let go first. (Tests lower it.)</summary>
        internal static int MaxRememberedAddresses = 20_000;

        private static readonly ConcurrentDictionary<string, (decimal Btc, string Server, DateTime AtUtc, LastBlock? Tip)> _cache = new();
        private static readonly object _rememberLock = new();

        /// <summary>
        /// How one server is asked for a balance (Ok, BTC and its last block). Tests replace it; production asks Electrum through
        /// <see cref="ElectrumServerPool.AttemptAsync"/>, which also records the server's health.
        /// </summary>
        internal static Func<ClientSettings, string, Task<(bool Ok, (decimal Btc, LastBlock? Tip) Value)>> QueryServer = QueryElectrumAsync;

        /// <param name="address">The Bitcoin address.</param>
        /// <param name="bypassCache">Ask the network even when a recent answer is remembered.</param>
        /// <param name="excludeServer">Label of a server not to ask (the one whose answer is being double-checked).</param>
        /// <param name="of">The balance has to be of one of these servers, by label, and one of these balances of it. Null: any.</param>
        /// <param name="allowance">What the question counts in. When it is used up nobody is asked.</param>
        public static async Task<DepositBalanceAnswer> GetConfirmedBalanceAsync(string address, bool bypassCache = false, string? excludeServer = null, IReadOnlyDictionary<string, BalancesFrom>? of = null,
            LookupAllowance? allowance = null)
        {
            if (string.IsNullOrEmpty(address))
                return DepositBalanceAnswer.NoAnswer();

            if (!bypassCache && _cache.TryGetValue(address, out var hit) && IsRecent(hit.AtUtc)
                && (of == null || (of.TryGetValue(hit.Server, out var from) && from.Has(hit.AtUtc, hit.Tip))))
                return new DepositBalanceAnswer(true, hit.Btc, hit.Server, false, hit.AtUtc, hit.Tip);

            var candidates = ElectrumServerPool.GetCandidates().Where(s => of == null ? s.Label != excludeServer : of.ContainsKey(s.Label)).ToList();
            if (candidates.Count == 0)
                return DepositBalanceAnswer.NoAnswer(noOtherServer: NoneBesides(excludeServer));

            if (allowance is { Another: false })
                return DepositBalanceAnswer.NoAnswer();

            var (askedAt, began) = (RunningTime.UtcNow, Environment.TickCount64);
            var found = await ElectrumServerPool.FirstSuccessAsync(candidates, async s =>
            {
                var answer = await QueryServer(s, address);
                if (!answer.Ok || of == null || of[s.Label].Has(askedAt, answer.Value.Tip)) return answer;
                // Another machine of that name, or put back since. What was found in the blocks it does not have is not taken for it again.
                if (answer.Value.Tip is { } last)
                {
                    CompletedWithdrawalConfirmation.SaidLastBlock(s.Label, last.Height);
                    // It is not behind, but has other blocks than the history, or too many since: the next look asks for that anew.
                    if (last.Height >= of[s.Label].Height) ForgetHistory(address, s.Label);
                }
                return (false, default);
            });
            allowance?.TookABalance(Environment.TickCount64 - began);
            if (found == null)
                return DepositBalanceAnswer.NoAnswer();

            var (server, (btc, tip)) = found.Value;
            if (excludeServer == null) // a second opinion does not take the place of the first: that one goes with the remembered history
                Remember(address, (btc, server.Label, askedAt, tip));
            return new DepositBalanceAnswer(true, btc, server.Label, false, askedAt, tip);
        }

        private static bool IsRecent(DateTime atUtc) => RunningTime.UtcNow - atUtc < CacheTtl;

        /// <summary>
        /// How many addresses <see cref="AskAheadAsync"/> asks for at once, and how many of its calls beside each caller's first are open on
        /// this node together: each has a connection of its own to the same server, and servers take a dozen or so from one address.
        /// </summary>
        internal const int AtOnce = 6;
        internal const int MoreAtOnce = 5;
        private static int _moreOpen;

        /// <summary>
        /// Asks for the balances of several addresses, some at once, for who then looks them up one after the other: the answers are
        /// remembered by then. One is asked first, and none after one that got no answer, so that servers that are away are waited for once.
        /// However many callers there are, each has one call open at least. False when one got no answer.
        /// </summary>
        public static async Task<bool> AskAheadAsync(IEnumerable<string> addresses)
        {
            var left = new ConcurrentQueue<string>(addresses.Distinct().Where(a => !(_cache.TryGetValue(a, out var hit) && IsRecent(hit.AtUtc)) && IsBitcoinAddress(a)));
            if (left.Count < 2) return true;
            var answered = true;
            if (!await AskNext()) return false;
            ElectrumServerPool.FailuresTellNothing.Value = true; // (for the calls from here on: it ends with this method)
            var asking = new List<Task> { AskOn() };
            while (asking.Count < Math.Min(AtOnce, left.Count + 1) && MayOpenOneMore()) asking.Add(AskOnAsOneMore());
            await Task.WhenAll(asking);
            return answered;

            async Task<bool> AskNext()
            {
                if (!left.TryDequeue(out var address)) return false;
                try { if ((await GetConfirmedBalanceAsync(address)).Answered) return true; }
                catch (Exception) { } // whoever looks it up is told
                left.Clear();
                return answered = false;
            }

            async Task AskOn() { while (await AskNext()) { } }

            async Task AskOnAsOneMore()
            {
                try { await AskOn(); }
                finally { Interlocked.Decrement(ref _moreOpen); }
            }

            static bool MayOpenOneMore()
            {
                if (Interlocked.Increment(ref _moreOpen) <= MoreAtOnce) return true;
                Interlocked.Decrement(ref _moreOpen);
                return false;
            }
        }

        /// <summary>No server is configured besides <paramref name="excludeServer"/>. (Not when they are all cooling down.)</summary>
        internal static bool NoneBesides(string? excludeServer) => (Globals.ClientSettings?.Count(s => s.Label != excludeServer) ?? 0) == 0;

        /// <summary>The transactions the remembered histories have in all. (Tests lower it.)</summary>
        internal static int MostHistoryRows = 100_000;
        /// <summary>What a history counts as besides its transactions: one without any takes room too. So no more than a thousand are remembered.</summary>
        private const int RowsOfAnyHistory = 100;
        private static readonly Dictionary<string, DepositHistory> _histories = new();
        internal static int HistoriesForTests { get { lock (_histories) return _histories.Count; } }

        /// <summary>
        /// How long a server that refused an address's history, or did not answer, is not asked for it again. Either can take as long as a pass
        /// may wait, and a pass that begins with one each time would never get to what is asked without a history. And some servers hang on
        /// a very long one: asked each time, they would be put aside for all vaults because of one.
        /// </summary>
        private static readonly TimeSpan RefusedTtl = TimeSpan.FromMinutes(10);
        private const int MostRefusals = 1_000;
        /// <summary>So many servers that do not answer make a look-up end. The next begins with others.</summary>
        private const int MostSilent = 3;
        private static readonly Dictionary<(string Address, string Server), DateTime> _refused = new();

        /// <summary>
        /// The transactions of an address from the best server that gives them, remembered as long as a balance is. Null when none does:
        /// a server gives no history that is longer than it allows (500 transactions with some, 10,000 or more with most). One is asked
        /// after the other: a history can be long, and of several at once all but the first would be read for nothing. A second
        /// opinion (asked for anew, without a server) is not remembered, and one of a server that was put back to an earlier state since it was asked is not taken again.
        /// </summary>
        /// <param name="allowance">What each question counts in. When it is used up nobody else is asked: <see cref="DepositHistory.NoAnswer"/>.</param>
        /// <param name="exclude">Labels of servers not to ask.</param>
        public static async Task<DepositHistory?> GetHistoryAsync(string? address, bool bypassCache = false, LookupAllowance? allowance = null, params string[] exclude)
        {
            if (string.IsNullOrEmpty(address) || !IsBitcoinAddress(address))
                return DepositHistory.None;

            var candidates = ElectrumServerPool.GetCandidates().Where(s => !exclude.Contains(s.Label)).ToList();
            if (!bypassCache)
                lock (_histories)
                    if (_histories.TryGetValue(address, out var kept) && IsRecent(kept.AtUtc) && candidates.Any(s => s.Label == kept.Server)
                        && !CompletedWithdrawalConfirmation.PutBackSince(kept.Server, kept.PutBacks, kept.Highest))
                        return kept;

            lock (_histories)
                candidates.RemoveAll(s => _refused.TryGetValue((address, s.Label), out var at) && RunningTime.UtcNow - at < RefusedTtl);
            var destination = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(address, Globals.BTCNetwork);
            var silent = 0;
            foreach (var server in candidates)
            {
                if (silent == MostSilent || allowance is { Another: false })
                    return DepositHistory.NoAnswer;
                var (bytes, heard, gave, from, putBacks) = (0, false, false, Environment.TickCount64, CompletedWithdrawalConfirmation.PutBacks);
                LastBlock? tip = null;
                var (ok, rows) = await ElectrumServerPool.AttemptAsync(server, async c =>
                {
                    c.OneConnection = true;
                    List<Results.BlockchainScripthashGetHistoryResult> given;
                    try { given = await c.GetHistory(destination); }
                    finally { (bytes, heard) = (c.LastAnswerBytes, c.LastCallAnswered || c.LastAnswerBytes > Client.MaxResponseSize); }
                    if (!(gave = c.LastCallSucceeded)) return given;
                    c.RequestTimeout = AttemptTimeout;
                    tip = LastBlock.Of(await c.GetTip());
                    heard = c.LastCallAnswered;
                    return given;
                });
                allowance?.TookAHistory(bytes, Environment.TickCount64 - from);
                if (ok)
                    return Keep(address, server, rows, tip, putBacks, remember: !bypassCache || exclude.Length == 0);
                if (!gave) Refused(address, server.Label); // (one that failed at its last block alone is asked again)
                if (!heard) silent++; // it did not say no, nor begin one that is longer than is read here
            }
            return null;
        }

        private static DepositHistory Keep(string address, ClientSettings server, List<Results.BlockchainScripthashGetHistoryResult> rows, LastBlock? tip, long putBacks, bool remember)
        {
            var heights = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var tx in rows)
            {
                // One mined a moment ago can be listed twice, in its block and still as waiting: it is in the block.
                if (tx?.TxHash?.ToLowerInvariant() is { } txid)
                    heights[txid] = Math.Max(tx.Height, heights.GetValueOrDefault(txid, int.MinValue));
            }
            var history = new DepositHistory(server.Label, RunningTime.UtcNow, tip, heights, putBacks);
            if (!remember)
                return history;
            lock (_histories)
            {
                foreach (var old in _histories.Where(h => history.AtUtc - h.Value.AtUtc >= CacheTtl).Select(h => h.Key).ToList())
                    _histories.Remove(old);
                if (_histories.Sum(h => h.Value.Heights.Count + RowsOfAnyHistory) + heights.Count + RowsOfAnyHistory > MostHistoryRows)
                    _histories.Clear();
                _histories[address] = history;
            }
            return history;
        }

        private static void ForgetHistory(string address, string server)
        {
            lock (_histories)
                if (_histories.TryGetValue(address, out var kept) && kept.Server == server)
                    _histories.Remove(address);
        }

        private static void Refused(string address, string server)
        {
            lock (_histories)
            {
                foreach (var old in _refused.Where(r => RunningTime.UtcNow - r.Value >= RefusedTtl).Select(r => r.Key).ToList())
                    _refused.Remove(old);
                if (_refused.Count >= MostRefusals)
                    _refused.Clear();
                _refused[(address, server)] = RunningTime.UtcNow;
            }
        }

        /// <summary>
        /// How long a server's balance of a vault must have been the same, up to its history, for the two to go together. A server can be some seconds
        /// behind with its histories: some give one again that they gave before a block. (Tests lower it.)
        /// </summary>
        internal static TimeSpan SteadyFor = TimeSpan.FromMinutes(1);
        /// <summary>A balance that was not seen for so long begins anew.</summary>
        private static readonly TimeSpan SteadyTtl = TimeSpan.FromMinutes(10);
        private const int MostSteady = 1_000;
        private static readonly Dictionary<(string Address, string Server), (decimal Btc, DateTime SinceUtc, DateTime LastUtc)> _steady = new();

        /// <summary>
        /// Whether what <paramref name="history"/> has in no block was in none either when the same server gave <paramref name="balance"/> after it. A block can
        /// come between the two, but it changes the balance: one that is the same since well before the history is from before such a
        /// block. Each call remembers the balance for the next.
        /// </summary>
        internal static bool IsSteady(string address, DepositBalanceAnswer balance, DepositHistory history)
        {
            var now = RunningTime.UtcNow;
            lock (_histories)
            {
                foreach (var old in _steady.Where(s => now - s.Value.LastUtc >= SteadyTtl).Select(s => s.Key).ToList())
                    _steady.Remove(old);
                var key = (address, balance.Server ?? string.Empty);
                var since = _steady.TryGetValue(key, out var last) && last.Btc == balance.ConfirmedBtc ? last.SinceUtc : now;
                if (_steady.Count >= MostSteady && !_steady.ContainsKey(key))
                    _steady.Clear();
                _steady[key] = (balance.ConfirmedBtc, since, now);
                return since <= history.AtUtc - SteadyFor;
            }
        }

        internal static void ForgetSteadyForTests() { lock (_histories) _steady.Clear(); }
        internal static int SteadyForTests { get { lock (_histories) return _steady.Count; } }

        /// <summary>
        /// Remembers an answer for a Bitcoin address on this network only. A deposit address comes from a contract's code,
        /// which can give any text; one that is not an address holds nothing and is answered at once without a server, so
        /// it is never remembered. Writes are one per server answer, so they are taken one at a time: the count, the
        /// letting go of the oldest and the new answer are one step, and the table never holds more than its limit.
        /// </summary>
        private static void Remember(string address, (decimal Btc, string Server, DateTime AtUtc, LastBlock? Tip) answer)
        {
            if (!IsBitcoinAddress(address))
                return;
            lock (_rememberLock)
            {
                if (!_cache.ContainsKey(address) && _cache.Count >= MaxRememberedAddresses)
                {
                    // A quarter at a time, so a full table is not sorted again for every new address.
                    var drop = Math.Max(_cache.Count - MaxRememberedAddresses + 1, MaxRememberedAddresses / 4);
                    foreach (var oldest in _cache.OrderBy(e => e.Value.AtUtc).Take(drop).Select(e => e.Key).ToList())
                        _cache.TryRemove(oldest, out _);
                }
                _cache[address] = answer;
            }
        }

        private static bool IsBitcoinAddress(string text)
        {
            try
            {
                VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(text, Globals.BTCNetwork);
                return true;
            }
            catch (Exception) { return false; } // refused as QueryElectrumAsync refuses it: not an address on this network
        }

        internal static int RememberedCount => _cache.Count;

        /// <summary>The last answer for this address, however old, for display when no server answers now.</summary>
        public static decimal? LastKnownBalance(string address)
        {
            return _cache.TryGetValue(address, out var hit) ? hit.Btc : null;
        }

        internal static void ClearCache()
        {
            _cache.Clear();
            lock (_histories) { _histories.Clear(); _refused.Clear(); }
        }

        /// <summary>The server is asked for its last block and then, over the same connection, for the balance: that is of a machine that had the block.</summary>
        private static Task<(bool Ok, (decimal Btc, LastBlock? Tip) Value)> QueryElectrumAsync(ClientSettings server, string address)
        {
            BitcoinAddress destination;
            try
            {
                destination = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(address, Globals.BTCNetwork);
            }
            catch
            {
                return Task.FromResult((true, (0M, (LastBlock?)null))); // not an address on this network: it holds nothing, no server needed
            }

            return ElectrumServerPool.AttemptAsync(server, async c =>
            {
                (c.OneConnection, c.ConnectTimeout, c.RequestTimeout) = (true, AttemptTimeout, AttemptTimeout);
                var tip = LastBlock.Of(await c.GetTip());
                if (!c.LastCallAnswered) return default;
                return ((await c.GetBalance(destination)).Confirmed / 100_000_000M, tip);
            }, 2 * AttemptTimeout);
        }
    }
}
