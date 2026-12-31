using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// While a block is judged or applied only a few of the peers' transactions begin to be judged, of all peers together and however they come in. The others wait for its end.
    /// </summary>
    public partial class RefusedTransactionPlacesTests
    {
        private const int AtOnceBesideABlock = 10, NextAfterMs = 200;

        /// <summary>How many may have begun beside a block that has been under way so long.</summary>
        internal static int MostBesideABlock(long ms) => AtOnceBesideABlock + (int)(ms / NextAfterMs) + 1;

        /// <summary>Counts the judgements of some senders' transactions: one signature each.</summary>
        internal sealed class Judgements : IDisposable
        {
            private readonly string[] _senders;
            private int _begun;
            public int Begun => Volatile.Read(ref _begun);
            public Judgements(params string[] senders) { _senders = senders; SignatureService.BeforeVerifyOfForTests += Note; }
            private void Note(string of) { if (_senders.Contains(of)) Interlocked.Increment(ref _begun); }
            public void Dispose() => SignatureService.BeforeVerifyOfForTests -= Note;
        }

        private static async Task<T> WhileABlockIsUnderWay<T>(Func<Task<T>> work)
        {
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try { return await work(); }
            finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }
        }

        internal static string AddressOf(int i) => $"172.30.{i / 250}.{i % 250 + 1}";

        [Theory]
        [InlineData("node")]
        [InlineData("validator")]
        [InlineData("caster")]
        [InlineData("pushed to a validator")]
        [InlineData("pushed to a caster")]
        public async Task BesideABlock_OnlyAFewBegin_OfAllAddressesTogether_AndTheOthersAtItsEnd(string way)
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            using var judged = new Judgements(refused.FromAddress);
            const int addresses = 150;
            var before = (Globals.PeerRequestBytes, Globals.GlobalConnectionCount);
            var sent = await WhileABlockIsUnderWay(async () =>
            {
                var watch = Stopwatch.StartNew();
                var calls = Enumerable.Range(0, addresses).Select(i => Task.Run(() => Bring(way, AddressOf(i), refused))).ToArray();
                await Task.Delay(1_500);
                Assert.InRange(judged.Begun, 1, MostBesideABlock(watch.ElapsedMilliseconds));
                return calls;
            });
            await Until(() => judged.Begun == addresses, 20);
            await Task.WhenAll(sent).WaitAsync(TimeSpan.FromSeconds(20));
            await Until(() => (Globals.PeerRequestBytes, Globals.GlobalConnectionCount) == before, 5);
        }

        /// <summary>What waits for a place or a turn is judged without a pause, as when the node closes. That may take minutes, since some are judged
        /// again and again: it goes on for as long as the bytes that wait get fewer, and ends when they are exactly what they were before.</summary>
        internal static async Task EndWhatWaits(long bytesBefore = 0)
        {
            ExitBegins();
            try
            {
                var (sinceStart, sinceFewer, fewest) = (Stopwatch.StartNew(), Stopwatch.StartNew(), long.MaxValue);
                for (var left = Globals.PeerRequestBytes; left != bytesBefore; left = Globals.PeerRequestBytes)
                {
                    if (left < fewest) { fewest = left; sinceFewer.Restart(); }
                    Assert.True(sinceFewer.Elapsed.TotalSeconds < 60 && sinceStart.Elapsed.TotalMinutes < 5,
                        $"{left} bytes wait, {bytesBefore} before: none fewer for {sinceFewer.Elapsed.TotalSeconds:F0} s, {sinceStart.Elapsed.TotalSeconds:F0} s in all");
                    await Task.Delay(50);
                }
            }
            finally
            {
                NodeShutdown.ResetForTests();
                Globals.MessageLocks.Clear();
            }
        }

        /// <summary>One transaction of a peer's, by a hub method or as a push of a node this one has dialled.</summary>
        private static async Task Bring(string way, string address, Transaction tx)
        {
            if (way == "pushed to a validator") await ValidatorNode.ProcessData("7777", JsonConvert.SerializeObject(tx), address);
            else if (way == "pushed to a caster") await BlockcasterNode.ProcessData("7777", JsonConvert.SerializeObject(tx), address);
            else await Send(way, Caller(address), tx);
        }

        /// <summary>A transaction is judged again when another of its sender's got in meanwhile. Beside a block that takes a turn too.</summary>
        [Fact]
        public async Task BesideABlock_ATransactionThatIsJudgedAgain_WaitsLikeANewOne()
        {
            await Start();
            var sender = Funded();
            var good = Enumerable.Range(1, 25).Select(i => Payment(sender, i * 0.01M)).ToArray();
            await Task.Delay(AtOnceBesideABlock * NextAfterMs); // an earlier test may have used up what begins at once
            var first = Math.Min(AtOnceBesideABlock, PeerTransactionTurns.AtOnce);
            using var together = new Barrier(first);
            var judged = 0;
            TransactionData.BeforeReceivedComparedForTests = () => // each time one is judged
            {
                if (Interlocked.Increment(ref judged) <= first) together.SignalAndWait(5_000); // the first ones are all under way before one gets in
            };
            var calls = Array.Empty<Task<string>>();
            try
            {
                await WhileABlockIsUnderWay(async () =>
                {
                    var watch = Stopwatch.StartNew();
                    calls = good.Select(tx => Task.Run(() => Send("node", Caller(AddressOf(1)), tx))).ToArray();
                    await Task.Delay(1_500);
                    Assert.InRange(Volatile.Read(ref judged), AtOnceBesideABlock, MostBesideABlock(watch.ElapsedMilliseconds));
                    return 0;
                });
            }
            finally { TransactionData.BeforeReceivedComparedForTests = null; }
            Assert.All(await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(30)), said => Assert.Equal("ATMP", said));
        }

        /// <summary>One site with many calls from its IPv6 networks does not take the turns of others, nor do many addresses those of a known validator.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task BesideABlock_TheTurnsGoRound_SoThatAnothersTransactionIsTakenMeanwhile(bool oneSite)
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            var good = Enumerable.Range(0, 3).Select(i => Payment(Funded(), 1M)).ToArray();
            const string validator = "172.28.0.1";
            if (!oneSite) Globals.NetworkValidators["a validator"] = new NetworkValidator { Address = "a validator", IPAddress = validator };
            var calls = Array.Empty<Task<string>>();
            try
            {
                await WhileABlockIsUnderWay(async () =>
                {
                    calls = Enumerable.Range(0, 200).Select(i => Task.Run(() => Send("node", Caller(oneSite ? $"2001:db8:5:{i / 20:x}::1" : AddressOf(i)), refused))).ToArray();
                    await Until(() => calls.Count(c => c.IsCompleted) >= AtOnceBesideABlock, 10); // all that begin at once
                    foreach (var tx in good) Assert.Equal("ATMP", await Send("node", Caller(validator), tx).WaitAsync(TimeSpan.FromSeconds(2)));
                    return 0;
                });
                await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally { Globals.NetworkValidators.TryRemove("a validator", out _); }
        }

        /// <summary>Those that wait hold their bytes and nothing of what a block needs to come in; when their sender leaves, not those either.</summary>
        [Fact]
        public async Task ThoseThatWaitForABlocksEnd_LeaveTheHubsOpenForBlocks_AndGoWithTheirSender()
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            using var judged = new Judgements(refused.FromAddress);
            using var ends = new CancellationTokenSource();
            var before = (Globals.PeerRequestBytes, Globals.GlobalConnectionCount);
            await WhileABlockIsUnderWay(async () =>
            {
                var calls = Enumerable.Range(0, 600).Select(i => Task.Run(() => Send("node", Caller(AddressOf(i / 20), ends.Token), refused))).ToArray();
                await Until(() => Globals.PeerRequestBytes - before.PeerRequestBytes > 500L * P2PServer.TransactionQueueCost(refused), 20);
                await Until(() => Globals.GlobalConnectionCount - before.GlobalConnectionCount < 50, 5); // of the 500 there may be
                Assert.True(await P2PServer.SignalRQueue(Caller("172.28.0.2"), 2_100_000, SignalRMessageType.Block, () => Task.FromResult(true)));
                ends.Cancel();
                await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(5));
                return 0;
            });
            Assert.InRange(judged.Begun, 1, 200);
            Assert.Equal(before, (Globals.PeerRequestBytes, Globals.GlobalConnectionCount));
        }

        /// <summary>However many transactions twenty nodes push beside a block, what they hold leaves the others' calls room, also once they have gone.</summary>
        [Fact]
        public async Task PushesThatWait_LeaveTheOthersCallsRoom()
        {
            await Start();
            var refused = JsonConvert.SerializeObject(Payment(Funded(), 1_000M)) + new string(' ', 100_000);
            var before = Globals.PeerRequestBytes;
            try
            {
                await WhileABlockIsUnderWay(async () =>
                {
                    await Task.WhenAll(Enumerable.Range(1, 20).Select(v => Task.Run(async () =>
                    {
                        for (var i = 0; i < 100; i++) await ValidatorNode.ProcessData("7777", refused, $"172.29.2.{v}");
                    })));
                    Assert.InRange(Globals.PeerRequestBytes - before, 1, 20L * Globals.MaxPeerRequestBytesPerIP / 8);
                    Assert.Equal("ATMP", await Send("node", Caller("172.28.0.6"), Payment(Funded(), 1M)).WaitAsync(TimeSpan.FromSeconds(10)));
                    return 0;
                });
            }
            finally
            {
                await EndWhatWaits(before);
            }
        }

        /// <summary>What this node submits itself does not wait for a block's end, however many of the peers' do.</summary>
        [Fact]
        public async Task ThisNodesOwnTransaction_DoesNotWaitWithThePeers()
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            var own = Enumerable.Range(0, 3).Select(_ => Payment(Funded(), 1M)).ToArray();
            var calls = Array.Empty<Task<string>>();
            await WhileABlockIsUnderWay(async () =>
            {
                calls = Enumerable.Range(0, 100).Select(i => Task.Run(() => Send("node", Caller(AddressOf(i)), refused))).ToArray();
                await Until(() => calls.Count(c => c.IsCompleted) >= AtOnceBesideABlock, 10); // all that begin at once
                var watch = Stopwatch.StartNew();
                foreach (var tx in own)
                    Assert.Equal((null, true), await TransactionData.AdmitSubmitted(tx, async () => await TransactionValidatorService.VerifyTX(tx) is { Item1: false } no ? no.Item2 : null));
                Assert.True(watch.ElapsedMilliseconds < 1_500, $"after {watch.ElapsedMilliseconds} ms");
                Assert.Contains(calls, c => !c.IsCompleted);
                return 0;
            });
            await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(30));
        }

        /// <summary>Those that waited begin a few at a time, so that the next block, right behind, does not find all of them under way.</summary>
        [Fact]
        public async Task ABlockRightBehindAnother_FindsOnlyAFewOfThoseThatWaitedUnderWay()
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            using var judged = new Judgements(refused.FromAddress);
            void Slowly(string of) { if (of == refused.FromAddress) Thread.Sleep(400); }
            ThreadPool.GetMinThreads(out var threads, out var ports);
            ThreadPool.SetMinThreads(250, ports); // so that nothing but the turns holds them back
            var calls = Array.Empty<Task<string>>();
            var first = await WhileABlockIsUnderWay(async () =>
            {
                calls = Enumerable.Range(0, 200).Select(i => Task.Run(() => Send("node", Caller(AddressOf(i)), refused))).ToArray();
                await Task.Delay(1_500);
                return judged.Begun;
            });
            SignatureService.BeforeVerifyOfForTests += Slowly;
            var watch = Stopwatch.StartNew();
            try
            {
                await Task.Delay(200);
                await WhileABlockIsUnderWay(async () =>
                {
                    var between = (int)watch.ElapsedMilliseconds; // each takes 400 ms or more
                    await Task.Delay(1_000);
                    var begun = judged.Begun - first;
                    Assert.InRange(begun, 1, 25 * (1 + between / 400) + MostBesideABlock((int)watch.ElapsedMilliseconds));
                    return 0;
                });
            }
            finally { SignatureService.BeforeVerifyOfForTests -= Slowly; ThreadPool.SetMinThreads(threads, ports); }
            await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(30));
        }

        /// <summary>A block that is refused is under way no longer than one that is taken.</summary>
        [Fact]
        public async Task AfterARefusedBlock_ThePeersTransactionsAreJudgedAtOnce()
        {
            await Start();
            var (taken, _) = await InPeerBlock(NewKey(), Payment(Funded(), 1_000M));
            Assert.False(taken);
            var good = Enumerable.Range(0, 60).Select(_ => Payment(Funded(), 1M)).ToArray();
            var watch = Stopwatch.StartNew();
            var answers = await Task.WhenAll(good.Select((tx, i) => Task.Run(() => Send("node", Caller(AddressOf(i)), tx))));
            Assert.All(answers, a => Assert.Equal("ATMP", a));
            Assert.True(watch.ElapsedMilliseconds < 5_000, $"after {watch.ElapsedMilliseconds} ms"); // beside a block: ten seconds
        }

        /// <summary>
        /// Block after block, each under way ten times as long as the pause behind it, while two hundred addresses send refused transactions without end: those a validator
        /// and another peer pass on are taken all the same.
        /// </summary>
        [Fact]
        public async Task BlockAfterBlock_ThePoolStillGetsTheOthersTransactions()
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            const string validator = "172.28.0.1", other = "172.28.0.3";
            var good = Enumerable.Range(0, 60).Select(i => Payment(Funded(), 1M)).ToArray();
            using var stop = new CancellationTokenSource();
            var next = 0;
            Globals.NetworkValidators["a validator"] = new NetworkValidator { Address = "a validator", IPAddress = validator };
            var sending = Keep(400, () => Caller(AddressOf(Interlocked.Increment(ref next) % 200)), c => Send("node", c, refused), _ => { }, stop.Token);
            var blocks = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    await WhileABlockIsUnderWay(async () => { await Task.Delay(2_000); return 0; });
                    await Task.Delay(200);
                }
            });
            try
            {
                await Task.Delay(1_000);
                var watch = Stopwatch.StartNew();
                var answers = good.Select((tx, i) => Task.Run(() => Send("node", Caller(i % 2 == 0 ? validator : other), tx))).ToArray();
                await Task.Delay(12_000);
                var (ofTheValidator, ofTheOther) = (answers.Where((a, i) => i % 2 == 0 && a.IsCompleted).Count(), answers.Where((a, i) => i % 2 == 1 && a.IsCompleted).Count());
                Assert.True(ofTheValidator >= 25 && ofTheOther >= 3, $"{ofTheValidator} and {ofTheOther} of 30 each after {watch.Elapsed}");
                stop.Cancel();
                Assert.All(await Task.WhenAll(answers).WaitAsync(TimeSpan.FromSeconds(30)), a => Assert.Equal("ATMP", a));
            }
            finally
            {
                stop.Cancel();
                await blocks;
                await End(sending, stop);
                Globals.NetworkValidators.TryRemove("a validator", out _);
            }
        }

        /// <summary>A node's pushes are judged at its address's places, as those it sends to the hubs: refused ones no faster, good ones all.</summary>
        [Theory]
        [InlineData("pushed to a validator")]
        [InlineData("pushed to a caster")]
        public async Task PushedTransactions_AreJudgedAtThePlacesOfTheirAddress(string way)
        {
            await Start();
            var refused = Payment(Funded(), 1_000M);
            var good = Enumerable.Range(0, 60).Select(_ => Payment(Funded(), 1M)).ToArray();
            using var judged = new Judgements(refused.FromAddress);
            var before = Globals.PeerRequestBytes;
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 60; i++) await Bring(way, "172.28.0.4", refused);
            await Task.Delay(1_000);
            Assert.InRange(judged.Begun, 1, Places * (int)(1 + watch.ElapsedMilliseconds / MessageLock.RefusedPlaceMs));
            foreach (var tx in good) await Bring(way, "172.28.0.5", tx);
            var pool = TransactionData.GetPool();
            await Until(() => good.All(tx => pool.Exists(x => x.Hash == tx.Hash)), 10);
            await Until(() => judged.Begun == 60 && Globals.PeerRequestBytes == before, 20);
        }
    }
}
