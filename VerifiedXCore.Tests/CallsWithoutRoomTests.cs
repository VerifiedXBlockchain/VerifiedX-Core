using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A peer's call that there is no room for (<see cref="P2PServer.SignalRQueue{T}(HubCallerContext, int, SignalRMessageType, Func{Task{T}})"/>) is not judged, and is answered
    /// after its address's pause as any other call is. Meanwhile it holds no place and nothing of what it was sent with. Over a real connection to the P2P host.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CallsWithoutRoomTests : BtcAttestTestBase
    {
        private const string Here = "127.0.0.1";
        private static readonly long Full = Globals.MaxPeerRequestBytesAllIPs - Globals.PeerRequestBytesForBlocks;
        private readonly (long, int) _prior = (Globals.PeerRequestBytes, Globals.GlobalConnectionCount);

        public CallsWithoutRoomTests() : base(realMainnetRules: false)
        {
            Globals.BannedIPs ??= new();
            Globals.MessageLocks.Clear();
            (Globals.PeerRequestBytes, Globals.GlobalConnectionCount) = (0, 0);
        }

        public override void Dispose()
        {
            Globals.MessageLocks.Clear();
            (Globals.PeerRequestBytes, Globals.GlobalConnectionCount) = _prior;
            base.Dispose();
        }

        /// <summary>A connection to the P2P host as the node builds it, without its background work.</summary>
        private static async Task WithAPeer(Func<HubConnection, Task> test)
        {
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = new WebHostBuilder().UseKestrel(o => o.ListenLocalhost(port)).UseStartup<StartupP2P>().ConfigureTestServices(s =>
            {
                foreach (var background in s.Where(d => d.ServiceType == typeof(IHostedService)).ToList()) s.Remove(background);
            }).Build();
            await host.StartAsync();
            await using (var peer = new HubConnectionBuilder().WithUrl($"http://{Here}:{port}/blockchain", o => (o.Transports, o.SkipNegotiation) = (HttpTransportType.WebSockets, true)).Build())
            {
                await peer.StartAsync();
                await test(peer);
            }
            await host.StopAsync();
        }

        /// <summary>The peer has called often of late: its answers wait as long as any do.</summary>
        private static MessageLock AtItsLongestPause() => Globals.MessageLocks[RemoteIp.Source(Here)] = new MessageLock { DelayLevel = MessageLock.MaxDelayLevel, LastRequestTime = TimeUtil.GetMillisecondTime() };

        private static Transaction Payment(V from, string to, string? data = null)
        {
            var tx = new Transaction { Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = to, Amount = 1.0M, Nonce = 0, TransactionType = TransactionType.TX, Data = data };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        [Theory]
        [InlineData("bytes of all addresses")]
        [InlineData("bytes of its address")]
        [InlineData("calls of all addresses")]
        public Task ACallThereIsNoRoomFor_IsAnsweredAfterItsAddressesPause_AndHoldsNoPlaceMeanwhile(string full) => WithAPeer(async peer =>
        {
            await Start();
            var held = AtItsLongestPause();
            if (full == "bytes of all addresses") Globals.PeerRequestBytes = Full;
            if (full == "bytes of its address") held.BufferCost = Globals.MaxPeerRequestBytesPerIP;
            if (full == "calls of all addresses") Globals.GlobalConnectionCount = Globals.MaxGlobalConnections;
            var counts = (held.BufferCost, Globals.PeerRequestBytes, Globals.GlobalConnectionCount);
            using var judged = new RefusedTransactionPlacesTests.Judgements(Signers[0].Address);

            var watch = Stopwatch.StartNew();
            var transaction = peer.InvokeAsync<string>("SendTxToMempool", Payment(Signers[0], Signers[1].Address));
            var query = peer.InvokeAsync<object?>("GetMasternodes", 1);
            await Task.Delay(1_000);
            Assert.Equal(counts, (held.BufferCost, Globals.PeerRequestBytes, Globals.GlobalConnectionCount));
            Assert.Equal((25, 2, 0), (held.TxSemaphore.CurrentCount, held.QuerySemaphore.CurrentCount, held.ConnectionCount));
            Assert.Equal(0, RequestGate.CountUnderWay); // an exit doesn't wait for it

            Assert.Equal("TFVP", await transaction);
            Assert.Contains("GetMasternodes", (await Assert.ThrowsAsync<HubException>(() => query)).Message); // refused with an error, as before
            Assert.InRange(watch.ElapsedMilliseconds, held.DelayMs - 100, held.DelayMs + 3_000);
            Assert.Equal(0, judged.Begun);
        });

        [Fact]
        public Task WhatACallWasSentWith_IsNotKept_WhileItsAnswerWaits() => WithAPeer(async peer =>
        {
            await Start();
            AtItsLongestPause();
            Globals.PeerRequestBytes = Full;
            const int calls = 60, letters = 500_000;
            var large = Payment(Signers[0], Signers[1].Address, new string('a', letters));

            var answers = Enumerable.Range(0, calls).Select(_ => peer.InvokeAsync<string>("SendTxToMempool", large)).ToArray();
            await Task.Delay(2_500);
            Assert.InRange(answers.Count(a => !a.IsCompleted), calls / 2, calls); // the most of them wait
            var waiting = GC.GetTotalMemory(forceFullCollection: true);
            Assert.All(await Task.WhenAll(answers), a => Assert.Equal("TFVP", a));
            var kept = waiting - GC.GetTotalMemory(forceFullCollection: true); // (the buffers it all came through stay with their pool)
            Assert.True(kept < calls * 2L * letters / 4, $"{kept / 1_000_000} MB kept of {calls * 2L * letters / 1_000_000}");
        });

        /// <summary>Beside a block such answers wait for its end, as the places of refused transactions do: many open calls do not come back again and again meanwhile.</summary>
        [Fact]
        public Task WhileABlockIsUnderWay_CallsWithoutRoomWaitForItsEnd() => WithAPeer(async peer =>
        {
            await Start();
            AtItsLongestPause().DelayLevel = 1;
            Globals.PeerRequestBytes = Full;
            var payment = Payment(Signers[0], Signers[1].Address);
            Task<string>[] answers;
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                answers = Enumerable.Range(0, 50).Select(_ => peer.InvokeAsync<string>("SendTxToMempool", payment)).ToArray();
                await Task.Delay(MessageLock.RefusedPlaceMs + 1_500);
                Assert.DoesNotContain(answers, a => a.IsCompleted);
                Assert.Equal(Globals.LastBlock.Height, await peer.InvokeAsync<long>("SendBlockHeight")); // the connection is still read
            }
            finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }
            Assert.All(await Task.WhenAll(answers).WaitAsync(TimeSpan.FromSeconds(3)), a => Assert.Equal("TFVP", a));
        });

        [Fact]
        public Task ASenderTurnedAwayForWantOfRoom_GetsItsTransactionIn_OnceThereIsRoom() => WithAPeer(async peer =>
        {
            await Start();
            var sender = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 100M, Nonce = 0 });
            var payment = Payment(sender, Signers[1].Address);
            Globals.PeerRequestBytes = Full;
            var watch = Stopwatch.StartNew();
            Assert.Equal("TFVP", await peer.InvokeAsync<string>("SendTxToMempool", payment));
            Assert.InRange(watch.ElapsedMilliseconds, 0, 1_000); // one that seldom calls has no pause
            Globals.PeerRequestBytes = 0;
            Assert.Equal("ATMP", await peer.InvokeAsync<string>("SendTxToMempool", payment));
            Assert.NotNull(TransactionData.GetPool().FindOne(x => x.Hash == payment.Hash));
        });
    }
}
