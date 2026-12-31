using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcAttestStore
    {
        // ── Each vault's kept payments by size: node-local, derived from the payments, never in a snapshot or a commitment ──────────

        /// <summary>
        /// Per vault and per <see cref="SizeBucketBlocks"/> blocks of the height a payment was seen at, how many payments and how many
        /// items they count as stored (PaymentItems): what tells a large vault from an ordinary one (BtcWithdrawals.IsLargeVault) without reading its
        /// payments. Built whole from the payments when its marker is missing (at start, after a restore or a wipe, never in a block), and
        /// kept in step by every write of a payment, in the same transaction (<see cref="SavePayment"/>).
        /// </summary>
        public const string PaymentSizes = "btc_vault_payment_sizes";
        internal const long SizeBucketBlocks = 1_000;
        // Rebuild the heights and key links together with the size buckets on upgrade.
        private const string SizesBuiltMarker = "~builtWithPaymentKeys";
        internal const string PaymentHeights = "btc_vault_payment_heights";

        // A compound expression on the payment itself needs the document in LiteDB. Keep one
        // local primary key per occupied height so even the first payment need never be loaded.
        private static string HeightPrefix(LiteDatabase db, string uid) => VaultKey(db, uid) + "|";

        /// <summary>One key of bounded length for every spelling of a vault the store takes for the same.</summary>
        internal static string VaultKey(LiteDatabase db, string uid)
        {
            var collation = db.Collation;
            // Ordinal compares UTF-16 code units directly. GetSortKey rejects that option.
            ReadOnlySpan<byte> key = collation.SortOptions == System.Globalization.CompareOptions.Ordinal
                ? System.Runtime.InteropServices.MemoryMarshal.AsBytes(uid.AsSpan())
                : collation.Culture.CompareInfo.GetSortKey(uid, collation.SortOptions).KeyData;
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(key));
        }

        private static string OrderedHeight(long height) =>
            unchecked((ulong)(height - long.MinValue)).ToString("D20", System.Globalization.CultureInfo.InvariantCulture);

        private static string HeightId(LiteDatabase db, string uid, long height) =>
            HeightPrefix(db, uid) + OrderedHeight(height);

        internal static BsonExpression PaymentHeightRange(LiteDatabase db, string uid, long from)
        {
            var prefix = HeightPrefix(db, uid);
            return DbQuery.Between("_id", prefix + OrderedHeight(from), prefix + OrderedHeight(long.MaxValue));
        }

        public static bool HasPaymentsSeenSince(string scUID, long seenFrom, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (string.IsNullOrEmpty(scUID)) return false;
            EnsurePaymentSizes(d);
            return d.GetCollection(PaymentHeights).Exists(PaymentHeightRange(d, scUID, seenFrom));
        }

        private static void ChangeHeight(LiteDatabase d, string id, int change)
        {
            var heights = d.GetCollection(PaymentHeights);
            var count = (heights.FindById(id)?["Count"].AsInt64 ?? 0L) + change;
            if (count < 0) throw new InvalidOperationException("Missing payment height during replacement.");
            if (count == 0) heights.Delete(id);
            else heights.Upsert(new BsonDocument { ["_id"] = id, ["Count"] = count });
        }

        internal sealed class PaymentSizeRow
        {
            [BsonId] public string Id { get; set; } = "";
            public long Payments { get; set; }
            public long Items { get; set; }
        }

        /// <summary>A vault's key in the sums: the same for every spelling the store takes for one vault (its collation), as payments are read by it.</summary>
        private static string SizeVaultKey(LiteDatabase d, string uid) =>
            Convert.ToBase64String(d.Collation.Culture.CompareInfo.GetSortKey(uid, d.Collation.SortOptions).KeyData);

        private static string SizeId(LiteDatabase d, string uid, long bucket) => SizeVaultKey(d, uid) + "|" + bucket.ToString("D12", System.Globalization.CultureInfo.InvariantCulture);

        private static bool PaymentSizesBuilt(LiteDatabase d) => d.GetCollection<PaymentSizeRow>(PaymentSizes).FindById(SizesBuiltMarker) != null;

        /// <summary>Moves on with every write of the sums (a payment saved, a build): what is known of them while it has not moved holds.</summary>
        internal static long PaymentSizesVersion => System.Threading.Interlocked.Read(ref _paymentSizesVersion);
        private static long _paymentSizesVersion;

        private static void AddSize(LiteDatabase d, string uid, long seenAt, long payments, long items)
        {
            System.Threading.Interlocked.Increment(ref _paymentSizesVersion);
            var col = d.GetCollection<PaymentSizeRow>(PaymentSizes);
            var id = SizeId(d, uid, Math.Max(0, seenAt) / SizeBucketBlocks);
            var row = col.FindById(id) ?? new PaymentSizeRow { Id = id };
            row.Payments += payments;
            row.Items += items;
            if (row.Payments == 0 && row.Items == 0) col.Delete(id); else col.Upsert(row);
        }

        private static void NotePaymentSize(LiteDatabase d, (string Vault, long SeenAt, long Items)? was, (string Vault, long SeenAt, long Items) now)
        {
            if (!PaymentSizesBuilt(d) || string.IsNullOrEmpty(now.Vault)) return;
            if (was is { } before && !string.IsNullOrEmpty(before.Vault)) AddSize(d, before.Vault, before.SeenAt, -1, -before.Items);
            AddSize(d, now.Vault, now.SeenAt, 1, now.Items);
            var previous = was is { } old && !string.IsNullOrEmpty(old.Vault) ? HeightId(d, old.Vault, old.SeenAt) : null;
            var current = HeightId(d, now.Vault, now.SeenAt);
            if (previous == current) return;
            if (previous != null) ChangeHeight(d, previous, -1);
            ChangeHeight(d, current, 1);
        }

        /// <summary>Builds the sums whole from the payments when their marker is missing; nothing when they are built.</summary>
        internal static void EnsurePaymentSizes(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null || PaymentSizesBuilt(d)) return;
            var col = d.GetCollection<PaymentSizeRow>(PaymentSizes);
            System.Threading.Interlocked.Increment(ref _paymentSizesVersion);
            col.DeleteAll();
            var heights = d.GetCollection(PaymentHeights);
            heights.DeleteAll();
            d.GetCollection(PaymentKeyScripts).DeleteAll();
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);
            var sums = new Dictionary<string, PaymentSizeRow>(StringComparer.Ordinal);
            foreach (var payment in PaymentsForRebuild(d))
            {
                var vault = payment.SmartContractUID;
                if (string.IsNullOrEmpty(vault)) continue;
                var seenAt = payment.SeenAtVfxHeight;
                var items = PaymentItems(payment);
                var height = HeightId(d, vault, seenAt);
                counts[height] = counts.GetValueOrDefault(height) + 1;
                var id = SizeId(d, vault, Math.Max(0, seenAt) / SizeBucketBlocks);
                if (!sums.TryGetValue(id, out var row)) sums[id] = row = new PaymentSizeRow { Id = id };
                row.Payments++;
                row.Items += items;
            }
            if (counts.Count > 0)
                heights.Insert(counts.Select(pair => new BsonDocument { ["_id"] = pair.Key, ["Count"] = pair.Value }));
            if (sums.Count > 0) col.Insert(sums.Values);
            col.Insert(new PaymentSizeRow { Id = SizesBuiltMarker });
            PaymentSizesBuildsForTests++;
        }

        /// <summary>Tests only: how many times the sums were built whole.</summary>
        internal static long PaymentSizesBuildsForTests;

        /// <summary>The sums are let go (their marker with them) and built again: the payments were written under them (a restore, a wipe).</summary>
        internal static void RebuildPaymentSizes(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return;
            System.Threading.Interlocked.Increment(ref _paymentSizesVersion);
            d.GetCollection<PaymentSizeRow>(PaymentSizes).DeleteAll();
            EnsurePaymentSizes(d);
        }

        /// <summary>
        /// How many payments, and outputs and coins, the vault's kept payments hold over every bucket the window from <paramref name="seenFrom"/>
        /// touches. Built whole first if the sums are missing (they are not, after start).
        /// </summary>
        internal static (long Payments, long Items) PaymentSizeSince(string scUID, long seenFrom, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null || string.IsNullOrEmpty(scUID)) return (0, 0);
            EnsurePaymentSizes(d);
            var key = SizeVaultKey(d, scUID);
            long payments = 0, items = 0;
            foreach (var row in d.GetCollection<PaymentSizeRow>(PaymentSizes).Find(DbQuery.Between("_id", key + "|" + (Math.Max(0, seenFrom) / SizeBucketBlocks).ToString("D12", System.Globalization.CultureInfo.InvariantCulture), key + "|" + new string('9', 12))))
                (payments, items) = (payments + row.Payments, items + row.Items);
            return (payments, items);
        }


        /// <summary>Tests only: the sums as a count of the payments now gives them, against those kept (vault key|bucket, payments, items).</summary>
        internal static (string Kept, string Counted) PaymentSizesForTests(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            static string Text(IEnumerable<PaymentSizeRow> rows) => string.Join("\n", rows.Where(r => r.Id != SizesBuiltMarker).OrderBy(r => r.Id, StringComparer.Ordinal).Select(r => $"{r.Id}|{r.Payments}|{r.Items}"));
            var kept = Text(d.GetCollection<PaymentSizeRow>(PaymentSizes).FindAll());
            var counted = EachPaymentSize(d)
                .GroupBy(p => SizeId(d, p.Vault, Math.Max(0, p.SeenAt) / SizeBucketBlocks), StringComparer.Ordinal)
                .Select(g => new PaymentSizeRow { Id = g.Key, Payments = g.Count(), Items = g.Sum(p => p.Items) });
            return (kept, Text(counted));
        }
    }
}
