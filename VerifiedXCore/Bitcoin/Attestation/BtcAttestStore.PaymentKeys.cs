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

        private static void KeepPaymentKeys(string txid, IEnumerable<BtcTxOutput> outputs, LiteDatabase db)
        {
            var scripts = outputs.Where(o => IsKeyScript(o.ScriptHex))
                .Select(o => o.ScriptHex.ToLowerInvariant()).Distinct(StringComparer.Ordinal);
            var first = scripts.FirstOrDefault();
            if (first == null) return;
            var links = db.GetCollection(PaymentKeyScripts);
            // The whole set was inserted together for the first vault. One
            // lookup is enough for every subsequent copy of the transaction.
            if (links.FindById(first + "|" + txid) != null) return;
            links.Insert(scripts.Select(script => new BsonDocument { ["_id"] = script + "|" + txid }));
        }

        // Finish the range query for a page before the caller opens any payment.
        private static IEnumerable<string> TransactionsPayingKeyScript(string script, LiteDatabase db)
        {
            if (!IsKeyScript(script)) yield break;
            var links = db.GetCollection(PaymentKeyScripts);
            var prefix = script.ToLowerInvariant() + "|";
            var from = prefix;
            const int pageSize = 64;
            while (true)
            {
                var ids = links.Find(DbQuery.Between("_id", from, prefix + "\uffff"), from == prefix ? 0 : 1, pageSize)
                    .Select(doc => doc["_id"].AsString).ToList();
                foreach (var id in ids) yield return id[prefix.Length..];
                if (ids.Count < pageSize) yield break;
                from = ids[^1];
            }
        }
    }
}
