using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethereum.Hex.HexTypes;
using Nethereum.RPC.Eth.DTOs;
using VerifiedXCore.Bitcoin.Services;
using Xunit;
using static VerifiedXCore.Tests.FakeBaseRpc;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A read of Base whose answer is read as it arrives ends at its deadline however the provider stops: a provider that
    /// sends its headers and half its answer and then nothing more, holding the connection open, or one whose connection
    /// drops halfway through. The deadline used to end only the wait for the headers: the reads of the body below the
    /// JSON reader were given no token, so such a read waited for as long as the provider held the connection. Each of
    /// the three reads (a block's logs, a receipt's logs, a block's transactions) is driven against a provider on
    /// loopback, and so is a read through the RPC library's own client, which buffers its answer within its time limit.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BaseProviderAnswerBodyTests : BaseProviderTestBase
    {
        private const string Tx = "0xcccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(15);
        private readonly TimeSpan _priorTimeout = BaseRpc.RpcTimeout;

        public BaseProviderAnswerBodyTests() => BaseRpc.RpcTimeout = Deadline;

        public override void Dispose()
        {
            BaseRpc.RpcTimeout = _priorTimeout;
            base.Dispose();
        }

        public enum StreamedRead { BlockLogs, ReceiptLogs, BlockTransactions }

        private static string MethodOf(StreamedRead read) => read switch
        {
            StreamedRead.BlockLogs => "eth_getLogs",
            StreamedRead.ReceiptLogs => "eth_getTransactionReceipt",
            _ => "eth_getBlockByNumber",
        };

        private static NewFilterInput OneBlock() => new()
        {
            FromBlock = new BlockParameter(new HexBigInteger(900)), ToBlock = new BlockParameter(new HexBigInteger(900)), Address = new[] { Contract },
        };

        /// <summary>The read, as the burn watch makes it; the count of what it read.</summary>
        private static async Task<int> Read(StreamedRead read, string url, CancellationToken until = default) => read switch
        {
            StreamedRead.BlockLogs => (await BaseRpc.StreamedLogsAsync<FilterLog>(url, OneBlock(), 1024 * 1024, log => log, until)).Count,
            StreamedRead.ReceiptLogs => (await BaseRpc.StreamedReceiptLogsAsync<FilterLog>(url, Tx, 1024 * 1024, log => log, until)).Logs.Count,
            _ => (await BaseRpc.StreamedBlockTransactionsAsync(url, 900, 1024 * 1024, until)).Transactions.Count,
        };

        /// <summary>A provider serving one burn in block 900, with a destination long enough that half its answers is well past their headers.</summary>
        private FakeBaseRpc ProviderWithABurn()
        {
            var p = Providers(1)[0];
            p.AddBurn(Tx, Contract, vfxExit: false, 30_000, "tb1q" + new string('q', 8 * 1024));
            return p;
        }

        /// <summary>Waits for <paramref name="call"/> at most <see cref="LongestWait"/>, and returns what it threw (null: nothing) and how long it took.</summary>
        private static async Task<(Exception? Thrown, TimeSpan Took)> Ended(Func<Task> call)
        {
            var clock = Stopwatch.StartNew();
            var running = call();
            var first = await Task.WhenAny(running, Task.Delay(LongestWait));
            Assert.True(ReferenceEquals(first, running), $"the read was still waiting after {LongestWait}");
            var thrown = await Record.ExceptionAsync(() => running);
            return (thrown, clock.Elapsed);
        }

        [Theory]
        [InlineData(StreamedRead.BlockLogs)]
        [InlineData(StreamedRead.ReceiptLogs)]
        [InlineData(StreamedRead.BlockTransactions)]
        public async Task AProviderThatFallsSilentHalfwayThroughItsAnswer_FailsTheRead_AtTheDeadline(StreamedRead read)
        {
            var p = ProviderWithABurn();
            Assert.Equal(1, await Read(read, p.Url)); // served whole, it is read

            p.CutBody = (method, _) => method == MethodOf(read) ? BodyCut.StallHalfway : BodyCut.None;
            var (thrown, took) = await Ended(() => Read(read, p.Url));

            Assert.IsAssignableFrom<OperationCanceledException>(thrown);
            Assert.True(took >= Deadline - TimeSpan.FromMilliseconds(100), $"the read ended after {took}, before its deadline");
            Assert.True(took < Deadline + TimeSpan.FromSeconds(4), $"the read ended after {took}");

            // And the provider is read again once it sends its answers whole.
            p.CutBody = null;
            Assert.Equal(1, await Read(read, p.Url));
        }

        [Theory]
        [InlineData(StreamedRead.BlockLogs)]
        [InlineData(StreamedRead.ReceiptLogs)]
        [InlineData(StreamedRead.BlockTransactions)]
        public async Task AProviderWhoseConnectionDropsHalfwayThroughItsAnswer_FailsTheRead_AtOnce(StreamedRead read)
        {
            var p = ProviderWithABurn();
            p.CutBody = (method, _) => method == MethodOf(read) ? BodyCut.DropHalfway : BodyCut.None;

            var (thrown, took) = await Ended(() => Read(read, p.Url));

            Assert.NotNull(thrown);
            Assert.True(took < Deadline + TimeSpan.FromSeconds(4), $"the read ended after {took}");
            p.CutBody = null;
            Assert.Equal(1, await Read(read, p.Url));
        }

        /// <summary>The caller's own limit (the receipts of a block read within one) ends a silent body too, when it comes before the call's.</summary>
        [Theory]
        [InlineData(StreamedRead.BlockLogs)]
        [InlineData(StreamedRead.ReceiptLogs)]
        [InlineData(StreamedRead.BlockTransactions)]
        public async Task ASilentBody_EndsAtTheCallersOwnLimit_WhenThatComesFirst(StreamedRead read)
        {
            BaseRpc.RpcTimeout = TimeSpan.FromSeconds(60);
            var p = ProviderWithABurn();
            p.CutBody = (method, _) => method == MethodOf(read) ? BodyCut.StallHalfway : BodyCut.None;
            using var until = new CancellationTokenSource(Deadline);

            var (thrown, took) = await Ended(() => Read(read, p.Url, until.Token));

            Assert.IsAssignableFrom<OperationCanceledException>(thrown);
            Assert.True(took < Deadline + TimeSpan.FromSeconds(4), $"the read ended after {took}");
        }

        /// <summary>
        /// The reads made through the RPC library's client (every read of Base but these three) take their answer whole
        /// within the call's time limit: one whose provider falls silent or drops halfway fails that provider's read, and
        /// the others are read.
        /// </summary>
        [Theory]
        [InlineData(BodyCut.StallHalfway)]
        [InlineData(BodyCut.DropHalfway)]
        public async Task AReadThroughTheLibrarysClient_EndsAtTheDeadline_HoweverItsAnswerStops(BodyCut cut)
        {
            var providers = Providers(2);
            foreach (var p in providers) p.AddBurn(Tx, Contract, vfxExit: false, 30_000, "tb1q" + new string('q', 8 * 1024));
            providers[0].CutBody = (method, _) => method == "eth_getLogs" ? cut : BodyCut.None;

            IReadOnlyList<BaseRpc.BaseProviderRead<FilterLog[]>>? reads = null;
            var (thrown, took) = await Ended(async () =>
                reads = await BaseRpc.AuthorizingEachAsync(providers.Select(p => p.Url), web3 => web3.Eth.Filters.GetLogs.SendRequestAsync(OneBlock())));

            Assert.Null(thrown);
            Assert.True(took < Deadline + TimeSpan.FromSeconds(4), $"the read ended after {took}");
            Assert.False(reads![0].Read);
            Assert.True(reads[1].Read, reads[1].Reason);
            Assert.Single(reads[1].Value!);
        }
    }
}
