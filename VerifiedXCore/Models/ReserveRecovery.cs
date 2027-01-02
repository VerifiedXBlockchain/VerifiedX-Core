using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;

namespace VerifiedXCore.Models
{
    /// <summary>
    /// A reserve's Recover() from Globals.BlockWriteLimitHeight: how far it has come. The blocks after its own go on where the last
    /// one stopped, and until all of it has moved the reserve is frozen (LedgerIntegrityRules.ReserveBeingRecovered,
    /// StateData.StepRecoveries). Chain state, the same on every node: written by a block's apply alone, stamped with the block's
    /// height for the snapshots, never deleted. One row a reserve, that of its last recovery.
    /// </summary>
    public class ReserveRecovery
    {
        public const string CollectionName = "rsrv_reserve_recoveries";

        /// <summary>What a recovery moves after the balances, in this order.</summary>
        public enum Parts { Waiting = 0, Contracts = 1, Tokens = 2, Positions = 3, Done = 4 }

        /// <summary><see cref="IdOf"/> the reserve: two addresses that differ in letter case alone are two rows, whatever the database's text comparison does.</summary>
        [BsonId] public string Id { get; set; } = "";
        public string Reserve { get; set; } = "";
        public string Recovery { get; set; } = "";
        /// <summary>The block that carried the Recover(), and its time.</summary>
        public long Height { get; set; }
        public long Timestamp { get; set; }
        // Freeze the cutoff at the parent of the Recover(), including through a restore halfway through.
        public long? PayBefore { get; set; }
        public Parts Part { get; set; }
        /// <summary>The place in <see cref="Part"/> it has come to, a key of the index it is read by; empty before the first (which the database gives back as null).</summary>
        public string After { get => _after; set => _after = value ?? ""; }
        private string _after = "";
        public bool Open { get; set; }
        /// <summary>Its place among those of its block and in the draws, 64 hex digits: drawn with its block's own hash.</summary>
        public string Drawn { get; set; } = "";
        public long LastModifiedHeight { get; set; }

        public static string IdOf(string reserve) => VaultLedgerStore.EntryId("reserve", reserve);

        internal static ILiteCollection<ReserveRecovery> Rows() => DbContext.DB_Reserve.GetCollection<ReserveRecovery>(CollectionName);

        /// <summary>The reserve's recovery while it goes on, null when there is none.</summary>
        public static ReserveRecovery? OpenOf(string? reserve) =>
            reserve?.StartsWith("xRBX") == true && NodeStateFaultException.OnRead("a reserve's recovery", () => Rows().FindById(IdOf(reserve))) is { Open: true } row ? row : null;

        /// <summary>Whether any recovery goes on.</summary>
        internal static bool AnyOpen() => NodeStateFaultException.OnRead("the reserves' recoveries", () => Rows().Exists(DbQuery.EQ(nameof(Open), true)));

        /// <summary><see cref="OpenOf"/> for one pass over many rows: each reserve's is looked up once, and no others are read.</summary>
        internal static Func<string?, ReserveRecovery?> OpenByReserve()
        {
            var known = new Dictionary<string, ReserveRecovery?>(StringComparer.Ordinal);
            return reserve => reserve == null ? null : known.TryGetValue(reserve, out var r) ? r : known[reserve] = OpenOf(reserve);
        }

        // The recoveries that go on, by how long they have waited and by what was drawn for them. The others have no key.
        internal const string WaitsIndexName = "RecoveryWaits", DrawnIndexName = "RecoveryDrawn";
        internal const string WaitsIndex = "IIF($.Open = true, FORMAT($.Height, 'D19') + '|' + $.Drawn, null)", DrawnIndex = "IIF($.Open = true, $.Drawn, null)";
        private const string First = "0", Last = "G"; // around every key: they begin with a hex digit

        /// <summary>Called for each row read by <see cref="ForABlock"/> (tests count them).</summary>
        internal static Action? RowReadForTests;

        /// <summary>
        /// The recoveries a block goes on with: up to <paramref name="half"/> of those that have waited longest, in that order, and up to as many of
        /// the others: those that come next after <paramref name="point"/>, drawn for the block, going round. Read through the indexes no further
        /// than they are taken, however many go on.
        /// </summary>
        internal static List<ReserveRecovery> ForABlock(int half, string point) => NodeStateFaultException.OnRead("the reserves' recoveries", () =>
        {
            IEnumerable<ReserveRecovery> Read(string index, string from, string to, int most) =>
                Rows().Query().Where(DbQuery.Between(index, from, to)).OrderBy(BsonExpression.Create(index)).Limit(most).ToEnumerable().Select(r => { RowReadForTests?.Invoke(); return r; });
            var found = Read(WaitsIndex, First, Last, half).ToList();
            if (found.Count < half) return found; // all there are
            var ids = found.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            // Among twice as many there are enough that are not of the first; past the last key it goes on from the least.
            found.AddRange(Read(DrawnIndex, point, Last, 2 * half).Concat(Read(DrawnIndex, First, point, 2 * half)).Where(r => ids.Add(r.Id)).Take(half));
            return found;
        });

        /// <summary>Kept as of the block being applied. One that is not kept is a fault of this node's storage, and thrown.</summary>
        internal void Save()
        {
            LastModifiedHeight = StateWriteContext.WriteHeight;
            Rows().Upsert(this);
            RecoveryReceipts.CameTo(this);
        }

        /// <summary>Whether a block above <paramref name="height"/> moved a part of any recovery.</summary>
        internal static bool ChangedAbove(long height) => Rows().Exists(DbQuery.GT(nameof(LastModifiedHeight), height));

        internal static void EnsureIndexes(LiteDatabase db)
        {
            var rows = db.GetCollection<ReserveRecovery>(CollectionName);
            Extensions.DbExtensions.EnsureIndexSafe(rows, x => x.Open);
            Extensions.DbExtensions.EnsureIndexSafe(rows, x => x.LastModifiedHeight);
            rows.EnsureIndex(WaitsIndexName, WaitsIndex);
            rows.EnsureIndex(DrawnIndexName, DrawnIndex);
        }
    }
}
