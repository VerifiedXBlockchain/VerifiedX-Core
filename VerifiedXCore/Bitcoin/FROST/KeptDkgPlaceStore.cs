using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// The places this validator keeps for creations that paid the priority fee (<see cref="Models.KeptDkgPlace"/>), in its own database: a
    /// validator that restarted knew nothing of them, others filled its places meanwhile, and once the fee counted no more it asked for it
    /// again. The creation pays once, so it went on without that validator, and ended where it had none to spare. They are few
    /// (Models.FrostSessionStorage.DkgPlaces) and last ten minutes, with a bounded number of starts between them
    /// (Models.FrostSessionStorage.MaxSavedDkgStarts), so they are one row, written as a whole. Local to the node: nothing on chain reads it.
    /// </summary>
    internal static class KeptDkgPlaceStore
    {
        internal const string Collection = "rsrv_frost_kept_dkg_places";

        /// <summary>A kept place, as <see cref="Models.KeptDkgPlace"/> holds it.</summary>
        public sealed class Place
        {
            public string KeptFor { get; set; } = "";
            public string TakenBy { get; set; } = "";
            public long TakenAt { get; set; }
            public int Starts { get; set; }
            public long PaidAt { get; set; }
            public string? SourceIp { get; set; }
            public string? ContentSigner { get; set; }
            /// <summary>The session ids of its leader's last starts here that were taken, whichever place they had, oldest first.</summary>
            public List<string> TakenStarts { get; set; } = new();
            /// <summary>And of those that were refused, for want of the fee or of a place.</summary>
            public List<string> RefusedStarts { get; set; } = new();
        }

        public sealed class Row
        {
            [BsonId] public int Id { get; set; } = 1;
            public List<Place> Places { get; set; } = new();
        }

        private static ILiteCollection<Row>? Rows() => DbContext.DB_vBTC?.GetCollection<Row>(Collection);

        internal static void Save(List<Place> places)
        {
            try { Rows()?.UpsertSafe(new Row { Places = places }); }
            catch (Exception ex) { ErrorLogUtility.LogError($"The places kept for key ceremonies could not be saved: {ex.Message}", "KeptDkgPlaceStore.Save"); }
        }

        /// <summary>The places as they were saved last. None where they cannot be read: the validator serves without them.</summary>
        internal static List<Place> Load()
        {
            try { return Rows()?.FindById(1)?.Places ?? new(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The places kept for key ceremonies could not be read: {ex.Message}", "KeptDkgPlaceStore.Load");
                return new();
            }
        }
    }
}
