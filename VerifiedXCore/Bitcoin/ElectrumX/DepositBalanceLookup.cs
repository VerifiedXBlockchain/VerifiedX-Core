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
        public static async Task<DepositBalanceAnswer> GetConfirmedBalanceAsync(string address, bool bypassCache = false, string? excludeServer = null)
        {
            if (string.IsNullOrEmpty(address))
                return DepositBalanceAnswer.NoAnswer();

            if (!bypassCache && _cache.TryGetValue(address, out var hit) && IsRecent(hit.AtUtc))
                return new DepositBalanceAnswer(true, hit.Btc, hit.Server, false);

            var candidates = ElectrumServerPool.GetCandidates().Where(s => s.Label != excludeServer).ToList();
            if (candidates.Count == 0)
            {
                // "No other server" only when none is configured besides the excluded one — not when they are all cooling down.
                var configured = Globals.ClientSettings?.Count(s => s.Label != excludeServer) ?? 0;
                return DepositBalanceAnswer.NoAnswer(noOtherServer: configured == 0);
            }

            var found = await ElectrumServerPool.FirstSuccessAsync(candidates, s => QueryServer(s, address));
            if (found == null)
                return DepositBalanceAnswer.NoAnswer();

            var (server, btc) = found.Value;
            Remember(address, (btc, server.Label, DateTime.UtcNow));
            return new DepositBalanceAnswer(true, btc, server.Label, false);
        }

        private static bool IsRecent(DateTime atUtc) => DateTime.UtcNow - atUtc < CacheTtl;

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

        internal static void ClearCache() => _cache.Clear();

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
