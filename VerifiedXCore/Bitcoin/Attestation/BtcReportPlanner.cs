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
    ///   the vault was created), the one every signer picks for the turn of VFX blocks the tip is in;</item>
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
        /// How far below the events-through height a newly started validator looks for unrecorded events, besides the
        /// windows chain state names (<see cref="ReadWindows"/>): within the blocks a node keeps. A vault created while the
        /// validator runs is swept from its own first watched block, however far the events-through height has moved since.
        /// </summary>
        public const int SweepBack = BtcAttestRules.QuietBlocks + 96;

        /// <summary>
        /// How long the sweep waits for a block this node has not fetched before it sets the block aside and goes on: a
        /// block no source serves does not hold up the ones after it. Only this node's fetching is timed by it; which owed
        /// backfill is offered is not (<see cref="TurnBlocks"/>).
        /// </summary>
        internal static TimeSpan StepOverAfter = TimeSpan.FromMinutes(10);
        /// <summary>Blocks set aside at most; with as many, the sweep waits on the block it is on.</summary>
        public const int MaxSetAside = 256;
        /// <summary>The clock the wait for a block not fetched is measured by. Replaceable for tests.</summary>
        internal Func<DateTime> Now = () => DateTime.UtcNow;

        /// <summary>
        /// VFX blocks in one turn of the owed backfills (about ten minutes). In each turn every signer offers the same one
        /// of the blocks set aside (<see cref="TurnRank"/>), whatever its clock and whenever it found them; the next turn
        /// may pick another, so one that cannot gather enough signatures does not hold up the rest.
        /// </summary>
        public const int TurnBlocks = 60;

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
        /// <summary>Blocks the sweep went past while their backfill was still owed or they were not fetched; one is offered per turn.</summary>
        private readonly SortedSet<long> _setAside = new();
        private long _waitingAt = -1;
        private DateTime _waitingSince;
        /// <summary>
        /// Ranges at or above the sweep's position, ascending and apart, that the sweep goes past unread: no key's or coin's
        /// window reaches into them (<see cref="ReadWindows"/>). Read once per run of the process and after a reset.
        /// </summary>
        private readonly List<(long From, long To)> _skip = new();
        private bool _windowsRead;
        /// <summary>
        /// After the windows are read, the first look (the floor through the events-through height, blocks a node holds) is
        /// gone through once ahead of the sweep, so a recent backfill is offered while older blocks are still being
        /// fetched; -1 when done. The sweep goes through those blocks again when it gets there.
        /// </summary>
        private long _firstLookFrom = -1;

        /// <summary>
        /// Where the backfill sweep's position is kept between runs of the process (a file of this node's own, not chain
        /// state); null keeps it in memory only. It is a shortcut, never the only record of what is owed: without it a new
        /// process sweeps every window chain state names (<see cref="ReadWindows"/>) from the first, which is slower.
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
            $"{PositionVersion} {_sweepFrom} {_sweepScripts} {_sweepCoins} {_anchorHeight} {_anchorHash ?? "-"} {(_setAside.Count == 0 ? "-" : string.Join(",", _setAside))}";

        /// <summary>
        /// The version of the saved position this build writes and reads. Positions saved by earlier builds (versions 1
        /// and 2) were reached by an earlier first-run rule that started the sweep a fixed distance below the
        /// events-through height, so blocks below them may never have been swept: they are not used, and the first-run
        /// rule of this build applies (every window chain state names is swept).
        /// </summary>
        internal const string PositionVersion = "3";

        /// <summary>
        /// Takes up the sweep where the last process left it. What was saved is then judged like a memo this process
        /// made itself: <see cref="StateWentBack"/> drops it when the state is no longer the one it was reached against,
        /// and key rows and coins written since are looked at as they are after any pass. A file that does not read as
        /// a position of this version (<see cref="PositionVersion"/>) is left alone and the first-run rule applies.
        /// </summary>
        private void ReadPosition()
        {
            try
            {
                var path = _positionFile?.Invoke();
                if (path == null || !File.Exists(path) || new FileInfo(path).Length > 8192) return;
                var parts = File.ReadAllText(path).Trim().Split(' ');
                if (parts.Length != 7 || parts[0] != PositionVersion) return;
                if (!long.TryParse(parts[1], out var from) || !long.TryParse(parts[2], out var scripts) || !long.TryParse(parts[3], out var coins)
                    || !long.TryParse(parts[4], out var anchorHeight) || from < 0 || scripts < 0 || coins < 0 || anchorHeight < 0) return;
                var setAside = new List<long>();
                if (parts[6] != "-")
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
                PositionProblem = $"the backfill sweep's position cannot be saved ({ex.Message}); a restart now sweeps every window chain state names again, from the first";
                // Said, at most once an hour: while it lasts, a restart sweeps from the first window again.
                if (DateTime.UtcNow - _positionFailureLogged < TimeSpan.FromHours(1)) return;
                _positionFailureLogged = DateTime.UtcNow;
                PositionFailuresLogged++;
                VerifiedXCore.Utilities.ErrorLogUtility.LogError($"The report planner's backfill sweep position could not be saved: {ex.Message}. Until it can, a restart sweeps every window chain state names again, which takes longer.", "BtcReportPlanner.WritePosition()");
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
            _skip.Clear();
            _windowsRead = false;
            _firstLookFrom = -1;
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
        /// Looks through reported blocks for events no report recorded. Only where something can have appeared: within a
        /// key's or a coin's window (<see cref="ReadWindows"/>), from a newly registered vault's first watched block, or from
        /// the block of a coin a backfill has just added (its spend may sit in a later reported block). A block found to owe
        /// a backfill is set aside and the sweep goes on; one of the blocks set aside is offered per turn (<see cref="TurnRank"/>).
        /// A block that is not held is queued; it never holds up the forward report.
        /// </summary>
        private void PlanBackfill(BtcPlan plan, IBtcChainView view, AttestationMetaRow meta, long epoch, long tipHeight, long scripts, long coins, long reported, LiteDatabase db)
        {
            var floor = Math.Max(meta.CheckpointHeight + 1, meta.EventsThroughHeight - SweepBack);
            var firstLook = _sweepFrom < 0;
            if (!_windowsRead)
            {
                // First pass of this process, or after the state went back: what to sweep is read from chain state. A saved
                // position the state still fits says only that the blocks below it were found clean.
                _windowsRead = true;
                ReadWindows(meta, floor, db);
            }
            if (!firstLook)
            {
                // Only a key row made since the last look (a new vault, a re-key's new key): a health check or a re-key also
                // writes old rows again, and each sent every validator's sweep back to that vault's creation (round 13).
                if (scripts > _sweepScripts)
                    foreach (var row in db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Find(x => x.LastModifiedHeight > _sweepScripts))
                        if (row.CreatedAtVfxHeight > _sweepScripts)
                            SweepAgainFrom(Math.Max(row.WatchFromBitcoinHeight, meta.CheckpointHeight + 1));
                // Only when a report was applied since the last look: nothing else adds a coin, and a coin a withdrawal let
                // go of is unspent again without any block holding something new for it. Any coin not spent counts: one
                // credited may be held for a withdrawal or a sweep by the time it is looked at (the report that credits it
                // pins it for one waiting), and a spend of it is still unrecorded. A coin credited in a block the
                // sweep set aside, or in one it has not reached yet, is looked for from that block, below the floor too:
                // the blocks after it were swept, or are skipped, as of before the coin was recorded, so a spend of it
                // there was not seen.
                if (coins > _sweepCoins && reported > _sweepReported)
                    foreach (var row in db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Find(x => x.LastModifiedHeight > _sweepCoins))
                        if (row.Status != VaultCoinStatus.Spent && row.Status != VaultCoinStatus.Orphaned && row.CreatedInHeight < meta.EventsThroughHeight)
                            SweepAgainFrom(_setAside.Contains(row.CreatedInHeight) || row.CreatedInHeight >= _sweepFrom
                                ? Math.Max(row.CreatedInHeight, meta.CheckpointHeight + 1)
                                : Math.Max(row.CreatedInHeight, floor));
            }
            _sweepScripts = scripts;
            _sweepCoins = coins;
            _sweepReported = reported;
            // The floor bounds the first look and an old coin rewritten, never a sweep still owed: raised to it every pass,
            // a new vault's watched blocks below it were skipped once the events-through height moved on (a quiet report
            // moves it 144 at once), and a deposit there was never credited (fourth review, round 12).

            while (_firstLookFrom >= 0 && _firstLookFrom <= meta.EventsThroughHeight && _setAside.Count < MaxSetAside)
            {
                var recent = view.BlockAt(_firstLookFrom);
                if (recent == null) break; // queued: looked at next time, and by the sweep in any case
                if (Owed(recent, _firstLookFrom, epoch, db) != null) _setAside.Add(_firstLookFrom);
                _firstLookFrom++;
            }

            while (_sweepFrom <= meta.EventsThroughHeight)
            {
                if (_skip.Count > 0 && _skip[0].From <= _sweepFrom)
                {
                    _sweepFrom = Math.Max(_sweepFrom, _skip[0].To + 1);
                    _skip.RemoveAt(0);
                    continue;
                }
                var block = view.BlockAt(_sweepFrom);
                if (block == null)
                {
                    // Not fetched yet: waited for, then set aside past StepOverAfter, so a block no peer serves does not
                    // hold up the ones after it.
                    if (StillWaiting(_sweepFrom) || _setAside.Count >= MaxSetAside) break;
                    _setAside.Add(_sweepFrom);
                }
                else if (Owed(block, _sweepFrom, epoch, db) != null)
                {
                    // Owed: set aside and offered in its turns, not waited on, so one backfill that cannot gather enough
                    // signatures does not hold up the ones after it.
                    if (_setAside.Count >= MaxSetAside) break;
                    _setAside.Add(_sweepFrom);
                }
                _sweepFrom++;
            }

            // The backfill of this turn: the first owed in the turn's order, the same on every signer that set aside the same
            // blocks, whatever its clock. One swept by now (reported, or found clean once fetched) or above the
            // events-through height after a rewind is let go. One this node has not fetched is queued and passed over for
            // the turn, as every signer missing it does: the signers holding it offer it, and those missing it agree on
            // the next, instead of offering nothing for the whole turn.
            var turn = tipHeight / TurnBlocks;
            foreach (var height in _setAside.OrderBy(h => TurnRank(turn, h), StringComparer.Ordinal).ToList())
            {
                if (height > meta.EventsThroughHeight)
                {
                    _setAside.Remove(height);
                    continue;
                }
                var block = view.BlockAt(height);
                if (block == null) continue; // queued: offered once it is fetched
                var owed = Owed(block, height, epoch, db);
                if (owed == null)
                {
                    _setAside.Remove(height);
                    continue;
                }
                plan.With(BtcPlannedReport.Backfill, owed);
                return;
            }
        }

        /// <summary>
        /// Where a backfill can be owed, read from chain state alone, for a sweep that does not know what was swept before
        /// (a first run with no usable saved position, or after the state went back). The blocks between the windows are
        /// put in <see cref="_skip"/>; the sweep starts at the lowest window, or keeps a saved position above it.
        /// <list type="bullet">
        /// <item>A key: from its first watched block through the attested tip at the last VFX block a report signed before
        /// the key was recorded can be applied in. Every block above that was reported with the key watched. (The attested
        /// tip then is at or above the events-through height then: a header replacement keeps the stamps at and below the
        /// height it shares, and blocks above a rewind are reported forward again.)</item>
        /// <item>A coin not spent: from its block through the attested tip at the last VFX block a report signed before it
        /// was credited can be applied in (counted from its last write for a coin credited before that was recorded, which
        /// is later). A spend above that was seen by a forward report.</item>
        /// <item>The first look: from <paramref name="floor"/> through the events-through height.</item>
        /// </list>
        /// A key or coin recorded later re-opens the sweep from its start (<see cref="SweepAgainFrom"/>).
        /// </summary>
        private void ReadWindows(AttestationMetaRow meta, long floor, LiteDatabase db)
        {
            _skip.Clear();
            var through = meta.EventsThroughHeight;
            var lowest = _sweepFrom < 0 ? meta.CheckpointHeight + 1 : _sweepFrom;

            // The attested tip at a VFX height: the highest header stamped at or before it.
            var stamps = db.GetCollection<AttestedHeaderRow>(BtcAttestStore.Headers).FindAll()
                .Select(h => (At: h.AttestedAtVfxHeight, h.Height)).OrderBy(s => s.At).ToList();
            var highest = new long[stamps.Count];
            for (var i = 0; i < stamps.Count; i++) highest[i] = Math.Max(i == 0 ? meta.CheckpointHeight : highest[i - 1], stamps[i].Height);
            long AttestedTipAt(long vfxHeight)
            {
                int lo = 0, hi = stamps.Count - 1, found = -1;
                while (lo <= hi)
                {
                    var mid = (lo + hi) / 2;
                    if (stamps[mid].At <= vfxHeight) { found = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                return found < 0 ? meta.CheckpointHeight : highest[found];
            }

            // A report signed before a key or coin was recorded is good for its epoch and the next (CheckSignatures), and
            // one signed on a short-lived branch that lacked it for one epoch more: until then a report applied may still
            // leave it out.
            static long LastApplyOfAnEarlierReport(long vfxHeight) =>
                Globals.BitcoinAttestationRecordHeight + (Math.Max(BtcAttestRules.EpochOf(vfxHeight), 0) + 3) * BtcAttestRules.EpochBlocks - 1;

            var windows = new List<(long From, long To)> { (floor, through) };
            foreach (var row in db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll())
                windows.Add((row.WatchFromBitcoinHeight, AttestedTipAt(LastApplyOfAnEarlierReport(row.CreatedAtVfxHeight))));
            foreach (var row in db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().Where(x => x.Status != VaultCoinStatus.Spent && x.Status != VaultCoinStatus.Orphaned))
                windows.Add((row.CreatedInHeight, AttestedTipAt(LastApplyOfAnEarlierReport(row.CreditedAtVfxHeight > 0 ? row.CreditedAtVfxHeight : row.LastModifiedHeight))));

            var merged = new List<(long From, long To)>();
            foreach (var (from, to) in windows
                .Select(w => (From: Math.Max(w.From, lowest), To: Math.Min(w.To, through)))
                .Where(w => w.From <= w.To).OrderBy(w => w.From))
            {
                if (merged.Count > 0 && from <= merged[^1].To + 1) merged[^1] = (merged[^1].From, Math.Max(merged[^1].To, to));
                else merged.Add((from, to));
            }
            _firstLookFrom = Math.Max(floor, lowest);
            if (merged.Count == 0)
            {
                if (_sweepFrom < 0) _sweepFrom = floor;
                return;
            }
            if (_sweepFrom < 0) _sweepFrom = merged[0].From;
            else if (_sweepFrom < merged[0].From) _skip.Add((_sweepFrom, merged[0].From - 1));
            for (var i = 1; i < merged.Count; i++) _skip.Add((merged[i - 1].To + 1, merged[i].From - 1));
            if (merged[^1].To < through) _skip.Add((merged[^1].To + 1, through));
        }

        /// <summary>Something new may be owed from <paramref name="from"/> through the events-through height: swept from there, nothing above it skipped.</summary>
        private void SweepAgainFrom(long from)
        {
            _sweepFrom = Math.Min(_sweepFrom, from);
            for (var i = _skip.Count - 1; i >= 0 && _skip[i].To >= from; i--)
            {
                if (_skip[i].From < from) _skip[i] = (_skip[i].From, from - 1);
                else _skip.RemoveAt(i);
            }
        }

        /// <summary>
        /// The order of the blocks set aside in a turn: the lowest is offered. A hash of the turn and the block, so each block
        /// set aside comes first in its share of turns, and signers whose lists differ by a block (one not swept yet, or one
        /// reported that a signer has not looked at again) still offer the same backfill unless that block is the turn's.
        /// Within a block, the vault with the lowest UID (<see cref="Owed"/>).
        /// </summary>
        internal static string TurnRank(long turn, long height)
        {
            var bytes = new byte[16];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes, turn);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(8), height);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        }

        /// <summary>The first backfill owed in a reported block, for the vault with the lowest UID; null when the block holds nothing unrecorded.</summary>
        private static BtcReport? Owed(NBitcoin.Block block, long height, long epoch, LiteDatabase db)
        {
            foreach (var vault in BtcBlockScanner.VaultsWithUnrecordedEvents(block, height, db))
                if (BtcBlockScanner.BuildBackfill(block, height, vault, epoch, db).FirstOrDefault() is { } report)
                    return report;
            return null;
        }

        /// <summary>Whether the sweep has waited for <paramref name="height"/> to be fetched for less than <see cref="StepOverAfter"/> (it starts waiting now if it was on another).</summary>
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
