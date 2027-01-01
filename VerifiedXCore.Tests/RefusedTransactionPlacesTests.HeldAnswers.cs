using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A call that has run and whose answer only waits out its address's pause does not count among the running calls of all
    /// peers (Globals.MaxGlobalConnections): many addresses' held answers leave the others' calls room. It keeps its
    /// address's place, its count there and its bytes until it is answered.
    /// </summary>
    public partial class RefusedTransactionPlacesTests
    {
        private static MessageLock AtItsLongestPause(string ip) => Globals.MessageLocks[RemoteIp.Source(ip)] =
            new MessageLock { DelayLevel = MessageLock.MaxDelayLevel, LastRequestTime = TimeUtil.GetMillisecondTime() };

        /// <summary>Does <paramref name="work"/> while the answers to refused transactions of 21 addresses are held: more than may run at once.</summary>
        private async Task WhileAnswersAreHeld(Func<Task> work)
        {
            var before = (Globals.PeerRequestBytes, Globals.GlobalConnectionCount);
            var refused = Payment(Funded(), 1_000M);
            var flood = Enumerable.Range(0, 21).Select(AddressOf).ToList();
            using var judged = new Judgements(refused.FromAddress);
            foreach (var ip in flood) AtItsLongestPause(ip);
            var calls = flood.SelectMany(ip => Enumerable.Range(0, Places).Select(_ => Task.Run(() => Send("node", Caller(ip), refused)))).ToArray();
            try
            {
                // Every call has been judged, or was answered at once for want of room: only the answers of those judged are left to give.
                await Until(() => judged.Begun + calls.Count(call => call.IsCompleted) >= calls.Length && PeerTransactionTurns.Waiting == 0, 10);
                Assert.True(calls.Count(call => !call.IsCompleted) >= Globals.MaxGlobalConnections, "their answers are no longer held");
                await work();
            }
            finally { await Task.WhenAll(calls); }
            Assert.All(calls, call => Assert.Equal("TFVP", call.Result));
            Assert.Equal(before, (Globals.PeerRequestBytes, Globals.GlobalConnectionCount));
        }

        [Theory]
        [InlineData("node")]
        [InlineData("validator")]
        [InlineData("caster")]
        public async Task HeldAnswersOfManyAddresses_LeaveAnotherAddressesTransactionRoom(string hub)
        {
            await Start();
            var good = Payment(Funded(), 1M);
            await WhileAnswersAreHeld(async () => Assert.Equal("ATMP", await Send(hub, Caller("172.28.5.1"), good).WaitAsync(TimeSpan.FromSeconds(5))));
        }

        /// <summary>Beside them a known validator, a caster, five nodes behind one address, a question and a block are all served.</summary>
        [Fact]
        public async Task BesideHeldAnswersOfManyAddresses_OrdinaryTrafficIsServed()
        {
            await Start();
            const string validator = "172.28.5.2", caster = "172.28.5.3", shared = "172.28.5.4";
            var priorCasters = Globals.BlockCasters;
            Globals.NetworkValidators["a validator"] = new NetworkValidator { Address = "a validator", IPAddress = validator };
            Globals.BlockCasters = new ConcurrentBag<Peers> { new() { ValidatorAddress = "a caster", PeerIP = caster } };
            var ofNodes = Enumerable.Range(0, 5).Select(_ => Enumerable.Range(0, 3).Select(_ => Payment(Funded(), 1M)).ToArray()).ToArray();
            var (ofValidator, ofCaster) = (Payment(Funded(), 1M), Payment(Funded(), 1M));
            try
            {
                await WhileAnswersAreHeld(async () =>
                {
                    var answers = new List<Task<string>> { Send("caster", Caller(validator), ofValidator), Send("validator", Caller(caster), ofCaster) };
                    foreach (var payments in ofNodes)
                    {
                        var node = Caller(shared);
                        answers.AddRange(payments.Select(tx => Send("node", node, tx)));
                    }
                    Assert.True(await P2PServer.SignalRQueue(Caller("172.28.5.5"), 2_100_000, SignalRMessageType.Block, () => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.True(await P2PServer.SignalRQueue(Caller("172.28.5.5"), 1_024, SignalRMessageType.Query, () => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.All(await Task.WhenAll(answers).WaitAsync(TimeSpan.FromSeconds(10)), answer => Assert.Equal("ATMP", answer));
                });
            }
            finally
            {
                Globals.NetworkValidators.TryRemove("a validator", out _);
                Globals.BlockCasters = priorCasters;
            }
        }

        [Fact]
        public async Task AHeldAnswer_KeepsItsAddressesPlaceAndBytes_UntilItIsGiven()
        {
            await Start();
            const string ip = "172.28.5.6";
            var refused = Payment(Funded(), 1_000M);
            var cost = P2PServer.TransactionQueueCost(refused);
            var before = (Bytes: Globals.PeerRequestBytes, Running: Globals.GlobalConnectionCount);
            var peer = AtItsLongestPause(ip);
            using var judged = new Judgements(refused.FromAddress);

            var watch = Stopwatch.StartNew();
            var calls = Enumerable.Range(0, Places + 5).Select(_ => Task.Run(() => Send("node", Caller(ip), refused))).ToArray();
            await Until(() => judged.Begun >= Places && peer.BufferCost == (Places + 5) * cost && Globals.GlobalConnectionCount == before.Running, 3);
            Assert.Equal((0, Places, (Places + 5) * cost), (peer.TxSemaphore.CurrentCount, peer.ConnectionCount, peer.BufferCost));
            Assert.Equal(before.Bytes + (Places + 5) * cost, Globals.PeerRequestBytes);
            await Task.WhenAny(calls);
            Assert.True(watch.ElapsedMilliseconds >= peer.DelayMs - 100, $"answered after {watch.ElapsedMilliseconds} ms");

            Assert.All(await Task.WhenAll(calls), answer => Assert.Equal("TFVP", answer));
            Assert.Equal((0, 0, before.Bytes), (peer.ConnectionCount, peer.BufferCost, Globals.PeerRequestBytes));
        }

        /// <summary>The ceiling is that of the calls that run: with as many as may, the next is refused, and there is room once they have run.</summary>
        [Fact]
        public async Task AsManyCallsAsMayRun_LeaveNoRoom_UntilTheyHaveRun()
        {
            var ends = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (most, before) = (Globals.MaxGlobalConnections, Globals.GlobalConnectionCount);
            var running = Enumerable.Range(0, most - before).Select(i =>
                P2PServer.SignalRQueue(Caller(AddressOf(i / Places)), 1_024, SignalRMessageType.Transaction, () => ends.Task)).ToArray();
            Task<string> Another(int i) => P2PServer.SignalRQueue(Caller($"172.28.6.{i}"), 1_024, SignalRMessageType.Transaction, () => Task.FromResult("ATMP"));
            try
            {
                Assert.Equal(most, Globals.GlobalConnectionCount);
                await Assert.ThrowsAsync<HubException>(() => Another(1));

                ends.SetResult("TFVP");
                await Until(() => Globals.GlobalConnectionCount == before, 2);
                Assert.Contains(running, call => !call.IsCompleted);                              // their answers are held
                Assert.Equal("ATMP", await Another(2));
            }
            finally
            {
                ends.TrySetResult("TFVP");
                await Task.WhenAll(running);
            }
        }
    }
}
