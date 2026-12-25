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

        internal static void Delete(int row)
        {
            if (row == 0) return;
            try { Rows()?.DeleteSafe(row); }
            catch (Exception ex) { ErrorLogUtility.LogError($"A key ceremony start could not be deleted: {ex.Message}", "UsedDkgStartStore.Delete"); }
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
