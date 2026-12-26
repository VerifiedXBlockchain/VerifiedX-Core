using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.Extensions
{
    /// <summary>
    /// Typed overloads of the DbExtensions *Safe write methods for the two diff-tracked state treis and the reserve
    /// transaction rows.
    /// C# overload resolution prefers a non-generic method over a generic one, so EVERY existing
    /// and future call site that writes an AccountStateTrei or SmartContractStateTrei through the
    /// *Safe extensions automatically lands here and gets its <c>LastModifiedHeight</c> stamped
    /// with <see cref="StateWriteContext.StampHeight"/> — no per-call-site conversion needed, and
    /// no way for a new write site to silently skip stamping (any file that can call UpdateSafe
    /// already imports this namespace).
    ///
    /// StateSnapshotService relies on these stamps to diff-copy only changed records into
    /// snapshot slots. Deletions are handled separately via <see cref="StateTombstone"/>
    /// (see SmartContractStateTrei.DeleteSmartContract).
    /// </summary>
    public static class StateTreiStampExtensions
    {
        private static AccountStateTrei Stamp(AccountStateTrei entity)
        {
            entity.LastModifiedHeight = StateWriteContext.WriteHeight;
            return entity;
        }

        // A contract row's token name and ticker are held to their limits here, where every change a transaction makes to a row
        // is written: at StatusHeight, which is the same block for a settlement made live and in a rebuild.
        private static SmartContractStateTrei Stamp(SmartContractStateTrei entity)
        {
            entity.LastModifiedHeight = StateWriteContext.WriteHeight;
            entity.TokenDetails?.BoundText(StateWriteContext.StatusHeight);
            return entity;
        }

        private static ReserveTransactions Stamp(ReserveTransactions entity)
        {
            entity.LastModifiedHeight = StateWriteContext.WriteHeight;
            return entity;
        }

        private static IEnumerable<ReserveTransactions> Stamp(IEnumerable<ReserveTransactions> entities)
        {
            var h = StateWriteContext.WriteHeight;
            foreach (var e in entities)
            {
                e.LastModifiedHeight = h;
                yield return e;
            }
        }

        private static bool RecordStatus(bool updated, ReserveTransactions row)
        {
            if (updated) ReserveStatusChange.Record(row);
            return updated;
        }

        private static void RecordStatuses(IEnumerable<ReserveTransactions> rows)
        {
            foreach (var row in rows) ReserveStatusChange.Record(row);
        }

        private static IEnumerable<AccountStateTrei> Stamp(IEnumerable<AccountStateTrei> entities)
        {
            var h = StateWriteContext.WriteHeight;
            foreach (var e in entities)
            {
                e.LastModifiedHeight = h;
                yield return e;
            }
        }

        private static IEnumerable<SmartContractStateTrei> Stamp(IEnumerable<SmartContractStateTrei> entities)
        {
            foreach (var e in entities)
            {
                yield return Stamp(e);
            }
        }

        // ── AccountStateTrei ────────────────────────────────────────────────────────────────

        public static BsonValue InsertSafe(this ILiteCollection<AccountStateTrei> col, AccountStateTrei entity)
            => DbExtensions.InsertSafe<AccountStateTrei>(col, Stamp(entity));

        public static int InsertSafe(this ILiteCollection<AccountStateTrei> col, IEnumerable<AccountStateTrei> entities)
            => DbExtensions.InsertSafe<AccountStateTrei>(col, Stamp(entities));

        public static int InsertBulkSafe(this ILiteCollection<AccountStateTrei> col, IEnumerable<AccountStateTrei> entities, int batchSize = 5000)
            => DbExtensions.InsertBulkSafe<AccountStateTrei>(col, Stamp(entities), batchSize);

        public static bool UpdateSafe(this ILiteCollection<AccountStateTrei> col, AccountStateTrei entity)
            => DbExtensions.UpdateSafe<AccountStateTrei>(col, Stamp(entity));

        public static int UpdateSafe(this ILiteCollection<AccountStateTrei> col, IEnumerable<AccountStateTrei> entities)
            => DbExtensions.UpdateSafe<AccountStateTrei>(col, Stamp(entities));

        public static bool UpsertSafe(this ILiteCollection<AccountStateTrei> col, AccountStateTrei entity)
            => DbExtensions.UpsertSafe<AccountStateTrei>(col, Stamp(entity));

        public static Task<BsonValue> InsertSafeAsync(this ILiteCollection<AccountStateTrei> col, AccountStateTrei entity)
            => DbExtensions.InsertSafeAsync<AccountStateTrei>(col, Stamp(entity));

        public static Task<int> InsertSafeAsync(this ILiteCollection<AccountStateTrei> col, IEnumerable<AccountStateTrei> entities)
            => DbExtensions.InsertSafeAsync<AccountStateTrei>(col, Stamp(entities));

        public static Task<int> InsertBulkSafeAsync(this ILiteCollection<AccountStateTrei> col, IEnumerable<AccountStateTrei> entities, int batchSize = 5000)
            => DbExtensions.InsertBulkSafeAsync<AccountStateTrei>(col, Stamp(entities), batchSize);

        public static Task<bool> UpdateSafeAsync(this ILiteCollection<AccountStateTrei> col, AccountStateTrei entity)
            => DbExtensions.UpdateSafeAsync<AccountStateTrei>(col, Stamp(entity));

        public static Task<int> UpdateSafeAsync(this ILiteCollection<AccountStateTrei> col, IEnumerable<AccountStateTrei> entities)
            => DbExtensions.UpdateSafeAsync<AccountStateTrei>(col, Stamp(entities));

        public static Task<bool> UpsertSafeAsync(this ILiteCollection<AccountStateTrei> col, AccountStateTrei entity)
            => DbExtensions.UpsertSafeAsync<AccountStateTrei>(col, Stamp(entity));

        // ── SmartContractStateTrei ──────────────────────────────────────────────────────────

        public static BsonValue InsertSafe(this ILiteCollection<SmartContractStateTrei> col, SmartContractStateTrei entity)
            => DbExtensions.InsertSafe<SmartContractStateTrei>(col, Stamp(entity));

        public static int InsertSafe(this ILiteCollection<SmartContractStateTrei> col, IEnumerable<SmartContractStateTrei> entities)
            => DbExtensions.InsertSafe<SmartContractStateTrei>(col, Stamp(entities));

        public static int InsertBulkSafe(this ILiteCollection<SmartContractStateTrei> col, IEnumerable<SmartContractStateTrei> entities, int batchSize = 5000)
            => DbExtensions.InsertBulkSafe<SmartContractStateTrei>(col, Stamp(entities), batchSize);

        public static bool UpdateSafe(this ILiteCollection<SmartContractStateTrei> col, SmartContractStateTrei entity)
            => DbExtensions.UpdateSafe<SmartContractStateTrei>(col, Stamp(entity));

        /// <summary>Stamped like <see cref="UpdateSafe(ILiteCollection{SmartContractStateTrei}, SmartContractStateTrei)"/>; a failure is thrown.</summary>
        public static bool UpdateOrThrow(this ILiteCollection<SmartContractStateTrei> col, SmartContractStateTrei entity)
            => DbExtensions.UpdateOrThrow<SmartContractStateTrei>(col, Stamp(entity));

        public static int UpdateSafe(this ILiteCollection<SmartContractStateTrei> col, IEnumerable<SmartContractStateTrei> entities)
            => DbExtensions.UpdateSafe<SmartContractStateTrei>(col, Stamp(entities));

        public static bool UpsertSafe(this ILiteCollection<SmartContractStateTrei> col, SmartContractStateTrei entity)
            => DbExtensions.UpsertSafe<SmartContractStateTrei>(col, Stamp(entity));

        public static Task<BsonValue> InsertSafeAsync(this ILiteCollection<SmartContractStateTrei> col, SmartContractStateTrei entity)
            => DbExtensions.InsertSafeAsync<SmartContractStateTrei>(col, Stamp(entity));

        public static Task<int> InsertSafeAsync(this ILiteCollection<SmartContractStateTrei> col, IEnumerable<SmartContractStateTrei> entities)
            => DbExtensions.InsertSafeAsync<SmartContractStateTrei>(col, Stamp(entities));

        public static Task<int> InsertBulkSafeAsync(this ILiteCollection<SmartContractStateTrei> col, IEnumerable<SmartContractStateTrei> entities, int batchSize = 5000)
            => DbExtensions.InsertBulkSafeAsync<SmartContractStateTrei>(col, Stamp(entities), batchSize);

        public static Task<bool> UpdateSafeAsync(this ILiteCollection<SmartContractStateTrei> col, SmartContractStateTrei entity)
            => DbExtensions.UpdateSafeAsync<SmartContractStateTrei>(col, Stamp(entity));

        public static Task<int> UpdateSafeAsync(this ILiteCollection<SmartContractStateTrei> col, IEnumerable<SmartContractStateTrei> entities)
            => DbExtensions.UpdateSafeAsync<SmartContractStateTrei>(col, Stamp(entities));

        public static Task<bool> UpsertSafeAsync(this ILiteCollection<SmartContractStateTrei> col, SmartContractStateTrei entity)
            => DbExtensions.UpsertSafeAsync<SmartContractStateTrei>(col, Stamp(entity));

        // ── ReserveTransactions (rows are never deleted one at a time, so no deletion records) ──

        public static BsonValue InsertSafe(this ILiteCollection<ReserveTransactions> col, ReserveTransactions entity)
            => DbExtensions.InsertSafe<ReserveTransactions>(col, Stamp(entity));

        public static int InsertSafe(this ILiteCollection<ReserveTransactions> col, IEnumerable<ReserveTransactions> entities)
            => DbExtensions.InsertSafe<ReserveTransactions>(col, Stamp(entities));

        public static int InsertBulkSafe(this ILiteCollection<ReserveTransactions> col, IEnumerable<ReserveTransactions> entities, int batchSize = 5000)
            => DbExtensions.InsertBulkSafe<ReserveTransactions>(col, Stamp(entities), batchSize);

        // A row's body never changes once written: an update moves its status only. The row keeps its stamp and the change
        // is recorded apart (ReserveStatusChange), so a snapshot slot takes the new status without copying the row and its
        // data again.

        public static bool UpdateSafe(this ILiteCollection<ReserveTransactions> col, ReserveTransactions entity)
            => RecordStatus(DbExtensions.UpdateSafe<ReserveTransactions>(col, entity), entity);

        public static int UpdateSafe(this ILiteCollection<ReserveTransactions> col, IEnumerable<ReserveTransactions> entities)
        {
            var rows = entities.ToList();
            var updated = DbExtensions.UpdateSafe<ReserveTransactions>(col, rows);
            if (updated > 0) RecordStatuses(rows);
            return updated;
        }

        // An upsert writes the whole row (stamped, so copied again) and records its status too, so the latest record of a
        // row is always its status.
        public static bool UpsertSafe(this ILiteCollection<ReserveTransactions> col, ReserveTransactions entity)
        {
            var written = DbExtensions.UpsertSafe<ReserveTransactions>(col, Stamp(entity));
            ReserveStatusChange.Record(entity);
            return written;
        }

        public static Task<BsonValue> InsertSafeAsync(this ILiteCollection<ReserveTransactions> col, ReserveTransactions entity)
            => DbExtensions.InsertSafeAsync<ReserveTransactions>(col, Stamp(entity));

        public static Task<int> InsertSafeAsync(this ILiteCollection<ReserveTransactions> col, IEnumerable<ReserveTransactions> entities)
            => DbExtensions.InsertSafeAsync<ReserveTransactions>(col, Stamp(entities));

        public static Task<int> InsertBulkSafeAsync(this ILiteCollection<ReserveTransactions> col, IEnumerable<ReserveTransactions> entities, int batchSize = 5000)
            => DbExtensions.InsertBulkSafeAsync<ReserveTransactions>(col, Stamp(entities), batchSize);

        public static async Task<bool> UpdateSafeAsync(this ILiteCollection<ReserveTransactions> col, ReserveTransactions entity)
            => RecordStatus(await DbExtensions.UpdateSafeAsync<ReserveTransactions>(col, entity), entity);

        public static async Task<int> UpdateSafeAsync(this ILiteCollection<ReserveTransactions> col, IEnumerable<ReserveTransactions> entities)
        {
            var rows = entities.ToList();
            var updated = await DbExtensions.UpdateSafeAsync<ReserveTransactions>(col, rows);
            if (updated > 0) RecordStatuses(rows);
            return updated;
        }

        public static async Task<bool> UpsertSafeAsync(this ILiteCollection<ReserveTransactions> col, ReserveTransactions entity)
        {
            var written = await DbExtensions.UpsertSafeAsync<ReserveTransactions>(col, Stamp(entity));
            ReserveStatusChange.Record(entity);
            return written;
        }
    }
}
