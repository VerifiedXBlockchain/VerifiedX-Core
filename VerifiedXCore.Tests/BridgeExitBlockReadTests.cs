using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Nethereum.Util;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// How the burn watch reads a Base block. A block the providers cannot serve while they serve the next is not passed
    /// over: the cursor reads on past it, and the block is read again on its own until the providers serve it, so a burn
    /// in it is taken then. And what one provider serves outside the blocks it was asked for is not taken from it: its
    /// answer does not stop the watch, and its block numbers are not kept with a burn. Driven through the watch's own
    /// poll against providers on loopback.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeExitBlockReadTests : BaseProviderTestBase
    {
        private const string BtcDestination = "tb1qblockreaddestination0000000000000000000";
        private static readonly string BtcExitTopic = "0x" + Sha3Keccack.Current.CalculateHash("BTCExitBurned(address,uint256,string,uint256)");

        private readonly bool _priorIsChainSynced = Globals.IsChainSynced;
        private readonly bool _priorIsResyncing = Globals.IsResyncing;
        private readonly bool _priorStopAllTimers = Globals.StopAllTimers;
        private readonly ConcurrentBag<Peers> _priorBlockCasters = Globals.BlockCasters;
        private readonly Func<string, bool, (bool Ok, BaseBridgeService.BurnEventInfo? Info, string Reason)>? _priorBurnEvents = BaseBridgeService.BurnEventsForTests;
        private readonly long _priorRetrySeconds = BaseBridgeExitWatchService.UnreadRetrySeconds;
        private readonly long _priorOneBlockAnswerBytes = BaseRpc.MaxOneBlockAnswerBytes;
        private readonly List<string> _burns = new();

        public BridgeExitBlockReadTests()
        {
            Globals.IsBlockCaster = true;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            Globals.BlockCasters = new ConcurrentBag<Peers>(); // no peer is sent anything
            // A round started for a burn stops at its look-up and waits, without a network.
            BaseBridgeService.BurnEventsForTests = (_, _) => (false, null, $"{BaseBridgeService.NotYetOnBase}: test");
            BaseBridgeExitWatchService.ResetRetakesForTests();
            BaseBridgeExitWatchService.UnreadRetrySeconds = 0; // a block kept to be read again is read every other poll
        }

        public override void Dispose()
        {
            foreach (var burn in _burns) Records.TryRemove(burn, out _);
            BaseRpc.MaxOneBlockAnswerBytes = _priorOneBlockAnswerBytes;
            BaseBridgeExitWatchService.UnreadRetrySeconds = _priorRetrySeconds;
            BaseBridgeExitWatchService.ResetRetakesForTests();
            BaseBridgeService.BurnEventsForTests = _priorBurnEvents;
            Globals.BlockCasters = _priorBlockCasters;
            Globals.StopAllTimers = _priorStopAllTimers;
            Globals.IsResyncing = _priorIsResyncing;
            Globals.IsChainSynced = _priorIsChainSynced;
            base.Dispose();
        }

        private static ConcurrentDictionary<string, ProcessedBurnRecord> Records =>
            (ConcurrentDictionary<string, ProcessedBurnRecord>)typeof(BurnExitConsensusService)
                .GetField("_processedBurns", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        private static BridgeExitSyncState Cursor => BridgeExitSyncState.GetOrCreate();

        private string Burn()
        {
            var id = NewBurn();
            _burns.Add(id);
            return id;
        }

        private static bool Taken(string burn) => ProcessedBurnForTests(burn) != null;

        /// <summary>Polls at least once, and until the cursor reaches <paramref name="block"/>; returns the burns taken.</summary>
        private static async Task<int> PollUntil(long block, int maxPolls)
        {
            var taken = 0;
            for (var i = 0; i < maxPolls && (i == 0 || Cursor.LastScannedBlock < block); i++)
                taken += (await BaseBridgeExitWatchService.PollOnce()).Processed;
            Assert.Equal(block, Cursor.LastScannedBlock);
            return taken;
        }

        private static async Task Poll(int times)
        {
            for (var i = 0; i < times; i++) await BaseBridgeExitWatchService.PollOnce();
        }

        /// <summary>Whether an eth_getLogs filter asks for a range that holds <paramref name="block"/>.</summary>
        private static bool Covers(JArray args, long block)
        {
            var filter = (JObject)args[0]!;
            return Convert.ToInt64(filter["fromBlock"]!.ToString(), 16) <= block && block <= Convert.ToInt64(filter["toBlock"]!.ToString(), 16);
        }

        /// <summary>Whether an eth_getLogs filter asks for Bitcoin-exit burns.</summary>
        private static bool AsksForBtcExits(JObject filter) =>
            (filter["topics"] as JArray)?.FirstOrDefault() is { } first
            && (first is JArray any ? any.Any(t => string.Equals(t.ToString(), BtcExitTopic, StringComparison.OrdinalIgnoreCase))
                : string.Equals(first.ToString(), BtcExitTopic, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The providers refuse the burn logs of any range holding <paramref name="block"/>, and the receipts of its
        /// transactions, while <paramref name="refusing"/> says so (with <paramref name="receiptsToo"/>), and answer every other query.
        /// </summary>
        private static void RefuseLogsOf(IEnumerable<FakeBaseRpc> providers, long block, Func<bool> refusing, bool receiptsToo = true)
        {
            foreach (var p in providers)
                p.On = (method, args) =>
                {
                    if (method == "eth_getLogs" && refusing() && Covers(args, block) && ((JObject)args[0]!)["topics"] != null)
                        throw new InvalidOperationException("the provider cannot answer this query");
                    if (receiptsToo && method == "eth_getTransactionReceipt" && refusing() && p.Receipts.TryGetValue(args[0]!.ToString(), out var receipt)
                        && Convert.ToInt64(receipt["blockNumber"]!.ToString(), 16) == block)
                        throw new InvalidOperationException("the provider cannot answer this query");
                    return null;
                };
        }

        /// <summary>
        /// A block's burns read from its receipts are read within one time limit, the block's answer and every receipt's
        /// together: a provider slow to give the last receipt fails the read once the limit is passed, not a call's own
        /// limit after it.
        /// </summary>
        [Fact]
        public async Task ReadingABlocksReceipts_EndsAtOneTimeLimit_ThoughTheLastReceiptIsSlow()
        {
            const long b = 3_600_000;
            var all = Providers(1);
            all.At(b + 20);
            var burns = Enumerable.Range(0, 4).Select(_ => Burn()).ToList();
            foreach (var burn in burns) all.AddBurn(burn, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: b);
            all[0].On = (method, args) =>
            {
                if (method == "eth_getTransactionReceipt" && string.Equals(args[0]!.ToString(), burns[^1], StringComparison.OrdinalIgnoreCase))
                    System.Threading.Thread.Sleep(TimeSpan.FromSeconds(8));
                return null;
            };
            var prior = BaseBridgeExitWatchService.ReceiptsReadLimit;
            BaseBridgeExitWatchService.ReceiptsReadLimit = TimeSpan.FromSeconds(2);
            try
            {
                var web3 = new Nethereum.Web3.Web3(all[0].Url);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    BaseBridgeExitWatchService.BurnsFromReceiptsAsync(all[0].Url, web3, b, BaseBridgeService.ContractAddress, BaseBridgeService.ContractAddress));
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the read took {clock.Elapsed}");

                // Within the limit, the same receipts are read whole.
                all[0].On = null;
                var (_, btc) = await BaseBridgeExitWatchService.BurnsFromReceiptsAsync(all[0].Url, web3, b, BaseBridgeService.ContractAddress, BaseBridgeService.ContractAddress);
                Assert.Equal(4, btc.Count);
            }
            finally { BaseBridgeExitWatchService.ReceiptsReadLimit = prior; }
        }

        /// <summary>
        /// The same limit holds when the provider sends the last receipt's headers and half its body, then nothing more
        /// while it holds the connection open: the read fails once the limit is passed, not when the provider lets go.
        /// </summary>
        [Fact]
        public async Task ReadingABlocksReceipts_EndsAtOneTimeLimit_ThoughTheLastReceiptFallsSilentHalfway()
        {
            const long b = 3_650_000;
            var all = Providers(1);
            all.At(b + 20);
            var burns = Enumerable.Range(0, 4).Select(_ => Burn()).ToList();
            foreach (var burn in burns) all.AddBurn(burn, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: b);
            all[0].CutBody = (method, args) => method == "eth_getTransactionReceipt" && string.Equals(args[0]!.ToString(), burns[^1], StringComparison.OrdinalIgnoreCase)
                ? FakeBaseRpc.BodyCut.StallHalfway : FakeBaseRpc.BodyCut.None;
            var priorLimit = BaseBridgeExitWatchService.ReceiptsReadLimit;
            var priorTimeout = BaseRpc.RpcTimeout;
            BaseBridgeExitWatchService.ReceiptsReadLimit = TimeSpan.FromSeconds(2);
            BaseRpc.RpcTimeout = TimeSpan.FromSeconds(60); // the read's one limit ends it, not the call's own
            try
            {
                var web3 = new Nethereum.Web3.Web3(all[0].Url);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var read = BaseBridgeExitWatchService.BurnsFromReceiptsAsync(all[0].Url, web3, b, BaseBridgeService.ContractAddress, BaseBridgeService.ContractAddress);
                Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(15))));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), $"the read took {clock.Elapsed}");

                all[0].CutBody = null;
                var (_, btc) = await BaseBridgeExitWatchService.BurnsFromReceiptsAsync(all[0].Url, web3, b, BaseBridgeService.ContractAddress, BaseBridgeService.ContractAddress);
                Assert.Equal(4, btc.Count);
            }
            finally
            {
                BaseBridgeExitWatchService.ReceiptsReadLimit = priorLimit;
                BaseRpc.RpcTimeout = priorTimeout;
            }
        }

        /// <summary>
        /// One of three providers sends the headers and half the body of every answer the watch reads as it arrives (a
        /// block's logs read again on its own, and the receipts it falls back to), then nothing more, holding the
        /// connection open. The poll ends within the calls' deadlines, the burn the other two agree on is taken and its
        /// block cleared, and the next poll runs: the poll before it let go of the watch.
        /// </summary>
        [Fact]
        public async Task AProviderThatFallsSilentHalfwayThroughAnAnswer_DoesNotHoldThePoll_AndTheNextPollRuns()
        {
            const long b = 3_700_000;
            var all = Providers(3);
            all.At(b + 20);
            var state = Cursor;
            state.LastScannedBlock = b - 1;
            BridgeExitSyncState.Save(state);
            await PollUntil(b + 20, maxPolls: 120); // the restart's stretch read, with every provider whole

            // A burn in a block kept to be read again on its own: the one-block read is the one read as it arrives.
            var kept = Burn();
            all.AddBurn(kept, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: b + 5);
            state = Cursor;
            state.UnreadBlocks.Add(b + 5);
            BridgeExitSyncState.Save(state);
            all[0].CutBody = (method, args) =>
                method == "eth_getTransactionReceipt" || (method == "eth_getLogs" && Covers(args, b + 5) && ((JObject)args[0]!)["fromBlock"]!.ToString() == ((JObject)args[0]!)["toBlock"]!.ToString())
                    ? FakeBaseRpc.BodyCut.StallHalfway : FakeBaseRpc.BodyCut.None;
            var priorTimeout = BaseRpc.RpcTimeout;
            BaseRpc.RpcTimeout = TimeSpan.FromSeconds(1);
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var poll = BaseBridgeExitWatchService.PollOnce();
                Assert.True(ReferenceEquals(poll, await Task.WhenAny(poll, Task.Delay(TimeSpan.FromSeconds(20)))), "the poll was still waiting on the silent provider");
                await poll;
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"the poll took {clock.Elapsed}");
                Assert.True(all[0].CallsTo("eth_getTransactionReceipt") > 0, "the silent provider's receipts were never asked for");
                Assert.True(Taken(kept));
                Assert.Empty(Cursor.UnreadBlocks);

                var next = BaseBridgeExitWatchService.PollOnce();
                Assert.True(ReferenceEquals(next, await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(20)))), "the next poll could not start");
                await next;
            }
            finally { BaseRpc.RpcTimeout = priorTimeout; }
        }

        /// <summary>
        /// Every provider refuses the logs of a block holding a burn, as one with more logs than a provider answers at once
        /// is refused, while they serve its transactions' receipts. The cursor reads on past the block and keeps it; read
        /// again, its burn is read from the receipts, taken and kept, and the block is cleared, though no provider ever
        /// serves its logs.
        /// </summary>
        [Fact]
        public async Task ABlockWhoseLogsEveryProviderRefuses_IsReadFromItsReceipts_WhenReadAgain()
        {
            const long b = 3_500_000;
            var all = Providers(2);
            all.At(b + 20);
            var state = Cursor;
            state.LastScannedBlock = b - 1;
            BridgeExitSyncState.Save(state);
            var stuck = Burn();
            var later = Burn();
            all.AddBurn(stuck, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: b + 5);
            all.AddBurn(later, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: b + 12);
            RefuseLogsOf(all, b + 5, () => true, receiptsToo: false);

            await PollUntil(b + 20, maxPolls: 120);
            Assert.True(Taken(later));
            await Poll(2);
            Assert.True(Taken(stuck));
            Assert.Empty(Cursor.UnreadBlocks);
            Assert.Equal(b + 5, Cursor.OpenBurns.Single(o => o.BurnId == stuck).BaseBlock);
            Assert.True(all.All(p => p.CallsTo("eth_getTransactionReceipt") > 0));
        }

        // ── A block the providers cannot serve ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Every provider refuses the logs of the block holding a burn while they serve the blocks after it. The cursor reads
        /// on past the block, and a later burn is taken; the block is kept to be read again, also after a rescan of it fails
        /// again. Once the providers serve it, the scheduled loop reads it: the burn in it is taken and kept for a restart,
        /// the block is cleared, and the cursor reads on to a newer burn.
        /// </summary>
        [Fact]
        public async Task ABlockEveryProviderRefuses_IsNotPassedOver_AndItsBurnIsTakenOnceTheProvidersServeIt()
        {
            const long b = 3_000_000;
            var all = Providers(2);
            all.At(b + 20);
            var state = Cursor;
            state.LastScannedBlock = b - 1 - BaseBridgeExitWatchService.RestartRewindBlocks; // a stretch behind Base, read first
            BridgeExitSyncState.Save(state);
            var stuck = Burn();
            var later = Burn();
            all.AddBurn(stuck, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: b + 5);
            all.AddBurn(later, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: b + 12);
            var refusing = true;
            RefuseLogsOf(all, b + 5, () => refusing);

            // The caster reads the stretch behind Base first, then narrows down to the block.
            await PollUntil(b + 20, maxPolls: 120);
            Assert.True(Taken(later));
            Assert.False(Taken(stuck));
            Assert.Equal(new[] { b + 5 }, Cursor.UnreadBlocks.ToArray());

            // Rescanned and polled long after: still refused, still kept to be read again, once.
            Assert.True(BaseBridgeExitWatchService.RescanFromBlock(b + 5).Success);
            await Poll(60);
            Assert.Equal(b + 20, Cursor.LastScannedBlock);
            Assert.False(Taken(stuck));
            Assert.Equal(new[] { b + 5 }, Cursor.UnreadBlocks.ToArray());

            // The providers serve it, and Base moves on: two rounds of the scheduled loop read the block and the new blocks.
            refusing = false;
            var newer = Burn();
            all.AddBurn(newer, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: b + 25);
            all.At(b + 30);
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            await BaseBridgeExitWatchService.ReadUntilCaughtUpAsync();
            Assert.True(Taken(stuck));
            Assert.True(Taken(newer));
            Assert.Empty(Cursor.UnreadBlocks);
            var kept = Cursor.OpenBurns.Single(o => o.BurnId == stuck);
            Assert.Equal((b + 5, BtcDestination), (kept.BaseBlock, kept.Destination));
            Assert.True(kept.CanBeRetaken);
            Assert.Equal(b + 30, Cursor.LastScannedBlock);
        }

        /// <summary>
        /// The node stops being a caster while a kept block is being read again, so the burn in it is read but neither kept
        /// nor handed on. The block stays kept. The node reads on as a non-caster, far past the stretch a node that becomes
        /// a caster reads back; once it is a caster again, the block is read again and its burn is taken and kept.
        /// </summary>
        [Fact]
        public async Task ABlockReadAgainWhileTheNodeStopsBeingACaster_StaysKept_AndItsBurnIsTakenOnceItIsOneAgain()
        {
            const long b = 9_000_000;
            var all = Providers(2);
            all.At(b + 20);
            var state = Cursor;
            state.LastScannedBlock = b - 1 - BaseBridgeExitWatchService.RestartRewindBlocks; // a stretch behind Base, read first
            BridgeExitSyncState.Save(state);
            var stuck = Burn();
            all.AddBurn(stuck, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: b + 5);
            var refusing = true;
            RefuseLogsOf(all, b + 5, () => refusing);
            await PollUntil(b + 20, maxPolls: 120);
            Assert.Equal(new[] { b + 5 }, Cursor.UnreadBlocks.ToArray());

            // Served now; the node stops being a caster while the block's logs are read again.
            refusing = false;
            var flipped = 0;
            var single = FakeBaseRpc.Hex(b + 5);
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method == "eth_getLogs" && args[0]!["fromBlock"]!.ToString() == single && args[0]!["toBlock"]!.ToString() == single
                        && System.Threading.Interlocked.Exchange(ref flipped, 1) == 0)
                        Globals.IsBlockCaster = false;
                    return null;
                };
            await Poll(2);
            Assert.Equal(1, flipped);
            Assert.False(Globals.IsBlockCaster);
            Assert.False(Taken(stuck));
            Assert.Equal(new[] { b + 5 }, Cursor.UnreadBlocks.ToArray());

            // Not a caster, the node reads on far past the block.
            var far = b + 20 + 2 * BaseBridgeExitWatchService.RestartRewindBlocks;
            all.At(far);
            await PollUntil(far, maxPolls: 40);
            Assert.False(Taken(stuck));
            Assert.Equal(new[] { b + 5 }, Cursor.UnreadBlocks.ToArray());

            // A caster again: the block is read again and its burn taken and kept.
            Globals.IsBlockCaster = true;
            await PollUntil(far, maxPolls: 40);
            await Poll(2);
            Assert.True(Taken(stuck));
            Assert.Empty(Cursor.UnreadBlocks);
            Assert.Equal(b + 5, Cursor.OpenBurns.Single(o => o.BurnId == stuck).BaseBlock);
        }

        /// <summary>
        /// A caster reads far past a block kept to be read again, then stops being a caster. An operator rescans from the
        /// block, and the node, not a caster, reads it and catches up again without keeping or handing on its burn: the
        /// block stays kept. Once the node is a caster again, the block is read again and its burn is taken and kept.
        /// </summary>
        [Fact]
        public async Task ARescanOverAKeptBlock_WhileNotACaster_DoesNotClearIt_AndItsBurnIsTakenOnceACasterAgain()
        {
            const long b = 10_000_000;
            var all = Providers(2);
            all.At(b + 20);
            var state = Cursor;
            state.LastScannedBlock = b - 1 - BaseBridgeExitWatchService.RestartRewindBlocks; // a stretch behind Base, read first
            BridgeExitSyncState.Save(state);
            var stuck = Burn();
            all.AddBurn(stuck, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: b + 5);
            var refusing = true;
            RefuseLogsOf(all, b + 5, () => refusing);
            await PollUntil(b + 20, maxPolls: 120);
            var far = b + 20 + 2 * BaseBridgeExitWatchService.RestartRewindBlocks;
            all.At(far);
            await PollUntil(far, maxPolls: 60);
            Assert.Equal(new[] { b + 5 }, Cursor.UnreadBlocks.ToArray());

            // Not a caster any more; the providers serve the block, and an operator rescans from it.
            Globals.IsBlockCaster = false;
            await Poll(1);
            refusing = false;
            Assert.True(BaseBridgeExitWatchService.RescanFromBlock(b + 5).Success);
            await PollUntil(far, maxPolls: 60);
            Assert.False(Taken(stuck));
            Assert.Equal(new[] { b + 5 }, Cursor.UnreadBlocks.ToArray());

            // A caster again: the block is read again and its burn taken and kept.
            Globals.IsBlockCaster = true;
            await PollUntil(far, maxPolls: 60);
            await Poll(2);
            Assert.True(Taken(stuck));
            Assert.Empty(Cursor.UnreadBlocks);
            Assert.Equal(b + 5, Cursor.OpenBurns.Single(o => o.BurnId == stuck).BaseBlock);
        }

        /// <summary>
        /// A node that is not a caster is rescanned by its operator from a block far behind its cursor, and reads the burn
        /// there without handing it on. Once it becomes a caster, it reads back from where the rescan put the cursor, not
        /// only the usual stretch below where it stood before the rescan, and the burn is taken.
        /// </summary>
        [Fact]
        public async Task ARescanWhileNotACaster_IsReadBackOnceTheNodeBecomesOne()
        {
            const long x = 11_000_000;
            Globals.IsBlockCaster = false;
            var far = x + 2 * BaseBridgeExitWatchService.RestartRewindBlocks;
            var all = Providers(2);
            all.At(far);
            var state = Cursor;
            state.LastScannedBlock = far;
            BridgeExitSyncState.Save(state);
            var burn = Burn();
            all.AddBurn(burn, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: x);
            await Poll(1);

            Assert.True(BaseBridgeExitWatchService.RescanFromBlock(x).Success);
            await PollUntil(far, maxPolls: 60);
            Assert.False(Taken(burn));

            Globals.IsBlockCaster = true;
            await PollUntil(far, maxPolls: 60);
            await CatchUp(); // read back beside the polls, the cursor at the head
            Assert.True(Taken(burn));
            Assert.Equal(far, Cursor.LastScannedBlock);
        }

        /// <summary>
        /// The providers fail every log read for a while (an outage: the cursor waits at its block), then the block at the
        /// cursor once more for each of them, and then serve everything. The burn in that block is taken; the outage's
        /// failures moved the cursor past the block at most, they did not lose it.
        /// </summary>
        [Fact]
        public async Task AnOutage_ThenOneMoreFailureOfTheCursorBlock_DoesNotLoseTheBurnInIt()
        {
            const long b = 4_000_000;
            var all = Providers(2);
            all.At(b - 1);
            var state = Cursor;
            state.LastScannedBlock = b - 1 - BaseBridgeExitWatchService.RestartRewindBlocks; // a stretch behind Base, read first
            BridgeExitSyncState.Save(state);
            var burn = Burn();
            all.AddBurn(burn, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: b);

            // The caster reads the stretch up to the block first; then Base moves on.
            await PollUntil(b - 1, maxPolls: 20);
            all.At(b + 20);
            var outage = true;
            var oneMore = 0;
            foreach (var p in all)
                p.On = (method, args) =>
                {
                    if (method != "eth_getLogs") return null;
                    if (outage) throw new InvalidOperationException("the provider is unavailable");
                    if (Covers(args, b) && ((JObject)args[0]!)["topics"] != null && System.Threading.Interlocked.Increment(ref oneMore) <= 2)
                        throw new InvalidOperationException("the provider is unavailable");
                    return null;
                };
            await Poll(100);
            Assert.Equal(b - 1, Cursor.LastScannedBlock); // nothing is moved past during the outage
            outage = false;

            await PollUntil(b + 20, maxPolls: 10);
            Assert.True(Taken(burn));
            Assert.Equal(b, Cursor.OpenBurns.Single(o => o.BurnId == burn).BaseBlock);
            Assert.Empty(Cursor.UnreadBlocks);
        }

        /// <summary>
        /// 135 Bitcoin-exit burns with 129,028-character destinations and one real burn, all in one Base block, and a real
        /// burn a few blocks later. With the longer answer a one-block read takes, the cursor narrows to the block and
        /// reads it. While a provider's answer for one block is held to <see cref="BaseRpc.MaxAnswerBytes"/>, the block
        /// cannot be read at any span, nor from its receipts, which together are as long: the cursor reads on past it, the
        /// later burn is taken, and the block is read again once the longer answer is taken. Either way the real burn is read and kept for a restart, and
        /// the over-long ones are not kept.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AllTheBurnsOfABlockTooLongForOneAnswer_AreRead_AndTheRealOneIsKept(bool oneBlockAnswerHeldToTheUsualLength)
        {
            const long b = 5_000_000;
            const int count = 135;
            var all = Providers(2);
            all.At(b + 10);
            var state = Cursor;
            state.LastScannedBlock = b - 1;
            BridgeExitSyncState.Save(state);
            var longDestination = "tb1q" + new string('q', 129_024);
            Assert.True((long)count * 2 * longDestination.Length > BaseRpc.MaxAnswerBytes);
            Assert.True((long)count * 2 * (longDestination.Length + 2_000) < _priorOneBlockAnswerBytes);
            var real = Burn();
            var later = Burn();
            for (var i = 0; i < count; i++)
                all.AddBurn(Burn(), Contract, vfxExit: false, 30_000, longDestination, blockNumber: b);
            all.AddBurn(real, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: b);
            all.AddBurn(later, Contract, vfxExit: false, 30_000, BtcDestination, blockNumber: b + 5);

            if (oneBlockAnswerHeldToTheUsualLength)
            {
                // Its receipts together are as long as its logs: read again from them, the block is no more read than by them.
                BaseRpc.MaxOneBlockAnswerBytes = BaseRpc.MaxAnswerBytes;
                await PollUntil(b + 10, maxPolls: 100);
                Assert.True(Taken(later));
                Assert.False(Taken(real));
                Assert.Equal(new[] { b }, Cursor.UnreadBlocks.ToArray());
                BaseRpc.MaxOneBlockAnswerBytes = _priorOneBlockAnswerBytes;
                await Poll(2);
            }
            else
            {
                await PollUntil(b + 10, maxPolls: 100);
                Assert.True(Taken(later));
            }
            Assert.True(Taken(real));
            Assert.Empty(Cursor.UnreadBlocks);
            var kept = Assert.Single(Cursor.OpenBurns, o => o.BurnId == real);
            Assert.Equal((real, b, BtcDestination), (kept.BurnId, kept.BaseBlock, kept.Destination));
            // The burns with over-long destinations are kept by the digest that stands for each, to be handed back and refunded.
            Assert.All(Cursor.OpenBurns.Where(o => o.BurnId != real && o.BurnId != later), o => Assert.StartsWith("sha256:", o.Destination));
            Assert.True(kept.CanBeRetaken);
            Assert.Equal(b + 10, Cursor.LastScannedBlock);
        }

        /// <summary>
        /// A block the providers refuse is followed by one whose burn logs come to more than one usual answer holds. The
        /// check that the providers are reading at all does not fail on the full block: the cursor moves past the refused
        /// block and reads the full one.
        /// </summary>
        [Fact]
        public async Task ABlockThatCannotBeRead_IsMovedPast_AlsoWhenTheNextBlockIsFull()
        {
            const long b = 8_000_000;
            Globals.IsBlockCaster = false; // reads without handing burns on: no restart stretch
            var all = Providers(2);
            all.At(b + 10);
            var state = Cursor;
            state.LastScannedBlock = b - 1;
            BridgeExitSyncState.Save(state);
            var longDestination = "tb1q" + new string('q', 129_024);
            for (var i = 0; i < 20; i++)
                all.AddBurn(Burn(), Contract, vfxExit: false, 30_000, longDestination, blockNumber: b + 1);
            Assert.True(20L * 2 * longDestination.Length > BaseRpc.MaxAnswerBytes);
            RefuseLogsOf(all, b, () => true);

            await PollUntil(b + 10, maxPolls: 3 * BaseBridgeExitWatchService.SingleBlockFailuresBeforeSkip);
            Assert.Equal(new[] { b }, Cursor.UnreadBlocks.ToArray());
        }

        /// <summary>
        /// With <see cref="BridgeExitSyncState.MaxUnreadBlocks"/> blocks already kept to be read again, a block that cannot
        /// be read is not moved past: the cursor waits at it, however often it is polled, and reads on once it is served.
        /// </summary>
        [Fact]
        public async Task WithTheListOfBlocksToReadAgainFull_TheCursorWaitsAtABlockThatCannotBeRead()
        {
            const long b = 7_000_000;
            Globals.IsBlockCaster = false; // reads without handing burns on: no restart stretch, no reads again
            var all = Providers(2);
            all.At(b + 20);
            var state = Cursor;
            state.LastScannedBlock = b - 1;
            state.UnreadBlocks.AddRange(Enumerable.Range(0, BridgeExitSyncState.MaxUnreadBlocks).Select(i => b - 5_000 + (long)i));
            BridgeExitSyncState.Save(state);
            var refusing = true;
            RefuseLogsOf(all, b + 5, () => refusing);

            await Poll(3 * BaseBridgeExitWatchService.SingleBlockFailuresBeforeSkip);
            Assert.Equal(b + 4, Cursor.LastScannedBlock);
            Assert.Equal(BridgeExitSyncState.MaxUnreadBlocks, Cursor.UnreadBlocks.Count);
            Assert.DoesNotContain(b + 5, Cursor.UnreadBlocks);

            refusing = false;
            await PollUntil(b + 20, maxPolls: 10);
        }

        // ── What one provider serves ──────────────────────────────────────────────────────────────────────────

        public enum OutsideTheRange { BeyondSixtyFourBits, NearTheTop, RealBurnAtBlockOne }

        /// <summary>
        /// The provider asked first adds to every answer a burn log whose block is outside the range asked for: one beyond
        /// what 64 bits hold, one just below that, or the real burn named in block 1. The other two providers serve Base as
        /// it is. The watch reads on, the real burn is taken and kept with its own block, and nothing else the first
        /// provider served is taken or kept; a burn kept with a block far beyond Base's head is dropped.
        /// </summary>
        [Theory]
        [InlineData(OutsideTheRange.BeyondSixtyFourBits)]
        [InlineData(OutsideTheRange.NearTheTop)]
        [InlineData(OutsideTheRange.RealBurnAtBlockOne)]
        public async Task ABurnLogOneProviderNamesAnotherBlockFor_IsNotTaken_AndDoesNotStopTheWatch(OutsideTheRange kind)
        {
            const long x = 6_000_000;
            var all = Providers(3);
            all.At(x + 10);
            var state = Cursor;
            state.LastScannedBlock = x - 1;
            var keptBefore = Burn();
            state.OpenBurns.Add(new OpenBridgeBurn
            {
                BurnId = keptBefore, BaseBlock = long.MaxValue - 1, ExitType = BurnExitType.BtcExit, Amount = 0.0003M,
                Burner = "0x00000000000000000000000000000000000000b1", Destination = BtcDestination,
            });
            BridgeExitSyncState.Save(state);
            var real = Burn();
            var extra = Burn();
            (kind == OutsideTheRange.RealBurnAtBlockOne ? all.Skip(1) : all).AddBurn(real, Contract, vfxExit: false, 400_000, BtcDestination, blockNumber: x + 5);
            all[0].ExtraLogs = filter =>
            {
                if (!AsksForBtcExits(filter)) return Array.Empty<JObject>();
                var log = FakeBaseRpc.BurnLog(kind == OutsideTheRange.RealBurnAtBlockOne ? real : extra, Contract, vfxExit: false, 30_000, BtcDestination, Globals.BaseEvmChainId);
                log["blockNumber"] = kind switch
                {
                    OutsideTheRange.BeyondSixtyFourBits => "0x10000000000000000",
                    OutsideTheRange.NearTheTop => FakeBaseRpc.Hex(long.MaxValue - 1),
                    _ => "0x1",
                };
                return new[] { log };
            };

            await PollUntil(x + 10, maxPolls: 30);

            Assert.True(Taken(real));
            Assert.False(Taken(extra));
            var kept = Assert.Single(Cursor.OpenBurns);
            Assert.Equal((real, x + 5), (kept.BurnId, kept.BaseBlock));
            Assert.Empty(Cursor.UnreadBlocks);
        }

        // ── A restart with a provider behind the others ───────────────────────────────────────────────────────

        private const long RestartCursor = 2_000_000;

        /// <summary>
        /// The scan state a caster saved before it stopped: the cursor at <see cref="RestartCursor"/>, a burn it handed on
        /// that the chain has not redeemed (older than the look-back read on its own), and one the chain has redeemed.
        /// </summary>
        private (string Open, string Redeemed) SavedBeforeTheRestart()
        {
            var state = Cursor;
            state.LastScannedBlock = RestartCursor;
            var open = Burn();
            var redeemed = Burn();
            BaseBridgeExitWatchService.NoteOpenBurn(state, open, RestartCursor - 100_000, BurnExitType.BtcExit, 0.0003M,
                "0x00000000000000000000000000000000000000b1", BtcDestination);
            BaseBridgeExitWatchService.NoteOpenBurn(state, redeemed, RestartCursor - 50_000, BurnExitType.BtcExit, 0.0003M,
                "0x00000000000000000000000000000000000000b2", BtcDestination);
            BridgeExitSyncState.Save(state);
            Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(redeemed, "VBTC_V2_BRIDGE_POOL_UNLOCK", "vfx-tx", 90));
            BaseBridgeExitWatchService.ResetRewindForTests(); // the restart: only what was saved is known
            return (open, redeemed);
        }

        /// <summary>The watch's next check of its open burns (pruned every few minutes in the poll), with Base's head at <paramref name="latest"/>.</summary>
        private static void CheckOpenBurnsAgain(long latest)
        {
            var state = Cursor;
            BaseBridgeExitWatchService.CheckOpenBurns(state, latest, TimeUtil.GetTime());
            BridgeExitSyncState.Save(state);
        }

        /// <summary>The redeemed burn is kept, and not handed back, while the block that holds its redemption is not final.</summary>
        private static void KeptUntilItsRedemptionIsFinal(string redeemed)
        {
            var kept = Cursor.OpenBurns.Single(b => b.BurnId == redeemed);
            Assert.Equal(VBTCBridgeConsumedBurn.RedeemedAtHeight(redeemed), kept.SettledAtVfx);
            Assert.False(Taken(redeemed));
        }

        /// <summary>
        /// Two providers, one far behind the other, when a caster restarts: the finalized block the watch reads to is the
        /// one behind, below the cursor. The burn it handed on and the chain has not redeemed is kept, and Base is read
        /// again back to it; the redeemed one is kept until its redemption is final, and then dropped.
        /// </summary>
        [Fact]
        public async Task AProviderFarBehind_DoesNotMakeARestartingCasterDropTheBurnsItHandedOn()
        {
            var all = Providers(2);
            all[0].Head = RestartCursor + 10;
            all[1].Head = RestartCursor - 100_000 - BaseBridgeExitWatchService.MaxOpenBurnAgeBlocks - 10;
            var (open, redeemed) = SavedBeforeTheRestart();

            await BaseBridgeExitWatchService.PollOnce();

            Assert.Equal(new[] { open, redeemed }, Cursor.OpenBurns.Select(b => b.BurnId));
            KeptUntilItsRedemptionIsFinal(redeemed);
            var kept = Cursor.OpenBurns.Single(b => b.BurnId == open);
            Assert.Equal(RestartCursor - 100_000, kept.BaseBlock);
            Assert.Equal(0, kept.SettledAtVfx);
            Assert.Equal(RestartCursor - 100_000, Cursor.CatchUpFromBlock); // read again by the catch-up reader
            Assert.Equal(RestartCursor, Cursor.LastScannedBlock);
            await BaseBridgeExitWatchService.CatchUpTask;

            // Its redemption final: the next check drops it, and the burn handed on is still kept.
            PassTheRedemptionWatchOf(redeemed);
            CheckOpenBurnsAgain(all[1].Head);
            kept = Assert.Single(Cursor.OpenBurns);
            Assert.Equal((open, RestartCursor - 100_000), (kept.BurnId, kept.BaseBlock));
        }

        /// <summary>
        /// The same restart with both providers at the cursor: the open burn is kept, the redeemed one is kept until its
        /// redemption is final and then dropped, and a burn kept with a block far beyond the head they agree on is dropped.
        /// </summary>
        [Fact]
        public async Task ProvidersThatAgree_StillDropRedeemedBurns_AndBurnsFarBeyondTheirHead()
        {
            var all = Providers(2);
            all.At(RestartCursor + 10);
            var (open, redeemed) = SavedBeforeTheRestart();
            var state = Cursor;
            var beyond = Burn();
            BaseBridgeExitWatchService.NoteOpenBurn(state, beyond, RestartCursor + 10 + BaseBridgeExitWatchService.MaxOpenBurnAgeBlocks + 1,
                BurnExitType.BtcExit, 0.0003M, "0x00000000000000000000000000000000000000b3", BtcDestination);
            BridgeExitSyncState.Save(state);

            await BaseBridgeExitWatchService.PollOnce();

            Assert.Equal(new[] { open, redeemed }, Cursor.OpenBurns.Select(b => b.BurnId));
            KeptUntilItsRedemptionIsFinal(redeemed);
            await BaseBridgeExitWatchService.CatchUpTask;

            PassTheRedemptionWatchOf(redeemed);
            CheckOpenBurnsAgain(RestartCursor + 10);
            Assert.Equal(new[] { open }, Cursor.OpenBurns.Select(b => b.BurnId));
        }
    }
}
