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
        public Parts Part { get; set; }
        /// <summary>The place in <see cref="Part"/> it has come to, a key of the index it is read by; empty before the first (which the database gives back as null).</summary>
        public string After { get => _after; set => _after = value ?? ""; }
        private string _after = "";
        public bool Open { get; set; }
        public long LastModifiedHeight { get; set; }

        public static string IdOf(string reserve) => VaultLedgerStore.EntryId("reserve", reserve);

        internal static ILiteCollection<ReserveRecovery> Rows() => DbContext.DB_Reserve.GetCollection<ReserveRecovery>(CollectionName);

        /// <summary>The reserve's recovery while it goes on, null when there is none.</summary>
        public static ReserveRecovery? OpenOf(string? reserve) =>
            reserve?.StartsWith("xRBX") == true && NodeStateFaultException.OnRead("a reserve's recovery", () => Rows().FindById(IdOf(reserve))) is { Open: true } row ? row : null;

        /// <summary>Every recovery that goes on.</summary>
        internal static List<ReserveRecovery> AllOpen() =>
            NodeStateFaultException.OnRead("the reserves' recoveries", () => Rows().Find(DbQuery.EQ(nameof(Open), true)).ToList());

        /// <summary>Kept as of the block being applied. One that is not kept is a fault of this node's storage, and thrown.</summary>
        internal void Save()
        {
            LastModifiedHeight = StateWriteContext.WriteHeight;
            Rows().Upsert(this);
        }

        /// <summary>Whether a block above <paramref name="height"/> moved a part of any recovery.</summary>
        internal static bool ChangedAbove(long height) => Rows().Exists(DbQuery.GT(nameof(LastModifiedHeight), height));

        internal static void EnsureIndexes(LiteDatabase db)
        {
            var rows = db.GetCollection<ReserveRecovery>(CollectionName);
            Extensions.DbExtensions.EnsureIndexSafe(rows, x => x.Open);
            Extensions.DbExtensions.EnsureIndexSafe(rows, x => x.LastModifiedHeight);
        }
    }
}
