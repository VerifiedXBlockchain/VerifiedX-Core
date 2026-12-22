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
    /// <para><b>For being slow</b> in a run that then failed, it is left out of that key's signing for an hour. It says nothing
    /// about the holder: its answer may have been slow to arrive.</para>
    ///
    /// <para>Where the rest are fewer than the key signs with, the slow ones are asked after all, then as many of the others as are
    /// missing, those with the least against them first. This node never leaves itself out. Kept in memory, by this node for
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
        /// <summary>By key and holder: when it was last slow.</summary>
        private static readonly Dictionary<(string KeyUid, string Holder), DateTime> Slow = new();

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

        /// <summary>Holders that kept one signing session from ending.</summary>
        internal static void Note(IEnumerable<string> holders, IReadOnlyCollection<VBTCValidator> reachable, int minSigners, string me)
        {
            var named = ToNote(holders, reachable, minSigners, me);
            if (named.Count == 0) return;
            var now = Clock();
            lock (Gate)
            {
                Forget(now);
                foreach (var holder in named)
                {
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
                foreach (var holder in slow) Slow[(keyUid, holder)] = now;
            }
        }

        /// <summary>
        /// Whom to ask to sign with the key <paramref name="keyUid"/>: the reachable holders less those left out. When they are
        /// fewer than <paramref name="minSigners"/>, the slow ones too (a session goes on without one that does not answer in
        /// time); when they still are, as many of the others as are missing, those named the fewest times first, and of those
        /// the one named longest ago (one of them fails the session again, and another is asked the next time).
        /// </summary>
        internal static List<VBTCValidator> ToAsk(string keyUid, List<VBTCValidator> reachable, int minSigners, string me)
        {
            var now = Clock();
            var needed = Math.Max(1, minSigners);
            lock (Gate)
            {
                bool IsNamed(string holder) => holder != me && Named.TryGetValue(holder, out var n) && now - n.Last < LeftOutFor(n.Times);
                bool IsSlow(string holder) => holder != me && Slow.TryGetValue((keyUid, holder), out var at) && now - at < SlowFor;
                var named = reachable.Select(v => v.ValidatorAddress).Where(IsNamed).ToHashSet(StringComparer.Ordinal);
                var slow = reachable.Select(v => v.ValidatorAddress).Where(a => !named.Contains(a) && IsSlow(a)).ToHashSet(StringComparer.Ordinal);
                if (reachable.Count - named.Count - slow.Count < needed) slow.Clear();
                var missing = needed - (reachable.Count - named.Count - slow.Count);
                foreach (var back in named.OrderBy(a => Named[a].Times).ThenBy(a => Named[a].Last).ThenBy(a => a, StringComparer.Ordinal).Take(Math.Max(0, missing)).ToList())
                    named.Remove(back);
                return named.Count + slow.Count == 0 ? reachable
                    : reachable.Where(v => !named.Contains(v.ValidatorAddress) && !slow.Contains(v.ValidatorAddress)).ToList();
            }
        }

        private static void Forget(DateTime now)
        {
            foreach (var (holder, n) in Named.ToList())
                if (now - n.Last >= LeftOutFor(n.Times) + ForgottenAfter) Named.Remove(holder);
            foreach (var (key, at) in Slow.ToList())
                if (now - at >= SlowFor) Slow.Remove(key);
        }

        /// <summary>Tests only.</summary>
        internal static void Clear() { lock (Gate) { Named.Clear(); Slow.Clear(); } }
    }
}
