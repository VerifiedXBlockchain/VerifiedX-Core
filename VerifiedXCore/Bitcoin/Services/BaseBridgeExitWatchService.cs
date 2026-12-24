using System.Numerics;
using Nethereum.ABI.FunctionEncoding.Attributes;
using Nethereum.Hex.HexTypes;
using Nethereum.RPC.Eth.DTOs;
using Nethereum.Web3;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Polls Base for <c>VfxExitBurned</c> (V3) and <c>BTCExitBurned</c> events.
    /// For VfxExitBurned (V3 pool): feeds into <see cref="BurnExitConsensusService"/> → <see cref="BridgePoolUnlockService"/>.
    /// For BTCExitBurned: feeds into <see cref="BurnExitConsensusService"/> for caster consensus + FROST.
    /// </summary>
    public static class BaseBridgeExitWatchService
    {
        private const int MaxBlockSpan = 4000;

        // The span read at once shrinks while reads of a range fail and grows back as they succeed: a range kept for a
        // failed read and asked whole every time (a provider refusing wide spans, or a log cap filled with dust burns) held
        // up every later burn on this caster (fifth review, round 21). A single block that fails this many times in a
        // row is read past and kept to be read again on its own (BridgeExitSyncState.UnreadBlocks) until it is read.
        private static int _span = MaxBlockSpan;
        private static int _singleBlockFailures;
        /// <summary>The block <see cref="_singleBlockFailures"/> counts the failures of: another block's failures start the count over.</summary>
        private static long _failingBlock = -1;
        internal const int SingleBlockFailuresBeforeSkip = 20;

        /// <summary>How often a block read past without being read is read again on its own (one block at a time, in turn).</summary>
        internal static long UnreadRetrySeconds = 15;
        private static long _unreadRetriedAt;
        private static bool _retriedLastPoll;

        /// <summary>
        /// What one provider reads at once: the span it is asked next, the widest it read without error and the narrowest
        /// it refused above that (a provider's range cap: 200 blocks on sepolia.base.org). The span settles between them:
        /// doubled into the cap and cut to a quarter on every refusal, it averaged about 95 blocks a 12-second poll, and
        /// with Base at 200 ms blocks a caster behind by an outage gained under one block a second on the chain, so every
        /// burn waited that long (10 November 2026). Each provider has its own, since each has its own cap and its own
        /// bad moments; the watch reads a range no wider than BaseRpc.RequiredAgreement of them take (<see cref="SpanFor"/>).
        /// </summary>
        internal sealed class SpanState
        {
            public int Span = MaxBlockSpan;
            /// <summary>
            /// Whether this provider's read of the last range it was asked for counted toward passing it (true until one
            /// does not). One whose read did not count, for whatever reason (it refused the range, it is not on Base or
            /// its logs are not Base's, it does not hold the block the range ended at, it did not answer), is left out
            /// when the next range is sized, until a read of its counts again.
            /// </summary>
            public bool ReadLast = true;
            private int _good;
            private int _refused = int.MaxValue;

            /// <summary>The span after a read of <paramref name="span"/> blocks succeeded: back up to the widest that worked, then halfway to the narrowest refused.</summary>
            public int AfterSuccess(int span)
            {
                if (span > _good) _good = span;
                if (span < _good) return Math.Min(span * 2, _good);
                if (_refused == int.MaxValue) return Math.Min(MaxBlockSpan, span * 2);
                return Math.Max(span, (span + _refused) / 2);
            }

            /// <summary>
            /// The span after a read of <paramref name="span"/> blocks failed. Wider than any that worked, it is the provider's
            /// cap and the span goes back to the widest that worked; otherwise (a range dense with logs, or the provider
            /// failing) it shrinks to a quarter, as before.
            /// </summary>
            public int AfterFailure(int span)
            {
                if (span > _good)
                {
                    _refused = Math.Min(_refused, span);
                    if (_good > 0) return _good;
                }
                return Math.Max(1, span / 4);
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SpanState> Spans = new(StringComparer.Ordinal);

        private static SpanState SpanOf(string provider) => Spans.GetOrAdd(provider, _ => new SpanState());

        /// <summary>
        /// The span a range is read at. A range is passed only when BaseRpc.RequiredAgreement providers read it, so the
        /// span is the widest that so many of the providers that read their last range take: one provider with a low
        /// cap or a bad moment does not narrow it for the others, and one that is not reading at all does not widen it
        /// past what the others take (its own span says nothing while it reads nothing). When fewer than that read
        /// their last range, the span is the narrowest any of <paramref name="providers"/> takes: the range most of
        /// them can read.
        /// </summary>
        internal static int SpanFor(IEnumerable<string> providers)
        {
            var states = providers.Select(SpanOf).ToList();
            var reading = states.Where(s => s.ReadLast).Select(s => s.Span).OrderByDescending(n => n).ToList();
            return reading.Count >= BaseRpc.RequiredAgreement ? reading[BaseRpc.RequiredAgreement - 1] : states.Select(s => s.Span).DefaultIfEmpty(MaxBlockSpan).Min();
        }

        private static bool _behind;

        /// <summary>Reads at most this many spans in one poll while the cursor is behind Base, one after another.</summary>
        internal const int CatchUpReadsPerPoll = 50;

        /// <summary>
        /// Base blocks read again after a restart, besides every burn still open (<see cref="BridgeExitSyncState.OpenBurns"/>):
        /// about two hours at Base's 200 ms blocks (round 23 sized it at 2 s blocks, which Base left in November 2026).
        /// </summary>
        internal const long RestartRewindBlocks = 36_000;

        /// <summary>The most open burns kept for a restart to read again; one past it is left to <see cref="RestartRewindBlocks"/>.</summary>
        internal const int MaxOpenBurns = 1_000;

        /// <summary>
        /// One day of Base blocks at 200 ms. An open burn older than this is kept until the chain redeems or refunds it, but
        /// a restart no longer reads Base back to it when its saved fields let it be handed back without a read
        /// (<see cref="RetakeOpenBurns"/>); it is dropped by age only once the chain has refunded it.
        /// </summary>
        internal const long MaxOpenBurnAgeBlocks = 432_000;

        /// <summary>How often the open burns are checked against the chain while polling (a restart checks them at once).</summary>
        internal const long OpenBurnPruneSeconds = 600;
        private static long _openBurnsPrunedAt;
        private static bool _started;
        /// <summary>The cursor when this node last was not handling burns (at start, or when it stopped being a synced caster); null while it handles them.</summary>
        private static long? _cursorWhenNotHandling;
        private static long? _startBlockOverride;

        /// <summary>V3 contract event: burnForVfxExit(amount, vfxDestinationAddress)</summary>
        [Event("VfxExitBurned")]
        public class VfxExitBurnedEventDTO : IEventDTO
        {
            [Parameter("address", "burner", 1, true)]
            public string Burner { get; set; } = "";

            [Parameter("uint256", "amount", 2, false)]
            public BigInteger Amount { get; set; }

            [Parameter("string", "vfxDestinationAddress", 3, false)]
            public string VfxDestinationAddress { get; set; } = "";

            [Parameter("uint256", "chainId", 4, false)]
            public BigInteger ChainId { get; set; }
        }

        [Event("BTCExitBurned")]
        public class BTCExitBurnedEventDTO : IEventDTO
        {
            [Parameter("address", "burner", 1, true)]
            public string Burner { get; set; } = "";

            [Parameter("uint256", "amount", 2, false)]
            public BigInteger Amount { get; set; }

            [Parameter("string", "btcDestination", 3, false)]
            public string BtcDestination { get; set; } = "";

            [Parameter("uint256", "chainId", 4, false)]
            public BigInteger ChainId { get; set; }
        }

        /// <summary>
        /// V5 burnForBTCExitWithMinPayout: emitted right after the burn's BTCExitBurned, the least the holder accepts after
        /// Bitcoin fees. Not a burn: it is never counted among a transaction's burns (BurnIdsOf), only attached to the burn
        /// whose log it immediately follows (BaseBridgeService.AttachMinPayouts).
        /// </summary>
        [Event("BTCExitMinPayout")]
        public class BTCExitMinPayoutEventDTO : IEventDTO
        {
            [Parameter("address", "burner", 1, true)]
            public string Burner { get; set; } = "";

            [Parameter("uint256", "minPayoutSats", 2, false)]
            public BigInteger MinPayoutSats { get; set; }
        }

        /// <summary>Needs VBTCb proxy address and Base RPC.</summary>
        public static bool IsConfigured =>
            !string.IsNullOrWhiteSpace(BaseBridgeService.VBTCbContractAddress);

        public static void LoadStartBlockOverride()
        {
            var env = Environment.GetEnvironmentVariable("BASE_BRIDGE_EXIT_FROM_BLOCK");
            if (!string.IsNullOrEmpty(env) && long.TryParse(env, out var b) && b >= 0)
                _startBlockOverride = b;
        }

        /// <summary>Background loop entrypoint.</summary>
        public static async Task BridgeExitScanLoop()
        {
            LoadStartBlockOverride();
            // Paused, not ended, while startup sync holds StopAllTimers (PausableLoop).
            await PausableLoop.RunAsync(async () =>
            {
                try
                {
                    if (IsConfigured)
                        await ReadUntilCaughtUpAsync();
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"[BaseBridgeExit] Poll error: {ex.Message}", "BaseBridgeExitWatchService.BridgeExitScanLoop");
                }
            }, 12_000, "BaseBridgeExitWatchService.BridgeExitScanLoop");
        }

        /// <summary>
        /// One poll of the loop: reads span after span while the cursor is behind Base (up to <see cref="CatchUpReadsPerPoll"/>),
        /// and stops at the head or at a read that fails, which the next poll takes up again.
        /// </summary>
        internal static async Task ReadUntilCaughtUpAsync()
        {
            for (var i = 0; i < CatchUpReadsPerPoll; i++)
            {
                await PollOneAtATime();
                if (!_behind) return;
                await Task.Delay(200);
            }
        }

        /// <summary>The span the last read asked for.</summary>
        internal static int CurrentSpan => _span;

        /// <summary>Test seam: start the span over as at startup.</summary>
        internal static void ResetSpanForTests()
        {
            _span = MaxBlockSpan;
            Spans.Clear();
            _singleBlockFailures = 0;
            _failingBlock = -1;
            _unreadRetriedAt = 0;
            _retriedLastPoll = false;
            _behind = false;
            _catchUpSpan = new SpanState();
            _cursorBehind = false;
            _lastFinal = 0;
            _catchUpFailingBlock = -1;
            _catchUpBlockFailures = 0;
        }

        private static readonly object CursorLock = new();
        /// <summary>The rescans asked for, each with its number in order and the cursor it set; the last few are kept.</summary>
        private static readonly List<(long Number, long Cursor)> Rescans = new();
        private static long _rescanNumber;
        /// <summary>Which rescans each poll's state was read after: the number of the last one before the read.</summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BridgeExitSyncState, object> ReadAfter = new();

        /// <summary>The scan state as a poll starts from it. A rescan asked for before this is in it already.</summary>
        internal static BridgeExitSyncState ReadCursorForPoll()
        {
            lock (CursorLock)
            {
                var state = BridgeExitSyncState.GetOrCreate();
                ReadAfter.AddOrUpdate(state, _rescanNumber);
                return state;
            }
        }

        /// <summary>
        /// Saves the scan state a poll holds. A rescan asked for after that poll read the state is kept: the cursor
        /// saved is no later than the one the rescan asked for, so the next poll reads from there. Each poll is judged
        /// by its own read, so another poll starting in between does not make it forget the rescan.
        /// </summary>
        internal static void SaveCursorFromPoll(BridgeExitSyncState state)
        {
            lock (CursorLock)
            {
                var readAfter = ReadAfter.TryGetValue(state, out var number) ? (long)number : _rescanNumber;
                foreach (var rescan in Rescans)
                    if (rescan.Number > readAfter && rescan.Cursor < state.LastScannedBlock)
                        state.MoveTo(rescan.Cursor);
                // Moved back while this node does not handle burns (a rescan, a change of the chain), the stretch it reads
                // again is read back once it does.
                if (_cursorWhenNotHandling is { } notHandlingSince)
                    _cursorWhenNotHandling = Math.Min(notHandlingSince, state.LastScannedBlock);
                BridgeExitSyncState.Save(state);
            }
        }

        /// <summary>Tests only: forgets the rescans asked for.</summary>
        internal static void ForgetRescansForTests() { lock (CursorLock) Rescans.Clear(); }

        /// <summary>Reset the scan cursor to rescan from a specific block. Next poll will start from fromBlock.</summary>
        public static (bool Success, string Message) RescanFromBlock(long fromBlock)
        {
            if (fromBlock < 0)
                return (false, "Block number must be >= 0");

            long previousBlock;
            BridgeExitSyncState state;
            lock (CursorLock)
            {
                state = BridgeExitSyncState.GetOrCreate();
                previousBlock = state.LastScannedBlock;
                state.MoveTo(Math.Max(0, fromBlock - 1));
                BridgeExitSyncState.Save(state);
                // Moved back while this node does not handle burns, the stretch is read back once it does.
                if (_cursorWhenNotHandling is { } notHandlingSince)
                    _cursorWhenNotHandling = Math.Min(notHandlingSince, state.LastScannedBlock);
                // A poll already under way read the cursor before this and saves where it got to when it ends: it is told.
                Rescans.Add((++_rescanNumber, state.LastScannedBlock));
                // The list stays short without forgetting what an unfinished poll still needs: the two oldest become
                // one, under the later number and the earlier cursor, so any poll that predates either is still held
                // to the earliest block asked for.
                if (Rescans.Count > 64)
                {
                    Rescans[1] = (Rescans[1].Number, Math.Min(Rescans[0].Cursor, Rescans[1].Cursor));
                    Rescans.RemoveAt(0);
                }
            }

            var msg = $"Reset exit scan cursor from {previousBlock} to {state.LastScannedBlock} (will rescan from block {fromBlock})";
            LogUtility.Log($"[BaseBridgeExit] {msg}", "BaseBridgeExitWatchService.RescanFromBlock");
            return (true, msg);
        }

        /// <summary>Single poll; for API manual trigger.</summary>
        public static async Task<(int Processed, long ScannedToBlock, string Message)> PollOnce()
        {
            if (!IsConfigured)
                return (0, 0, "VBTCb contract address not configured");
            return await PollOneAtATime();
        }

        private static readonly SemaphoreSlim PollGate = new(1, 1);

        /// <summary>
        /// One poll, after any other has ended: a poll asked for by hand waits for the scheduled one, and the reverse. Two
        /// at once each saved the scan state they read, and the one that ended last put its cursor over what the other
        /// had saved, such as the look-back read once a node begins handling burns.
        /// </summary>
        private static async Task<(int Processed, long ScannedToBlock, string Message)> PollOneAtATime()
        {
            await PollGate.WaitAsync();
            try { return await PollOnceInternal(); }
            finally
            {
                Volatile.Write(ref _cursorBehind, CursorBehindBase());
                PollGate.Release();
                StartCatchUpIfDue();
            }
        }

        /// <summary>
        /// The wait between two ranges the catch-up reader reads. One reader runs at a time and reads one range at a time,
        /// no wider than the cursor's span (at most 4,000 blocks): at most one range read a second, against one every
        /// 200 ms while the cursor catches up after an outage, and none while the cursor is behind Base.
        /// </summary>
        internal static int CatchUpReadIntervalMs = 1_000;
        private static int _catchUpRunning;
        private static Task _catchUp = Task.CompletedTask;
        /// <summary>
        /// Whether the cursor was behind Base when the last poll ended: below the newest block the providers held final at
        /// that poll (<see cref="_lastFinal"/>), whatever the poll made of its range (a failed range leaves it behind). The
        /// catch-up reader yields to it.
        /// </summary>
        private static bool _cursorBehind;
        /// <summary>The newest block BaseRpc.RequiredAgreement providers held final at the last poll that asked them.</summary>
        private static long _lastFinal;

        private static bool CursorBehindBase()
        {
            try { return BridgeExitSyncState.GetOrCreate().LastScannedBlock < Interlocked.Read(ref _lastFinal); }
            catch (Exception) { return true; } // not read: the reader waits for the next poll
        }
        /// <summary>The span the catch-up reader reads at: never wider than the cursor's (<see cref="SpanFor"/>), narrowed by its own failures.</summary>
        private static SpanState _catchUpSpan = new();
        private static long _catchUpFailingBlock = -1;
        private static int _catchUpBlockFailures;

        /// <summary>The catch-up reader running, or the last one that ran.</summary>
        internal static Task CatchUpTask => _catchUp;

        /// <summary>
        /// Starts the catch-up reader after a poll when the scan state holds blocks for it to read again
        /// (<see cref="BridgeExitSyncState.CatchUpFromBlock"/>), this node handles burns, the cursor is not behind Base (the
        /// cursor reads first) and no reader is running. It runs beside the polls, which do not wait for it.
        /// </summary>
        internal static void StartCatchUpIfDue()
        {
            try
            {
                if (!HandlesBurnsNow() || Volatile.Read(ref _cursorBehind)) return;
                if (BridgeExitSyncState.GetOrCreate().CatchUpFromBlock == null) return;
                if (Interlocked.CompareExchange(ref _catchUpRunning, 1, 0) != 0) return;
                _catchUp = Task.Run(async () =>
                {
                    try { await CatchUpAsync(); }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"[BaseBridgeExit] Catch-up read error: {ex.Message}", "BaseBridgeExitWatchService.CatchUpAsync");
                    }
                    finally { Volatile.Write(ref _catchUpRunning, 0); }
                });
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[BaseBridgeExit] The catch-up reader could not be started: {ex.Message}", "BaseBridgeExitWatchService.StartCatchUpIfDue");
            }
        }

        /// <summary>
        /// Reads the blocks of the catch-up range one range at a time, <see cref="CatchUpReadIntervalMs"/> apart, and stops
        /// once they are read, at a read that fails (the next poll starts it again, so a failing provider is asked again
        /// only at the polls' pace), while the cursor is behind Base, or when the node stops handling burns. The range stays
        /// in the scan state, so a restart goes on from the block it got to.
        /// </summary>
        internal static async Task CatchUpAsync()
        {
            while (HandlesBurnsNow() && !Volatile.Read(ref _cursorBehind))
            {
                if (!await CatchUpOnceAsync()) return;
                if (CatchUpReadIntervalMs > 0) await Task.Delay(CatchUpReadIntervalMs);
            }
        }

        /// <summary>What the catch-up made of a range it read, once under the poll gate (<see cref="ApplyCatchUpAsync"/>).</summary>
        private enum CatchUpStep
        {
            /// <summary>Moved past the range, and there is more to read.</summary>
            Moved,
            /// <summary>Moved past the range, and nothing is left to read.</summary>
            Done,
            /// <summary>The range was changed since it was read (a restart's stretch added above it): read on from its newest block now.</summary>
            Changed,
            /// <summary>Not moved: the range was not read, or a burn in it was neither kept nor handed on.</summary>
            Held,
            /// <summary>Not moved: a burn read could not be handled (this node's failing).</summary>
            HandlingFailed,
        }

        /// <summary>
        /// One range of the catch-up, its newest blocks first: read from the providers outside the poll gate, as the cursor reads a range
        /// (<see cref="ReadRangeAsync"/>), then under the gate kept and handed on as the cursor's burns are
        /// (<see cref="HandOnBurns"/>; a burn any provider served is handed on, as the cursor's are, even when the range is
        /// not passed), and the range's last block moved below it once enough providers read it. A failed range is read
        /// narrower, and a block that fails on its own as often as the cursor passes one over
        /// (<see cref="SingleBlockFailuresBeforeSkip"/>) goes to the blocks read again on their own
        /// (<see cref="BridgeExitSyncState.UnreadBlocks"/>). Returns whether to read on now.
        /// </summary>
        private static async Task<bool> CatchUpOnceAsync()
        {
            // Newest first: the last stretch a restart reads again is read before an older range kept with it (a burn left
            // out long ago, an old open burn), so a block of that range the providers cannot serve does not hold it up.
            // The newer range a restart added above the remainder's place is read first, then the remainder from its place.
            BridgeExitSyncState snapshot;
            using (var reading = DbBackgroundWork.Enter())   // read beside the polls: closing the stores waits for it
            {
                if (!reading.Entered) return false;
                snapshot = BridgeExitSyncState.GetOrCreate();
            }
            var recent = snapshot.CatchUpRecentToBlock != null;
            if ((recent ? snapshot.CatchUpRecentFromBlock : snapshot.CatchUpFromBlock) is not { } lowest
                || (recent ? snapshot.CatchUpRecentToBlock : snapshot.CatchUpToBlock) is not { } to) return false;
            var providers = await BaseRpc.AuthorizingWatchProvidersAsync();
            if (providers.Count < BaseRpc.RequiredAgreement) return false;
            var latest = providers.Select(p => p.Final.Number).OrderByDescending(n => n).ElementAt(BaseRpc.RequiredAgreement - 1);
            if (to > latest) return false; // not yet final for enough providers: read once it is
            NoteCatchUpRead(snapshot, latest);
            var span = Math.Max(1, Math.Min(SpanFor(providers.Where(p => p.Final.Number >= latest).Select(p => p.Provider)), _catchUpSpan.Span));
            var from = Math.Max(lowest, to - span + 1);
            var notHandedOn = !Globals.IsBlockCaster;
            var read = await ReadRangeAsync(providers, from, to, span, retrying: false, _ => new SpanState());
            var step = await ApplyCatchUpAsync(from, to, read, notHandedOn, recent);
            if (step is CatchUpStep.Moved or CatchUpStep.Done)
            {
                _catchUpSpan.Span = _catchUpSpan.AfterSuccess(span);
                _catchUpBlockFailures = 0;
            }
            if (step != CatchUpStep.HandlingFailed && !(step == CatchUpStep.Held && read.Failed && !read.ProviderAtFault))
                return step is CatchUpStep.Moved or CatchUpStep.Changed;

            // The range could not be read (or its burns handled): read narrower, down to a single block, which is passed
            // to the blocks read again on their own once it fails as often as the cursor passes one over, and only while
            // the providers read the next block.
            _catchUpSpan.Span = _catchUpSpan.AfterFailure(span);
            if (span > 1) return false;
            if (_catchUpFailingBlock != to) { _catchUpFailingBlock = to; _catchUpBlockFailures = 0; }
            if (++_catchUpBlockFailures < SingleBlockFailuresBeforeSkip) return false;
            var other = to > 1 ? to - 1 : to + 1; // the next block it reads
            if (!await CanReadLogs(providers.Where(p => p.Final.Number >= other).Select(p => p.Provider).ToList(), BaseBridgeService.VBTCbContractAddress, other, latest))
            {
                _catchUpBlockFailures = SingleBlockFailuresBeforeSkip - 1;
                return false;
            }
            return await ApplyCatchUpAsync(from, to, null, notHandedOn, recent) == CatchUpStep.Moved;
        }

        /// <summary>
        /// Under the poll gate: keeps and hands on the burns of catch-up blocks <paramref name="from"/> to <paramref name="to"/>
        /// that <paramref name="read"/> gave, and moves the catch-up below them when the range was read and every burn in it
        /// kept and handed on; with no <paramref name="read"/>, passes block <paramref name="to"/> to the blocks read
        /// again on their own and moves below it. Nothing moves when the range was changed since it was read.
        /// </summary>
        private static async Task<CatchUpStep> ApplyCatchUpAsync(long from, long to, RangeRead? read, bool notHandedOn, bool recent)
        {
            await PollGate.WaitAsync();
            try
            {
                // The catch-up runs beside the polls, which do not wait for it: what it keeps is written inside
                // DbBackgroundWork, so closing the stores waits for it. While a close is under way it keeps nothing.
                using var unit = DbBackgroundWork.Enter();
                if (!unit.Entered) return CatchUpStep.Held;
                var state = ReadCursorForPoll();
                var handlingFailed = false;
                if (read != null)
                {
                    bool readNotHandedOn;
                    int handedOn;
                    (handedOn, handlingFailed, readNotHandedOn) = HandOnBurns(state, read);
                    notHandedOn |= readNotHandedOn;
                    // Every burn handed on counts, also from a read that did not pass the range (one provider served it); one
                    // handed on already is not handed on again (BurnExitConsensusService.IsAlreadyProcessed), so not counted again.
                    _catchUpBurns += handedOn;
                }
                if ((recent ? state.CatchUpRecentToBlock : state.CatchUpToBlock) != to
                    || (recent ? state.CatchUpRecentFromBlock : state.CatchUpFromBlock) is not { } lowest)
                {
                    SaveCursorFromPoll(state);
                    return state.CatchUpFromBlock != null ? CatchUpStep.Changed : CatchUpStep.Done;
                }
                if (read == null)
                {
                    if (!state.UnreadBlocks.Contains(to))
                    {
                        if (state.UnreadBlocks.Count >= BridgeExitSyncState.MaxUnreadBlocks)
                        {
                            _catchUpBlockFailures = SingleBlockFailuresBeforeSkip - 1;
                            ErrorLogUtility.LogError($"[BaseBridgeExit] Base block {to} could not be read again {SingleBlockFailuresBeforeSkip} times and {BridgeExitSyncState.MaxUnreadBlocks} other blocks are waiting to be read again; the catch-up waits at this block.",
                                "BaseBridgeExitWatchService.CatchUpAsync");
                            return CatchUpStep.Held;
                        }
                        state.UnreadBlocks.Add(to);
                    }
                    ErrorLogUtility.LogError($"[BaseBridgeExit] Base block {to} could not be read again {SingleBlockFailuresBeforeSkip} times; the catch-up reads on past it, and it is read again on its own until the providers serve it.",
                        "BaseBridgeExitWatchService.CatchUpAsync");
                }
                else if (handlingFailed || read.Failed || notHandedOn)
                {
                    SaveCursorFromPoll(state); // what was kept stays kept; the range is read again
                    return handlingFailed ? CatchUpStep.HandlingFailed : CatchUpStep.Held;
                }
                else state.UnreadBlocks.RemoveAll(b => b >= from && b <= to);

                if (from > lowest)
                {
                    if (recent) state.CatchUpRecentToBlock = from - 1;
                    else state.CatchUpToBlock = from - 1;
                }
                else if (recent) state.CatchUpRecentFromBlock = state.CatchUpRecentToBlock = null;
                else if (state.CatchUpRecentToBlock != null)
                {
                    // A restart added newer blocks while this range was read to its end: they are what is left.
                    (state.CatchUpFromBlock, state.CatchUpToBlock) = (state.CatchUpRecentFromBlock, state.CatchUpRecentToBlock);
                    state.CatchUpRecentFromBlock = state.CatchUpRecentToBlock = null;
                }
                else
                {
                    state.CatchUpFromBlock = state.CatchUpToBlock = null;
                    if (!_leftOutPartReading) _leftOutRereadAt = LeftOutClock(); // the next read of the whole left-out range waits from here (ConsumeLeftOut)
                    _leftOutPartReading = false;
                    LogCatchUp(_catchUpLogged
                        ? $"[BaseBridgeExit] Catch-up finished: Base blocks {_catchUpLowest} to {_catchUpHighest} read again in {_catchUpWatch.Elapsed.TotalSeconds:N0} s, {_catchUpBurns} burn(s) handed on."
                        : $"[BaseBridgeExit] Catch-up finished: Base has been read again down to block {lowest}.");
                    _catchUpLogged = false;
                    _catchUpBurns = 0;
                }
                SaveCursorFromPoll(state);
                return state.CatchUpFromBlock != null ? CatchUpStep.Moved : CatchUpStep.Done;
            }
            finally { PollGate.Release(); }
        }

        // One line when a catch-up starts and one when it finishes, however many ranges it reads and however often the
        // reader stops and starts again in between: a long catch-up from far back reads as one event, not a stream.
        private static bool _catchUpLogged;
        private static long _catchUpLowest;
        private static long _catchUpHighest;
        /// <summary>The burns the catch-up has handed on to the casters' consensus (a count: no burn's fields are kept).</summary>
        private static int _catchUpBurns;
        private static System.Diagnostics.Stopwatch _catchUpWatch = new();

        /// <summary>Tests only: each catch-up line as it is logged.</summary>
        internal static Action<string>? CatchUpLoggedForTests;

        /// <summary>A field a provider served, as a log line shows it: no longer than a burn alert carries.</summary>
        private static string LogField(string? value) =>
            value == null ? "" : value.Length <= BurnExitConsensusService.MaxAlertFieldLength ? value : value[..BurnExitConsensusService.MaxAlertFieldLength] + "...";

        private static void LogCatchUp(string message)
        {
            LogUtility.Log(message, "BaseBridgeExitWatchService.CatchUpAsync");
            CatchUpLoggedForTests?.Invoke(message);
        }

        /// <summary>Before a catch-up read: logs the start of the catch-up the first time, and keeps the widest range it reads.</summary>
        private static void NoteCatchUpRead(BridgeExitSyncState snapshot, long head)
        {
            var lowest = Math.Min(snapshot.CatchUpFromBlock ?? long.MaxValue, snapshot.CatchUpRecentFromBlock ?? long.MaxValue);
            var highest = Math.Max(snapshot.CatchUpToBlock ?? long.MinValue, snapshot.CatchUpRecentToBlock ?? long.MinValue);
            if (_catchUpLogged)
            {
                _catchUpLowest = Math.Min(_catchUpLowest, lowest);
                _catchUpHighest = Math.Max(_catchUpHighest, highest);
                return;
            }
            _catchUpLogged = true;
            (_catchUpLowest, _catchUpHighest) = (lowest, highest);
            _catchUpBurns = 0;
            _catchUpWatch = System.Diagnostics.Stopwatch.StartNew();
            var back = Math.Max(0, head - lowest);
            LogCatchUp($"[BaseBridgeExit] Catch-up started: reading Base blocks {lowest} to {highest} again in the background, {back:N0} blocks behind the head (about {back / 18_000.0:N1} h of Base at 200 ms blocks).");
        }

        /// <summary>Tests only: leaves the catch-up reader nothing to read, and waits for it to stop.</summary>
        internal static void StopCatchUpForTests()
        {
            PollGate.Wait();
            try
            {
                var state = BridgeExitSyncState.GetOrCreate();
                state.CatchUpFromBlock = state.CatchUpToBlock = state.CatchUpRecentFromBlock = state.CatchUpRecentToBlock = null;
                BridgeExitSyncState.Save(state);
            }
            catch (Exception) { /* no database open: no reader can be reading one */ }
            finally { PollGate.Release(); }
            _catchUp.Wait(TimeSpan.FromSeconds(60));
            _catchUpLogged = false;
            _catchUpBurns = 0;
        }

        /// <summary>The hash of <paramref name="block"/> as BaseRpc.RequiredAgreement of <paramref name="providers"/> give it alike; null when fewer do.</summary>
        private static async Task<string?> AgreedHashAsync(IReadOnlyList<(string Provider, BaseBlock Final)> providers, long block)
        {
            var reads = await BaseRpc.AuthorizingEachAsync(providers.Where(p => p.Final.Number >= block).Select(p => p.Provider), async web3 =>
            {
                var held = await web3.Eth.Blocks.GetBlockWithTransactionsHashesByNumber.SendRequestAsync(new BlockParameter(new HexBigInteger(block)));
                if (held == null || string.IsNullOrEmpty(held.BlockHash)) throw new BaseProviderException($"the provider does not hold Base block {block}");
                return held.BlockHash.ToLowerInvariant();
            });
            return reads.Where(r => r.Read).GroupBy(r => r.Value!, StringComparer.Ordinal)
                .Where(g => g.Count() >= BaseRpc.RequiredAgreement).Select(g => g.Key).FirstOrDefault();
        }

        /// <summary>
        /// Compares the cursor's block with the chain. The same hash (or none kept): nothing changes. Another hash, as
        /// BaseRpc.RequiredAgreement providers give it alike: the cursor goes back to the newest earlier position the
        /// chain still holds (<see cref="BridgeExitSyncState.Marks"/>), or, when it holds none of them,
        /// <see cref="RestartRewindBlocks"/> below the oldest, and reading goes on from there; burns already handled are
        /// passed over when they are read again. One provider's word does not move the cursor: while fewer than
        /// BaseRpc.RequiredAgreement name the block alike, nothing is read (the providers' failing, not a block's).
        /// </summary>
        private static async Task GoBackIfTheChainChangedAsync(BridgeExitSyncState state, IReadOnlyList<(string Provider, BaseBlock Final)> providers)
        {
            if (string.IsNullOrEmpty(state.LastScannedBlockHash)) return;
            var at = state.LastScannedBlock;
            var held = await AgreedHashAsync(providers, at)
                ?? throw new BaseProviderException($"Base cannot be read: fewer than {BaseRpc.RequiredAgreement} providers name block {at} alike");
            if (string.Equals(held, state.LastScannedBlockHash, StringComparison.OrdinalIgnoreCase)) return;

            BridgeExitCursorMark? kept = null;
            foreach (var mark in state.Marks.OrderByDescending(m => m.Block))
            {
                var there = await AgreedHashAsync(providers, mark.Block)
                    ?? throw new BaseProviderException($"Base cannot be read: fewer than {BaseRpc.RequiredAgreement} providers name block {mark.Block} alike");
                if (string.Equals(there, mark.Hash, StringComparison.OrdinalIgnoreCase)) { kept = mark; break; }
            }
            var was = state.LastScannedBlockHash;
            if (kept != null)
            {
                state.Marks.RemoveAll(m => m.Block >= kept.Block);
                state.LastScannedBlock = kept.Block;
                state.LastScannedBlockHash = kept.Hash;
            }
            else
            {
                // Not to 0: a cursor at 0 is one never set, which the next poll starts afresh just below the head.
                state.MoveTo(Math.Max(1, (state.Marks.Count > 0 ? state.Marks.Min(m => m.Block) : at) - RestartRewindBlocks));
            }
            SaveCursorFromPoll(state);
            ErrorLogUtility.LogError($"[BaseBridgeExit] Base block {at} is no longer the block the watch read (its hash was {was}, the chain holds {held}). Reading Base again from block {state.LastScannedBlock + 1}.",
                "BaseBridgeExitWatchService.PollOnceInternal");
        }

        /// <summary>
        /// Whether BaseRpc.RequiredAgreement of <paramref name="providers"/> answer a log query for <paramref name="block"/>:
        /// whether they are reading at all. The query names an event the contract never emits, so its answer is empty
        /// however many logs the block holds, and a full block does not read as an outage.
        /// </summary>
        private static async Task<bool> CanReadLogs(IReadOnlyList<string> providers, string? contract, long block, long latest)
        {
            if (block > latest || string.IsNullOrEmpty(contract)) return false;
            var probe = new Nethereum.RPC.Eth.DTOs.NewFilterInput
            {
                FromBlock = new BlockParameter(new HexBigInteger(block)),
                ToBlock = new BlockParameter(new HexBigInteger(block)),
                Address = new[] { contract },
                Topics = new object[] { "0x" + new string('0', 64) },
            };
            var reads = await BaseRpc.AuthorizingEachAsync(providers, web3 => web3.Eth.Filters.GetLogs.SendRequestAsync(probe));
            return reads.Count(r => r.Read) >= BaseRpc.RequiredAgreement;
        }

        /// <summary>
        /// When this node has just begun handling burns, hands the stretch it reads again to the catch-up reader
        /// (<see cref="BridgeExitSyncState.CatchUpFromBlock"/>); the cursor stays. See the call in PollOnceInternal.
        /// </summary>
        internal static void ConsumeRewind(BridgeExitSyncState state, bool handling)
        {
            if (!_started)
            {
                _started = true;
                _cursorWhenNotHandling = state.LastScannedBlock;
            }
            if (!handling)
            {
                _cursorWhenNotHandling ??= state.LastScannedBlock;
                return;
            }
            if (_cursorWhenNotHandling is not { } since) return;
            _cursorWhenNotHandling = null;
            PruneOpenBurns(state, state.LastScannedBlock); // what the chain redeemed since they were saved is not read again
            // The last stretch, and back to the oldest burn this node handed on that the chain has not redeemed for good: its work
            // was in memory only, and the stretch alone missed it once it was older. A burn older than a day whose fields
            // were saved is handed back from them (RetakeOpenBurns), so Base is not read back that far for it; one saved
            // without them is read again however old it is.
            var reread = state.OpenBurns.Where(b => !b.CanBeRetaken || state.LastScannedBlock - b.BaseBlock <= MaxOpenBurnAgeBlocks).ToList();
            var oldestOpen = reread.Count > 0 ? reread.Min(b => b.BaseBlock) - 1 : long.MaxValue;
            if (state.LeftOutFromBlock is { } leftOut) oldestOpen = Math.Min(oldestOpen, leftOut - 1); // handed on while the list was full
            var back = Math.Max(0, Math.Min(Math.Min(since, state.LastScannedBlock) - RestartRewindBlocks, oldestOpen));
            if (back >= state.LastScannedBlock) return;
            // The burns left out of a full list are all read again from here: each still open and still left out sets the
            // range again as it is read, so the range is never held by burns since redeemed.
            if (state.LeftOutFromBlock is { } from && from > back) state.LeftOutFromBlock = state.LeftOutToBlock = null;
            // Read again by the catch-up reader, not by the cursor: the cursor stays where it is and reads new burns at
            // the head meanwhile, however long the stretch behind it takes.
            AddToCatchUp(state, back + 1, state.LastScannedBlock);
            LogUtility.Log($"[BaseBridgeExit] Now handling burns: reading Base blocks {back + 1} to {state.LastScannedBlock} again in the background (the cursor stays at {state.LastScannedBlock}).",
                "BaseBridgeExitWatchService.PollOnceInternal");
            SaveCursorFromPoll(state);
        }

        /// <summary>
        /// Adds Base blocks <paramref name="from"/> to <paramref name="to"/> to what the catch-up reader reads, keeping the
        /// place it got to. With nothing left to read they are the range (<see cref="BridgeExitSyncState.CatchUpFromBlock"/>).
        /// Otherwise blocks below that range extend it down, and blocks above its place (its newest block still to read)
        /// go to a second range read first (<see cref="BridgeExitSyncState.CatchUpRecentFromBlock"/>), joined with any such
        /// range still unread: the blocks between that place and the cursor that the reader has read are not read again
        /// unless the new blocks name them. Two ranges at most.
        /// </summary>
        internal static void AddToCatchUp(BridgeExitSyncState state, long from, long to)
        {
            if (to < from) return;
            if (state.CatchUpFromBlock is not { } lowest || state.CatchUpToBlock is not { } top)
            {
                state.CatchUpFromBlock = from;
                state.CatchUpToBlock = to;
                state.CatchUpRecentFromBlock = state.CatchUpRecentToBlock = null;
                return;
            }
            if (from < lowest) state.CatchUpFromBlock = from;
            if (to <= top) return;
            var above = Math.Max(from, top + 1);
            state.CatchUpRecentFromBlock = Math.Min(state.CatchUpRecentFromBlock ?? above, above);
            state.CatchUpRecentToBlock = Math.Max(state.CatchUpRecentToBlock ?? to, to);
        }

        /// <summary>
        /// The wait before the range of burns left out of a full list is handed to the catch-up reader while the node handles
        /// burns (<see cref="ConsumeLeftOut"/>), counted from the end of the catch-up's last read of the whole range. It
        /// doubles each time a read of the range leaves it set again (burns in it still open), up to
        /// <see cref="RetakeMaxWaitSeconds"/>, as a burn handed back waits (<see cref="RetakeWaitSeconds"/>), and starts over
        /// once the range is clear. Burns left out since the range was last handed over, at newer blocks, are handed over on
        /// their own once this base wait has passed.
        /// </summary>
        internal static long LeftOutRereadSeconds = 600;
        /// <summary>When the catch-up last finished a read of the whole left-out range (the doubled wait counts from here).</summary>
        private static long _leftOutRereadAt;
        /// <summary>When the left-out range, whole or its newer part, was last handed over (the base wait for a newer part counts from here).</summary>
        private static long _leftOutHandedAt;
        private static int _leftOutRereads;
        /// <summary>The newest block of the left-out range handed to the reader so far; -1 when it has not been since the range was last clear.</summary>
        private static long _leftOutRereadTo = -1;
        /// <summary>Whether the catch-up under way reads only a newer part of the left-out range: its end does not move <see cref="_leftOutRereadAt"/>.</summary>
        private static bool _leftOutPartReading;
        /// <summary>The clock the waits before the left-out range is read again are counted on, in seconds.</summary>
        internal static Func<long> LeftOutClock = () => TimeUtil.GetTime();

        /// <summary>
        /// While the node handles burns and the catch-up reader has nothing left to read, hands it the range of burns left
        /// out of a full list (<see cref="BridgeExitSyncState.LeftOutFromBlock"/>). The whole range goes once
        /// <see cref="LeftOutRereadSeconds"/>, doubled for each read that left it set again, have passed since its last read,
        /// and the range is cleared. Burns left out since the whole range was last handed over, at newer blocks, go on
        /// their own once the base wait has passed since the last hand-over, and the range keeps the older part: they are
        /// read again soon without the whole range being read again at the base wait. Reading sets the range again only for
        /// the burns in it still open (not redeemed and not refunded on the chain, as <see cref="NoteOpenBurn"/> judges each)
        /// and still left out because the list is full; a burn still open finds room in the list once there is some. So the
        /// range is cleared once no burn in it is open, not only at the next restart, and a restart does not read Base back
        /// to a range whose burns the chain has paid.
        /// </summary>
        internal static void ConsumeLeftOut(BridgeExitSyncState state, bool handling, long now)
        {
            // The wait starts over only once the range is clear and no read of it is under way: a range handed to the
            // catch-up is cleared before it is read, and set again by the read while a burn in it is still open.
            if (state.LeftOutFromBlock is not { } from)
            {
                if (state.CatchUpFromBlock == null) { _leftOutRereads = 0; _leftOutRereadTo = -1; }
                return;
            }
            if (!handling || state.CatchUpFromBlock != null) return;
            if (from > state.LastScannedBlock) return; // above the cursor: the cursor reads it
            var newest = state.LeftOutToBlock ?? from;
            var wait = Math.Min(RetakeMaxWaitSeconds, LeftOutRereadSeconds << Math.Clamp(_leftOutRereads, 0, 10));
            if (now - _leftOutRereadAt >= wait)
            {
                _leftOutHandedAt = now;
                _leftOutRereads++;
                _leftOutRereadTo = newest;
                _leftOutPartReading = false;
                var to = Math.Min(newest, state.LastScannedBlock);
                state.LeftOutFromBlock = state.LeftOutToBlock = null;
                AddToCatchUp(state, from, to);
                LogUtility.Log($"[BaseBridgeExit] Reading Base blocks {from} to {to} again in the background for the burns left out of the full list of open burns.",
                    "BaseBridgeExitWatchService.PollOnceInternal");
                SaveCursorFromPoll(state);
                return;
            }
            // Burns left out since the range was last handed over: only their part, at the base wait.
            if (_leftOutRereadTo < 0 || newest <= _leftOutRereadTo || now - _leftOutHandedAt < LeftOutRereadSeconds) return;
            var partFrom = Math.Max(from, _leftOutRereadTo + 1);
            if (partFrom > state.LastScannedBlock) return;
            var partTo = Math.Min(newest, state.LastScannedBlock);
            if (partFrom == from) state.LeftOutFromBlock = state.LeftOutToBlock = null; // all of it is newer
            else state.LeftOutToBlock = _leftOutRereadTo;                                // the older part stays, on the doubled wait
            _leftOutHandedAt = now;
            _leftOutRereadTo = partTo;
            _leftOutPartReading = true;
            AddToCatchUp(state, partFrom, partTo);
            LogUtility.Log($"[BaseBridgeExit] Reading Base blocks {partFrom} to {partTo} again in the background for the burns left out of the full list of open burns since the range was last read.",
                "BaseBridgeExitWatchService.PollOnceInternal");
            SaveCursorFromPoll(state);
        }

        /// <summary>
        /// Records a burn this node handed to the casters' consensus, read in Base block <paramref name="baseBlock"/>, with
        /// what it burned, so that <see cref="RetakeOpenBurns"/> can hand it back. A burn kept without them (before they
        /// were kept) has them filled in when it is read again.
        /// </summary>
        internal static void NoteOpenBurn(BridgeExitSyncState state, string burnId, long baseBlock,
            BurnExitConsensusService.BurnExitType? exitType = null, decimal amount = 0M, string burner = "", string destination = "")
        {
            // A destination longer than an alert carries (no address is) is kept as none: handed back, its round reads the
            // burn's own from Base and refunds it. Dropped, a caster restarted past its block never took the burn up again.
            if ((destination?.Length ?? 0) > BurnExitConsensusService.MaxAlertFieldLength) destination = "";
            if (string.IsNullOrEmpty(burnId) || !FitsAnAlert(burnId, burner, destination)) return;
            var kept = state.OpenBurns.FirstOrDefault(b => string.Equals(b.BurnId, burnId, StringComparison.Ordinal));
            if (kept != null)
            {
                if (!kept.CanBeRetaken && exitType != null)
                {
                    kept.ExitType = exitType;
                    kept.Amount = amount;
                    kept.Burner = burner ?? "";
                    kept.Destination = destination ?? "";
                }
                return;
            }
            var (tip, finalThrough) = VfxFinality();
            long? refundedAt;
            try { refundedAt = VBTCBridgeRefundState.RefundedAtHeight(burnId); }
            catch { refundedAt = null; } // read again rather than lost
            var settledAt = SettledAt(burnId, refundedAt);
            if (state.OpenBurns.Count >= MaxOpenBurns)
            {
                // Not kept, but still read again after a restart: the burns that fill the list do not push it out of reach.
                // One the chain has redeemed or refunded in a final block is not; one whose block is not final yet is.
                if (SettledFinal(settledAt, tip, finalThrough)) return;
                state.LeftOutFromBlock = Math.Min(state.LeftOutFromBlock ?? baseBlock, baseBlock);
                state.LeftOutToBlock = Math.Max(state.LeftOutToBlock ?? baseBlock, baseBlock);
                return;
            }
            // One the chain has redeemed already is kept until the block that holds it is final (PruneOpenBurns, SettledFinal).
            state.OpenBurns.Add(new OpenBridgeBurn
            {
                BurnId = burnId, BaseBlock = baseBlock,
                ExitType = exitType, Amount = amount, Burner = burner ?? "", Destination = destination ?? "",
                SettledAtVfx = settledAt ?? 0,
            });
        }

        /// <summary>
        /// Drops the open burns the chain has settled for good: redeemed (a pool unlock, or an exit that has not failed: a
        /// failed one may be exited again) or, for those older than <see cref="MaxOpenBurnAgeBlocks"/> behind Base block
        /// <paramref name="latest"/>, refunded, once the VFX block that holds it is final (<see cref="SettledFinal"/>); and any
        /// kept with a field longer than a burn alert carries. No burn is dropped for its age alone: one still unpaid stays
        /// until the chain pays or refunds it. The burns left out of a full list are read again after a restart however old
        /// they are (<see cref="ConsumeRewind"/>).
        /// </summary>
        internal static void PruneOpenBurns(BridgeExitSyncState state, long latest)
        {
            state.OpenBurns.RemoveAll(b => !FitsAnAlert(b.BurnId, b.Burner, b.Destination));
            var old = state.OpenBurns.Where(b => latest - b.BaseBlock > MaxOpenBurnAgeBlocks).Select(b => b.BurnId).ToList();
            var refunded = old.Count == 0 ? new Dictionary<string, long>(StringComparer.Ordinal) : RefundedAmong(old);
            Dictionary<string, long> redeemed;
            try { redeemed = VBTCBridgeConsumedBurn.RedeemedAtHeights(state.OpenBurns.Select(b => b.BurnId)); }
            catch { return; } // not read: every burn kept as it was, and read again
            var (tip, finalThrough) = VfxFinality();
            state.OpenBurns.RemoveAll(b =>
            {
                long? at = redeemed.TryGetValue(b.BurnId, out var r) ? r : null;
                if (refunded.TryGetValue(b.BurnId, out var f)) at = Math.Max(at ?? 0, f);
                b.SettledAtVfx = at ?? 0;
                return SettledFinal(at, tip, finalThrough);
            });
        }

        /// <summary>
        /// The VFX block that holds a burn's redemption (VBTCBridgeConsumedBurn.RedeemedAtHeight), or its refund when one is
        /// given, the higher of them; null when the chain holds neither, or when it cannot be read (kept, read again).
        /// </summary>
        private static long? SettledAt(string burnId, long? refundedAt)
        {
            long? redeemedAt;
            try { redeemedAt = VBTCBridgeConsumedBurn.RedeemedAtHeight(burnId); }
            catch { return null; } // kept: read again rather than lost
            return redeemedAt is long a ? Math.Max(a, refundedAt ?? 0) : refundedAt;
        }

        /// <summary>
        /// Whether a redemption or refund held at VFX block <paramref name="at"/> is final, so the burn is dropped: as a
        /// redemption is watched (BurnExitConsensusService.RedemptionWatchOver), from the finality enforce height once that
        /// block is final, below it after the redemption watch. Dropped at once, a reorganisation that removed the block left
        /// the burn in no list, and a restart read Base back only <see cref="RestartRewindBlocks"/>: it was neither paid nor
        /// refunded. Read from the record the chain holds now, so one removed and mined again later is watched from its new block.
        /// </summary>
        private static bool SettledFinal(long? at, long tip, long? finalThrough) =>
            at is long h && BurnExitConsensusService.RedemptionWatchOver(h, tip, finalThrough);

        /// <summary>This node's VFX tip, and from Globals.FinalityEnforceHeight the height through which it holds the chain final (long.MinValue when that cannot be read, which ends no watch).</summary>
        private static (long Tip, long? FinalThrough) VfxFinality()
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            long? finalThrough = tip + 1 >= Globals.FinalityEnforceHeight ? VerifiedXCore.Services.Finality.FinalThrough() ?? long.MinValue : null;
            return (tip, finalThrough);
        }

        /// <summary>Which of <paramref name="burnIds"/> the chain has refunded, as VBTCBridgeRefundState.IsBurnRefunded judges each, with the block that holds each refund (the higher of its own and its write height), their refunds asked for once.</summary>
        private static Dictionary<string, long> RefundedAmong(IReadOnlyCollection<string> burnIds)
        {
            var refunded = new Dictionary<string, long>(StringComparer.Ordinal);
            try
            {
                var asked = burnIds.Select(VBTCBridgeConsumedBurn.Normalize).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
                var refunds = BridgeBurnIndex.RecordsNaming(VBTCBridgeRefundState.GetCollection(), VBTCBridgeRefundState.BurnField, asked)
                    .Where(r => r.RefundId == r.BaseBurnTxHash)
                    .Select(r => (Id: VBTCBridgeConsumedBurn.Normalize(r.BaseBurnTxHash), At: Math.Max(r.VfxHeight, r.LastModifiedHeight))).ToList();
                foreach (var id in burnIds)
                {
                    var n = VBTCBridgeConsumedBurn.Normalize(id);
                    if (n.Length == 0) continue;
                    var held = refunds.Where(r => VBTCBridgeConsumedBurn.Overlaps(r.Id, n)).Select(r => r.At).ToList();
                    if (held.Count > 0) refunded[id] = held.Max();
                }
            }
            catch (Exception ex)
            {
                // Kept: read again rather than lost.
                ErrorLogUtility.LogError($"[BaseBridgeExit] The refunds could not be read to check old open burns: {ex.Message}", "BaseBridgeExitWatchService.PruneOpenBurns");
            }
            return refunded;
        }

        /// <summary>
        /// Whether a burn's id, burner and destination each fit in a burn alert (<see cref="BurnExitConsensusService.MaxAlertFieldLength"/>),
        /// longer than any Bitcoin or VFX address, and every caster refuses an alert with a longer field. A burn that does
        /// not fit is not kept with the scan state, which is one database document and must stay within its size limit.
        /// </summary>
        private static bool FitsAnAlert(string? burnId, string? burner, string? destination) =>
            (burnId?.Length ?? 0) <= BurnExitConsensusService.MaxAlertFieldLength
            && (burner?.Length ?? 0) <= BurnExitConsensusService.MaxAlertFieldLength
            && (destination?.Length ?? 0) <= BurnExitConsensusService.MaxAlertFieldLength;

        /// <summary>The wait after a burn is handed back before it is handed back again: it doubles with each, up to <see cref="RetakeMaxWaitSeconds"/>.</summary>
        internal const long RetakeFirstWaitSeconds = 600;
        internal const long RetakeMaxWaitSeconds = 4 * 3600;

        /// <summary>How long after its <paramref name="retakes"/>th hand-back a burn waits before the next: 10 min, 20, 40, ... at most 4 h.</summary>
        internal static long RetakeWaitSeconds(int retakes) =>
            Math.Min(RetakeMaxWaitSeconds, RetakeFirstWaitSeconds << Math.Clamp(retakes - 1, 0, 10));

        /// <summary>The most burns handed back in one pass (each is due at once for the sweep's round); the rest wait for the next pass.</summary>
        internal const int MaxRetakesPerPass = BurnExitConsensusService.MaxRoundsPerSweep;

        private sealed class RetakeState
        {
            public int Count;
            public long NextAt;
        }

        /// <summary>The burns handed back while this node runs: how often, and when the next may be. Kept only for open burns.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, RetakeState> Retakes = new(StringComparer.Ordinal);

        /// <summary>Test seam: forget the burns handed back.</summary>
        internal static void ResetRetakesForTests() => Retakes.Clear();

        /// <summary>The most transactions a block's burns are read from by their receipts: more than a Base block holds.</summary>
        internal const int MaxReceiptsRead = 10_000;

        /// <summary>How long reading a block's burns from its receipts may take in all, before the provider's read of it fails.</summary>
        internal static TimeSpan ReceiptsReadLimit = TimeSpan.FromSeconds(60);

        /// <summary>
        /// The burns of Base block <paramref name="block"/> read from the receipts of its transactions, for a block kept to
        /// be read again whose logs a provider will not serve in one answer: more logs than it answers at once, or an answer
        /// longer than it sends. The receipts are read one after another, each made into logs field by field
        /// (BaseRpc.StreamedReceiptLogsAsync), all of them together no longer than a one-block read's answer
        /// (BaseRpc.MaxOneBlockAnswerBytes), and the block's answer and all of them within <see cref="ReceiptsReadLimit"/>;
        /// only the bridge contract's logs are kept. Throws when the provider does not hold the block or one of its
        /// receipts, when an answer is not whole, or when a limit is passed.
        /// </summary>
        internal static async Task<(List<Nethereum.Contracts.EventLog<VfxExitBurnedEventDTO>> Vfx, List<Nethereum.Contracts.EventLog<BTCExitBurnedEventDTO>> Btc)> BurnsFromReceiptsAsync(
            string url, Web3 web3, long block, string? v3Contract, string btcExitContract)
        {
            // One time limit for the whole read, the block's own answer and every receipt's: each call's own limit is the
            // part of it still left.
            using var deadline = new CancellationTokenSource(ReceiptsReadLimit);
            var (hashes, _) = await BaseRpc.StreamedBlockTransactionsAsync(url, block, BaseRpc.MaxAnswerBytes, deadline.Token);
            if (hashes.Count > MaxReceiptsRead) throw new BaseProviderException($"the provider names {hashes.Count} transactions in Base block {block}");
            var budget = BaseRpc.MaxOneBlockAnswerBytes;
            var vfxHandler = string.IsNullOrEmpty(v3Contract) ? null : web3.Eth.GetEvent<VfxExitBurnedEventDTO>(v3Contract);
            var btcHandler = web3.Eth.GetEvent<BTCExitBurnedEventDTO>(btcExitContract);
            var vfx = new List<Nethereum.Contracts.EventLog<VfxExitBurnedEventDTO>>();
            var btc = new List<Nethereum.Contracts.EventLog<BTCExitBurnedEventDTO>>();
            foreach (var hash in hashes)
            {
                if (budget <= 0) throw new HttpRequestException($"the receipts of Base block {block} are longer than a one-block read takes");
                // Both kinds may be one contract's: a log is read as whichever kind its signature names.
                var (burns, bytes) = await BaseRpc.StreamedReceiptLogsAsync<object>(url, hash, budget, log =>
                    (vfxHandler != null && string.Equals(log.Address, v3Contract, StringComparison.OrdinalIgnoreCase) ? BurnOf(vfxHandler, log) : null)
                    ?? (object?)(string.Equals(log.Address, btcExitContract, StringComparison.OrdinalIgnoreCase) ? BurnOf(btcHandler, log) : null), deadline.Token);
                budget -= bytes;
                vfx.AddRange(burns.OfType<Nethereum.Contracts.EventLog<VfxExitBurnedEventDTO>>());
                btc.AddRange(burns.OfType<Nethereum.Contracts.EventLog<BTCExitBurnedEventDTO>>());
            }
            return (vfx, btc);
        }

        /// <summary>
        /// A log read as one burn event of <paramref name="handler"/>'s kind, or null when it is not one. The log's data is
        /// let go once read into the event: nothing later reads it, and a block's logs are held as their events only.
        /// </summary>
        private static Nethereum.Contracts.EventLog<T>? BurnOf<T>(Nethereum.Contracts.Event<T> handler, FilterLog log) where T : IEventDTO, new()
        {
            var burn = handler.DecodeAllEventsForEvent(new[] { log }).FirstOrDefault();
            if (burn?.Log != null) burn.Log.Data = null;
            return burn;
        }

        /// <summary>Whether this node is in a position to hand a burn to the casters' consensus, as its other bridge loops judge it.</summary>
        private static bool HandlesBurnsNow() =>
            Globals.IsBlockCaster && Globals.IsChainSynced && !Globals.IsResyncing && !Globals.StopAllTimers;

        /// <summary>
        /// The periodic check of the open burns: drops those the chain has redeemed, or refunded more than a day ago
        /// (<see cref="PruneOpenBurns"/>), then hands back the rest that this node no longer holds a round for
        /// (<see cref="RetakeOpenBurns"/>). Returns the burns handed back.
        /// </summary>
        internal static List<string> CheckOpenBurns(BridgeExitSyncState state, long latest, long now)
        {
            // No burn is read beyond Base's head: one kept with a block that far beyond it (a block number a provider
            // gave outside the range it was asked for, kept before such logs were refused) is dropped, and so is such a
            // block among those left out of a full list. Only while Base's head is at or past the cursor: a head below the
            // block already read (a provider behind the others) does not say which blocks are beyond Base.
            if (latest >= state.LastScannedBlock)
            {
                state.OpenBurns.RemoveAll(b => b.BaseBlock - latest > MaxOpenBurnAgeBlocks);
                if (state.LeftOutFromBlock is { } leftFrom && leftFrom - latest > MaxOpenBurnAgeBlocks)
                    state.LeftOutFromBlock = state.LeftOutToBlock = null;
                else if (state.LeftOutToBlock is { } leftTo && leftTo - latest > MaxOpenBurnAgeBlocks)
                    state.LeftOutToBlock = latest;
            }
            PruneOpenBurns(state, latest);
            return RetakeOpenBurns(state, now);
        }

        /// <summary>
        /// Hands an open burn back to the casters' consensus, as if just read on Base, when this node holds no record of it.
        /// A burn's record is in memory only: one whose round failed for a reason that can pass (no proposals in the round,
        /// no pool liquidity or no lock its plan could draw, the exit transaction not built) is pruned about an hour later
        /// (BurnExitConsensusService.PruneExpiredRecords), and nothing took the burn up again until the node restarted
        /// and read Base back to it (<see cref="ConsumeRewind"/>). Called right after <see cref="PruneOpenBurns"/>, so
        /// a burn left is one the chain has not redeemed or whose redemption is not final yet (that one is left alone); a burn the chain has refunded, or
        /// one this node still holds a record of (a round under way, an exit sent, a failure not yet pruned), is left
        /// alone. Each burn is handed back at most once a pass and waits <see cref="RetakeWaitSeconds"/> before the next,
        /// so one that keeps failing for a lasting reason does not loop. Only this node's caster is affected.
        /// </summary>
        internal static List<string> RetakeOpenBurns(BridgeExitSyncState state, long now)
        {
            var retaken = new List<string>();
            var open = new HashSet<string>(state.OpenBurns.Select(b => b.BurnId), StringComparer.Ordinal);
            foreach (var gone in Retakes.Keys.Where(id => !open.Contains(id)).ToList())
                Retakes.TryRemove(gone, out _);
            if (!HandlesBurnsNow()) return retaken;

            // Oldest first by the Base block each was read in: a range's pool-unlock burns are kept before its Bitcoin exits.
            foreach (var burn in state.OpenBurns.OrderBy(b => b.BaseBlock).ToList())
            {
                if (retaken.Count >= MaxRetakesPerPass) break;
                if (burn.ExitType is not { } exitType || !burn.CanBeRetaken) continue; // kept before its fields were: see OpenBridgeBurn
                if (burn.SettledAtVfx > 0) continue;                                    // the chain holds it: kept only until that is final
                if (retaken.Contains(burn.BurnId) || BurnExitConsensusService.Tracks(burn.BurnId)) continue;
                Retakes.TryGetValue(burn.BurnId, out var earlier);
                if (earlier != null && now < earlier.NextAt) continue;
                if (VBTCBridgeRefundState.IsBurnRefunded(burn.BurnId)) continue;

                var count = (earlier?.Count ?? 0) + 1;
                var wait = RetakeWaitSeconds(count);
                Retakes[burn.BurnId] = new RetakeState { Count = count, NextAt = now + wait };
                retaken.Add(burn.BurnId);

                LogUtility.Log($"[BaseBridgeExit] Handing burn {burn.BurnId} (read in Base block {burn.BaseBlock}) back to consensus: the chain has not redeemed or refunded it and this caster holds no round of it (its last one failed and was dropped). Hand-back {count}; the next waits at least {wait / 60} min.",
                    "BaseBridgeExitWatchService.RetakeOpenBurns");

                var burnId = burn.BurnId;
                var isBtcExit = exitType == BurnExitConsensusService.BurnExitType.BtcExit;
                _ = BurnExitConsensusService.HandleDetectedBurn(
                        burnId, exitType, "",
                        isBtcExit ? burn.Destination : "", burn.Amount, burn.Burner,
                        vfxDestinationAddress: isBtcExit ? "" : burn.Destination)
                    .ContinueWith(t =>
                        ErrorLogUtility.LogError($"[BaseBridgeExit] HandleDetectedBurn ({exitType}) faulted for re-taken burn {burnId}: {t.Exception?.InnerException?.Message}",
                            "BaseBridgeExitWatchService.RetakeOpenBurns"),
                        TaskContinuationOptions.OnlyOnFaulted);
            }
            return retaken;
        }

        /// <summary>Base blocks (about ten minutes) read again once when the path-audit rules begin; see <see cref="ConsumeRulesFlip"/>.</summary>
        internal const long RulesFlipRewindBlocks = 300;
        private static bool? _positionedSeen;

        /// <summary>
        /// When this node sees the path-audit rules begin (a burn of a batched transaction is named by its position from
        /// them, <see cref="BurnIdsOf"/>), the last <see cref="RulesFlipRewindBlocks"/> Base blocks are read once more. A
        /// batch named by its bare hash just before and checked just after was refused as "multiple burn events" and
        /// failed for good; read again it is named by position, new keys its failed record does not block, and a burn the
        /// bare hash already redeemed stays redeemed (VBTCBridgeConsumedBurn.Overlaps) (#294).
        /// </summary>
        internal static void ConsumeRulesFlip(BridgeExitSyncState state)
        {
            var positioned = (Globals.LastBlock?.Height ?? -1) + 1 >= Globals.PathAuditRulesHeight; // as BurnIdsOf judges it
            var before = _positionedSeen;
            _positionedSeen = positioned;
            if (before != false || !positioned) return; // only a flip this process saw
            var back = Math.Max(0, state.LastScannedBlock - RulesFlipRewindBlocks);
            if (back >= state.LastScannedBlock) return;
            LogUtility.Log($"[BaseBridgeExit] The path-audit rules have begun: reading Base again from block {back + 1} (cursor was {state.LastScannedBlock}).",
                "BaseBridgeExitWatchService.PollOnceInternal");
            state.MoveTo(back);
            SaveCursorFromPoll(state);
        }

        /// <summary>Test seam: forget the start and handling history.</summary>
        internal static void ResetRewindForTests()
        {
            _started = false;
            _cursorWhenNotHandling = null;
            _positionedSeen = null;
            _openBurnsPrunedAt = 0;
            _leftOutRereadAt = 0;
            _leftOutRereads = 0;
            _leftOutRereadTo = -1;
            _leftOutHandedAt = 0;
            _leftOutPartReading = false;
        }

        /// <summary>A burn log's place: its transaction and its index (logs of one transaction share a block).</summary>
        private static (string TxHash, BigInteger LogIndex) BurnLogKey(FilterLog log) =>
            (log.TransactionHash.ToLowerInvariant(), log.LogIndex?.Value ?? BigInteger.Zero);

        /// <summary>
        /// Each bridge burn log's id (<see cref="BaseBridgeService.BurnId"/>): its transaction's hash, or with its position
        /// among that transaction's bridge burns (both kinds, in emitted order) when it holds several. Before the path-audit
        /// rules, which a position is named under, every burn is its transaction's hash, as it was: a positioned id was
        /// refused by every caster's receipt check and both burns of the transaction failed for good (#291).
        /// </summary>
        internal static Dictionary<(string TxHash, BigInteger LogIndex), string> BurnIdsOf(IEnumerable<FilterLog> logs)
        {
            var positioned = (Globals.LastBlock?.Height ?? -1) + 1 >= Globals.PathAuditRulesHeight; // as BaseBridgeService.BurnAt judges it
            var ids = new Dictionary<(string TxHash, BigInteger LogIndex), string>();
            foreach (var tx in logs.Where(l => l != null && !string.IsNullOrEmpty(l.TransactionHash)).GroupBy(l => l.TransactionHash.ToLowerInvariant()))
            {
                var ordered = tx.GroupBy(BurnLogKey).Select(g => g.First()).OrderBy(l => l.LogIndex?.Value ?? BigInteger.Zero).ToList();
                for (var i = 0; i < ordered.Count; i++)
                    ids[BurnLogKey(ordered[i])] = BaseBridgeService.BurnId(ordered[i].TransactionHash, i, positioned ? ordered.Count : 1);
            }
            return ids;
        }

        private static async Task<(int Processed, long ScannedToBlock, string Message)> PollOnceInternal()
        {
            // The burns read here start an exit: authorizing reads. No single provider decides what the watch reads.
            // Every configured provider that is on Base is asked for its finalized block (the newest one Base will not
            // replace), and the watch reads to the newest block that BaseRpc.RequiredAgreement of them hold final: a burn
            // in a block after it is read once that block is final, so no exit starts from a burn Base can still drop.
            // With fewer providers to read from, nothing is read: that is the providers' failing, not a block's.
            var providers = await BaseRpc.AuthorizingWatchProvidersAsync();
            if (providers.Count < BaseRpc.RequiredAgreement)
                throw new BaseProviderException($"Base cannot be read: {providers.Count} of the configured providers can be read from, and {BaseRpc.RequiredAgreement} are needed");
            var latest = providers.Select(p => p.Final.Number).OrderByDescending(n => n).ElementAt(BaseRpc.RequiredAgreement - 1);
            Interlocked.Exchange(ref _lastFinal, latest);
            _behind = false;

            var state = ReadCursorForPoll();

            if (state.LastScannedBlock == 0)
            {
                if (_startBlockOverride.HasValue)
                {
                    state.LastScannedBlock = Math.Max(0, _startBlockOverride.Value - 1);
                    SaveCursorFromPoll(state);
                    LogUtility.Log(
                        $"[BaseBridgeExit] BASE_BRIDGE_EXIT_FROM_BLOCK={_startBlockOverride}; scanning from block {state.LastScannedBlock + 1}",
                        "BaseBridgeExitWatchService.PollOnceInternal");
                }
                else
                {
                    state.LastScannedBlock = Math.Max(0, latest - 1);
                    SaveCursorFromPoll(state);
                    LogUtility.Log($"[BaseBridgeExit] Initialized scan cursor at block {state.LastScannedBlock} (only new burns after this are processed).",
                        "BaseBridgeExitWatchService.PollOnceInternal");
                    _started = true;
                    return (0, latest, "Initialized cursor; no backlog scan on first run");
                }
            }

            // The burns a caster had in hand when it stopped (detected, in consensus, sent but not mined) were only in its
            // memory, and the saved cursor is past them: once the committee had restarted, nothing took them up again
            // (fifth review, round 23). The last stretch is read again, by the catch-up reader beside the polls while the
            // cursor reads on at the head (CatchUpAsync); burns the chain has redeemed are passed over.
            // Only once this node handles burns (a synced caster): the watcher starts before the node knows it is a
            // caster, and a first poll read the whole stretch then, handed nothing on and moved past it (round 24). The
            // stretch is counted from where the cursor stood when the node last did not handle burns, so burns passed
            // over while it was not a caster (at start, or after losing its place) are read again too.
            // Each open burn costs a look-up of the exits: pruned every few minutes, not on every range read. The same
            // pass hands back to consensus the open burns this caster no longer holds a round for (RetakeOpenBurns).
            var pruneNow = TimeUtil.GetTime();
            if (pruneNow - _openBurnsPrunedAt >= OpenBurnPruneSeconds)
            {
                CheckOpenBurns(state, latest, pruneNow);
                _openBurnsPrunedAt = pruneNow;
            }
            ConsumeRewind(state, Globals.IsBlockCaster && Globals.IsChainSynced);
            ConsumeLeftOut(state, Globals.IsBlockCaster && Globals.IsChainSynced, LeftOutClock());
            ConsumeRulesFlip(state);

            // The cursor says which block was read last, by its hash. When the chain holds another block at that height,
            // what was read below the cursor is not what the chain holds now: the watch goes back before it reads on.
            await GoBackIfTheChainChangedAsync(state, providers);

            // A block the cursor moved past without reading it is read again on its own, one in turn about every
            // UnreadRetrySeconds, never two polls running (the cursor's own reading goes on in between), and only while
            // this node is a caster, which hands its burns on. One above the cursor (a rescan, a rewind or a change of
            // the chain moved it back) is left to the cursor, which reads it on its way. A block leaves the list only
            // when a caster has read it and kept and handed on every burn in it, whichever read that was.
            long? unread = null;
            var retryNow = TimeUtil.GetTime();
            if (Globals.IsBlockCaster && !_retriedLastPoll && retryNow - _unreadRetriedAt >= UnreadRetrySeconds
                && state.UnreadBlocks.FindIndex(b => b <= state.LastScannedBlock && b <= latest) is var next && next >= 0)
            {
                unread = state.UnreadBlocks[next];
                _unreadRetriedAt = retryNow;
            }
            _retriedLastPoll = unread != null;
            var retrying = unread != null;

            var from = unread ?? state.LastScannedBlock + 1;
            if (from > latest)
                return (0, state.LastScannedBlock, "No new blocks");

            // Every provider final up to the range's end is asked for it (there are BaseRpc.RequiredAgreement at least).
            // The range is sized by the providers that are final up to the watch's head, which are asked for any range.
            var span = retrying ? 1 : (_span = SpanFor(providers.Where(p => p.Final.Number >= latest).Select(p => p.Provider)));
            var to = Math.Min(from + span - 1, latest);
            var contract = BaseBridgeService.VBTCbContractAddress;
            // Whether a burn was read while this node was not a caster, so neither kept nor handed on: a block kept to be
            // read again is not cleared by such a read.
            var notHandedOn = !Globals.IsBlockCaster;
            var read = await ReadRangeAsync(providers, from, to, span, retrying, retrying ? _ => new SpanState() : SpanOf);
            var asked = read.Asked;
            var endHash = read.EndHash;
            var scanFailed = read.Failed;
            var providerAtFault = read.ProviderAtFault;
            // Whether a burn that was read could not be handled (this node's failing): the range is narrowed, as before.
            var (processed, handlingFailed, readNotHandedOn) = HandOnBurns(state, read);
            notHandedOn |= readNotHandedOn;
            if (handlingFailed) scanFailed = true;

            if (retrying)
            {
                // Read, and its burns kept and handed on: cleared. Not read, or a burn in it read while this node was not a
                // caster (its role changed during the read): kept, after the others, and read again in its turn.
                state.UnreadBlocks.Remove(from);
                if (scanFailed || notHandedOn) state.UnreadBlocks.Add(from);
                else if (!notHandedOn) LogUtility.Log($"[BaseBridgeExit] Base block {from}, which the cursor had moved past without reading it, has now been read.",
                    "BaseBridgeExitWatchService.PollOnceInternal");
                SaveCursorFromPoll(state);
                _behind = true; // the cursor's own reading goes on at the next poll
                return (processed, state.LastScannedBlock, scanFailed || notHandedOn
                    ? $"Base block {from} (moved past earlier) could not be read again yet"
                    : $"Base block {from} (moved past earlier) read");
            }

            // A range whose logs could not be read is read again next time: moving past it lost any burn in it on this
            // caster, and on every caster whose reads failed alike (fifth review, round 20). Burns already handled are
            // skipped on the second read.
            if (scanFailed)
            {
                if (handlingFailed)
                    foreach (var provider in asked) SpanOf(provider).Span = SpanOf(provider).AfterFailure(span);
                if (span > 1)
                    return (processed, state.LastScannedBlock, $"Base log query failed; the range is read again next poll, {SpanFor(asked)} block(s) at a time");
                // The cursor moves past a block only for failures of its own (a block the providers cannot serve while
                // they serve the next), and the block is kept to be read again. When too few providers were in a position
                // to read it (not on Base, or their logs are not Base's), the block was not read at all: however often
                // that repeats, the block waits, and is read once enough providers that are right answer.
                if (providerAtFault)
                    return (processed, state.LastScannedBlock, "Too few Base providers gave an answer that is Base's; the block is read again, not passed over");
                // The failures are counted for this block alone: those of another block (one a rescan moved the cursor
                // away from) do not count toward moving past this one.
                if (_failingBlock != from) { _failingBlock = from; _singleBlockFailures = 0; }
                if (++_singleBlockFailures < SingleBlockFailuresBeforeSkip)
                    return (processed, state.LastScannedBlock, "Base log query failed for one block; read again next poll");
                // Moved past only when the providers read the next block: during an outage the watcher waits (round 22).
                if (!await CanReadLogs(providers.Where(p => p.Final.Number >= from + 1).Select(p => p.Provider).ToList(), contract, from + 1, latest))
                {
                    _singleBlockFailures = SingleBlockFailuresBeforeSkip - 1;
                    return (processed, state.LastScannedBlock, "Base log queries are failing; waiting for the providers");
                }
                // The block is not passed over: it is kept and read again on its own until enough providers read it, so a
                // burn in it is taken then. With the list full, the cursor waits here.
                if (!state.UnreadBlocks.Contains(from) && state.UnreadBlocks.Count >= BridgeExitSyncState.MaxUnreadBlocks)
                {
                    _singleBlockFailures = SingleBlockFailuresBeforeSkip - 1;
                    ErrorLogUtility.LogError($"[BaseBridgeExit] Base block {from} could not be read {SingleBlockFailuresBeforeSkip} times and {BridgeExitSyncState.MaxUnreadBlocks} other blocks are waiting to be read again; the watch waits at this block. Configure Base providers that serve these blocks' logs.",
                        "BaseBridgeExitWatchService.PollOnceInternal");
                    return (processed, state.LastScannedBlock, "A Base block cannot be read and too many others wait to be read again; waiting at this block");
                }
                if (!state.UnreadBlocks.Contains(from)) state.UnreadBlocks.Add(from);
                ErrorLogUtility.LogError($"[BaseBridgeExit] Base block {from} could not be read {SingleBlockFailuresBeforeSkip} times; reading on past it, and reading it again on its own until the providers serve it.",
                    "BaseBridgeExitWatchService.PollOnceInternal");
            }
            _singleBlockFailures = 0;

            // A block kept to be read again that the cursor has now read, as a caster that kept and handed on every burn
            // in the range, is cleared.
            if (!scanFailed && !notHandedOn) state.UnreadBlocks.RemoveAll(b => b >= from && b <= to);
            if (scanFailed) state.MoveTo(to); // moved past, not read: its hash is not known
            else state.Advance(to, endHash);
            SaveCursorFromPoll(state);
            _behind = to < latest;

            return (processed, to, processed > 0 ? $"Processed {processed} exit burn(s)" : "OK");
        }

        /// <summary>What one read of a range of Base blocks gave: see <see cref="ReadRangeAsync"/>.</summary>
        private sealed class RangeRead
        {
            /// <summary>The providers asked: every one final up to the range's end.</summary>
            public List<string> Asked = new();
            /// <summary>The hash of the range's last block as BaseRpc.RequiredAgreement providers name it alike; empty when fewer do.</summary>
            public string EndHash = "";
            public List<(Nethereum.Contracts.EventLog<VfxExitBurnedEventDTO> Event, string BurnId)> Vfx = new();
            public List<(Nethereum.Contracts.EventLog<BTCExitBurnedEventDTO> Event, string BurnId)> Btc = new();
            /// <summary>Whether fewer than BaseRpc.RequiredAgreement providers read the range: it is not passed.</summary>
            public bool Failed;
            /// <summary>
            /// Whether the range could not be passed because of the providers, not because of the range: too few of them
            /// were in a position to read it at all (not on Base, or what they served is not Base's). Such a poll says
            /// nothing about the block, so it never counts toward passing a block over.
            /// </summary>
            public bool ProviderAtFault;
        }

        /// <summary>
        /// Reads the burns of Base blocks <paramref name="from"/> to <paramref name="to"/> from every provider final up to
        /// <paramref name="to"/>, <paramref name="span"/> blocks asked at once (a block read again on its own when
        /// <paramref name="retrying"/>); each provider's read sizes its span through <paramref name="spanStateOf"/>. Reads only:
        /// nothing is handed on and the scan state is not touched (<see cref="HandOnBurns"/>).
        /// </summary>
        private static async Task<RangeRead> ReadRangeAsync(IReadOnlyList<(string Provider, BaseBlock Final)> providers,
            long from, long to, int span, bool retrying, Func<string, SpanState> spanStateOf)
        {
            var asked = providers.Where(p => p.Final.Number >= to).Select(p => p.Provider).ToList();
            var contract = BaseBridgeService.VBTCbContractAddress;
            var scanFailed = false;
            var providerAtFault = false;

            // Both kinds of burn are read before either is handled: a burn's id counts every bridge burn of its transaction
            // (BaseBridgeService.BurnId). A provider that could not read one kind has not read the range.
            var v3Contract = BaseBridgeService.ContractAddress;
            var v2Contract = BaseBridgeService.ContractAddress; // also scan the V2 contract if configured
            var btcExitContract = !string.IsNullOrEmpty(v2Contract) ? v2Contract : contract;
            bool InRange(FilterLog? log) => log == null || (log.BlockNumber?.Value is { } n && n >= from && n <= to);
            // One block's events are read whatever they come to (BaseRpc.MaxOneBlockAnswerBytes), made into logs field by
            // field (BaseRpc.StreamedLogsAsync): every provider asked may answer that much, a dishonest one too, and an
            // answer parsed into a tree of tokens took about twenty times its length. Wider ranges are held to the usual answer.
            async Task<List<Nethereum.Contracts.EventLog<T>>> BurnsOf<T>(string url, Web3 web3, string address) where T : IEventDTO, new()
            {
                var handler = web3.Eth.GetEvent<T>(address);
                var filter = handler.CreateFilterInput(new BlockParameter(new HexBigInteger(from)), new BlockParameter(new HexBigInteger(to)));
                if (span != 1) return await handler.GetAllChangesAsync(filter);
                return await BaseRpc.StreamedLogsAsync(url, filter, BaseRpc.MaxOneBlockAnswerBytes, log => BurnOf(handler, log));
            }
            var reads = await BaseRpc.AuthorizingEachAsync(asked, async (url, web3) =>
            {
                List<Nethereum.Contracts.EventLog<VfxExitBurnedEventDTO>> vfx;
                List<Nethereum.Contracts.EventLog<BTCExitBurnedEventDTO>> btc;
                try
                {
                    vfx = string.IsNullOrEmpty(v3Contract) ? new() : await BurnsOf<VfxExitBurnedEventDTO>(url, web3, v3Contract);
                    btc = await BurnsOf<BTCExitBurnedEventDTO>(url, web3, btcExitContract);
                }
                catch (Exception ex) when (retrying && ex is not BaseProviderException)
                {
                    // A block read past unread, whose logs this provider will not serve (more logs than it answers at once,
                    // or an answer longer than it sends): read from the receipts of its transactions instead.
                    (vfx, btc) = await BurnsFromReceiptsAsync(url, web3, from, v3Contract, btcExitContract);
                }
                // The contract writes its own chain's id into every burn: a log that names another chain is not Base's,
                // and this provider has not read the range.
                if (vfx.Any(e => e.Event != null && !BaseRpc.IsExpectedChain(e.Event.ChainId))
                    || btc.Any(e => e.Event != null && !BaseRpc.IsExpectedChain(e.Event.ChainId)))
                    throw new BaseProviderException(BaseBridgeService.BurnOnAnotherChain);
                // Every log served is of a block in the range asked for: a log that names another block (or none) is not
                // Base's answer to this read, and nothing this provider served is taken from it. Taken, such a block
                // number would be kept with the burn, or fail every poll when it does not fit in 64 bits.
                if (vfx.Any(e => !InRange(e.Log)) || btc.Any(e => !InRange(e.Log)))
                    throw new BaseProviderException($"the provider served a burn log outside Base blocks {from} to {to}");
                // The provider says which block the range ended at. One that does not hold that block has not read the
                // range: a backend behind the head answers a range it does not hold with no logs, which would read as
                // "no burns" and move the cursor past them.
                var last = await web3.Eth.Blocks.GetBlockWithTransactionsHashesByNumber.SendRequestAsync(new BlockParameter(new HexBigInteger(to)));
                if (last == null || string.IsNullOrEmpty(last.BlockHash))
                    throw new BaseProviderException($"the provider does not hold Base block {to}");
                return (Vfx: vfx, Btc: btc, Hash: last.BlockHash.ToLowerInvariant());
            });
            // The block the range ended at, as BaseRpc.RequiredAgreement providers name it alike: only their reads count
            // toward passing the range.
            var endHash = reads.Where(r => r.Read).GroupBy(r => r.Value.Hash, StringComparer.Ordinal)
                .Where(g => g.Count() >= BaseRpc.RequiredAgreement).Select(g => g.Key).FirstOrDefault() ?? "";

            // What any provider serves is a burn to look into: one provider cannot hide a burn from the watch. It is not
            // yet a burn: before anything is signed for it, the casters' check holds it to a final receipt that
            // BaseRpc.RequiredAgreement providers give alike. A burn's id is taken from the logs of the provider that
            // served it, so a log one provider adds to a transaction does not rename the burn the others serve.
            var vfxExitLogs = new List<(Nethereum.Contracts.EventLog<VfxExitBurnedEventDTO> Event, string BurnId)>();
            var btcLogs = new List<(Nethereum.Contracts.EventLog<BTCExitBurnedEventDTO> Event, string BurnId)>();
            var taken = new HashSet<string>(StringComparer.Ordinal);
            var readBy = 0;
            var rangeFaults = 0;
            foreach (var read in reads)
            {
                // A block read again on its own says nothing of the span the cursor reads at: it is left as it is.
                var spanState = spanStateOf(read.Provider);
                if (!read.Read)
                {
                    spanState.ReadLast = false;
                    if (!read.ProviderAtFault)
                    {
                        rangeFaults++;
                        spanState.Span = spanState.AfterFailure(span);
                    }
                    LogUtility.Log($"[BaseBridgeExit] Burn log query error ({BaseRpc.NameOf(read.Provider)}): {read.Reason}",
                        "BaseBridgeExitWatchService.PollOnceInternal");
                    continue;
                }
                spanState.ReadLast = read.Value.Hash == endHash;
                if (spanState.ReadLast) readBy++;
                spanState.Span = spanState.AfterSuccess(span);
                var ids = BurnIdsOf(read.Value.Vfx.Select(e => e.Log).Concat(read.Value.Btc.Select(e => e.Log)));
                foreach (var ev in read.Value.Vfx)
                {
                    if (ev.Log == null || string.IsNullOrEmpty(ev.Log.TransactionHash)) continue;
                    var id = ids[BurnLogKey(ev.Log)];
                    if (taken.Add($"V|{id}|{ev.Event?.Amount}|{ev.Event?.VfxDestinationAddress}|{ev.Event?.Burner?.ToLowerInvariant()}"))
                        vfxExitLogs.Add((ev, id));
                }
                foreach (var ev in read.Value.Btc)
                {
                    if (ev.Log == null || string.IsNullOrEmpty(ev.Log.TransactionHash)) continue;
                    var id = ids[BurnLogKey(ev.Log)];
                    if (taken.Add($"B|{id}|{ev.Event?.Amount}|{ev.Event?.BtcDestination}|{ev.Event?.Burner?.ToLowerInvariant()}"))
                        btcLogs.Add((ev, id));
                }
            }
            // The range is passed only once BaseRpc.RequiredAgreement providers have read it: fewer, and a burn the
            // others would have served could be left behind the cursor.
            if (readBy < BaseRpc.RequiredAgreement)
            {
                scanFailed = true;
                providerAtFault = readBy + rangeFaults < BaseRpc.RequiredAgreement;
            }
            return new RangeRead { Asked = asked, EndHash = endHash, Vfx = vfxExitLogs, Btc = btcLogs, Failed = scanFailed, ProviderAtFault = providerAtFault };
        }

        /// <summary>
        /// Keeps each burn of a range read (<see cref="ReadRangeAsync"/>) for a restart (<see cref="NoteOpenBurn"/>) and hands
        /// it to the casters' consensus unless it is handled already. Returns the burns handed on, whether handling one
        /// failed, and whether a burn was read while this node was not a caster, so neither kept nor handed on.
        /// </summary>
        private static (int Processed, bool HandlingFailed, bool NotHandedOn) HandOnBurns(BridgeExitSyncState state, RangeRead range)
        {
            var (vfxExitLogs, btcLogs) = (range.Vfx, range.Btc);
            var v3Contract = BaseBridgeService.ContractAddress;
            var processed = 0;
            var handlingFailed = false;
            var notHandedOn = false;

            // --- VfxExitBurned events (V3 burnForVfxExit → pool-based unlock) ---
            try
            {
                if (!string.IsNullOrEmpty(v3Contract))
                {
                    foreach (var (ev, burnId) in vfxExitLogs)
                    {
                        var log = ev.Log;
                        var burner = ev.Event?.Burner ?? "";
                        var amount = ev.Event?.Amount ?? BigInteger.Zero;
                        var vfxDest = BaseBridgeService.BoundedDestination(ev.Event?.VfxDestinationAddress);
                        if (string.IsNullOrEmpty(burner) || string.IsNullOrEmpty(vfxDest)) continue;
                        if (amount > long.MaxValue || amount <= 0) continue;

                        if (string.IsNullOrEmpty(log.TransactionHash)) continue;
                        var txHash = burnId; // the burn's id: its transaction's hash, with its position when that holds several

                        // Kept for a restart until the chain redeems it, also when this read repeats one whose state was not saved.
                        if (!Globals.IsBlockCaster) notHandedOn = true;
                        else NoteOpenBurn(state, txHash, (long)(log.BlockNumber?.Value ?? 0),
                            BurnExitConsensusService.BurnExitType.VfxPoolUnlock, (decimal)amount / 100_000_000M, burner, vfxDest);

                        if (BurnExitConsensusService.IsAlreadyProcessed(txHash, BurnExitConsensusService.BurnExitType.VfxPoolUnlock, (decimal)amount / 100_000_000M, burner, "", vfxDest))
                            continue;

                        var amountDecimal = (decimal)amount / 100_000_000M;

                        LogUtility.Log($"[BaseBridgeExit] Detected VfxExitBurned (V3 pool): {LogField(txHash)}, amount={amountDecimal}, vfxDest={vfxDest}",
                            "BaseBridgeExitWatchService.PollOnceInternal");

                        if (Globals.IsBlockCaster)
                        {
                            _ = BurnExitConsensusService.HandleDetectedBurn(
                                txHash,
                                BurnExitConsensusService.BurnExitType.VfxPoolUnlock,
                                "", "", amountDecimal, burner,
                                vfxDestinationAddress: vfxDest)
                                .ContinueWith(t =>
                                {
                                    if (t.IsFaulted)
                                        ErrorLogUtility.LogError($"[BaseBridgeExit] HandleDetectedBurn (VfxPoolUnlock) faulted for {txHash}: {t.Exception?.InnerException?.Message}",
                                            "BaseBridgeExitWatchService.PollOnceInternal");
                                }, TaskContinuationOptions.OnlyOnFaulted);
                        }

                        processed++;
                    }
                }
            }
            catch (Exception v3Ex)
            {
                handlingFailed = true;
                LogUtility.Log($"[BaseBridgeExit] VfxExitBurned scan error: {v3Ex.Message}",
                    "BaseBridgeExitWatchService.PollOnceInternal");
            }

            // --- BTCExitBurned events (burnForBTCExit → direct BTC withdrawal) ---
            try
            {
                foreach (var (ev, burnId) in btcLogs)
                {
                    var log = ev.Log;
                    var burner = ev.Event?.Burner ?? "";
                    var amount = ev.Event?.Amount ?? BigInteger.Zero;
                    var btcDest = BaseBridgeService.BoundedDestination(ev.Event?.BtcDestination);
                    if (string.IsNullOrEmpty(burner)) continue;
                    // A destination that is empty once trimmed is no address: from Globals.BridgeUnpayableBurnRefundHeight its
                    // burn goes to the casters, who refund it; before, it is passed over as it always was.
                    if (string.IsNullOrEmpty(btcDest) && VBTCService.NextBlockHeight < Globals.BridgeUnpayableBurnRefundHeight) continue;
                    if (amount > long.MaxValue || amount <= 0) continue;

                    if (string.IsNullOrEmpty(log.TransactionHash)) continue;
                    var txHash = burnId; // the burn's id: its transaction's hash, with its position when that holds several

                    // Kept for a restart until the chain redeems it, also when this read repeats one whose state was not saved.
                    if (!Globals.IsBlockCaster) notHandedOn = true;
                    else NoteOpenBurn(state, txHash, (long)(log.BlockNumber?.Value ?? 0),
                        BurnExitConsensusService.BurnExitType.BtcExit, (decimal)amount / 100_000_000M, burner, btcDest);

                    if (BurnExitConsensusService.IsAlreadyProcessed(txHash, BurnExitConsensusService.BurnExitType.BtcExit, (decimal)amount / 100_000_000M, burner, btcDest, ""))
                        continue;

                    var amountDecimal = (decimal)amount / 100_000_000M;

                    LogUtility.Log($"[BaseBridgeExit] Detected BTCExitBurned: {LogField(txHash)}, amount={amountDecimal}, dest={btcDest}",
                        "BaseBridgeExitWatchService.PollOnceInternal");

                    // Feed into BurnExitConsensusService for caster consensus + FROST
                    if (Globals.IsBlockCaster)
                    {
                        _ = BurnExitConsensusService.HandleDetectedBurn(
                            txHash,
                            BurnExitConsensusService.BurnExitType.BtcExit,
                            "", btcDest, amountDecimal, burner)
                            .ContinueWith(t =>
                            {
                                if (t.IsFaulted)
                                    ErrorLogUtility.LogError($"[BaseBridgeExit] HandleDetectedBurn (BtcExit) faulted for {txHash}: {t.Exception?.InnerException?.Message}",
                                        "BaseBridgeExitWatchService.PollOnceInternal");
                            }, TaskContinuationOptions.OnlyOnFaulted);
                    }

                    processed++;
                }
            }
            catch (Exception btcEx)
            {
                handlingFailed = true;
                LogUtility.Log($"[BaseBridgeExit] BTCExitBurned scan error: {btcEx.Message}",
                    "BaseBridgeExitWatchService.PollOnceInternal");
            }
            return (processed, handlingFailed, notHandedOn);
        }
    }
}
