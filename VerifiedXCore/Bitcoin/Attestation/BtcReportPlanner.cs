using System.Numerics;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation.Net;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>One report a validator should sign, unsigned.</summary>
    public sealed class BtcPlannedReport
    {
        public const string Replacement = "header replacement";
        public const string Rewind = "rewind";
        public const string Part = "next part";
        public const string Backfill = "backfill";
        public const string Forward = "forward";
        public const string Quiet = "quiet";

        public string Kind { get; init; } = "";
        public BtcReport Report { get; init; } = null!;
    }

    /// <summary>What a validator should sign now, and what it is waiting for.</summary>
    public sealed class BtcPlan
    {
        /// <summary>
        /// The reports to sign: none, one, or two (a backfill and the next forward or quiet report are both true at
        /// once; whichever gathers its signatures first is mined and the other is rebuilt from the new state).
        /// </summary>
        public List<BtcPlannedReport> Reports { get; } = new();
        /// <summary>Why something cannot be built yet (a block not fetched, a view that is behind); null when nothing is waited for.</summary>
        public string? Waiting { get; set; }

        internal BtcPlan With(string kind, BtcReport report)
        {
            Reports.Add(new BtcPlannedReport { Kind = kind, Report = report });
            return this;
        }
    }

    /// <summary>
    /// Decides what a validator offers its signature for (plan 3.4). There is no leader and no proposal: a report is
    /// a function of chain state and of Bitcoin, so every validator that holds the same Bitcoin blocks builds the same
    /// bytes and their signatures meet on one hash.
    ///
    /// <list type="number">
    /// <item>The attested headers are no longer Bitcoin's best chain: the header replacement, and nothing else; or,
    /// when the reorganisation reaches blocks whose events were applied, the rewind. (When a block's report is under
    /// way and that block is still on the chain, its remaining parts come first.)</item>
    /// <item>A block's report is under way: its next part, built from the state the mined parts left, and nothing else.</item>
    /// <item>Otherwise both of these, when they exist:
    ///   <list type="bullet">
    ///   <item>a backfill: an already-reported block holds something unrecorded for a vault (a deposit mined before
    ///   the vault was created), lowest block first;</item>
    ///   <item>the forward report: the first buried block above the events-through height that holds a vault event,
    ///   with the headers through that block plus the depth and no further; or, when a whole quiet range holds none
    ///   and is buried, the quiet report.</item>
    ///   </list></item>
    /// </list>
    /// A block above the events-through height that has not been fetched is never skipped: the answer is to wait.
    ///
    /// The fields of this class are a memo of work already done (which blocks were found empty against which state).
    /// They never change what a report contains; <see cref="Reset"/> forgets them.
    /// </summary>
    public sealed class BtcReportPlanner
    {
        /// <summary>
        /// How far below the events-through height a newly started validator looks for unrecorded events. Within the
        /// blocks a node keeps and a pruned peer serves (288); a vault created while the validator runs is swept from its
        /// own first watched block, however far the events-through height has moved since.
        /// </summary>
        public const int SweepBack = BtcAttestRules.QuietBlocks + 96;

        /// <summary>The blocks a pruned peer serves: on a first run, a vault watched from within them is swept from its first watched block.</summary>
        public const int ServedBlocks = 288;

        /// <summary>
        /// On a first run (no saved position), a key recorded within this many VFX blocks is swept from its first watched
        /// block, however far back that is (about four days). An owed backfill is a recent key's: a deposit sent before its
        /// vault was created, or a payment to a key made on another branch (watched from when the key it replaced fell due:
        /// further back than a pruned peer serves, and longer than a validator puts a re-key back for, SignedRequestCarry).
        /// Sweeping every key's history instead would fetch every Bitcoin block since the checkpoint.
        /// </summary>
        public const int RecentKeyVfxBlocks = 30_000;

        /// <summary>
        /// How long the sweep stays on one block (not fetched yet, or its backfill offered and not reported) before it sets
        /// the block aside and goes on: one backfill that cannot gather enough signatures held up every later one.
        /// </summary>
        internal static TimeSpan StepOverAfter = TimeSpan.FromMinutes(10);
        /// <summary>Blocks set aside at most; with as many, the sweep waits on the block it is on.</summary>
        public const int MaxSetAside = 256;
        /// <summary>The clock the sweep's waits are measured by. Replaceable for tests.</summary>
        internal Func<DateTime> Now = () => DateTime.UtcNow;

        /// <summary>
        /// The buried blocks found to hold no vault event, each with what it was found empty against: its hash, the newest
        /// block that made a key row, and the block of the last Bitcoin report applied. Only those can give an empty block
        /// an event: an output counts when a key row watches its script, an input when it spends a coin that is recorded
        /// and not spent, and only a report or a rewind records a coin or takes back its spend. A coin held for a
        /// withdrawal or let go of again changes neither, nor does a key row written again.
        /// </summary>
        private readonly Dictionary<long, (string Hash, long KeysMade, long Reported)> _empty = new();
        /// <summary>The newest VFX block that made a key row (a new vault, a re-key's new key), among the rows seen through <see cref="_keysSeen"/>.</summary>
        private long _keysMade = -1;
        private long _keysSeen = -1;
        private long _sweepFrom = -1;
        private long _sweepScripts = -1;
        private long _sweepCoins = -1;
        private long _sweepReported = -1;
        /// <summary>The VFX block the stamps last seen were written by (height and hash): if it is no longer on the chain, the state was rebuilt.</summary>
        private long _anchorHeight = -1;
        private string? _anchorHash;
        /// <summary>Blocks the sweep stepped over while their backfill was still owed or they were not fetched; tried again in turn once it is through.</summary>
        private readonly SortedSet<long> _setAside = new();
        private long _waitingAt = -1;
        private DateTime _waitingSince;
        private int _revisit;

        /// <summary>
        /// Where the backfill sweep's position is kept between runs of the process (a file of this node's own, not chain
        /// state); null keeps it in memory only. A sweep still owed when the process stops is otherwise forgotten: a new
        /// process looks back a fixed distance, and a vault watched from further back was never swept again.
        /// </summary>
        private readonly Func<string?>? _positionFile;
        private bool _positionRead;
        private string? _positionWritten;
        private DateTime _positionFailureLogged = DateTime.MinValue;
        /// <summary>How many times a failure to save the position was logged.</summary>
        internal int PositionFailuresLogged { get; private set; }
        /// <summary>Why the sweep's position could not be saved, while it cannot (shown in the report service's status); null otherwise.</summary>
        public string? PositionProblem { get; private set; }

        public BtcReportPlanner(Func<string?>? positionFile = null)
        {
            _positionFile = positionFile;
        }

        /// <summary>The sweep's position, the state it was reached against, and the blocks set aside, as one line.</summary>
        private string PositionLine() =>
            $"2 {_sweepFrom} {_sweepScripts} {_sweepCoins} {_anchorHeight} {_anchorHash ?? "-"} {(_setAside.Count == 0 ? "-" : string.Join(",", _setAside))}";

        /// <summary>
        /// Takes up the sweep where the last process left it. What was saved is then judged like a memo this process
        /// made itself: <see cref="StateWentBack"/> drops it when the state is no longer the one it was reached against,
        /// and key rows and coins written since are looked at as they are after any pass. A file that does not read as
        /// a position is left alone and the first-run rule applies.
        /// </summary>
        private void ReadPosition()
        {
            try
            {
                var path = _positionFile?.Invoke();
                if (path == null || !File.Exists(path) || new FileInfo(path).Length > 8192) return;
                var parts = File.ReadAllText(path).Trim().Split(' ');
                // Version 1 (an earlier build): no blocks set aside.
                if (!(parts.Length == 6 && parts[0] == "1") && !(parts.Length == 7 && parts[0] == "2")) return;
                if (!long.TryParse(parts[1], out var from) || !long.TryParse(parts[2], out var scripts) || !long.TryParse(parts[3], out var coins)
                    || !long.TryParse(parts[4], out var anchorHeight) || from < 0 || scripts < 0 || coins < 0 || anchorHeight < 0) return;
                var setAside = new List<long>();
                if (parts.Length == 7 && parts[6] != "-")
                    foreach (var text in parts[6].Split(','))
                    {
                        if (!long.TryParse(text, out var height) || height < 0) return;
                        setAside.Add(height);
                    }
                if (setAside.Count > MaxSetAside) return;
                _setAside.UnionWith(setAside);
                _sweepFrom = from;
                _sweepScripts = scripts;
                _sweepCoins = coins;
                _anchorHeight = anchorHeight;
                _anchorHash = parts[5] == "-" ? null : parts[5];
                _positionWritten = PositionLine();
            }
            catch { }
        }

        /// <summary>Saves the sweep's position when it has changed: written whole under another name, then moved into place.</summary>
        private void WritePosition()
        {
            try
            {
                var path = _positionFile?.Invoke();
                var line = PositionLine();
                if (path == null || _sweepFrom < 0 || line == _positionWritten) return;
                File.WriteAllText(path + ".new", line);
                File.Move(path + ".new", path, overwrite: true);
                _positionWritten = line;
                PositionProblem = null;
            }
            catch (Exception ex)
            {
                PositionProblem = $"the backfill sweep's position cannot be saved ({ex.Message}); a restart now may not offer a backfill still owed";
                // Said, at most once an hour: while it lasts, a restart looks back the fixed distance only.
                if (DateTime.UtcNow - _positionFailureLogged < TimeSpan.FromHours(1)) return;
                _positionFailureLogged = DateTime.UtcNow;
                PositionFailuresLogged++;
                VerifiedXCore.Utilities.ErrorLogUtility.LogError($"The report planner's backfill sweep position could not be saved: {ex.Message}. Until it can, a backfill still owed may not be offered again after a restart.", "BtcReportPlanner.WritePosition()");
            }
        }

        public void Reset()
        {
            _empty.Clear();
            _keysMade = -1;
            _keysSeen = -1;
            _sweepFrom = -1;
            _sweepScripts = -1;
            _sweepCoins = -1;
            _sweepReported = -1;
            _anchorHeight = -1;
            _anchorHash = null;
        }

        /// <summary>
        /// Whether the memo no longer describes the state: the memo relies on stamps that only grow on one chain. They do
        /// not when state goes back (a snapshot restored, a switch to another branch of VFX blocks, a Bitcoin rewind
        /// that moved the events-through height back): a vault registered then under a stamp already seen, or blocks
        /// below the sweep's position, would never be looked at again by this process, and a deposit owed a backfill
        /// stayed uncredited (fourth review, round 3).
        /// </summary>
        internal static bool StateWentBack(long scripts, long coins, long sweepScripts, long sweepCoins, long sweepFrom, long eventsThrough,
            long anchorHeight, string? anchorHash, Func<long, string?> hashAt) =>
            scripts < sweepScripts || coins < sweepCoins
            || (sweepFrom >= 0 && sweepFrom > eventsThrough + 1)
            || (anchorHeight >= 0 && !string.Equals(hashAt(anchorHeight), anchorHash, StringComparison.Ordinal));

        /// <param name="tipHeight">
        /// The height of the VFX tip. Reports are signed under the epoch of the tip, whose signer set is in state; a
        /// report signed just before an epoch ends is still good in the next one.
        /// </param>
        public BtcPlan Plan(IBtcChainView view, long tipHeight, LiteDatabase? db = null)
        {
            db ??= BtcAttestStore.Db;
            var plan = new BtcPlan();
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null)
            {
                plan.Waiting = "the chain's view of Bitcoin has not started (no checkpoint in state)";
                return plan;
            }
            var epoch = BtcAttestRules.EpochOf(tipHeight);
            var depth = BtcAttestRules.Depth;

            // ── 1. Is the attested tip still on the chain this node follows? ────────────────────────────────
            var mine = view.HeaderAt(meta.TipHeight);
            if (mine == null)
            {
                plan.Waiting = $"this node's Bitcoin headers end at {view.TipHeight}, below the attested tip {meta.TipHeight}";
                return plan;
            }
            if (!string.Equals(mine.Hash, meta.TipHash, StringComparison.Ordinal) && PlanReplacement(plan, view, meta, epoch, db))
                return plan;

            // ── 2. A block's report under way ───────────────────────────────────────────────────────────────
            if (meta.PendingNextPart != 0)
            {
                var block = view.BlockAt(meta.PendingPartBlockHeight);
                if (block == null)
                {
                    plan.Waiting = $"Bitcoin block {meta.PendingPartBlockHeight} is not fetched yet";
                    return plan;
                }
                var rest = BtcBlockScanner.BuildForwardRest(block, meta.PendingPartBlockHeight, meta.PendingLastPosition, meta.PendingNextPart, epoch, db, maxParts: 1);
                return plan.With(BtcPlannedReport.Part, rest[0]);
            }

            var scripts = MaxStamp(db, BtcAttestStore.Scripts);
            var coins = MaxStamp(db, BtcAttestStore.Coins);
            // Stamps read while a block is being applied may be the block's own, with rows of that block still to come
            // under the same stamp: the memo would take them for done and never look at them again (fourth review, round
            // 5). A block is being applied, or has been, when the tip has moved from the one planned for (the tip moves
            // before a block's state is applied): plan again later, the memo untouched.
            if (Globals.TreisUpdating || (Globals.LastBlock?.Height ?? tipHeight) != tipHeight)
            {
                plan.Waiting = "a block is being applied; planned again after it";
                return plan;
            }
            static string? HashAt(long h) => VerifiedXCore.Data.BlockchainData.GetBlockByHeight(h)?.Hash;
            if (!_positionRead)
            {
                _positionRead = true;
                ReadPosition();
            }
            if (StateWentBack(scripts, coins, _sweepScripts, _sweepCoins, _sweepFrom, meta.EventsThroughHeight, _anchorHeight, _anchorHash, HashAt))
                Reset();
            _anchorHeight = Math.Max(scripts, coins);
            _anchorHash = HashAt(_anchorHeight);
            // The meta row is written by every report and rewind applied, and by nothing else.
            var reported = meta.LastModifiedHeight;
            if (scripts > _keysSeen)
            {
                foreach (var row in db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Find(x => x.LastModifiedHeight > _keysSeen))
                    _keysMade = Math.Max(_keysMade, row.CreatedAtVfxHeight);
                _keysSeen = scripts;
            }

            // ── 3a. Something unrecorded in a block already reported ────────────────────────────────────────
            PlanBackfill(plan, view, meta, epoch, tipHeight, scripts, coins, reported, db);
            WritePosition();

            // ── 3b. The first buried block above the events-through height with a vault event ───────────────
            // A block is reported once it is buried: `depth` headers that count are above it (on testnet4 a
            // minimum-difficulty header does not count, so the burying header can be further up than h + depth).
            var rules = BtcChainRules.Current;
            var quietThrough = meta.EventsThroughHeight + BtcAttestRules.QuietBlocks;
            var last = meta.EventsThroughHeight;
            for (var h = meta.EventsThroughHeight + 1; h <= quietThrough; h++)
            {
                var buriedAt = rules.BuriedAt(h, view.TipHeight, depth, view.HeaderAt);
                if (buriedAt == null) break; // not buried yet, and so nothing above it is
                last = h;
                var header = view.HeaderAt(h);
                if (header == null)
                {
                    plan.Waiting = $"the header of Bitcoin block {h} is not held";
                    return plan;
                }
                if (_empty.TryGetValue(h, out var memo) && memo.Hash == header.Hash && memo.KeysMade == _keysMade && memo.Reported == reported)
                    continue;

                var block = view.BlockAt(h);
                if (block == null)
                {
                    plan.Waiting = $"Bitcoin block {h} is not fetched yet";
                    return plan;
                }
                var headers = Hexes(view, meta.TipHeight + 1, buriedAt.Value);
                if (headers == null)
                {
                    plan.Waiting = $"the headers through {buriedAt.Value} are not held";
                    return plan;
                }
                var parts = BtcBlockScanner.BuildForward(block, h, headers, epoch, db, maxParts: 1);
                if (parts.Count > 0) return plan.With(BtcPlannedReport.Forward, parts[0]);
                _empty[h] = (header.Hash, _keysMade, reported);
            }

            // ── 3c. A whole quiet range, buried, with no event ──────────────────────────────────────────────
            if (last == quietThrough)
            {
                var quietBuriedAt = rules.BuriedAt(last, view.TipHeight, depth, view.HeaderAt)!.Value;
                var headers = Hexes(view, meta.TipHeight + 1, quietBuriedAt);
                if (headers == null)
                {
                    plan.Waiting = $"the headers through {quietBuriedAt} are not held";
                    return plan;
                }
                plan.With(BtcPlannedReport.Quiet, BtcBlockScanner.BuildQuiet(headers, epoch, view.HeaderAt(last)!.Hash));
            }

            foreach (var h in _empty.Keys.Where(k => k <= meta.EventsThroughHeight).ToList()) _empty.Remove(h);
            return plan;
        }

        /// <summary>
        /// The attested headers above some height are not on the chain this node follows. The replacement carries this
        /// node's headers from the last shared height up to the first one at which they outweigh what they replace:
        /// the shortest proof that the other branch is heavier, and the same for every validator on that branch.
        ///
        /// When the last shared height is below something this chain already applied (reported events, or the mined
        /// parts of a block's report that is still under way) it is a rewind instead: the same headers, and the
        /// applied events are taken back.
        ///
        /// Returns false in one case, in which the caller goes on: a block's report is under way and that block is
        /// still on this node's chain. Its remaining parts are built first (they need no new headers); the headers
        /// are replaced once the block is closed.
        /// </summary>
        private static bool PlanReplacement(BtcPlan plan, IBtcChainView view, AttestationMetaRow meta, long epoch, LiteDatabase db)
        {
            long shared = -1;
            for (var h = meta.TipHeight - 1; h >= meta.CheckpointHeight; h--)
            {
                var attested = BtcAttestStore.HeaderAt(h, db);
                if (attested != null && view.HeaderAt(h)?.Hash == attested.Hash) { shared = h; break; }
            }
            if (shared < 0)
            {
                plan.Waiting = $"this node's Bitcoin chain shares no header with the attested chain at or above the checkpoint {meta.CheckpointHeight}";
                return true;
            }
            var pending = meta.PendingNextPart != 0;
            if (pending && shared >= meta.PendingPartBlockHeight)
                return false;
            var rewind = shared < meta.EventsThroughHeight || pending;

            var replaced = BigInteger.Zero;
            for (var h = shared + 1; h <= meta.TipHeight; h++)
                replaced += BtcAttestStore.HeaderAt(h, db)?.Work() ?? BigInteger.Zero;

            var headers = new List<string>();
            var work = BigInteger.Zero;
            for (var h = shared + 1; h <= view.TipHeight && headers.Count < BtcAttestRules.MaxHeaders; h++)
            {
                var header = view.HeaderAt(h)!;
                headers.Add(header.Hex);
                work += header.Work();
                if (work > replaced)
                {
                    if (rewind) plan.With(BtcPlannedReport.Rewind, BtcBlockScanner.BuildRewind(shared, headers, epoch));
                    else plan.With(BtcPlannedReport.Replacement, BtcBlockScanner.BuildHeaderReplacement(shared, headers, epoch));
                    return true;
                }
            }
            plan.Waiting = $"this node's Bitcoin branch above {shared} does not yet carry more work than the attested one";
            return true;
        }

        /// <summary>
        /// Looks through reported blocks for events no report recorded. Only where something can have appeared: from a
        /// newly registered vault's first watched block, or from the block of a coin a backfill has just added (its
        /// spend may sit in a later reported block). A block that is no longer held is queued and the sweep goes on
        /// from it next time; it never holds up the forward report.
        /// </summary>
        private void PlanBackfill(BtcPlan plan, IBtcChainView view, AttestationMetaRow meta, long epoch, long tipHeight, long scripts, long coins, long reported, LiteDatabase db)
        {
            var floor = Math.Max(meta.CheckpointHeight + 1, meta.EventsThroughHeight - SweepBack);
            if (_sweepFrom < 0)
            {
                // First run of this process (or after a reset): what was swept before is not known. A vault created shortly
                // before may still be owed a backfill below the floor (one quiet report moves the events-through height 144
                // at once); started at the floor alone, a third of the signers restarting lost it for good (fifth review,
                // round 14). Vaults watched from within the blocks still served are swept from their first watched block.
                _sweepFrom = floor;
                var reach = Math.Max(meta.CheckpointHeight + 1, meta.EventsThroughHeight - ServedBlocks + 1);
                foreach (var row in db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Find(x => x.WatchFromBitcoinHeight >= reach && x.WatchFromBitcoinHeight < floor))
                    _sweepFrom = Math.Min(_sweepFrom, row.WatchFromBitcoinHeight);
                // And a key recorded lately from its first watched block, however far back: a start with no saved position
                // (the first on a build that keeps one, a new data folder, a save that failed) is where a backfill owed to it
                // was otherwise lost.
                var since = tipHeight - RecentKeyVfxBlocks;
                foreach (var row in db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Find(x => x.CreatedAtVfxHeight > since && x.WatchFromBitcoinHeight < floor))
                    _sweepFrom = Math.Min(_sweepFrom, Math.Max(row.WatchFromBitcoinHeight, meta.CheckpointHeight + 1));
            }
            else
            {
                // Only a key row made since the last look (a new vault, a re-key's new key): a health check or a re-key also
                // writes old rows again, and each sent every validator's sweep back to that vault's creation (round 13).
                if (scripts > _sweepScripts)
                    foreach (var row in db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Find(x => x.LastModifiedHeight > _sweepScripts))
                        if (row.CreatedAtVfxHeight > _sweepScripts)
                            _sweepFrom = Math.Min(_sweepFrom, Math.Max(row.WatchFromBitcoinHeight, meta.CheckpointHeight + 1));
                // Only when a report was applied since the last look: nothing else adds a coin, and a coin a withdrawal let
                // go of is unspent again without any block holding something new for it. A coin credited in a block the
                // sweep set aside is looked for from that block, below the floor too: the blocks after it were swept
                // before the coin was recorded, so a spend of it there was not seen.
                if (coins > _sweepCoins && reported > _sweepReported)
                    foreach (var row in db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Find(x => x.LastModifiedHeight > _sweepCoins))
                        if (row.Status == VaultCoinStatus.Unspent && row.CreatedInHeight < meta.EventsThroughHeight)
                            _sweepFrom = Math.Min(_sweepFrom, _setAside.Contains(row.CreatedInHeight)
                                ? Math.Max(row.CreatedInHeight, meta.CheckpointHeight + 1)
                                : Math.Max(row.CreatedInHeight, floor));
            }
            _sweepScripts = scripts;
            _sweepCoins = coins;
            _sweepReported = reported;
            // The floor bounds the first look and an old coin rewritten, never a sweep still owed: raised to it every pass,
            // a new vault's watched blocks below it were skipped once the events-through height moved on (a quiet report
            // moves it 144 at once), and a deposit there was never credited (fourth review, round 12).

            while (_sweepFrom <= meta.EventsThroughHeight)
            {
                var block = view.BlockAt(_sweepFrom);
                var owed = block == null ? null : Owed(block, _sweepFrom, epoch, db);
                if (block != null && owed == null)
                {
                    _sweepFrom++;
                    continue;
                }
                // Waiting on this block: it is not fetched yet, or its backfill is offered and not reported yet. Past
                // StepOverAfter it is set aside and the sweep goes on, so a backfill that cannot gather enough signatures
                // (or a block no peer serves) does not hold up the ones after it.
                if (StillWaiting(_sweepFrom) || _setAside.Count >= MaxSetAside)
                {
                    if (owed != null) plan.With(BtcPlannedReport.Backfill, owed);
                    return;
                }
                _setAside.Add(_sweepFrom);
                _sweepFrom++;
            }

            // Through: the blocks set aside are tried again, in turn, each for StepOverAfter at a time.
            while (_setAside.Count > 0)
            {
                var height = _setAside.ElementAt(_revisit % _setAside.Count);
                var block = height > meta.EventsThroughHeight ? null : view.BlockAt(height);
                var owed = block == null ? null : Owed(block, height, epoch, db);
                if (height > meta.EventsThroughHeight || (block != null && owed == null))
                {
                    _setAside.Remove(height);           // swept by now, or above the events-through height after a rewind
                    continue;
                }
                if (StillWaiting(height))
                {
                    if (owed != null) plan.With(BtcPlannedReport.Backfill, owed);
                    return;
                }
                _revisit++;
                if (_revisit % _setAside.Count == 0) return; // each had its turn this round
            }
        }

        /// <summary>The first backfill owed in a reported block; null when the block holds nothing unrecorded.</summary>
        private static BtcReport? Owed(NBitcoin.Block block, long height, long epoch, LiteDatabase db)
        {
            foreach (var vault in BtcBlockScanner.VaultsWithUnrecordedEvents(block, height, db))
                if (BtcBlockScanner.BuildBackfill(block, height, vault, epoch, db).FirstOrDefault() is { } report)
                    return report;
            return null;
        }

        /// <summary>Whether the sweep has waited on <paramref name="height"/> for less than <see cref="StepOverAfter"/> (it starts waiting now if it was on another).</summary>
        private bool StillWaiting(long height)
        {
            if (_waitingAt != height)
            {
                _waitingAt = height;
                _waitingSince = Now();
            }
            if (Now() - _waitingSince < StepOverAfter) return true;
            _waitingAt = -1;
            return false;
        }

        private static List<string>? Hexes(IBtcChainView view, long from, long to)
        {
            var result = new List<string>();
            for (var h = from; h <= to; h++)
            {
                var header = view.HeaderAt(h);
                if (header == null) return null;
                result.Add(header.Hex);
            }
            return result;
        }

        /// <summary>The newest write stamp of a table: one index lookup, whatever the table's size.</summary>
        private static long MaxStamp(LiteDatabase db, string collection)
        {
            var newest = db.GetCollection(collection).Query().OrderByDescending("LastModifiedHeight").Limit(1).FirstOrDefault();
            return newest == null ? 0 : newest["LastModifiedHeight"].AsInt64;
        }
    }
}
