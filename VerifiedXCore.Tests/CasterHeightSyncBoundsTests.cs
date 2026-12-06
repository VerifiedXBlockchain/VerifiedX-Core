using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A caster catching up to its pool goes to the height a majority of the casters that answered have reached, and stops
    /// when its source has no block for a height. One caster answering the largest height there is, and nothing for any
    /// block, no longer holds it in the catch-up loop.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CasterHeightSyncBoundsTests : IDisposable
    {
        private const long Tip = 1_000;

        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;

        public CasterHeightSyncBoundsTests() => Globals.LastBlock = new Block { Height = Tip };

        public void Dispose()
        {
            NodeHttp.PeerHandlerForTests = null;
            Globals.LastBlock = _priorLastBlock;
            Globals.BlockCasters = _priorCasters;
        }

        /// <summary>Answers each caster by its IP: its height for GetBlockHeight, "0" for every block.</summary>
        private sealed class Pool : HttpMessageHandler
        {
            private readonly Dictionary<string, long> _heights;
            public readonly ConcurrentBag<string> BlockAsks = new();
            public Pool(Dictionary<string, long> heights) => _heights = heights;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var host = request.RequestUri!.Host;
                var path = request.RequestUri.AbsolutePath;
                string body;
                if (path.EndsWith("/GetBlockHeight")) body = _heights[host].ToString();
                else { BlockAsks.Add($"{host}{path}"); body = "0"; }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/plain") });
            }
        }

        private static Pool Casters(Dictionary<string, long> heights)
        {
            Globals.BlockCasters = new ConcurrentBag<Peers>(heights.Keys.Select(ip => new Peers { PeerIP = ip, ValidatorAddress = "x" + ip }));
            var pool = new Pool(heights);
            NodeHttp.PeerHandlerForTests = pool;
            return pool;
        }

        [Fact]
        public async Task OneCasterClaimingTheLargestHeight_DoesNotStartACatchUp()
        {
            var pool = Casters(new() { ["10.0.0.1"] = long.MaxValue, ["10.0.0.2"] = Tip, ["10.0.0.3"] = Tip });

            var watch = Stopwatch.StartNew();
            await BlockcasterNode.SyncHeightWithPeersAsync();

            Assert.Empty(pool.BlockAsks);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        }

        [Fact]
        public async Task ASourceWithNoBlockForAHeight_EndsTheCatchUpAtOnce()
        {
            var pool = Casters(new() { ["10.0.0.1"] = long.MaxValue, ["10.0.0.2"] = Tip + 5, ["10.0.0.3"] = Tip + 5 });

            await BlockcasterNode.SyncHeightWithPeersAsync();

            // The target is the majority's height, its nearest source is asked first, and its "0" ends the loop.
            Assert.Single(pool.BlockAsks);
            Assert.DoesNotContain("10.0.0.1", pool.BlockAsks.Single());
            Assert.EndsWith($"/GetBlock/{Tip + 1}", pool.BlockAsks.Single());
        }

        [Fact]
        public void TheTarget_IsTheHighestHeightAMajorityHasReached()
        {
            Assert.Equal(0, BlockcasterNode.CatchUpTarget(Array.Empty<long>()));
            Assert.Equal(7, BlockcasterNode.CatchUpTarget(new long[] { 7 }));
            Assert.Equal(5, BlockcasterNode.CatchUpTarget(new long[] { long.MaxValue, 5 }));
            Assert.Equal(5, BlockcasterNode.CatchUpTarget(new long[] { long.MaxValue, 5, 5 }));
            Assert.Equal(6, BlockcasterNode.CatchUpTarget(new long[] { long.MaxValue, long.MaxValue, 6, 5, 4 }));
            Assert.Equal(9, BlockcasterNode.CatchUpTarget(new long[] { 9, 9, 9, 3, long.MaxValue }));
        }
    }
}
