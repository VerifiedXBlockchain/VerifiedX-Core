using System.Collections.Concurrent;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// A node whose membership records split from the network's at some sequence number never took the network's own:
    /// every record its peers handed over was refused as not extending its head, so it kept the committee of its old
    /// history and refused the next block the current committee certified, at the tip and for good. Only deleting the
    /// record store got it moving (devnet, 28 November 2026: a validator held records 0 to 6 of an older history while its
    /// peers were at 48, and had been stuck on it for days).
    ///
    /// After each periodic pull (the caster loop's and a validator's own), the records peers answered with are compared
    /// with the ones held here. When most peers that hold records contradict them, at the head or by being behind it, for
    /// <see cref="SwitchAfterSeconds"/>, and this node has taken no block for as long (by its own clock, and again just
    /// before its records are replaced), those peers are asked for their whole
    /// history. When a strict majority of the ones that answer hold one history, this node's records are not the start of
    /// it, it is a newer era's or (of the same era) longer than this node's, and it verifies from its genesis record on
    /// (each record signed as its predecessor requires), it replaces this node's records from the first sequence number
    /// where the two differ. A node with no records takes any single valid history from one peer; this asks more: a
    /// majority, for minutes, verified end to end, on a node whose chain has stopped.
    ///
    /// The last two conditions are what keep a healthy node where it is. A node on an old history cannot take a newer
    /// record, so its history stops growing; and it refuses the next block, so its chain stops too. Peers in that state
    /// could otherwise make up most of the ones a healthy node asks, and hand it the history they are stuck on.
    ///
    /// What this node signed is kept: the signed-seq marks and an election's rung marks are not touched, so a caster never
    /// signs another set at a sequence number it already signed on the history it leaves.
    /// </summary>
    public static class MembershipHistorySwitch
    {
        /// <summary>
        /// How long most peers must contradict this node's records, and how long this node must have taken no block, before
        /// their history is fetched; also the least time between two fetches.
        /// </summary>
        public const int SwitchAfterSeconds = 300;

        /// <summary>The most copies of the chosen history whose signatures are checked (copies differ only in their signatures).</summary>
        public const int MaxCopiesChecked = 3;

        /// <summary>How many peers are asked for their history at once (each answer may be up to the reply cap).</summary>
        public const int ParallelFetches = 4;

        /// <summary>Test seam.</summary>
        internal static Func<DateTime> UtcNow = () => DateTime.UtcNow;

        private static readonly object _lock = new();
        private static DateTime? _contradictedSince;
        private static DateTime _lastCheck = DateTime.MinValue;
        private static int _checking;
        /// <summary>This node's tip as the last pull saw it, and since when it has been that block (by this node's clock, not the block's).</summary>
        private static (long Height, string? Hash) _tipSeen = (long.MinValue, null);
        private static DateTime _tipSeenSince;

        /// <summary>The last history check started (tests wait on it).</summary>
        internal static Task LastCheck { get; private set; } = Task.CompletedTask;

        internal static void ResetForTests()
        {
            lock (_lock) { _contradictedSince = null; _lastCheck = DateTime.MinValue; _tipSeen = (long.MinValue, null); }
            LastCheck = Task.CompletedTask;
        }

        private static (long Height, string? Hash) Tip() => (Globals.LastBlock?.Height ?? -1, Globals.LastBlock?.Hash);

        /// <summary>
        /// Pure: whether one peer's answer to a pull from this node's head contradicts the records held here. It is behind
        /// the head (it holds another, shorter history, or is only late: the history check tells which), its record at the
        /// head's sequence number is another one and no canonical sibling of it, or its next record does not extend the head.
        /// </summary>
        internal static bool Contradicts(CasterMembershipRecord head, long theirHeadSeq, IEnumerable<CasterMembershipRecord>? theirRecords)
        {
            if (theirHeadSeq < head.RecordSeq) return true;
            foreach (var r in theirRecords ?? Enumerable.Empty<CasterMembershipRecord>())
            {
                if (r == null) continue;
                if (r.RecordSeq == head.RecordSeq && !Same(head.RecordHash, r.RecordHash)
                    && !CasterMembershipStore.IsCanonicalSibling(head, r) && !CasterMembershipStore.IsCanonicalSibling(r, head)) return true;
                if (r.RecordSeq == head.RecordSeq + 1 && !Same(r.PrevRecordHash, head.RecordHash)) return true;
            }
            return false;
        }

        /// <summary>
        /// Called after each periodic pull with what the peers answered. Peers that hold no record do not count either way.
        /// Starts the history check in the background once most of the others have contradicted this node's records for
        /// <see cref="SwitchAfterSeconds"/>: the caster loop must not wait for it.
        /// </summary>
        internal static void Observe(IReadOnlyList<(string Ip, long HeadSeq, List<CasterMembershipRecord> Records)> responses)
        {
            var head = CasterMembershipStore.GetCurrent();
            var holders = responses.Where(r => r.HeadSeq >= 0).ToList();
            var behind = head == null ? 0 : holders.Count(r => r.HeadSeq < head.RecordSeq);
            var against = head == null ? 0 : holders.Count(r => Contradicts(head, r.HeadSeq, r.Records));
            var now = UtcNow();
            var tip = Tip();
            lock (_lock)
            {
                // Progress is this node taking blocks, timed by its own clock: a node downloading old blocks has an old tip and is moving.
                if (tip != _tipSeen) { _tipSeen = tip; _tipSeenSince = now; }
                if (head == null || holders.Count < 2 || against * 2 <= holders.Count)
                {
                    _contradictedSince = null;
                    return;
                }
                if (_contradictedSince == null)
                {
                    _contradictedSince = now;
                    Tell($"MEMBERSHIP: {against} of {holders.Count} peers answer with records that do not extend this node's (head seq {head.RecordSeq}): "
                        + $"{against - behind} hold other records from it, {behind} are behind it. If that lasts {SwitchAfterSeconds / 60} minutes, "
                        + "this node fetches their whole history and, if it verifies from its genesis record, takes it in place of its own.");
                }
                if ((now - _contradictedSince.Value).TotalSeconds < SwitchAfterSeconds || (now - _lastCheck).TotalSeconds < SwitchAfterSeconds) return;
                if ((now - _tipSeenSince).TotalSeconds < SwitchAfterSeconds) return; // its chain is moving: the committee it holds still serves it
                if (Interlocked.CompareExchange(ref _checking, 1, 0) != 0) return;
                _lastCheck = now;
            }
            var ips = holders.Select(r => r.Ip).Distinct(StringComparer.Ordinal).ToList();
            var headHash = head.RecordHash;
            LastCheck = Task.Run(async () =>
            {
                try { await CheckAsync(ips, headHash, tip); }
                catch (Exception ex) { ErrorLogUtility.LogError($"Membership history check failed: {ex.Message}", "MembershipHistorySwitch.CheckAsync()"); }
                finally { Interlocked.Exchange(ref _checking, 0); }
            });
        }

        private static async Task CheckAsync(List<string> ips, string headHash, (long Height, string? Hash) stoppedAt)
        {
            var answers = new ConcurrentBag<(string Ip, List<CasterMembershipRecord> Records)>();
            using var gate = new SemaphoreSlim(ParallelFetches);
            await Task.WhenAll(ips.Select(async ip =>
            {
                await gate.WaitAsync();
                try
                {
                    var answer = await CasterDiscoveryService.FetchMembershipResponse(ip, -1);
                    // A lone election text for a rung that never opened here is left out before any of its signatures is verified:
                    // the history it was in has a gap there, and is no history (AsHistory).
                    // That reads the stores: inside DbBackgroundWork once the answer is in (a close waits for it, not for the peer).
                    if (answer?.Records is { Count: > 0 } records && answer.HeadSeq >= 0)
                    {
                        using var filtering = VerifiedXCore.Data.DbBackgroundWork.Enter();
                        if (filtering.Entered)
                            answers.Add((ip, records.Where(r => VreeElection.IncomingRefusal(r) == null).ToList()));
                    }
                }
                catch { /* unreachable */ }
                finally { gate.Release(); }
            }));

            // Run detached (Observe): from here it reads and writes the stores, inside DbBackgroundWork, so closing them waits
            // for it. While a close is under way nothing is taken.
            using var unit = VerifiedXCore.Data.DbBackgroundWork.Enter();
            if (!unit.Entered) return;
            var choice = Choose(CasterMembershipStore.GetSince(-1), answers.ToList(), Globals.LastBlock?.Height ?? -1);
            if (choice.History == null)
            {
                CasterLogUtility.Log($"MEMBERSHIP: this node keeps its records: {choice.Why}.", "MEMBERSHIP");
                return;
            }
            if (!CasterMembershipStore.ReplaceHistory(choice.History, choice.ForkSeq, headHash, stoppedAt.Height, stoppedAt.Hash, out var why))
            {
                CasterLogUtility.Log($"MEMBERSHIP: this node keeps its records: {why}.", "MEMBERSHIP");
                return;
            }
            lock (_lock) _contradictedSince = null;
            var head = CasterMembershipStore.GetCurrent();
            Tell($"MEMBERSHIP: this node's records from seq {choice.ForkSeq} were of another history than {choice.Holders} of {answers.Count} peers'. "
                + $"It now holds theirs, verified from its genesis record (head seq {head?.RecordSeq}).");
            if (head != null) CasterMembershipService.ReconcileBlockCastersToRecord(head);
        }

        /// <summary>What <see cref="Choose"/> decided: the history to take and the sequence number it is taken from, or why none is.</summary>
        internal sealed record Choice(List<CasterMembershipRecord>? History, long ForkSeq, int Holders, string Why);

        /// <summary>
        /// Pure but for signature checks and this node's own chain (an election is judged on the block that carries it):
        /// the history to take in place of <paramref name="ours"/>, from <paramref name="answers"/> (each peer's whole
        /// history) at this node's <paramref name="tip"/>. A peer holds a history when its records are the start of it and
        /// reach past the first sequence number where it differs from this node's. The history held by the most peers is
        /// taken when they are more than half of the peers that answered, at least two, it is a newer era's or of this
        /// node's era and longer than its records, and it verifies; a record that
        /// takes effect after this node's next block and cannot be judged yet ends what is taken (it comes by ordinary
        /// sync, or on its block). From the membership chain's start the history must also hold the chain's records.
        /// </summary>
        internal static Choice Choose(IReadOnlyList<CasterMembershipRecord> ours, IReadOnlyList<(string Ip, List<CasterMembershipRecord> Records)> answers, long tip)
        {
            static Choice No(string why) => new(null, -1, 0, why);
            var held = ours.Where(r => r != null).OrderBy(r => r.RecordSeq).ToList();
            if (held.Count == 0) return No("it holds no records");
            if (answers.Count < 2) return No($"{answers.Count} peer(s) answered with a history; two or more are needed");
            var histories = answers.Select(a => AsHistory(a.Records)).Where(h => h != null).Select(h => h!).ToList();

            List<CasterMembershipRecord>? best = null;
            long bestFork = -1;
            var bestHolders = 0;
            foreach (var candidate in histories.GroupBy(h => h[^1].RecordHash, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            {
                var fork = ForkSeq(held, candidate);
                if (fork >= candidate.Count || fork >= held.Count) continue; // one is the start of the other: no contradiction
                var holders = histories.Count(h => h.Count > fork && ForkSeq(h, candidate) >= h.Count);
                if (holders > bestHolders || (holders == bestHolders && best != null && candidate.Count > best.Count))
                    (best, bestFork, bestHolders) = (candidate, fork, holders);
            }
            if (best == null) return No("no peer holds a history that contradicts this node's records");
            if (bestHolders < 2 || bestHolders * 2 <= answers.Count)
                return No($"the history most peers hold, which differs from this node's from seq {bestFork}, is held by {bestHolders} of {answers.Count}");

            var genesis = best[0];
            if (genesis.EffectiveFromHeight <= CasterMembershipStore.ClearedGenesisFromHeight())
                return No($"its genesis (effective at {genesis.EffectiveFromHeight}) belongs to an era this node's operator reset ended");
            if (!Same(genesis.RecordHash, held[0].RecordHash) && genesis.EffectiveFromHeight <= held[0].EffectiveFromHeight)
                return No($"its genesis (effective at {genesis.EffectiveFromHeight}) is not newer than this node's (effective at {held[0].EffectiveFromHeight})");
            // Of one era, the live history only grows; one that is not longer than this node's is a stopped one.
            var sameEra = Same(genesis.RecordHash, held[0].RecordHash);
            if (sameEra && best.Count <= held.Count)
                return No($"it ends at seq {best[^1].RecordSeq}, not past this node's head at seq {held[^1].RecordSeq}");

            var why = "";
            var copies = histories.Where(h => h.Count > bestFork && ForkSeq(h, best) >= h.Count).OrderByDescending(h => h.Count).Take(MaxCopiesChecked);
            foreach (var copy in copies)
            {
                var verified = VerifiedPrefix(copy, tip, out why);
                if (verified == null) continue;
                if (verified.Count <= bestFork) { why = $"it verifies only up to seq {verified.Count - 1}, below seq {bestFork} where it differs from this node's"; continue; }
                // What is taken is what verifies, so the length rule holds of it, not only of the copy offered.
                if (sameEra && verified.Count <= held.Count) { why = $"what verifies ends at seq {verified.Count - 1}, not past this node's head at seq {held[^1].RecordSeq}"; continue; }
                var chain = MembershipChain.ChainAt(tip + 1);
                if (chain != null && chain.Any(c => c.RecordSeq < verified.Count && !Same(verified[(int)c.RecordSeq].RecordHash, c.RecordHash)))
                    return No("it differs from the records the membership chain carries");
                return new Choice(verified, bestFork, bestHolders, "");
            }
            return No($"the history {bestHolders} of {answers.Count} peers hold does not verify ({why})");
        }

        /// <summary>
        /// The records of <paramref name="history"/> that verify one after another from its genesis record, as membership
        /// sync judges each (with the term's handover read as ended, as for a run of records: whether the chain is signed),
        /// or null when one refused takes effect at or before this node's next block. One refused that takes effect later
        /// ends the list: it is judged when it can be.
        /// </summary>
        internal static List<CasterMembershipRecord>? VerifiedPrefix(IReadOnlyList<CasterMembershipRecord> history, long tip, out string why)
        {
            why = "";
            var run = new List<CasterMembershipRecord>();
            CasterMembershipRecord? BySeq(long seq) => seq >= 0 && seq < run.Count ? run[(int)seq] : null;
            foreach (var r in history)
            {
                var refusal = MembershipRecordForm.UnreadableText(r);
                if (refusal != null || !CasterMembershipStore.ValidateSuccessor(run.Count == 0 ? null : run[^1], r, out refusal, termEnded: true, bySeq: BySeq))
                {
                    if (run.Count > 0 && r.EffectiveFromHeight > tip + 1) break;
                    why = $"seq {r.RecordSeq}: {refusal}";
                    return null;
                }
                run.Add(r);
            }
            return run;
        }

        /// <summary>A peer's records as one history: seq 0 up without a gap, each naming the one before it. Null otherwise.</summary>
        internal static List<CasterMembershipRecord>? AsHistory(IEnumerable<CasterMembershipRecord>? records)
        {
            var list = (records ?? Enumerable.Empty<CasterMembershipRecord>()).Where(r => r != null).OrderBy(r => r.RecordSeq).ToList();
            if (list.Count == 0) return null;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].RecordSeq != i) return null;
                var prev = i == 0 ? CasterMembershipStore.GenesisPrevHash : list[i - 1].RecordHash;
                if (!Same(list[i].PrevRecordHash, prev)) return null;
            }
            return list;
        }

        /// <summary>The first index at which two seq-ordered record lists differ (or one has a gap); the shorter one's length when neither does.</summary>
        private static int ForkSeq(IReadOnlyList<CasterMembershipRecord> a, IReadOnlyList<CasterMembershipRecord> b)
        {
            var n = Math.Min(a.Count, b.Count);
            for (var i = 0; i < n; i++)
                if (a[i].RecordSeq != i || b[i].RecordSeq != i || !Same(a[i].RecordHash, b[i].RecordHash)) return i;
            return n;
        }

        private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static void Tell(string line)
        {
            CasterLogUtility.Log(line, "MEMBERSHIP");
            ErrorLogUtility.LogError(line, "MembershipHistorySwitch");
            ConsoleWriterService.Output(line);
        }
    }
}
