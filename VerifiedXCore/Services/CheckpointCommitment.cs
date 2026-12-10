using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    /// <summary>The state commitment of one finality checkpoint (Services.CheckpointCommitment). The id is the checkpoint's height.</summary>
    public sealed class CheckpointCommitmentRow
    {
        [BsonId(false)] public long Height { get; set; }
        /// <summary>SHA-256, lowercase hex.</summary>
        public string Commitment { get; set; } = "";
        /// <summary>The checkpoint before's commitment it chains from; empty for the first one from the gate.</summary>
        public string Previous { get; set; } = "";
        /// <summary>Rows hashed into it.</summary>
        public int Rows { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// A commitment to chain state at each finality checkpoint (Globals.FinalityVoteHeight), which the seats' votes sign
    /// (FinalityVote), so two thirds of the seats agree on state and not only on block hashes: a block's state root does
    /// not cover balances or the vBTC tables.
    /// <list type="bullet">
    /// <item>A checkpoint is every block whose height is a multiple of <see cref="Globals.FinalityEpochBlocks"/>.</item>
    /// <item>commit(t) = SHA256(commit(t - E) | every row of chain state), over every collection the snapshots copy
    /// (StateSnapshotService: the chain-derived state a replay rebuilds), each row in a canonical form (keys sorted, numbers
    /// in one spelling, the write height left out), ordered by collection and then key.</item>
    /// <item>It is computed as block t + 1 starts, so it covers the state through block t, and stored: a replay computes it
    /// again, a snapshot copies it, the rollback guard sees it.</item>
    /// </list>
    /// The whole state, not the rows written since the checkpoint before: a rollback writes back the rows it restores at
    /// its own height, so which rows carry a write height in a window differs between nodes whose state is the same.
    /// The state is a few megabytes; it is read once a checkpoint.
    /// </summary>
    public static class CheckpointCommitment
    {
        public const string Collection = "finality_commitments";
        private const string Domain = "VFX_CHECKPOINT_COMMITMENT_V1";

        private static ILiteCollection<CheckpointCommitmentRow> Rows(LiteDatabase? db) =>
            (db ?? BtcAttestStore.Db).GetCollection<CheckpointCommitmentRow>(Collection);

        public static bool Active(long height) => height >= Globals.FinalityVoteHeight;

        /// <summary>Whether <paramref name="height"/> is a finality checkpoint.</summary>
        public static bool IsCheckpoint(long height) => height > 0 && Globals.FinalityEpochBlocks > 0 && height % Globals.FinalityEpochBlocks == 0;

        public static void EnsureIndexes(LiteDatabase db) => db.GetCollection<CheckpointCommitmentRow>(Collection).EnsureIndex(x => x.LastModifiedHeight);

        /// <summary>Whether a row of this table was written by a block above <paramref name="vfxHeight"/> (the rollback guard).</summary>
        public static bool ChangedAbove(long vfxHeight, LiteDatabase? db = null) => Rows(db).Exists(x => x.LastModifiedHeight > vfxHeight);

        /// <summary>The commitment stored for checkpoint <paramref name="height"/>, or null.</summary>
        public static CheckpointCommitmentRow? At(long height, LiteDatabase? db = null) => Rows(db).FindById(height);

        /// <summary>Before a block's transactions: when the block before it was a checkpoint from the gate, its commitment is computed and stored.</summary>
        public static void OnBlockStart(Block block, LiteDatabase? db = null)
        {
            var checkpoint = (block?.Height ?? 0) - 1;
            if (block == null || !Active(checkpoint) || !IsCheckpoint(checkpoint)) return;
            if (Rows(db).FindById(checkpoint) != null) return;
            // No catch: these rows are consensus state, read by every vote. A failure fails the block's application.
            var previousHeight = checkpoint - Globals.FinalityEpochBlocks;
            var previous = Active(previousHeight) ? Rows(db).FindById(previousHeight)?.Commitment ?? "" : "";
            var (commitment, rows) = Compute(checkpoint, previous);
            Rows(db).Upsert(new CheckpointCommitmentRow
            {
                Height = checkpoint, Commitment = commitment, Previous = previous, Rows = rows,
                LastModifiedHeight = StateWriteContext.StampHeight,
            });
        }

        /// <summary>
        /// The commitment of checkpoint <paramref name="checkpoint"/> from this node's state now: <paramref name="previous"/> and
        /// every row of chain state, with the number of rows hashed.
        /// </summary>
        public static (string Commitment, int Rows) Compute(long checkpoint, string previous)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(string s) { var b = Encoding.UTF8.GetBytes(s); sha.AppendData(BitConverter.GetBytes(b.Length)); sha.AppendData(b); }
            Add(Domain);
            Add(checkpoint.ToString(CultureInfo.InvariantCulture));
            Add(previous ?? "");
            var rows = 0;
            foreach (var (tag, sourceDb, coll) in StateSnapshotService.CommittedSources.OrderBy(s => s.Tag, StringComparer.Ordinal))
            {
                var db = sourceDb();
                if (db == null)
                    throw new NodeStateFaultException($"the state database of '{tag}' is not open, so checkpoint {checkpoint}'s commitment cannot be computed");
                // Accounts and contracts are numbered by the order a node inserted them (an auto id), which differs between
                // nodes that applied the same blocks: they are keyed by their address and UID, and the number is left out.
                var natural = NaturalKeys.TryGetValue(tag, out var field) ? field : null;
                var all = db.GetCollection(coll).FindAll()
                    .Select(doc => (Key: Canonical(natural == null ? doc["_id"] : doc[natural]), Row: CanonicalRow(doc, dropId: natural != null)))
                    .OrderBy(r => r.Key, StringComparer.Ordinal);
                Add(tag);
                foreach (var (key, row) in all)
                {
                    Add(key);
                    Add(row);
                    rows++;
                }
            }
            return (Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), rows);
        }

        /// <summary>The collections whose rows are keyed by a field of their own rather than their auto-numbered id.</summary>
        private static readonly Dictionary<string, string> NaturalKeys = new(StringComparer.Ordinal)
        {
            ["astate"] = "Key",
            ["scstate"] = "SmartContractUID",
        };

        /// <summary>A row in canonical form: its fields by name, the write height left out (and the auto id, when the row has a key of its own).</summary>
        internal static string CanonicalRow(BsonDocument doc, bool dropId = false)
        {
            var sb = new StringBuilder("{");
            foreach (var key in doc.Keys.Where(k => k != "LastModifiedHeight" && !(dropId && k == "_id")).OrderBy(k => k, StringComparer.Ordinal))
                sb.Append(Quote(key)).Append(':').Append(Canonical(doc[key])).Append(',');
            return sb.Append('}').ToString();
        }

        /// <summary>
        /// A value in one spelling: a document's keys sorted, a decimal with no trailing zeros, a double round-trippable,
        /// whole numbers as integers whatever their width, dates in UTC ticks.
        /// </summary>
        internal static string Canonical(BsonValue v)
        {
            switch (v.Type)
            {
                case BsonType.Null:
                case BsonType.MinValue:
                case BsonType.MaxValue:
                    return "null";
                case BsonType.Int32:
                    return ((long)v.AsInt32).ToString(CultureInfo.InvariantCulture);
                case BsonType.Int64:
                    return v.AsInt64.ToString(CultureInfo.InvariantCulture);
                case BsonType.Decimal:
                    return "d" + v.AsDecimal.ToString("0.############################", CultureInfo.InvariantCulture);
                case BsonType.Double:
                    return "f" + v.AsDouble.ToString("R", CultureInfo.InvariantCulture);
                case BsonType.String:
                    return Quote(v.AsString);
                case BsonType.Boolean:
                    return v.AsBoolean ? "true" : "false";
                case BsonType.DateTime:
                    return "t" + v.AsDateTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
                case BsonType.Guid:
                    return "g" + v.AsGuid.ToString("N");
                case BsonType.ObjectId:
                    return "o" + v.AsObjectId.ToString();
                case BsonType.Binary:
                    return "b" + Convert.ToHexString(v.AsBinary).ToLowerInvariant();
                case BsonType.Array:
                    return "[" + string.Join(",", v.AsArray.Select(Canonical)) + "]";
                case BsonType.Document:
                    var doc = v.AsDocument;
                    return "{" + string.Concat(doc.Keys.OrderBy(k => k, StringComparer.Ordinal).Select(k => Quote(k) + ":" + Canonical(doc[k]) + ",")) + "}";
                default:
                    return Quote(v.ToString());
            }
        }

        private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
