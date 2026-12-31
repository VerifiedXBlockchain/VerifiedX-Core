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
    /// after one retry if its source has no block for a height. One caster answering the largest height there is, and nothing for any
    /// block, no longer holds it in the catch-up loop. A source's answer for a block is judged as text before a block is
    /// built from it.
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
            /// <summary>What the casters answer a block request with, in place of "0".</summary>
            public string? Block;
            public Pool(Dictionary<string, long> heights) => _heights = heights;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var host = request.RequestUri!.Host;
                var path = request.RequestUri.AbsolutePath;
                string body;
                if (path.EndsWith("/GetBlockHeight")) body = _heights[host].ToString();
                else { BlockAsks.Add($"{host}{path}"); body = path.Contains("/GetBlock/") && Block != null ? Block : "0"; }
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
        public async Task ASourceWithNoBlockForAHeight_IsAskedOnceMoreThenTheCatchUpEnds()
        {
            var pool = Casters(new() { ["10.0.0.1"] = long.MaxValue, ["10.0.0.2"] = Tip + 5, ["10.0.0.3"] = Tip + 5 });

            await BlockcasterNode.SyncHeightWithPeersAsync();

            // Retry the same source and height once, then leave this height for the next round.
            Assert.Equal(2, pool.BlockAsks.Count);
            var request = Assert.Single(pool.BlockAsks.Distinct());
            Assert.DoesNotContain("10.0.0.1", request);
            Assert.EndsWith($"/GetBlock/{Tip + 1}", request);
            Assert.Equal(Tip, Globals.LastBlock.Height);
        }

        [Fact]
        public async Task ASourceAnsweringWithMoreObjectsThanABlockHolds_EndsTheCatchUp_AndNoBlockIsBuilt()
        {
            var pool = Casters(new() { ["10.0.0.1"] = Tip + 1, ["10.0.0.2"] = Tip + 1, ["10.0.0.3"] = Tip + 1 });
            // Three bytes an entry: about a megabyte of answer, a tenth of what is read of one.
            pool.Block = "{\"Height\":" + (Tip + 1) + ",\"Hash\":\"h\",\"Transactions\":[],\"MembershipRun\":["
                + string.Join(",", Enumerable.Repeat("{}", PeerReplyLimits.MaxBlockContainers + 20)) + "]}";
            Assert.True(pool.Block.Length < NodeHttp.MaxBlockAnswerBytes / 5);

            await BlockcasterNode.SyncHeightWithPeersAsync();

            // A block that is built is checked against the other casters' hash for the height; this one never is.
            Assert.EndsWith($"/GetBlock/{Tip + 1}", pool.BlockAsks.Single());
            Assert.Equal(Tip, Globals.LastBlock.Height);
        }

        [Fact]
        public async Task ASourceAnsweringWithABlock_HasItBuiltAndChecked()
        {
            var pool = Casters(new() { ["10.0.0.1"] = Tip + 1, ["10.0.0.2"] = Tip + 1, ["10.0.0.3"] = Tip + 1 });
            // As many entries as a block of any height can hold objects, in a list no rule of a new block bounds here.
            pool.Block = "{\"Height\":" + (Tip + 1) + ",\"Hash\":\"h\",\"Transactions\":[],\"ConsensusCertificate\":{\"Attestations\":["
                + string.Join(",", Enumerable.Repeat("{}", PeerReplyLimits.MaxBlockContainers - 4)) + "]}}";

            await BlockcasterNode.SyncHeightWithPeersAsync();

            Assert.Contains(pool.BlockAsks, ask => ask.EndsWith($"/GetBlockHash/{Tip + 1}"));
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
