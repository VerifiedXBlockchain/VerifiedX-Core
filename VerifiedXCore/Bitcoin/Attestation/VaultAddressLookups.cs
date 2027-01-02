using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Which transactions Bitcoin servers list for the addresses of watched vaults, for showing what waits for a report
    /// (<see cref="BtcReportDelay"/>). For display alone: a vault's Bitcoin is what the chain records. Whoever asks gets what
    /// is kept and never waits: an address not looked up lately is queued, and looked up in the background, one after the other.
    /// </summary>
    internal static class VaultAddressLookups
    {
        /// <summary>
        /// An address's transactions in blocks above <paramref name="Above"/>, the last reported one, and through block <paramref name="Through"/>, the last that could be
        /// reported, when a server was asked (<paramref name="AtUtc"/>, <see cref="RunningTime"/>), the earliest first. Paid: it gave the address a coin that is still there.
        /// </summary>
        internal sealed record Listed(DateTime AtUtc, long Above, long Through, IReadOnlyList<(int Height, string Txid, bool Paid)> Transactions);
        /// <summary>A server's answer: its last block, the block of each transaction of the address, and those that gave it a coin still there (null: not asked, or not told).</summary>
        internal sealed record Heard(long Tip, IReadOnlyDictionary<string, int> Heights, IReadOnlySet<string>? Paid);

        private sealed class Entry
        {
            public Listed? Last;
            /// <summary>The last look-up got no answer.</summary>
            public bool Failed;
            public bool Queued;
            public DateTime NextUtc, UsedUtc;
            public long Above;
        }

        /// <summary>About a Bitcoin block: what counts is far older (<see cref="BtcReportDelay.LateBlocks"/>).</summary>
        internal static TimeSpan AskAgainAfter = TimeSpan.FromMinutes(10); // (tests lower it)
        private static readonly TimeSpan TryAgainAfter = TimeSpan.FromMinutes(2);
        /// <summary>From one look-up to the next: whoever asks for many addresses in turn does not have the node ask its servers without end. (Tests lower it.)</summary>
        internal static TimeSpan Pace = TimeSpan.FromSeconds(1);
        /// <summary>The addresses kept, those not asked for the longest let go first, and the transactions of each, the earliest. (Tests lower the first.)</summary>
        internal static int MostAddresses = 500;
        internal const int MostOfAnAddress = 100;

        private static readonly Dictionary<string, Entry> _kept = new(StringComparer.Ordinal);
        private static readonly Queue<string> _queue = new();
        private static bool _asking;
        private static DateTime _nextAsk; // of the one worker alone

        /// <summary>How an address is asked for; the second is the last reported block. Null when no server answers. Tests replace it.</summary>
        internal static Func<string, long, Task<Heard?>> Ask = FromServers;

        /// <summary>
        /// What is kept of an address's transactions above Bitcoin block <paramref name="above"/>; null until a server has answered. <paramref name="failed"/>: the
        /// last look-up got no answer.
        /// </summary>
        public static Listed? Of(string address, long above, out bool failed)
        {
            var start = false;
            Listed? last;
            lock (_kept)
            {
                var now = RunningTime.UtcNow;
                if (!_kept.TryGetValue(address, out var entry))
                {
                    if (_kept.Count >= MostAddresses && !LetOneGo())
                    {
                        failed = false;
                        return null; // so many wait to be looked up: this one is queued when it is asked for again
                    }
                    _kept[address] = entry = new Entry();
                }
                entry.UsedUtc = now;
                entry.Above = above;
                // Made again now: a list made above a later block, when the reports went back (a Bitcoin reorganisation took some away), for it lacks what those covered; and one
                // with as many transactions as are kept, once all of them are reported, for it lacks the ones after them.
                if (entry.Last is { } made && (above < made.Above || made.Transactions.Count >= MostOfAnAddress && above >= made.Transactions[^1].Height))
                    (entry.Last, entry.Failed, entry.NextUtc) = (null, false, default);
                if (!entry.Queued && now >= entry.NextUtc)
                {
                    entry.Queued = true;
                    _queue.Enqueue(address);
                    start = !_asking;
                    _asking = true;
                }
                (last, failed) = (entry.Last, entry.Failed);
            }
            if (start) _ = Task.Run(AskAll);
            return last;
        }

        /// <summary>The earliest block above <paramref name="above"/> with a transaction of any address looked up within the time given; null when there is none.</summary>
        public static long? EarliestAbove(long above, TimeSpan within)
        {
            lock (_kept)
            {
                long? earliest = null;
                foreach (var entry in _kept.Values)
                {
                    if (entry.Last == null || RunningTime.UtcNow - entry.Last.AtUtc > within) continue;
                    foreach (var (height, _, _) in entry.Last.Transactions)
                    {
                        if (height <= above) continue;
                        if (earliest == null || height < earliest) earliest = height;
                        break;
                    }
                }
                return earliest;
            }
        }

        private static bool LetOneGo()
        {
            var oldest = _kept.Where(e => !e.Value.Queued).OrderBy(e => e.Value.UsedUtc).Select(e => e.Key).FirstOrDefault();
            return oldest != null && _kept.Remove(oldest);
        }

        private static async Task AskAll()
        {
            ElectrumServerPool.FailuresTellNothing.Value = true; // for showing alone: a server is not put aside for it
            while (true)
            {
                string? address;
                long above;
                lock (_kept)
                {
                    if (!_queue.TryDequeue(out address))
                    {
                        _asking = false;
                        return;
                    }
                    above = _kept.TryGetValue(address, out var entry) ? entry.Above : long.MaxValue;
                }
                var early = _nextAsk - RunningTime.UtcNow;
                if (early > TimeSpan.Zero) await Task.Delay(early).ConfigureAwait(false);
                Heard? heard = null;
                var asked = RunningTime.UtcNow;
                _nextAsk = asked + Pace;
                try { heard = await Ask(address, above).ConfigureAwait(false); }
                catch (Exception ex) { ErrorLogUtility.LogError($"The Bitcoin transactions of {address} could not be looked up: {ex.Message}", "VaultAddressLookups.AskAll()"); }
                Keep(address, asked, above, heard);
            }
        }

        private static async Task<Heard?> FromServers(string address, long above)
        {
            var history = await DepositBalanceLookup.GetHistoryAsync(address, allowance: LookupAllowance.OfAnAddress()).ConfigureAwait(false);
            if (history?.Tip is not { } tip) return null;
            HashSet<string>? paid = null;
            // Only where something waits: which of it are coins of the address, and not payments out of it.
            if (history.Heights.Values.Any(h => h > above) && ElectrumServerPool.GetCandidates().FirstOrDefault(s => s.Label == history.Server) is { } server)
            {
                var destination = BoundedDecode.BitcoinAddress(address, Globals.BTCNetwork);
                var (ok, coins) = await ElectrumServerPool.AttemptAsync(server, c => c.GetListUnspent(destination)).ConfigureAwait(false);
                if (ok) paid = coins.Where(c => c.Value > 0 && c.TxHash != null).Select(c => c.TxHash.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
            }
            return new Heard(tip.Height, history.Heights, paid);
        }

        private static void Keep(string address, DateTime askedUtc, long above, Heard? history)
        {
            lock (_kept)
            {
                if (!_kept.TryGetValue(address, out var entry)) return;
                entry.Queued = false;
                entry.Failed = history == null;
                entry.NextUtc = RunningTime.UtcNow + (history == null ? TryAgainAfter : AskAgainAfter);
                if (history == null) return;
                var through = history.Tip - BtcAttestRules.Depth;
                entry.Last = new Listed(askedUtc, above, through, history.Heights.Where(t => t.Value > above && t.Value <= through)
                    .OrderBy(t => t.Value).ThenBy(t => t.Key, StringComparer.Ordinal).Take(MostOfAnAddress)
                    .Select(t => (t.Value, t.Key, history.Paid?.Contains(t.Key) == true)).ToArray());
            }
        }

        internal static void ForgetForTests()
        {
            lock (_kept)
            {
                _kept.Clear();
                _queue.Clear();
            }
        }

        /// <summary>Tests only: whether no look-up is queued or under way.</summary>
        internal static bool IdleForTests { get { lock (_kept) return !_asking; } }
    }
}
