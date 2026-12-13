using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// What a retry pass reads of one vault, read once and kept for the pass's later rows of that vault: its shortfall
        /// figure, its free coins, its keys, its kept payments and the coins a fee rate may take. A pass tries every
        /// waiting row of a vault, and a row that cannot be fixed writes nothing but why it waits; each row used to read all
        /// of these again (the owner figure alone reads the vault's deposits, young coins, sweep fees and free coins), so
        /// rows a vault's owner queued cost every node a full read of the vault apiece, on every retry.
        /// What is kept is what a read now would return. It is read only while a row is being judged, before the row writes
        /// anything of its own (<see cref="BeginRowReads"/>): a row about to be fixed or settled, or an exit about to be
        /// tried, drops it all first (<see cref="EndRowReads"/>), as those write state the store does not count (the vault's
        /// ledger, its figures). A row that waits on writes only why it waits, which nothing kept reads. And an entry is read
        /// again whenever the store has been written meanwhile (<see cref="BtcAttestStore.WritesVersion"/>). The same rows
        /// are fixed on the same coins in the same order as before.
        /// Only the thread running the pass reads what is kept; anything else reads the store as before.
        /// </summary>
        private sealed class VaultReads
        {
            public long Version;
            public long FigureHeight;
            public VaultShortfall? Figure;
            public string? FreeCoinsKey;
            public List<VaultCoinRow>? FreeCoins;
            public List<VaultDepositScriptRow>? Scripts;
            public long PaymentsFrom;
            public List<VaultPaymentRow>? Payments;
            public long TakeableHeight;
            public Dictionary<long, List<(VaultCoinRow Coin, List<VaultWithdrawalRow> Holders)>>? Takeable;
        }

        [ThreadStatic] private static Dictionary<string, VaultReads>? _retryReads;
        [ThreadStatic] private static LiteDatabase? _retryReadsDb;
        [ThreadStatic] private static bool _rowReadsOpen;

        /// <summary>Opens a retry pass's reads (nested passes share the outer one's); disposed, they are dropped.</summary>
        private static RetryReadsScope RetryReadsOnce(LiteDatabase? db)
        {
            if (_retryReads != null) return new RetryReadsScope(false);
            _retryReads = new Dictionary<string, VaultReads>(StringComparer.Ordinal);
            _retryReadsDb = db;
            return new RetryReadsScope(true);
        }

        private readonly struct RetryReadsScope : IDisposable
        {
            private readonly bool _owns;
            public RetryReadsScope(bool owns) => _owns = owns;
            public void Dispose()
            {
                if (!_owns) return;
                _retryReads = null;
                _retryReadsDb = null;
                _rowReadsOpen = false;
            }
        }

        /// <summary>A row of the open pass is about to be judged: what the pass keeps may be read until the row writes.</summary>
        private static void BeginRowReads() => _rowReadsOpen = _retryReads != null;

        /// <summary>
        /// The row being judged is about to be fixed or settled, or an exit tried: everything kept is dropped and nothing
        /// more is read from it until the next row, as those write more than the store counts.
        /// </summary>
        private static void EndRowReads()
        {
            _rowReadsOpen = false;
            _retryReads?.Clear();
        }

        /// <summary>What the open pass keeps of this vault, current with the store; null outside a pass or for another database.</summary>
        private static VaultReads? RetryReadsOf(string? scUID, LiteDatabase? db)
        {
            if (_retryReads == null || !_rowReadsOpen || string.IsNullOrEmpty(scUID) || !ReferenceEquals(_retryReadsDb, db)) return null;
            var version = BtcAttestStore.WritesVersion;
            if (!_retryReads.TryGetValue(scUID, out var reads) || reads.Version != version)
                _retryReads[scUID] = reads = new VaultReads { Version = version };
            return reads;
        }

        /// <summary><see cref="ShortfallOf"/>, read once per pass.</summary>
        private static VaultShortfall? KeptShortfall(string scUID, long vfxHeight, LiteDatabase? db) =>
            RetryReadsOf(scUID, db) is { Figure: { } figure } reads && reads.FigureHeight == vfxHeight ? figure : null;

        private static void KeepShortfall(string scUID, long vfxHeight, LiteDatabase? db, VaultShortfall figure)
        {
            if (RetryReadsOf(scUID, db) is not { } reads) return;
            reads.FigureHeight = vfxHeight;
            reads.Figure = figure;
        }

        /// <summary>The vault's keys (<see cref="BtcAttestStore.ScriptRowsForVault"/>), read once per pass.</summary>
        private static List<VaultDepositScriptRow> ScriptsOf(string scUID, LiteDatabase? db)
        {
            if (RetryReadsOf(scUID, db) is not { } reads) return BtcAttestStore.ScriptRowsForVault(scUID, db);
            return reads.Scripts ??= BtcAttestStore.ScriptRowsForVault(scUID, db);
        }

        /// <summary>The vault's kept payments seen from <paramref name="seenFrom"/> (<see cref="BtcAttestStore.PaymentsOfSeenSince"/>), read once per pass.</summary>
        private static List<VaultPaymentRow> PaymentsSeenSince(string scUID, long seenFrom, LiteDatabase? db)
        {
            if (RetryReadsOf(scUID, db) is not { } reads) return BtcAttestStore.PaymentsOfSeenSince(scUID, seenFrom, db);
            if (reads.Payments == null || reads.PaymentsFrom != seenFrom)
            {
                reads.Payments = BtcAttestStore.PaymentsOfSeenSince(scUID, seenFrom, db);
                reads.PaymentsFrom = seenFrom;
            }
            return reads.Payments;
        }

        /// <summary>
        /// The coins a withdrawal's transaction may be built on under the vault's key <paramref name="keyScriptHex"/>, read
        /// once per pass (BtcCanonicalWithdrawal). Not changed by its callers, which build lists of their own from it.
        /// </summary>
        internal static List<VaultCoinRow> FreeCoinsRead(string scUID, string keyScriptHex, LiteDatabase? db, Func<List<VaultCoinRow>> read)
        {
            if (RetryReadsOf(scUID, db) is not { } reads) return read();
            if (reads.FreeCoins == null || reads.FreeCoinsKey != keyScriptHex)
            {
                reads.FreeCoins = read();
                reads.FreeCoinsKey = keyScriptHex;
            }
            return reads.FreeCoins;
        }

        /// <summary><see cref="TakeableCoins"/> at one fee rate, read once per pass.</summary>
        private static List<(VaultCoinRow Coin, List<VaultWithdrawalRow> Holders)> TakeableCoinsRead(string scUID, long feeRate, long vfxHeight, LiteDatabase? db,
            Func<List<(VaultCoinRow, List<VaultWithdrawalRow>)>> read)
        {
            if (RetryReadsOf(scUID, db) is not { } reads) return read();
            if (reads.Takeable == null || reads.TakeableHeight != vfxHeight)
            {
                reads.Takeable = new Dictionary<long, List<(VaultCoinRow, List<VaultWithdrawalRow>)>>();
                reads.TakeableHeight = vfxHeight;
            }
            if (!reads.Takeable.TryGetValue(feeRate, out var takeable))
                reads.Takeable[feeRate] = takeable = read();
            return takeable;
        }

        /// <summary>
        /// Whether a transaction with these outputs could pay the row at all: one of them pays its destination at least an
        /// output Bitcoin relays (the first test of <see cref="PaidOutput"/>). One that does not is never matched to it,
        /// whatever its share of the vault's shortfall.
        /// </summary>
        private static bool CouldPay(VaultWithdrawalRow row, IReadOnlyList<BtcTxOutput>? outputs) =>
            outputs != null && !string.IsNullOrEmpty(row.DestinationScriptHex)
            && outputs.Any(o => string.Equals(o.ScriptHex, row.DestinationScriptHex, StringComparison.OrdinalIgnoreCase) && o.Sats >= BtcCanonicalWithdrawal.DustSats);
    }
}
