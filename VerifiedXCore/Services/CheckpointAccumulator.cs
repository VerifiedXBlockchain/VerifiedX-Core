using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The finality checkpoint commitment's set hash over chain state, kept up to date by the rows written since the checkpoint
    /// before, from <see cref="Globals.CommitmentAccumulatorHeight"/>. Below it every checkpoint read and sorted every committed
    /// row, so the work of each grew with the number of accounts, contracts and coins ever made, and anyone paying for many
    /// accounts made every checkpoint slower for good.
    /// <list type="bullet">
    /// <item>One element a key of a committed collection (<see cref="CheckpointCommitment"/>): SHA-256 over the collection, the
    /// key and every row under that key in canonical form, sorted (a contract's UID may name two rows in an older state).</item>
    /// <item>The set's value is the product of its elements, each widened to 3,072 bits, modulo the prime 2^3072 - 1103717
    /// (MuHash, as Bitcoin Core hashes its UTXO set): a row's change divides its old element out and multiplies its new one in,
    /// in any order, and no set of rows is found that hashes alike to another.</item>
    /// <item>Each element is kept beside the value, so a changed row's old element is known. A row changed since the checkpoint
    /// before carries a higher write height (LastModifiedHeight, which the snapshots read the same way); a removed contract is
    /// noted where it is removed. Some of the kept elements are read again against the state at every checkpoint: from
    /// <see cref="Globals.CheckpointFoldHeight"/> a fixed amount of rows' work, going on from where the checkpoint before stopped
    /// (<see cref="ReadAgain"/>); below it one bucket of <see cref="Buckets"/>, by the checkpoint's number. From that height the block
    /// starts fold the keys written since (<see cref="FoldTo"/>); which of them a node has folded by the checkpoint depends on
    /// its own history (a fold that failed, a state not applied through the block, folds taken back), and the value does not:
    /// every write to a kept collection raises its row's write height (<see cref="Data.StateWriteContext"/>, which reports a
    /// write made with none set), so the checkpoint takes in whatever its node's folds left. A row changed without a raised
    /// write height would be taken in by a node that had not folded it and missed by one that had, until it is read again; a
    /// node that built the value whole (a restore, a rebuild) takes it in at once.</item>
    /// <item>The value is built whole once: at the first checkpoint from the height, and again after the state was taken back
    /// below the checkpoint it was last brought to (a rollback, a restore, a rebuild), after a stop mid-update, or when the block
    /// it was brought to is no longer on the chain.</item>
    /// </list>
    /// The finality votes (bounded by the live floor) and the attestation's few meta rows are hashed whole, as before.
    /// </summary>
    public static class CheckpointAccumulator
    {
        public const string ElementsCollection = "finality_commit_elements";
        public const string MetaCollection = "finality_commit_meta";
        public const string RemovedCollection = "finality_commit_removed";
        /// <summary>The folds made since the checkpoint the kept value was brought to, one a block (<see cref="FoldTo"/>).</summary>
        public const string FoldsCollection = "finality_commit_folds";
        /// <summary>Each kept element as it was before a fold wrote it, by fold: what taking the fold back puts back.</summary>
        public const string UndoCollection = "finality_commit_undo";
        /// <summary>
        /// Rows a fold met that are larger than <see cref="LargeRowWork"/>, one entry a row: the row's collection, its id, its
        /// key and its State in this epoch (<see cref="LaterState"/>). A fold passes such a row where it meets it and goes
        /// on, so small rows behind it keep the budget, and marks its entry Pending if it does not fold it at its end; a row with
        /// an entry is passed again without being read whole (its entry looked up by id). The checkpoint takes in the key of every Pending entry (<see cref="BringTo"/>).
        /// With budget left a fold folds Pending keys, those not yet folded this epoch first, then the longest waiting, read a
        /// page at a time through an index of their order (Queue), and then the rows it passed itself; the rows of the block
        /// before, when that fits the budget, it folds all, with no entry left Pending. Entries are otherwise read only by id or key, and by the
        /// checkpoint by State, so what a fold or a checkpoint reads of them is what was written since, whatever their number.
        /// </summary>
        public const string LaterCollection = "finality_commit_later";
        /// <summary>
        /// The value for the first checkpoint from <see cref="Globals.CheckpointFoldHeight"/>, prepared ahead of it (<see cref="PrepareAtStart"/>):
        /// its elements, its own record (one row: the checkpoint it is for, the block it was brought to, the value and count) and
        /// the contracts removed since. Kept beside the value of the format before, which the checkpoints below the height still take.
        /// </summary>
        public const string PreparedElementsCollection = "finality_commit_elements_next";
        public const string PreparedMetaCollection = "finality_commit_meta_next";
        public const string PreparedRemovedCollection = "finality_commit_removed_next";
        /// <summary>The elements of the format before, once the prepared value took their place: deleted a part at each block start (<see cref="DeleteRetired"/>).</summary>
        public const string RetiredElementsCollection = "finality_commit_elements_retired";
        /// <summary>
        /// The work one block start's fold does (<see cref="FoldTo"/>), the same on every node, from the chain alone: at most this
        /// many units of rows' work folded, a quarter as many more while rows are behind a block that fits, and a row's more
        /// (<see cref="WorkOf"/>; a small row is <see cref="RowUnit"/>), about as many read to choose them, and at most as many again read to find whether the block before fits; the entries of an
        /// earlier epoch's folds deleted, and the elements put back when folds are taken back, are counted in small rows (<see cref="FoldEntries"/>). It holds the dearest full block ordinary transfers write, with
        /// everything in it, written again in every block of an epoch, and a tenth to spare: 380 transfers over 25 vaults each, a
        /// megabyte, write 19,000 ledger rows (16 units each), the contract rows of up to 9,500 vaults (20 each, a vault of three
        /// validators) and 380 payers' accounts (16 each), 500,080 units; plain transfers, 1,756 a block, write 3,512 accounts,
        /// 56,192. A start that uses the whole budget took 4.4 to 6.1 s of processor time (Release; ledger rows, or 35,000
        /// contracts written again), and with its share of the deletes of an epoch of such starts before it at most 0.9 s more
        /// (<see cref="DeleteStaleFolds"/>; an entry about 13 µs, at most 69,632 a fold). Full blocks that write anew rows
        /// dearer than the budget leave what the folds cannot reach to the checkpoint.
        /// </summary>
        internal static int FoldBudget = 34_816 * RowUnit;
        /// <summary>
        /// The work of a small row (<see cref="WorkOf"/>): a ledger row or an account that holds nothing costs this, and every
        /// other row its cost in sixteenths of one, so that a row about a fifth dearer than a small one costs a fifth more.
        /// </summary>
        internal const int RowUnit = 16;
        /// <summary>
        /// The rows' worth of entries a fold puts back when folds are taken back at most, and half the most of an earlier
        /// epoch's it deletes: the budget in small rows (an entry is one key's).
        /// </summary>
        private static int FoldEntries => Math.Max(1, FoldBudget / RowUnit);
        /// <summary>At most about how much work of rows a fold holds read from one collection ahead of what it takes (<see cref="WorkOf"/>).</summary>
        internal const int PartWork = 4_096 * RowUnit;
        /// <summary>
        /// The work above which a fold does not fold a row where it meets it (<see cref="LaterCollection"/>): 32 small rows' work,
        /// an account holding about 470 tokens or a contract with about 120 long vote topics. The rows a block writes in numbers
        /// (payments, ledger entries, vaults) are far below it.
        /// </summary>
        internal static int LargeRowWork = 32 * RowUnit;
        /// <summary>
        /// The work of a key's rows up to which a fold folds a row where it meets it though its key was folded already in the
        /// epoch (above it the row is passed for a small row's work and its key folded once later): a small row and a half.
        /// It keeps the starts cheap: rows blocks write again in numbers and that cost more are not folded again at each start,
        /// only once with budget to spare or at the checkpoint. That is for blocks over the budget: a block whose rows' work fits
        /// <see cref="FoldBudget"/> leaves nothing when the next start's fold is made, whatever its rows weigh
        /// (<see cref="FoldTo"/>), and one over it leaves keys of
        /// rows above this line. Vault rows of up to 3 validators (20 units) are folded where they are met: beside the 19,000 ledger rows and 380 payers' accounts of a full block of transfers the budget leaves
        /// 26 units for each of up to 9,500 vaults. A higher line leaves fewer keys in most mixes of large rows, but starts cost
        /// more, and the epochs that leave the checkpoint the most work (contracts of many vote topics written anew beside
        /// vaults written again) leave it more. The ledger rows do not depend on it: a fold takes them before the contracts.
        /// </summary>
        internal static int FoldWhereMetWork = 24;
        /// <summary>The seeks one read transaction of the rows' store serves, or as many small rows' work read (<see cref="ReadTransactions"/>).</summary>
        internal const int SeeksPerReadTransaction = 2_000;
        /// <summary>Test seam: false turns the fold off (each checkpoint then reads all its epoch's keys, as before).</summary>
        internal static bool? FoldForTests;
        /// <summary>Test seams: the folds made, the keys they read, the checkpoints that took folded elements in; a step a key.</summary>
        internal static long FoldsForTests;
        internal static long KeysFoldedForTests;
        /// <summary>Test seams: the large rows folds passed (LaterCollection), the later keys folds folded with budget left, and those the checkpoint took in.</summary>
        internal static long RowsPassedForTests, LaterFoldedForTests, LaterTakenInForTests, LaterRowsReadForTests;
        /// <summary>Test seam: runs as a fold writes a later entry.</summary>
        internal static Action? NoteStepForTests;
        internal static long FoldsTakenInForTests;
        /// <summary>Test seams: the rows a fold read to choose its keys; the rows a checkpoint's update read to list its keys.</summary>
        internal static long RowsChosenFromForTests;
        internal static long RowsListedForTests;
        /// <summary>Test seam: the places folds listed to choose their keys.</summary>
        internal static long PlacesListedForTests;
        /// <summary>Test seam: the rows folds read whole to fold their keys.</summary>
        internal static long RowsFoldReadForTests;
        internal static Action? FoldStepForTests;
        /// <summary>
        /// The work of the rows one checkpoint reads again from <see cref="Globals.CheckpointFoldHeight"/> (<see cref="ReadAgain"/>),
        /// the same on every node: 1,024 small rows' (<see cref="WorkOf"/>), and the rest of the last key's rows.
        /// </summary>
        internal static int ReadAgainBudget = 1_024 * RowUnit;
        /// <summary>Test seam: the collection and key of each kept element whose rows are read again, as it is.</summary>
        internal static Action<string, BsonValue>? ReadAgainStepForTests;
        /// <summary>Below <see cref="Globals.CheckpointFoldHeight"/> the kept elements are read again in this many buckets, one a checkpoint.</summary>
        public const int Buckets = 1024;
        /// <summary>
        /// The writes to the kept elements an update makes in one transaction of the store, rather than one each: few enough that
        /// what the store holds until a commit stays small, however many rows changed.
        /// </summary>
        internal const int WritesPerCommit = 2_000;
        /// <summary>
        /// About how many kept elements read in index order cost what one seek costs (measured with 180,000 keys written: a seek
        /// about 0.013 ms at 100,000 elements and 0.02 ms at a million, an element read in order about 0.002 ms).
        /// </summary>
        internal const int ScansPerSeek = 6;
        /// <summary>Test seam: true makes every update take the pass, false the seeks; null leaves it to the rule.</summary>
        internal static bool? SweepForTests;
        /// <summary>Test seams: the passes taken; the rows and kept elements read; the keys read one by one, in their turn.</summary>
        internal static long SweepsForTests;
        internal static long RowsVisitedForTests;
        internal static long ElementsVisitedForTests;
        internal static long KeysReadAloneForTests;
        /// <summary>
        /// Local cache format. Uppercase account keys change the canonical row. Rebuild once when
        /// crossing the fold height or when a changed activation puts the next checkpoint below it.
        /// </summary>
        private static int FormatAt(long height) => height >= Globals.CheckpointFoldHeight ? 2 : 1;
        private const string ElementDomain = "VFX_CHECKPOINT_ELEMENT_V1";

        /// <summary>The collections hashed whole at each checkpoint rather than kept: bounded, or written without a write height.</summary>
        internal static readonly string[] WholeTags = { "btcmeta", "fnvotes" };

        /// <summary>
        /// The place of a kept collection in the folds' order within a height. A row left for the checkpoint costs it one key,
        /// however often it was written since: so a fold takes first what blocks add (accounts, then the collections whose rows
        /// are new nearly each time, a row a holder of a vault among them), which no later write takes away, and last the
        /// contracts, whose rows blocks write again in place in numbers (each moves to its newest height, and the place behind
        /// is empty). The others written again in place, and any collection not named here, come before the contracts. The
        /// value does not depend on the order.
        /// </summary>
        internal static int FoldRank(string tag) => tag switch
        {
            "astate" => 0,
            "vledger" or "btchdr" or "btcscript" or "btcpay" or "btcsigners" or "valseatset" or "valevid" or "burnatt" or "fnckpt" => 1,
            "scstate" => 3,
            _ => 2,                                                         // btccoin, btctotal, btcwd, valbond, valseat
        };

        private static readonly BigInteger Prime = BigInteger.Pow(2, 3072) - 1103717;

        private static ILiteCollection<BsonDocument> Elements(LiteDatabase db) => db.GetCollection(ElementsCollection);
        private static ILiteCollection<BsonDocument> Meta(LiteDatabase db) => db.GetCollection(MetaCollection);
        private static ILiteCollection<BsonDocument> Removed(LiteDatabase db) => db.GetCollection(RemovedCollection);
        private static ILiteCollection<BsonDocument> Folds(LiteDatabase db) => db.GetCollection(FoldsCollection);

        /// <summary>A collection dropped: the indexes made sure of on it are made sure of again when it is next used.</summary>
        private static void Dropped(LiteDatabase db, string coll)
        {
            db.DropCollection(coll);
            if (IndexedSources.TryGetValue(db, out var done)) lock (done) done.Remove(coll);
        }
        private static ILiteCollection<BsonDocument> Later(LiteDatabase db)
        {
            var collection = db.GetCollection(LaterCollection);
            var done = IndexedSources.GetOrCreateValue(db);
            lock (done) { if (!done.Contains(LaterCollection)) { collection.EnsureIndex("State"); collection.EnsureIndex("Key"); collection.EnsureIndex("Queue"); done.Add(LaterCollection); } }
            return collection;
        }

        /// <summary>
        /// A later entry's name: the row's collection, its id and its key. A store gives a deleted row's id again once it is opened
        /// anew, so an id alone could name another key's row; with the key, a row under another key is another entry.
        /// </summary>
        private static string LaterId(string tag, BsonValue rowId, BsonValue key, Collation own) =>
            Stored(tag, tag + "\u0001" + CheckpointCommitment.Canonical(rowId) + "\u0001" + CheckpointCommitment.Canonical(key), own);

        /// <summary>The longest name, in bytes, the set hash's own collections keep as it is (an index key must be under 1,023 bytes).</summary>
        internal const int LongestStoredName = 1_000;

        /// <summary>
        /// From the fold height store all contract names, and at every height store names over <see cref="LongestStoredName"/> bytes as the collection,
        /// "\u0001#" and the SHA-256 in hex of the name's sort key under the store's collation. The chosen
        /// spelling of a contract can change when another row is written. Equivalent spellings can lie on
        /// opposite sides of the byte limit, so they must use the same form of id even for the first row.
        /// With ICU, equal sort keys are the names the collation compares as equal.
        /// In the invariant globalization mode some letters are an exception (U+025C and U+A7AB, for one, have equal
        /// sort keys there but compare as different), so two such names would share an id; no key the chain admits is
        /// such a name. Where the platform gives no sort keys, of the name in capitals, as a comparison that ignores case
        /// without them takes it. The stored name is not hashed into the value, nor does it set the element's bucket
        /// (<see cref="BucketOf"/>): an element's hash is of its collection, key and rows.
        /// </summary>
        private static string Stored(string tag, string name, Collation own, bool asOne = true)
        {
            if ((!asOne || tag != "scstate") && Encoding.UTF8.GetByteCount(name) <= LongestStoredName) return name;
            byte[] sortKey;
            try { sortKey = own.Culture.CompareInfo.GetSortKey(name, own.SortOptions).KeyData; }
            catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException) { sortKey = Encoding.UTF8.GetBytes(name.ToUpperInvariant()); }
            return tag + "\u0001#" + Convert.ToHexString(SHA256.HashData(sortKey));
        }

        /// <summary>Whether a later entry's row is among <paramref name="rows"/> (its key's, just read), and still larger than <see cref="LargeRowWork"/>.</summary>
        private static bool StillLarge(IReadOnlyList<BsonDocument> rows, BsonDocument entry) =>
            LargeIds(rows).Contains(CheckpointCommitment.Canonical(entry["RowId"]));

        /// <summary>The ids (canonical) of those of <paramref name="rows"/> larger than <see cref="LargeRowWork"/>.</summary>
        private static HashSet<string> LargeIds(IReadOnlyList<BsonDocument> rows) =>
            rows.Where(r => WorkOf(r) > LargeRowWork).Select(r => CheckpointCommitment.Canonical(r["_id"])).ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// A later entry with its place among the Pending ones (Queue, indexed), the order spare budget folds them in: those not yet
        /// folded in the epoch first, then the longest waiting, then by a digest of the name (distinct, and ordered alike whatever
        /// the store's collation). An entry not Pending has none.
        /// </summary>
        private static BsonDocument Queued(BsonDocument entry)
        {
            var state = entry["State"].AsInt32;
            if (state is LaterState.Pending or LaterState.PendingAgain)
                entry["Queue"] = (state == LaterState.Pending ? "0" : "1") + entry["Since"].AsInt64.ToString("D20", CultureInfo.InvariantCulture)
                    + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry["_id"].AsString)), 0, 16);
            else entry.Remove("Queue");
            return entry;
        }

        /// <summary>A later entry's state in the epoch: none yet (Idle), Pending, folded with budget left (Folded), or Pending after that.</summary>
        private static class LaterState
        {
            public const int Idle = 0, Pending = 1, Folded = 2, PendingAgain = 3;
        }

        private static ILiteCollection<BsonDocument> UndoEntries(LiteDatabase db)
        {
            var collection = db.GetCollection(UndoCollection);
            var done = IndexedSources.GetOrCreateValue(db);
            lock (done) { if (!done.Contains(UndoCollection)) { collection.EnsureIndex("Fold"); done.Add(UndoCollection); } }
            return collection;
        }
        /// <summary>
        /// A kept collection, with the indexes the set hash reads it by made sure of once a store: its write height, and its key
        /// field for accounts and contracts. Every route that opens the stores declares them too, but one that did not would leave
        /// each of these reads to go through the collection whole; making sure of an index that is there changes nothing.
        /// </summary>
        private static ILiteCollection<BsonDocument> Source(LiteDatabase db, string coll, string tag)
        {
            var collection = db.GetCollection(coll);
            var done = IndexedSources.GetOrCreateValue(db);
            lock (done)
            {
                if (!done.Contains(coll))
                {
                    collection.EnsureIndex("LastModifiedHeight");
                    // An index of the folds' order made from another expression (by an earlier build) is dropped first: making
                    // sure of one under the same name would fail, and its keys might refuse a row this one takes.
                    var order = OrderOf(tag);
                    var made = db.GetCollection("$indexes").FindOne(BsonExpression.Create("collection = @0 AND name = @1", coll, FoldPlaceIndex));
                    if (made != null && made["expression"].AsString != order.Expression.Source) collection.DropIndex(FoldPlaceIndex);
                    collection.EnsureIndex(FoldPlaceIndex, order.Text);
                    if (CheckpointCommitment.NaturalKeyOf(tag) is { } natural) collection.EnsureIndex(natural);
                    done.Add(coll);                                       // only once made: a failure is tried again
                }
            }
            return collection;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, HashSet<string>> IndexedSources = new();

        /// <summary>
        /// The order folds read a kept collection's rows in, from <see cref="Globals.CheckpointFoldHeight"/>: by write height, then by
        /// id, in an index of its own, so that a fold that stopped inside a height goes on from the row after the last it took
        /// without reading again those before. A row's place is its write height in twenty digits, then its id as the store spells it.
        /// The store reads every index's definition again at each query of a collection, so the expression is kept short: each
        /// part of it costs every query (about 8 KB here, against 2 KB for an index on one field). This one is for collections
        /// whose ids are numbers (twenty characters at most).
        /// </summary>
        internal const string FoldOrder = "FORMAT($.LastModifiedHeight, 'D20') + STRING($._id)";
        /// <summary>
        /// The folds' order for collections whose ids are text: the same place for an id of up to 300 characters, and for a longer
        /// one "1" and its write height alone. No index the set hash adds may refuse a row its store takes, and a place of twenty
        /// digits and an id near the store's limit on a key (an index key must be under 1,023 bytes, and a character is three
        /// bytes at most) would be over it. Every place of the first kind begins with "0" (a write height has nineteen digits at
        /// most), so the folds' reads, which run between such places, never meet a row of the second kind: such rows are not
        /// folded, and each checkpoint reads those written since the value's last one (<see cref="LongIdsWritten"/>), as before
        /// the folds. Every id the chain writes in its ordinary course is far shorter, so the order of its rows is the one it was.
        /// </summary>
        internal const string FoldOrderOfText = "IIF(LENGTH(STRING($._id)) <= 300, FORMAT($.LastModifiedHeight, 'D20') + STRING($._id), '1' + FORMAT($.LastModifiedHeight, 'D20'))";
        private const string FoldPlaceIndex = "FoldPlace";
        /// <summary>Above every place of a row with an id of up to 300 characters, and below every place of a longer one.</summary>
        private const string AbovePlaces = "1";
        private static readonly (string Text, BsonExpression Expression) NumberOrder = (FoldOrder, BsonExpression.Create(FoldOrder));
        private static readonly (string Text, BsonExpression Expression) TextOrder = (FoldOrderOfText, BsonExpression.Create(FoldOrderOfText));
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> NumberIds = new(StringComparer.Ordinal);

        /// <summary>
        /// The folds' order of a collection: <see cref="FoldOrder"/> when its class's id is a number, as the database's mapper
        /// writes a new row of it, <see cref="FoldOrderOfText"/> otherwise (a collection with no class too).
        /// </summary>
        internal static (string Text, BsonExpression Expression) OrderOf(string tag) =>
            NumberIds.GetOrAdd(tag, t => CheckpointCommitment.RowTypes.TryGetValue(t, out var type)
                && BsonMapper.Global.ToDocument(type, Activator.CreateInstance(type)).TryGetValue("_id", out var id) && id.IsNumber)
                ? NumberOrder : TextOrder;

        /// <summary>
        /// The rows of a collection with text ids whose id is too long for a place, written after <paramref name="above"/>: with
        /// no upper end, as the read of the other rows after the folds' last run (a rollback that undoes blocks stamps the rows
        /// it puts back one above the tip, which can be above the checkpoint).
        /// </summary>
        private static BsonExpression LongIdsWritten(long above) =>
            BsonExpression.Create(FoldOrderOfText + " >= @0", AbovePlaces + HeightPlace(above + 1));
        private static string HeightPlace(long height) => height.ToString("D20", CultureInfo.InvariantCulture);

        /// <summary>
        /// The work a row costs a fold, in the units the budget counts (<see cref="FoldBudget"/>), from the row alone and in
        /// integers, the same on every node: a small row's (<see cref="RowUnit"/>), and one more unit for every 7 values it holds
        /// beyond 8 (its fields and the items of its arrays, at every depth), every 1,024 of the first 8,192 characters of its
        /// text and every 4,096 after them, every 1,024 characters hashed dearer (a quote or a backslash, escaped; each UTF-8
        /// byte of a character beyond the first; a byte of binary, hashed as two hex digits), and every 64 characters of its key
        /// beyond 64. The prices were measured (CPU, Release, new and written again, each beside ledger rows) with each look-up in
        /// a read of its own, a ledger row 0.2 to 0.3 ms: a value costs about 0.0026 ms; plain text about a ledger row for every
        /// 78,000 characters, a little more in rows of 5,000 to 20,000; escaped or wide text and binary two to four times that; a
        /// long key about half a small row more for every thousand characters. With many look-ups in one read
        /// (<see cref="ReadTransactions"/>) every row takes about 0.1 ms less, so a ledger row about half, and a row of many
        /// values or much text costs up to 1.3 times its price in ledger rows. The budget holds a start's time all the same: a
        /// unit of any row measured takes no longer than a unit of a ledger row did, about 0.009 ms against 0.013 on one machine.
        /// </summary>
        internal static long WorkOf(BsonDocument row)
        {
            long values = 0, text = 0, dear = 0;
            void Walk(BsonValue v)
            {
                switch (v.Type)
                {
                    case BsonType.Document: foreach (var field in v.AsDocument) { values++; Walk(field.Value); } break;
                    case BsonType.Array: foreach (var item in v.AsArray) { values++; Walk(item); } break;
                    case BsonType.String: var s = v.AsString; text += s.Length; dear += Encoding.UTF8.GetByteCount(s) - s.Length + Escaped(s); break;
                    case BsonType.Binary: dear += v.AsBinary.Length; break;
                }
            }
            Walk(row);
            var key = row.TryGetValue("Key", out var k) && k.IsString ? k.AsString.Length
                : row.TryGetValue("SmartContractUID", out var uid) && uid.IsString ? uid.AsString.Length
                : row["_id"].IsString ? row["_id"].AsString.Length : 0;
            return RowUnit + Math.Max(0, values - 8) / 7 + Math.Min(text, 8_192) / 1_024 + Math.Max(0, text - 8_192) / 4_096 + dear / 1_024
                + Math.Max(0, key - 64) / 64;
        }

        /// <summary>The characters a row's text is hashed with escaped (a quote or a backslash).</summary>
        private static int Escaped(string s)
        {
            var at = s.AsSpan().IndexOfAny('"', '\\');
            if (at < 0) return 0;
            var count = 0;
            foreach (var c in s.AsSpan(at)) if (c == '"' || c == '\\') count++;
            return count;
        }

        /// <summary>The keys of a collection with a row written above block <paramref name="height"/>, the key as a parameter.</summary>
        private static BsonExpression WrittenAbove(long height) => BsonExpression.Create("LastModifiedHeight > @0", height);

        /// <summary>Whether the commitment of <paramref name="checkpoint"/> takes its state from the set hash.</summary>
        public static bool Active(long checkpoint) =>
            checkpoint >= Globals.CommitmentAccumulatorHeight && checkpoint >= Globals.CommitmentFormatV3Height
            && checkpoint >= Globals.CommitmentDefaultFieldsHeight;

        /// <summary>The committed collections kept in the set (every committed one but <see cref="WholeTags"/>), in the folds' order within a height.</summary>
        internal static IEnumerable<(string Tag, Func<LiteDatabase?> Db, string Coll)> KeptSources =>
            StateSnapshotService.CommittedSources.Where(s => !WholeTags.Contains(s.Tag)).OrderBy(s => FoldRank(s.Tag)).ThenBy(s => s.Tag, StringComparer.Ordinal);

        // ── The set's value ─────────────────────────────────────────────────────────────────────

        // A rollback can leave an empty account which a later payment credits under another spelling.
        // Keep the source spelling for store lookups, but use one spelling for the name, place and row
        // in the commitment. The first checkpoint under this rule builds all the elements anew.
        private static BsonValue KeyForHash(string tag, BsonValue key, bool folded) =>
            folded && tag == "astate" && key.IsString ? new BsonValue(key.AsString.ToUpperInvariant()) : key;

        private static BsonDocument RowForHash(string tag, BsonDocument row, bool folded)
        {
            if (!folded || tag != "astate" || !row.TryGetValue("Key", out var key) || !key.IsString) return row;
            var spelling = KeyForHash(tag, key, folded);
            if (key.AsString == spelling.AsString) return row;
            return new BsonDocument(row) { ["Key"] = spelling };
        }

        /// <summary>A key's element: null when nothing under the key is hashed (no row, or only an account row that holds nothing).</summary>
        internal static byte[]? ElementOf(string tag, BsonValue key, IEnumerable<BsonDocument> rowsUnderKey, BsonDocument? defaults, bool folded)
        {
            var natural = CheckpointCommitment.NaturalKeyOf(tag);
            var emptyRows = tag == "astate" ? defaults : null;
            var omit = CheckpointCommitment.PathFieldsOf(tag);
            var rows = rowsUnderKey
                .Where(doc => emptyRows == null || !CheckpointCommitment.HoldsNothing(doc, emptyRows))
                .Select(doc => CheckpointCommitment.CanonicalRow(RowForHash(tag, doc, folded), dropId: natural != null, defaults, omit))
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToList();
            if (rows.Count == 0) return null;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(string s) { var b = Encoding.UTF8.GetBytes(s); sha.AppendData(BitConverter.GetBytes(b.Length)); sha.AppendData(b); }
            Add(ElementDomain);
            Add(tag);
            Add(CheckpointCommitment.Canonical(KeyForHash(tag, key, folded)));
            Add(rows.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var row in rows) Add(row);
            return sha.GetHashAndReset();
        }

        /// <summary>An element widened to a number below the prime: twelve SHA-256 blocks of it, little-endian.</summary>
        private static BigInteger Widen(byte[] element)
        {
            var wide = new byte[384];
            var input = new byte[element.Length + 1];
            Buffer.BlockCopy(element, 0, input, 0, element.Length);
            for (var i = 0; i < 12; i++)
            {
                input[^1] = (byte)i;
                Buffer.BlockCopy(SHA256.HashData(input), 0, wide, i * 32, 32);
            }
            var n = new BigInteger(wide, isUnsigned: true, isBigEndian: false) % Prime;
            return n.IsZero ? BigInteger.One : n;
        }

        private static readonly BigInteger Low3072 = BigInteger.Pow(2, 3072) - 1;
        private const int PrimeOffset = 1103717;

        /// <summary>
        /// a * b modulo the prime, for a and b below it, without a division: as the prime is 2^3072 - c, the part of a number
        /// above its low 3,072 bits counts c times in them. Two folds bring a product (below 2^6144) below 2^3072 + 2^43, so
        /// below twice the prime, and one subtraction at most below the prime: the same number <c>a * b % Prime</c> gives.
        /// </summary>
        internal static BigInteger MulMod(BigInteger a, BigInteger b)
        {
            var x = a * b;
            x = (x & Low3072) + (x >> 3072) * PrimeOffset;
            x = (x & Low3072) + (x >> 3072) * PrimeOffset;
            return x >= Prime ? x - Prime : x;
        }

        internal static BigInteger PrimeForTests => Prime;

        private static string Digest(BigInteger value) =>
            Convert.ToHexString(SHA256.HashData(value.ToByteArray(isUnsigned: true, isBigEndian: false))).ToLowerInvariant();

        /// <summary>A key's element name as it is, before it is shortened to an id (<see cref="Stored"/>).</summary>
        internal static string ElementName(string tag, BsonValue key) => tag + "\u0001" + CheckpointCommitment.Canonical(key);
        internal static string ElementId(string tag, BsonValue key, Collation own, bool asOne = true) => Stored(tag, ElementName(tag, key), own, asOne);
        /// <summary>For tests: an element's id in the attestation store.</summary>
        internal static string ElementId(string tag, BsonValue key) => ElementId(tag, key, BtcAttestStore.Db!.Collation);

        /// <summary>
        /// Use the spelling chosen by <see cref="SpelledAs"/> and the full <see cref="ElementName"/> to
        /// keep each element in the same bucket on every node, independent of platform sort keys.
        /// </summary>
        internal static int BucketOf(string elementName) => BitConverter.ToUInt16(PlaceOf(elementName), 0) % Buckets;

        /// <summary>
        /// An element's place in the order the checkpoints read the elements again in: the SHA-256 of its name as it is
        /// (<see cref="ElementName"/>), so of its collection and key alone, the same on every node, as its bucket. Kept as bytes,
        /// which a store orders alike whatever its collation (some take two letters of a hex text as one).
        /// </summary>
        internal static byte[] PlaceOf(string elementName) => SHA256.HashData(Encoding.UTF8.GetBytes(elementName));

        /// <summary>
        /// A kept element's document. It holds what the checkpoints of its rule read the elements again by, and the store has the
        /// index for that one alone (<see cref="WipeFor"/>): its place from the fold height, its bucket below it. The first
        /// checkpoint from the height builds the elements anew.
        /// </summary>
        private static BsonDocument Element(string id, byte[] hash, string tag, BsonValue key, bool byPlace)
        {
            var element = new BsonDocument { ["_id"] = id, ["Hash"] = hash, ["Tag"] = tag, ["Key"] = key };
            var name = ElementName(tag, KeyForHash(tag, key, byPlace));
            if (byPlace) element["Place"] = PlaceOf(name);
            else element["Bucket"] = BucketOf(name);
            return element;
        }

        /// <summary>
        /// The rows of a collection under one key: by the key field for accounts and contracts, by id otherwise. The key is passed
        /// as a parameter, not written into the query's text: a text of its own for each key is parsed and compiled anew and kept
        /// by the store for good, which made each key read slow and the memory grow with every key ever read.
        /// </summary>
        private static IReadOnlyList<BsonDocument> RowsUnder(ILiteCollection<BsonDocument> coll, string tag, BsonValue key)
        {
            var natural = CheckpointCommitment.NaturalKeyOf(tag);
            if (natural != null) return coll.Find(DbQuery.EQ(natural, key)).ToList();
            var row = coll.FindById(key);
            return row == null ? Array.Empty<BsonDocument>() : new[] { row };
        }

        /// <summary>
        /// The spelling used to look up an element, from the fold height: of the spellings of the rows under it (as the
        /// collation takes keys) that the element hashes (an account row that holds nothing is as no row), the greatest in
        /// ordinal order; the key as it is when there is none. It is of the rows' content alone, not of their ids or write
        /// heights, which differ between nodes on the same chain (a store numbers its own rows; a fast rollback and a replay
        /// stamp alike rows differently). Account names and row keys also pass through KeyForHash when hashed. Every route makes the same choice,
        /// including the folds and the update, a removal or a check that reads a key under another
        /// spelling, and the whole build, which takes the rows by key (<see cref="RowsByKey"/>). For a collection kept by id, the
        /// row's own id, as the whole build takes it.
        /// </summary>
        private static BsonValue SpelledAs(string tag, BsonValue key, IReadOnlyList<BsonDocument> under, BsonDocument? defaults)
        {
            var natural = CheckpointCommitment.NaturalKeyOf(tag);
            if (under.Count == 0) return key;
            // Kept by id: one row under the key, found under any spelling the collation takes as its id, and taken under its own.
            if (natural == null) return under[0]["_id"];
            var emptyRows = tag == "astate" ? defaults : null;
            BsonValue? greatest = null;
            string? spelt = null;
            foreach (var row in under)
            {
                if (emptyRows != null && CheckpointCommitment.HoldsNothing(row, emptyRows)) continue;
                var spelling = CheckpointCommitment.Canonical(row[natural]);
                if (spelt == null || string.CompareOrdinal(spelling, spelt) > 0) (greatest, spelt) = (row[natural], spelling);
            }
            return greatest ?? key;
        }

        private static BsonValue KeyOf(BsonDocument doc, string tag) =>
            CheckpointCommitment.NaturalKeyOf(tag) is { } natural ? doc[natural] : doc["_id"];

        /// <summary>
        /// The kept element and the element now of each of <paramref name="keys"/>, read before any of them is written. Each key
        /// gets exactly what the reads of <see cref="Refresh"/> give it (<see cref="RowsUnder"/> and the kept element by id): the
        /// rows and the kept element its store's collation takes as equal to it. A key that the collation takes as equal to another
        /// of the keys, by key or by element id, or that is not text, is left to those reads (Read false), in its turn, as one such
        /// key's write may be read for another. The others are read in the order of each index, so that the pages one read needs
        /// are those the read before it needed: the rows by a seek a key (<see cref="RowsUnder"/>), the kept elements by a seek a
        /// key (FindById) or, when they are no more than <see cref="ScansPerSeek"/> a key, in one pass merged with the keys.
        /// </summary>
        private static (bool[] Read, byte[]?[] Old, byte[]?[] Now, BsonValue[] Spelt) ReadKeys(LiteDatabase d, LiteDatabase sdb, ILiteCollection<BsonDocument> coll, string tag, List<BsonValue> keys, BsonDocument? defaults, long kept, bool spell)
        {
            var n = keys.Count;
            var keyCollation = sdb.Collation;                        // built anew each time it is asked for: asked once
            var idCollation = d.Collation;
            var read = keys.Select(k => k.IsString).ToArray();
            List<int> InOrder(Func<int, BsonValue> of, Collation collation)
            {
                var order = Enumerable.Range(0, n).Where(i => keys[i].IsString).ToList();
                order.Sort((a, b) => collation.Compare(of(a), of(b)));
                for (var j = 1; j < order.Count; j++)
                    if (collation.Compare(of(order[j - 1]), of(order[j])) == 0) read[order[j - 1]] = read[order[j]] = false;
                return order;
            }
            var byKey = InOrder(i => keys[i], keyCollation);
            byKey.RemoveAll(i => !read[i]);
            var now = new byte[]?[n];
            var old = new byte[]?[n];
            var spelt = keys.ToArray();                                  // the spelling each element is taken under (SpelledAs)
            var elements = Elements(d);

            // The rows' reads in one read transaction, not one each, ended and begun again by the reads made and the work of the
            // rows read, so that what it holds stays small however many keys there are and however large their rows.
            using var reads = new ReadTransactions();
            foreach (var i in byKey)
            {
                reads.Next(sdb);
                var rows = RowsUnder(coll, tag, keys[i]);
                reads.Took(rows.Sum(WorkOf));
                RowsVisitedForTests += rows.Count;
                if (spell) spelt[i] = SpelledAs(tag, keys[i], rows, defaults);
                now[i] = ElementOf(tag, spelt[i], rows, defaults, spell);
            }
            reads.End();

            // Use the spelling selected from the source rows for both the lookup and the write.
            var ids = spelt.Select(k => (BsonValue)ElementId(tag, k, idCollation, spell)).ToArray();
            var byId = InOrder(i => ids[i], idCollation);
            byId.RemoveAll(i => !read[i]);
            // The rows are read by a seek a key: how many rows a collection holds is kept nowhere, and counting them walks its
            // index. The kept elements are read by a seek a key too, or in one pass from their start when they are no more than
            // ScansPerSeek a key (their number is the kept value's count): so the reads cost at most about two seeks a key.
            var elementsInOnePass = SweepForTests ?? kept <= (long)ScansPerSeek * byId.Count;
            if (elementsInOnePass) SweepsForTests++;

            if (!elementsInOnePass)
            {
                foreach (var i in byId) old[i] = elements.FindById(ids[i])?["Hash"].AsBinary;
                ElementsVisitedForTests += byId.Count;
            }
            else
            {
                var p = 0;
                foreach (var e in elements.FindAll())                     // in the order of their id
                {
                    if (p == byId.Count) break;
                    ElementsVisitedForTests++;
                    while (p < byId.Count && idCollation.Compare(ids[byId[p]], e["_id"]) < 0) p++;    // none kept
                    if (p < byId.Count && idCollation.Compare(ids[byId[p]], e["_id"]) == 0) { old[byId[p]] = e["Hash"].AsBinary; p++; }
                }
            }
            return (read, old, now, spelt);
        }

        /// <summary>The threads an update's products run on (each key's are independent of every other's).</summary>
        internal static int ReadThreads = Math.Clamp(Environment.ProcessorCount, 1, 8);

        /// <summary>
        /// Runs <paramref name="work"/> over <paramref name="order"/> cut into runs of consecutive items, on up to
        /// <see cref="ReadThreads"/> threads, and returns when all are done; an exception is rethrown as it was thrown.
        /// </summary>
        private static void InRuns(List<int> order, Action<List<int>> work)
        {
            if (order.Count == 0) return;
            var runs = Math.Min(ReadThreads, (order.Count + 511) / 512);
            var size = (order.Count + runs - 1) / runs;
            try
            {
                Parallel.For(0, runs, new ParallelOptions { MaxDegreeOfParallelism = runs },
                    r => work(order.GetRange(r * size, Math.Min(size, order.Count - r * size))));
            }
            catch (AggregateException ex) when (ex.InnerExceptions.Count >= 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw();
                throw;
            }
        }

        /// <summary>
        /// The products of the widened elements now and as kept of the keys read (<see cref="ReadKeys"/>), on several threads:
        /// the value is multiplied by the first and divided by the second. A key whose element is unchanged is in neither.
        /// </summary>
        private static (BigInteger Num, BigInteger Den) Products(bool[] read, byte[]?[] old, byte[]?[] now)
        {
            var order = Enumerable.Range(0, read.Length).Where(i => read[i]).ToList();
            var parts = new System.Collections.Concurrent.ConcurrentBag<(BigInteger, BigInteger)>();
            InRuns(order, run =>
            {
                var (num, den) = (BigInteger.One, BigInteger.One);
                foreach (var i in run)
                {
                    if (now[i] != null && old[i] != null && now[i]!.AsSpan().SequenceEqual(old[i])) continue;   // unchanged: nothing
                    if (now[i] != null) num = MulMod(num, Widen(now[i]!));
                    if (old[i] != null) den = MulMod(den, Widen(old[i]!));
                }
                parts.Add((num, den));
            });
            var (n, d) = (BigInteger.One, BigInteger.One);
            foreach (var (pn, pd) in parts) (n, d) = (MulMod(n, pn), MulMod(d, pd));
            return (n, d);
        }

        /// <summary>
        /// The rows, less the path fields their element leaves out (<see cref="CheckpointCommitment.PathFieldsOf"/>) as each is
        /// read, so that none of that text is held, however long a row keeps it.
        /// </summary>
        private static IEnumerable<BsonDocument> HashedRows(IEnumerable<BsonDocument> rows, string tag)
        {
            var omit = CheckpointCommitment.PathFieldsOf(tag);
            return omit == null ? rows : rows.Select(doc =>
            {
                foreach (var field in omit) doc.Remove(field);
                return doc;
            });
        }

        /// <summary>
        /// The rows of a collection grouped by its key field, read through the index on it so that only one key's rows are held at
        /// a time, whatever the number of accounts. The index takes keys that differ in case or in characters its collation
        /// ignores as one, in any order among themselves: those are read together and then told apart exactly.
        /// </summary>
        private static IEnumerable<(BsonValue Key, List<BsonDocument> Rows)> RowsByKey(LiteDatabase db, ILiteCollection<BsonDocument> coll, string tag, string natural, bool asOne, BsonDocument? defaults)
        {
            var collation = db.Collation;
            // From the fold height (asOne) the rows the collation takes as one key are one element, under the spelling the
            // update takes it under (SpelledAs), as the update and the folds read them; below it, one element an exact spelling.
            IEnumerable<(BsonValue, List<BsonDocument>)> Exactly(List<BsonDocument> alike) => asOne
                ? new[] { (SpelledAs(tag, alike[0][natural], alike, defaults), alike) }
                : alike.GroupBy(d => CheckpointCommitment.Canonical(d[natural]), StringComparer.Ordinal).Select(g => (g.First()[natural], g.ToList()));
            var alike = new List<BsonDocument>();
            foreach (var doc in HashedRows(coll.Find(Query.All(natural)), tag))
            {
                if (alike.Count > 0 && collation.Compare(alike[0][natural], doc[natural]) != 0)
                {
                    foreach (var group in Exactly(alike)) yield return group;
                    alike = new List<BsonDocument>();
                }
                alike.Add(doc);
            }
            if (alike.Count > 0) foreach (var group in Exactly(alike)) yield return group;
        }

        // ── From scratch ───────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The set's digest and element count at <paramref name="checkpoint"/> from the state now, built whole and kept nowhere:
        /// what the kept value must equal.
        /// </summary>
        public static (string Digest, long Count) FromScratch(long checkpoint) => Build(keep: null, checkpoint);

        /// <summary>Test seam: the elements built whole and kept (<see cref="Build"/>).</summary>
        internal static long ElementsKeptForTests;

        private static (string Digest, long Count) Build(LiteDatabase? keep, long checkpoint) => Build(keep, checkpoint, ElementsCollection, out _);

        /// <summary>As above, the elements kept in <paramref name="into"/>; the kept value's record written only for the kept value's own collection.</summary>
        private static (string Digest, long Count) Build(LiteDatabase? keep, long checkpoint, string into, out BigInteger value)
        {
            var asOne = checkpoint >= Globals.CheckpointFoldHeight;
            value = BigInteger.One;
            long count = 0;
            var batch = new List<BsonDocument>();
            void Flush() { if (keep != null && batch.Count > 0) { keep.GetCollection(into).InsertBulk(batch); batch.Clear(); } }
            foreach (var (tag, sourceDb, collName) in KeptSources)
            {
                var db = sourceDb() ?? throw new NodeStateFaultException($"the state database of '{tag}' is not open, so the checkpoint commitment cannot be built");
                var defaults = CheckpointCommitment.DefaultFields(tag, db);
                var coll = Source(db, collName, tag);
                IEnumerable<(BsonValue Key, List<BsonDocument> Rows)> groups;
                if (CheckpointCommitment.NaturalKeyOf(tag) is { } natural)
                    groups = RowsByKey(db, coll, tag, natural, asOne, defaults);
                else
                    groups = HashedRows(coll.FindAll(), tag).Select(d => (d["_id"], new List<BsonDocument> { d }));
                foreach (var (key, rows) in groups)
                {
                    var element = ElementOf(tag, key, rows, defaults, asOne);
                    if (element == null) continue;
                    value = MulMod(value, Widen(element));
                    count++;
                    if (keep == null) continue;
                    ElementsKeptForTests++;
                    var id = ElementId(tag, key, keep.Collation, asOne);
                    batch.Add(Element(id, element, tag, key, byPlace: asOne));
                    if (batch.Count >= 5_000) Flush();
                }
            }
            Flush();
            if (keep != null && into == ElementsCollection) Meta(keep).Upsert(MetaDoc(value, count));
            return (Digest(value), count);
        }

        // ── Kept ────────────────────────────────────────────────────────────────────────────────

        private static BsonDocument MetaDoc(BigInteger value, long count, long through = -1, string throughHash = "", bool updating = true, int? format = null) => new()
        {
            ["_id"] = 1,
            ["Format"] = format ?? FormatAt(through),
            ["Through"] = through,
            ["ThroughHash"] = throughHash,
            ["Updating"] = updating,
            ["Value"] = value.ToByteArray(isUnsigned: true, isBigEndian: false),
            ["Count"] = count,
        };

        /// <summary>The hash of the block stored at a height, the index on the height made sure of once a store (see Source).</summary>
        private static string BlockHashAt(long height)
        {
            EnsureBlockIndex();
            return BlockchainData.GetBlockHashByHeight(height) ?? "";
        }

        private static void EnsureBlockIndex()
        {
            if (DbContext.DB is not { } db) return;
            var done = IndexedSources.GetOrCreateValue(db);
            lock (done)
            {
                if (!done.Contains(DbContext.RSRV_BLOCKS)) { db.GetCollection<Models.Block>(DbContext.RSRV_BLOCKS).EnsureIndex(x => x.Height); done.Add(DbContext.RSRV_BLOCKS); }
            }
        }

        /// <summary>Why the kept value cannot be brought to <paramref name="checkpoint"/> from where it is, or null.</summary>
        private static string? NotUsable(BsonDocument? meta, long checkpoint)
        {
            if (meta == null) return "none is kept";
            if (meta["Format"].AsInt32 != FormatAt(checkpoint)) return "it is of another format";
            if (meta["Updating"].AsBoolean) return "an update of it did not finish";
            var through = meta["Through"].AsInt64;
            if (through < 0 || through > checkpoint) return $"it was brought to block {through}";
            if (meta["ThroughHash"].AsString != BlockHashAt(through)) return $"block {through} it was brought to is no longer on the chain";
            // Below the fold height the whole build takes keys apart by their exact spelling and the update takes them as the
            // collation does: the first checkpoint from it is built whole on every node, so that every kept value is of one rule.
            if (through < Globals.CheckpointFoldHeight && checkpoint >= Globals.CheckpointFoldHeight) return $"the folds start at block {Globals.CheckpointFoldHeight}";
            return null;
        }

        /// <summary>As the one below, the elements read again from the beginning of their order.</summary>
        public static (string Digest, long Count) BringTo(long checkpoint, LiteDatabase? db = null) => BringTo(checkpoint, db, null, out _);

        /// <summary>
        /// The set's digest and element count at <paramref name="checkpoint"/> (the state through it, as the next block starts),
        /// the kept value brought to it, or built whole when it cannot be. Throws when the state cannot be read: the block's
        /// application then fails, as for any consensus state.
        /// </summary>
        /// <param name="readAgainAfter">Where the checkpoint before stopped reading the kept elements again (<see cref="ReadAgain"/>); null for the beginning.</param>
        /// <param name="readAgainTo">Where this one stopped; null below <see cref="Globals.CheckpointFoldHeight"/>.</param>
        public static (string Digest, long Count) BringTo(long checkpoint, LiteDatabase? db, byte[]? readAgainAfter, out byte[]? readAgainTo)
        {
            readAgainTo = null;
            var d = db ?? BtcAttestStore.Db ?? throw new NodeStateFaultException("the attestation database is not open");
            var own = d.Collation;                                              // the set hash's own store's, asked once
            var meta = Meta(d).FindById(1);
            var why = _rebuildNext ? "the state was taken back since it was kept" : NotUsable(meta, checkpoint);
            // The first checkpoint from the fold height takes the value prepared for it, when it can be shown current, and brings it
            // to the checkpoint as any kept value: only what was written since it was last brought along is read.
            if (why != null && TakePrepared(d, checkpoint))
            {
                // Built whole after the stores were opened and after every taking back since (each one that could not be told to it
                // stops it being taken), as the whole build below would be.
                why = null;
                _rebuildNext = false;
                meta = Meta(d).FindById(1);
            }
            if (why != null)
            {
                if (meta != null || checkpoint > Globals.CommitmentAccumulatorHeight)
                    LogUtility.Log($"[CheckpointAccumulator] Building the state's set hash whole at checkpoint {checkpoint}: {why}.", "CheckpointAccumulator");
                BuiltWholeForTests++;
                WipeFor(d, checkpoint);
                Build(keep: d, checkpoint);
                // The elements an update would read again are read here too, only for where that stops: the next checkpoint goes on
                // from the same place on every node, whether this one built the value or brought it along.
                if (checkpoint >= Globals.CheckpointFoldHeight)
                {
                    using var reads = new ReadTransactions();
                    readAgainTo = ReadAgain(d, readAgainAfter, reads, (tag, coll, key, _) => RowsUnder(coll, tag, key));
                    reads.End();
                }
                _rebuildNext = false;
                meta = Meta(d).FindById(1)!;
                return Finish(d, meta, BigInteger.One, BigInteger.One, checkpoint);
            }

            SettleFolds(d, meta!);
            var through = meta!["Through"].AsInt64;
            var keptThrough = through;                                       // the value's own checkpoint, before the folds
            meta["Updating"] = true;
            Meta(d).Upsert(meta);
            var num = BigInteger.One;
            var den = BigInteger.One;
            var count = meta["Count"].AsInt64;
            var elements = Elements(d);
            // Written in transactions of WritesPerCommit: a stop between them leaves the value marked as updating, so it is built
            // whole at the next checkpoint, as before.
            var inTransaction = d.BeginTrans();
            var writes = 0;
            // The writes of keys read in one pass, held until the batch ends or a key is read on its own: no other key's read
            // can see them (ReadKeys leaves every key that shares a collation class with another to the reads a key).
            var updates = new List<BsonDocument>();
            var inserts = new List<BsonDocument>();
            void Flush()
            {
                if (updates.Count > 0)
                {
                    if (elements.Update(updates) != updates.Count)
                        throw new NodeStateFaultException($"a kept element read for checkpoint {checkpoint}'s commitment was gone when it was written");
                    updates.Clear();
                }
                if (inserts.Count > 0) { elements.Insert(inserts); inserts.Clear(); }
            }
            void Wrote()
            {
                if (++writes % WritesPerCommit != 0) return;
                Flush();
                if (!inTransaction) return;
                d.Commit();
                inTransaction = d.BeginTrans();
            }

            // spell: a row's key from the fold height, its element taken under the spelling SpelledAs gives.
            IReadOnlyList<BsonDocument> Refresh(string tag, ILiteCollection<BsonDocument> coll, BsonValue key, BsonDocument? defaults, bool healing, bool spell = false)
            {
                KeyReadStepForTests?.Invoke();
                Flush();
                var rows = RowsUnder(coll, tag, key);
                var spelt = spell ? SpelledAs(tag, key, rows, defaults) : key;
                var id = ElementId(tag, spelt, own, spell);
                var kept = elements.FindById(id);
                Apply(tag, spelt, id, kept?["Hash"].AsBinary, ElementOf(tag, spelt, rows, defaults, spell), healing);
                return rows;
            }

            // A key's element as kept and as it is now, taken into the value and the kept elements.
            // held: read by ReadKeys, whose products (Products) are taken into the value apart; its write waits for the batch.
            void Apply(string tag, BsonValue key, string id, byte[]? old, byte[]? now, bool healing, bool held = false)
            {
                KeysReadForTests++;
                if (old != null && now != null && old.AsSpan().SequenceEqual(now)) return;
                if (old == null && now == null) return;
                if (healing)
                    ErrorLogUtility.LogError($"Checkpoint {checkpoint}: the {tag} row(s) under {CheckpointCommitment.Canonical(key)} changed without a write height; taken in now.", "CheckpointAccumulator.BringTo()");
                if (old != null) { if (!held) den = MulMod(den, Widen(old)); count--; }
                if (now != null)
                {
                    if (!held) num = MulMod(num, Widen(now));
                    count++;
                    var element = Element(id, now, tag, key, byPlace: checkpoint >= Globals.CheckpointFoldHeight);
                    if (!held) elements.Upsert(element);
                    else (old != null ? updates : inserts).Add(element);  // a kept one under the collation's id, or none: as Upsert would

                }
                else DeleteElement(elements, id);
                Wrote();
            }

            try
            {
                // The folds made through the epoch's blocks wrote the kept elements already: the value is that of the block (and
                // the part of the next) they were folded to, and the rest of this update is the one it was from there (see FoldTo).
                var lastFold = LastFold(d);
                var regions = RegionsOf(lastFold, through);
                if (lastFold is { } fold)
                {
                    num = new BigInteger(fold["Num"].AsBinary, isUnsigned: true, isBigEndian: false);
                    den = new BigInteger(fold["Den"].AsBinary, isUnsigned: true, isBigEndian: false);
                    count += fold["Delta"].AsInt64;
                    through = fold["To"].AsInt64;
                    FoldsTakenInForTests++;
                }

                var sources = KeptSources.ToDictionary(s => s.Tag, s => s, StringComparer.Ordinal);
                // Only a source with later entries needs this lookup. Use the same comparison as its
                // index: a listed row refreshes the entire group, including other spellings of its key.
                var listedKeys = new Dictionary<string, Lazy<SortedSet<BsonValue>>>(StringComparer.Ordinal);

                foreach (var (tag, sourceDb, collName) in sources.Values)
                {
                    var sdb = sourceDb() ?? throw new NodeStateFaultException($"the state database of '{tag}' is not open, so checkpoint {checkpoint}'s commitment cannot be computed");
                    var coll = Source(sdb, collName, tag);
                    var defaults = CheckpointCommitment.DefaultFields(tag, sdb);
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    // From the fold height in the folds' order (by write height, then id), the rows the folds left (between and
                    // after their runs); below it by write height, as before.
                    // From the fold height also the rows with an id too long for the folds' order, which no fold takes: those
                    // written since the value's checkpoint.
                    var listed = checkpoint >= Globals.CheckpointFoldHeight
                        ? Unfolded(coll, OrderOf(tag), KeptSources.Select(x => x.Tag).ToList().IndexOf(tag), regions, sdb.Collation)
                            .Concat(OrderOf(tag).Text == FoldOrderOfText ? coll.Find(LongIdsWritten(keptThrough)) : Enumerable.Empty<BsonDocument>())
                        : coll.Find(WrittenAbove(through));
                    // From the fold height keep every spelling for the later entries. When the source's index
                    // groups several of them together, one refresh reads all their rows and chooses the spelling.
                    // Below the height each exact spelling is taken once at its first row, as before.
                    var folding = checkpoint >= Globals.CheckpointFoldHeight;
                    var keys = listed.Select(doc => { RowsListedForTests++; return KeyOf(doc, tag); }).ToList() // the keys, not the rows
                        .Where(key => folding || seen.Add(CheckpointCommitment.Canonical(key))).ToList();
                    if (folding && keys.Count > 0)
                        listedKeys[tag] = new Lazy<SortedSet<BsonValue>>(() =>
                            new SortedSet<BsonValue>(keys, Comparer<BsonValue>.Create(sdb.Collation.Compare)));
                    var (read, olds, nows, spelt) = ReadKeys(d, sdb, coll, tag, keys, defaults, count, spell: folding);
                    var (pn, pd) = Products(read, olds, nows);
                    SortedSet<BsonValue>? refreshed = null;
                    (num, den) = (MulMod(num, pn), MulMod(den, pd));
                    for (var i = 0; i < keys.Count; i++)
                    {
                        if (read[i])
                        {
                            KeyReadStepForTests?.Invoke();
                            Apply(tag, spelt[i], ElementId(tag, spelt[i], own, folding), olds[i], nows[i], healing: false, held: true);
                        }
                        else
                        {
                            if (folding)
                            {
                                refreshed ??= new SortedSet<BsonValue>(Comparer<BsonValue>.Create(sdb.Collation.Compare));
                                if (!refreshed.Add(keys[i])) continue;
                            }
                            KeysReadAloneForTests++;
                            Refresh(tag, coll, keys[i], defaults, healing: false, spell: folding);
                        }
                    }
                }

                Flush();
                // From the fold height every key's element is taken under one spelling (SpelledAs), these reads' too.
                var spelling = checkpoint >= Globals.CheckpointFoldHeight;
                // The large rows the folds passed (LaterCollection), each entry marked for the next epoch (Idle) or dropped:
                // - one whose key the checkpoint took in from the rows the folds left (written in its own block, or after the
                //   folds' last run) is dropped: its rows were read there, and when next met its row is read again and passed
                //   again if still large;
                // - a Pending one's key is taken in, once a key, and the entry kept only while its row is still large;
                // - one Folded this epoch is kept: its row was large when folded, and any write since was met by a fold (which
                //   makes it Pending) or is among the rows left (above).
                var laterRows = Later(d);
                using var reads = new ReadTransactions();                    // of the rows' stores: from here every key is read on its own
                // Of each key taken in, only which of its rows are still large is kept, not the rows: one key's rows at a time.
                var takenLater = new Dictionary<string, SortedDictionary<BsonValue, HashSet<string>>>(StringComparer.Ordinal);
                foreach (var e in laterRows.Find(BsonExpression.Create("State > @0", LaterState.Idle)).OrderBy(e => e["_id"].AsString, StringComparer.Ordinal).ToList())
                {
                    if (!sources.TryGetValue(e["Tag"].AsString, out var ls) || ls.Db() is not { } ldb) continue;
                    var pending = e["State"].AsInt32 is LaterState.Pending or LaterState.PendingAgain;
                    bool keep;
                    if (listedKeys.TryGetValue(ls.Tag, out var listed) && listed.Value.Contains(e["Key"])) keep = false;
                    else if (!pending) keep = true;
                    else
                    {
                        // Every spelling in the source index's group reads the same rows and chooses the same element.
                        if (!takenLater.TryGetValue(ls.Tag, out var byKey))
                            takenLater[ls.Tag] = byKey = new SortedDictionary<BsonValue, HashSet<string>>(Comparer<BsonValue>.Create(ldb.Collation.Compare));
                        if (!byKey.TryGetValue(e["Key"], out var stillLarge))
                        {
                            LaterTakenInForTests++;
                            reads.Next(ldb);
                            var rowsNow = Refresh(ls.Tag, Source(ldb, ls.Coll, ls.Tag), e["Key"], CheckpointCommitment.DefaultFields(ls.Tag, ldb), healing: false, spell: spelling);
                            LaterRowsReadForTests += rowsNow.Count;
                            reads.Took(rowsNow.Sum(WorkOf));
                            byKey[e["Key"]] = stillLarge = LargeIds(rowsNow);
                        }
                        keep = stillLarge.Contains(CheckpointCommitment.Canonical(e["RowId"]));
                    }
                    if (!keep) laterRows.Delete(e["_id"]);
                    else { e["State"] = LaterState.Idle; e.Remove("Since"); laterRows.Update(Queued(e)); }
                    Wrote();
                }
                // The keys whose rows were removed (a contract's), each checked against the state now.
                var removed = Removed(d);
                foreach (var r in removed.FindAll().ToList())
                {
                    if (sources.TryGetValue(r["Tag"].AsString, out var s) && s.Db() is { } sdb)
                    {
                        reads.Next(sdb);
                        var rowsNow = Refresh(s.Tag, Source(sdb, s.Coll, s.Tag), r["Key"], CheckpointCommitment.DefaultFields(s.Tag, sdb), healing: false, spell: spelling);
                        // Its later entries whose row went with it are dropped, so the entries stay as many as the large rows there are.
                        foreach (var e in laterRows.Find(BsonExpression.Create("Key = @0", r["Key"])).ToList())
                            if (e["Tag"].AsString == s.Tag && !StillLarge(rowsNow, e)) laterRows.Delete(e["_id"]);
                    }
                    removed.Delete(r["_id"]);
                    Wrote();
                }

                // Some of the kept elements read again against the state: a row changed or removed without a write height is taken
                // in on every node at the checkpoint that reads it.
                if (checkpoint >= Globals.CheckpointFoldHeight)
                    readAgainTo = ReadAgain(d, readAgainAfter, reads, (tag, coll, key, defaults) => Refresh(tag, coll, key, defaults, healing: true, spell: true));
                else
                {
                    var bucket = (int)((checkpoint / Math.Max(1, Globals.FinalityEpochBlocks)) % Buckets);
                    foreach (var e in elements.Find(DbQuery.EQ("Bucket", bucket)).ToList())
                    {
                        if (!sources.TryGetValue(e["Tag"].AsString, out var s) || s.Db() is not { } sdb) continue;
                        reads.Next(sdb);
                        reads.Took(Refresh(s.Tag, Source(sdb, s.Coll, s.Tag), e["Key"], CheckpointCommitment.DefaultFields(s.Tag, sdb), healing: true, spell: spelling).Sum(WorkOf));
                    }
                }
                Flush();
                reads.End();
                if (inTransaction) d.Commit();
            }
            catch
            {
                if (inTransaction) d.Rollback();
                throw;
            }

            meta["Count"] = count;
            // The epoch's folds are now of an older kept value: deleted a part at a time by the folds that follow.
            var result = Finish(d, meta, num, den, checkpoint);
            Meta(d).Delete(3);
            return result;
        }

        // ── Read again ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// From <see cref="Globals.CheckpointFoldHeight"/>, the part of the kept elements a checkpoint reads again against the state,
        /// each by <paramref name="read"/> (which gives the rows under its key): those after place <paramref name="after"/>, in the
        /// order of their places (<see cref="PlaceOf"/>), from the end on from the beginning, and none twice, until their rows come
        /// to <see cref="ReadAgainBudget"/>. Returns the place it stopped at, which the checkpoint's row keeps
        /// (<see cref="CheckpointCommitmentRow.ReadAgainTo"/>) and the next checkpoint goes on from, so every element is read again
        /// once a round, and a checkpoint's work does not grow with the number of keys, nor with how many of them share anything.
        /// <para>The place is the same on every node: it goes by the elements there are and by the work of what they hash
        /// (<see cref="HashedWork"/>), not by what else a row holds, which can differ between nodes on one chain. An element whose
        /// rows are gone (removed without a note), which a node that built the value whole does not have, is passed over: it does
        /// not count towards the place, only towards a budget of its own as large.</para>
        /// </summary>
        private static byte[]? ReadAgain(LiteDatabase d, byte[]? after, ReadTransactions reads, Func<string, ILiteCollection<BsonDocument>, BsonValue, BsonDocument?, IReadOnlyList<BsonDocument>> read)
        {
            var sources = KeptSources.ToDictionary(s => s.Tag, s =>
            {
                var sdb = s.Db() ?? throw new NodeStateFaultException($"the state database of '{s.Tag}' is not open, so its elements cannot be read again");
                return (Db: sdb, Coll: Source(sdb, s.Coll, s.Tag), Defaults: CheckpointCommitment.DefaultFields(s.Tag, sdb));
            }, StringComparer.Ordinal);
            var to = after;
            long left = ReadAgainBudget, leftForGone = ReadAgainBudget;
            using var elements = InPlaceOrder(Elements(d), after).GetEnumerator();
            while (left > 0 && leftForGone > 0 && elements.MoveNext())
            {
                var (tag, key) = (elements.Current["Tag"].AsString, elements.Current["Key"]);
                var source = sources[tag];
                ReadAgainStepForTests?.Invoke(tag, key);
                reads.Next(source.Db);
                var rows = read(tag, source.Coll, key, source.Defaults);
                reads.Took(rows.Sum(WorkOf));
                var work = HashedWork(tag, rows, source.Defaults);
                if (work == 0) { leftForGone -= RowUnit; continue; }
                left -= work;
                to = elements.Current["Place"].AsBinary;
            }
            return to;
        }

        /// <summary>
        /// The kept elements after place <paramref name="after"/> to the last, then from the first through that place itself, read
        /// through the index on their places a page at a time, each read ended before its elements are given (they may be written).
        /// </summary>
        private static IEnumerable<BsonDocument> InPlaceOrder(ILiteCollection<BsonDocument> elements, byte[]? after)
        {
            const int size = 256;
            foreach (var round in after == null ? new[] { 1 } : new[] { 0, 1 })
            {
                var last = round == 0 ? after! : Array.Empty<byte>();
                List<BsonDocument> page;
                do
                {
                    page = elements.Query().Where(DbQuery.GT("Place", last)).OrderBy("Place").Limit(size).ToList();
                    foreach (var element in page)
                    {
                        last = element["Place"].AsBinary;
                        if (round == 1 && after != null && last.AsSpan().SequenceCompareTo(after) > 0) yield break;    // read above
                        yield return element;
                    }
                }
                while (page.Count == size);
            }
        }

        /// <summary>
        /// The work of the rows under a key as their element hashes them (<see cref="ElementOf"/>, <see cref="WorkOf"/>): of rows that
        /// hash alike it is alike. A row's path fields, its write height, a field left at its class's own value (which a row
        /// written before the field existed lacks) and an account row that holds nothing are not in it. 0 when nothing is hashed.
        /// </summary>
        private static long HashedWork(string tag, IReadOnlyList<BsonDocument> rows, BsonDocument? defaults)
        {
            var dropId = CheckpointCommitment.NaturalKeyOf(tag) != null;
            var omit = CheckpointCommitment.PathFieldsOf(tag);
            return rows.Where(row => tag != "astate" || defaults == null || !CheckpointCommitment.HoldsNothing(row, defaults))
                .Sum(row => WorkOf(CheckpointCommitment.HashedPart(row, dropId, defaults, omit)));
        }

        // ── Folded through the epoch ─────────────────────────────────────────────────────────────

        /// <summary>The folds made from the kept value as it is now (its checkpoint and block), earliest first.</summary>
        private static List<BsonDocument> CurrentFolds(LiteDatabase d, BsonDocument meta) => Folds(d).FindAll()
            .Where(f => f["Base"].AsInt64 == meta["Through"].AsInt64 && f["BaseHash"].AsString == meta["ThroughHash"].AsString)
            .OrderBy(f => f["_id"].AsInt32).ToList();

        private static BsonDocument? LastFold(LiteDatabase d) =>
            Meta(d).FindById(1) is { } meta ? CurrentFolds(d, meta).LastOrDefault() : null;

        /// <summary>Where a fold stopped inside a height (the last set of keys it took there), or null when it took its height whole.</summary>
        private static (long Height, string Tag, BsonValue Key)? PartialOf(BsonDocument fold) =>
            fold["PartialHeight"].AsInt64 < 0 ? null : (fold["PartialHeight"].AsInt64, fold["PartialTag"].AsString, fold["PartialKey"]);

        /// <summary>
        /// A run of folded rows in the folds' order: from the start of block <paramref name="From"/> through block
        /// <paramref name="To"/>, and the part of the next one through <paramref name="Partial"/> when the run stopped inside it.
        /// </summary>
        private sealed record Region(long From, long To, (long Height, string Tag, BsonValue Key)? Partial);

        /// <summary>
        /// The runs a fold left folded, earliest first: the first from the kept value's block (its record's To and Partial
        /// fields), then those its Regions field holds. None folded yet: one empty run from the kept value's block.
        /// </summary>
        private static List<Region> RegionsOf(BsonDocument? fold, long through)
        {
            var regions = new List<Region> { new(through + 1, fold?["To"].AsInt64 ?? through, fold == null ? null : PartialOf(fold)) };
            if (fold != null && fold.TryGetValue("Regions", out var later) && later.IsArray)
                regions.AddRange(later.AsArray.Select(r => new Region(r["From"].AsInt64, r["To"].AsInt64, PartialOf(r.AsDocument))));
            return regions;
        }

        private static string Signature(List<Region> regions) => string.Join(";", regions.Select(r =>
            $"{r.From},{r.To},{r.Partial?.Height},{r.Partial?.Tag},{(r.Partial is { } p ? CheckpointCommitment.Canonical(p.Key) : "")}"));

        /// <summary>
        /// A collection's rows not yet folded, in the folds' order: after each run's cursor (<see cref="StartOf"/>), up to the
        /// start of the next run, and after the last one all of them. Each read is ended before the next begins.
        /// </summary>
        private static IEnumerable<BsonDocument> Unfolded(ILiteCollection<BsonDocument> coll, (string Text, BsonExpression Expression) order, int source, List<Region> regions, Collation collation)
        {
            for (var r = 0; r < regions.Count; r++)
            {
                if (r + 1 == regions.Count && order.Text == FoldOrder)
                {
                    foreach (var doc in coll.Find(StartOf(order, source, regions[r].Partial, regions[r].To))) yield return doc;
                    break;
                }
                var (from, after) = StartPlaceOf(source, regions[r].Partial, regions[r].To);
                var first = true;
                // After the last run, for text ids, up to the places of rows with ids too long for one (read apart).
                var rows = r + 1 == regions.Count ? coll.Find(BsonExpression.Create(order.Text + " BETWEEN @0 AND @1", from, AbovePlaces))
                    : coll.Find(Within(order, from, regions[r + 1].From));
                foreach (var doc in rows)
                {
                    if (first && after && IsAt(order, doc, from, collation)) { first = false; continue; }
                    first = false;
                    yield return doc;
                }
                if (r + 1 == regions.Count) break;
            }
        }

        /// <summary>
        /// Where a collection's rows not yet folded start, in the folds' order: after the row a fold stopped at, in the collection it
        /// stopped in; from the next height in the collections before it; from that height in those after; and from the height
        /// after <paramref name="through"/> when no fold stopped inside a height.
        /// </summary>
        private static BsonExpression StartOf((string Text, BsonExpression Expression) order, int source, (long Height, string Tag, BsonValue Key)? partial, long through)
        {
            var (place, after) = StartPlaceOf(source, partial, through);
            return BsonExpression.Create(order.Text + (after ? " > @0" : " >= @0"), place);
        }

        private static (string Place, bool After) StartPlaceOf(int source, (long Height, string Tag, BsonValue Key)? partial, long through)
        {
            if (partial is not { } p) return (HeightPlace(through + 1), false);
            var theirs = KeptSources.Select(x => x.Tag).ToList().IndexOf(p.Tag);
            return source < theirs ? (HeightPlace(p.Height + 1), false)
                : source == theirs ? (p.Key.AsString, true)
                : (HeightPlace(p.Height), false);
        }

        /// <summary>
        /// A collection's rows from a place up to the start of block <paramref name="below"/>, read through the folds' index
        /// between the two, so that no row past the end is read. The range takes the place itself too: a read that goes on after
        /// a place skips the row there (<see cref="IsAt"/>).
        /// </summary>
        private static BsonExpression Within((string Text, BsonExpression Expression) order, string place, long below) =>
            BsonExpression.Create(order.Text + " BETWEEN @0 AND @1", place, HeightPlace(below));

        private static bool IsAt((string Text, BsonExpression Expression) order, BsonDocument row, string place, Collation collation) =>
            collation.Compare(order.Expression.ExecuteScalar(row), (BsonValue)place) == 0;

        /// <summary>Test seam: the entries of earlier epochs' folds deleted.</summary>
        internal static long StaleEntriesDeletedForTests;

        /// <summary>
        /// The folds of an earlier epoch, which its checkpoint took in, and the elements they kept, are deleted a part at a time,
        /// oldest first, so that the checkpoint's block does not walk them. A fold deletes what is left of them shared evenly
        /// among the folds left before the next checkpoint's block, one of them kept to spare, and at most twice the fold
        /// budget's entries in small rows (<see cref="FoldEntries"/>); that most when what is left is not counted (folds kept
        /// before folds counted their entries). Each fold makes at most twice that many entries (a small row's work makes at
        /// most one, but a later key folded with budget to spare makes two: its element and its entry in the set), so the
        /// deletions keep up: what is left of an epoch's is gone within the next epoch, and a busy epoch's costs each fold of
        /// the next a share (an entry about 13 µs, a small row's fold about 0.3 ms). The folds stay until their entries are
        /// gone; none of them is read again (they were made from another kept value).
        /// </summary>
        private static void DeleteStaleFolds(LiteDatabase d, long height, long through, string throughHash)
        {
            var stale = Folds(d).FindAll().Where(f => f["Base"].AsInt64 != through || f["BaseHash"].AsString != throughHash)
                .OrderBy(f => f["_id"].AsInt32).ToList();
            if (stale.Count == 0) return;
            var undo = UndoEntries(d);
            var epoch = Math.Max(1L, Globals.FinalityEpochBlocks);
            // This fold (to block height) and the rest before the next checkpoint's, the one to its block before kept to spare.
            var foldsLeft = Math.Max(1L, (height + epoch - 1) / epoch * epoch - height - 1);
            var counted = stale.All(f => f.TryGetValue("Entries", out var n) && n.IsInt64);
            var left = counted ? (int)Math.Clamp((stale.Sum(f => f["Entries"].AsInt64) + foldsLeft - 1) / foldsLeft, 1, 2L * FoldEntries) : 2 * FoldEntries;
            var began = d.BeginTrans();
            try
            {
                foreach (var fold in stale)
                {
                    var seq = fold["_id"].AsInt32;
                    var asked = left;
                    var entries = undo.Find(BsonExpression.Create("Fold = @0", seq), limit: asked).Select(e => e["_id"]).ToList();
                    foreach (var id in entries) undo.Delete(id);
                    StaleEntriesDeletedForTests += entries.Count;
                    left -= entries.Count;
                    if (entries.Count < asked || !undo.Exists(BsonExpression.Create("Fold = @0", seq))) Folds(d).Delete(seq);   // its entries all gone
                    else if (counted) { fold["Entries"] = Math.Max(0L, fold["Entries"].AsInt64 - entries.Count); Folds(d).Update(fold); }
                    if (left <= 0) break;
                }
                if (began) d.Commit();
            }
            catch
            {
                if (began) d.Rollback();
                throw;
            }
        }

        /// <summary>Test seams: the folds taken back; a step a kept element put back.</summary>
        internal static long FoldsTakenBackForTests;
        internal static Action? UndoStepForTests;
        /// <summary>Test seam: the taking-back entries read to put back folds' elements.</summary>
        internal static long UndoEntriesReadForTests;

        /// <summary>The block (and the part of the next) the last fold stands at, for tests: null when there is none.</summary>
        internal static (long To, string ToHash, long PartialHeight)? FoldedToForTests()
        {
            var fold = BtcAttestStore.Db is { } d ? LastFold(d) : null;
            return fold == null ? null : (fold["To"].AsInt64, fold["ToHash"].AsString, fold["PartialHeight"].AsInt64);
        }

        /// <summary>The runs the last fold left folded, for tests (<see cref="RegionsOf"/>): from, to, and the height it stopped inside, or -1.</summary>
        internal static List<(long From, long To, long PartialHeight)> FoldedRunsForTests()
        {
            if (BtcAttestStore.Db is not { } d || Meta(d).FindById(1) is not { } meta) return new();
            return RegionsOf(LastFold(d), meta["Through"].AsInt64).Select(r => (r.From, r.To, r.Partial?.Height ?? -1L)).ToList();
        }

        /// <summary>
        /// Brings the epoch's folds in line with the chain and the state before they are used or added to. Folds made from
        /// another kept value (a checkpoint took their elements in and stopped before it dropped them) are dropped. Of the others,
        /// the earliest ones made at the start of a block still on the chain and not above the height the state was taken back to
        /// (StateTakenBackTo) are kept; the later ones are taken back, latest first, each kept element it wrote put back as it
        /// was. The taking back is marked before it starts and its writes go in transactions of WritesPerCommit that drop the
        /// entries they put back, so one that stops is finished the next time.
        /// </summary>
        private static bool SettleFolds(LiteDatabase d, BsonDocument meta, long limit = long.MaxValue)
        {
            var folds = CurrentFolds(d, meta);
            var marker = Meta(d).FindById(3);
            if (folds.Count == 0) { if (marker != null) Meta(d).Delete(3); return true; }
            int keep;
            // A fold stands when the block whose start made it was not taken back, and is still on the chain: it read rows
            // only blocks below that one wrote. (Its own heights are not enough: a fold that stopped inside a height runs
            // again at later blocks' starts, after their writes, which a rollback can put back into that height.)
            // From the latest back: when one stands, every fold before it does (its block is below on the same chain), so
            // a fold that stands is looked up once.
            var undoTo = marker?["UndoTo"].AsInt64 ?? long.MaxValue;
            keep = 0;
            for (var i = folds.Count - 1; i >= 0; i--)
            {
                var f = folds[i];
                if (f["At"].AsInt64 <= undoTo && f["AtHash"].AsString == BlockHashAt(f["At"].AsInt64)) { keep = f["_id"].AsInt32; break; }
            }
            // A taking back under way goes on at least as far as it set out to (its folds above Keep are partly put back).
            if (marker != null && marker["Undoing"].AsBoolean) keep = Math.Min(keep, marker["Keep"].AsInt32);
            if (keep == folds[^1]["_id"].AsInt32) { if (marker != null) Meta(d).Delete(3); return true; }
            Meta(d).Upsert(new BsonDocument { ["_id"] = 3, ["Undoing"] = true, ["Keep"] = keep, ["UndoTo"] = undoTo });

            var elements = Elements(d);
            var undo = UndoEntries(d);
            foreach (var f in folds.Where(f => f["_id"].AsInt32 > keep).Reverse())
            {
                var seq = f["_id"].AsInt32;
                // Latest written first: two keys the collation takes as one share an element, and the earlier entry holds what
                // was there before both. The fold's entries are read once, then put back a transaction's worth at a time.
                var entries = undo.Find(BsonExpression.Create("Fold = @0", seq)).OrderByDescending(e => e["N"].AsInt32).ToList();
                UndoEntriesReadForTests += entries.Count;
                var next = 0;
                while (true)
                {
                    if (limit <= 0) return false;                             // the rest at the next block's start
                    var batch = entries.Skip(next).Take((int)Math.Min(WritesPerCommit, limit)).ToList();
                    next += batch.Count;
                    limit -= batch.Count;
                    var began = d.BeginTrans();
                    try
                    {
                        foreach (var e in batch)
                        {
                            UndoStepForTests?.Invoke();
                            // An entry of the later rows (Coll), or a kept element.
                            var into = e.TryGetValue("Coll", out var c) && c.IsString && c.AsString == LaterCollection ? Later(d) : elements;
                            if (e["Old"].IsNull) into.Delete(e["Id"]);
                            else into.Upsert(e["Old"].AsDocument);
                            undo.Delete(e["_id"]);
                        }
                        var done = next >= entries.Count;
                        if (done) Folds(d).Delete(seq);
                        if (began) d.Commit();
                        if (done) break;
                    }
                    catch
                    {
                        if (began) d.Rollback();
                        throw;
                    }
                }
                FoldsTakenBackForTests++;
            }
            Meta(d).Delete(3);
            return true;
        }

        /// <summary>
        /// Many single reads of stores in one read transaction a store: a read that opens its own
        /// costs about twice as much. A transaction keeps the pages it read, and its store's log from being moved into its file,
        /// until it ends. So all are ended after <see cref="SeeksPerReadTransaction"/> reads, or as many small rows' work read
        /// (<see cref="Took"/>), of all stores together: none stays open while only another store is read. A store already in a
        /// transaction of this thread is read in that one, so with what that one wrote.
        /// </summary>
        internal sealed class ReadTransactions : IDisposable
        {
            private readonly Dictionary<ILiteDatabase, bool> _begun = new();
            private long _reads;
            /// <summary>Test seam: the read transactions ended.</summary>
            internal static long EndedForTests;

            /// <summary>Before each read of a store, with no read before it still going on.</summary>
            public void Next(ILiteDatabase db)
            {
                if (_reads >= SeeksPerReadTransaction) End();
                _reads++;
                if (!_begun.ContainsKey(db)) _begun[db] = db.BeginTrans();
            }

            /// <summary>After rows of this work were read whole (<see cref="WorkOf"/>): counted as the small rows they are worth.</summary>
            public void Took(long work) => _reads += work / RowUnit;

            /// <summary>Ends every one, also when one of them fails to; the first failure is thrown then.</summary>
            public void End()
            {
                var open = _begun.Where(x => x.Value).Select(x => x.Key).ToList();
                EndedForTests += open.Count;
                _begun.Clear();
                _reads = 0;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo? first = null;
                foreach (var db in open)
                    try { db.Rollback(); }
                    catch (Exception ex) { first ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
                first?.Throw();
            }

            /// <summary>On the way out of a failure: what fails here is logged, so that the failure itself goes on. Work that did not fail calls <see cref="End"/>.</summary>
            public void Dispose()
            {
                try { End(); }
                catch (Exception ex) { ErrorLogUtility.LogError($"A read of the state could not be ended: {ex.Message}", "CheckpointAccumulator.ReadTransactions"); }
            }
        }

        /// <summary>
        /// At the start of the block after <paramref name="height"/>, when that is not a checkpoint: the keys written since the
        /// last fold are folded into the set hash, so that the checkpoint has only what the folds left to read. Each key's element
        /// now is written to the kept elements at once, the element it replaces kept beside it (<see cref="UndoCollection"/>), and
        /// the products of the elements folded in and out and the change in their number go into the fold's record (one a block,
        /// <see cref="FoldsCollection"/>), from the previous fold's. A key folded twice divides out the element it folded in before
        /// and multiplies in its new one, so the products are those of its element at the checkpoint before and its last one: the
        /// value at the checkpoint is the one the checkpoint's update alone gives (the value is a product modulo a prime, in any
        /// order). Each fold is one transaction of the store, so a stop leaves the one before.
        /// <para>When all rows of the changed keys (including unchanged siblings) fit <see cref="FoldBudget"/> by
        /// <see cref="WorkOf"/>, the block adds nothing to what is left to the
        /// checkpoint when the fold at the next block's start is made (a start that only takes folds back makes none, nor does one
        /// that fails; the block is then behind): it folds all the block's rows, whatever they are and whatever is behind. Rows and
        /// waiting keys (Pending, below) that are behind get the greater of the remaining budget and a quarter of the budget.
        /// This clears older work even when the blocks that follow it use the whole budget. A
        /// block over the budget may leave rows and waiting keys for the next folds or the checkpoint.</para>
        /// <para>A fold takes rows in the folds' order (by write height, then collection (<see cref="FoldRank"/>), then id) within
        /// each run of rows, those of the block before first. When that block does not fit and rows are left behind, it has three
        /// quarters of the budget and the rows behind the rest, so a large backlog does not hold back the rows written after it.
        /// What is folded is then several runs, each from the start of a height to where its folds stopped, possibly inside a
        /// height (<see cref="RegionsOf"/>); the next folds go on from each, a run whose gap is all folded is joined to the next,
        /// and the checkpoint reads only the gaps and what follows the last run. Keys the collation takes as one may so be taken
        /// out of that order: their element is taken under one spelling, whichever row's key is taken (<see cref="SpelledAs"/>).
        /// What is read to choose is about the budget's work, row by row, and the next row of each collection.</para>
        /// <para>A row sharing a key, one larger than <see cref="LargeRowWork"/>, or one whose key was folded this epoch and weighed more than
        /// <see cref="FoldWhereMetWork"/>, is passed where a run meets it, for less than its work, so such rows written again
        /// in every block do not use up the budget of the small rows beside them; one known in <see cref="LaterCollection"/> is
        /// passed on its place alone. When the run has reached the end of the block, the rows passed are weighed as they are now,
        /// each key once with all its rows (one the block did not write counts too, since it is read with the key), and all folded
        /// if the block fits. Otherwise the budget left goes to the keys Pending from before, those not yet folded
        /// this epoch first, then to the rows passed in this fold; the others are marked Pending. A key so folded and written again
        /// is Pending again; the checkpoint takes in every Pending key. The entries change in the fold's transaction, with the runs,
        /// and taking the fold back puts them back.</para>
        /// <para>Removal notes are left to the checkpoint. Only a state applied in full through the block is folded. A fold made
        /// at the start of a block above the height the state was taken back to, or of one no longer on the chain, is taken back
        /// before the next fold or the checkpoint (<see cref="SettleFolds"/>); the folds made before stay. Never throws: a fold
        /// that fails is rolled back and the next block tries again.</para>
        /// </summary>
        public static void FoldTo(long height, LiteDatabase? db = null)
        {
            if (FoldForTests == false) return;
            using var answered = NodeStateFaultException.ReadingOwnRecord(); // a fold writes nothing of the state, and what it cannot read is left to the checkpoint
            try
            {
                var d = db ?? BtcAttestStore.Db;
                if (d == null) return;
                var own = d.Collation;                                          // the set hash's own store's, asked once
                // Only a state applied in full through the block: an incomplete one is not folded, and a fold then never stands
                // above the applied height, so every taking back below it reaches StateTakenBackTo.
                if (StateData.StateAppliedThrough < height) return;
                var meta = Meta(d).FindById(1);
                if (_rebuildNext || NotUsable(meta, height) != null) return;     // the checkpoint builds it whole
                var through = meta!["Through"].AsInt64;
                if (height <= through) return;
                if (through < Globals.CheckpointFoldHeight) return;              // the first checkpoint from the fold height builds it whole
                // Folds taken back first, the budget's elements in small rows at a block start; while some are left, no fold is made.
                if (!SettleFolds(d, meta, FoldEntries)) return;
                DeleteStaleFolds(d, height, through, meta["ThroughHash"].AsString);
                var last = LastFold(d);
                // What is folded: from the kept value's block, runs of rows in the folds' order, each from the start of a height
                // to where its folds stopped (RegionsOf). The rows between two runs, and after the last, are not folded yet.
                var regions = RegionsOf(last, through);
                var before = Signature(regions);
                // When the last run stopped short of the block before, the block before starts a run of its own: a backlog (rows
                // a fold had no budget for, or of blocks whose folds did not run) does not hold back the rows written after it.
                if (regions[^1].To < height - 1) regions.Add(new Region(height, height - 1, null));
                if (regions.Count == 1 && regions[0].To >= height && regions[0].Partial == null) return;

                var sources = KeptSources.ToList();
                var colls = new ILiteCollection<BsonDocument>[sources.Count];
                var collations = new Collation[sources.Count];
                for (var s = 0; s < sources.Count; s++)
                {
                    var sdb = sources[s].Db() ?? throw new NodeStateFaultException($"the state database of '{sources[s].Tag}' is not open");
                    colls[s] = Source(sdb, sources[s].Coll, sources[s].Tag);
                    collations[s] = sdb.Collation;
                }
                var byKey = Comparer<(int Source, BsonValue Key)>.Create((a, b) =>
                    a.Source != b.Source ? a.Source.CompareTo(b.Source) : collations[a.Source].Compare(a.Key, b.Key));
                var written = new List<(int Source, BsonValue Key)>();
                // The rows a run passed (LaterCollection): the row's collection, id, its key, what the pass
                // counted, and what the whole key weighs if it was read to be passed (0 if it was not).
                var passed = new List<(int Source, BsonValue RowId, BsonValue Key, long Work, long Weighs)>();
                // Where the run of the block before stood when it had used three quarters of the budget (see "The budget" below).
                (Region Cursor, int Written, int Passed, long Work)? shared = null;
                var later = Later(d);
                // A row's place, id and write height (and key), read through the folds' index: the store opens the row's document
                // and skips the other fields, without building them (about 0.05 ms for a row of a megabyte, against 4 ms whole).
                // With the key for collections kept by key, so that a row is named by id and key (LaterId).
                var placeOnly = sources.Select(x => BsonExpression.Create("{ p: " + OrderOf(x.Tag).Text + ", id: $._id, h: $.LastModifiedHeight"
                    + (CheckpointCommitment.NaturalKeyOf(x.Tag) is { } natural ? ", k: $." + natural : "") + " }")).ToArray();
                var keptElements = Elements(d);

                using var reads = new ReadTransactions();                    // the rows' stores, for choosing and for folding
                // The rows after a run's cursor through block upTo, of all kept collections merged in the folds' order (by write
                // height, then collection, then id), taken while their work stays within the allowance (at least one). A large
                // row is passed, not folded (passed above): one known as large is passed on its place alone, for a small row's work;
                // one read whole and found large is passed for an eighth of its work and a small row's, about what reading it costs.
                (Region Cursor, bool Exhausted, long Work) Run(Region region, long upTo, long allowance, long shareFrom)
                {
                    var buffers = new Queue<(long Height, string Place, BsonValue RowId, BsonValue Key, long Work, bool Pass, long Weighs)>[sources.Count];
                    // Each run can stop part way through a block. Keep the cost, never the documents.
                    var sharedKeys = new SortedDictionary<(int Source, BsonValue Key), long>(byKey);
                    var places = new string?[sources.Count];                  // the last row read of each, to read on after it
                    var done = new bool[sources.Count];
                    for (var s = 0; s < sources.Count; s++) buffers[s] = new();
                    long work = 0;                                           // of the rows taken
                    long ahead = 0;                                          // of the rows read and not yet taken
                    // Places a part at a time, then each key not known as large read whole, each read ended before the
                    // next, so no two reads of one store are open at once. A part stops after the row that brings what is taken and
                    // held to the allowance, or a collection's held rows to PartWork: what is read beyond what is taken is the
                    // allowance's worth at most, and the next row of each collection (whose height orders it among the others).
                    // A part lists only the places the allowance can still take: every row held costs a small row's work at least
                    // (a pass costs one), so the part stops by then, the place read on after one more. A part whose rows are all
                    // gone reads on to the next, so a collection is left only when no row is.
                    void Fill(int s)
                    {
                        while (!done[s] && buffers[s].Count == 0) FillPart(s);
                    }
                    void FillPart(int s)
                    {
                        var (from, after) = places[s] is { } place ? (place, true) : StartPlaceOf(s, region.Partial, region.To);
                        const int part = 512;
                        var limit = (int)Math.Clamp((allowance - work - ahead) / RowUnit + 2, 2, part);
                        var sdb = sources[s].Db()!;
                        reads.Next(sdb);
                        var listed = colls[s].Query().Where(Within(OrderOf(sources[s].Tag), from, upTo + 1)).Select(placeOnly[s]).Limit(limit).ToList();
                        reads.End();                                         // it read the pages of every row listed, those only passed too
                        PlacesListedForTests += listed.Count;
                        long held = 0;
                        var stopped = false;
                        for (var i = 0; i < listed.Count; i++)
                        {
                            var at = listed[i];
                            var atPlace = at["p"].AsString;
                            if (after && i == 0 && collations[s].Compare(atPlace, from) == 0) continue;    // the row read on after
                            places[s] = atPlace;
                            var height = at["h"].AsInt64;
                            if (height > upTo) { done[s] = true; stopped = true; break; }
                            long rowWork;
                            var atKey = at.TryGetValue("k", out var listedKey) ? listedKey : at["id"];
                            // Passed on its place: a row with an entry, or one whose key this epoch's folds folded already (such a
                            // row written again in every block is so folded where it is met once an epoch at most).
                            reads.Next(d);
                            if (later.FindById(LaterId(sources[s].Tag, at["id"], atKey, own)) != null
                                || keptElements.FindById(ElementId(sources[s].Tag, atKey, own)) is { } e && e.TryGetValue("Folded", out var f) && f.IsInt64 && f.AsInt64 == through
                                    && e.TryGetValue("W", out var foldedWork) && foldedWork.IsInt64 && foldedWork.AsInt64 > FoldWhereMetWork)
                            {
                                rowWork = RowUnit;                                  // a pass costs about a small row
                                buffers[s].Enqueue((height, atPlace, at["id"], atKey, rowWork, true, 0));
                            }
                            else if (sharedKeys.TryGetValue((s, atKey), out var known))
                            {
                                rowWork = RowUnit;
                                buffers[s].Enqueue((height, atPlace, at["id"], atKey, rowWork, true, known));
                            }
                            else
                            {
                                // A change to one row commits all the rows the source considers its peers,
                                // including ones outside this run. Give shared keys the same turn as large
                                // rows. Reserve a small row for every peer so all their passes still fit.
                                reads.Next(sdb);
                                var rows = RowsUnder(colls[s], sources[s].Tag, atKey);
                                RowsChosenFromForTests += rows.Count;
                                if (rows.Count == 0) continue;
                                var full = rows.Sum(WorkOf);
                                reads.Took(full);
                                if (rows.Count > 1) sharedKeys.Add((s, atKey), full);
                                var pass = rows.Count > 1 || full > LargeRowWork;
                                rowWork = pass ? RowUnit + Math.Min(full / 8, full - (long)rows.Count * RowUnit) : full;
                                buffers[s].Enqueue((height, atPlace, at["id"], atKey, rowWork, pass, full));
                            }
                            held += rowWork;
                            ahead += rowWork;
                            if (held >= PartWork || work + ahead >= allowance) { stopped = true; break; }
                        }
                        if (!stopped && listed.Count < limit) done[s] = true;  // fewer rows than asked for: none left
                    }
                    Region stoppedAt = region;
                    while (work <= allowance)                                // at the allowance itself: only to see whether a row is left
                    {
                        var next = -1;
                        for (var s = 0; s < sources.Count; s++)
                        {
                            Fill(s);
                            if (buffers[s].Count > 0 && (next < 0 || buffers[s].Peek().Height < buffers[next].Peek().Height)) next = s;
                        }
                        if (next < 0) return (new Region(region.From, Math.Max(upTo, region.To), null), true, work);
                        if (work == allowance) break;
                        var item = buffers[next].Dequeue();
                        ahead -= item.Work;
                        if (item.Pass) passed.Add((next, item.RowId, item.Key, item.Work, item.Weighs));
                        else written.Add((next, item.Key));
                        stoppedAt = new Region(region.From, item.Height - 1, (item.Height, sources[next].Tag, (BsonValue)item.Place));
                        work += item.Work;
                        if (shared == null && work >= shareFrom) shared = (stoppedAt, written.Count, passed.Count, work);
                    }
                    return (stoppedAt, false, work);
                }

                // Every pass pays part of its key's cost. The weight on each is the whole
                // group, so count it once. If only the index was read, get the current weight.
                long? RestOfPassed(long left)
                {
                    if (passed.Count == 0) return 0;
                    var keys = new SortedDictionary<(int Source, BsonValue Key), (long Counted, long Weighs)>(byKey);
                    foreach (var (s, _, key, counted, weighs) in passed)
                    {
                        keys.TryGetValue((s, key), out var was);
                        keys[(s, key)] = (was.Counted + counted, Math.Max(was.Weighs, weighs));
                    }
                    var rest = keys.Values.Sum(k => Math.Max(0, k.Weighs - k.Counted));
                    foreach (var (at, k) in keys)
                    {
                        if (rest > left) return null;
                        if (k.Weighs > 0) continue;
                        reads.Next(sources[at.Source].Db()!);
                        var rows = RowsUnder(colls[at.Source], sources[at.Source].Tag, at.Key);
                        RowsChosenFromForTests += rows.Count;
                        var now = rows.Sum(WorkOf);
                        reads.Took(now);
                        rest += Math.Max(0, now - k.Counted);
                    }
                    return rest <= left ? rest : null;
                }

                // The budget: the block before first. When all its rows fit, those passed counted as they weigh, they are all
                // folded now, so such a block adds nothing to what is left, whatever its rows are and whatever is behind; and what is
                // behind, rows and Pending keys, gets a quarter of the budget at least, on top when the block leaves less. When they
                // do not and rows are behind, its run goes back to where it had used three quarters of the budget; then the
                // backlog, shared among its gaps, the earliest first, what one leaves going to the next; then the run of the block
                // before again with what is left. So one large backlog neither holds back the rows written after it nor, behind
                // another, those written before.
                var cursors = regions.ToList();
                var exhausted = new bool[regions.Count];
                long spent = 0;
                void Take(int r, long allowance, long shareFrom = long.MaxValue)
                {
                    if (allowance <= 0 || exhausted[r]) return;
                    var upTo = r + 1 < regions.Count ? regions[r + 1].From - 1 : height;
                    if (cursors[r].To >= upTo) { exhausted[r] = true; return; }
                    var (cursor, isDone, work) = Run(cursors[r], upTo, allowance, shareFrom);
                    (cursors[r], exhausted[r]) = (cursor, isDone);
                    spent += work;
                }
                var newest = regions.Count - 1;
                long budget = FoldBudget;
                var quarter = Math.Max(1, FoldBudget / 4);
                Take(newest, budget, newest > 0 ? budget - quarter : long.MaxValue);
                var foldedNow = 0;                                           // the rows passed that this fold folds all the same, the first ones
                if (exhausted[newest] && RestOfPassed(budget - spent) is { } rest)
                {
                    (foldedNow, spent) = (passed.Count, spent + rest);
                    budget = Math.Max(budget, spent + quarter);
                }
                else if (shared is { } back)
                {
                    written.RemoveRange(back.Written, written.Count - back.Written);
                    passed.RemoveRange(back.Passed, passed.Count - back.Passed);
                    (cursors[newest], exhausted[newest], spent) = (back.Cursor, false, back.Work);
                }
                for (var r = 0; r < newest; r++)
                {
                    var gapsLeft = newest - r;
                    Take(r, (budget - spent + gapsLeft - 1) / gapsLeft);
                }
                Take(newest, budget - spent);
                RowsPassedForTests += passed.Count;
                reads.End();                                                 // before the fold's own transaction begins
                // A run whose gap is all folded is joined to the next.
                var merged = new List<Region>();
                for (var r = 0; r < cursors.Count; r++)
                {
                    if (r > 0 && exhausted[r - 1]) merged[^1] = new Region(merged[^1].From, cursors[r].To, cursors[r].Partial);
                    else merged.Add(cursors[r]);
                }
                // With budget left, the Pending entries in their order (Queued), read through its index a page at a time: as many
                // as what is left could fold were each row still large, the next page from after the last entry read, while budget
                // is left. A key folded so and written again is Pending again. Not those passed in this block.
                var passedNow = passed.Select(p => LaterId(sources[p.Source].Tag, p.RowId, p.Key, own)).ToHashSet(StringComparer.Ordinal);
                var readAfter = "";
                List<BsonDocument> NextPending()
                {
                    if (spent >= budget) return new List<BsonDocument>();
                    var page = later.Query().Where(BsonExpression.Create("Queue > @0", readAfter)).OrderBy("Queue")
                        .Limit((int)Math.Max(1, (budget - spent) / (LargeRowWork + 1) + 1)).ToList();
                    RowsChosenFromForTests += page.Count;
                    if (page.Count > 0) readAfter = page[^1]["Queue"].AsString;
                    return page;
                }
                var fromLater = NextPending();
                if (written.Count == 0 && passed.Count == 0 && fromLater.Count == 0 && Signature(merged) == before) return;

                var num = last == null ? BigInteger.One : new BigInteger(last["Num"].AsBinary, isUnsigned: true, isBigEndian: false);
                var den = last == null ? BigInteger.One : new BigInteger(last["Den"].AsBinary, isUnsigned: true, isBigEndian: false);
                var delta = last?["Delta"].AsInt64 ?? 0L;
                var seq = Folds(d).FindAll().Select(f => f["_id"].AsInt32).DefaultIfEmpty(0).Max() + 1;   // above an earlier epoch's being deleted too
                var elements = Elements(d);
                var undo = UndoEntries(d);
                var entries = 0;
                var began = d.BeginTrans();
                try
                {
                    // Several passed rows can share a key. The first fold reads every row under it.
                    // Keep only the ids still large for the later entries, never the rows themselves.
                    var multiple = new SortedDictionary<(int Source, BsonValue Key), HashSet<string>>(byKey);
                    IReadOnlyList<BsonDocument> lastRows = Array.Empty<BsonDocument>();
                    long Fold(int source, ILiteCollection<BsonDocument> coll, BsonValue taken, BsonDocument? defaults)
                    {
                        var tag = sources[source].Tag;
                        KeysFoldedForTests++;
                        FoldStepForTests?.Invoke();
                        reads.Next(sources[source].Db()!);
                        var rows = RowsUnder(coll, tag, taken);
                        RowsFoldReadForTests += rows.Count;
                        lastRows = rows;
                        if (rows.Count > 1) multiple[(source, taken)] = LargeIds(rows);
                        var rowsWork = rows.Sum(WorkOf);
                        reads.Took(rowsWork);
                        var key = SpelledAs(tag, taken, rows, defaults);
                        var id = ElementId(tag, key, own);
                        var kept = elements.FindById(id);
                        var old = kept?["Hash"].AsBinary;
                        var now = ElementOf(tag, key, rows, defaults, folded: true);
                        if (old != null && now != null && old.AsSpan().SequenceEqual(now))
                        {
                            // Unchanged: marked as folded this epoch all the same. A mark is only a hint (a key it names is passed,
                            // and a passed key is taken in later), so it needs no undo.
                            if (!(kept!.TryGetValue("Folded", out var was) && was.IsInt64 && was.AsInt64 == through
                                  && kept.TryGetValue("W", out var wasWork) && wasWork.IsInt64 && wasWork.AsInt64 == rowsWork))
                            { kept["Folded"] = through; kept["W"] = rowsWork; elements.Update(kept); }
                            return rowsWork;
                        }
                        if (old == null && now == null) return rowsWork;
                        if (old != null) { den = MulMod(den, Widen(old)); delta--; }
                        if (now != null) { num = MulMod(num, Widen(now)); delta++; }
                        // Numbered within the fold: taken back latest first (two keys the collation takes as one share an element).
                        undo.Insert(new BsonDocument { ["Fold"] = seq, ["N"] = entries++, ["Id"] = id, ["Old"] = kept == null ? BsonValue.Null : kept });
                        if (now != null)
                        {
                            var element = Element(id, now, tag, key, byPlace: true);
                            (element["Folded"], element["W"]) = (through, rowsWork);
                            elements.Upsert(element);
                        }
                        else elements.Delete(id);
                        return rowsWork;
                    }

                    var byTag = new Dictionary<int, (ILiteCollection<BsonDocument> Coll, BsonDocument? Defaults)>();
                    // Only single-row keys whose whole cost the run paid are folded directly.
                    foreach (var (s, key) in written)
                    {
                        var tag = sources[s].Tag;
                        if (!byTag.TryGetValue(s, out var src))
                        {
                            var sdb = sources[s].Db()!;
                            byTag[s] = src = (Source(sdb, sources[s].Coll, tag), CheckpointCommitment.DefaultFields(tag, sdb));
                        }
                        Fold(s, src.Coll, key, src.Defaults);
                    }
                    // The later entries, each change kept beside it for taking the fold back.
                    void Drop(string id)
                    {
                        var was = later.FindById(id);
                        if (was == null) return;
                        undo.Insert(new BsonDocument { ["Fold"] = seq, ["N"] = entries++, ["Coll"] = LaterCollection, ["Id"] = id, ["Old"] = was });
                        later.Delete(id);
                    }
                    void Note(BsonDocument entry)
                    {
                        NoteStepForTests?.Invoke();
                        var id = entry["_id"].AsString;
                        var was = later.FindById(id);
                        undo.Insert(new BsonDocument { ["Fold"] = seq, ["N"] = entries++, ["Coll"] = LaterCollection, ["Id"] = id, ["Old"] = was == null ? BsonValue.Null : was });
                        later.Upsert(Queued(entry));
                    }
                    // Folds the key of a row passed, in this fold or before; its rows' work.
                    long FoldPassed(int s, BsonDocument e)
                    {
                        if (!byTag.TryGetValue(s, out var src))
                        {
                            var sdb = sources[s].Db()!;
                            byTag[s] = src = (Source(sdb, sources[s].Coll, sources[s].Tag), CheckpointCommitment.DefaultFields(sources[s].Tag, sdb));
                        }
                        var at = (Source: s, Key: e["Key"]);
                        var work = multiple.ContainsKey(at) ? 0 : Fold(s, src.Coll, at.Key, src.Defaults);
                        LaterFoldedForTests++;
                        // Each passed row keeps its own entry even when the key was already folded.
                        var large = multiple.TryGetValue(at, out var ids)
                            ? ids.Contains(CheckpointCommitment.Canonical(e["RowId"]))
                            : StillLarge(lastRows, e);
                        if (large) Note(new BsonDocument(e.ToDictionary(x => x.Key, x => x.Value)) { ["State"] = LaterState.Folded });
                        else Drop(e["_id"].AsString);
                        return work;
                    }
                    BsonDocument Entry(int i)
                    {
                        var (s, rowId, key, _, _) = passed[i];
                        return new BsonDocument { ["_id"] = LaterId(sources[s].Tag, rowId, key, own), ["Tag"] = sources[s].Tag, ["RowId"] = rowId, ["Key"] = key, ["Since"] = height };
                    }
                    // The whole cost of these keys has been charged. Fold them before the
                    // queue so an older entry for a sibling advances without paying twice.
                    for (var i = 0; i < foldedNow; i++) FoldPassed(passed[i].Source, Entry(i));
                    for (var page = fromLater; page.Count > 0; page = NextPending())
                    {
                        foreach (var e in page)
                        {
                            if (spent >= budget) break;
                            if (passedNow.Contains(e["_id"].AsString)) continue;
                            var s = sources.FindIndex(x => x.Tag == e["Tag"].AsString);
                            if (s < 0) continue;
                            spent += FoldPassed(s, e);
                        }
                    }
                    // Give the remaining passes what is left after the queue.
                    for (var i = foldedNow; i < passed.Count; i++)
                    {
                        var (s, _, _, counted, _) = passed[i];
                        var e = Entry(i);
                        if (spent < budget) { spent += Math.Max(0, FoldPassed(s, e) - counted); continue; }
                        var state = later.FindById(e["_id"])?["State"].AsInt32 ?? LaterState.Idle;
                        if (state is LaterState.Pending or LaterState.PendingAgain) continue;          // Pending already
                        e["State"] = state == LaterState.Folded ? LaterState.PendingAgain : LaterState.Pending;
                        Note(e);
                    }
                    var to = merged[0].To;
                    var stop = merged[0].Partial;
                    // The removal notes are left to the checkpoint: it reads each against the kept elements, which hold the element
                    // the removed key was last folded to, so that element is divided out there.

                    Folds(d).Insert(new BsonDocument
                    {
                        ["_id"] = seq, ["Base"] = through, ["BaseHash"] = meta["ThroughHash"].AsString,
                        ["At"] = height, ["AtHash"] = BlockHashAt(height), ["To"] = to, ["ToHash"] = BlockHashAt(to),
                        ["PartialHeight"] = stop?.Height ?? -1L, ["PartialHash"] = stop is { } p ? BlockHashAt(p.Height) : "",
                        ["PartialTag"] = stop?.Tag ?? "", ["PartialKey"] = stop?.Key ?? BsonValue.Null,
                        ["Num"] = num.ToByteArray(isUnsigned: true, isBigEndian: false),
                        ["Den"] = den.ToByteArray(isUnsigned: true, isBigEndian: false), ["Delta"] = delta, ["Entries"] = (long)entries,
                        ["Regions"] = new BsonArray(merged.Skip(1).Select(r => (BsonValue)new BsonDocument
                        {
                            ["From"] = r.From, ["To"] = r.To, ["PartialHeight"] = r.Partial?.Height ?? -1L,
                            ["PartialTag"] = r.Partial?.Tag ?? "", ["PartialKey"] = r.Partial?.Key ?? BsonValue.Null,
                        })),
                    });
                    reads.End();
                    if (began) d.Commit();
                    FoldsForTests++;
                }
                catch
                {
                    if (began) d.Rollback();
                    throw;
                }
            }
            catch (Exception ex)
            {
                // The store failed its own check (LiteDB's ENSURE) under the kept value, or a row it reads for it is damaged: what it holds
                // is not vouched for, so the value is dropped and the next checkpoint builds it whole, as after an update that did not
                // finish. A damaged row left there would fail that checkpoint, and with it the block's apply.
                if (StateData.IsLiteDbIntegrityFailure(ex) || StateData.IsRowUnreadable(ex))
                {
                    _rebuildNext = true;
                    _preparedTrusted = false;
                    try { if ((db ?? BtcAttestStore.Db) is { } kept) Meta(kept).Delete(1); }
                    catch (Exception dropFailed) { ErrorLogUtility.LogError($"Block {height + 1}: the kept set hash could not be dropped after its store failed a check; it is built whole at the next checkpoint all the same (this process): {dropFailed.Message}", "CheckpointAccumulator.FoldTo()"); }
                }
                ErrorLogUtility.LogError($"Block {height + 1}: the checkpoint set hash could not be folded to block {height}; the next block tries again, and the checkpoint reads what is left: {ex.Message}", "CheckpointAccumulator.FoldTo()");
            }
        }

        // ── Prepared for the fold height ─────────────────────────────────────────────────────────

        private static ILiteCollection<BsonDocument> PreparedMeta(LiteDatabase db) => db.GetCollection(PreparedMetaCollection);

        /// <summary>A kept element deleted: every route that deletes one goes through here.</summary>
        private static void DeleteElement(ILiteCollection<BsonDocument> elements, BsonValue id) => elements.Delete(id);

        /// <summary>
        /// Whether the prepared value may be used: set by its build at a node's start, cleared when the stores are opened anew and when
        /// a taking back or a failed check of the store could not be told to it. A value kept from before the stores were opened is
        /// not trusted, as the kept value is not (<see cref="EnsureIndexes"/>).
        /// </summary>
        private static volatile bool _preparedTrusted;

        /// <summary>Test seams: the times the prepared value was built, brought along, taken by its checkpoint, and dropped.</summary>
        internal static long PreparedBuiltForTests, PreparedBroughtForTests, PreparedTakenForTests, PreparedDroppedForTests;

        /// <summary>The most elements of the format before deleted at one block start (<see cref="DeleteRetired"/>).</summary>
        internal static int RetiredPerBlockStart = 4_096;

        /// <summary>
        /// The first checkpoint from <see cref="Globals.CheckpointFoldHeight"/>, or -1 when that height is not set (from 999,999,999,999,
        /// "not active yet", up to long.MaxValue).
        /// </summary>
        internal static long FirstFoldCheckpoint()
        {
            var (fold, epoch) = (Globals.CheckpointFoldHeight, Globals.FinalityEpochBlocks);
            if (epoch <= 0 || fold <= 0 || fold >= 999_999_999_999) return -1;
            return (fold + epoch - 1) / epoch * epoch;
        }

        /// <summary>Drops the prepared value, its record first: its checkpoint then builds the value whole, as with none.</summary>
        private static void DropPrepared(LiteDatabase d)
        {
            Dropped(d, PreparedMetaCollection);
            Dropped(d, PreparedElementsCollection);
            Dropped(d, PreparedRemovedCollection);
        }

        /// <summary>
        /// As <see cref="DropPrepared"/>, on a block's path: its elements, one a key, are moved aside and deleted a part at each block
        /// start (<see cref="DeleteRetired"/>) rather than dropped at once; dropped only when the elements moved aside before are still there.
        /// </summary>
        private static void RetirePrepared(LiteDatabase d)
        {
            Dropped(d, PreparedMetaCollection);
            if (d.CollectionExists(PreparedElementsCollection) && !d.CollectionExists(RetiredElementsCollection))
                d.RenameCollection(PreparedElementsCollection, RetiredElementsCollection);
            Dropped(d, PreparedElementsCollection);
            Dropped(d, PreparedRemovedCollection);
            PreparedDroppedForTests++;
        }

        /// <summary>Test seam: runs as the prepared value takes the kept value's place, once the kept elements were moved aside.</summary>
        internal static Action? TakeStepForTests;

        private static BsonDocument PreparedDoc(long first, long through, string throughHash, BigInteger value, long count, bool updating) => new()
        {
            ["_id"] = 1,
            ["For"] = first,
            ["Through"] = through,
            ["ThroughHash"] = throughHash,
            ["Updating"] = updating,
            ["Value"] = value.ToByteArray(isUnsigned: true, isBigEndian: false),
            ["Count"] = count,
        };

        /// <summary>
        /// At a node's start (<see cref="BuildAtStart"/>), below the fold height: the value the first checkpoint from it takes the state
        /// by, in that checkpoint's format, built whole from the state on disk as of block <paramref name="tip"/> and kept beside the
        /// value of the format before, which the checkpoints below the height still take. The checkpoints until then bring it along
        /// (<see cref="BringPreparedTo"/>) and the first one from the height takes it (<see cref="TakePrepared"/>), so that checkpoint
        /// reads the rows written since the checkpoint before, not every row. This node's own work: the commitment is the one the
        /// whole build gives, and a value not shown current is not used.
        /// </summary>
        private static void PrepareAtStart(LiteDatabase d, long tip, long first)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            DropPrepared(d);
            d.GetCollection(PreparedElementsCollection).EnsureIndex("Place");
            var (_, count) = Build(keep: d, first, PreparedElementsCollection, out var value);
            PreparedMeta(d).Upsert(PreparedDoc(first, tip, BlockHashAt(tip), value, count, updating: false));
            _preparedTrusted = true;
            PreparedBuiltForTests++;
            LogUtility.Log($"[CheckpointAccumulator] Prepared the state's set hash for checkpoint {first}, the first from the fold height, as of block {tip}, in {watch.ElapsedMilliseconds:N0} ms.", "CheckpointAccumulator");
        }

        /// <summary>The prepared value's record when it may still be taken for its checkpoint; otherwise null, and why when there is one.</summary>
        private static BsonDocument? PreparedCurrent(LiteDatabase d, out string? why)
        {
            why = null;
            var prepared = PreparedMeta(d).FindById(1);
            if (prepared == null) return null;
            var through = prepared["Through"].AsInt64;
            var first = FirstFoldCheckpoint();
            why = !_preparedTrusted ? "it was kept from before the stores were opened"
                : prepared["Updating"].AsBoolean ? "an update of it did not finish"
                : prepared["For"].AsInt64 != first ? $"it was prepared for checkpoint {prepared["For"].AsInt64}, and the first from the fold height is {first}"
                : through >= first ? $"it was brought to block {through}"
                : prepared["ThroughHash"].AsString != BlockHashAt(through) ? $"block {through} it was brought to is no longer on the chain"
                : null;
            return why == null ? prepared : null;
        }

        /// <summary>
        /// At the start of the block after checkpoint <paramref name="checkpoint"/>, below the first checkpoint from the fold height: the
        /// prepared value brought to it, by the keys with a row written since it was last brought along and the contracts removed
        /// since, each read again whole, as the kept value is brought along (the same element, under the same spelling). One that is
        /// not current any more is dropped. Never throws: what fails drops the prepared value, and the checkpoint builds the value whole.
        /// </summary>
        public static void BringPreparedTo(long checkpoint, LiteDatabase? db = null)
        {
            var d = db ?? BtcAttestStore.Db;
            if (d == null) return;
            using var answered = NodeStateFaultException.ReadingOwnRecord(); // nothing of the state is written here, and what cannot be read is left to the checkpoint
            try
            {
                var prepared = PreparedCurrent(d, out var why);
                if (prepared == null)
                {
                    if (why == null) return;
                    LogUtility.Log($"[CheckpointAccumulator] Dropped the set hash prepared for the fold height at checkpoint {checkpoint}: {why}.", "CheckpointAccumulator");
                    RetirePrepared(d);
                    return;
                }
                var through = prepared["Through"].AsInt64;
                if (checkpoint > prepared["For"].AsInt64) { RetirePrepared(d); return; }    // its checkpoint did not take it: of no more use
                if (checkpoint <= through || checkpoint == prepared["For"].AsInt64) return;  // its own checkpoint takes it (TakePrepared)
                if (StateData.StateAppliedThrough < checkpoint) return;            // brought along at a checkpoint applied in full
                prepared["Updating"] = true;
                PreparedMeta(d).Upsert(prepared);
                var own = d.Collation;
                var elements = d.GetCollection(PreparedElementsCollection);
                var (num, den) = (BigInteger.One, BigInteger.One);
                var count = prepared["Count"].AsInt64;
                var writes = 0;
                var inTransaction = d.BeginTrans();
                void Take(string tag, ILiteCollection<BsonDocument> coll, BsonValue key, BsonDocument? defaults)
                {
                    var rows = RowsUnder(coll, tag, key);
                    var spelt = SpelledAs(tag, key, rows, defaults);
                    var id = ElementId(tag, spelt, own, true);
                    var old = elements.FindById(id)?["Hash"].AsBinary;
                    var now = ElementOf(tag, spelt, rows, defaults, folded: true);
                    if (old == null && now == null) return;
                    if (old != null && now != null && old.AsSpan().SequenceEqual(now)) return;
                    if (old != null) { den = MulMod(den, Widen(old)); count--; }
                    if (now != null) { num = MulMod(num, Widen(now)); count++; elements.Upsert(Element(id, now, tag, spelt, byPlace: true)); }
                    else DeleteElement(elements, id);
                    if (++writes % WritesPerCommit != 0 || !inTransaction) return;
                    d.Commit();
                    inTransaction = d.BeginTrans();
                }
                try
                {
                    var sources = KeptSources.ToList();
                    foreach (var (tag, sourceDb, collName) in sources)
                    {
                        var sdb = sourceDb() ?? throw new NodeStateFaultException($"the state database of '{tag}' is not open");
                        var coll = Source(sdb, collName, tag);
                        var defaults = CheckpointCommitment.DefaultFields(tag, sdb);
                        // Each key once, as the collation takes keys: one read gives every row it takes as that key.
                        var keys = new SortedSet<BsonValue>(coll.Find(WrittenAbove(through)).Select(doc => KeyOf(doc, tag)), Comparer<BsonValue>.Create(sdb.Collation.Compare));
                        foreach (var key in keys) Take(tag, coll, key, defaults);
                    }
                    var bySource = sources.ToDictionary(s => s.Tag, s => s, StringComparer.Ordinal);
                    foreach (var r in d.GetCollection(PreparedRemovedCollection).FindAll().ToList())
                        if (bySource.TryGetValue(r["Tag"].AsString, out var s) && s.Db() is { } sdb)
                            Take(s.Tag, Source(sdb, s.Coll, s.Tag), r["Key"], CheckpointCommitment.DefaultFields(s.Tag, sdb));
                    if (inTransaction) d.Commit();
                }
                catch
                {
                    if (inTransaction) d.Rollback();
                    throw;
                }
                Dropped(d, PreparedRemovedCollection);                             // every one taken in
                var value = new BigInteger(prepared["Value"].AsBinary, isUnsigned: true, isBigEndian: false);
                if (!num.IsOne || !den.IsOne)
                    value = value * num % Prime * BigInteger.ModPow(den, Prime - 2, Prime) % Prime;
                PreparedMeta(d).Upsert(PreparedDoc(prepared["For"].AsInt64, checkpoint, BlockHashAt(checkpoint), value, count, updating: false));
                PreparedBroughtForTests++;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The set hash prepared for the fold height could not be brought to checkpoint {checkpoint}; dropped, and the first checkpoint from the height builds it whole: {ex.Message}", "CheckpointAccumulator.BringPreparedTo()");
                try { RetirePrepared(d); }
                catch (Exception dropFailed) { _preparedTrusted = false; ErrorLogUtility.LogError($"It could not be dropped either, and is not used in this process: {dropFailed.Message}", "CheckpointAccumulator.BringPreparedTo()"); }
            }
        }

        /// <summary>
        /// At <paramref name="checkpoint"/>, the first from the fold height, when the kept value is not usable for it: the prepared value,
        /// when current (<see cref="PreparedCurrent"/>), takes the place of the kept one, whose elements are deleted a part at a time from
        /// the next block start on (<see cref="DeleteRetired"/>). The caller then brings it to the checkpoint as any kept value. False
        /// when there is none to take, or the taking failed: the checkpoint builds the value whole, as without one.
        /// </summary>
        private static bool TakePrepared(LiteDatabase d, long checkpoint)
        {
            if (checkpoint < Globals.CheckpointFoldHeight || checkpoint != FirstFoldCheckpoint()) return false;
            using var answered = NodeStateFaultException.ReadingOwnRecord();   // only the set hash's own records are read here
            try
            {
                var prepared = PreparedCurrent(d, out var why);
                if (prepared == null)
                {
                    if (why == null) return false;
                    LogUtility.Log($"[CheckpointAccumulator] Not taking the set hash prepared for checkpoint {checkpoint}: {why}.", "CheckpointAccumulator");
                    RetirePrepared(d);
                    return false;
                }
                if (d.CollectionExists(RetiredElementsCollection)) return false;   // the elements of an earlier taking are still being deleted
                var (through, throughHash) = (prepared["Through"].AsInt64, prepared["ThroughHash"].AsString);
                var removed = d.GetCollection(PreparedRemovedCollection).FindAll().Select(r => new BsonDocument { ["Tag"] = r["Tag"], ["Key"] = r["Key"] }).ToList();
                // The kept value goes first: a stop part way leaves no record of a kept value, so the checkpoint is built whole.
                WipeKept(d, dropElements: false);
                if (d.CollectionExists(ElementsCollection)) d.RenameCollection(ElementsCollection, RetiredElementsCollection);
                TakeStepForTests?.Invoke();
                d.RenameCollection(PreparedElementsCollection, ElementsCollection);
                if (removed.Count > 0) Removed(d).InsertBulk(removed);
                Meta(d).Upsert(MetaDoc(new BigInteger(prepared["Value"].AsBinary, isUnsigned: true, isBigEndian: false), prepared["Count"].AsInt64,
                    through, throughHash, updating: false, format: FormatAt(checkpoint)));
                DropPrepared(d);
                _through = (d, through);
                PreparedTakenForTests++;
                LogUtility.Log($"[CheckpointAccumulator] Checkpoint {checkpoint} takes the set hash prepared for it, brought to block {through}.", "CheckpointAccumulator");
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Checkpoint {checkpoint} could not take the set hash prepared for it; it is built whole: {ex.Message}", "CheckpointAccumulator.TakePrepared()");
                try { RetirePrepared(d); } catch { _preparedTrusted = false; }
                return false;
            }
        }

        /// <summary>
        /// At each block start: the elements of the format before, which the prepared value replaced, deleted a part at a time
        /// (<see cref="RetiredPerBlockStart"/>), and their collection once fewer are left. Never throws: what is left is deleted at a
        /// later block start.
        /// </summary>
        public static void DeleteRetired(LiteDatabase? db = null)
        {
            var d = db ?? BtcAttestStore.Db;
            if (d == null) return;
            using var answered = NodeStateFaultException.ReadingOwnRecord();
            try
            {
                if (!d.CollectionExists(RetiredElementsCollection)) return;
                var retired = d.GetCollection(RetiredElementsCollection);
                var ids = retired.Find(Query.All(), limit: RetiredPerBlockStart).Select(e => e["_id"]).ToList();
                if (ids.Count < RetiredPerBlockStart) { Dropped(d, RetiredElementsCollection); return; }
                var began = d.BeginTrans();
                try
                {
                    foreach (var id in ids) DeleteElement(retired, id);
                    if (began) d.Commit();
                }
                catch
                {
                    if (began) d.Rollback();
                    throw;
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The set hash's elements of the format before could not be deleted at this block start; a later one goes on: {ex.Message}", "CheckpointAccumulator.DeleteRetired()");
            }
        }

        private static (string Digest, long Count) Finish(LiteDatabase d, BsonDocument meta, BigInteger num, BigInteger den, long checkpoint)
        {
            var value = new BigInteger(meta["Value"].AsBinary, isUnsigned: true, isBigEndian: false);
            if (!num.IsOne || !den.IsOne)
                value = value * num % Prime * BigInteger.ModPow(den, Prime - 2, Prime) % Prime;
            var count = meta["Count"].AsInt64;
            Meta(d).Upsert(MetaDoc(value, count, checkpoint, BlockHashAt(checkpoint), updating: false));
            _through = (d, checkpoint);
            return (Digest(value), count);
        }

        // ── Taken back ──────────────────────────────────────────────────────────────────────────

        /// <summary>Test seam: the keys a kept value's update has read again.</summary>
        internal static long KeysReadForTests;
        /// <summary>Test seam: runs as an update reads each key again.</summary>
        internal static Action? KeyReadStepForTests;
        /// <summary>Test seam: the times the kept value was built whole.</summary>
        internal static long BuiltWholeForTests;

        private static (LiteDatabase? Db, long Through) _through = (null, -2);
        /// <summary>
        /// Set when the kept value is not to be used: the stores were opened (until a whole build), or the state was taken back
        /// and the value could not be dropped. The next checkpoint, or the node's start, builds it whole.
        /// </summary>
        private static volatile bool _rebuildNext;

        /// <summary>
        /// The state was taken back to block <paramref name="height"/> (a rollback's undo, a restore, a wipe): when that is below the
        /// checkpoint the kept value was brought to, the value is dropped and built whole at the next checkpoint.
        /// </summary>
        public static void StateTakenBackTo(long height)
        {
            try
            {
                var d = BtcAttestStore.Db;
                if (d == null) return;
                var (cachedDb, through) = _through;
                if (!ReferenceEquals(cachedDb, d) || through == -2)
                {
                    through = Meta(d).FindById(1)?["Through"].AsInt64 ?? -1;
                    _through = (d, through);
                }
                // Folds above the height are taken back before the next fold or the checkpoint (SettleFolds); the ones below stay.
                if (LastFold(d) is { } fold && fold["At"].AsInt64 > height)
                {
                    // Lowered, also while a taking back is under way: a deeper rollback then takes back more than it set out to.
                    var marker = Meta(d).FindById(3);
                    var undoTo = Math.Min(height, marker?["UndoTo"].AsInt64 ?? long.MaxValue);
                    if (marker == null) marker = new BsonDocument { ["_id"] = 3, ["Undoing"] = false, ["Keep"] = 0 };
                    marker["UndoTo"] = undoTo;
                    Meta(d).Upsert(marker);
                }
                // The value prepared for the fold height, brought to a block above it, goes too (its checkpoint builds the value whole).
                if (PreparedMeta(d).FindById(1) is { } prepared && prepared["Through"].AsInt64 > height) RetirePrepared(d);
                if (through <= height) return;
                Meta(d).Delete(1);
                _through = (d, -1);
            }
            catch (Exception ex)
            {
                // Never stops the rollback or restore it is part of: this process builds the value whole at its next checkpoint.
                _rebuildNext = true;
                _preparedTrusted = false;
                ErrorLogUtility.LogError($"The checkpoint set hash could not be marked for a rebuild after the state was taken back to {height}: {ex.Message}", "CheckpointAccumulator.StateTakenBackTo()");
            }
        }

        /// <summary>
        /// A contract's rows were removed: its key is checked against the state at the next checkpoint. Only while a value is
        /// kept: before the height, or once it was dropped, the next checkpoint builds it whole from the state anyway.
        /// </summary>
        public static void NoteRemoved(string tag, BsonValue key)
        {
            var d = BtcAttestStore.Db;
            if (d == null) return;
            if (Meta(d).FindById(1) != null) Removed(d).Insert(new BsonDocument { ["Tag"] = tag, ["Key"] = key });
            if (PreparedMeta(d).FindById(1) != null) d.GetCollection(PreparedRemovedCollection).Insert(new BsonDocument { ["Tag"] = tag, ["Key"] = key });
        }

        // A state repair clears and checks these tables with the other attestation tables.
        // Ordinary checkpoint changes still choose their indexes at the new height.
        internal static void WipeForReplay(LiteDatabase d, Action<string> clear)
        {
            foreach (var name in new[] { MetaCollection, ElementsCollection, UndoCollection, FoldsCollection, LaterCollection, RemovedCollection,
                         PreparedMetaCollection, PreparedElementsCollection, PreparedRemovedCollection, RetiredElementsCollection })
                clear(name);
            IndexedSources.Remove(d);
            _through = (d, -1);
            _preparedTrusted = false;
        }

        /// <summary>Drops the kept value, its elements and the noted removals, and the value prepared for the fold height (a wipe of the chain-derived state).</summary>
        public static void Wipe(LiteDatabase d)
        {
            WipeKept(d, dropElements: true);
            DropPrepared(d);
            Dropped(d, RetiredElementsCollection);
            _preparedTrusted = false;
        }

        /// <summary>Drops the kept value and the noted removals, and its elements unless they are moved aside first (<see cref="TakePrepared"/>).</summary>
        private static void WipeKept(LiteDatabase d, bool dropElements)
        {
            Meta(d).DeleteAll();
            if (dropElements) Dropped(d, ElementsCollection);
            Dropped(d, UndoCollection);
            Dropped(d, FoldsCollection);
            Dropped(d, LaterCollection);
            Removed(d).DeleteAll();
            _through = (d, -1);
        }

        /// <summary>
        /// Before the value is built whole at <paramref name="height"/>: what is kept is dropped (<see cref="Wipe"/>), and the
        /// elements to come are indexed by what the checkpoints of its rule read them again by (<see cref="Element"/>).
        /// </summary>
        private static void WipeFor(LiteDatabase d, long height)
        {
            WipeKept(d, dropElements: true);
            Elements(d).EnsureIndex(height >= Globals.CheckpointFoldHeight ? "Place" : "Bucket");
        }

        /// <summary>
        /// At a node's start, once its tip is read and before it judges, votes on or signs anything: the value is built whole
        /// from the state on disk (the one kept from before was dropped when the stores were opened, EnsureIndexes), as of the
        /// block the state is applied through, so that no block or checkpoint pays for it. Only when the next checkpoint takes
        /// the state by the set hash and the state is in order (synced, applied through the tip); otherwise, or when it fails,
        /// the next checkpoint builds it whole, as before. Never throws.
        /// </summary>
        public static void BuildAtStart()
        {
            try
            {
                var d = BtcAttestStore.Db;
                var tip = Globals.LastBlock?.Height ?? -1;
                if (d == null || tip < 0 || Globals.FinalityEpochBlocks <= 0) return;
                if (StateData.StateAppliedThrough < tip) return;                        // held for a repair, or not applied
                if (Services.StateTreiStatusService.GetStatus() is not { IsSynced: true }) return;
                var next = (tip / Globals.FinalityEpochBlocks + 1) * Globals.FinalityEpochBlocks;
                // Below the fold height, the value its first checkpoint takes is prepared too (PrepareAtStart); otherwise one left from before goes.
                var first = FirstFoldCheckpoint();
                var prepare = tip < Globals.CheckpointFoldHeight && first > tip && Active(first);
                if (!prepare) DropPrepared(d);
                if (Active(next))
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    BuiltWholeForTests++;
                    BuiltAtStartForTests++;
                    WipeFor(d, tip);
                    Build(keep: d, tip);
                    Finish(d, Meta(d).FindById(1)!, BigInteger.One, BigInteger.One, tip);
                    _rebuildNext = false;
                    LogUtility.Log($"[CheckpointAccumulator] Built the state's set hash whole at start, as of block {tip}, in {watch.ElapsedMilliseconds:N0} ms.", "CheckpointAccumulator");
                }
                if (!prepare) return;
                try { PrepareAtStart(d, tip, first); }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"The checkpoint set hash could not be prepared for checkpoint {first} at start; that checkpoint builds it whole: {ex.Message}", "CheckpointAccumulator.BuildAtStart()");
                    try { DropPrepared(d); } catch { _preparedTrusted = false; }
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The checkpoint set hash could not be built at start; the next checkpoint builds it whole: {ex.Message}", "CheckpointAccumulator.BuildAtStart()");
            }
        }

        /// <summary>Test seam: runs as the stores are opened, just before the kept value is dropped.</summary>
        internal static Action? DropKeptStepForTests;
        /// <summary>Test seam: the times the value was built at a node's start.</summary>
        internal static long BuiltAtStartForTests;

        /// <summary>
        /// When the stores are opened (at start, and after a change of chain reference): the indexes the set hash reads by are made
        /// here, on the kept collections (write height, the folds' order, the key) and on the blocks (height), so that no block's
        /// apply builds one, which on a large state takes a while on every node at once. In a block's path each is then only
        /// checked (<see cref="Source"/>). A store not open yet, or a build that fails, is made at first use instead.
        /// </summary>
        public static void EnsureIndexes(LiteDatabase db)
        {
            // The value kept from before the stores were opened is not trusted: a store's commit returns while its pages are
            // still queued in memory, so after a stop the accounts may have lost a block that a fold kept in the attestation
            // store had hashed, and the kept value would then hold a state the node no longer has. It is built whole from the
            // state as it is, at the node's start (BuildAtStart) or else at the next checkpoint: marked so before the kept
            // value is dropped, and cleared only by a whole build, so a drop that fails changes nothing.
            _rebuildNext = true;
            _preparedTrusted = false;
            try
            {
                UndoEntries(db);
                DropKeptStepForTests?.Invoke();
                Meta(db).Delete(1);
                foreach (var (tag, source, coll) in KeptSources)
                    if (source() is { } sdb) Source(sdb, coll, tag);
                EnsureBlockIndex();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The checkpoint set hash's indexes could not all be made when the stores were opened; they are made at first use: {ex.Message}", "CheckpointAccumulator.EnsureIndexes()");
            }
        }
    }
}
