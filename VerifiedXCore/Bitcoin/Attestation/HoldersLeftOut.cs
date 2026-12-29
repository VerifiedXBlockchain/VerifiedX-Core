using System.Collections.Concurrent;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// The key holders this node leaves out of the signing it leads, and for how long (<see cref="BtcWithdrawalSigner"/>).
    ///
    /// <para><b>For what a holder did</b> (it committed and gave no share, gave one that does not verify, or a commitment that
    /// is none), it is left out of every key's signing: an hour the first time, twice as long each time it does so again, at
    /// most a day. When it has been asked again for a day and did not, it is forgotten. Kept for one transaction only, as it
    /// was, the names were gone by the time a leader with many open withdrawals came back to each.</para>
    ///
    /// <para><b>Where it says that it cannot give its share just now</b> (HTTP 503: its disk did not take the record of it, say),
    /// that once is not held against it, and the next run asks it again. A holder that says so again within a day of it, or that
    /// has failed a session otherwise lately, is left out as one that gave no share.</para>
    ///
    /// <para><b>For being slow</b> in a run that then failed, it is left out of that key's signing for an hour. It says nothing
    /// about the holder: its answer may have been slow to arrive.</para>
    ///
    /// <para>Where the rest are fewer than the key signs with, as many as are missing are asked after all, those that failed the
    /// fewest sessions first: one that fails again goes behind the others, so each has its turn and no holder that does nothing
    /// keeps the place of one that would sign. This node never leaves itself out. Kept in memory, by this node for
    /// itself: no other node hears of it, and it changes no key, no seat and no block.</para>
    /// </summary>
    internal static class HoldersLeftOut
    {
        internal static readonly TimeSpan FirstTime = TimeSpan.FromHours(1);
        internal static readonly TimeSpan AtMost = TimeSpan.FromHours(24);
        /// <summary>How long after it may be asked again a holder's count is kept.</summary>
        internal static readonly TimeSpan ForgottenAfter = TimeSpan.FromHours(24);
        internal static readonly TimeSpan SlowFor = TimeSpan.FromHours(1);

        private static readonly object Gate = new();
        /// <summary>By holder: how many times it was named, and when last.</summary>
        private static readonly Dictionary<string, (int Times, DateTime Last)> Named = new(StringComparer.Ordinal);
        /// <summary>By key and holder: how many times it was slow, each within <see cref="SlowFor"/> of the last, and when last.</summary>
        private static readonly Dictionary<(string KeyUid, string Holder), (int Times, DateTime Last)> Slow = new();

        /// <summary>By holder: when it said that it cannot give a share just now, and that was not held against it.</summary>
        private static readonly Dictionary<string, DateTime> Excused = new(StringComparer.Ordinal);

        /// <summary>Replaceable for tests.</summary>
        internal static Func<DateTime> Clock = () => DateTime.UtcNow;

        /// <summary>How long a holder named <paramref name="times"/> times is left out.</summary>
        internal static TimeSpan LeftOutFor(int times)
        {
            var span = FirstTime;
            for (var i = 1; i < times && span < AtMost; i++) span += span;
            return span < AtMost ? span : AtMost;
        }

        /// <summary>
        /// The <paramref name="holders"/> to note, of those <paramref name="reachable"/>: none when the rest are fewer than the key signs
        /// with. When that many fail at once it is likely this node's own connection, and nothing could be signed without them.
        /// </summary>
        private static HashSet<string> ToNote(IEnumerable<string> holders, IReadOnlyCollection<VBTCValidator> reachable, int minSigners, string me)
        {
            var named = holders.Where(h => h != me && reachable.Any(v => v.ValidatorAddress == h)).ToHashSet(StringComparer.Ordinal);
            return reachable.Count - named.Count < Math.Max(1, minSigners) ? new HashSet<string>() : named;
        }

        /// <summary>Holders that kept one signing session from ending; <paramref name="unavailable"/>: those of them that said they cannot give a share just now.</summary>
        internal static void Note(IEnumerable<string> holders, IReadOnlyCollection<VBTCValidator> reachable, int minSigners, string me, IReadOnlyCollection<string>? unavailable = null)
        {
            var named = ToNote(holders, reachable, minSigners, me);
            if (named.Count == 0) return;
            var now = Clock();
            lock (Gate)
            {
                Forget(now);
                foreach (var holder in named)
                {
                    if (unavailable?.Contains(holder) == true && !Named.ContainsKey(holder) && Excused.TryAdd(holder, now))
                    {
                        LogUtility.Log($"Key holder {holder} could not give a share just now: this session goes on without it, and the next run asks it again.", "HoldersLeftOut.Note");
                        continue;
                    }
                    var times = (Named.TryGetValue(holder, out var known) ? known.Times : 0) + 1;
                    Named[holder] = (times, now);
                    LogUtility.Log($"Key holder {holder} kept a signing session from ending ({times} time(s) lately): not asked to sign for {LeftOutFor(times).TotalHours:0} hour(s) while others can.", "HoldersLeftOut.Note()");
                }
            }
        }

        /// <summary>Holders of the key <paramref name="keyUid"/> that were slow, or late, in a run that failed.</summary>
        internal static void NoteSlow(string keyUid, IEnumerable<string> holders, IReadOnlyCollection<VBTCValidator> reachable, int minSigners, string me)
        {
            var slow = ToNote(holders, reachable, minSigners, me);
            if (slow.Count == 0) return;
            var now = Clock();
            lock (Gate)
            {
                Forget(now);
                foreach (var holder in slow) Slow[(keyUid, holder)] = ((Slow.TryGetValue((keyUid, holder), out var known) ? known.Times : 0) + 1, now);
            }
        }

        /// <summary>
        /// Whom to ask to sign with the key <paramref name="keyUid"/>: the reachable holders less those left out. When they are
        /// fewer than <paramref name="minSigners"/>, as many of those left out as are missing: the one that failed the fewest sessions
        /// first (named, or slow for this key), of those a slow one before a named one, and then the one that failed longest ago.
        /// Every slow one is asked beside them, and counted on only where it was picked: a session with holders to spare goes on
        /// without one that does not answer, but one that opens no session filled the place of one that would have signed.
        /// </summary>
        internal static List<VBTCValidator> ToAsk(string keyUid, List<VBTCValidator> reachable, int minSigners, string me)
        {
            var now = Clock();
            var needed = Math.Max(1, minSigners);
            lock (Gate)
            {
                bool IsNamed(string holder) => holder != me && Named.TryGetValue(holder, out var n) && now - n.Last < LeftOutFor(n.Times);
                bool IsSlow(string holder) => holder != me && Slow.TryGetValue((keyUid, holder), out var s) && now - s.Last < SlowFor;
                var leftOut = reachable.Select(v => v.ValidatorAddress).Distinct(StringComparer.Ordinal).Select(a =>
                {
                    var (n, s) = (IsNamed(a) ? Named[a] : default, IsSlow(a) ? Slow[(keyUid, a)] : default);
                    return (Holder: a, Named: n.Times > 0, Failed: n.Times + s.Times, Last: n.Last > s.Last ? n.Last : s.Last);
                }).Where(h => h.Failed > 0).ToList();
                if (leftOut.Count == 0) return reachable;
                var missing = needed - (reachable.Count - leftOut.Count);
                var back = missing <= 0 ? new HashSet<string>() : leftOut
                    .OrderBy(h => h.Failed).ThenBy(h => h.Named).ThenBy(h => h.Last).ThenBy(h => h.Holder, StringComparer.Ordinal).Take(missing)
                    .Concat(leftOut.Where(h => !h.Named)).Select(h => h.Holder).ToHashSet(StringComparer.Ordinal);
                var stillOut = leftOut.Select(h => h.Holder).Where(a => !back.Contains(a)).ToHashSet(StringComparer.Ordinal);
                return stillOut.Count == 0 ? reachable : reachable.Where(v => !stillOut.Contains(v.ValidatorAddress)).ToList();
            }
        }

        private static void Forget(DateTime now)
        {
            foreach (var (holder, n) in Named.ToList())
                if (now - n.Last >= LeftOutFor(n.Times) + ForgottenAfter) Named.Remove(holder);
            foreach (var (key, s) in Slow.ToList())
                if (now - s.Last >= SlowFor) Slow.Remove(key);
            foreach (var (holder, at) in Excused.ToList())
                if (now - at >= ForgottenAfter) Excused.Remove(holder);
        }

        /// <summary>Tests only.</summary>
        internal static void Clear() { lock (Gate) { Named.Clear(); Slow.Clear(); Excused.Clear(); } }
    }
}
