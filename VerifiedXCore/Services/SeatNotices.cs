using System.Threading.Tasks;
using System.Collections.Concurrent;
using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Who is on the way into P, made visible (trust model of 3 December 2026, TM-V3). A party that buys into the validator
    /// set shows on chain for 30 days before its stake can be a seat; this is the feed and the alarm that tell people.
    /// <list type="bullet">
    /// <item><b>Events,</b> read from the bond and seat rows: a bond funded, a seat aged, a seat queued, a seat entered P.</item>
    /// <item><b>The alarm:</b> the stake waiting to join (bonds holding a funded stake, not seats, not S3C) against N, at a
    /// tenth, a third and a half. Before P exists, N is today's eligible set: the bonds holding a funded stake.</item>
    /// <item>The node's console prints each new event and each change of the alarm's level as blocks are committed.</item>
    /// </list>
    /// Read-only and node-local: nothing here enforces anything or changes what a block means.
    /// </summary>
    public static class SeatNotices
    {
        public const string BondFunded = "BondFunded";
        public const string SeatAged = "SeatAged";
        public const string SeatQueued = "SeatQueued";
        public const string EnteredP = "EnteredP";
        /// <summary>From Globals.UnsweptResponseHeight: a key not yet swept that a departed holder still has a share of, 150,000 blocks after its exit (Address: the key's deposit address; At: the exit).</summary>
        public const string KeyHeldPastExit = "KeyHeldPastExit";
        /// <summary>The same key, 204,000 blocks after the exit: published with the Bitcoin it holds.</summary>
        public const string KeyPublished = "KeyPublished";

        /// <summary>
        /// One step, at the <paramref name="Height"/> the chain recorded it (the cursor pages by it), and <paramref name="At"/>,
        /// the height it is of: an age is recorded when the address queues, after the block it was reached at. It is below 0 for the
        /// first bonds of a new chain, which are dated back.
        /// </summary>
        public sealed record SeatEvent(long Height, string Kind, string Address, long At);

        public sealed class AlarmFigures
        {
            public long AsOfHeight { get; set; }
            /// <summary>False before the seats are kept: N is then the eligible set (bonds holding a funded stake).</summary>
            public bool PInForce { get; set; }
            public int N { get; set; }
            /// <summary>Bonds holding a funded stake that are not seats and not S3C: the stake waiting to join.</summary>
            public int Waiting { get; set; }
            public decimal WaitingPercentOfN { get; set; }
            /// <summary>"none", "tenth", "third" or "half": the largest share of N the waiting stake reaches.</summary>
            public string Level { get; set; } = "none";
            public List<string> WaitingAddresses { get; set; } = new();
            /// <summary>The same alarm for each operator the waiting addresses declared (TM-V2): its waiting stake against N.</summary>
            public List<OperatorAlarm> Operators { get; set; } = new();
        }

        public sealed class OperatorAlarm
        {
            public string Operator { get; set; } = "";
            public int Waiting { get; set; }
            /// <summary>Its seats in P now: with the waiting stake, what it would hold once all of it joined.</summary>
            public int Seats { get; set; }
            public decimal WaitingPercentOfN { get; set; }
            public string Level { get; set; } = "none";
        }

        /// <summary>The level the waiting stake reaches against N: a half, a third, a tenth, or none.</summary>
        private static int Rank(string level) => level switch { "half" => 3, "third" => 2, "tenth" => 1, _ => 0 };

        public static string LevelOf(int waiting, int n) =>
            n <= 0 || waiting <= 0 ? "none" : waiting * 2 >= n ? "half" : waiting * 3 >= n ? "third" : waiting * 10 >= n ? "tenth" : "none";

        /// <summary>
        /// The feed as the route answers it: the events above <paramref name="sinceHeight"/> and the alarm, as of the last block whose
        /// state is written. A block is the tip before its state is (BlockchainData.AddBlock), and a reader that asks on from the tip
        /// was never told what that block then wrote. Nothing, as of -1, while the state is rebuilt, restored or waits for that, or when
        /// it was taken back as it was read.
        /// </summary>
        public static (long AsOfHeight, List<SeatEvent> Events, AlarmFigures Alarm) Feed(long sinceHeight)
        {
            var takenBack = StateData.TimesTakenBack; // read before the height
            var through = Math.Min(Globals.LastBlock?.Height ?? -1, StateData.StateAppliedThrough);
            if (through >= 0 && IsWhole())
            {
                var (events, alarm) = (Events(sinceHeight, through), AlarmAt(through));
                // Asked again after the rows were read: both are noted before the first row is removed.
                if (IsWhole() && StateData.TimesTakenBack == takenBack) return (through, events, alarm);
            }
            return (-1, new List<SeatEvent>(), new AlarmFigures { AsOfHeight = -1 });

            // One that waits for its repair is missing writes, and its height stands still while the tip goes on: every question would
            // read the window of that height from the block store again, which the scans at the tip no longer keep.
            static bool IsWhole() => !StateTreiStatusService.IsBeingReplaced() && !StateTreiStatusService.HoldsStateAppliedThroughDown();
        }

        /// <summary>The events above <paramref name="sinceHeight"/> and at or below the tip, oldest first, at most <paramref name="max"/>.</summary>
        public static List<SeatEvent> Events(long sinceHeight, long tip, int max = 500, LiteDatabase? db = null)
        {
            var events = new List<SeatEvent>();
            foreach (var bond in ValidatorBond.AllRows(db))
            {
                if (bond.FundedSinceHeight != 0) events.Add(new SeatEvent(FundingToldAt(bond.FundedSinceHeight, bond.BondedAtHeight), BondFunded, bond.Address, bond.FundedSinceHeight));
                foreach (var span in bond.ClosedSpans ?? new List<BondSpan>())
                    if (span.FundedSinceHeight != 0) events.Add(new SeatEvent(FundingToldAt(span.FundedSinceHeight, span.BondedAtHeight), BondFunded, bond.Address, span.FundedSinceHeight));
            }
            foreach (var seat in ValidatorSeats.AllRows(db))
            {
                // The age is recorded when the address queues, or enters with the first seats: paged by that height, so a reader
                // that passed the age's own height still gets it.
                if (seat.AgedAtHeight != 0) events.Add(new SeatEvent(Math.Max(seat.AgedAtHeight, seat.QueuedAtHeight > 0 ? seat.QueuedAtHeight : seat.EnteredAtHeight), SeatAged, seat.Address, seat.AgedAtHeight));
                if (seat.QueuedAtHeight > 0) events.Add(new SeatEvent(seat.QueuedAtHeight, SeatQueued, seat.Address, seat.QueuedAtHeight));
                if (seat.EnteredAtHeight > 0) events.Add(new SeatEvent(seat.EnteredAtHeight, EnteredP, seat.Address, seat.EnteredAtHeight));
            }
            events.AddRange(ReachedKeyNotices());
            foreach (var key in VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.HeldPastExit(tip, db))
            {
                events.Add(new SeatEvent(key.HolderExitHeight + VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptResponseBlocks, KeyHeldPastExit, key.DepositAddress, key.HolderExitHeight));
                if (key.Published)
                    events.Add(new SeatEvent(key.HolderExitHeight + VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptPublishBlocks, KeyPublished, key.DepositAddress, key.HolderExitHeight));
            }
            var ordered = events.Where(e => e.Height > sinceHeight && e.Height <= tip).Distinct()
                .OrderBy(e => e.Height).ThenBy(e => e.Kind, StringComparer.Ordinal).ThenBy(e => e.Address, StringComparer.Ordinal).ToList();
            if (ordered.Count <= Math.Max(0, max)) return ordered;
            // Whole heights only: the cursor is a height, so a height cut in two could never be read to its end.
            var lastHeight = ordered[Math.Max(0, max - 1)].Height;
            return ordered.TakeWhile(e => e.Height <= lastHeight).ToList();
        }

        /// <summary>
        /// The block that recorded a funding: its own, or, for a bond dated back by the ceremony age when the bonds started, the first
        /// look in the block after. The first bonds of a new chain are dated before block 0; only a date of 0 is not funded.
        /// </summary>
        private static long FundingToldAt(long funded, long bonded) => funded < bonded ? bonded + 1 : funded;

        /// <summary>
        /// The alarm at the tip: the stake waiting to join against P in force for the next block, or the eligible set before P. The rows can
        /// hold what a block above <paramref name="tip"/> wrote, as while it is being applied: what names that block is left out.
        /// </summary>
        public static AlarmFigures AlarmAt(long tip, LiteDatabase? db = null)
        {
            var next = tip + 1;
            // A bond that has exited is leaving, not joining, though it stays held through its wait (and, from
            // Globals.KeyShareHoldHeight, while a current key lists it): it is neither waiting nor in the eligible set. The first
            // bonds of a new chain are dated before block 0; only 0 is not funded.
            var funded = ValidatorBond.AllRows(db).Where(b => b.FundedSinceHeight != 0 && FundingToldAt(b.FundedSinceHeight, b.BondedAtHeight) <= tip
                && (b.ExitHeight == 0 || b.ExitHeight > tip) && ValidatorBond.Holds(b, next, db)).Select(b => b.Address).ToList();
            var set = ValidatorSeats.SetInForceAt(next, db);
            var members = new HashSet<string>(set?.Members ?? new List<string>(), StringComparer.Ordinal);
            // S3C validators are not waiting to join. The seat rows say who is S3C once the seats are kept; before then their
            // latest registration or heartbeat does (chain data, read the way the operator declarations are).
            // Of the rows a block above the tip wrote, one public again names that block; one that is S3C was public before only if its
            // last declaration up to the tip says so.
            var rows = set != null ? ValidatorSeats.AllRows(db).ToList() : new List<ValidatorSeatRow>();
            var asked = set != null ? rows.Where(r => r.IsS3C && r.LastSignOfLifeHeight > tip).Select(r => r.Address).ToList() : funded;
            var declared = asked.Count > 0 ? DeclaredS3C(tip, asked) : new Dictionary<string, bool>();
            var s3c = new HashSet<string>(set != null
                ? rows.Where(r => r.PublicSinceHeight > tip || (r.IsS3C && declared.GetValueOrDefault(r.Address, true))).Select(r => r.Address)
                : declared.Where(d => d.Value).Select(d => d.Key), StringComparer.Ordinal);
            var waiting = funded.Where(a => !members.Contains(a) && !s3c.Contains(a)).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var n = set != null ? set.Members.Count : funded.Count(a => !s3c.Contains(a));
            var operators = OperatorAlarms(tip, waiting, members, n);
            return new AlarmFigures
            {
                AsOfHeight = tip,
                PInForce = set != null,
                N = n,
                Waiting = waiting.Count,
                WaitingPercentOfN = n == 0 ? 0 : Math.Round(waiting.Count * 100M / n, 2),
                Level = LevelOf(waiting.Count, n),
                WaitingAddresses = waiting,
                Operators = operators,
            };
        }

        /// <summary>
        /// What the latest registration or heartbeat of each of <paramref name="candidates"/> in the sign-of-life window declared: S3C or
        /// not (a transaction without the flag leaves the last one standing). One that declared neither there is left out.
        /// </summary>
        private static Dictionary<string, bool> DeclaredS3C(long tip, IEnumerable<string> candidates)
        {
            var wanted = new HashSet<string>(candidates, StringComparer.Ordinal);
            var latest = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (height, tx) in VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.ValidatorTxsWithin(tip, (int)Math.Min(int.MaxValue, Globals.SeatSignOfLifeBlocks)))
            {
                if (tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT && tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_VALIDATOR_REGISTER) continue;
                if (string.IsNullOrEmpty(tx.FromAddress) || !wanted.Contains(tx.FromAddress)) continue;
                // Read once per kept transaction (VBTCValidatorRegistry.ReadOnce): this ran over the whole window every block.
                var asText = height >= Globals.DataDatesAsTextHeight;
                var declared = VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.ReadOnce(tx, asText ? "notice-s3c-text" : "notice-s3c", () =>
                {
                    try
                    {
                        var flag = VerifiedXCore.Utilities.ConsensusData.ParseObjectNoDates(tx.Data, height)["IsS3C"];
                        return flag?.Type == Newtonsoft.Json.Linq.JTokenType.Boolean ? (bool?)(bool)flag : null;
                    }
                    catch { return (bool?)null; }
                });
                if (declared is bool s3c) latest[tx.FromAddress] = s3c;
            }
            return latest;
        }

        /// <summary>
        /// Per declared operator (TM-V2's declarations, read over the sign-of-life window): its waiting stake against N, and
        /// its seats. Only operators with stake waiting are listed, most waiting first.
        /// </summary>
        private static List<OperatorAlarm> OperatorAlarms(long tip, List<string> waiting, HashSet<string> members, int n)
        {
            if (waiting.Count == 0) return new List<OperatorAlarm>();
            var declared = VerifiedXCore.Bitcoin.Services.SecurityFigures.Declarations(tip, new HashSet<string>(waiting.Concat(members), StringComparer.Ordinal));
            var waitingSet = new HashSet<string>(waiting, StringComparer.Ordinal);
            return declared.GroupBy(d => d.Operator, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: g.Select(d => d.Operator).OrderBy(x => x, StringComparer.Ordinal).First(),
                              Waiting: g.Count(d => waitingSet.Contains(d.Address)), Seats: g.Count(d => members.Contains(d.Address))))
                .Where(o => o.Waiting > 0)
                .Select(o => new OperatorAlarm
                {
                    Operator = o.Name, Waiting = o.Waiting, Seats = o.Seats,
                    WaitingPercentOfN = n == 0 ? 0 : Math.Round(o.Waiting * 100M / n, 2),
                    Level = LevelOf(o.Waiting, n),
                })
                .OrderByDescending(o => o.Waiting).ThenBy(o => o.Operator, StringComparer.Ordinal).ToList();
        }

        // ── The console ────────────────────────────────────────────────────────────────────────

        private sealed record Seen(long Funded, long Aged, long Queued, long Entered);
        private static readonly ConcurrentDictionary<string, Seen> _seen = new(StringComparer.Ordinal);
        private static volatile bool _primed;
        private static string _lastLevel = "none";
        private static readonly Dictionary<string, string> _lastOperatorLevel = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object Mut = new();

        /// <summary>
        /// After a block is committed (BlockchainData): the lines for what changed since the last committed block, and the
        /// alarm when its level changes. What the node already held when it started is taken as seen, not printed. Never
        /// throws: a display must not stop a block.
        /// </summary>
        public static List<string> AfterCommit(long height, LiteDatabase? db = null) => AfterCommit(height, db, AtBlock(height, db));

        /// <summary>
        /// What is told on one block only, worked out on that block, as the state then stands: a key's unswept steps (each
        /// kept as it is reached, ReachedKeyNotices) and a rotation's seed alarm. A later block can sweep the key or bring the
        /// seed, so these are never left to be read afterwards. A seed alarm is also logged when told.
        /// </summary>
        private static List<(string Line, bool Log)> AtBlock(long at, LiteDatabase? db)
        {
            var told = new List<(string, bool)>();
            try
            {
                // From Globals.UnsweptResponseHeight: a key a departed holder still has a share of, told on the block 150,000
                // after the exit and again at 204,000, when it is published. The keys are read only on such a block.
                // Each step reached is kept (ReachedKeyNotices), so the feed still gives it once the key is swept.
                if (KeyMayReachAStepAt(at, db))
                    foreach (var key in VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.HeldPastExit(at, db))
                    {
                        var since = at - key.HolderExitHeight;
                        if (since == VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptResponseBlocks)
                        {
                            KeepReached(new SeatEvent(at, KeyHeldPastExit, key.DepositAddress, key.HolderExitHeight));
                            told.Add(($"[SEATS] ALARM: vault {key.SmartContractUID}'s key {key.DepositAddress} (generation {key.Generation}) is not swept {since} blocks after its holder {key.Holder} left; it holds {key.BitcoinSats} sats. Its re-key goes first; deposits to the vault are not offered.", false));
                        }
                        else if (since == VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptPublishBlocks)
                        {
                            KeepReached(new SeatEvent(at, KeyPublished, key.DepositAddress, key.HolderExitHeight));
                            told.Add(($"[SEATS] ALARM: vault {key.SmartContractUID}'s key {key.DepositAddress} is still not swept {since} blocks after its holder {key.Holder} left: published with the {key.BitcoinSats} sats it holds, its share counted as an adversary's.", false));
                        }
                    }
                // A committee rotation that opens at this block without its Bitcoin seed: it draws with the emergency seed or
                // the anchor material (VreeElection.RotationSeed), so no stall shows it. Told, and kept in the error log.
                if (RotationSeedAlarm(at, db) is { } seedAlarm) told.Add((seedAlarm, true));
            }
            catch (Exception ex)
            {
                VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Seat notices on block {at}: {ex.Message}", "SeatNotices.AtBlock()");
            }
            return told;
        }

        private static readonly object StepLock = new();
        private static ((long, int, long) Mark, HashSet<long> Steps)? _stepHeights;

        /// <summary>
        /// BtcVaultKeys.KeyMayReachAStepAt, on the blocks at which a bond's exit reaches a key step, kept until a bond row is
        /// written (ValidatorBond.WriteMark): every block is asked as it is applied, and reading every bond row for it
        /// each time put work growing with the bonds back on the apply path.
        /// </summary>
        internal static bool KeyMayReachAStepAt(long at, LiteDatabase? db)
        {
            if (db != null) return VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyMayReachAStepAt(at, db);
            if (at < Globals.UnsweptResponseHeight) return false;
            var mark = ValidatorBond.WriteMark();
            lock (StepLock)
            {
                if (_stepHeights is not { } kept || kept.Mark != mark)
                {
                    var steps = new HashSet<long>();
                    foreach (var b in ValidatorBond.AllRows().Where(b => !b.Released && b.ExitHeight > 0))
                    {
                        steps.Add(b.ExitHeight + VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptResponseBlocks);
                        steps.Add(b.ExitHeight + VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptPublishBlocks);
                    }
                    _stepHeights = kept = (mark, steps);
                }
                return kept.Steps.Contains(at);
            }
        }

        /// <summary>
        /// <see cref="AfterCommit(long, LiteDatabase?)"/> with what was told on single blocks worked out already
        /// (<see cref="AtBlock"/>), for the blocks the runner takes together: what changed is told once, by comparison with
        /// what was last seen.
        /// </summary>
        private static List<string> AfterCommit(long height, LiteDatabase? db, List<(string Line, bool Log)> atBlocks)
        {
            var lines = new List<string>();
            try
            {
                lock (Mut)
                {
                    // Not primed before this block (a direct call): what the node holds now is taken as seen.
                    var tell = _primed;
                    foreach (var (address, now) in Snapshot(db))
                        Compare(address, now, lines, tell);

                    var alarm = AlarmAt(height, db);
                    if (tell && alarm.Level != _lastLevel)
                        lines.Add(alarm.Level == "none"
                            ? $"[SEATS] The stake waiting to join is back under a tenth of {(alarm.PInForce ? "P" : "the eligible set")} ({alarm.Waiting} of {alarm.N})."
                            : $"[SEATS] ALARM: the stake waiting to join is {alarm.WaitingPercentOfN}% of {(alarm.PInForce ? "P" : "the eligible set")} ({alarm.Waiting} of {alarm.N}): at least a {alarm.Level}.");
                    _lastLevel = alarm.Level;
                    // An operator no longer waiting is back at none, so its next rise is told again; only a rise is told.
                    foreach (var gone in _lastOperatorLevel.Keys.Where(k => !alarm.Operators.Any(o => string.Equals(o.Operator, k, StringComparison.OrdinalIgnoreCase))).ToList())
                        _lastOperatorLevel[gone] = "none";
                    foreach (var op in alarm.Operators)
                    {
                        var was = _lastOperatorLevel.TryGetValue(op.Operator, out var l) ? l : "none";
                        if (tell && Rank(op.Level) > Rank(was))
                            lines.Add($"[SEATS] ALARM: operator {op.Operator} has {op.Waiting} waiting to join, {op.WaitingPercentOfN}% of {(alarm.PInForce ? "P" : "the eligible set")}: at least a {op.Level} (it holds {op.Seats} seats).");
                        _lastOperatorLevel[op.Operator] = op.Level;
                    }
                    if (tell)
                        foreach (var (line, log) in atBlocks)
                        {
                            lines.Add(line);
                            if (log) VerifiedXCore.Utilities.ErrorLogUtility.LogError(line, "SeatNotices.AfterCommit()");
                        }
                    _primed = true;
                }
                LastLinesForTests = lines;
                foreach (var line in lines)
                    ConsoleWriterService.Output(line);
            }
            catch (Exception ex)
            {
                VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Seat notices at block {height}: {ex.Message}", "SeatNotices.AfterCommit()");
            }
            return lines;
        }

        /// <summary>
        /// The alarm for a drawn term's rotation that opens at <paramref name="height"/> (its seed is decided there) without
        /// its Bitcoin seed, or null: no rotation opens here, or it has its Bitcoin seed.
        /// </summary>
        internal static string? RotationSeedAlarm(long height, LiteDatabase? db = null)
        {
            var lapse = height + Globals.CommitteeSeedDeadlineBlocks;
            if (lapse <= Globals.DrawnCommitteeHeight || !ValidatorSeats.IsChangePoint(lapse) || lapse <= Globals.SeatPopulationHeight) return null;
            var source = VreeElection.RotationSeedAt(lapse, db).Source;
            if (source == VreeElection.RotationSeedSource.Bitcoin) return null;
            var inARow = VreeElection.RotationSeeds(height, db)?.MissedBitcoinInARow ?? 1;
            return source == VreeElection.RotationSeedSource.None
                ? $"[SEATS] ALARM: the committee's term ending at {lapse} has no Bitcoin seed and no rotation: it lapses into the emergency election ({inARow} rotation(s) in a row without the Bitcoin seed)."
                : $"[SEATS] ALARM: the committee rotation at {lapse} draws without its Bitcoin seed, with the {(source == VreeElection.RotationSeedSource.Emergency ? "emergency seed" : "VFX anchor material")} ({inARow} rotation(s) in a row without the Bitcoin seed). The attested Bitcoin tip did not move in time: no vault events, or reports held back.";
        }

        /// <summary>A key step this node saw reached (node-local, display only): kept so a later sweep does not take it off the feed.</summary>
        public sealed class ReachedKeyNotice
        {
            [BsonId] public string Id { get; set; } = "";
            public long Height { get; set; }
            public string Kind { get; set; } = "";
            public string Address { get; set; } = "";
            public long At { get; set; }
            /// <summary>The hash of the block that reached it: a notice whose block a fork replaced is not given.</summary>
            public string BlockHash { get; set; } = "";
        }

        private const string ReachedCollection = "rsrv_seat_key_notices";

        private static ILiteCollection<ReachedKeyNotice>? Reached() => DbContext.DB_Settings?.GetCollection<ReachedKeyNotice>(ReachedCollection);

        private static void KeepReached(SeatEvent e)
        {
            try
            {
                Reached()?.Upsert(new ReachedKeyNotice
                {
                    Id = $"{e.Kind}|{e.Address}|{e.At}", Height = e.Height, Kind = e.Kind, Address = e.Address, At = e.At,
                    BlockHash = BlockchainData.StoredBlockHashAt(e.Height) ?? "",
                });
            }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Seat notices: keeping a key notice: {ex.Message}", "SeatNotices.KeepReached()"); }
        }

        /// <summary>The key steps this node saw reached, as feed events.</summary>
        private static IEnumerable<SeatEvent> ReachedKeyNotices()
        {
            // Only those whose block is still the chain's: a fork that replaced it may not have reached the step at all.
            try
            {
                return Reached()?.FindAll()
                    .Where(r => r.BlockHash.Length > 0 && string.Equals(BlockchainData.StoredBlockHashAt(r.Height), r.BlockHash, StringComparison.Ordinal))
                    .Select(r => new SeatEvent(r.Height, r.Kind, r.Address, r.At)).ToList() ?? new List<SeatEvent>();
            }
            catch { return new List<SeatEvent>(); }
        }

        /// <summary>What the bond and seat rows say now, by address.</summary>
        private static IEnumerable<(string Address, Seen Now)> Snapshot(LiteDatabase? db)
        {
            var bondRows = ValidatorBond.AllRows(db).ToDictionary(b => b.Address, b => b.FundedSinceHeight, StringComparer.Ordinal);
            foreach (var seat in ValidatorSeats.AllRows(db))
            {
                var funded = bondRows.TryGetValue(seat.Address, out var f) ? f : 0;
                bondRows.Remove(seat.Address);
                yield return (seat.Address, new Seen(funded, seat.AgedAtHeight, seat.QueuedAtHeight, seat.EnteredAtHeight));
            }
            foreach (var (address, funded) in bondRows)
                yield return (address, new Seen(funded, 0, 0, 0));
        }

        // ── Off the apply path ────────────────────────────────────────────────────────────────────────────

        private static readonly object RunnerLock = new();
        private static long _queuedThrough = -1;
        private static long _toldThrough = -1;
        private static bool _running;
        private static bool _rolledBackWhileRunning;
        private static Task _runner = Task.CompletedTask;
        /// <summary>What blocks queued and not yet told say on their own block (<see cref="AtBlock"/>), oldest first.</summary>
        private static readonly List<(long At, string Line, bool Log)> _atBlocks = new();
        /// <summary>Runs before each batch, with its first and last block, in tests.</summary>
        internal static Action<long, long>? BeforeRunForTests;

        /// <summary>
        /// After a block's state is in on a synced node (BlockValidatorService.ApplyStateAsync): its notices, told off the apply
        /// path. A display read the bonds and seats and parsed the validators' transactions of the whole window on every block,
        /// and slowed every block's apply as that window filled. One runner at a time; blocks applied while it runs are taken
        /// together on its next pass, so it keeps up with the tip whatever it costs: what changed is told by comparison with
        /// what was last seen, and what a block says on its own block is worked out as it is queued (<see cref="AtBlock"/>).
        /// A rollback is told again from the block it went back to.
        /// </summary>
        public static void QueueAfterCommit(long height)
        {
            // What this block says on its own block is worked out now, as the state stands at it (a key's step, a seed
            // alarm): a later block can change what a read would find. It reads rows only on such a block.
            var atBlock = AtBlock(height, null);
            lock (RunnerLock)
            {
                if (height <= _toldThrough || height < _queuedThrough)
                {
                    _toldThrough = height - 1;
                    _atBlocks.RemoveAll(x => x.At >= height);
                    if (_running) _rolledBackWhileRunning = true;
                }
                foreach (var (line, log) in atBlock) _atBlocks.Add((height, line, log));
                _queuedThrough = height;
                if (_running) return;
                _running = true;
                _runner = Task.Run(Drain);
            }
        }

        private static void Drain()
        {
            while (true)
            {
                // Each batch reads the stores, so it runs inside DbBackgroundWork: a close waits for it. While a close is under
                // way the runner stops with the blocks left queued; the next block queued starts it again.
                if (!VerifiedXCore.Data.DbBackgroundWork.TryEnter())
                {
                    lock (RunnerLock) _running = false;
                    return;
                }
                try
                {
                    long from, to;
                    List<(string, bool)> atBlocks;
                    lock (RunnerLock)
                    {
                        if (_queuedThrough <= _toldThrough) { _running = false; return; }
                        to = _queuedThrough;
                        from = _toldThrough < 0 ? to : _toldThrough + 1;
                        atBlocks = _atBlocks.Where(x => x.At <= to).Select(x => (x.Line, x.Log)).ToList();
                        _atBlocks.RemoveAll(x => x.At <= to);
                        _rolledBackWhileRunning = false;
                    }
                    try
                    {
                        BeforeRunForTests?.Invoke(from, to);
                        AfterCommit(to, null, atBlocks);
                    }
                    catch (Exception ex)
                    {
                        VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Seat notices for blocks {from}-{to}: {ex.Message}", "SeatNotices.Drain()");
                    }
                    lock (RunnerLock)
                    {
                        if (!_rolledBackWhileRunning) _toldThrough = Math.Max(_toldThrough, to);
                    }
                }
                finally { VerifiedXCore.Data.DbBackgroundWork.Leave(); }
            }
        }

        /// <summary>Waits until the runner has told every block queued so far, in tests.</summary>
        internal static async Task WhenToldForTests()
        {
            while (true)
            {
                Task running;
                lock (RunnerLock)
                {
                    if (!_running) return;
                    running = _runner;
                }
                await running;
            }
        }

        /// <summary>Forgets what the runner told, in tests.</summary>
        internal static void ResetRunnerForTests()
        {
            lock (RunnerLock) { _queuedThrough = -1; _toldThrough = -1; _rolledBackWhileRunning = false; _atBlocks.Clear(); }
        }

        /// <summary>
        /// Before the first block a synced node applies (BlockValidatorService.ApplyStateAsync): what it holds then, and the
        /// alarm's levels then, are taken as seen, so that block's notices are told and nothing older is.
        /// </summary>
        public static void PrimeIfNeeded(long tip, LiteDatabase? db = null)
        {
            if (_primed) return;
            try
            {
                lock (Mut)
                {
                    if (_primed) return;
                    foreach (var (address, now) in Snapshot(db).ToList()) _seen[address] = now;
                    var alarm = AlarmAt(tip, db);
                    _lastLevel = alarm.Level;
                    foreach (var op in alarm.Operators) _lastOperatorLevel[op.Operator] = op.Level;
                    _primed = true;
                }
            }
            catch (Exception ex)
            {
                VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Seat notices before block {tip + 1}: {ex.Message}", "SeatNotices.PrimeIfNeeded()");
            }
        }

        private static string Dated(long height) => height > 0 ? $"block {height}" : "from the start of the chain";

        private static void Compare(string address, Seen now, List<string> lines, bool tell)
        {
            var was = _seen.TryGetValue(address, out var w) ? w : new Seen(0, 0, 0, 0);
            if (!tell) { _seen[address] = now; return; }
            if (now.Funded != 0 && now.Funded != was.Funded) lines.Add($"[SEATS] Bond funded: {address} ({Dated(now.Funded)}).");
            if (now.Aged != 0 && now.Aged != was.Aged) lines.Add($"[SEATS] Seat aged: {address} ({Dated(now.Aged)}).");
            if (now.Queued > 0 && now.Queued != was.Queued) lines.Add($"[SEATS] Seat queued: {address} (change point {now.Queued}).");
            if (now.Entered > 0 && now.Entered != was.Entered) lines.Add($"[SEATS] Seat entered P: {address} (change point {now.Entered}).");
            _seen[address] = now;
        }

        /// <summary>The lines the last commit printed (for tests that drive block application).</summary>
        internal static List<string> LastLinesForTests = new();

        /// <summary>Test hook: the console forgets what it printed.</summary>
        internal static void ResetForTests()
        {
            lock (Mut) { _seen.Clear(); _primed = false; _lastLevel = "none"; _lastOperatorLevel.Clear(); }
            ResetRunnerForTests();
        }
    }
}
