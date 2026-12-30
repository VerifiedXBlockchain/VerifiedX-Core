using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// What settling a Bitcoin report and freeing a withdrawal's coins ask of the withdrawals' rows for
        /// each coin: which coins a row holds, and which rows have a given transaction. A row names every coin of every
        /// transaction it has, and was read whole for each of its coins, several times over. Here it is read once, and again
        /// after it is saved.
        /// Kept are only these answers, copied as the row is read, never the row: a caller that changes a row reads it for
        /// itself. They are what reading the store now would give: a row's saving drops its answers (<see cref="RowSaved"/>),
        /// and a write by any other thread drops them all (but for why a waiting row waits, which none of them says). So the same
        /// rows are settled, voided and freed in the same order. They live in memory, within one step of a block's apply, on its thread.
        /// </summary>
        private sealed class RowReads
        {
            public LiteDatabase? Db;
            /// <summary>The writes to the store that were not this thread's.</summary>
            public long WritesOfOthers;
            /// <summary>By reference, the coins the live transactions of a fixed row spend; null for a row that holds none.</summary>
            public readonly Dictionary<string, HashSet<string>?> Holds = new(StringComparer.Ordinal);
            /// <summary>By vault and transaction, the rows with a pin of it.</summary>
            public readonly Dictionary<(string Vault, string Txid), List<PinnedByRead>> PinnedBy = new();
            /// <summary>How the database compares references.</summary>
            public Collation Collation => _collation ??= (Db ?? BtcAttestStore.Db).Collation;
            private Collation? _collation;
        }

        /// <summary>A row with a pin of a transaction, as <see cref="BtcAttestStore.WithdrawalsPinnedBy"/> gave it.</summary>
        /// <param name="Pays">The coins the row's pin of the transaction spends, one set for each pin of it that is not a release.</param>
        /// <param name="Fixed">The chain fixed the transaction for the row, a release or a payment; not when it only settled the row by what it paid.</param>
        private sealed record PinnedByRead(string Ref, VaultWithdrawalState State, string? SettledTxid, List<HashSet<string>> Pays, bool Fixed, bool SettledByAnother, bool IsBridgeExit)
        {
            /// <summary>The row was looked at for one coin of the transaction and had nothing to write; nor has it for the others.</summary>
            public bool NothingToWrite;
        }

        /// <summary>As many rows' coins are kept at once: no step needs more together, and past it they are only read again.</summary>
        private const int MostRowReadsKept = 1_000;
        /// <summary>And as many transactions' rows: a report goes through its transactions one after the other.</summary>
        private const int MostPinnedByKept = 16;

        [ThreadStatic] private static RowReads? _rowReads;

        /// <summary>Opens a step's reads of rows (a step inside another shares the outer one's); disposed, they are dropped.</summary>
        internal static RowReadsScope RowReadsOnce(LiteDatabase? db)
        {
            if (_rowReads != null) return new RowReadsScope(false);
            _rowReads = new RowReads { Db = db, WritesOfOthers = WritesOfOthers() };
            return new RowReadsScope(true);
        }

        internal readonly struct RowReadsScope : IDisposable
        {
            private readonly bool _owns;
            public RowReadsScope(bool owns) => _owns = owns;
            public void Dispose() { if (_owns) _rowReads = null; }
        }

        private static long WritesOfOthers() => BtcAttestStore.WritesVersion - BtcAttestStore.WritesOnThisThread;

        /// <summary>What the open step keeps, current with the store; null outside a step or for another database.</summary>
        private static RowReads? RowReadsOf(LiteDatabase? db)
        {
            if (_rowReads is not { } reads || !ReferenceEquals(reads.Db, db)) return null;
            var others = WritesOfOthers();
            if (others != reads.WritesOfOthers)
            {
                reads.Holds.Clear();
                reads.PinnedBy.Clear();
                reads.WritesOfOthers = others;
            }
            return reads;
        }

        /// <summary>
        /// A withdrawal's row is being saved (<see cref="BtcAttestStore.SaveWithdrawal(VaultWithdrawalRow, LiteDatabase?)"/>): what was
        /// read of it is read again. A row whose coins were not kept under this very reference may be kept under one the database
        /// takes for the same: then all are. Of the transactions, those it has, and those it had under such a reference.
        /// </summary>
        internal static void RowSaved(VaultWithdrawalRow row)
        {
            if (_rowReads is not { } reads) return;
            if (!reads.Holds.Remove(row.Ref)) reads.Holds.Clear();
            foreach (var (key, rows) in reads.PinnedBy)
                if (row.Pins.Any(p => p.Txid == key.Txid) || rows.Any(r => reads.Collation.Compare(r.Ref, row.Ref) == 0))
                    reads.PinnedBy.Remove(key);
        }

        /// <summary>Rows were saved together (<see cref="BtcAttestStore.SaveWaitingReasons"/>): all are read again.</summary>
        internal static void RowsSaved()
        {
            _rowReads?.Holds.Clear();
            _rowReads?.PinnedBy.Clear();
        }

        /// <summary>Whether the row at <paramref name="reference"/> holds the coin, when it was read already and not saved since; null otherwise.</summary>
        private static bool? KnownToHold(string reference, string outpoint, LiteDatabase? db) =>
            RowReadsOf(db) is { } reads && reads.Holds.TryGetValue(reference, out var holds) ? holds?.Contains(outpoint) == true : null;

        /// <summary>The row at <paramref name="reference"/> when it holds the coin (<see cref="HoldersOf"/>), read from the store.</summary>
        private static VaultWithdrawalRow? HolderAt(string reference, string outpoint, LiteDatabase? db)
        {
            if (KnownToHold(reference, outpoint, db) == false) return null;
            var row = BtcAttestStore.Withdrawal(reference, db);
            if (row == null) return null;
            var holds = CoinsHeldBy(row);
            if (RowReadsOf(db) is { } reads && row.Ref == reference)
            {
                if (reads.Holds.Count >= MostRowReadsKept) reads.Holds.Clear();
                reads.Holds[reference] = holds;
            }
            return holds?.Contains(outpoint) == true ? row : null;
        }

        /// <summary>The reference of the row <see cref="HolderAt"/> gives, the row read only when that is not known.</summary>
        private static string? HolderRefAt(string reference, string outpoint, LiteDatabase? db) =>
            KnownToHold(reference, outpoint, db) is { } holds ? holds ? reference : null : HolderAt(reference, outpoint, db)?.Ref;

        private static HashSet<string>? CoinsHeldBy(VaultWithdrawalRow row)
        {
            if (row.State != VaultWithdrawalState.Pinned) return null;
            var holds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pin in row.Pins)
                if (!pin.Dead) holds.UnionWith(pin.Inputs);
            return holds;
        }

        /// <summary>The vault's rows with a pin of the transaction (<see cref="BtcAttestStore.WithdrawalsPinnedBy"/>), by reference.</summary>
        private static List<PinnedByRead> RowsPinnedBy(string vault, string txid, LiteDatabase? db)
        {
            var reads = RowReadsOf(db);
            if (reads != null && reads.PinnedBy.TryGetValue((vault, txid), out var kept)) return kept;
            var rows = BtcAttestStore.WithdrawalsPinnedBy(vault, txid, db)
                .Select(r => new PinnedByRead(r.Ref, r.State, r.SettledTxid,
                    r.Pins.Where(p => !p.IsRelease && p.Txid == txid).Select(p => p.Inputs.ToHashSet(StringComparer.Ordinal)).ToList(),
                    r.Pins.Any(p => p.Txid == txid && p.ByUnfixedPayment != true),
                    !r.IsSweep && r.State == VaultWithdrawalState.Settled && r.SettledTxid != txid
                        && r.Pins.Any(p => p.Txid == r.SettledTxid && p.ByUnfixedPayment == true), r.IsBridgeExit))
                .OrderBy(r => r.Ref, StringComparer.Ordinal).ToList();
            if (reads == null) return rows;
            if (reads.PinnedBy.Count >= MostPinnedByKept) reads.PinnedBy.Clear();
            reads.PinnedBy[(vault, txid)] = rows;
            return rows;
        }

        /// <summary>Whether these rows still stand as they were read: this very list is still the one kept for the transaction.</summary>
        private static bool StillStand(List<PinnedByRead> rows, string vault, string txid, LiteDatabase? db) =>
            RowReadsOf(db) is { } reads && reads.PinnedBy.TryGetValue((vault, txid), out var kept) && ReferenceEquals(kept, rows);
    }
}
