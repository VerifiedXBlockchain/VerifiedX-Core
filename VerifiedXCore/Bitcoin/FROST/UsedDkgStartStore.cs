using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// The key ceremony starts this validator took or refused (<see cref="Models.FrostSessionStorage.NoteDkgStart(string, long, string?)"/>,
    /// <see cref="Models.FrostSessionStorage.NoteDkgStartAskedForFee"/>), in its own database: a validator that restarted knew none of them, and a
    /// copy of a used one, sent on by a participant, took the place its leader had paid for. A row for each, written when the start is noted
    /// and deleted when it is dropped from memory, so there are never more than are known there and a start costs the same however many
    /// there are. Local to the node: nothing on chain reads it.
    /// </summary>
    internal static class UsedDkgStartStore
    {
        internal const string Collection = "rsrv_frost_used_dkg_starts";

        public sealed class Start
        {
            [BsonId] public int Id { get; set; }
            public string SessionId { get; set; } = "";
            /// <summary>Its leader, null where the start named none.</summary>
            public string? Leader { get; set; }
            public long At { get; set; }
            /// <summary>The time that one taken names.</summary>
            public long NamesTime { get; set; }
            /// <summary>The key that signed it in full, of one refused for want of the fee or of a place. Null for one taken.</summary>
            public string? RefusedSigner { get; set; }
            /// <summary>What the leader of a refused one held on chain then.</summary>
            public decimal Holds { get; set; }
            /// <summary>Nothing was known here of a refused one when it was given up.</summary>
            public bool Unknown { get; set; }
        }

        private static ILiteCollection<Start>? Rows() => DbContext.DB_vBTC?.GetCollection<Start>(Collection);

        /// <summary>Writes a start down, and gives its row: 0 where it could not be written, and is known until this validator stops.</summary>
        internal static int Add(Start start)
        {
            try { return Rows()?.InsertSafe(start) is { IsInt32: true } row ? row.AsInt32 : 0; }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"A key ceremony start could not be saved: {ex.Message}", "UsedDkgStartStore.Add");
                return 0;
            }
        }

        /// <summary>Writes a start down in place of what its row holds, and gives the row it is in.</summary>
        internal static int Replace(int row, Start start)
        {
            try
            {
                start.Id = row;
                if (row != 0 && Rows()?.UpdateSafe(start) == true) return row;
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"A key ceremony start could not be changed: {ex.Message}", "UsedDkgStartStore.Replace"); return row; }
            start.Id = 0;
            return Add(start);
        }

        /// <summary>
        /// Returns once the starts and the kept places written so far are on disk, for a start that is about to be answered: one that a kill or a
        /// power cut took back would be new after the restart, and a copy of it would be taken. Waited for outside the locks they are noted
        /// under. Where the disk does not keep up the answer is given all the same, as for a start that could not be written.
        /// </summary>
        internal static void WaitUntilOnDisk()
        {
            if (DbContext.DB_vBTC is { } db && StoreCheckpoint.OnDisk(db) is { } why)
                ErrorLogUtility.LogError($"A key ceremony start is not known to be on disk: {why}.", "UsedDkgStartStore.WaitUntilOnDisk");
        }

        /// <summary>The rows that one transaction deletes. Deleted one by one, each writes every page it touches: thousands past their time together wrote the log full within a moment.</summary>
        internal const int DeletedTogether = 2_000;
        /// <summary>Test seam: runs after each transaction of <see cref="Delete"/>.</summary>
        internal static Action? AfterDeleteForTests;

        /// <summary>
        /// Deletes the rows of starts that are known no more, <see cref="DeletedTogether"/> to a transaction. Where this validator stops between two,
        /// or one fails, the rows left are read at the next start: those past their time are deleted then, and one forgotten for room is known once
        /// more, so it is refused as before.
        /// </summary>
        internal static void Delete(IEnumerable<int> rows)
        {
            foreach (var some in rows.Where(row => row != 0).Chunk(DeletedTogether))
            {
                try { Rows()?.DeleteManySafe(DbQuery.In("_id", some.Select(row => new BsonValue(row)))); }
                catch (Exception ex) { ErrorLogUtility.LogError($"{some.Length} key ceremony start(s) could not be deleted: {ex.Message}", "UsedDkgStartStore.Delete"); }
                AfterDeleteForTests?.Invoke();
            }
        }

        internal const string ForgottenCollection = "rsrv_frost_forgotten_dkg_starts";

        /// <summary>
        /// Up to which time the starts of the leaders that share an entry are refused, since some of them were forgotten at the limit of all
        /// (<see cref="Models.FrostSessionStorage.MaxSeenDkgStarts"/>): one row for an entry, so never more than there are entries, and one for the key they go by.
        /// </summary>
        public sealed class Forgotten
        {
            /// <summary>The entry, counted from one (the database numbers a row 0 itself), or <see cref="KeyRow"/>.</summary>
            [BsonId] public int Id { get; set; }
            public long UpTo { get; set; }
            public byte[]? Key { get; set; }
        }
        private const int KeyRow = -1;

        private static ILiteCollection<Forgotten>? ForgottenRows() => DbContext.DB_vBTC?.GetCollection<Forgotten>(ForgottenCollection);

        /// <summary>
        /// The key that says which entry a leader has, the same after a restart. Where its row holds none, or something else, a new one is written
        /// there, and the times go: whose they are went with the key before it. Where the database cannot be read or written, one for as long as this validator runs.
        /// </summary>
        internal static byte[] ForgottenKey()
        {
            try
            {
                // As the database has it: read as a row of this class, one that holds something else fails like a database that cannot be read.
                if (DbContext.DB_vBTC?.GetCollection(ForgottenCollection).FindById(KeyRow)?["Key"] is { IsBinary: true, AsBinary: { Length: > 0 } known }) return known;
                var made = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                ForgottenRows()?.DeleteAllSafe();
                ForgottenRows()?.UpsertSafe(new Forgotten { Id = KeyRow, UpTo = long.MaxValue, Key = made });
                return made;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The key of the forgotten key ceremony starts could not be kept: {ex.Message}", "UsedDkgStartStore.ForgottenKey");
                return System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            }
        }

        internal static void SaveForgotten(int entry, long upTo)
        {
            try { ForgottenRows()?.UpsertSafe(new Forgotten { Id = entry + 1, UpTo = upTo }); }
            catch (Exception ex) { ErrorLogUtility.LogError($"The time of forgotten key ceremony starts could not be saved: {ex.Message}", "UsedDkgStartStore.SaveForgotten"); }
        }

        /// <summary>The entries that are written down. Those of a time before <paramref name="since"/>, when no start is taken any more, are deleted. None where they cannot be read.</summary>
        internal static List<(int Entry, long UpTo)> LoadForgotten(long since)
        {
            try
            {
                ForgottenRows()?.DeleteManySafe(DbQuery.LT("UpTo", since));
                return ForgottenRows()?.FindAll().Where(row => row.Id != KeyRow).Select(row => (row.Id - 1, row.UpTo)).ToList() ?? new();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The times of forgotten key ceremony starts could not be read: {ex.Message}", "UsedDkgStartStore.LoadForgotten");
                return new();
            }
        }

        /// <summary>The starts that are written down, oldest first. None where they cannot be read: the validator serves without them.</summary>
        internal static List<Start> Load()
        {
            try { return Rows()?.FindAll().OrderBy(s => s.At).ThenBy(s => s.Id).ToList() ?? new(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The key ceremony starts could not be read: {ex.Message}", "UsedDkgStartStore.Load");
                return new();
            }
        }
    }
}
