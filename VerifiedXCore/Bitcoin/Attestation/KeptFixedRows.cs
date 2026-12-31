using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Each vault's fixed withdrawals (<see cref="VaultFixedRows"/>), kept in memory from one block to the next. A block's start, an owner's
    /// figure, a waiting request and a sweep plan each need something of all of them, and each read every one from the store. Node-local and
    /// time only: what is kept is what a read gives, in the same order, and what the budget counts for a read (BtcWithdrawals.ChargeTakeableRead)
    /// is the same whether it is read or kept.
    /// </summary>
    /// <remarks>
    /// The rows' one writer (<see cref="BtcAttestStore.SaveWithdrawal(VaultWithdrawalRow, LiteDatabase?)"/>) changes them here and writes a
    /// mark of the vault beside the rows (<see cref="Marks"/>), another one at every write, never used before. Whoever asks reads the mark
    /// from the store first and takes what is kept only under that mark. So a write that is taken back takes its mark with it, and another
    /// thread that does not see a transaction's writes yet does not see its mark either: both read the rows again. A row whose write did not
    /// end (<see cref="FixedFigures.RowChanges"/>) leaves its vault unkept until the next start. A wipe, a restore and a start, which
    /// write rows without their writer, let go of everything (<see cref="Forget"/>). Above <see cref="MaxBytes"/> only idle vaults make room.
    /// Memory follows the fixed rows, about 600 bytes each for a typical payment on one coin. A block can use several
    /// large vaults together. Refusing even one would read all its rows again every block.
    /// </remarks>
    internal static class KeptFixedRows
    {
        /// <summary>
        /// By vault (one entry for every spelling the store takes for one): the mark its fixed rows were last written under. In no snapshot
        /// slot and no state commitment, like <see cref="FixedFigures"/>.
        /// </summary>
        internal const string Marks = "btc_vault_fixed_marks";

        public const long MaxBytes = 128L << 20;
        /// <summary>Tests only: a smaller limit than <see cref="MaxBytes"/>.</summary>
        internal static long? MaxBytesForTests;
        private static long Limit => MaxBytesForTests ?? MaxBytes;
        /// <summary>A vault asked for within this many blocks is not let go for another: two rounds of the retries that come every so many.</summary>
        private const long KeptForBlocks = 2 * BtcAttestRules.TakeRetryBlocks;
        private const long EntryBytes = 1_024;

        private sealed class Entry
        {
            public long Mark;
            public VaultFixedRows Rows = null!;
            /// <summary>Somebody reads these: the next write changes a copy.</summary>
            public bool HandedOut;
            public long UsedAt;
            public long Bytes => EntryBytes + Rows.Bytes;
        }

        private static readonly object Gate = new();
        private static readonly Dictionary<string, Entry> _byVault = new(StringComparer.Ordinal);
        /// <summary>The vaults with a row being written, and those one was not written to its end of: how many each.</summary>
        private static readonly Dictionary<string, int> _changing = new(StringComparer.Ordinal);
        private static long _bytes;
        private static long? _trimmedAt;
        /// <summary>Moves on when everything is let go: a read that began before is not kept.</summary>
        private static long _forgotten;
        // A rollback drops the entries but does not end another thread's write. Only Forget clears those.
        private static long _writesReset;

        /// <summary>Tests only: every call reads the store.</summary>
        internal static bool OffForTests;
        /// <summary>Tests only: every answer from memory is compared with the store's.</summary>
        internal static bool CheckForTests;
        /// <summary>Vaults read from the store (tests).</summary>
        internal static long StoreReadsForTests => Interlocked.Read(ref _storeReads);
        private static long _storeReads;
        internal static long BytesForTests { get { lock (Gate) return _bytes; } }

        /// <summary>The vault's fixed rows as the store has them for this thread now.</summary>
        public static VaultFixedRows Of(string scUID, LiteDatabase? db = null)
        {
            var store = db ?? BtcAttestStore.Db;
            if (OffForTests || !FixedFigures.AllWorkedOut || store == null || string.IsNullOrEmpty(scUID)) return FromStore(scUID, store);
            var key = KeyOf(store, scUID);
            long mark, forgotten;
            for (int attempt = 0; ; attempt++)
            {
                mark = MarkOf(store, scUID);
                lock (Gate)
                {
                    forgotten = _forgotten;
                    if (_byVault.TryGetValue(key, out var kept) && kept.Mark == mark)
                    {
                        (kept.HandedOut, kept.UsedAt) = (true, Now);
                        Trim(kept.UsedAt);
                        if (CheckForTests) Check(kept.Rows, FromStore(scUID, store), scUID);
                        return kept.Rows;
                    }
                    // A write may have finished between the two reads. Try its mark once more.
                    if (attempt != 0 || (kept == null && !_changing.ContainsKey(key))) break;
                }
            }
            var rows = FromStore(scUID, store);
            if (MarkOf(store, scUID) != mark) return rows; // written while they were read
            lock (Gate)
                if (forgotten == _forgotten && !_changing.ContainsKey(key)) Keep(key, new Entry { Mark = mark, Rows = rows, HandedOut = true });
            return rows;
        }

        private static VaultFixedRows FromStore(string scUID, LiteDatabase? store)
        {
            Interlocked.Increment(ref _storeReads);
            return VaultFixedRows.Of(FixedWithdrawal.OfVault(scUID, store));
        }

        /// <summary>
        /// Keep serving the old mark until the new one is written. A read in between must not populate an empty entry.
        /// </summary>
        internal static Change Writing(VaultWithdrawalRow row, LiteDatabase? db)
        {
            var store = db ?? BtcAttestStore.Db;
            if (store == null || string.IsNullOrEmpty(row.SmartContractUID)) return default;
            var key = KeyOf(store, row.SmartContractUID);
            lock (Gate)
            {
                _changing[key] = _changing.GetValueOrDefault(key) + 1;
                _byVault.TryGetValue(key, out var kept);
                return new Change(key, kept, _writesReset);
            }
        }

        internal readonly record struct Change(string? Key, object? Kept, long WritesReset);

        // A partial write can leave the old mark on a new row. No entry is safe until the figures are rebuilt.
        internal static void Failed(Change change)
        {
            if (change.Key == null) return;
            lock (Gate) Remove(change.Key, out _);
        }

        private static bool End(string key)
        {
            if (_changing.GetValueOrDefault(key) is > 1 and var others)
            {
                _changing[key] = others - 1;
                return false;
            }
            return _changing.Remove(key);
        }

        /// <summary>
        /// Once a row and its figures are: the vault's next mark, and the row as it is now among those kept. Nothing here changes for one that is
        /// not fixed on coins and was not before (<paramref name="wasFixed"/>).
        /// </summary>
        internal static void Written(Change change, VaultWithdrawalRow row, bool wasFixed, LiteDatabase? db)
        {
            if (change.Key == null) return;
            var store = db ?? BtcAttestStore.Db;
            var kept = (Entry?)change.Kept;
            var isFixed = row.State == VaultWithdrawalState.Pinned;
            if (!isFixed && !wasFixed)
            {
                lock (Gate) if (change.WritesReset == _writesReset) End(change.Key);
                return;
            }
            // What was kept is of the rows this thread sees when it is under the mark this thread sees.
            if (kept != null && kept.Mark != MarkOf(store, row.SmartContractUID)) kept = null;
            var mark = NextMark(store, row.SmartContractUID);
            // Read back, so that what is kept of it is what any later read gives.
            var now = isFixed && kept != null ? FixedWithdrawal.InShortOf(row.Ref, store) : null;
            if (isFixed && now == null) kept = null;
            lock (Gate)
            {
                if (change.WritesReset != _writesReset) return;
                Remove(change.Key, out var previous); // account for its old size before changing it
                if (!End(change.Key) || kept == null || previous != kept) return;
                if (kept.HandedOut) (kept.Rows, kept.HandedOut) = (kept.Rows.Copy(), false);
                kept.Rows.Set(row.Ref, now);
                kept.Mark = mark;
                Keep(change.Key, kept);
            }
        }

        // A rollback can undo the new marks too. Do not clear a failed write's guard.
        internal static void RolledBack()
        {
            lock (Gate)
            {
                _forgotten++;
                _byVault.Clear();
                _bytes = 0;
                _trimmedAt = null;
            }
        }

        /// <summary>Everything kept is let go, and nothing being read now is kept: the rows were written without their writer, or are another store's.</summary>
        internal static void Forget()
        {
            lock (Gate)
            {
                _forgotten++;
                _byVault.Clear();
                _writesReset++;
                _changing.Clear();
                _bytes = 0;
                _trimmedAt = null;
            }
        }

        // Called under Gate, as the two below.
        private static void Keep(string key, Entry entry)
        {
            Remove(key, out _);
            entry.UsedAt = Now;
            _byVault[key] = entry;
            _bytes += entry.Bytes;
            Trim(entry.UsedAt);
            // Only fixed rows can exceed the target. A vault with just waiting requests has none.
            if (_bytes > Limit && entry.Rows.Count == 0) Remove(key, out _);
        }

        // Active vaults can stay above the target. Look for idle ones just once per block, even on reads alone.
        private static void Trim(long height)
        {
            if (_bytes <= Limit || _trimmedAt == height) return;
            _trimmedAt = height;
            foreach (var idle in _byVault.Where(e => e.Value.UsedAt < height - KeptForBlocks).OrderBy(e => e.Value.UsedAt).Select(e => e.Key).ToList())
            {
                Remove(idle, out _);
                if (_bytes <= Limit) break;
            }
        }

        private static void Remove(string key, out Entry? was)
        {
            if (_byVault.Remove(key, out was)) _bytes -= was.Bytes;
        }

        private static long Now => Globals.LastBlock?.Height ?? 0;

        private static string KeyOf(LiteDatabase store, string scUID) => BtcAttestStore.StoreKey(store) + "|" + BtcAttestStore.VaultKey(store, scUID);

        private static long MarkOf(LiteDatabase store, string scUID) =>
            store.GetCollection(Marks).FindById(BtcAttestStore.VaultKey(store, scUID)) is { } mark ? mark["Mark"].AsInt64 : 0;

        private static long NextMark(LiteDatabase store, string scUID)
        {
            var mark = Random.Shared.NextInt64(1, long.MaxValue);
            store.GetCollection(Marks).Upsert(new BsonDocument { ["_id"] = BtcAttestStore.VaultKey(store, scUID), ["Mark"] = mark });
            return mark;
        }

        private static void Check(VaultFixedRows kept, VaultFixedRows read, string scUID)
        {
            static string Text(VaultFixedRows rows) => Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                rows.Count, rows.Transactions, rows.CoinsNamed, rows.Bytes, Fees = rows.SweepFees(false), AtCeiling = rows.SweepFees(true), Keys = rows.SweptKeys.OrderBy(k => k, StringComparer.Ordinal), rows.SweptSum, All = rows.All(),
                Payments = rows.PaymentsByKey() is { } sums ? new { Keys = sums.Keys.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => new { k.Key, k.Value.Exit, Values = k.Value.Values() }), Others = rows.Others(sums) } : null,
            });
            var (a, b) = (Text(kept), Text(read));
            if (a != b) throw new InvalidOperationException($"The fixed rows kept of {scUID} are not the store's.\nkept: {a}\nread: {b}");
        }
    }
}
