using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A peer that answers every ask just inside its deadline was never cut off and never named; where exactly as many
    /// peers as are needed are asked, it held every wait to that deadline. PeerAsk now names a peer whose counting answer
    /// came more than the grace after all but one of the answers needed were in.
    /// </summary>
    public class PeerAskLatenessTests
    {
        private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(150);

        private static Task<(string Peer, bool Ok)[]> Ask(string[] peers, Func<string, int> delayMs, int enough, ConcurrentBag<string> late) =>
            PeerAsk.AskAsync<string, bool>(peers, async (peer, ct) => { await Task.Delay(delayMs(peer), ct); return true; }, ok => ok, enough,
                TimeSpan.FromSeconds(5), Grace, default, late).ContinueWith(t => t.Result.Select(kv => (kv.Key, kv.Value)).ToArray());

        [Fact]
        public async Task WithExactlyAsManyAsNeeded_TheOneThatTrailsPastTheGrace_IsLate_AndStillCounted()
        {
            var late = new ConcurrentBag<string>();
            var answers = await Ask(new[] { "a", "b", "c" }, p => p == "c" ? 900 : 10, enough: 3, late);

            Assert.Equal(3, answers.Length);                  // it answered in time, and is taken
            Assert.Equal(new[] { "c" }, late.ToArray());
        }

        [Fact]
        public async Task PeersThatAnswerTogether_AreNotLate()
        {
            var late = new ConcurrentBag<string>();
            var answers = await Ask(new[] { "a", "b", "c" }, p => p == "c" ? 60 : 10, enough: 3, late);

            Assert.Equal(3, answers.Length);
            Assert.Empty(late);
        }

        [Fact]
        public async Task WithMoreAskedThanNeeded_ThePeerPastTheGraceIsCutOff_NotNamedLate()
        {
            var late = new ConcurrentBag<string>();
            var answers = await Ask(new[] { "a", "b", "c" }, p => p == "c" ? 2_000 : 10, enough: 2, late);

            Assert.Equal(new[] { "a", "b" }, answers.Select(a => a.Peer).OrderBy(p => p).ToArray());
            Assert.Empty(late);                               // it is left out as before, as one that had not answered
        }

        [Fact]
        public async Task OneNeeded_NamesNobody()
        {
            var late = new ConcurrentBag<string>();
            await Ask(new[] { "a" }, _ => 400, enough: 1, late);
            Assert.Empty(late);
        }
    }
}
