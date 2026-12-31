using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// What the transactions of a withdrawal fixed on coins say, in the few figures needed by whoever looks through all of a
    /// vault's (<see cref="FixedWithdrawal"/>). A row holds every transaction fixed for it, each with its whole text and the name
    /// of every coin it spends, and is many times the size of this.
    ///
    /// <para>This node's own, in a table of its own beside the rows: on the row it would be in the state commitments, which a release
    /// that does not know it reads otherwise. Never says anything else than the row does: the rows' one writer
    /// (<see cref="BtcAttestStore.SaveWithdrawal(VaultWithdrawalRow, LiteDatabase?)"/>) writes them with the row, a row whose own were
    /// not written after it has none (<see cref="Behind"/>), a wipe takes them with the rows, and all are worked out again at every
    /// start (<see cref="WorkOutAll"/>), whatever release wrote the rows until then. A row without any is read whole.</para>
    /// </summary>
    public sealed class FixedFigures
    {
        public const string Collection = "btc_vault_fixed_figures";

        /// <summary><see cref="VaultWithdrawalRow.Ref"/>.</summary>
        [BsonId] public string Ref { get; set; } = "";
        /// <summary>The transactions the row holds, dead and replaced ones too, and the coins they name, all together.</summary>
        public int Transactions { get; set; }
        public int CoinsNamed { get; set; }
        /// <summary>Those that pay its destination and can still confirm (BtcWithdrawals.HasRoomForPayment).</summary>
        public int LivePayments { get; set; }
        /// <summary>The first block one of them was fixed in; null with none.</summary>
        public long? FirstAt { get; set; }
        /// <summary>The fee rate of the newest live one; null with no live one, and then nothing below says anything.</summary>
        public long? Pays { get; set; }
        /// <summary>The block it was fixed in, its fee and its change.</summary>
        public long NewestAt { get; set; }
        public long NewestFeeSats { get; set; }
        public long NewestChangeSats { get; set; }
        /// <summary><see cref="BtcWithdrawals.MovingSince"/>.</summary>
        public long MovingSince { get; set; }
        /// <summary><see cref="VaultWithdrawalRow.LiveCoins"/>.</summary>
        public List<string> Coins { get; set; } = new();
        /// <summary>The coins the newest live one spends; null when they are <see cref="Coins"/>, as they nearly always are.</summary>
        public List<string>? NewestCoins { get; set; }
        /// <summary>The newest live one's id, and whether it is a release.</summary>
        public string? NewestTxid { get; set; }
        public bool NewestIsRelease { get; set; }
        /// <summary>The releases the row holds, dead ones too (BtcWithdrawals.HasRoomForRelease), and whether one can still confirm.</summary>
        public int Releases { get; set; }
        public bool LiveRelease { get; set; }
        /// <inheritdoc cref="VaultWithdrawalRow.CoinSats"/>
        public List<long>? CoinSats { get; set; }
        /// <inheritdoc cref="VaultWithdrawalRow.CoinSats"/>
        public List<long>? CoinHeights { get; set; }
        /// <inheritdoc cref="VaultWithdrawalRow.CoinSats"/>
        public string? CoinsKeyScriptHex { get; set; }

        /// <summary>
        /// An exit part or sweep whose next raise by rule its own figures allow: by the block its newest transaction was fixed in, exit parts and sweeps
        /// apart, with the tag of the reference to break ties. Null for every other row, and for one that can bear no more: those stay fixed and are not looked at again.
        /// </summary>
        public string? RaiseOrder { get; set; }

        internal static string? RaiseOrderOf(FixedWithdrawal row) => BtcWithdrawals.RuleMayRaise(row) ? RaiseOrderAt(row.IsSweep, row.Says.NewestAt) + BtcAttestStore.OrderTagOf(row.Ref) : null;
        internal static string RaiseOrderAt(bool isSweep, long newestAt) => (isSweep ? "S" : "E") + Math.Max(0, newestAt).ToString("D19", System.Globalization.CultureInfo.InvariantCulture);

        internal static FixedFigures Of(VaultWithdrawalRow row)
        {
            var figures = OfItsTransactions(row);
            figures.RaiseOrder = RaiseOrderOf(FixedWithdrawal.InShort(row, figures));
            return figures;
        }

        private static FixedFigures OfItsTransactions(VaultWithdrawalRow row)
        {
            var newest = row.Pins.LastOrDefault(p => !p.Dead);
            var coins = row.LiveCoins();
            return new FixedFigures
            {
                Ref = row.Ref,
                Transactions = row.Pins.Count,
                CoinsNamed = row.Pins.Sum(p => p.Inputs.Count),
                LivePayments = BtcWithdrawals.LivePayments(row),
                FirstAt = row.Pins.Count == 0 ? null : row.Pins.Min(p => p.PinnedAtVfxHeight),
                Pays = newest == null ? null : newest.FeeRate > 0 ? newest.FeeRate : row.FeeRate,
                NewestAt = newest?.PinnedAtVfxHeight ?? 0,
                NewestFeeSats = newest?.FeeSats ?? 0,
                NewestChangeSats = newest?.ChangeSats ?? 0,
                MovingSince = BtcWithdrawals.MovingSince(row),
                Coins = coins,
                NewestCoins = newest == null || newest.Inputs.SequenceEqual(coins, StringComparer.Ordinal) ? null : newest.Inputs.ToList(),
                NewestTxid = newest?.Txid,
                NewestIsRelease = newest?.IsRelease == true,
                Releases = row.Pins.Count(p => p.IsRelease),
                LiveRelease = row.Pins.Any(p => !p.Dead && p.IsRelease),
                CoinSats = row.CoinSats,
                CoinHeights = row.CoinHeights,
                CoinsKeyScriptHex = row.CoinsKeyScriptHex,
            };
        }

        private static ILiteCollection<FixedFigures> Kept(LiteDatabase? db) => (db ?? BtcAttestStore.Db).GetCollection<FixedFigures>(Collection);

        /// <summary>
        /// The withdrawals whose row is being written, or was without what is kept here being written after it (that failed): what is kept of
        /// them is not read, after a failure not until the next start, which works all out anew. Not even once it is written again:
        /// that write may still be taken back, and what was kept before the failure would be read. In memory alone.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Behind = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Before a row is written. False when what is kept of it could not be written before: it is <see cref="Behind"/> for good.</summary>
        internal static bool RowChanges(string reference) => Behind.TryAdd(reference, true);

        /// <summary>Once it is: writes what is kept of it, nothing when it is not fixed on coins. <paramref name="inStep"/>: what <see cref="RowChanges"/> gave.</summary>
        /// <returns>Whether anything was kept of a row that is not fixed any more.</returns>
        internal static bool RowWritten(VaultWithdrawalRow row, bool inStep, LiteDatabase? db)
        {
            FailBetweenForTests?.Invoke();
            var ended = false;
            if (row.State == VaultWithdrawalState.Pinned) Kept(db).Upsert(Of(row));
            else ended = Kept(db).Delete(row.Ref);
            if (inStep) Behind.TryRemove(row.Ref, out _);
            return ended;
        }

        internal static Action? FailBetweenForTests;

        /// <summary>Whether the figures of the fixed rows were all worked out at the start: false after <see cref="WorkOutAll"/> failed, until the next one.</summary>
        internal static bool AllWorkedOut => _allWorkedOut;
        /// <summary>The rows whose figures are not read (<see cref="Behind"/>).</summary>
        internal static ICollection<string> NotRead => Behind.Keys;
        private static volatile bool _allWorkedOut;
        /// <summary>Whether they are from now on. Nothing is kept of the vaults' rows (<see cref="KeptFixedRows"/>) while they are not.</summary>
        internal static void NoteAllWorkedOut(bool allAre)
        {
            _allWorkedOut = allAre;
            KeptFixedRows.Forget();
        }

        /// <summary>Those kept of these withdrawals, by reference.</summary>
        internal static Dictionary<string, FixedFigures> KeptOf(IEnumerable<string> references, LiteDatabase db)
        {
            var found = new Dictionary<string, FixedFigures>(StringComparer.Ordinal);
            foreach (var some in references.Where(r => !Behind.ContainsKey(r)).Select(r => new BsonValue(r)).Chunk(500))
                foreach (var figures in Kept(db).Find(DbQuery.In("_id", some)))
                    found[figures.Ref] = figures;
            return found;
        }

        /// <summary>
        /// At node start, and after a snapshot's rows are copied in: every row's anew. Those kept are removed first, so whatever
        /// stops this on the way leaves rows that are read whole.
        /// </summary>
        public static void WorkOutAll(LiteDatabase db)
        {
            NoteAllWorkedOut(false);
            db.GetCollection(Collection).DeleteAll();
            try
            {
                var pinned = db.GetCollection(BtcAttestStore.Withdrawals).Query().Where(DbQuery.EQ(nameof(VaultWithdrawalRow.State), nameof(VaultWithdrawalState.Pinned)))
                    .Select("{ Ref: $._id }").ToEnumerable().Select(r => r["Ref"]).ToList();
                foreach (var some in pinned.Chunk(100))
                    Kept(db).InsertBulk(db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Find(DbQuery.In("_id", some))
                        .Where(r => r.State == VaultWithdrawalState.Pinned).Select(Of).ToList());
                NoteAllWorkedOut(true);
            }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"The figures of the fixed withdrawals could not be worked out; their rows are read whole: {ex.Message}", "FixedFigures.WorkOutAll()"); }
        }
    }

    /// <summary>
    /// A withdrawal, exit part or sweep fixed on coins, without its transactions: what its row says before them, and <see cref="FixedFigures"/>.
    /// Read whole, the rows of a vault with thousands of them held up a block for longer than a block takes, and filled the
    /// node's memory, to choose the coins of a few.
    /// </summary>
    /// <param name="PayableSats">BtcWithdrawals.PayableSats.</param>
    public sealed record FixedWithdrawal(string Ref, string SmartContractUID, bool IsBridgeExit, bool IsSweep, string DestinationScriptHex, long PayableSats,
        long MinPayoutShareSats, FixedFigures Says)
    {
        public long? Pays => Says.Pays;
        public List<string> Coins => Says.Coins;
        public List<string> NewestCoins => Says.NewestCoins ?? Says.Coins;

        private VaultWithdrawalRow? _whole;

        /// <summary>From a row that is fixed on coins, which <see cref="Whole"/> then gives.</summary>
        public static FixedWithdrawal Of(VaultWithdrawalRow row) => InShort(row, FixedFigures.Of(row)) with { _whole = row };

        /// <summary>From a row, or what was read of it (<see cref="ReadOfARow"/>), and its figures.</summary>
        internal static FixedWithdrawal InShort(VaultWithdrawalRow row, FixedFigures says) =>
            new(row.Ref, row.SmartContractUID, row.IsBridgeExit, row.IsSweep, row.DestinationScriptHex, BtcWithdrawals.PayableSats(row), row.MinPayoutShareSats, says);

        /// <summary>The row itself, with its transactions: read when first asked for, and kept.</summary>
        public VaultWithdrawalRow Whole(LiteDatabase? db) => _whole ??= RowOf(Ref, db);

        /// <summary>The row of one that is fixed on coins. A withdrawal's row is never deleted.</summary>
        public static VaultWithdrawalRow RowOf(string reference, LiteDatabase? db) =>
            BtcAttestStore.Withdrawal(reference, db) ?? throw new System.IO.IOException($"Withdrawal {reference} is fixed on coins but its row is missing.");

        /// <summary>
        /// The index on the fixed exit parts and sweeps, whose fee is raised by rule (BtcWithdrawals.RaiseStuckExitFees): 1 for
        /// those, 0 for every other row.
        /// </summary>
        internal const string RaisedByRuleIndexExpression = "IIF($.State = 'Pinned' AND ($.IsBridgeExit = true OR $.IsSweep = true), 1, 0)";
        internal const string RaisedByRuleIndexName = "RaisedByRule";

        /// <summary>The vault's: the rows <see cref="BtcAttestStore.WithdrawalsOf"/> gives for it that are fixed on coins, in its order.</summary>
        public static List<FixedWithdrawal> OfVault(string scUID, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(scUID)) return BtcAttestStore.WithdrawalsOf(scUID, VaultWithdrawalState.Pinned, db).Select(r => InShort(r, FixedFigures.Of(r))).ToList();
            var d = db ?? BtcAttestStore.Db;
            var collation = d.Collation;
            return Read(d, new[] { DbQuery.EQ(BtcAttestStore.VaultStateIndexExpression, scUID + "|" + VaultWithdrawalState.Pinned), DbQuery.EQ(BtcAttestStore.VaultStateIndexExpression, scUID) },
                vault => !string.IsNullOrEmpty(vault) && collation.Compare(vault, scUID) == 0);
        }

        // Count the parts whose coins RaiseExitTo will try. The fee alone can already rule out
        // the holder's minimum payout, before reading the coins to work out the change.
        internal static int PartsToRaise(string hash, long height, long rate) =>
            NodeStateFaultException.OnRead("the parts of a bridge exit", () =>
            {
                var exit = BsonExpression.Create("RequestHash = @0 AND RequestVfxHeight = @1", hash, height);
                return Read(BtcAttestStore.Db, new[] { exit }, _ => true)
                    .Count(r => r.IsBridgeExit && BtcWithdrawals.HasRoomForPayment(r.Says) && r.Pays < rate
                        && BtcCanonicalWithdrawal.CanPayAtLeast(r.PayableSats, rate, r.NewestCoins.Count, r.MinPayoutShareSats));
            });

        /// <summary>One of them by its reference, read as <see cref="OfVault"/> reads it; null when it is not fixed on coins.</summary>
        internal static FixedWithdrawal? InShortOf(string reference, LiteDatabase db) =>
            Read(db, new[] { DbQuery.EQ("_id", reference) }, _ => true).SingleOrDefault(r => r.Ref == reference);

        /// <summary>The exit parts and sweeps of every vault, through <see cref="RaisedByRuleIndexExpression"/>. In no particular order.</summary>
        public static List<FixedWithdrawal> RaisedByRule(LiteDatabase? db = null) =>
            Read(db ?? BtcAttestStore.Db, new[] { DbQuery.EQ(RaisedByRuleIndexExpression, 1) }, _ => true).Where(w => w.IsBridgeExit || w.IsSweep).ToList();

        /// <summary>
        /// Those of them whose newest transaction has been out for as long as the rule gives it at this block, and that it may raise once more
        /// as far as their figures tell; and any whose figures are not read. All of them while the figures were not worked out.
        /// </summary>
        internal static List<FixedWithdrawal> DueForRaise(long vfxHeight, LiteDatabase? db, FeeRaisePass? pass = null, int most = int.MaxValue)
        {
            if (!FixedFigures.AllWorkedOut) return RaisedByRule(db);
            var d = db ?? BtcAttestStore.Db;
            var behind = FixedFigures.NotRead.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var due = behind.Select(r => new BsonValue(r)).ToList();
            // A page of each kind suffices for the first page of the two together. The last tried
            // row can still be there after a rewind. Append a digit to start strictly after its tag.
            foreach (var (isSweep, after) in new[] { (false, (long)BtcAttestRules.StuckPinBlocks), (true, BtcWithdrawals.SweepStuckBlocks) })
            {
                if (vfxHeight < after) continue;
                var from = pass != null && pass.DueAt >= after
                    ? FixedFigures.RaiseOrderAt(isSweep, pass.DueAt - after) + pass.AfterTag + "0"
                    : FixedFigures.RaiseOrderAt(isSweep, 0);
                var to = FixedFigures.RaiseOrderAt(isSweep, vfxHeight - after) + new string('9', 40);
                if (string.CompareOrdinal(from, to) > 0) continue;
                due.AddRange(d.GetCollection(FixedFigures.Collection).Query()
                    .Where(DbQuery.Between(nameof(FixedFigures.RaiseOrder), from, to))
                    .OrderBy(BsonExpression.Create(nameof(FixedFigures.RaiseOrder)))
                    .Select("{ Ref: $._id }").ToEnumerable().Select(r => r["Ref"])
                    .Where(r => !behind.Contains(r.AsString)).Take(most));
            }
            return due.Chunk(500).SelectMany(some => Read(d, new[] { DbQuery.In("_id", some) }, _ => true)).Where(w => w.IsBridgeExit || w.IsSweep).DistinctBy(w => w.Ref).ToList();
        }

        /// <summary>What <see cref="Read"/> asks of a row: all of it stands before the row's transactions, which are then not read.</summary>
        internal static readonly string[] ReadOfARow =
        {
            "_id", nameof(VaultWithdrawalRow.SmartContractUID), nameof(VaultWithdrawalRow.State), nameof(VaultWithdrawalRow.IsBridgeExit), nameof(VaultWithdrawalRow.IsSweep),
            nameof(VaultWithdrawalRow.DestinationScriptHex), nameof(VaultWithdrawalRow.AmountSats), nameof(VaultWithdrawalRow.ShortfallShareSats), nameof(VaultWithdrawalRow.MinPayoutShareSats),
        };
        private static readonly string ReadOfARowText = "{ " + string.Join(", ", ReadOfARow.Select(f => $"{f}: $.{f}")) + " }";

        /// <summary>
        /// The fixed rows these conditions find, each once and in the order found, without their transactions; what those say is read
        /// from <see cref="FixedFigures"/>. A row with none kept is read whole, and so is one that names no destination.
        /// </summary>
        private static List<FixedWithdrawal> Read(LiteDatabase d, BsonExpression[] conditions, Func<string?, bool> ofVault)
        {
            const string pinned = nameof(VaultWithdrawalState.Pinned);
            var rows = d.GetCollection(BtcAttestStore.Withdrawals);
            var found = new Dictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal);
            foreach (var condition in conditions)
                foreach (var row in rows.Query().Where(condition).Select(ReadOfARowText).ToEnumerable())
                    if (row["State"].AsString == pinned && ofVault(row["SmartContractUID"].AsString))
                        found[row["_id"].AsString] = new VaultWithdrawalRow   // a field its release did not have yet reads as it does in a whole row
                        {
                            Ref = row["_id"].AsString, SmartContractUID = row["SmartContractUID"].AsString, IsBridgeExit = row["IsBridgeExit"] == true, IsSweep = row["IsSweep"] == true,
                            DestinationScriptHex = row["DestinationScriptHex"].AsString, AmountSats = row["AmountSats"].AsInt64,
                            ShortfallShareSats = row["ShortfallShareSats"].AsInt64, MinPayoutShareSats = row["MinPayoutShareSats"].AsInt64,
                        };
            var kept = FixedFigures.KeptOf(found.Keys, d);
            var read = found.Keys.ToDictionary(r => r, r => kept.TryGetValue(r, out var says) && found[r].DestinationScriptHex != null ? InShort(found[r], says) : null, StringComparer.Ordinal);
            foreach (var some in read.Where(r => r.Value == null).Select(r => new BsonValue(r.Key)).ToList().Chunk(100))
                foreach (var row in d.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Find(DbQuery.In("_id", some)))
                    if (row.State == VaultWithdrawalState.Pinned) read[row.Ref] = InShort(row, FixedFigures.Of(row));
            return found.Keys.Select(r => read[r]).Where(r => r != null).Select(r => r!).ToList();
        }
    }
}
