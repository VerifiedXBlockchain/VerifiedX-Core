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
        // Previous sums counted scripts but omitted the rest of the transaction. Rebuild them from whole rows.
        private const string SizesBuiltMarker = "~builtWithTransactionBytes";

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
        }

        /// <summary>Builds the sums whole from the payments when their marker is missing; nothing when they are built.</summary>
        internal static void EnsurePaymentSizes(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null || PaymentSizesBuilt(d)) return;
            var col = d.GetCollection<PaymentSizeRow>(PaymentSizes);
            System.Threading.Interlocked.Increment(ref _paymentSizesVersion);
            col.DeleteAll();
            var sums = new Dictionary<string, PaymentSizeRow>(StringComparer.Ordinal);
            foreach (var (vault, seenAt, items) in EachPaymentSize(d))
            {
                var id = SizeId(d, vault, Math.Max(0, seenAt) / SizeBucketBlocks);
                if (!sums.TryGetValue(id, out var row)) sums[id] = row = new PaymentSizeRow { Id = id };
                row.Payments++;
                row.Items += items;
            }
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
