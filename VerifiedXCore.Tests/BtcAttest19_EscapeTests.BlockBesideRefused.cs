using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Extensions;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>
        /// Five addresses keep two hundred calls open each and send a withdrawal request that is refused again and again. A peer's block of requests is judged and applied, and
        /// meanwhile no more of theirs are judged than were under way or had an answer coming: two for each of their places.
        /// </summary>
        [Fact]
        public async Task ABlockOfRequests_IsApplied_WhileFiveAddressesKeepManyCallsOpenWithRefusedOnes()
        {
            const int addresses = 5, calls = 200, places = 25;
            using var stop = new CancellationTokenSource();
            var sending = Task.CompletedTask;
            try
            {
                Globals.MessageLocks.Clear();
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Transfer(vault.Uid, 0.3M));
                await Apply(Tip + 1);
                var refused = Request(vault.Uid, 1_000M);
                var block = Enumerable.Range(0, 100).Select(_ => Request(vault.Uid, 0.0001M, from: _holder)).ToArray();
                var answers = 0;
                sending = Task.WhenAll(Enumerable.Range(1, addresses).Select(a => RefusedTransactionPlacesTests.Keep(calls, $"172.29.1.{a}",
                    c => new P2PServer { Context = c }.SendTxToMempool(refused), _ => Interlocked.Increment(ref answers), stop.Token)));
                await Task.Delay(3_000);
                var (before, height) = (Volatile.Read(ref answers), Tip);

                var (taken, why) = await InPeerBlock(NewKey(), block);

                var meanwhile = Volatile.Read(ref answers) - before;
                Assert.True(taken, why);
                Assert.Equal(height + 1, Tip);
                Assert.InRange(before, 1, addresses * places);
                Assert.InRange(meanwhile, 0, 2 * addresses * places);
            }
            finally
            {
                await RefusedTransactionPlacesTests.End(sending, stop);
            }
        }

        /// <summary>
        /// The largest block of requests, while refused transactions come in without end from three hundred addresses, from one host that changes its address, or as pushes
        /// of twenty validators this node has dialled, or one address sends good ones, each judged again when another of its sender's was taken meanwhile: no more of them begin to be judged beside it than may begin beside any block, and those that were under way.
        /// </summary>
        [Theory]
        [InlineData("300 addresses")]
        [InlineData("a host in one IPv6 /64")]
        [InlineData("a host with an IPv6 /48")]
        [InlineData("20 pushing validators")]
        [InlineData("one address with good ones")]
        public async Task ALargeBlock_IsAppliedBesideOnlyAFewOfThePeersTransactions(string senders)
        {
            const int openCalls = 480, underWayAtMost = openCalls;
            using var stop = new CancellationTokenSource();
            var sending = Task.CompletedTask;
            try
            {
                Globals.MessageLocks.Clear();
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                var good = senders == "one address with good ones";
                var holders = Enumerable.Range(0, good ? 8 : 0).Select(_ => NewKey()).ToArray();
                foreach (var to in holders.Prepend(_holder))
                {
                    if (to != _holder) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = to.Address, Balance = 100M, Nonce = 0 });
                    await Mine(Transfer(vault.Uid, to == _holder ? 0.3M : 0.02M, to));
                }
                await Apply(Tip + 1);
                var refused = Request(vault.Uid, 1_000M);
                var block = Enumerable.Range(0, 1_000).Select(_ => Request(vault.Uid, 0.0001M, from: _holder)).ToArray();
                var pushed = Newtonsoft.Json.JsonConvert.SerializeObject(refused) + new string(' ', 20_000);
                var (next, sent) = (0, 0);
                Microsoft.AspNetCore.SignalR.HubCallerContext Next()
                {
                    var i = Interlocked.Increment(ref next);
                    return RefusedTransactionPlacesTests.Caller(senders switch
                    {
                        "one address with good ones" => "172.29.3.1",
                        "300 addresses" => RefusedTransactionPlacesTests.AddressOf(i % 300),
                        "a host in one IPv6 /64" => $"2001:db8:2:1::{i / 25 % 0xffff:x}", // a new one after 25 calls
                        _ => $"2001:db8:3:{i / 25 % 0xffff:x}::1",
                    });
                }
                async Task<string> Ask(Microsoft.AspNetCore.SignalR.HubCallerContext caller)
                {
                    await Task.Delay(1); // the way here
                    var tx = good ? Request(vault.Uid, 0.0001M, from: holders[Interlocked.Increment(ref sent) / 140 % holders.Length]) : refused; // a sender may have 150 waiting
                    try { return await new P2PServer { Context = caller }.SendTxToMempool(tx); }
                    catch (Microsoft.AspNetCore.SignalR.HubException) { await Task.Delay(5); return ""; } // turned away
                }
                using var judged = new RefusedTransactionPlacesTests.Judgements(good ? holders.Select(x => x.Address).ToArray() : new[] { refused.FromAddress });
                sending = senders == "20 pushing validators"
                    ? Task.WhenAll(Enumerable.Range(1, 20).Select(v => Task.Run(async () =>
                    {
                        while (!stop.IsCancellationRequested)
                        {
                            await VerifiedXCore.Nodes.ValidatorNode.ProcessData("7777", pushed, $"172.29.2.{v}");
                            await Task.Delay(1);
                        }
                    })))
                    : RefusedTransactionPlacesTests.Keep(good ? 200 : openCalls, Next, Ask, _ => { }, stop.Token);
                stop.CancelAfter(45_000); // without a limit the block would never be through
                await Task.Delay(2_000);
                var (before, height, watch) = (judged.Begun, Tip, System.Diagnostics.Stopwatch.StartNew());

                var ofTheBlock = Task.Run(async () =>
                {
                    await Task.Delay(500);
                    return await new P2PServer { Context = RefusedTransactionPlacesTests.Caller("172.28.0.9") }.SendTxToMempool(block[^1]); // another peer passes it on meanwhile
                });
                var (taken, why) = await InPeerBlock(NewKey(), block);

                var (meanwhile, took) = (judged.Begun - before, watch.ElapsedMilliseconds);
                Assert.True(taken, why);
                Assert.Equal(height + 1, Tip);
                Assert.True(before > 0);
                Assert.True(meanwhile <= RefusedTransactionPlacesTests.MostBesideABlock(took) + underWayAtMost, $"{meanwhile} judged beside a block of {took} ms, {before} before it");
                Assert.NotNull(await ofTheBlock.WaitAsync(TimeSpan.FromSeconds(30)));
            }
            finally
            {
                stop.Cancel();
                await RefusedTransactionPlacesTests.EndWhatWaits();
                await RefusedTransactionPlacesTests.End(sending, stop);
            }
        }
    }
}
