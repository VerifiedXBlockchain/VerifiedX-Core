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
        /// are fixed on the same coins in the same order as before. One exception: the coins a withdrawal paying more may
        /// take are kept across a plain fix, less the coins the fix spends (<see cref="PinInPass"/>).
        /// Only the thread running the pass reads what is kept; anything else reads the store as before.
        /// </summary>
        private sealed class VaultReads
        {
            public long Version;
            public long FigureHeight;
            public VaultShortfall? Figure;
            public string? FreeCoinsKey;
            public (List<VaultCoinRow> Coins, int Read, bool StoppedEarly)? FreeCoins;
            /// <summary>The last coin searched to cover an amount (<see cref="CoveringCoinRead"/>).</summary>
            public (string Key, long AmountSats, (List<VaultCoinRow> Coins, int Read, bool StoppedEarly) Found)? Covering;
            public List<VaultDepositScriptRow>? Scripts;
            public long PaymentsFrom;
            public List<VaultPaymentRow>? Payments;
            /// <summary>By payment, the first two open withdrawals it may pay (<see cref="LeftToItsHolders"/>).</summary>
            public readonly Dictionary<string, List<string>> MayBePaidBy = new(StringComparer.Ordinal);
            /// <summary><see cref="AwaitedPayments"/>.</summary>
            public Dictionary<string, long>? Awaited;
            public long TakeableHeight;
            public List<TakeableFact>? Takeable;
            /// <summary>What they are chosen from, from Globals.CoinsInValueOrderHeight (<see cref="HeldCoinsRead"/>).</summary>
            public HeldCoins? Held;
            /// <summary>The takeable coins were kept across a fix (<see cref="PinInPass"/>), not read since it.</summary>
            public bool TakeableKeptAcrossFix;
        }

        [ThreadStatic] private static Dictionary<string, VaultReads>? _retryReads;
        [ThreadStatic] private static LiteDatabase? _retryReadsDb;
        [ThreadStatic] private static bool _rowReadsOpen;

        /// <summary>Opens a retry pass's reads (nested passes share the outer one's); disposed, they are dropped.</summary>
        private static RetryReadsScope RetryReadsOnce(LiteDatabase? db)
        {
            if (_retryReads != null)
            {
                WriteNotes(); // a pass inside another reads the waiting rows again
                return new RetryReadsScope(false);
            }
            _retryReads = new Dictionary<string, VaultReads>(StringComparer.Ordinal);
            _retryReadsDb = db;
            _chargedVaults = _chargedTakeable = null;
            _triedExits = null;
            _triedInVain = null;
            return new RetryReadsScope(true);
        }

        private readonly struct RetryReadsScope : IDisposable
        {
            private readonly bool _owns;
            public RetryReadsScope(bool owns) => _owns = owns;
            public void Dispose()
            {
                if (!_owns) return;
                try { WriteNotes(); }
                finally
                {
                    _retryReads = null;
                    _retryReadsDb = null;
                    _rowReadsOpen = false;
                    _chargedVaults = _chargedTakeable = null;
                    _triedExits = null;
                    _triedInVain = null;
                }
            }
        }

        /// <summary>The exits the open pass has tried (from Globals.CoinsInValueOrderHeight): an exit is tried whole, so once a pass, not once for each of its parts.</summary>
        [ThreadStatic] private static HashSet<string>? _triedExits;

        /// <summary>Whether the open pass has yet to try this part's exit; it is counted as tried.</summary>
        private static bool FirstTryOfExit(VaultWithdrawalRow part) =>
            _retryReads == null || (_triedExits ??= new HashSet<string>(StringComparer.Ordinal)).Add($"{part.RequestHash}@{part.RequestVfxHeight}");

        /// <summary>
        /// Below Globals.CoinsInValueOrderHeight: the exits the open pass has tried without fixing or settling anything, with the free
        /// coins each try counted for the block's budget; and the store's version they hold at.
        /// </summary>
        [ThreadStatic] private static Dictionary<string, long>? _triedInVain;
        [ThreadStatic] private static long _triedInVainAt;

        /// <summary>
        /// <see cref="TryPinExit"/> for a pass below Globals.CoinsInValueOrderHeight, where an exit is tried once for each of its waiting
        /// parts and is tried whole every time: an exit on many vaults cost every node all of its vaults as often as it has parts, in
        /// one block. A try that fixed and settled nothing finds the same until something is written, and writes nothing the
        /// second time, so it is not made again; it counts for the block's budget as if it were. (What it reads is read outside the
        /// pass's kept reads, so it counts every time and leaves no vault marked as counted.)
        /// </summary>
        private static bool TryPinExitUnlessInVain(VaultWithdrawalRow part, long vfxHeight, LiteDatabase? db)
        {
            EndRowReads(); // an exit writes as it is tried
            if (_retryReads == null || !ReferenceEquals(_retryReadsDb, db) || ReadExitForEachPartForTests) return TryPinExit(part, vfxHeight, db);
            var version = BtcAttestStore.WritesVersion;
            if (_triedInVain == null || _triedInVainAt != version)
                (_triedInVain, _triedInVainAt) = (new Dictionary<string, long>(StringComparer.Ordinal), version);
            var exit = $"{part.RequestHash}@{part.RequestVfxHeight}";
            if (_triedInVain.TryGetValue(exit, out var counted))
            {
                if (_pinBudget != null) _pinBudget.Used += counted;
                return false;
            }
            var used = _pinBudget?.Used ?? 0;
            var done = TryPinExit(part, vfxHeight, db);
            if (BtcAttestStore.WritesVersion == version) _triedInVain[exit] = (_pinBudget?.Used ?? 0) - used;
            return done;
        }

        /// <summary>The waiting rows of the open pass whose reason changed, yet to be written (from Globals.CoinsInValueOrderHeight).</summary>
        [ThreadStatic] private static Dictionary<string, VaultWithdrawalRow>? _notes;

        /// <summary>
        /// Keeps why a row waits to be written with the others at the pass's end, from Globals.CoinsInValueOrderHeight: written one
        /// by one, the reasons of a long queue cost more than trying it. No read of a pass depends on why a row waits. False
        /// outside a pass or below the height: the caller writes it.
        /// </summary>
        private static bool KeepNote(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db)
        {
            if (_retryReads == null || !ReferenceEquals(_retryReadsDb, db) || vfxHeight < Globals.CoinsInValueOrderHeight || row.State != VaultWithdrawalState.Waiting) return false;
            (_notes ??= new Dictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal))[row.Ref] = row;
            return true;
        }

        /// <summary>A row was saved whole (<see cref="BtcAttestStore.SaveWithdrawal(VaultWithdrawalRow, LiteDatabase?)"/>): a reason kept for it before is not written over it.</summary>
        internal static void DropNote(string reference) => _notes?.Remove(reference);

        private static void WriteNotes()
        {
            var notes = _notes;
            _notes = null;
            if (notes is { Count: > 0 }) BtcAttestStore.SaveWaitingReasons(notes.Values, _retryReadsDb);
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
            _chargedTakeable?.Clear();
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
        internal static (List<VaultCoinRow> Coins, int Read, bool StoppedEarly) FreeCoinsRead(string scUID, string keyScriptHex, LiteDatabase? db,
            Func<(List<VaultCoinRow> Coins, int Read, bool StoppedEarly)> read)
        {
            if (RetryReadsOf(scUID, db) is not { } reads)
            {
                var direct = read();
                ChargePinRead(scUID, direct.Read, always: true);
                return direct;
            }
            if (reads.FreeCoins == null || reads.FreeCoinsKey != keyScriptHex)
            {
                reads.FreeCoins = read();
                reads.FreeCoinsKey = keyScriptHex;
            }
            ChargePinRead(scUID, reads.FreeCoins.Value.Read, always: false);
            return reads.FreeCoins.Value;
        }

        /// <summary>
        /// The one coin that covers an amount, searched for each withdrawal (BtcCanonicalWithdrawal, from
        /// Globals.CoinsInValueOrderHeight): the last one found is kept in a pass, as a withdrawal it cannot pay looks for it again
        /// beside the coins it may take. Counted each time, kept or not.
        /// </summary>
        internal static (List<VaultCoinRow> Coins, int Read, bool StoppedEarly) CoveringCoinRead(string scUID, string keyScriptHex, long amountSats, long vfxHeight, LiteDatabase? db,
            Func<(List<VaultCoinRow> Coins, int Read, bool StoppedEarly)> read)
        {
            var reads = RetryReadsOf(scUID, db);
            var found = reads?.Covering is { } kept && kept.Key == keyScriptHex && kept.AmountSats == amountSats ? kept.Found : read();
            if (reads != null) reads.Covering = (keyScriptHex, amountSats, found);
            ChargePinRead(scUID, found.Read, always: true);
            ChargePinWork(vfxHeight, PinSearchCharge);
            return found;
        }

        /// <summary>Whether this is the vault's first key, under which its coins recorded without a script are held (<see cref="BtcAttestStore.ScriptRowOfCoin"/>).</summary>
        internal static bool IsFirstKey(VaultDepositScriptRow key, LiteDatabase? db) =>
            ScriptsOf(key.SmartContractUID, db).FirstOrDefault()?.ScriptHex == key.ScriptHex;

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
        /// <remarks>
        /// From Globals.CoinsInValueOrderHeight a try reads only the coins it needs (BtcCanonicalWithdrawal.FreeCoinsFor), and the
        /// budget counts what is left of its cost, in coins read: <see cref="PinTryCharge"/> for each withdrawal or exit part tried,
        /// <see cref="PinVaultCharge"/> for its vault's figures, once until the next fix, the coins it looks at,
        /// <see cref="PinSearchCharge"/> for each search for one that covers it, <see cref="PinFixCharge"/> for each one fixed and
        /// <see cref="PinCoinWriteCharge"/> for each coin a fix holds: over two hundred fixes on one coin each, or forty on fifty
        /// coins, or twelve thousand tries of one vault that nothing can pay. A first try no longer spends it whatever its
        /// vault holds. Exits are held back too, one just recorded as well, and tried again as withdrawals are
        /// (<see cref="TryPinExitCounted"/>). Neither is closed at the end of its window while held back (<see cref="HeldBackUntried"/>). A vault's fixed withdrawals, read to find coins of
        /// stopped ones, are counted apart (<see cref="HeldRowsBudget"/>).
        /// </remarks>
        public const int PinCoinReadBudget = 50_000;
        /// <summary>From Globals.CoinsInValueOrderHeight: what trying one withdrawal or exit part counts, whatever it reads.</summary>
        public const int PinTryCharge = 4;
        /// <summary>
        /// From Globals.CoinsInValueOrderHeight: what reading a vault's figures and keys for its tries counts, once for each vault a pass
        /// tries and again after each fix (which drops what is kept of every vault): the tries of many vaults between two fixes read
        /// each vault's again.
        /// </summary>
        public const int PinVaultCharge = 25;
        /// <summary>From Globals.CoinsInValueOrderHeight: what each search for the one coin that covers an amount counts besides the coins it looks at.</summary>
        public const int PinSearchCharge = 6;
        /// <summary>From Globals.CoinsInValueOrderHeight: what fixing one counts besides its coins (its rows are written).</summary>
        public const int PinFixCharge = 125;
        /// <summary>From Globals.CoinsInValueOrderHeight: what each coin a fix holds counts (its row and its vault's totals are written).</summary>
        public const int PinCoinWriteCharge = 20;
        /// <summary>From Globals.CoinsInValueOrderHeight: how many coins of stopped withdrawals a try looks through for one unit (they are in memory, not read).</summary>
        public const int TakeableCoinsPerUnit = 1_000;
        /// <summary>
        /// From Globals.CoinsInValueOrderHeight: the fixed withdrawals one block may read to find coins a try may take
        /// (<see cref="ReadHeldCoins"/>), all vaults together, each counted once for every transaction it holds (each raise of its fee
        /// adds one), one more for every <see cref="HeldCoinsPerUnit"/> coins those spend, and one for each
        /// coin read from the store (<see cref="CoinsOfFixed"/>). Counted apart from the rest: they are read once for all of a vault's tries, and one vault's many would otherwise
        /// leave nothing to fix its own withdrawals with, block after block. A vault's are read all at once, by what is said of each in
        /// short and not with those transactions (<see cref="FixedWithdrawal"/>); every node counts alike, however it reads them. Once the block has read as
        /// many, those of another vault that its free coins cannot pay are held back (<see cref="HeldRowsSpent"/>). The coins a try
        /// then chooses are read from the store, and count as coins read (<see cref="PinCoinReadBudget"/>).
        /// </summary>
        public const int HeldRowsBudget = 10_000;
        /// <summary>How many coins the transactions of fixed withdrawals spend count as one more of them read for <see cref="HeldRowsBudget"/> (what they are worth is on the withdrawals' rows).</summary>
        public const int HeldCoinsPerUnit = 100;
        /// <summary>
        /// From Globals.CoinsInValueOrderHeight: the coins whose values one block writes on their withdrawals' rows
        /// (<see cref="NoteCoins"/>), with <see cref="NotedRowCharge"/> more counted for each row.
        /// </summary>
        public const int NotedPerBlock = 5_000;
        public const int NotedRowCharge = 25;
        /// <summary>Tests only: a smaller <see cref="NotedPerBlock"/>.</summary>
        internal static int? NotedPerBlockForTests;
        /// <summary>Tests only: a smaller budget.</summary>
        internal static int? PinCoinReadBudgetForTests;
        /// <summary>Tests only: a smaller <see cref="HeldRowsBudget"/>.</summary>
        internal static int? HeldRowsBudgetForTests;
        /// <summary>Why a withdrawal waits that the block's budget held back.</summary>
        public const string PinBudgetWaitingReason = "the withdrawals of its block read their share of vault coins first; it is tried again in the next block";

        private sealed class PinBudget { public LiteDatabase? Db; public long Height; public long Used; public long HeldRows; }
        private static PinBudget? _pinBudget;
        /// <summary>The vaults whose free coins the open pass has counted since its last fix.</summary>
        [ThreadStatic] private static HashSet<string>? _chargedVaults;
        /// <summary>The vaults whose fixed withdrawals the open pass has counted, and the coins of those it has read, since it last settled a row or fixed an exit (a withdrawal's fix keeps them).</summary>
        [ThreadStatic] private static HashSet<string>? _chargedTakeable;

        /// <summary>At a block's start: the block's budget, from Globals.VaultPinBudgetHeight; none below it.</summary>
        private static void OpenPinBudget(long vfxHeight, LiteDatabase? db) =>
            _pinBudget = vfxHeight >= Globals.VaultPinBudgetHeight ? new PinBudget { Db = db, Height = vfxHeight } : null;

        /// <summary>Whether this block's budget is spent, so a withdrawal is not tried now.</summary>
        private static bool PinBudgetSpent(long vfxHeight, LiteDatabase? db) =>
            _pinBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db)
            && budget.Used >= (PinCoinReadBudgetForTests ?? PinCoinReadBudget);

        /// <summary>
        /// A step of a block's start whose tries are held back only once they themselves have spent as much as a block may
        /// (<see cref="RefundUnpaidExitParts"/>), whatever the block had spent before it; what they spend counts for the rest of the block.
        /// </summary>
        private static PinWorkApart CountPinWorkApart() => new(_pinBudget);

        private readonly struct PinWorkApart : IDisposable
        {
            private readonly PinBudget? _block;
            public PinWorkApart(PinBudget? block)
            {
                _block = block;
                if (block != null) _pinBudget = new PinBudget { Db = block.Db, Height = block.Height };
            }
            public void Dispose()
            {
                if (_block == null || _pinBudget == null) return;
                _block.Used += _pinBudget.Used;
                _block.HeldRows += _pinBudget.HeldRows;
                _pinBudget = _block;
            }
        }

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

        /// <summary>Counts work other than reading coins for the block's budget, from Globals.CoinsInValueOrderHeight, in a pass of its apply.</summary>
        internal static void ChargePinWork(long vfxHeight, int units)
        {
            if (_pinBudget == null || _retryReads == null || vfxHeight < Globals.CoinsInValueOrderHeight) return;
            _pinBudget.Used += units;
        }

        /// <summary>Counts the read of a vault's figures for a try (<see cref="PinVaultCharge"/>): once until the next fix, whether or not this node read them again.</summary>
        private static void ChargeVaultRead(string scUID, long vfxHeight)
        {
            if (_pinBudget == null || _retryReads == null) return;
            // With the vaults whose free coins are counted, and dropped with them; no contract's id begins so.
            if ((_chargedVaults ??= new HashSet<string>(StringComparer.Ordinal)).Add("figures|" + scUID)) ChargePinWork(vfxHeight, PinVaultCharge);
        }

        /// <summary>
        /// Counts the read of a vault's fixed withdrawals (<see cref="ReadHeldCoins"/>) for <see cref="HeldRowsBudget"/>, from Globals.CoinsInValueOrderHeight: once for as long as a pass keeps them, whether or
        /// not this node read them again.
        /// </summary>
        private static void ChargeTakeableRead(string scUID, long vfxHeight, int rows)
        {
            if (_pinBudget == null || _retryReads == null || vfxHeight < Globals.CoinsInValueOrderHeight) return;
            if ((_chargedTakeable ??= new HashSet<string>(StringComparer.Ordinal)).Add(scUID)) _pinBudget.HeldRows += rows;
        }

        /// <summary>
        /// Counts <paramref name="coins"/> read from the store for a coin a try may take (its outpoint) or for an exit part that holds
        /// it (its reference): once for as long as a pass keeps them, as the vault's rows are (<see cref="ChargeTakeableRead"/>).
        /// </summary>
        private static void ChargeHeldCoinRead(string outpointOrRef, int coins, long vfxHeight)
        {
            if (_pinBudget == null || _retryReads == null) return;
            // With the vaults counted, and dropped with them; no contract's id begins so.
            if ((_chargedTakeable ??= new HashSet<string>(StringComparer.Ordinal)).Add("held|" + outpointOrRef)) ChargePinWork(vfxHeight, coins);
        }

        /// <summary>
        /// Whether a waiting withdrawal or exit part was held back when it was last its turn (<see cref="PinBudgetWaitingReason"/>):
        /// what its vault can pay it with has not been looked at since, so from Globals.CoinsInValueOrderHeight it is not closed at
        /// the end of its window. Held rows are tried at every block's start, in an order the height draws
        /// (<see cref="RetryHeldByPinBudget"/>), and one that was tried has another reason, or is fixed.
        /// </summary>
        private static bool HeldBackUntried(VaultWithdrawalRow waiting, long vfxHeight) =>
            vfxHeight >= Globals.CoinsInValueOrderHeight && waiting.State == VaultWithdrawalState.Waiting && waiting.WaitingReason == PinBudgetWaitingReason;

        /// <summary>
        /// Whether the block has read its share of fixed withdrawals (<see cref="HeldRowsBudget"/>) and this vault's are not
        /// among them, so its withdrawals are not tried on their coins now.
        /// </summary>
        private static bool HeldRowsSpent(string scUID, long vfxHeight, LiteDatabase? db) =>
            vfxHeight >= Globals.CoinsInValueOrderHeight && _retryReads != null
            && _pinBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db)
            && budget.HeldRows >= (HeldRowsBudgetForTests ?? HeldRowsBudget) && _chargedTakeable?.Contains(scUID) != true;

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
        /// From Globals.CoinsInValueOrderHeight exits are held back too, and tried here with the withdrawals.
        /// </summary>
        private static void RetryHeldByPinBudget(long vfxHeight, LiteDatabase? db)
        {
            if (_pinBudget == null || vfxHeight % BtcAttestRules.TakeRetryBlocks == 0) return; // that block retries every waiting row
            var exitsToo = vfxHeight >= Globals.CoinsInValueOrderHeight;
            using (RetryReadsOnce(db))
                foreach (var held in HeldInTurn(BtcAttestStore.WithdrawalsHeldByPinBudget(db).Where(w => !w.IsBridgeExit || exitsToo), vfxHeight))
                {
                    BeginRowReads();
                    if (!held.IsBridgeExit && PinBudgetSpent(vfxHeight, db))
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
        /// From Globals.CoinsInValueOrderHeight a vault's own are taken by turns from two queues: the highest fee rate first, and
        /// the order the height draws. Many cheap requests then do not hold back one that pays more, and one that pays little, or
        /// comes behind requests that cannot be built, has its turn as before. Which queue is first changes with every block, so a
        /// vault of which a block tries one only is not tried with the same one each time.
        /// </summary>
        internal static IEnumerable<VaultWithdrawalRow> HeldInTurn(IEnumerable<VaultWithdrawalRow> held, long vfxHeight) =>
            held.GroupBy(w => w.SmartContractUID ?? "", StringComparer.Ordinal)
                .SelectMany(vault =>
                {
                    var turn = TurnOf($"{vfxHeight}|{vault.Key}");
                    // From Globals.HeldRowsTurnHeight a vault's own held withdrawals are turned by the height too, so no request
                    // (an unbuildable one at the highest fee rate, sent every block) is first in its vault in every block.
                    IEnumerable<VaultWithdrawalRow> Drawn() => InDrawnOrder(vault, vfxHeight);
                    var inVault = vfxHeight >= Globals.CoinsInValueOrderHeight ? vfxHeight % 2 == 0 ? ByTurns(InTurn(vault), Drawn()) : ByTurns(Drawn(), InTurn(vault))
                        : vfxHeight >= Globals.HeldRowsTurnHeight ? Drawn()
                        : InTurn(vault);
                    return inVault.Select((row, round) => (Row: row, Round: round, Turn: turn));
                })
                .OrderBy(x => x.Round).ThenBy(x => x.Turn, StringComparer.Ordinal).ThenBy(x => x.Row.Ref, StringComparer.Ordinal)
                .Select(x => x.Row);

        /// <summary>Withdrawals in an order the block's height draws: the same on every node, and another at every block.</summary>
        private static IEnumerable<VaultWithdrawalRow> InDrawnOrder(IEnumerable<VaultWithdrawalRow> rows, long vfxHeight) =>
            rows.OrderBy(w => TurnOf($"{vfxHeight}|{w.Ref}"), StringComparer.Ordinal).ThenBy(w => w.Ref, StringComparer.Ordinal);

        /// <summary>The same rows in two orders, one from each by turns, each row once.</summary>
        private static IEnumerable<VaultWithdrawalRow> ByTurns(IEnumerable<VaultWithdrawalRow> first, IEnumerable<VaultWithdrawalRow> second) =>
            first.Zip(second, (a, b) => new[] { a, b }).SelectMany(pair => pair).DistinctBy(w => w.Ref, StringComparer.Ordinal);

        internal static string TurnOf(string text) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

        /// <summary>Tests only: what this block's budget has counted (-1 with none open).</summary>
        internal static long PinBudgetUsedForTests => _pinBudget?.Used ?? -1;
        /// <summary>Tests only: the rows this block has counted for <see cref="HeldRowsBudget"/> (-1 with none open).</summary>
        internal static long HeldRowsUsedForTests => _pinBudget?.HeldRows ?? -1;

        /// <summary>What <see cref="TakeableCoins"/> needs at every fee rate (<see cref="ReadTakeableFacts"/>), read once per pass.</summary>
        private static List<TakeableFact> TakeableCoinsRead(string scUID, long vfxHeight, LiteDatabase? db, Func<List<TakeableFact>> read)
        {
            if (RetryReadsOf(scUID, db) is not { } reads) return read();
            if (reads.Takeable == null || reads.TakeableHeight != vfxHeight)
            {
                reads.Takeable = read();
                reads.TakeableHeight = vfxHeight;
                reads.TakeableKeptAcrossFix = false;
            }
            else if (CheckKeptTakeableForTests) CheckKeptTakeable(reads, read);
            return reads.Takeable;
        }

        /// <summary>What <see cref="TakeableCoinsFor"/> chooses from (<see cref="ReadHeldCoins"/>), read once per pass.</summary>
        private static HeldCoins HeldCoinsRead(string scUID, long vfxHeight, LiteDatabase? db)
        {
            if (RetryReadsOf(scUID, db) is not { } reads) return ReadHeldCoins(scUID, vfxHeight, db);
            if (reads.Held == null || reads.TakeableHeight != vfxHeight)
            {
                reads.Held = ReadHeldCoins(scUID, vfxHeight, db);
                reads.TakeableHeight = vfxHeight;
                reads.TakeableKeptAcrossFix = false;
            }
            else if (CheckKeptTakeableForTests) CheckKeptHeld(reads, scUID, vfxHeight, db);
            return reads.Held;
        }

        /// <summary>
        /// A withdrawal fixed on its transaction in a pass (<see cref="Pin"/>). What the pass kept is dropped first, as for every
        /// fix (<see cref="EndRowReads"/>), except the coins a withdrawal paying more may take (<see cref="TakeableCoins"/>, <see cref="HeldCoins"/>),
        /// of every vault the pass has read them for. Of what those lists are read from, a fix writes only the coins its
        /// transaction spends, all of its own vault, and its own row (besides them it writes that vault's totals and figures,
        /// which the lists do not read). Those coins then have a holder still moving; the row holds no coin of another vault,
        /// and a vault's list reads only that vault's pinned rows, coins, their holders and the keys of its coins, which the fix
        /// does not write. So each list as read before the fix, less those coins, is what reading it again would give, and it
        /// is kept for the pass's next rows. Before, each fix made the next row of each vault read every pinned withdrawal of
        /// it, every coin a stopped one spends and each coin's holders again.
        /// Not kept, and read again as before, unless all of this holds: the lists were read at this height with nothing
        /// written since; every write since they were read is this fix's own (<see cref="BtcAttestStore.WritesOnThisThread"/>)
        /// and none of the fix's writes failed quietly; the fixed row holds nothing but its new transaction and has not stopped
        /// moving (with <see cref="BtcAttestRules.StuckPinBlocks"/> above 0, never at the block it is fixed in). A fix that
        /// throws, a settlement, an exit, a re-key or any other write drops them with the rest. They live only in memory,
        /// within the pass (<see cref="RetryReadsOnce"/>): nothing of them is stored, so a restart, a rebuild, a snapshot
        /// restore or a replay reads the store as before. The same rows are fixed on the same coins in the same order.
        /// </summary>
        private static void PinInPass(VaultWithdrawalRow row, BtcCanonicalTx tx, long vfxHeight, LiteDatabase? db)
        {
            var version = BtcAttestStore.WritesVersion;
            var ownWrites = BtcAttestStore.WritesOnThisThread;
            var kept = KeepTakeableAcrossFixesOffForTests || BtcAttestRules.StuckPinBlocks <= 0 || _retryReads == null || !_rowReadsOpen
                       || !ReferenceEquals(_retryReadsDb, db)
                ? new List<(string Vault, List<TakeableFact>? Takeable, HeldCoins? Held)>()
                : _retryReads.Where(e => e.Value.Version == version && (e.Value.Takeable != null || e.Value.Held != null) && e.Value.TakeableHeight == vfxHeight)
                    .Select(e => (Vault: e.Key, e.Value.Takeable, e.Value.Held)).ToList();
            var counted = _chargedTakeable;
            _chargedTakeable = null;
            EndRowReads();
            _chargedTakeable = counted; // not counted again: whether a node keeps them across this fix is its own affair
            if (kept.Count == 0)
            {
                Pin(row, tx, vfxHeight, db);
                return;
            }
            using var quietFailures = new VerifiedXCore.Extensions.DbExtensions.FailureScope(
                BtcAttestStore.AllCollections.Concat(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.StoreCollections).ToArray());
            var vaultsOfSpent = new HashSet<string>(StringComparer.Ordinal);   // the vaults of the coins the fix spends, as stored on them
            Pin(row, tx, vfxHeight, db, vaultsOfSpent);
            // The version the entries are kept under is the one checked here: a write by anyone after the check moves the store
            // past it, and the next row reads again.
            var afterFix = version + (BtcAttestStore.WritesOnThisThread - ownWrites);
            if (quietFailures.Count > 0 || BtcAttestStore.WritesVersion != afterFix) return;
            if (row.IsBridgeExit || row.IsSweep || row.State != VaultWithdrawalState.Pinned
                || row.Pins.Take(row.Pins.Count - 1).Any(p => !p.Dead) || StuckAtAnyRate(row, vfxHeight, db)) return;
            var spent = new HashSet<string>(tx.Inputs, StringComparer.Ordinal);
            foreach (var (vault, takeable, held) in kept)
            {
                // A vault's list holds only coins that name it as their vault (ReadTakeableFacts): the list of a vault none of
                // the spent coins name is kept as it is, without looking through it. The others are copied only when the fix
                // spent one of their coins.
                var spentSome = vaultsOfSpent.Contains(vault) && takeable?.Any(f => spent.Contains(f.Coin.Outpoint)) == true;
                if (vaultsOfSpent.Contains(vault)) held?.TakenSince.UnionWith(spent);
                _retryReads![vault] = new VaultReads
                {
                    Version = afterFix, TakeableHeight = vfxHeight, TakeableKeptAcrossFix = true,
                    Takeable = spentSome ? takeable!.Where(f => !spent.Contains(f.Coin.Outpoint)).ToList() : takeable,
                    Held = held,
                };
            }
            TakeableKeptAcrossFixes++;
        }

        /// <summary>How many times a pass kept the takeable coins across a fix (tests).</summary>
        internal static long TakeableKeptAcrossFixes;
        /// <summary>Tests only: the takeable coins are read again after every fix, as before they were kept across one.</summary>
        internal static bool KeepTakeableAcrossFixesOffForTests;
        /// <summary>
        /// Tests only: every time a pass uses its kept takeable coins instead of reading them, they are read again and compared,
        /// field for field. Never on a node, where it would bring back the reads keeping them saves.
        /// </summary>
        internal static bool CheckKeptTakeableForTests;
        internal static int KeptTakeableChecksForTests;
        internal static int KeptAcrossFixChecksForTests;
        internal static readonly List<string> KeptTakeableMismatchesForTests = new();

        private static void CheckKeptTakeable(VaultReads reads, Func<List<TakeableFact>> read)
        {
            var pinnedSetReads = PinnedSetReads;
            var fresh = read();
            PinnedSetReads = pinnedSetReads; // the check's own read is not the pass's
            CheckKept(reads, Text(reads.Takeable!), Text(fresh));
        }

        /// <summary>As <see cref="CheckKeptTakeable"/>: what the coins are chosen from, and each coin read so far.</summary>
        private static void CheckKeptHeld(VaultReads reads, string scUID, long vfxHeight, LiteDatabase? db)
        {
            var (pinnedSetReads, budget, counted) = (PinnedSetReads, _pinBudget, _chargedTakeable);
            (_pinBudget, _chargedTakeable) = (null, null); // the check's own reads are neither the pass's nor counted
            try
            {
                var (held, fresh) = (reads.Held!, ReadHeldCoins(scUID, vfxHeight, db));
                var readSoFar = held.Read.Keys.Where(o => !held.TakenSince.Contains(o)).ToList();
                CheckKept(reads, string.Join("\n", held.ByValue.Where(c => !held.TakenSince.Contains(c.Outpoint))) + Text(TakeableAmong(held, readSoFar, vfxHeight, db), db),
                    string.Join<HeldCoin>("\n", fresh.ByValue) + Text(TakeableAmong(fresh, readSoFar, vfxHeight, db), db));
            }
            finally { (PinnedSetReads, _pinBudget, _chargedTakeable) = (pinnedSetReads, budget, counted); }
        }

        private static string Text(List<TakeableFact> facts, LiteDatabase? db = null) => Newtonsoft.Json.JsonConvert.SerializeObject(
            facts.Select(f => new { f.Coin, Holders = f.Holders.Select(h => (h, h.Whole(db))), f.MinListingPays, f.MaxHolderPays, f.KeyScriptHex }));

        private static void CheckKept(VaultReads reads, string kept, string now)
        {
            KeptTakeableChecksForTests++;
            if (reads.TakeableKeptAcrossFix) KeptAcrossFixChecksForTests++;
            if (kept != now) KeptTakeableMismatchesForTests.Add($"kept across a fix: {reads.TakeableKeptAcrossFix}\nkept: {kept}\nread: {now}");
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
