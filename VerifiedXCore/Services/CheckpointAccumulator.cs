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
    /// noted where it is removed. A fixed share of the kept elements (one bucket of <see cref="Buckets"/>, by the checkpoint's
    /// number) is read again against the state at every checkpoint, so a row changed any other way is taken in on every node
    /// at the same checkpoint.</item>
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
        /// <summary>The elements folded in since the checkpoint the kept value was brought to (<see cref="FoldTo"/>).</summary>
        public const string FoldedCollection = "finality_commit_folded";
        /// <summary>The most keys one fold reads beyond its first height (<see cref="FoldTo"/>): more than an honest block writes.</summary>
        internal const int FoldBudget = 8_192;
        /// <summary>The seeks one read transaction of the rows' store serves (<see cref="ReadKeys"/>).</summary>
        internal const int SeeksPerReadTransaction = 2_000;
        /// <summary>Test seam: false turns the fold off (each checkpoint then reads all its epoch's keys, as before).</summary>
        internal static bool? FoldForTests;
        /// <summary>Test seams: the folds made, the keys they read, the checkpoints that took folded elements in; a step a key.</summary>
        internal static long FoldsForTests;
        internal static long KeysFoldedForTests;
        internal static long FoldsTakenInForTests;
        /// <summary>Test seams: the rows a fold read to choose its keys; a step a folded element taken in at the checkpoint.</summary>
        internal static long RowsChosenFromForTests;
        internal static Action? TakeInStepForTests;
        internal static Action? FoldStepForTests;
        /// <summary>The kept elements are read again in this many buckets, one a checkpoint.</summary>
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
        /// <summary>Raised when the canonical form of a row changes: a value of another format is built whole again.</summary>
        private const int Format = 1;
        private const string ElementDomain = "VFX_CHECKPOINT_ELEMENT_V1";

        /// <summary>The collections hashed whole at each checkpoint rather than kept: bounded, or written without a write height.</summary>
        internal static readonly string[] WholeTags = { "btcmeta", "fnvotes" };

        private static readonly BigInteger Prime = BigInteger.Pow(2, 3072) - 1103717;

        private static ILiteCollection<BsonDocument> Elements(LiteDatabase db) => db.GetCollection(ElementsCollection);
        private static ILiteCollection<BsonDocument> Meta(LiteDatabase db) => db.GetCollection(MetaCollection);
        private static ILiteCollection<BsonDocument> Removed(LiteDatabase db) => db.GetCollection(RemovedCollection);
        private static ILiteCollection<BsonDocument> Folded(LiteDatabase db) => db.GetCollection(FoldedCollection);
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
                if (done.Add(coll))
                {
                    collection.EnsureIndex("LastModifiedHeight");
                    if (CheckpointCommitment.NaturalKeyOf(tag) is { } natural) collection.EnsureIndex(natural);
                }
            }
            return collection;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, HashSet<string>> IndexedSources = new();

        /// <summary>The keys of a collection with a row written above block <paramref name="height"/>, the key as a parameter.</summary>
        private static BsonExpression WrittenAbove(long height) => BsonExpression.Create("LastModifiedHeight > @0", height);

        /// <summary>Whether the commitment of <paramref name="checkpoint"/> takes its state from the set hash.</summary>
        public static bool Active(long checkpoint) =>
            checkpoint >= Globals.CommitmentAccumulatorHeight && checkpoint >= Globals.CommitmentFormatV3Height
            && checkpoint >= Globals.CommitmentDefaultFieldsHeight;

        /// <summary>The committed collections kept in the set (every committed one but <see cref="WholeTags"/>).</summary>
        private static IEnumerable<(string Tag, Func<LiteDatabase?> Db, string Coll)> KeptSources =>
            StateSnapshotService.CommittedSources.Where(s => !WholeTags.Contains(s.Tag)).OrderBy(s => s.Tag, StringComparer.Ordinal);

        // ── The set's value ─────────────────────────────────────────────────────────────────────

        /// <summary>A key's element: null when nothing under the key is hashed (no row, or only an account row that holds nothing).</summary>
        internal static byte[]? ElementOf(string tag, BsonValue key, IEnumerable<BsonDocument> rowsUnderKey, BsonDocument? defaults)
        {
            var natural = CheckpointCommitment.NaturalKeyOf(tag);
            var emptyRows = tag == "astate" ? defaults : null;
            var omit = CheckpointCommitment.PathFieldsOf(tag);
            var rows = rowsUnderKey
                .Where(doc => emptyRows == null || !CheckpointCommitment.HoldsNothing(doc, emptyRows))
                .Select(doc => CheckpointCommitment.CanonicalRow(doc, dropId: natural != null, defaults, omit))
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToList();
            if (rows.Count == 0) return null;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(string s) { var b = Encoding.UTF8.GetBytes(s); sha.AppendData(BitConverter.GetBytes(b.Length)); sha.AppendData(b); }
            Add(ElementDomain);
            Add(tag);
            Add(CheckpointCommitment.Canonical(key));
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

        internal static string ElementId(string tag, BsonValue key) => tag + "\u0001" + CheckpointCommitment.Canonical(key);

        internal static int BucketOf(string elementId) =>
            BitConverter.ToUInt16(SHA256.HashData(Encoding.UTF8.GetBytes(elementId)), 0) % Buckets;

        /// <summary>
        /// The rows of a collection under one key: by the key field for accounts and contracts, by id otherwise. The key is passed
        /// as a parameter, not written into the query's text: a text of its own for each key is parsed and compiled anew and kept
        /// by the store for good, which made each key read slow and the memory grow with every key ever read.
        /// </summary>
        private static IEnumerable<BsonDocument> RowsUnder(ILiteCollection<BsonDocument> coll, string tag, BsonValue key)
        {
            var natural = CheckpointCommitment.NaturalKeyOf(tag);
            if (natural != null) return coll.Find(BsonExpression.Create(natural + " = @0", key)).ToList();
            var row = coll.FindById(key);
            return row == null ? Array.Empty<BsonDocument>() : new[] { row };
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
        private static (bool[] Read, byte[]?[] Old, byte[]?[] Now) ReadKeys(LiteDatabase d, LiteDatabase sdb, ILiteCollection<BsonDocument> coll, string tag, List<BsonValue> keys, BsonDocument? defaults, long kept)
        {
            var n = keys.Count;
            var keyCollation = sdb.Collation;                        // built anew each time it is asked for: asked once
            var idCollation = d.Collation;
            var ids = keys.Select(k => (BsonValue)ElementId(tag, k)).ToArray();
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
            var byId = InOrder(i => ids[i], idCollation);
            byKey.RemoveAll(i => !read[i]);
            byId.RemoveAll(i => !read[i]);
            var now = new byte[]?[n];
            var old = new byte[]?[n];
            var elements = Elements(d);

            // The rows are read by a seek a key: how many rows a collection holds is kept nowhere, and counting them walks its
            // index. The kept elements are read by a seek a key too, or in one pass from their start when they are no more than
            // ScansPerSeek a key (their number is the kept value's count): so the reads cost at most about two seeks a key.
            var elementsInOnePass = SweepForTests ?? kept <= (long)ScansPerSeek * byId.Count;
            if (elementsInOnePass) SweepsForTests++;

            var reading = sdb.BeginTrans();                              // the rows' reads in one read transaction, not one each
            try
            {
                var seeks = 0;
                foreach (var i in byKey)
                {
                    // A read transaction keeps the pages it read until it ends: it is ended and begun again every few thousand
                    // seeks, so what it holds stays small however many keys there are.
                    if (reading && ++seeks % SeeksPerReadTransaction == 0) { sdb.Rollback(); reading = sdb.BeginTrans(); }
                    var rows = RowsUnder(coll, tag, keys[i]).ToList();
                    RowsVisitedForTests += rows.Count;
                    now[i] = ElementOf(tag, keys[i], rows, defaults);
                }
            }
            finally { if (reading) sdb.Rollback(); }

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
            return (read, old, now);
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
        private static IEnumerable<(BsonValue Key, List<BsonDocument> Rows)> RowsByKey(LiteDatabase db, ILiteCollection<BsonDocument> coll, string tag, string natural)
        {
            var collation = db.Collation;
            IEnumerable<(BsonValue, List<BsonDocument>)> Exactly(List<BsonDocument> alike) =>
                alike.GroupBy(d => CheckpointCommitment.Canonical(d[natural]), StringComparer.Ordinal).Select(g => (g.First()[natural], g.ToList()));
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
            foreach (var group in Exactly(alike)) yield return group;
        }

        // ── From scratch ───────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The set's digest and element count from the state now, built whole and kept nowhere: what the kept value must equal.
        /// </summary>
        public static (string Digest, long Count) FromScratch() => Build(keep: null);

        private static (string Digest, long Count) Build(LiteDatabase? keep)
        {
            var value = BigInteger.One;
            long count = 0;
            var batch = new List<BsonDocument>();
            void Flush() { if (keep != null && batch.Count > 0) { Elements(keep).InsertBulk(batch); batch.Clear(); } }
            foreach (var (tag, sourceDb, collName) in KeptSources)
            {
                var db = sourceDb() ?? throw new NodeStateFaultException($"the state database of '{tag}' is not open, so the checkpoint commitment cannot be built");
                var defaults = CheckpointCommitment.DefaultFields(tag, db);
                var coll = Source(db, collName, tag);
                IEnumerable<(BsonValue Key, List<BsonDocument> Rows)> groups;
                if (CheckpointCommitment.NaturalKeyOf(tag) is { } natural)
                    groups = RowsByKey(db, coll, tag, natural);
                else
                    groups = HashedRows(coll.FindAll(), tag).Select(d => (d["_id"], new List<BsonDocument> { d }));
                foreach (var (key, rows) in groups)
                {
                    var element = ElementOf(tag, key, rows, defaults);
                    if (element == null) continue;
                    value = MulMod(value, Widen(element));
                    count++;
                    if (keep == null) continue;
                    var id = ElementId(tag, key);
                    batch.Add(new BsonDocument { ["_id"] = id, ["Hash"] = element, ["Bucket"] = BucketOf(id), ["Tag"] = tag, ["Key"] = key });
                    if (batch.Count >= 5_000) Flush();
                }
            }
            Flush();
            if (keep != null) Meta(keep).Upsert(MetaDoc(value, count));
            return (Digest(value), count);
        }

        // ── Kept ────────────────────────────────────────────────────────────────────────────────

        private static BsonDocument MetaDoc(BigInteger value, long count, long through = -1, string throughHash = "", bool updating = true) => new()
        {
            ["_id"] = 1,
            ["Format"] = Format,
            ["Through"] = through,
            ["ThroughHash"] = throughHash,
            ["Updating"] = updating,
            ["Value"] = value.ToByteArray(isUnsigned: true, isBigEndian: false),
            ["Count"] = count,
        };

        private static string BlockHashAt(long height) => BlockchainData.GetBlockByHeight(height)?.Hash ?? "";

        /// <summary>Why the kept value cannot be brought to <paramref name="checkpoint"/> from where it is, or null.</summary>
        private static string? NotUsable(BsonDocument? meta, long checkpoint)
        {
            if (meta == null) return "none is kept";
            if (meta["Format"].AsInt32 != Format) return "it is of another format";
            if (meta["Updating"].AsBoolean) return "an update of it did not finish";
            var through = meta["Through"].AsInt64;
            if (through < 0 || through > checkpoint) return $"it was brought to block {through}";
            if (meta["ThroughHash"].AsString != BlockHashAt(through)) return $"block {through} it was brought to is no longer on the chain";
            return null;
        }

        /// <summary>
        /// The set's digest and element count at <paramref name="checkpoint"/> (the state through it, as the next block starts),
        /// the kept value brought to it, or built whole when it cannot be. Throws when the state cannot be read: the block's
        /// application then fails, as for any consensus state.
        /// </summary>
        public static (string Digest, long Count) BringTo(long checkpoint, LiteDatabase? db = null)
        {
            var d = db ?? BtcAttestStore.Db ?? throw new NodeStateFaultException("the attestation database is not open");
            var meta = Meta(d).FindById(1);
            if ((_rebuildNext ? "the state was taken back since it was kept" : NotUsable(meta, checkpoint)) is { } why)
            {
                if (meta != null || checkpoint > Globals.CommitmentAccumulatorHeight)
                    LogUtility.Log($"[CheckpointAccumulator] Building the state's set hash whole at checkpoint {checkpoint}: {why}.", "CheckpointAccumulator");
                BuiltWholeForTests++;
                Wipe(d);
                Build(keep: d);
                _rebuildNext = false;
                meta = Meta(d).FindById(1)!;
                return Finish(d, meta, BigInteger.One, BigInteger.One, checkpoint);
            }

            var through = meta!["Through"].AsInt64;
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
            var upserts = new List<BsonDocument>();                         // the folded elements taken in, one a collation class
            void Flush()
            {
                if (upserts.Count > 0) { elements.Upsert(upserts); upserts.Clear(); }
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

            void Refresh(string tag, ILiteCollection<BsonDocument> coll, BsonValue key, BsonDocument? defaults, bool healing)
            {
                KeyReadStepForTests?.Invoke();
                Flush();
                var id = ElementId(tag, key);
                var kept = elements.FindById(id);
                Apply(tag, key, id, kept?["Hash"].AsBinary, ElementOf(tag, key, RowsUnder(coll, tag, key), defaults), healing);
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
                    var element = new BsonDocument { ["_id"] = id, ["Hash"] = now, ["Bucket"] = BucketOf(id), ["Tag"] = tag, ["Key"] = key };
                    if (!held) elements.Upsert(element);
                    else (old != null ? updates : inserts).Add(element);  // a kept one under the collation's id, or none: as Upsert would

                }
                else elements.Delete(id);
                Wrote();
            }

            try
            {
                // The elements folded in through the epoch's blocks go into the kept ones first; the value is then that of the block
                // they were folded to, and the rest of this update is the one it was from there (see FoldTo).
                if (FoldedUsable(d, meta, checkpoint) is { } folded)
                {
                    // In bulk, a batch at a time: the folded elements are one a collation class, as they are kept by id.
                    foreach (var e in Folded(d).FindAll().ToList())
                    {
                        TakeInStepForTests?.Invoke();
                        var id = e["_id"];
                        if (e["Hash"].IsNull) elements.Delete(id);
                        else upserts.Add(new BsonDocument { ["_id"] = id, ["Hash"] = e["Hash"], ["Bucket"] = BucketOf(id.AsString), ["Tag"] = e["Tag"], ["Key"] = e["Key"] });
                        Wrote();
                    }
                    Flush();
                    num = new BigInteger(folded["Num"].AsBinary, isUnsigned: true, isBigEndian: false);
                    den = new BigInteger(folded["Den"].AsBinary, isUnsigned: true, isBigEndian: false);
                    count += folded["Delta"].AsInt64;
                    through = folded["Folded"].AsInt64;
                    FoldsTakenInForTests++;
                }
                Meta(d).Delete(2);                                           // used, or of no use: the next epoch folds anew

                var sources = KeptSources.ToDictionary(s => s.Tag, s => s, StringComparer.Ordinal);
                foreach (var (tag, sourceDb, collName) in sources.Values)
                {
                    var sdb = sourceDb() ?? throw new NodeStateFaultException($"the state database of '{tag}' is not open, so checkpoint {checkpoint}'s commitment cannot be computed");
                    var coll = Source(sdb, collName, tag);
                    var defaults = CheckpointCommitment.DefaultFields(tag, sdb);
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    var keys = coll.Find(WrittenAbove(through)).Select(doc => KeyOf(doc, tag)).ToList() // the keys, not the rows
                        .Where(key => seen.Add(CheckpointCommitment.Canonical(key))).ToList();
                    var (read, olds, nows) = ReadKeys(d, sdb, coll, tag, keys, defaults, count);
                    var (pn, pd) = Products(read, olds, nows);
                    (num, den) = (MulMod(num, pn), MulMod(den, pd));
                    for (var i = 0; i < keys.Count; i++)
                    {
                        if (read[i])
                        {
                            KeyReadStepForTests?.Invoke();
                            Apply(tag, keys[i], ElementId(tag, keys[i]), olds[i], nows[i], healing: false, held: true);
                        }
                        else
                        {
                            KeysReadAloneForTests++;
                            Refresh(tag, coll, keys[i], defaults, healing: false);
                        }
                    }
                }

                Flush();
                // The keys whose rows were removed (a contract's), each checked against the state now.
                var removed = Removed(d);
                foreach (var r in removed.FindAll().ToList())
                {
                    if (sources.TryGetValue(r["Tag"].AsString, out var s) && s.Db() is { } sdb)
                        Refresh(s.Tag, Source(sdb, s.Coll, s.Tag), r["Key"], CheckpointCommitment.DefaultFields(s.Tag, sdb), healing: false);
                    removed.Delete(r["_id"]);
                    Wrote();
                }

                // One bucket of the kept elements read again against the state: a row changed or removed without a write height
                // is taken in on every node at this checkpoint.
                var bucket = (int)((checkpoint / Math.Max(1, Globals.FinalityEpochBlocks)) % Buckets);
                foreach (var e in elements.Find(Query.EQ("Bucket", bucket)).ToList())
                {
                    if (!sources.TryGetValue(e["Tag"].AsString, out var s) || s.Db() is not { } sdb) continue;
                    Refresh(s.Tag, Source(sdb, s.Coll, s.Tag), e["Key"], CheckpointCommitment.DefaultFields(s.Tag, sdb), healing: true);
                }
                Flush();
                if (inTransaction) d.Commit();
            }
            catch
            {
                if (inTransaction) d.Rollback();
                throw;
            }

            meta["Count"] = count;
            return Finish(d, meta, num, den, checkpoint);
        }

        // ── Folded through the epoch ─────────────────────────────────────────────────────────────

        /// <summary>
        /// The record of the elements folded in since the kept value's checkpoint, when it can be used to bring that value to
        /// <paramref name="height"/>: made from that very value (its checkpoint and block), folded to a block still on the chain
        /// and not above <paramref name="height"/>. Else null: the folded elements are then of no use.
        /// </summary>
        private static BsonDocument? FoldedUsable(LiteDatabase d, BsonDocument meta, long height)
        {
            var folded = Meta(d).FindById(2);
            if (folded == null) return null;
            var at = folded["Folded"].AsInt64;
            if (folded["Base"].AsInt64 != meta["Through"].AsInt64 || folded["BaseHash"].AsString != meta["ThroughHash"].AsString) return null;
            if (at < meta["Through"].AsInt64 || at > height || folded["FoldedHash"].AsString != BlockHashAt(at)) return null;
            return folded;
        }

        /// <summary>
        /// At the start of the block after <paramref name="height"/>, when that is not a checkpoint: the keys written since the
        /// last fold are folded into the set hash's next value apart from the kept one, so that the checkpoint has only the last
        /// blocks' keys left to read. Each key's element now is kept in <see cref="FoldedCollection"/> beside the kept elements,
        /// which stay those of the checkpoint, and the products of the elements folded in and out, and the change in their
        /// number, in the record beside the kept value (_id 2). A key folded twice divides out the element it folded in before
        /// and multiplies in its new one, so the products are those of its element at the checkpoint before and its last one:
        /// the value at the checkpoint is the one the checkpoint's update alone gives (the value is a product modulo a prime, in
        /// any order). Each fold is one transaction of the store, so a stop leaves the one before. The keys are read in the order
        /// the checkpoint's update reads them (by write height, then as the store gives them), the earliest written first: the
        /// first height whatever its number of keys, the later ones while they stay within <see cref="FoldBudget"/>. Removal notes
        /// are left to the checkpoint. Only a state applied in full through the block is folded. Anything that makes the record of
        /// no use (the state taken back below the block it was folded to, that block replaced, the kept value built whole or
        /// dropped) leaves the checkpoint to read every key of its epoch, as without folds. Never throws: a fold that fails is
        /// dropped the same way.
        /// </summary>
        public static void FoldTo(long height, LiteDatabase? db = null)
        {
            if (FoldForTests == false) return;
            LiteDatabase? d = null;
            try
            {
                d = db ?? BtcAttestStore.Db;
                if (d == null) return;
                // Only a state applied in full through the block: an incomplete one is not folded, and the fold then never stands
                // above the applied height, so every taking back below it reaches StateTakenBackTo.
                if (StateData.StateAppliedThrough < height) return;
                var meta = Meta(d).FindById(1);
                if (_rebuildNext || NotUsable(meta, height) != null) return;     // the checkpoint builds it whole
                var through = meta!["Through"].AsInt64;
                if (height <= through) return;
                var folded = FoldedUsable(d, meta, height);
                if (folded == null)
                {
                    d.DropCollection(FoldedCollection);
                    folded = new BsonDocument
                    {
                        ["_id"] = 2, ["Base"] = through, ["BaseHash"] = meta["ThroughHash"].AsString, ["Folded"] = through,
                        ["FoldedHash"] = meta["ThroughHash"].AsString, ["Num"] = BigInteger.One.ToByteArray(isUnsigned: true, isBigEndian: false),
                        ["Den"] = BigInteger.One.ToByteArray(isUnsigned: true, isBigEndian: false), ["Delta"] = 0L,
                    };
                }
                var from = folded["Folded"].AsInt64;
                if (from >= height) return;

                // The keys written above the last fold, by write height, and the highest block whose keys all fit the budget.
                var sources = KeptSources.ToList();
                // What is read to choose is bounded too: each source's rows come by write height (the index's order), and a
                // source stops after the budget at the end of a height, so no more than the budget and one height's rows are read
                // from it; the fold then goes no higher than the last height every source was read through.
                var written = new List<(long Height, int Source, BsonValue Key)>();
                var readThrough = height;
                for (var s = 0; s < sources.Count; s++)
                {
                    var sdb = sources[s].Db() ?? throw new NodeStateFaultException($"the state database of '{sources[s].Tag}' is not open");
                    var taken = 0;
                    var last = from;
                    foreach (var doc in Source(sdb, sources[s].Coll, sources[s].Tag).Find(WrittenAbove(from)))
                    {
                        var at = doc["LastModifiedHeight"].AsInt64;
                        if (at > height) break;
                        if (taken >= FoldBudget && at != last) { readThrough = Math.Min(readThrough, last); break; }
                        written.Add((at, s, KeyOf(doc, sources[s].Tag)));
                        (taken, last) = (taken + 1, at);
                    }
                    RowsChosenFromForTests += taken;
                }
                // In order of write height, and within one height in the order the store gives them, source by source: the order
                // the checkpoint's update reads them in, which decides the element of keys the collation takes as one (a stable
                // sort; List.Sort is not).
                written = written.OrderBy(w => w.Height).ToList();
                // The first height is folded whatever its number of keys (the checkpoint would read them anyway); later ones only
                // while the keys stay within the budget.
                written = written.Where(w => w.Height <= readThrough).ToList();
                var to = written.Count <= FoldBudget ? readThrough : from;
                for (var i = 0; i < written.Count && written.Count > FoldBudget; i++)
                {
                    if (i + 1 < written.Count && written[i + 1].Height == written[i].Height) continue;
                    if (i + 1 > FoldBudget && to > from) break;
                    to = written[i].Height;
                }

                var num = new BigInteger(folded["Num"].AsBinary, isUnsigned: true, isBigEndian: false);
                var den = new BigInteger(folded["Den"].AsBinary, isUnsigned: true, isBigEndian: false);
                var delta = folded["Delta"].AsInt64;
                var elements = Elements(d);
                var kept = Folded(d);
                var began = d.BeginTrans();
                try
                {
                    void Fold(string tag, ILiteCollection<BsonDocument> coll, BsonValue key, BsonDocument? defaults)
                    {
                        KeysFoldedForTests++;
                        FoldStepForTests?.Invoke();
                        var id = ElementId(tag, key);
                        var mine = kept.FindById(id);
                        var old = mine != null ? (mine["Hash"].IsNull ? null : mine["Hash"].AsBinary) : elements.FindById(id)?["Hash"].AsBinary;
                        var now = ElementOf(tag, key, RowsUnder(coll, tag, key), defaults);
                        if (old != null && now != null && old.AsSpan().SequenceEqual(now)) return;
                        if (old == null && now == null) return;
                        if (old != null) { den = MulMod(den, Widen(old)); delta--; }
                        if (now != null) { num = MulMod(num, Widen(now)); delta++; }
                        kept.Upsert(new BsonDocument { ["_id"] = id, ["Hash"] = now == null ? BsonValue.Null : new BsonValue(now), ["Tag"] = tag, ["Key"] = key });
                    }

                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    var byTag = new Dictionary<int, (ILiteCollection<BsonDocument> Coll, BsonDocument? Defaults)>();
                    foreach (var (at, s, key) in written)
                    {
                        if (at > to) break;
                        var tag = sources[s].Tag;
                        if (!seen.Add(tag + "\u0001" + CheckpointCommitment.Canonical(key))) continue;
                        if (!byTag.TryGetValue(s, out var src))
                        {
                            var sdb = sources[s].Db()!;
                            byTag[s] = src = (Source(sdb, sources[s].Coll, tag), CheckpointCommitment.DefaultFields(tag, sdb));
                        }
                        Fold(tag, src.Coll, key, src.Defaults);
                    }
                    // The removal notes are left to the checkpoint: it reads each against the kept elements once the folded ones
                    // are in, so the element a removed key was last folded to is divided out there.

                    folded["Folded"] = to;
                    folded["FoldedHash"] = BlockHashAt(to);
                    folded["Num"] = num.ToByteArray(isUnsigned: true, isBigEndian: false);
                    folded["Den"] = den.ToByteArray(isUnsigned: true, isBigEndian: false);
                    folded["Delta"] = delta;
                    Meta(d).Upsert(folded);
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
                ErrorLogUtility.LogError($"Block {height + 1}: the checkpoint set hash could not be folded to block {height}, so the next checkpoint reads all its epoch's keys: {ex.Message}", "CheckpointAccumulator.FoldTo()");
                try { d?.GetCollection(MetaCollection).Delete(2); }
                catch (Exception dropFailed) { ErrorLogUtility.LogError($"The fold's record could not be dropped either: {dropFailed.Message}", "CheckpointAccumulator.FoldTo()"); }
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
        /// <summary>Set when the state was taken back and the kept value could not be dropped: built whole at the next checkpoint.</summary>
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
                // Folds above the height are of no use: the checkpoint reads every key of its epoch again.
                if (Meta(d).FindById(2) is { } folded && folded["Folded"].AsInt64 > height) Meta(d).Delete(2);
                if (through <= height) return;
                Meta(d).Delete(1);
                _through = (d, -1);
            }
            catch (Exception ex)
            {
                // Never stops the rollback or restore it is part of: this process builds the value whole at its next checkpoint.
                _rebuildNext = true;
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
            if (d == null || Meta(d).FindById(1) == null) return;
            Removed(d).Insert(new BsonDocument { ["Tag"] = tag, ["Key"] = key });
        }

        /// <summary>Drops the kept value, its elements and the noted removals (a wipe of the chain-derived state).</summary>
        public static void Wipe(LiteDatabase d)
        {
            Meta(d).DeleteAll();
            d.DropCollection(ElementsCollection);
            d.DropCollection(FoldedCollection);
            Elements(d).EnsureIndex("Bucket");
            Removed(d).DeleteAll();
            _through = (d, -1);
        }

        public static void EnsureIndexes(LiteDatabase db) => Elements(db).EnsureIndex("Bucket");
    }
}
