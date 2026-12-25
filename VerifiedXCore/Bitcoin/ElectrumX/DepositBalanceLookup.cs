using System.Collections.Concurrent;
using NBitcoin;

namespace VerifiedXCore.Bitcoin.ElectrumX
{
    /// <summary>A deposit address's confirmed BTC balance, or the fact that no server answered.</summary>
    public readonly record struct DepositBalanceAnswer(bool Answered, decimal ConfirmedBtc, string? Server, bool NoOtherServer)
    {
        public static DepositBalanceAnswer NoAnswer(bool noOtherServer = false) => new(false, 0M, null, noOtherServer);
    }

    /// <summary>
    /// The transactions of one address, those that pay it and those that spend its coins, as one server has them: the txid (lower
    /// case) with the height of its block, 0 or less while it is in none.
    /// </summary>
    public sealed record DepositHistory(string Server, DateTime AtUtc, int? TipHeight, IReadOnlyDictionary<string, int> Heights)
    {
        /// <summary>Of a text that is no address on this network: nothing can pay it.</summary>
        public static readonly DepositHistory None = new(string.Empty, DateTime.MinValue, null, new Dictionary<string, int>());
    }

    /// <summary>
    /// Confirmed balance of one Bitcoin address, as used by the vBTC owner-balance checks and displays. A failed
    /// lookup is reported as such, never as a zero balance. Answers are remembered for <see cref="CacheTtl"/> per
    /// address, so relaying and block building do not re-ask for every transaction on the same vault.
    /// </summary>
    public static class DepositBalanceLookup
    {
        public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

        /// <summary>Bound on the best server's attempt, and again on the fan-out to the others.</summary>
        public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);

        /// <summary>The most addresses whose answers are remembered; past it the oldest answers are let go first. (Tests lower it.)</summary>
        internal static int MaxRememberedAddresses = 20_000;

        private static readonly ConcurrentDictionary<string, (decimal Btc, string Server, DateTime AtUtc)> _cache = new();
        private static readonly object _rememberLock = new();

        /// <summary>
        /// How one server is asked for a balance (Ok, BTC). Tests replace it; production asks Electrum through
        /// <see cref="ElectrumServerPool.AttemptAsync"/>, which also records the server's health.
        /// </summary>
        internal static Func<ClientSettings, string, Task<(bool Ok, decimal Btc)>> QueryServer = QueryElectrumAsync;

        /// <param name="address">The Bitcoin address.</param>
        /// <param name="bypassCache">Ask the network even when a recent answer is remembered.</param>
        /// <param name="excludeServer">Label of a server not to ask (the one whose answer is being double-checked).</param>
        /// <param name="after">The balance is to go with this history: from the same server, and asked for after it.</param>
        public static async Task<DepositBalanceAnswer> GetConfirmedBalanceAsync(string address, bool bypassCache = false, string? excludeServer = null, DepositHistory? after = null)
        {
            if (string.IsNullOrEmpty(address))
                return DepositBalanceAnswer.NoAnswer();

            if (!bypassCache && _cache.TryGetValue(address, out var hit) && DateTime.UtcNow - hit.AtUtc < CacheTtl
                && (after == null || (hit.Server == after.Server && hit.AtUtc >= after.AtUtc)))
                return new DepositBalanceAnswer(true, hit.Btc, hit.Server, false);

            var candidates = ElectrumServerPool.GetCandidates().Where(s => after == null ? s.Label != excludeServer : s.Label == after.Server).ToList();
            if (candidates.Count == 0)
                return DepositBalanceAnswer.NoAnswer(noOtherServer: NoneBesides(excludeServer));

            var askedAt = DateTime.UtcNow;
            var found = await ElectrumServerPool.FirstSuccessAsync(candidates, s => QueryServer(s, address));
            if (found == null)
                return DepositBalanceAnswer.NoAnswer();

            var (server, btc) = found.Value;
            Remember(address, (btc, server.Label, askedAt));
            return new DepositBalanceAnswer(true, btc, server.Label, false);
        }

        /// <summary>No server is configured besides <paramref name="excludeServer"/>. (Not when they are all cooling down.)</summary>
        internal static bool NoneBesides(string? excludeServer) => (Globals.ClientSettings?.Count(s => s.Label != excludeServer) ?? 0) == 0;

        /// <summary>The transactions the remembered histories have in all. (Tests lower it.)</summary>
        internal static int MostHistoryRows = 100_000;
        private static readonly Dictionary<string, DepositHistory> _histories = new();

        /// <summary>
        /// The transactions of an address from the best server that gives them, remembered as long as a balance is. Null when none does:
        /// a server gives no history that is longer than it allows (500 transactions with some, 10,000 or more with most).
        /// </summary>
        /// <param name="exclude">Labels of servers not to ask.</param>
        public static async Task<DepositHistory?> GetHistoryAsync(string? address, bool bypassCache = false, params string[] exclude)
        {
            if (string.IsNullOrEmpty(address) || !IsBitcoinAddress(address))
                return DepositHistory.None;

            var candidates = ElectrumServerPool.GetCandidates().Where(s => !exclude.Contains(s.Label)).ToList();
            if (!bypassCache)
                lock (_histories)
                    if (_histories.TryGetValue(address, out var kept) && DateTime.UtcNow - kept.AtUtc < CacheTtl && candidates.Any(s => s.Label == kept.Server))
                        return kept;

            var destination = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(address, Globals.BTCNetwork);
            var found = await ElectrumServerPool.FirstSuccessAsync(candidates, s => ElectrumServerPool.AttemptAsync(s, c => c.GetHistory(destination)));
            if (found == null)
                return null;

            var heights = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var tx in found.Value.Value)
            {
                // One mined a moment ago can be listed twice, in its block and still as waiting: it is in the block.
                if (tx?.TxHash?.ToLowerInvariant() is { } txid)
                    heights[txid] = Math.Max(tx.Height, heights.GetValueOrDefault(txid, int.MinValue));
            }
            var history = new DepositHistory(found.Value.Server.Label, DateTime.UtcNow, found.Value.Server.TipHeight, heights);
            lock (_histories)
            {
                foreach (var old in _histories.Where(h => history.AtUtc - h.Value.AtUtc >= CacheTtl).Select(h => h.Key).ToList())
                    _histories.Remove(old);
                if (_histories.Sum(h => h.Value.Heights.Count) + heights.Count > MostHistoryRows)
                    _histories.Clear();
                _histories[address] = history;
            }
            return history;
        }

        /// <summary>
        /// Remembers an answer for a Bitcoin address on this network only. A deposit address comes from a contract's code,
        /// which can give any text; one that is not an address holds nothing and is answered at once without a server, so
        /// it is never remembered. Writes are one per server answer, so they are taken one at a time: the count, the
        /// letting go of the oldest and the new answer are one step, and the table never holds more than its limit.
        /// </summary>
        private static void Remember(string address, (decimal Btc, string Server, DateTime AtUtc) answer)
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
            lock (_histories) _histories.Clear();
        }

        private static Task<(bool Ok, decimal Btc)> QueryElectrumAsync(ClientSettings server, string address)
        {
            BitcoinAddress destination;
            try
            {
                destination = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(address, Globals.BTCNetwork);
            }
            catch
            {
                return Task.FromResult((true, 0M)); // not an address on this network: it holds nothing, no server needed
            }

            return ElectrumServerPool.AttemptAsync(server,
                async c => (await c.GetBalance(destination)).Confirmed / 100_000_000M,
                AttemptTimeout);
        }
    }
}
