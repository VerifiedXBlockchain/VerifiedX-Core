using System.Collections.Concurrent;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// Asking several peers the same thing. Each place that did it wrote its own wait: most waited for every peer, so the
    /// slowest one set the pace, and a peer that took a request and never answered held the caller for as long as its HTTP
    /// client allowed. One rule, written once: every peer has a deadline; once enough of them have given an answer that
    /// counts, the rest get a short grace and no more; and the calls still open then are cancelled.
    /// </summary>
    public static class PeerAsk
    {
        /// <summary>
        /// Asks every one of <paramref name="peers"/> and returns the answers that came in time, by peer. A peer whose
        /// call failed, was cut off or had not finished has no entry.
        /// </summary>
        /// <param name="ask">The call to one peer. It is given a token that is cancelled when the wait ends, and should pass it on.</param>
        /// <param name="counts">Whether an answer is one of the <paramref name="enough"/> the caller needs (a refusal is an answer, and does not count).</param>
        /// <param name="enough">How many counting answers end the wait early. At least the number of peers waits for every one of them.</param>
        /// <param name="perPeer">The longest any peer is waited for.</param>
        /// <param name="grace">How much longer the peers that have not answered get once enough have, never past <paramref name="perPeer"/>.</param>
        /// <param name="late">
        /// Given, it is filled with the peers whose counting answer came in time but more than <paramref name="grace"/> after
        /// all but one of the answers needed were in: a peer that answers every time just inside its deadline is never
        /// cut off, and where exactly as many peers as are needed are asked it holds every wait to that deadline. Named
        /// here, the caller can leave it out of later asks.
        /// </param>
        public static async Task<IReadOnlyDictionary<TPeer, TAnswer>> AskAsync<TPeer, TAnswer>(
            IEnumerable<TPeer> peers, Func<TPeer, CancellationToken, Task<TAnswer>> ask, Func<TAnswer, bool> counts,
            int enough, TimeSpan perPeer, TimeSpan grace, CancellationToken cancel = default, ConcurrentBag<TPeer>? late = null) where TPeer : notnull
        {
            var asked = peers.ToList();
            var answers = new ConcurrentDictionary<TPeer, TAnswer>();
            if (asked.Count == 0) return answers;

            using var open = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var haveEnough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var counted = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var countedAt = new ConcurrentDictionary<TPeer, TimeSpan>();
            var calls = asked.Select(async peer =>
            {
                try
                {
                    var answer = await ask(peer, open.Token).ConfigureAwait(false);
                    if (open.IsCancellationRequested) return; // answered after the wait ended: not taken
                    answers[peer] = answer;
                    if (counts(answer)) countedAt[peer] = clock.Elapsed;
                    if (counts(answer) && Interlocked.Increment(ref counted) >= enough) haveEnough.TrySetResult();
                }
                catch { /* a peer that fails or is cut off has no answer */ }
            }).ToList();

            var everyone = Task.WhenAll(calls);
            Dictionary<TPeer, TAnswer> inTime;
            try
            {
                var deadline = Task.Delay(perPeer, open.Token);
                var first = await Task.WhenAny(everyone, haveEnough.Task, deadline).ConfigureAwait(false);
                // The grace runs inside the deadline: no peer is waited for longer than perPeer, whenever enough came.
                if (first == haveEnough.Task && !everyone.IsCompleted)
                    await Task.WhenAny(everyone, Task.Delay(grace, open.Token), deadline).ConfigureAwait(false);
            }
            finally
            {
                // What is returned is what had come by now; a call that ends later changes nothing.
                inTime = new Dictionary<TPeer, TAnswer>(answers);
                open.Cancel();
            }
            cancel.ThrowIfCancellationRequested();
            if (late != null)
            {
                // Measured from when all but one of the answers needed were in: the last one needed, and any after it.
                var need = Math.Min(enough, asked.Count);
                var times = countedAt.Where(kv => inTime.ContainsKey(kv.Key)).OrderBy(kv => kv.Value).ToList();
                if (need >= 2 && times.Count >= need)
                {
                    var allButOne = times[need - 2].Value;
                    foreach (var (peer, at) in times.Skip(need - 1))
                        if (at - allButOne > grace) late.Add(peer);
                }
            }
            return inTime;
        }
    }
}
