using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Of each attested Bitcoin header its height, since when it is attested and its time, kept in memory beside the rows: a key made on
    /// another branch is watched from a header found by these (<see cref="BtcVaultKeys.Refusal"/>), and read from the rows each such key
    /// went through every header since the key it replaces fell due. After headers written one by one only those are read again; after any
    /// other write every one is. Node-local: it answers exactly as reading the rows does, and inside a transaction they are read.
    /// </summary>
    internal sealed class AttestedHeaderTimes
    {
        /// <summary><see cref="Time"/> is null for a header no longer active, and for one that cannot be read.</summary>
        private readonly record struct Kept(long Height, long Since, long? Time);

        private sealed class Slot
        {
            public AttestedHeaderTimes? Times;
            public StoreRoom.CollectionRevision? Writes;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, Slot> Slots = new();

        internal static void Watch(LiteDatabase db, StoreRoom.CollectionRevision writes) => Slots.GetValue(db, _ => new Slot()).Writes = writes;

        private readonly Kept[] _headers; // by height
        private readonly long _version;

        private AttestedHeaderTimes(Kept[] headers, long version) => (_headers, _version) = (headers, version);

        /// <summary>
        /// The lowest height whose header was attested at <paramref name="due"/> or later, whether it is active still or not;
        /// long.MaxValue when there is none.
        /// </summary>
        public static long FirstSince(long due, LiteDatabase? db)
        {
            var d = db ?? BtcAttestStore.Db;
            if (Shared(d) is not { } kept)
                // By the write stamp's index: a header is stamped when it is attested and only ever written again later, so
                // every header attested since the due block is among those stamped since it.
                return Rows(d).Find(x => x.LastModifiedHeight >= due).Where(x => x.AttestedAtVfxHeight >= due).Select(x => x.Height).DefaultIfEmpty(long.MaxValue).Min();
            foreach (var header in kept._headers)
                if (header.Since >= due) return header.Height;
            return long.MaxValue;
        }

        /// <summary>
        /// The lowest attested height below <paramref name="below"/>, and not below <paramref name="floor"/>, whose header and
        /// every one above it is timed at or after <paramref name="unixTime"/>: read down from <paramref name="below"/>,
        /// stopping at the first header timed before. <paramref name="below"/> when there is none.
        /// </summary>
        public static long FirstTimedFrom(long unixTime, long below, long floor, LiteDatabase? db)
        {
            var d = db ?? BtcAttestStore.Db;
            var kept = Shared(d);
            var at = kept == null ? 0 : Place(kept._headers, below - 1);
            var first = below;
            for (var h = below - 1; h >= Math.Max(floor, 0); h--, at--)
            {
                var time = kept == null ? Rows(d).FindById(h) is { } row ? TimeOf(row) : null
                    : at >= 0 && kept._headers[at].Height == h ? kept._headers[at].Time : null;
                if (!(time >= unixTime)) break;
                first = h;
            }
            return first;
        }

        private static ILiteCollection<AttestedHeaderRow> Rows(LiteDatabase db) => db.GetCollection<AttestedHeaderRow>(BtcAttestStore.Headers);

        /// <summary>Where the header of this height is; below nothing when it is not among them.</summary>
        private static int Place(Kept[] headers, long height) => Array.BinarySearch(headers, new Kept(height, 0, null), ByHeight);

        private static readonly Comparer<Kept> ByHeight = Comparer<Kept>.Create((a, b) => a.Height.CompareTo(b.Height));

        private static Kept Keep(AttestedHeaderRow row) => new(row.Height, Math.Min(row.AttestedAtVfxHeight, row.LastModifiedHeight), TimeOf(row));

        private static long? TimeOf(AttestedHeaderRow row)
        {
            if (!row.Active) return null;
            try { return NBitcoin.BlockHeader.Parse(row.Hex, NBitcoin.Network.Main).BlockTime.ToUnixTimeSeconds(); }
            catch (Exception ex) when (!StateData.IsOutOfMemory(ex)) { return null; } // out of memory says nothing of the header
        }

        /// <summary>The headers as they stand, brought up to date when they have changed since the last; null when the rows are to be read.</summary>
        private static AttestedHeaderTimes? Shared(LiteDatabase db)
        {
            // An explicit transaction has a view of its own: it takes no shared answer and leaves none.
            if (!Slots.TryGetValue(db, out var slot) || slot.Writes is not { } writes || writes.TransactionWrite.Value.HasValue || writes.Pending) return null;
            var kept = Volatile.Read(ref slot.Times);
            if (kept != null && kept._version == writes.Version) return kept;
            // The version is read before the rows: a write after it moves it on, and these are then not left for others.
            var (version, written) = kept == null ? (writes.Version, null) : writes.Since(kept._version);
            var now = new AttestedHeaderTimes(written == null ? Rows(db).FindAll().Select(Keep).OrderBy(h => h.Height).ToArray() : With(kept!._headers, written, db), version);
            if (writes.Pending || writes.Version != version) return null;
            Volatile.Write(ref slot.Times, now);
            return now;
        }

        private static Kept[] With(Kept[] headers, BsonValue[] written, LiteDatabase db)
        {
            var again = written.Select(id => id.AsInt64).Distinct().ToDictionary(height => height, height => Rows(db).FindById(height));
            return headers.Where(h => !again.ContainsKey(h.Height)).Concat(again.Values.OfType<AttestedHeaderRow>().Select(Keep)).OrderBy(h => h.Height).ToArray();
        }
    }
}
