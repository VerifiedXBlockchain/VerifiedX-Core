using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Models
{
    /// <summary>
    /// This wallet's own record of a transaction sent through this node, and what the peers answered (TransactionData.RelayOwnHeard), so
    /// that it can be asked for later and after a restart (<see cref="TransactionLookUp"/>). Not chain state: in no snapshot, and read
    /// by no rule. A fault of it is logged and never in the way of the send.
    /// </summary>
    public class SendRecord
    {
        public const string CollectionName = "rsrv_send_records";
        internal const long KeptSeconds = 30 * 24 * 60 * 60;

        /// <summary>The transaction's hash.</summary>
        [BsonId] public string Id { get; set; } = "";
        public TransactionType TransactionType { get; set; }
        /// <summary>The transaction's own time, which bounds the blocks that can hold it.</summary>
        public long Timestamp { get; set; }
        /// <summary>When it was first sent from here (or made and not sent), and when the peers' last answers came; 0 for none yet.</summary>
        public long SentAt { get; set; }
        public long HeardAt { get; set; }
        /// <summary>The peers are being asked. Set with no send of it <see cref="UnderWay"/>: what they answered was never heard, as this node stopped.</summary>
        public bool Asking { get; set; }
        /// <summary>On some send of it a peer was silent, was not asked in time or was only pushed it: a later refusal by the others does not say that nobody has it.</summary>
        public bool MayHaveReached { get; set; }
        /// <summary>The peers' answers on the last send on which there was anybody to ask; one that took it stays.</summary>
        public int Took { get; set; }
        public int Refused { get; set; }
        public int Unanswered { get; set; }
        public int PushedToInbound { get; set; }
        public int NotAsked { get; set; }
        /// <summary>Why it was made and not sent to anybody; null once it is sent.</summary>
        public string? WhyNotSent { get; set; }

        [BsonIgnore] public P2PClient.RelayAnswers Answers => new(Took, Refused, Unanswered, PushedToInbound, NotAsked);

        /// <summary>What all its sends come to, in one of the words of an answer to a send (RelayAnswers.Status, NotRelayedNote.NotSent).</summary>
        [BsonIgnore] public string Status => WhyNotSent != null ? TransactionData.NotRelayedNote.NotSent
            : Took > 0 ? P2PClient.RelayAnswers.TakenByPeers
            : Asking || MayHaveReached ? P2PClient.RelayAnswers.Unknown
            : Answers.Status;

        private static readonly object _write = new();
        /// <summary>How many sends of each are under way in this process: one that waits for two minutes or more goes out twice in one pass (MempoolBroadcastService.ToSend). Under <see cref="_write"/>.</summary>
        private static readonly Dictionary<string, int> UnderWay = new();
        private static long _prunedAtMs = long.MinValue;

        private static ILiteCollection<SendRecord> Rows(LiteDatabase? db = null) => (db ?? DbContext.DB_Wallet).GetCollection<SendRecord>(CollectionName);

        internal static void EnsureIndexes(LiteDatabase db) => Rows(db).EnsureIndex(nameof(SentAt), "$.SentAt");

        internal static SendRecord? Of(string hash) => Rows().FindById(hash);

        /// <summary>It goes out to the peers now, for the first time or again.</summary>
        internal static void Sending(Transaction tx) => Write(tx.Hash, () =>
        {
            var row = Of(tx.Hash) ?? New(tx);
            row.MayHaveReached |= row.Asking && UnderWay[tx.Hash] == 1; // an earlier send of it whose answers were lost: this one alone is under way
            (row.Asking, row.WhyNotSent) = (true, null);
            return row;
        }, sends: 1);

        /// <summary>What the peers answered it; null when asking them failed. To be called once for each <see cref="Sending"/>.</summary>
        internal static void Heard(string hash, P2PClient.RelayAnswers? answers) => Write(hash, () =>
        {
            if (Of(hash) is not { } row) return null;
            row.Asking = UnderWay.ContainsKey(hash);
            if (answers == null) { row.MayHaveReached = true; return row; }
            row.HeardAt = TimeUtil.GetTime();
            row.MayHaveReached |= answers.Took == 0 && answers.Status == P2PClient.RelayAnswers.Unknown;
            if (row.Took == 0 && answers.Status != P2PClient.RelayAnswers.HeldHere)
                (row.Took, row.Refused, row.Unanswered, row.PushedToInbound, row.NotAsked) = (answers.Took, answers.Refused, answers.Unanswered, answers.PushedToInbound, answers.NotAsked);
            return row;
        }, sends: -1);

        /// <summary>It was made and not sent to anybody. One that was sent before stays what it was.</summary>
        internal static void NotSent(Transaction tx, string why) => Write(tx.Hash, () =>
        {
            var row = Of(tx.Hash);
            if (row is { WhyNotSent: null }) return null;
            row ??= New(tx);
            row.WhyNotSent = why;
            return row;
        });

        /// <summary>Whether it was sent from here and no peer is known to have it: a send of it again hears the peers again.</summary>
        internal static bool WaitsForAPeer(string hash)
        {
            try { return Of(hash) is { WhyNotSent: null, Took: 0 }; }
            catch (Exception ex) { ErrorLogUtility.LogError($"The record of the send of {hash} could not be read: {ex.Message}", "SendRecord.WaitsForAPeer()"); return false; }
        }

        private static SendRecord New(Transaction tx) =>
            new() { Id = tx.Hash, TransactionType = tx.TransactionType, Timestamp = tx.Timestamp, SentAt = TimeUtil.GetTime() };

        private static void Prune()
        {
            var now = Environment.TickCount64;
            if (_prunedAtMs != long.MinValue && now - _prunedAtMs < 60 * 60 * 1000) return;
            _prunedAtMs = now;
            Rows().DeleteMany(DbQuery.LT(nameof(SentAt), TimeUtil.GetTime() - KeptSeconds));
        }

        internal static void PruneAgainForTests() => _prunedAtMs = long.MinValue;

        /// <param name="sends">1 as a send of it begins and -1 as it ends: counted also where the record cannot be written.</param>
        private static void Write(string? hash, Func<SendRecord?> change, int sends = 0)
        {
            if (string.IsNullOrEmpty(hash)) return;
            using var unit = DbBackgroundWork.Enter();
            try
            {
                lock (_write)
                {
                    if (UnderWay.GetValueOrDefault(hash) + sends is > 0 and var underWay) UnderWay[hash] = underWay;
                    else UnderWay.Remove(hash);
                    if (!unit.Entered) return; // the stores are being closed
                    Prune(); // whichever way a row is written: a node that only refuses its sends keeps them no longer either
                    if (change() is { } row) Rows().Upsert(row);
                }
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"The record of the send of {hash} could not be kept: {ex.Message}", "SendRecord.Write()"); }
        }
    }
}
