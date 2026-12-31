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
        /// A withdrawal row as judging a payment needs it, taken from its document field by field: for each other field too, mapping a row whole
        /// takes many times as long as reading it. One waiting or held is without its transactions, and without what judging a payment does not
        /// read (<see cref="BtcWithdrawals.PayoutRows"/>); any other is whole. What is taken is as in a whole row, also where the document lacks it.
        /// </summary>
        internal static VaultWithdrawalRow InShort(BsonDocument row, LiteDatabase store)
        {
            var held = row["State"] == nameof(VaultWithdrawalState.Held);
            if (!held && row["State"] != nameof(VaultWithdrawalState.Waiting)) return store.Mapper.ToObject<VaultWithdrawalRow>(row);
            return new VaultWithdrawalRow
            {
                Ref = row["_id"].AsString, SmartContractUID = TextOf(row, "SmartContractUID"), DestinationScriptHex = TextOf(row, "DestinationScriptHex"),
                AmountSats = row["AmountSats"].AsInt64, ShortfallShareSats = row["ShortfallShareSats"].AsInt64, MinPayoutShareSats = row["MinPayoutShareSats"].AsInt64,
                RequestVfxHeight = row["RequestVfxHeight"].AsInt64, IsBridgeExit = row["IsBridgeExit"] == true, IsSweep = row["IsSweep"] == true,
                State = held ? VaultWithdrawalState.Held : VaultWithdrawalState.Waiting, HeldForTxid = row["HeldForTxid"].AsString, Pins = null!,
                ShareGivenBackOnLocks = row["ShareGivenBackOnLocks"] is BsonArray { Count: > 0 } given
                    ? store.Mapper.Deserialize<List<VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation>>(given) : null,
            };
        }

        // An empty text is written as none.
        private static string TextOf(BsonDocument row, string field) => row.TryGetValue(field, out var text) ? text.AsString : "";

        // Nearly every row spells its vault as it was asked for. The language's own comparison takes longer than reading the row.
        private static bool IsOfVault(VaultWithdrawalRow row, string vault, LiteDatabase store) =>
            !string.IsNullOrEmpty(row.SmartContractUID) && (row.SmartContractUID == vault || store.Collation.Compare(row.SmartContractUID, vault) == 0);

        /// <summary>The vault's withdrawals held for a booking, each <see cref="InShort"/>: those <see cref="WithdrawalsOf"/> gives. In no particular order.</summary>
        internal static List<VaultWithdrawalRow> HeldInShort(string vault, LiteDatabase? db)
        {
            if (string.IsNullOrEmpty(vault)) return WithdrawalsOf(vault, VaultWithdrawalState.Held, db);
            var store = db ?? Db;
            var result = new Dictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal);
            foreach (var key in new[] { vault + "|" + VaultWithdrawalState.Held, vault })
                foreach (var document in store.GetCollection(Withdrawals).Find(DbQuery.EQ(VaultStateIndexExpression, key)))
                    if (document["State"] == nameof(VaultWithdrawalState.Held) && InShort(document, store) is var row && IsOfVault(row, vault, store)) result.TryAdd(row.Ref, row);
            return result.Values.ToList();
        }

        /// <summary>
        /// All of the vault's open rows with a destination, each <see cref="InShort"/> and as <paramref name="cut"/> leaves it (its transactions are let go before the next is
        /// read), at any address; null when they are more than <paramref name="most"/>: no more than that are read. In no particular order.
        /// </summary>
        internal static List<VaultWithdrawalRow>? OpenPayoutsOf(string vault, bool includeHeld, int most, Func<VaultWithdrawalRow, VaultWithdrawalRow> cut, LiteDatabase? db)
        {
            var store = db ?? Db;
            var col = store.GetCollection(Withdrawals);
            var result = new Dictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal);
            var read = 0;
            foreach (var state in new[] { VaultWithdrawalState.Waiting, VaultWithdrawalState.Pinned, VaultWithdrawalState.Held })
            {
                if (state == VaultWithdrawalState.Held && !includeHeld) continue;
                foreach (var key in new[] { vault + "|" + state, vault }) // as WithdrawalsOf
                    foreach (var document in col.Find(DbQuery.EQ(VaultStateIndexExpression, key)))
                    {
                        if (++read > most) return null;
                        var row = InShort(document, store);
                        if (row.State == state && IsOfVault(row, vault, store) && !string.IsNullOrEmpty(row.DestinationScriptHex)) result.TryAdd(row.Ref, cut(row));
                    }
            }
            return result.Values.ToList();
        }

        /// <summary>
        /// The vault's open rows of one bucket (<see cref="OpenPayoutKeyOf"/>) whose least payout is over <paramref name="over"/> (from the
        /// first with -1) and at most <paramref name="upTo"/>, each <see cref="InShort"/>. In no particular order.
        /// </summary>
        internal static List<VaultWithdrawalRow> OpenPayoutsAt(string vault, string key, long over, long upTo, bool includeHeld, LiteDatabase? db)
        {
            var store = db ?? Db;
            var rows = store.GetCollection(Withdrawals);
            // A long vault ID shares a bucket too. Check the complete values. Finish each read before opening another.
            var result = new Dictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal);
            if (upTo <= over) return new();
            Read(key + "|" + VaultKeyOf(vault) + "|");
            if (vault.Length <= 200) Read(key + "||long|");
            return result.Values.ToList();

            void Read(string prefix)
            {
                foreach (var document in rows.Find(DbQuery.Between(OpenPayoutExpression, prefix + D19(over + 1), prefix + D19(upTo))))
                    if (InShort(document, store) is var row && IsOpenPayout(row.State, includeHeld) && IsOfVault(row, vault, store)
                        && !string.IsNullOrEmpty(row.DestinationScriptHex) && OpenPayoutKeyOf(row.DestinationScriptHex) == key
                        && Math.Max(0, row.MinPayoutShareSats) > over && row.MinPayoutShareSats <= upTo)
                        result.TryAdd(row.Ref, row);
            }
        }
    }
}
