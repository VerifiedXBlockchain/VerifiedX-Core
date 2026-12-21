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
            public int FreeCoinsRead;
            public List<VaultDepositScriptRow>? Scripts;
            public long PaymentsFrom;
            public List<VaultPaymentRow>? Payments;
            public long TakeableHeight;
            public List<TakeableFact>? Takeable;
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
            _chargedVaults = null;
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
                _chargedVaults = null;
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
            _chargedVaults?.Clear(); // what is read from now on is read again, and counted again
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
        internal static List<VaultCoinRow> FreeCoinsRead(string scUID, string keyScriptHex, LiteDatabase? db, Func<(List<VaultCoinRow> Coins, int Read)> read)
        {
            if (RetryReadsOf(scUID, db) is not { } reads)
            {
                var direct = read();
                ChargePinRead(scUID, direct.Read, always: true);
                return direct.Coins;
            }
            if (reads.FreeCoins == null || reads.FreeCoinsKey != keyScriptHex)
            {
                (reads.FreeCoins, reads.FreeCoinsRead) = read();
                reads.FreeCoinsKey = keyScriptHex;
            }
            ChargePinRead(scUID, reads.FreeCoinsRead, always: false);
            return reads.FreeCoins;
        }

        // ── The block's budget for reading free coins (from Globals.VaultPinBudgetHeight) ──────────────────

        /// <summary>
        /// The free coin rows the withdrawals one block tries to fix may read, all vaults together: each try read every free
        /// coin of its vault again, so a vault of many coins and many requests made a block's apply grow with the two
        /// multiplied. A vault's free coins are counted when a pass first reads them and again after each fix (which makes
        /// the next try read them again), never by whether this node's copy was kept, so every node counts alike. Once spent,
        /// a withdrawal is not tried in this block: it keeps waiting, and the retry of every waiting withdrawal (every
        /// BtcAttestRules.TakeRetryBlocks blocks, well inside its expiry) tries it again with a block's budget. The first try
        /// of a block is never held back, whatever its vault holds. Bridge exits are not held back. A withdrawal held back is
        /// tried again at the next block's start, ahead of that block's own requests (<see cref="RetryHeldByPinBudget"/>).
        /// </summary>
        public const int PinCoinReadBudget = 50_000;
        /// <summary>Tests only: a smaller budget.</summary>
        internal static int? PinCoinReadBudgetForTests;
        /// <summary>Why a withdrawal waits that the block's budget held back.</summary>
        public const string PinBudgetWaitingReason = "the withdrawals of its block read their share of vault coins first; it is tried again in the next block";

        private sealed class PinBudget { public LiteDatabase? Db; public long Height; public long Used; }
        private static PinBudget? _pinBudget;
        /// <summary>The vaults whose free coins the open pass has counted since its last fix.</summary>
        [ThreadStatic] private static HashSet<string>? _chargedVaults;

        /// <summary>At a block's start: the block's budget, from Globals.VaultPinBudgetHeight; none below it.</summary>
        private static void OpenPinBudget(long vfxHeight, LiteDatabase? db) =>
            _pinBudget = vfxHeight >= Globals.VaultPinBudgetHeight ? new PinBudget { Db = db, Height = vfxHeight } : null;

        /// <summary>Whether this block's budget is spent, so a withdrawal is not tried now.</summary>
        private static bool PinBudgetSpent(long vfxHeight, LiteDatabase? db) =>
            _pinBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db)
            && budget.Used >= (PinCoinReadBudgetForTests ?? PinCoinReadBudget);

        /// <summary>
        /// Counts <paramref name="rows"/> free coins of <paramref name="scUID"/> read for the block's budget: a read outside a
        /// pass's kept reads always (<paramref name="always"/>), one inside them once per vault until the next fix.
        /// </summary>
        private static void ChargePinRead(string scUID, int rows, bool always)
        {
            if (_pinBudget == null || _retryReads == null) return; // only the passes of a block's apply count
            if (!always)
            {
                _chargedVaults ??= new HashSet<string>(StringComparer.Ordinal);
                if (!_chargedVaults.Add(scUID)) return;
            }
            _pinBudget.Used += rows;
        }

        /// <summary>
        /// At a block's start (from Globals.VaultPinBudgetHeight): the withdrawals the last block held back are tried again,
        /// themselves only, within this block's budget and before this block's own requests. Waiting only for the retry of
        /// every waiting withdrawal (every BtcAttestRules.TakeRetryBlocks blocks), a vault of many coins was fixed a few
        /// withdrawals a pass, and the rest of a long queue reached its expiry and was refunded instead of paid. Not every
        /// waiting row of their vaults: one that cannot be built, ahead of them by its fee rate, would spend the block's budget
        /// on its own failed read every block and hold them back again.
        /// They are tried vault by vault (<see cref="HeldInTurn"/>), not by fee rate alone: a vault whose every try spends the
        /// budget (many coins) and whose requester asked the highest rate was tried first every block, so the withdrawals of
        /// every other vault were held again until they expired. Once the budget is spent, the rest are only settled by a
        /// payment Bitcoin already shows for them, as before, and stay held for the next block.
        /// </summary>
        private static void RetryHeldByPinBudget(long vfxHeight, LiteDatabase? db)
        {
            if (_pinBudget == null || vfxHeight % BtcAttestRules.TakeRetryBlocks == 0) return; // that block retries every waiting row
            using (RetryReadsOnce(db))
                foreach (var held in HeldInTurn(BtcAttestStore.WithdrawalsHeldByPinBudget(db).Where(w => !w.IsBridgeExit), vfxHeight))
                {
                    BeginRowReads();
                    if (PinBudgetSpent(vfxHeight, db))
                    {
                        VaultShortfall? figure = null;
                        if (held.State == VaultWithdrawalState.Waiting && !string.IsNullOrEmpty(held.DestinationScriptHex))
                            ClaimRememberedPayment(held, vfxHeight, db, ref figure);
                        continue;
                    }
                    TryPin(held, vfxHeight, db);
                }
        }

        /// <summary>
        /// The order a block's start tries held-back withdrawals in: each vault's first in turn (<see cref="InTurn"/>), then each
        /// vault's second, and so on. The vaults of one round are in an order the block's height fixes (a digest of the height
        /// and the vault), the same on every node and different from one block to the next, so no vault, and no requester of
        /// many withdrawals, is first in every block.
        /// </summary>
        internal static IEnumerable<VaultWithdrawalRow> HeldInTurn(IEnumerable<VaultWithdrawalRow> held, long vfxHeight) =>
            held.GroupBy(w => w.SmartContractUID ?? "", StringComparer.Ordinal)
                .SelectMany(vault =>
                {
                    var turn = TurnOf($"{vfxHeight}|{vault.Key}");
                    // From Globals.HeldRowsTurnHeight a vault's own held withdrawals are turned by the height too, so no request
                    // (an unbuildable one at the highest fee rate, sent every block) is first in its vault in every block.
                    var inVault = vfxHeight >= Globals.HeldRowsTurnHeight
                        ? vault.OrderBy(w => TurnOf($"{vfxHeight}|{w.Ref}"), StringComparer.Ordinal).ThenBy(w => w.Ref, StringComparer.Ordinal)
                        : InTurn(vault);
                    return inVault.Select((row, round) => (Row: row, Round: round, Turn: turn));
                })
                .OrderBy(x => x.Round).ThenBy(x => x.Turn, StringComparer.Ordinal).ThenBy(x => x.Row.Ref, StringComparer.Ordinal)
                .Select(x => x.Row);

        private static string TurnOf(string text) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

        /// <summary>Tests only: what this block's budget has counted (-1 with none open).</summary>
        internal static long PinBudgetUsedForTests => _pinBudget?.Used ?? -1;

        /// <summary>What <see cref="TakeableCoins"/> needs at every fee rate (<see cref="ReadTakeableFacts"/>), read once per pass.</summary>
        private static List<TakeableFact> TakeableCoinsRead(string scUID, long vfxHeight, LiteDatabase? db, Func<List<TakeableFact>> read)
        {
            if (RetryReadsOf(scUID, db) is not { } reads) return read();
            if (reads.Takeable == null || reads.TakeableHeight != vfxHeight)
            {
                reads.Takeable = read();
                reads.TakeableHeight = vfxHeight;
            }
            return reads.Takeable;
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
