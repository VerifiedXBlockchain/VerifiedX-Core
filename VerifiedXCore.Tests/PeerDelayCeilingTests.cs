using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using VerifiedXCore;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The hubs hold a busy peer's answers a little, never for hours: the delay has a ceiling below the callers' timeouts,
    /// a quiet spell brings it down by its length, and a block is never held behind the peer's other traffic.
    /// </summary>
    public class PeerDelayCeilingTests : IDisposable
    {
        private readonly int _priorGlobalConnections;
        private readonly long _priorGlobalBuffer;
        private readonly long _priorPeerBytes;
        private readonly Account? _priorAdjudicateAccount;

        public PeerDelayCeilingTests()
        {
            _priorGlobalConnections = Globals.GlobalConnectionCount;
            _priorGlobalBuffer = Globals.GlobalBufferCost;
            _priorPeerBytes = Globals.PeerRequestBytes;
            _priorAdjudicateAccount = Globals.AdjudicateAccount;
            Globals.GlobalConnectionCount = 0;
            Globals.GlobalBufferCost = 0;
            Globals.PeerRequestBytes = 0;
            Globals.MessageLocks.Clear();
            Globals.AdjNodes.Clear();
            Globals.Nodes.Clear();
            Globals.AdjudicateAccount = null;
        }

        public void Dispose()
        {
            Globals.MessageLocks.Clear();
            Globals.GlobalConnectionCount = _priorGlobalConnections;
            Globals.GlobalBufferCost = _priorGlobalBuffer;
            Globals.PeerRequestBytes = _priorPeerBytes;
            Globals.AdjudicateAccount = _priorAdjudicateAccount;
        }

        /// <summary>Longest a held answer may take here: the ceiling plus room for a slow test machine.</summary>
        private static readonly TimeSpan Answered = TimeSpan.FromMilliseconds(MessageLock.DelayFor(MessageLock.MaxDelayLevel) + 3000);

        [Fact]
        public void TheDelay_NeverPassesTheCeiling_NorGoesNegative()
        {
            var peer = new MessageLock { LastRequestTime = 0 };
            var now = 1_000_000L;
            for (var i = 0; i < 200; i++)
            {
                peer.RecordRequest(now += 10);
                Assert.InRange(peer.DelayLevel, 0, MessageLock.MaxDelayLevel);
                Assert.InRange(peer.DelayMs, 0, 4000);
            }
            Assert.Equal(4000, peer.DelayMs);
            for (var level = -5; level < 70; level++)
                Assert.InRange(MessageLock.DelayFor(level), 0, 4000);
        }

        [Fact]
        public void AQuietSpell_LowersTheLevelByItsLength()
        {
            var peer = new MessageLock { LastRequestTime = 0 };
            var now = 1_000_000L;
            for (var i = 0; i < 20; i++)
                peer.RecordRequest(now += 10);
            Assert.Equal(MessageLock.MaxDelayLevel, peer.DelayLevel);

            peer.RecordRequest(now += 2500);
            Assert.Equal(MessageLock.MaxDelayLevel - 2, peer.DelayLevel);

            peer.RecordRequest(now += 60_000);
            Assert.Equal(0, peer.DelayLevel);
            Assert.Equal(0, peer.DelayMs);
        }

        [Fact]
        public async Task APeerThatCalledManyTimesASecond_IsStillAnsweredWithinItsTimeout()
        {
            const string ip = "10.61.0.1";
            // A burst well past the old ceiling-less climb: the old code held these for hours or failed them outright.
            var calls = Enumerable.Range(0, 30)
                .Select(i => P2PServer.SignalRQueue(Context(ip), 1024, SignalRMessageType.Transaction, () => Task.FromResult(i)))
                .ToList();

            var watch = Stopwatch.StartNew();
            var all = Task.WhenAll(calls);
            var finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(20)));
            Assert.Same(all, finished);
            Assert.Equal(Enumerable.Range(0, 30), await all);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
            Assert.InRange(Globals.MessageLocks[ip].DelayLevel, 0, MessageLock.MaxDelayLevel);
        }

        [Fact]
        public async Task ABurstOverSeveralBatchesOfSlots_IsAllAnsweredWithinTheCallersTimeout()
        {
            const string ip = "10.61.0.6";
            const int calls = 75;   // three batches of the peer's 25 transaction slots
            var watch = Stopwatch.StartNew();
            var answeredAt = new TimeSpan[calls];
            var burst = Enumerable.Range(0, calls)
                .Select(i => P2PServer.SignalRQueue(Context(ip), 1024, SignalRMessageType.Transaction, () => Task.FromResult(i))
                    .ContinueWith(t => { answeredAt[i] = watch.Elapsed; return t.Result; }))
                .ToList();

            var all = Task.WhenAll(burst);
            Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(20))));
            Assert.Equal(Enumerable.Range(0, calls), await all);
            // The delay counts from arrival: a later batch does not wait out the earlier batches' delays on top of its own
            // (that took 12 s here, past the relays' 10 s).
            var slowest = answeredAt.Max();
            Assert.True(slowest < Answered, $"the slowest answer took {slowest}");
        }

        [Fact]
        public async Task APeerThatClimbedHigh_IsAnsweredWithinTheCeiling()
        {
            const string ip = "10.61.0.2";
            Assert.Equal("first", await P2PServer.SignalRQueue(Context(ip), 1024, SignalRMessageType.Query, () => Task.FromResult("first")));
            // A level the old rule reached on the devnet farm: past it the shift went negative and every call failed.
            Interlocked.Exchange(ref Globals.MessageLocks[ip].DelayLevel, 40);

            var watch = Stopwatch.StartNew();
            var call = P2PServer.SignalRQueue(Context(ip), 1024, SignalRMessageType.Query, () => Task.FromResult("answered"));
            Assert.Same(call, await Task.WhenAny(call, Task.Delay(Answered)));
            Assert.Equal("answered", await call);
            Assert.True(watch.Elapsed < Answered, $"held {watch.Elapsed}");
        }

        [Fact]
        public async Task APeerThatWentQuiet_IsAnsweredAtOnce()
        {
            const string ip = "10.61.0.3";
            Assert.Equal(1, await P2PServer.SignalRQueue(Context(ip), 1024, SignalRMessageType.Transaction, () => Task.FromResult(1)));
            var peer = Globals.MessageLocks[ip];
            Interlocked.Exchange(ref peer.DelayLevel, 30);
            Interlocked.Exchange(ref peer.LastRequestTime, TimeUtil.GetMillisecondTime() - 30_000);

            var watch = Stopwatch.StartNew();
            Assert.Equal(2, await P2PServer.SignalRQueue(Context(ip), 1024, SignalRMessageType.Transaction, () => Task.FromResult(2)));
            Assert.True(watch.ElapsedMilliseconds < 400, $"held {watch.ElapsedMilliseconds} ms");
            Assert.Equal(0, peer.DelayLevel);
        }

        [Fact]
        public async Task ABlock_IsNeverHeldBehindThePeersOtherTraffic()
        {
            const string ip = "10.61.0.4";
            var traffic = Enumerable.Range(0, 12)
                .Select(_ => P2PServer.SignalRQueue(Context(ip), 1024, SignalRMessageType.Transaction, () => Task.FromResult(true)))
                .ToList();
            Assert.Equal(MessageLock.MaxDelayLevel, Globals.MessageLocks[ip].DelayLevel);

            var watch = Stopwatch.StartNew();
            Assert.True(await P2PServer.SignalRQueue(Context(ip), 2048, SignalRMessageType.Block, () => Task.FromResult(true)));
            Assert.True(watch.ElapsedMilliseconds < 400, $"block held {watch.ElapsedMilliseconds} ms");
            Assert.All(await Task.WhenAll(traffic), Assert.True);
        }

        [Fact]
        public async Task TheBeaconHub_HoldsAnswersNoLongerThanTheCeiling()
        {
            const string ip = "10.61.0.5";
            Assert.Equal("first", await P2PBeaconServer.SignalRQueue(Context(ip), 1024, () => Task.FromResult("first")));
            Interlocked.Exchange(ref Globals.MessageLocks[ip].DelayLevel, 40);

            var watch = Stopwatch.StartNew();
            var call = P2PBeaconServer.SignalRQueue(Context(ip), 1024, () => Task.FromResult("answered"));
            Assert.Same(call, await Task.WhenAny(call, Task.Delay(Answered)));
            Assert.Equal("answered", await call);
            Assert.True(watch.Elapsed < Answered, $"held {watch.Elapsed}");
        }

        private static HubCallerContext Context(string ipAddress)
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse(ipAddress));
            features.Set(connection.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            return context.Object;
        }
    }
}
