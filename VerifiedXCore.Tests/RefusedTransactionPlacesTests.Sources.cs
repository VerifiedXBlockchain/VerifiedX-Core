using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>What a caller has at the hubs goes by where it comes from: an IPv4 address, or an IPv6 /64, as one host can use every address in it.</summary>
    public partial class RefusedTransactionPlacesTests
    {
        /// <summary>One call each from many addresses: those of one /64 have the places of one source together, IPv4 addresses each their own.</summary>
        [Theory]
        [InlineData("node", "2001:db8:1:1::", Places)]
        [InlineData("validator", "2001:db8:1:2::", Places)]
        [InlineData("caster", "2001:db8:1:3::", Places)]
        [InlineData("node", "172.31.0.", 60)]
        [InlineData("validator", "172.31.1.", 60)]
        public async Task TheAddressesOfOneIPv6Network_HaveTheirPlacesTogether(string hub, string network, int judgedAtOnce)
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            using var judged = new Judgements(refused.FromAddress);

            var calls = Enumerable.Range(1, 60).Select(i => Task.Run(() => Send(hub, Caller(network + i), refused))).ToArray();

            await Until(() => judged.Begun >= judgedAtOnce, 3);
            await Task.Delay(500);
            Assert.Equal(judgedAtOnce, judged.Begun);
            await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(60, judged.Begun);
        }

        /// <summary>Two peers in one /64 that pass on many good ones at once, while a third address there sends refused ones.</summary>
        [Fact]
        public async Task TwoPeersInOneIPv6Network_HaveAllTheirTransactionsTaken()
        {
            await Start();
            var good = Enumerable.Range(0, 120).Select(i => Payment(Funded(), 1M)).ToArray();
            var refused = Enumerable.Range(0, 20).Select(i => Payment(Funded(), 1_000M)).ToArray();

            var answers = await Task.WhenAll(good.Select((tx, i) => Task.Run(() => Send("node", Caller($"2001:db8:1:4::{1 + i % 2}"), tx)))).WaitAsync(TimeSpan.FromSeconds(30));
            var others = refused.Select(tx => Task.Run(() => Send("node", Caller("2001:db8:1:4::3"), tx))).ToArray();
            Assert.Equal("ATMP", await Send("node", Caller("2001:db8:1:4::1"), Payment(Funded(), 1M)).WaitAsync(TimeSpan.FromSeconds(20)));

            Assert.All(answers, a => Assert.Equal("ATMP", a));
            Assert.All(await Task.WhenAll(others).WaitAsync(TimeSpan.FromSeconds(20)), a => Assert.Equal("TFVP", a));
            Assert.Empty(Globals.BannedIPs.Keys.Where(ip => ip.StartsWith("2001:db8:1:4:")));
        }

        [Theory]
        [InlineData("2001:db8:1:5::1", "2001:db8:1:5::2", true)]
        [InlineData("2001:db8:1:5::1", "2001:db8:1:6::1", false)]
        [InlineData("172.31.2.1", "172.31.2.2", false)]
        [InlineData("172.31.2.3", "::ffff:172.31.2.3", true)]
        public async Task AtTheBeacon_TheAddressesOfOneIPv6Network_WaitForEachOther(string first, string second, bool together)
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = P2PBeaconServer.SignalRQueue(Caller(first), 1_024, () => gate.Task);
            var next = P2PBeaconServer.SignalRQueue(Caller(second), 1_024, () => Task.FromResult(true));
            var answeredMeanwhile = await Task.WhenAny(next, Task.Delay(1_500)) == next;
            gate.SetResult(true);
            Assert.True(await running && await next);
            Assert.Equal(!together, answeredMeanwhile);
        }

        /// <summary>A ban is an address's own, and its end gives the others of its /64 no new places.</summary>
        [Fact]
        public async Task ABanAndItsEnd_ConcernTheAddressAlone()
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            using var judged = new Judgements(refused.FromAddress);
            Task<string>[] SendMany() => Enumerable.Range(0, Places).Select(_ => Task.Run(() => Send("node", Caller("2001:db8:1:7::1"), refused))).ToArray();
            var calls = SendMany();
            await Until(() => judged.Begun == Places, 3);

            BanService.BanPeer("2001:db8:1:7::2", "a test", "RefusedTransactionPlacesTests");
            Assert.True(Globals.BannedIPs.ContainsKey("2001:db8:1:7::2"));
            Assert.False(Globals.BannedIPs.ContainsKey("2001:db8:1:7::1"));
            BanService.UnbanPeer("2001:db8:1:7::2");
            Assert.False(Globals.BannedIPs.ContainsKey("2001:db8:1:7::2"));

            var more = SendMany();
            await Task.Delay(1_000);
            Assert.Equal(Places, judged.Begun);
            await Task.WhenAll(calls.Concat(more)).WaitAsync(TimeSpan.FromSeconds(20));
        }

        /// <summary>What a source has here is forgotten once it was quiet for long, and not while an address of it is connected.</summary>
        [Theory]
        [InlineData("2001:db8:1:8::1", "2001:db8:1:8::2")]
        [InlineData("172.31.3.1", "172.31.3.1")]
        public async Task WhatAQuietSourceHas_IsForgotten_UnlessAnAddressOfItIsConnected(string caller, string connected)
        {
            Assert.True(await P2PServer.SignalRQueue(Caller(caller), 1_024, SignalRMessageType.Query, () => Task.FromResult(true)));
            var held = Assert.Single(Globals.MessageLocks).Value;
            held.LastRequestTime = TimeUtil.GetMillisecondTime() - 3_600_000;
            Globals.P2PPeerDict[connected] = Caller(connected);
            try
            {
                MessageLocksCleanupService.RunCleanup();
                Assert.Same(held, Assert.Single(Globals.MessageLocks).Value);
            }
            finally { Globals.P2PPeerDict.TryRemove(connected, out _); }
            MessageLocksCleanupService.RunCleanup();
            Assert.Empty(Globals.MessageLocks);
        }

        /// <summary>Nor while something it sent still waits here, as a push of a node this one has dialled.</summary>
        [Fact]
        public async Task WhatASourceHas_IsNotForgotten_WhileAPushOfItsWaits()
        {
            await Start();
            const string node = "172.31.3.2";
            var pushed = Array.Empty<Task>();
            await WhileABlockIsUnderWay(async () =>
            {
                pushed = Enumerable.Range(0, Places + 5).Select(_ => Task.Run(() => Bring("pushed to a validator", node, Payment(Funded(), 1M)))).ToArray();
                await Until(() => Globals.MessageLocks.TryGetValue(node, out var its) && its.BufferCost > 0, 5);
                var held = Globals.MessageLocks[node];
                held.LastRequestTime = TimeUtil.GetMillisecondTime() - 3_600_000;
                MessageLocksCleanupService.RunCleanup();
                Assert.Same(held, Assert.Single(Globals.MessageLocks).Value);
                return 0;
            });
            await Task.WhenAll(pushed).WaitAsync(TimeSpan.FromSeconds(20));
            await Until(() => Globals.MessageLocks[node].BufferCost == 0 && Globals.MessageLocks[node].TxSemaphore.CurrentCount == Places, 5);
            Globals.MessageLocks[node].LastRequestTime = TimeUtil.GetMillisecondTime() - 3_600_000;
            MessageLocksCleanupService.RunCleanup();
            Assert.Empty(Globals.MessageLocks);
        }

        [Fact]
        public async Task PushesLeaveTheQuietTimeBetweenHubCallsAlone()
        {
            const string ip = "172.31.3.4";
            var last = TimeUtil.GetMillisecondTime() - 2_000;
            var quiet = new MessageLock { LastRequestTime = last, DelayLevel = 4 };
            var held = Globals.MessageLocks[ip] = new MessageLock { LastRequestTime = last, DelayLevel = 4 };
            for (var i = 0; i < 3; i++)
            {
                await P2PServer.TakePushed(ip, "payment", () => Task.FromResult("ATMP"));
                Assert.Equal((last, 4), (held.LastRequestTime, held.DelayLevel));
            }

            quiet.RecordRequest(last + 2_000);
            held.RecordRequest(last + 2_000);
            Assert.Equal(2, held.DelayLevel);
            Assert.Equal(quiet.DelayMs, held.DelayMs);
        }

        [Fact]
        public async Task ARefusedPushKeepsItsPlaceAcrossCleanupWhenItsBytesAreFree()
        {
            const string ip = "172.31.3.5";
            await P2PServer.TakePushed(ip, "payment", () => Task.FromResult("TFVP"));
            var held = Globals.MessageLocks[ip];
            Assert.Equal(0, held.BufferCost);
            Assert.Equal(Places - 1, held.TxSemaphore.CurrentCount);
            held.LastRequestTime = TimeUtil.GetMillisecondTime() - 3_600_000;
            MessageLocksCleanupService.RunCleanup();
            Assert.Same(held, Assert.Single(Globals.MessageLocks).Value);
            await Until(() => held.TxSemaphore.CurrentCount == Places, 10);
            MessageLocksCleanupService.RunCleanup();
            Assert.Empty(Globals.MessageLocks);
        }

        [Fact]
        public async Task ATransactionWaitingAtTheAdjudicatorLeavesWithItsConnection()
        {
            await Start();
            const string ip = "172.31.3.6";
            using var ends = new CancellationTokenSource();
            var hub = new P2PAdjServer { Context = Caller(ip, ends.Token) };
            var tx = Payment(Funded(), 1M);
            var held = Globals.MessageLocks[ip] = new MessageLock();
            var before = Globals.PeerRequestBytes;
            for (var i = 0; i < Places; i++) Assert.True(held.TxSemaphore.Wait(0));
            try
            {
                var waiting = hub.ReceiveTX(tx);
                Assert.False(waiting.IsCompleted);
                Assert.Equal(P2PServer.TransactionQueueCost(tx), held.BufferCost);
                ends.Cancel();
                Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.Equal(0, held.BufferCost);
                Assert.Equal(before, Globals.PeerRequestBytes);
                Assert.Equal(0, held.TxSemaphore.CurrentCount);
            }
            finally
            {
                ends.Cancel();
                held.TxSemaphore.Release(Places);
            }
        }

        /// <summary>A beacon caller's first request leaves nothing counted once it has ended.</summary>
        [Fact]
        public async Task AtTheBeacon_AFirstRequest_LeavesNothingCounted()
        {
            Assert.True(await P2PBeaconServer.SignalRQueue(Caller("172.31.3.3"), 1_024, () => Task.FromResult(true)));
            var held = Assert.Single(Globals.MessageLocks).Value;
            Assert.Equal((0, 0), ((int)held.BufferCost, held.ConnectionCount));
        }

        /// <summary>Only a transaction's wait ends with its connection: a block or a question that waits is still dealt with.</summary>
        [Theory]
        [InlineData(SignalRMessageType.Block, 1)]
        [InlineData(SignalRMessageType.Query, 2)]
        public async Task ABlockThatWaits_IsStillJudged_WhenItsSenderHasLeft(SignalRMessageType type, int places)
        {
            using var ends = new CancellationTokenSource();
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var caller = Caller("172.31.4.1", ends.Token);
            var running = Enumerable.Range(0, places).Select(_ => P2PServer.SignalRQueue(caller, 1_024, type, () => gate.Task)).ToArray();
            var waits = P2PServer.SignalRQueue(caller, 1_024, type, () => Task.FromResult(true));
            ends.Cancel();
            await Task.Delay(200);
            Assert.False(waits.IsCompleted);
            gate.SetResult(true);
            Assert.True(await waits.WaitAsync(TimeSpan.FromSeconds(10)));
            await Task.WhenAll(running);
        }

        /// <summary>The part kept for blocks is kept too when others come in between a transaction's first look at the budget and its charge.</summary>
        [Fact]
        public async Task ATransactionThatFindsTheBudgetFilledMeanwhile_IsNotLetIn()
        {
            var before = Globals.PeerRequestBytes;
            var full = Globals.MaxPeerRequestBytesAllIPs - Globals.PeerRequestBytesForBlocks;
            var caller = new Moq.Mock<HubCallerContext>();
            var features = Caller("172.31.4.2").Features;
            caller.Setup(x => x.Features).Returns(features);
            caller.Setup(x => x.ConnectionAborted).Returns(() => { Globals.PeerRequestBytes = full; return default; }); // read between the two
            try
            {
                await Assert.ThrowsAsync<HubException>(() => P2PServer.SignalRQueue(caller.Object, 2_000, SignalRMessageType.Transaction, () => Task.FromResult("ATMP")));
                Assert.Equal((full, 0), (Globals.PeerRequestBytes, Globals.MessageLocks["172.31.4.2"].BufferCost));
            }
            finally { Globals.PeerRequestBytes = before; }
        }
    }
}
