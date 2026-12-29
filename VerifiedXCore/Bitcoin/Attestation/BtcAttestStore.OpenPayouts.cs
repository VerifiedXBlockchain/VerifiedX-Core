using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcAttestStore
    {
        // Only the script, vault and minimum are fixed before the vault's shortfall is read.
        internal const string OpenPayoutName = "OpenPayout";
        private const string OpenPayoutExpression =
            "IIF(($.State = 'Waiting' OR $.State = 'Pinned' OR $.State = 'Held') AND LENGTH($.DestinationScriptHex) > 0, " +
            "IIF(LENGTH($.DestinationScriptHex) <= 84, LOWER($.DestinationScriptHex), '|long') + '|' + " + VaultKeyExpression +
            " + '|' + FORMAT(IIF($.MinPayoutShareSats > 0, $.MinPayoutShareSats, 0), 'D19'), null)";

        internal static List<VaultWithdrawalRow> OpenPayouts(string vault, IReadOnlyList<BtcTxOutput> outputs, bool includeHeld, LiteDatabase? db)
        {
            var store = db ?? Db;
            var rows = store.GetCollection<VaultWithdrawalRow>(Withdrawals);
            var paid = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var output in outputs)
                if (!string.IsNullOrEmpty(output.ScriptHex) && output.Sats >= BtcCanonicalWithdrawal.DustSats)
                    paid[output.ScriptHex] = Math.Max(output.Sats, paid.GetValueOrDefault(output.ScriptHex));

            // A script longer than a standard destination or a long vault ID shares a bucket.
            // Check the complete values below. Finish each read before opening another.
            var result = new Dictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal);
            var prefixes = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (script, sats) in paid)
            {
                var key = script.Length <= 84 ? script.ToLowerInvariant() : "|long";
                prefixes[key] = Math.Max(sats, prefixes.GetValueOrDefault(key));
            }
            foreach (var (script, sats) in prefixes)
            {
                Read(script + "|" + VaultKeyOf(vault) + "|", sats);
                if (vault.Length <= 200) Read(script + "||long|", sats);
            }
            return result.Values.ToList();

            void Read(string prefix, long highest)
            {
                foreach (var row in rows.Find(DbQuery.Between(OpenPayoutExpression, prefix + D19(0), prefix + D19(highest))))
                    if ((row.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned || includeHeld && row.State == VaultWithdrawalState.Held)
                        && !string.IsNullOrEmpty(row.SmartContractUID) && store.Collation.Compare(row.SmartContractUID, vault) == 0
                        && !string.IsNullOrEmpty(row.DestinationScriptHex) && paid.TryGetValue(row.DestinationScriptHex, out var most)
                        && row.MinPayoutShareSats <= most)
                        result.TryAdd(row.Ref, row);
            }
        }
    }
}
