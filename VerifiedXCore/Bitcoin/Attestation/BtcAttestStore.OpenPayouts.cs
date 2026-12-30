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

        /// <summary>The bucket of a destination: its own, or one shared by every script longer than a standard destination.</summary>
        internal static string OpenPayoutKeyOf(string script) => script.Length <= 84 ? script.ToLowerInvariant() : "|long";

        /// <summary>Whether a row can be paid by a payment to its destination while it is in this state.</summary>
        internal static bool IsOpenPayout(VaultWithdrawalState state, bool includeHeld) =>
            state is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned || includeHeld && state == VaultWithdrawalState.Held;

        /// <summary>
        /// All of the vault's open rows with a destination, each as <paramref name="cut"/> leaves it (its transactions are let go before the next is
        /// read), at any address; null when they are more than <paramref name="most"/>: no more than that are read. In no particular order.
        /// </summary>
        internal static List<VaultWithdrawalRow>? OpenPayoutsOf(string vault, bool includeHeld, int most, Func<VaultWithdrawalRow, VaultWithdrawalRow> cut, LiteDatabase? db)
        {
            var store = db ?? Db;
            var col = store.GetCollection<VaultWithdrawalRow>(Withdrawals);
            var result = new Dictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal);
            var read = 0;
            foreach (var state in new[] { VaultWithdrawalState.Waiting, VaultWithdrawalState.Pinned, VaultWithdrawalState.Held })
            {
                if (state == VaultWithdrawalState.Held && !includeHeld) continue;
                foreach (var key in new[] { vault + "|" + state, vault }) // as WithdrawalsOf
                    foreach (var row in col.Find(DbQuery.EQ(VaultStateIndexExpression, key)))
                    {
                        if (++read > most) return null;
                        if (row.State == state && !string.IsNullOrEmpty(row.SmartContractUID) && store.Collation.Compare(row.SmartContractUID, vault) == 0
                            && !string.IsNullOrEmpty(row.DestinationScriptHex)) result.TryAdd(row.Ref, cut(row));
                    }
            }
            return result.Values.ToList();
        }

        /// <summary>
        /// The vault's open rows of one bucket (<see cref="OpenPayoutKeyOf"/>) whose least payout is over <paramref name="over"/> (from the
        /// first with -1) and at most <paramref name="upTo"/>. In no particular order.
        /// </summary>
        internal static List<VaultWithdrawalRow> OpenPayoutsAt(string vault, string key, long over, long upTo, bool includeHeld, LiteDatabase? db)
        {
            var store = db ?? Db;
            var rows = store.GetCollection<VaultWithdrawalRow>(Withdrawals);
            // A long vault ID shares a bucket too. Check the complete values. Finish each read before opening another.
            var result = new Dictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal);
            if (upTo <= over) return new();
            Read(key + "|" + VaultKeyOf(vault) + "|");
            if (vault.Length <= 200) Read(key + "||long|");
            return result.Values.ToList();

            void Read(string prefix)
            {
                foreach (var row in rows.Find(DbQuery.Between(OpenPayoutExpression, prefix + D19(over + 1), prefix + D19(upTo))))
                    if (IsOpenPayout(row.State, includeHeld)
                        && !string.IsNullOrEmpty(row.SmartContractUID) && store.Collation.Compare(row.SmartContractUID, vault) == 0
                        && !string.IsNullOrEmpty(row.DestinationScriptHex) && OpenPayoutKeyOf(row.DestinationScriptHex) == key
                        && Math.Max(0, row.MinPayoutShareSats) > over && row.MinPayoutShareSats <= upTo)
                        result.TryAdd(row.Ref, row);
            }
        }
    }
}
