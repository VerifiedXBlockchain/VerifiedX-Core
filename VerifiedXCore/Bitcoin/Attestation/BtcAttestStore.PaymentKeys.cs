using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcAttestStore
    {
        // A transaction's outputs are the same for every vault it spent from.
        // Keep the key scripts off the rows rewritten on a claim or a rewind.
        internal const string PaymentKeyScripts = "btc_payment_key_scripts";

        private static bool IsKeyScript(string? script) =>
            script is { Length: 68 } && script.StartsWith("5120", StringComparison.Ordinal);

        private static void KeepPaymentKeys(VaultPaymentRow row, LiteDatabase db)
        {
            var scripts = row.Outputs.Where(o => IsKeyScript(o.ScriptHex))
                .Select(o => o.ScriptHex.ToLowerInvariant()).Distinct(StringComparer.Ordinal);
            var first = scripts.FirstOrDefault();
            if (first == null) return;
            var links = db.GetCollection(PaymentKeyScripts);
            // The whole set was inserted together for the first vault. One
            // lookup is enough for every subsequent copy of the transaction.
            if (links.FindById(first + "|" + row.Txid) != null) return;
            links.Insert(scripts.Select(script => new BsonDocument { ["_id"] = script + "|" + row.Txid }));
        }

        // Close each page of IDs before opening a payment. A hit in a different
        // vault is not a payment of this one and does not count against its turn.
        internal static IEnumerable<VaultPaymentRow> PaymentsPayingKeyScript(string vault, string script, LiteDatabase? db = null)
        {
            if (!IsKeyScript(script)) yield break;
            var d = db ?? Db;
            var links = d.GetCollection(PaymentKeyScripts);
            var prefix = script.ToLowerInvariant() + "|";
            var from = prefix;
            const int pageSize = 64;
            while (true)
            {
                var ids = links.Find(DbQuery.Between("_id", from, prefix + "\uffff"), from == prefix ? 0 : 1, pageSize)
                    .Select(doc => doc["_id"].AsString).ToList();
                foreach (var id in ids)
                    if (Payment(id[prefix.Length..], vault, d) is { } payment) yield return payment;
                if (ids.Count < pageSize) yield break;
                from = ids[^1];
            }
        }

        // Rebuild beside the payment totals, closing the reader before writing
        // the links. A store opened after an interrupted build starts over.
        private static IEnumerable<VaultPaymentRow> PaymentsForRebuild(LiteDatabase db)
        {
            var payments = db.GetCollection<VaultPaymentRow>(Payments);
            const int pageSize = 16;
            BsonValue after = BsonValue.MinValue;
            while (true)
            {
                var rows = payments.Find(DbQuery.GT("_id", after), 0, pageSize).ToList();
                foreach (var row in rows)
                {
                    KeepPaymentKeys(row, db);
                    yield return row;
                }
                if (rows.Count < pageSize) yield break;
                after = rows[^1].Id;
            }
        }
    }
}
