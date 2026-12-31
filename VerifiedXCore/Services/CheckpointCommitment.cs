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
        /// <summary>The checkpoint before's commitment it chains from; empty for the first one from the gate and the first one from Globals.CommitmentDefaultFieldsHeight.</summary>
        public string Previous { get; set; } = "";
        /// <summary>Rows hashed into it.</summary>
        public int Rows { get; set; }
        /// <summary>
        /// From Globals.CheckpointFoldHeight, the place of the last kept element this checkpoint read again
        /// (CheckpointAccumulator.ReadAgain): the next one goes on from it. Kept here, beside the commitment, so that it is what
        /// it was after a restart, a rollback or a restore, and a replay computes it again. Not hashed.
        /// </summary>
        public byte[]? ReadAgainTo { get; set; }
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
    /// in one spelling, the write height left out and, from <see cref="Globals.CommitmentDefaultFieldsHeight"/>, a field
    /// at its class's own value left out), ordered by collection and then key.</item>
    /// <item>It is computed as block t + 1 starts, so it covers the state through block t, and stored: a replay computes it
    /// again, a snapshot copies it, the rollback guard sees it.</item>
    /// </list>
    /// From <see cref="Globals.CommitmentFormatV3Height"/> an account row that holds nothing is left out (<see cref="CheckpointCommitment.HoldsNothing"/>).
    /// The whole state, not the rows written since the checkpoint before: a rollback writes back the rows it restores at
    /// its own height, so which rows carry a write height in a window differs between nodes whose state is the same.
    /// The state is a few megabytes; it is read once a checkpoint.
    /// </summary>
    public static class CheckpointCommitment
    {
        public const string Collection = "finality_commitments";
        private const string Domain = "VFX_CHECKPOINT_COMMITMENT_V1";
        /// <summary>From Globals.CommitmentAccumulatorHeight: the kept collections by their set hash (CheckpointAccumulator).</summary>
        private const string DomainV4 = "VFX_CHECKPOINT_COMMITMENT_V4";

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
            // This node's own upkeep of the set hash prepared for the fold height (never throws): the elements it replaced deleted a
            // part at a time, and the prepared value brought to each checkpoint below the height.
            CheckpointAccumulator.DeleteRetired(db);
            if (block != null && IsCheckpoint(checkpoint)) CheckpointAccumulator.BringPreparedTo(checkpoint, db);
            // Between checkpoints, from Globals.CheckpointFoldHeight (the block's own height), the keys the block before wrote are
            // folded into the set hash's next value (never throws).
            if (block != null && checkpoint > 0 && block.Height >= Globals.CheckpointFoldHeight && !IsCheckpoint(checkpoint) && CheckpointAccumulator.Active(checkpoint))
                CheckpointAccumulator.FoldTo(checkpoint, db);
            if (block == null || !Active(checkpoint) || !IsCheckpoint(checkpoint)) return;
            if (Rows(db).FindById(checkpoint) != null) return;
            // No catch: these rows are consensus state, read by every vote. A failure fails the block's application.
            var previousHeight = checkpoint - Globals.FinalityEpochBlocks;
            // The first checkpoint from CommitmentDefaultFieldsHeight chains from nothing, as the gate's first one does: the
            // commitment before it was taken under the old rule, where a node upgraded in place and a node that replayed the
            // chain can differ on the same state, and chaining it would carry that difference past the height.
            // So does the first checkpoint of every later format (FormatHeights).
            var chains = Active(previousHeight) && SameFormat(previousHeight, checkpoint);
            var previous = chains ? Rows(db).FindById(previousHeight)?.Commitment ?? "" : "";
            byte[]? readAgainTo = null;
            var (commitment, rows) = CheckpointAccumulator.Active(checkpoint)
                ? ComposeV4(checkpoint, previous, CheckpointAccumulator.BringTo(checkpoint, db, Rows(db).FindById(previousHeight)?.ReadAgainTo, out readAgainTo))
                : Compute(checkpoint, previous);
            Rows(db).Upsert(new CheckpointCommitmentRow
            {
                Height = checkpoint, Commitment = commitment, Previous = previous, Rows = rows, ReadAgainTo = readAgainTo,
                LastModifiedHeight = StateWriteContext.WriteHeight,
            });
            // From the format that hashes live votes only, those nothing reads any more go, so the votes kept stay
            // bounded by the seats and the epochs read, not by every vote ever carried.
            if (checkpoint >= Globals.CommitmentFormatV3Height)
                Finality.PruneVotesBelow(Finality.KeptVoteFloor(checkpoint, db), db);
        }

        /// <summary>The lowest target epoch of the votes a commitment hashes (see ComposeV4).</summary>
        internal static long VoteFloor(long checkpoint, LiteDatabase db)
        {
            var floor = Finality.LiveVoteFloor(checkpoint, db);
            if (checkpoint < Globals.CheckpointFoldHeight || Globals.FinalityEpochBlocks <= 0) return floor;
            var first = (Globals.CheckpointFoldHeight + Globals.FinalityEpochBlocks - 1) / Globals.FinalityEpochBlocks;   // the first checkpoint's epoch from it
            return Math.Max(floor, first);
        }

        /// <summary>
        /// The heights from which the commitment's format changed: a checkpoint chains only to one of its own format. From
        /// Globals.CheckpointFoldHeight keys the collation takes as one are one element, under one spelling, and settlements
        /// are stamped alike on every route: the commitments before it may differ between nodes that took different routes to
        /// the same state, so the first one from it chains from nothing.
        /// </summary>
        private static IEnumerable<long> FormatHeights => new[] { Globals.CommitmentDefaultFieldsHeight, Globals.CommitmentFormatV3Height, Globals.CommitmentAccumulatorHeight, Globals.CheckpointFoldHeight };

        private static bool SameFormat(long a, long b) => FormatHeights.All(h => (a >= h) == (b >= h));

        /// <summary>
        /// The fields of a collection's rows left out of the commitment from <see cref="Globals.CommitmentFormatV3Height"/>: values
        /// that depend on the path a node took to the state, not on the chain. An account row's StateRoot is the root of the
        /// copy of the last block that wrote it on this node: a relayer can edit it outside the block hash, a fast rollback,
        /// a repair or a peer's rows stamp it differently, and no rule reads it.
        /// </summary>
        private static readonly Dictionary<string, string[]> PathFields = new(StringComparer.Ordinal)
        {
            ["astate"] = new[] { "StateRoot", nameof(AccountStateTrei.FirstBlockWrite) },
        };

        // Undo metadata is local in every format, including those that still commit StateRoot.
        private static readonly string[] AccountUndoFields = { nameof(AccountStateTrei.FirstBlockWrite) };

        /// <summary>
        /// The commitment of checkpoint <paramref name="checkpoint"/> from this node's state now: <paramref name="previous"/> and
        /// every row of chain state, with the number of rows hashed. From Globals.CommitmentAccumulatorHeight the kept collections
        /// enter by their set hash built whole (CheckpointAccumulator.FromScratch), which the kept value a block brings to the
        /// checkpoint equals.
        /// </summary>
        public static (string Commitment, int Rows) Compute(long checkpoint, string previous)
        {
            if (CheckpointAccumulator.Active(checkpoint))
                return ComposeV4(checkpoint, previous, CheckpointAccumulator.FromScratch(checkpoint));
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
                var defaults = checkpoint >= Globals.CommitmentDefaultFieldsHeight ? DefaultFields(tag, db) : null;
                var omit = checkpoint >= Globals.CommitmentFormatV3Height && PathFields.TryGetValue(tag, out var fields)
                    ? fields : tag == "astate" ? AccountUndoFields : null;
                // From the same format, the finality votes some rule can still read (Finality.LiveVoteFloor), through the index on
                // their target epoch: every vote ever carried made each checkpoint slower without bound.
                var source = checkpoint >= Globals.CommitmentFormatV3Height && tag == "fnvotes"
                    ? db.GetCollection(coll).Find(DbQuery.GTE(nameof(FinalityVoteRow.TargetEpoch), Finality.LiveVoteFloor(checkpoint, db)))
                    : db.GetCollection(coll).FindAll();
                // From the same format an account row that holds nothing (every field but its key at its class's value) is left
                // out: a fast rollback of the block that first paid an address took the amount back but left the row, which a
                // node that replayed those blocks never held, so the two committed differently while their balances agreed.
                var emptyRows = checkpoint >= Globals.CommitmentFormatV3Height && tag == "astate" ? DefaultFields(tag, db) : null;
                var all = source
                    .Where(doc => emptyRows == null || !HoldsNothing(doc, emptyRows))
                    .Select(doc => (Key: Canonical(natural == null ? doc["_id"] : doc[natural]), Row: CanonicalRow(doc, dropId: natural != null, defaults, omit)))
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

        /// <summary>
        /// From Globals.CommitmentAccumulatorHeight: the domain, the checkpoint, <paramref name="previous"/>, the kept collections'
        /// set hash and element count, then each collection hashed whole (CheckpointAccumulator.WholeTags) as below the height.
        /// From Globals.CheckpointFoldHeight the votes hashed are those that target a checkpoint from that height on: a vote
        /// on an earlier checkpoint was counted against this node's commitment there, which nodes that reached one state by
        /// different routes may hold differently (see FormatHeights), so its Counted field would carry that into the new chain.
        /// </summary>
        private static (string Commitment, int Rows) ComposeV4(long checkpoint, string previous, (string Digest, long Count) kept)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(string s) { var b = Encoding.UTF8.GetBytes(s); sha.AppendData(BitConverter.GetBytes(b.Length)); sha.AppendData(b); }
            Add(DomainV4);
            Add(checkpoint.ToString(CultureInfo.InvariantCulture));
            Add(previous ?? "");
            Add(kept.Digest);
            Add(kept.Count.ToString(CultureInfo.InvariantCulture));
            var rows = kept.Count;
            foreach (var (tag, sourceDb, coll) in StateSnapshotService.CommittedSources.Where(s => CheckpointAccumulator.WholeTags.Contains(s.Tag)).OrderBy(s => s.Tag, StringComparer.Ordinal))
            {
                var db = sourceDb() ?? throw new NodeStateFaultException($"the state database of '{tag}' is not open, so checkpoint {checkpoint}'s commitment cannot be computed");
                var defaults = DefaultFields(tag, db);
                var source = tag == "fnvotes"
                    ? db.GetCollection(coll).Find(DbQuery.GTE(nameof(FinalityVoteRow.TargetEpoch), VoteFloor(checkpoint, db)))
                    : db.GetCollection(coll).FindAll();
                Add(tag);
                foreach (var (key, row) in source.Select(doc => (Key: Canonical(doc["_id"]), Row: CanonicalRow(doc, dropId: false, defaults, PathFieldsOf(tag))))
                             .OrderBy(r => r.Key, StringComparer.Ordinal))
                {
                    Add(key);
                    Add(row);
                    rows++;
                }
            }
            return (Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), (int)Math.Min(int.MaxValue, rows));
        }

        /// <summary>The field a collection's rows are keyed by in the commitment, or null for their id.</summary>
        internal static string? NaturalKeyOf(string tag) => NaturalKeys.TryGetValue(tag, out var field) ? field : null;

        /// <summary>The path fields left out of a collection's rows (<see cref="PathFields"/>), or null.</summary>
        internal static string[]? PathFieldsOf(string tag) => PathFields.TryGetValue(tag, out var fields) ? fields : null;

        /// <summary>
        /// Whether an account row holds nothing: every field but its address and the path fields (<see cref="PathFields"/>) at
        /// its class's own value (no balance, nonce, locked balance, tokens, recovery account or code). Read alike on every node.
        /// </summary>
        internal static bool HoldsNothing(BsonDocument doc, BsonDocument defaults) =>
            CanonicalRow(doc, dropId: true, defaults, PathFields["astate"].Append("Key").ToArray()) == "{}";

        /// <summary>The collections whose rows are keyed by a field of their own rather than their auto-numbered id.</summary>
        private static readonly Dictionary<string, string> NaturalKeys = new(StringComparer.Ordinal)
        {
            ["astate"] = "Key",
            ["scstate"] = "SmartContractUID",
        };

        /// <summary>
        /// The class each committed collection's rows are read as. From <see cref="Globals.CommitmentDefaultFieldsHeight"/> a
        /// field holding the value the class gives it is left out of the canonical row, so a row written before the field
        /// existed (without it) and the same row written again by a replay (with it) commit to the same value. A test checks
        /// every committed collection is here.
        /// </summary>
        internal static readonly Dictionary<string, Type> RowTypes = new(StringComparer.Ordinal)
        {
            ["astate"] = typeof(AccountStateTrei),
            ["scstate"] = typeof(SmartContractStateTrei),
            ["vledger"] = typeof(VaultLedgerEntry),
            ["btchdr"] = typeof(AttestedHeaderRow),
            ["btcscript"] = typeof(VaultDepositScriptRow),
            ["btccoin"] = typeof(VaultCoinRow),
            ["btctotal"] = typeof(VaultDepositTotalRow),
            ["btcmeta"] = typeof(AttestationMetaRow),
            ["btcsigners"] = typeof(AttestationSignerSetRow),
            ["btcwd"] = typeof(VaultWithdrawalRow),
            ["btcpay"] = typeof(VaultPaymentRow),
            ["valbond"] = typeof(ValidatorBondRow),
            ["valseat"] = typeof(ValidatorSeatRow),
            ["valseatset"] = typeof(SeatSetRow),
            ["valevid"] = typeof(ValidatorEvidenceRow),
            ["burnatt"] = typeof(VerifiedXCore.Bitcoin.Services.BurnAttestationRow),
            ["fnvotes"] = typeof(FinalityVoteRow),
            ["fnckpt"] = typeof(FinalityCheckpointRow),
        };

        /// <summary>
        /// What the database's mapper writes for a new row of the collection's class: the value each field is read back as
        /// when the row lacks it. Null for a collection with no class (its rows are hashed as stored).
        /// </summary>
        internal static BsonDocument? DefaultFields(string tag, LiteDatabase db) =>
            RowTypes.TryGetValue(tag, out var type) ? db.Mapper.ToDocument(type, Activator.CreateInstance(type)) : null;

        /// <summary>
        /// A row in canonical form: its fields by name, the write height left out (and the auto id, when the row has a key of
        /// its own). With <paramref name="defaults"/> (<see cref="DefaultFields"/>), a field holding the value a row lacking it
        /// is read back as into its class is left out too: the class's own value, or null for a field the class leaves unset.
        /// The mapper writes an empty string as null, so for a text field that starts empty a stored null and no field are one
        /// value (rules treat an empty and a missing text alike). A field whose value differs, a meaningful zero where the
        /// class starts at -1 for one, is kept. The id is always kept. Fields inside nested documents, and fields the class no
        /// longer has, are hashed as stored. A query that matches on a field's value in the database rather than in the class
        /// does not see a missing field as its class's value, so a rule must not select rows that way on a field older rows
        /// may lack.
        /// </summary>
        internal static string CanonicalRow(BsonDocument doc, bool dropId = false, BsonDocument? defaults = null, string[]? omit = null)
        {
            var sb = new StringBuilder("{");
            foreach (var (key, value) in HashedFields(doc, dropId, defaults, omit))
                sb.Append(Quote(key)).Append(':').Append(value).Append(',');
            return sb.Append('}').ToString();
        }

        /// <summary>The fields of a row its canonical form (<see cref="CanonicalRow"/>) holds, by name, each value in its one spelling.</summary>
        private static IEnumerable<(string Key, string Value)> HashedFields(BsonDocument doc, bool dropId, BsonDocument? defaults, string[]? omit)
        {
            foreach (var key in doc.Keys.Where(k => k != "LastModifiedHeight" && !(dropId && k == "_id") && (omit == null || !omit.Contains(k))).OrderBy(k => k, StringComparer.Ordinal))
            {
                var value = Canonical(doc[key]);
                if (defaults != null && key != "_id" && value == (defaults.TryGetValue(key, out var unset) ? Canonical(unset) : "null")) continue;
                yield return (key, value);
            }
        }

        /// <summary>A row with only the fields its canonical form (<see cref="CanonicalRow"/>) holds.</summary>
        internal static BsonDocument HashedPart(BsonDocument doc, bool dropId, BsonDocument? defaults, string[]? omit) =>
            new(HashedFields(doc, dropId, defaults, omit).ToDictionary(f => f.Key, f => doc[f.Key]));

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
