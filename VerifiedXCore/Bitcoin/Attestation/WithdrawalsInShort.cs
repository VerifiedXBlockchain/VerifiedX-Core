using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Withdrawal rows without their transactions, for whoever goes through all of a vault's, or of every vault, to see whose they are and
    /// where they stand. A row holds every transaction fixed for it, each with its whole text and the name of every coin it spends:
    /// a vault with thousands of them took a node a gigabyte of memory to look through. What the transactions say in short is
    /// in <see cref="FixedFigures"/>.
    ///
    /// <para>The rows given here say of themselves what stands before the transactions, and nothing of what stands after them. They are
    /// to be looked at, not saved: their <see cref="VaultWithdrawalRow.Pins"/> is null, which <see cref="BtcAttestStore.SaveWithdrawal(VaultWithdrawalRow, LiteDatabase?)"/> refuses.</para>
    /// </summary>
    internal static class WithdrawalsInShort
    {
        /// <summary>What is read of every row: it stands before the transactions, which are then not read.</summary>
        internal static readonly string[] ReadOfARow =
        {
            "_id", nameof(VaultWithdrawalRow.SmartContractUID), nameof(VaultWithdrawalRow.AmountSats), nameof(VaultWithdrawalRow.FeeRate), nameof(VaultWithdrawalRow.RequestVfxHeight),
            nameof(VaultWithdrawalRow.State), nameof(VaultWithdrawalRow.IsBridgeExit), nameof(VaultWithdrawalRow.IsSweep), nameof(VaultWithdrawalRow.ShareReturnSats),
            nameof(VaultWithdrawalRow.ShareReturnDueBitcoinHeight), nameof(VaultWithdrawalRow.ShareReturnedAtVfxHeight),
        };
        /// <summary>
        /// What only some rows have, read of those alone, for a field that is not there is looked for through the whole row: an
        /// exit part names the burn it pays, a request who asked for it, a sweep neither. (An empty text is stored as nothing, or is
        /// left out, by turns: each time the row is read and saved.)
        /// </summary>
        internal static readonly string[] ReadOfAnExitPart = { "_id", nameof(VaultWithdrawalRow.RequestHash), nameof(VaultWithdrawalRow.ExitBurnHash) };
        internal static readonly string[] ReadOfARequest = { "_id", nameof(VaultWithdrawalRow.RequestHash), nameof(VaultWithdrawalRow.Requester) };

        private static string TextOf(string[] fields) => "{ " + string.Join(", ", fields.Select(f => $"{f}: $.{f}")) + " }";

        /// <summary>The vault's open exit parts: waiting, fixed on coins, held for a booking (a request only), or paid with a share still owed back (<see cref="BtcAttestStore.StillOwesAShare"/>). In no particular order.</summary>
        public static List<VaultWithdrawalRow> OpenExitPartsOf(string scUID) => WithWhose(BtcAttestStore.Db, OpenOf(scUID).Where(r => r.IsBridgeExit).ToList());

        /// <summary>The vault's open withdrawal requests, as <see cref="OpenExitPartsOf"/>.</summary>
        public static List<VaultWithdrawalRow> OpenRequestsOf(string scUID) => WithWhose(BtcAttestStore.Db, OpenOf(scUID).Where(r => !r.IsBridgeExit && !r.IsSweep).ToList());

        /// <summary>The references of every vault's withdrawals, exit parts and sweeps fixed on coins, the oldest request first.</summary>
        public static List<string> FixedOldestFirst() =>
            Read(BtcAttestStore.Db, new[] { DbQuery.EQ(nameof(VaultWithdrawalRow.State), nameof(VaultWithdrawalState.Pinned)) }, r => r.State == VaultWithdrawalState.Pinned)
                .OrderBy(r => r.RequestVfxHeight).ThenBy(r => r.Ref, StringComparer.Ordinal).Select(r => r.Ref).ToList();

        /// <summary>
        /// The vault's withdrawals waiting, fixed on coins or held for a booking that <paramref name="listed"/> takes, the oldest request first, for a list of them:
        /// each with what its transactions say in short, and without them, also where its row had to be read whole for that.
        /// </summary>
        public static List<(VaultWithdrawalRow Row, FixedFigures Says)> ForAList(string scUID, Func<VaultWithdrawalRow, bool> listed)
        {
            var d = BtcAttestStore.Db;
            // Those waiting first: one that a block fixes on coins between the two reads is then in both, and not in neither.
            var waiting = BtcAttestStore.WithdrawalsOf(scUID, VaultWithdrawalState.Waiting).Where(listed).ToList();
            var rows = WithWhose(d, Read(d, InState(scUID, VaultWithdrawalState.Pinned), r => r.State == VaultWithdrawalState.Pinned && IsOf(r, scUID, d))).Where(listed).ToList();
            waiting.AddRange(BtcAttestStore.WithdrawalsOf(scUID, VaultWithdrawalState.Held).Where(listed)); // last: one held between the reads is in both
            var kept = FixedFigures.KeptOf(rows.Select(r => r.Ref), d);
            var found = waiting.ExceptBy(rows.Select(r => r.Ref), r => r.Ref).Select(WithoutThem).ToList();
            foreach (var row in rows)
                if (kept.TryGetValue(row.Ref, out var says)) found.Add((row, says));
                else if (BtcAttestStore.Withdrawal(row.Ref) is { } whole) found.Add(WithoutThem(whole));   // nothing kept of it: read whole
            return found.OrderBy(f => f.Row.RequestVfxHeight).ThenBy(f => f.Row.Ref, StringComparer.Ordinal).ToList();
        }

        /// <summary>A row that was read whole, as the others here: what its transactions say in short, and the row without them.</summary>
        private static (VaultWithdrawalRow Row, FixedFigures Says) WithoutThem(VaultWithdrawalRow whole)
        {
            var says = FixedFigures.Of(whole);
            whole.Pins = null!;
            return (whole, says);
        }

        // As BtcAttestStore.WithdrawalsOf and SharesStillOwed find them.
        private static BsonExpression[] InState(string scUID, VaultWithdrawalState state) =>
            new[] { DbQuery.EQ(BtcAttestStore.VaultStateIndexExpression, scUID + "|" + state), DbQuery.EQ(BtcAttestStore.VaultStateIndexExpression, scUID) };

        private static bool IsOf(VaultWithdrawalRow row, string scUID, LiteDatabase d) =>
            !string.IsNullOrEmpty(row.SmartContractUID) && d.Collation.Compare(row.SmartContractUID, scUID) == 0;

        private static List<VaultWithdrawalRow> OpenOf(string scUID)
        {
            var d = BtcAttestStore.Db;
            var owing = scUID.Length > 200 ? new[] { DbQuery.GT(nameof(VaultWithdrawalRow.ShareReturnDueBitcoinHeight), 0L) }
                : new[] { DbQuery.EQ(BtcAttestStore.OwedShareIndexExpression, scUID), DbQuery.EQ(BtcAttestStore.OwedShareIndexExpression, "|long") };
            return Read(d, InState(scUID, VaultWithdrawalState.Waiting).Concat(InState(scUID, VaultWithdrawalState.Pinned)).Concat(InState(scUID, VaultWithdrawalState.Held)).Concat(owing),
                r => (r.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned or VaultWithdrawalState.Held || BtcAttestStore.StillOwesAShare(r)) && IsOf(r, scUID, d));
        }

        /// <summary>The rows these conditions find that <paramref name="wanted"/> takes, each once.</summary>
        private static List<VaultWithdrawalRow> Read(LiteDatabase d, IEnumerable<BsonExpression> conditions, Func<VaultWithdrawalRow, bool> wanted)
        {
            var found = new Dictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal);
            foreach (var condition in conditions)
                foreach (var row in d.GetCollection(BtcAttestStore.Withdrawals).Query().Where(condition).Select(TextOf(ReadOfARow)).ToEnumerable())
                {
                    var inShort = new VaultWithdrawalRow   // a field its release did not have yet reads as it does in a whole row
                    {
                        Ref = row["_id"].AsString, SmartContractUID = row["SmartContractUID"].AsString, AmountSats = row["AmountSats"].AsInt64, FeeRate = row["FeeRate"].AsInt64,
                        RequestVfxHeight = row["RequestVfxHeight"].AsInt64, State = Enum.Parse<VaultWithdrawalState>(row["State"].AsString), IsBridgeExit = row["IsBridgeExit"] == true,
                        IsSweep = row["IsSweep"] == true, ShareReturnSats = row["ShareReturnSats"].AsInt64, ShareReturnDueBitcoinHeight = row["ShareReturnDueBitcoinHeight"].AsInt64,
                        ShareReturnedAtVfxHeight = row["ShareReturnedAtVfxHeight"].AsInt64, Pins = null!,
                    };
                    if (wanted(inShort)) found[inShort.Ref] = inShort;
                }
            return found.Values.ToList();
        }

        /// <summary>The same rows, each with whose it is (<see cref="ReadOfAnExitPart"/>, <see cref="ReadOfARequest"/>).</summary>
        private static List<VaultWithdrawalRow> WithWhose(LiteDatabase d, List<VaultWithdrawalRow> rows)
        {
            foreach (var kind in rows.Where(r => !r.IsSweep).GroupBy(r => r.IsBridgeExit))
                foreach (var some in kind.Chunk(500))
                {
                    var byRef = some.ToDictionary(r => r.Ref, StringComparer.Ordinal);
                    foreach (var read in d.GetCollection(BtcAttestStore.Withdrawals).Query().Where(DbQuery.In("_id", some.Select(r => new BsonValue(r.Ref))))
                                 .Select(TextOf(kind.Key ? ReadOfAnExitPart : ReadOfARequest)).ToEnumerable())
                    {
                        if (!byRef.TryGetValue(read["_id"].AsString, out var row)) continue;
                        row.RequestHash = read["RequestHash"].AsString;
                        if (kind.Key) row.ExitBurnHash = read["ExitBurnHash"].AsString;
                        else row.Requester = read["Requester"].AsString;
                    }
                }
            return rows;
        }
    }
}
