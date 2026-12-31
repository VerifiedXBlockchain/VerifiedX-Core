using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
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
    /// The places an address has for its transactions at this node's hubs (MessageLock.TxSemaphore): one that was refused keeps its place for a while and while a block is
    /// applied, so many open calls are judged no faster than as many as there are places. Those that are taken give theirs back at once. Through the hubs' own methods.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class RefusedTransactionPlacesTests : BtcAttestTestBase
    {
        private const int Places = 25, OpenCalls = 200;

        public RefusedTransactionPlacesTests() : base(realMainnetRules: false)
        {
            Globals.MessageLocks.Clear();
            Globals.BannedIPs ??= new();
        }

        internal static HubCallerContext Caller(string ip, CancellationToken ends = default)
        {
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse(ip));
            features.Set(connection.Object);
            var context = new Mock<HubCallerContext>();
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            context.Setup(x => x.ConnectionAborted).Returns(ends);
            return context.Object;
        }

        private static Task<string> Send(string hub, HubCallerContext caller, Transaction tx) => hub switch
        {
            "validator" => new P2PValidatorServer { Context = caller }.SendTxToMempoolVals(tx),
            "caster" => new P2PBlockcasterServer { Context = caller }.SendTxToMempool(tx),
            _ => new P2PServer { Context = caller }.SendTxToMempool(tx),
        };

        private Transaction Payment(V from, decimal amount)
        {
            var tx = new Transaction { Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = Signers[1].Address, Amount = amount.ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        private static V Funded()
        {
            var sender = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 100M, Nonce = 0 });
            return sender;
        }

        /// <summary>Sends a transaction from <paramref name="calls"/> calls open at once, each again as soon as it is answered, until stopped. Tells of each answer.</summary>
        internal static Task Keep(int calls, string ip, Func<HubCallerContext, Task<string>> send, Action<string> answered, CancellationToken stop)
        {
            var caller = Caller(ip);
            return Keep(calls, () => caller, send, answered, stop);
        }

        /// <summary>As above, each time from the caller <paramref name="next"/> names.</summary>
        internal static Task Keep(int calls, Func<HubCallerContext> next, Func<HubCallerContext, Task<string>> send, Action<string> answered, CancellationToken stop) =>
            Task.WhenAll(Enumerable.Range(0, calls).Select(_ => Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested) answered(await send(next()));
            })));

        /// <summary>Waits for the calls still open once their senders have stopped: each gets a place at once.</summary>
        internal static async Task End(Task sending, CancellationTokenSource? stop = null)
        {
            stop?.Cancel();
            while (!sending.IsCompleted)
            {
                foreach (var peer in Globals.MessageLocks.Values)
                    if (peer.TxSemaphore.CurrentCount == 0) peer.TxSemaphore.Release();
                await Task.Delay(1);
            }
            await sending;
            Globals.MessageLocks.Clear();
        }

        private static async Task Until(Func<bool> done, int seconds)
        {
            var watch = Stopwatch.StartNew();
            while (!done() && watch.Elapsed.TotalSeconds < seconds) await Task.Delay(50);
            Assert.True(done(), $"not within {seconds} s");
        }

        [Theory]
        [InlineData("node")]
        [InlineData("validator")]
        [InlineData("caster")]
        public async Task ARefusedTransaction_IsAnsweredAtOnce_AndItsPlaceIsFreeAgainLater_ATakenOnesAtOnce(string hub)
        {
            await Start();
            var caller = Caller("172.29.0.1");
            var good = Payment(Funded(), 1M);
            var watch = Stopwatch.StartNew();

            Assert.Equal("TFVP", await Send(hub, caller, Payment(Funded(), 1_000M)));

            Assert.True(watch.ElapsedMilliseconds < MessageLock.RefusedPlaceMs - 1_000, $"answered after {watch.ElapsedMilliseconds} ms");
            var peer = Globals.MessageLocks["172.29.0.1"];
            Assert.Equal((Places - 1, 0, 0), (peer.TxSemaphore.CurrentCount, peer.ConnectionCount, peer.BufferCost)); // the place alone, nothing else of the call
            Assert.Equal("ATMP", await Send(hub, caller, good));
            Assert.Contains(await Send(hub, caller, good), new[] { "ATMP", "AIMP" }); // it waits here already
            Assert.Equal(Places - 1, peer.TxSemaphore.CurrentCount);
            await Until(() => peer.TxSemaphore.CurrentCount == Places, 10);
            Assert.True(watch.ElapsedMilliseconds > MessageLock.RefusedPlaceMs - 500, $"free after {watch.ElapsedMilliseconds} ms");
        }

        [Theory]
        [InlineData("node")]
        [InlineData("validator")]
        [InlineData("caster")]
        public async Task ManyOpenCallsOfRefusedTransactions_AreJudgedNoFasterThanAsManyAsThereArePlaces(string hub)
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            using var stop = new CancellationTokenSource();
            var (answers, others) = (0, 0);
            var watch = Stopwatch.StartNew();

            var sending = Keep(OpenCalls, "172.29.0.2", c => Send(hub, c, refused), a => { if (a != "TFVP") Interlocked.Increment(ref others); Interlocked.Increment(ref answers); }, stop.Token);
            try
            {
                await Task.Delay(MessageLock.RefusedPlaceMs + 2_000);
                var (judged, took) = (Volatile.Read(ref answers), watch.ElapsedMilliseconds);
                Assert.InRange(judged, Places, Places * (int)(1 + took / MessageLock.RefusedPlaceMs));
            }
            finally { await End(sending, stop); }
            Assert.Equal(0, others);
            Assert.False(Globals.BannedIPs.ContainsKey("172.29.0.2"));
        }

        /// <summary>A peer passes on many transactions at once, as a validator or a wallet's server does, some of which this node refuses: every good one is taken, after one pause at most.</summary>
        [Theory]
        [InlineData("node", 0)]
        [InlineData("node", 30)]
        [InlineData("validator", 30)]
        public async Task ManyTransactionsAtOnce_AreAllTaken_AndNoneOfTheirSendersCallsIsTurnedAway(string hub, int refused)
        {
            await Start();
            var caller = Caller("172.29.0.3");
            var good = Enumerable.Range(0, 170).Select(i => Payment(Funded(), 1M + i / 1000M)).ToList();
            var bad = Enumerable.Range(0, refused).Select(i => Payment(Funded(), 1_000M + i)).ToList();
            var all = good.Select((tx, i) => (Tx: tx, At: (double)i / good.Count)).Concat(bad.Select((tx, i) => (Tx: tx, At: (double)i / refused))).OrderBy(x => x.At).Select(x => x.Tx).ToList();
            var watch = Stopwatch.StartNew();

            var answers = await Task.WhenAll(all.Select(tx => Task.Run(() => Send(hub, caller, tx))));

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"all answered after {watch.Elapsed}"); // about 8 s: an answer's hold and a pause
            Assert.Equal((good.Count, refused), (answers.Count(a => a == "ATMP"), answers.Count(a => a == "TFVP")));
            var pool = TransactionData.GetPool();
            Assert.All(good, tx => Assert.True(pool.Exists(x => x.Hash == tx.Hash)));
            Assert.False(Globals.BannedIPs.ContainsKey("172.29.0.3"));
        }

        /// <summary>A node that closes waits for the calls it has let in: those that wait for a place get one without a pause, also while a block is applied.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OnceTheNodeCloses_TheCallsStillOpenAreAnsweredWithoutAPause(bool block)
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            var caller = Caller("172.29.0.6");
            var calls = Array.Empty<Task<string>>();
            if (block) await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                calls = Enumerable.Range(0, OpenCalls).Select(_ => Task.Run(() => Send("node", caller, refused))).ToArray();
                await Until(() => calls.Count(c => c.IsCompleted) >= Places, 10);
                var watch = Stopwatch.StartNew();
                ExitBegins();
                var answers = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(watch.ElapsedMilliseconds < MessageLock.RefusedPlaceMs, $"answered after {watch.ElapsedMilliseconds} ms"); // with a pause: seven of them
                Assert.All(answers, a => Assert.Equal("TFVP", a));
                await Until(() => Globals.MessageLocks["172.29.0.6"].TxSemaphore.CurrentCount == Places, 5);
            }
            finally
            {
                if (block) BlockValidatorService.ValidateBlockSemaphore.Release();
                await End(Task.WhenAll(calls));
                NodeShutdown.ResetForTests();
            }
        }

        /// <summary>The calls of a connection that ends stop waiting for a place: what they hold is given back at once, and no place they never had. Those refused before hold their places only.</summary>
        [Theory]
        [InlineData("node")]
        [InlineData("validator")]
        [InlineData("caster")]
        public async Task WhenTheirConnectionEnds_TheCallsThatWaitGiveBackWhatTheyHold(string hub)
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            using var ends = new CancellationTokenSource();
            var caller = Caller("172.29.0.7", ends.Token);
            var before = Globals.PeerRequestBytes;
            var calls = Array.Empty<Task<string>>();
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                calls = Enumerable.Range(0, Places).Select(_ => Task.Run(() => Send(hub, caller, refused))).ToArray();
                await Until(() => calls.All(c => c.IsCompleted), 20);
                var held = Globals.MessageLocks["172.29.0.7"];
                Assert.Equal(0, held.TxSemaphore.CurrentCount); // they keep their places while the block is applied
                Assert.Equal((before, 0), (Globals.PeerRequestBytes, held.BufferCost)); // and nothing else

                calls = Enumerable.Range(0, OpenCalls).Select(_ => Task.Run(() => Send(hub, caller, refused))).ToArray();
                await Until(() => held.BufferCost == OpenCalls * P2PServer.TransactionQueueCost(refused), 20);
                Assert.DoesNotContain(calls, c => c.IsCompleted);
                ends.Cancel();
                await Until(() => calls.All(c => c.IsCompleted), 2);
                Assert.Equal((before, 0, 0), (Globals.PeerRequestBytes, held.BufferCost, held.TxSemaphore.CurrentCount));
            }
            finally
            {
                ends.Cancel();
                BlockValidatorService.ValidateBlockSemaphore.Release();
            }
            await Until(() => Globals.MessageLocks["172.29.0.7"].TxSemaphore.CurrentCount == Places, 10);
            await Task.Delay(300);
            Assert.Equal(Places, Globals.MessageLocks["172.29.0.7"].TxSemaphore.CurrentCount);
        }

        /// <summary>A wallet or a peer that sends one transaction and leaves: it is judged and taken, whether its sender leaves before or while it is judged.</summary>
        [Theory]
        [InlineData("node", true)]
        [InlineData("node", false)]
        [InlineData("validator", true)]
        [InlineData("caster", true)]
        public async Task ATransactionWhoseSenderHasLeft_IsStillTaken_WhenThereIsAPlace(string hub, bool leftBefore)
        {
            await Start();
            var good = Payment(Funded(), 1M);
            using var ends = new CancellationTokenSource();
            if (leftBefore) ends.Cancel();
            void Leaves(string of) => ends.Cancel();
            if (!leftBefore) SignatureService.BeforeVerifyOfForTests += Leaves; // while its signature is checked
            try
            {
                Assert.Equal("ATMP", await Send(hub, Caller("172.29.0.10", ends.Token), good));
                Assert.True(ends.IsCancellationRequested);
                Assert.NotNull(TransactionData.GetPool().FindOne(x => x.Hash == good.Hash));
                Assert.Equal(Places, Globals.MessageLocks["172.29.0.10"].TxSemaphore.CurrentCount);
            }
            finally { SignatureService.BeforeVerifyOfForTests -= Leaves; }
        }

        /// <summary>However much waiting transactions of all addresses hold together, the largest block is still let in.</summary>
        [Fact]
        public async Task WhenTransactionsHoldAllTheyMay_ABlockIsStillLetIn()
        {
            var before = Globals.PeerRequestBytes;
            Globals.PeerRequestBytes = Globals.MaxPeerRequestBytesAllIPs - Globals.PeerRequestBytesForBlocks; // the count, not the memory
            try
            {
                await Assert.ThrowsAsync<HubException>(() => P2PServer.SignalRQueue(Caller("172.29.0.8"), 2_000, SignalRMessageType.Transaction, () => Task.FromResult("ATMP")));
                Assert.True(await P2PServer.SignalRQueue(Caller("172.29.0.9"), 2_100_000, SignalRMessageType.Block, () => Task.FromResult(true)));
                // One address's blocks hold no more than an address may.
                await Assert.ThrowsAsync<HubException>(() => P2PServer.SignalRQueue(Caller("172.29.0.9"), Globals.MaxPeerRequestBytesPerIP + 1, SignalRMessageType.Block, () => Task.FromResult(true)));
            }
            finally { Globals.PeerRequestBytes = before; }
        }

        /// <summary>What an exit does first (NodeShutdown.CloseOnceAsync), and nothing else of it.</summary>
        internal static void ExitBegins()
        {
            const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            typeof(NodeShutdown).GetField("_begun", hidden)!.SetValue(null, true);
            ((TaskCompletionSource)typeof(NodeShutdown).GetField("_begins", hidden)!.GetValue(null)!).TrySetResult();
        }

        [Fact]
        public async Task WhileABlockIsApplied_NoMoreRefusedOnesAreJudgedThanAnAddressHasPlaces_AndAnotherAddressesTransactionIsTaken()
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            var good = Payment(Funded(), 1M);
            using var stop = new CancellationTokenSource();
            var answers = 0;
            var sending = Task.CompletedTask;
            var locked = true;
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                sending = Keep(OpenCalls, "172.29.0.4", c => Send("node", c, refused), _ => Interlocked.Increment(ref answers), stop.Token);
                await Task.Delay(MessageLock.RefusedPlaceMs + 3_000);
                Assert.Equal(Places, Volatile.Read(ref answers));
                Assert.Equal("ATMP", await Send("node", Caller("172.29.0.5"), good));

                BlockValidatorService.ValidateBlockSemaphore.Release();
                locked = false;
                await Until(() => Volatile.Read(ref answers) > Places, 5);
            }
            finally
            {
                if (locked) BlockValidatorService.ValidateBlockSemaphore.Release();
                await End(sending, stop);
            }
        }
    }
}
