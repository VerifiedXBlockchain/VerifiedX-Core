using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>
    /// What a new validator signed ahead of time for its own place on the Base list, as it gave it to this node
    /// (BaseValidatorSyncService.SeatAhead). Kept here so that a restart does not lose it: a validator that is away cannot give it again.
    /// Not chain state; each signature is checked when it is used.
    /// </summary>
    public class BaseSeatAhead
    {
        [BsonId]
        public string Id { get; set; } = "";
        public long ChangePoint { get; set; }
        /// <summary>As text: it is whatever the validator named, and a number past a long's does not read back.</summary>
        public string AdminNonce { get; set; } = "";
        public byte[] Signatures { get; set; } = Array.Empty<byte>();

        private static ILiteCollection<BaseSeatAhead> Rows => DbContext.DB_vBTC.GetCollection<BaseSeatAhead>("rsrv_base_seat_ahead");

        public static List<BaseSeatAhead> All() => Rows.FindAll().ToList();

        public static void Save(string id, long changePoint, ulong adminNonce, byte[] signatures) =>
            Rows.Upsert(new BaseSeatAhead { Id = id, ChangePoint = changePoint, AdminNonce = adminNonce.ToString(), Signatures = signatures });

        public static void Delete(string id) => Rows.Delete(id);
    }
}
