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
            public IReadOnlyList<VaultDepositScriptRow>? Scripts;
            public long PaymentsFrom;
            public KeptPaymentsCache.KeptSet? Payments;
            /// <summary>The same by destination (<see cref="KeptPaymentsByDestination"/>), kept with the list.</summary>
            public KeptPaymentsByDestination? PaymentsByDestination;
            /// <summary><see cref="AwaitedPayments"/>.</summary>
            public AwaitedRead? Awaited;
            public long TakeableHeight;
            public List<TakeableFact>? Takeable;
            /// <summary>What they are chosen from, from Globals.CoinsInValueOrderHeight (<see cref="HeldCoinsRead"/>).</summary>
            public HeldCoins? Held;
            // Source rows only. After another vault settles, rebuild the choices and
            // charge them as a fresh read, including any pin made since the last read.
            public VaultFixedRows? Pinned;
            /// <summary>The references of the rows fixed since those were read.</summary>
            public List<string>? PinnedSince;
            /// <summary>The takeable coins were kept across a fix (<see cref="PinInPass"/>), not read since it.</summary>
            public bool TakeableKeptAcrossFix;
            /// <summary>The vault's key scripts, as a set (<see cref="OwnScriptsOf"/>).</summary>
            public HashSet<string>? OwnScripts;
            public VaultDepositScriptRow? CurrentKey;
            /// <summary>Whether the vault's current key can sign was worked out (<see cref="CannotSignRead"/>), and its answer.</summary>
            public bool SignChecked;
            public string? CannotSign;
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
            _chargedPayments = null;
            _triedExits = null;
            _triedInVain = null;
            return new RetryReadsScope(true);
        }

        private readonly struct RetryReadsScope : IDisposable
        {
            private readonly bool _owns;
            // Closing a row can discard all its reads. The keys remain valid until a key
            // write, commit or restore, including while the parts of an exit are closed.
            private readonly IDisposable? _keys;
            public RetryReadsScope(bool owns)
            {
                _owns = owns;
                _keys = owns ? VaultKeyCheckReads.Open() : null;
            }
            public void Dispose()
            {
                if (!_owns) return;
                try { WriteNotes(); }
                finally
                {
                    _keys?.Dispose();
                    _turnsFound = null;
                    _retryReads = null;
                    _retryReadsDb = null;
                    _rowReadsOpen = false;
                    _chargedVaults = _chargedTakeable = null;
                    _chargedPayments = null;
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
            // Leave only the uncharged, pre-value-order facts for the next row if the
            // exit writes nothing. RetryReadsOf drops them after any store change.
            var facts = _retryReads?.Where(e => e.Value.Takeable != null)
                .Select(e => (e.Key, e.Value.Version, e.Value.Takeable, e.Value.TakeableHeight)).ToArray();
            EndRowReads();
            if (_retryReads == null || !ReferenceEquals(_retryReadsDb, db) || ReadExitForEachPartForTests) return TryPinExit(part, vfxHeight, db);
            if (facts != null && !KeepAcrossWritesOffForTests)
                foreach (var f in facts)
                    _retryReads[f.Key] = new VaultReads { Version = f.Version, Takeable = f.Takeable, TakeableHeight = f.TakeableHeight };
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
        private static void BeginRowReads()
        {
            if (DropKeptBetweenRowsForTests && _retryReads != null)
            {
                // As a node's own rollback or a cache let go does between two rows: everything kept is read again.
                _retryReads.Clear();
                _pinBudget?.CoinWaits?.DropForTests();
                _pinBudget?.CoinWaitsUncounted?.DropForTests();
                KeptPaymentsCache.ClearForTests();
                BtcAttestStore.NoteScriptsWritten();
            }
            _rowReadsOpen = _retryReads != null;
        }

        /// <summary>Tests only: before each row of a pass, everything a node keeps is let go (<see cref="BeginRowReads"/>).</summary>
        internal static bool DropKeptBetweenRowsForTests;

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
        private static IReadOnlyList<VaultDepositScriptRow> ScriptsOf(string scUID, LiteDatabase? db)
        {
            // When a test discards retry reads between rows or writes, also bypass the pass-wide key cache.
            IReadOnlyList<VaultDepositScriptRow> Read() =>
                !KeepAcrossWritesOffForTests && !LargeTurnReadsAfreshForTests && (db == null || ReferenceEquals(db, BtcAttestStore.Db))
                ? VaultKeyCheckReads.Rows(scUID) : BtcAttestStore.ScriptRowsForVault(scUID, db);
            if (RetryReadsOf(scUID, db) is not { } reads) return Read();
            return reads.Scripts ??= Read();
        }

        /// <summary>
        /// The vault's current key (<see cref="BtcAttestStore.ScriptRowForVault"/>): the last of its keys (<see cref="ScriptsOf"/>),
        /// read once per pass. Read for each request, every key row the vault has had was read for each of them.
        /// </summary>
        internal static VaultDepositScriptRow? CurrentKeyRead(string? scUID, LiteDatabase? db)
        {
            if (string.IsNullOrEmpty(scUID)) return null;
            VaultDepositScriptRow? Read() =>
                !KeepAcrossWritesOffForTests && !LargeTurnReadsAfreshForTests && (db == null || ReferenceEquals(db, BtcAttestStore.Db))
                    ? VaultKeyCheckReads.CurrentKey(scUID) : BtcAttestStore.ScriptRowForVault(scUID, db);
            if (RetryReadsOf(scUID, db) is not { } reads) return Read();
            return reads.CurrentKey ??= reads.Scripts?.LastOrDefault() ?? Read();
        }

        /// <summary>The vault's key scripts (<see cref="ScriptsOf"/>), as a set whose lookups ignore case, made once per pass.</summary>
        private static HashSet<string> OwnScriptsOf(string? scUID, LiteDatabase? db)
        {
            static HashSet<string> Of(IReadOnlyList<VaultDepositScriptRow> keys) => keys.Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Outside a pass, as a Bitcoin report being applied read them (no key is written meanwhile), or now.
            if (RetryReadsOf(scUID, db) is not { } reads)
                return string.IsNullOrEmpty(scUID) ? Of(BtcAttestStore.ScriptRowsForVault(scUID, db))
                    : SettlingScripts(scUID, db) ?? ReportOwnScripts(scUID, db) ?? Of(ScriptsOf(scUID, db));
            return reads.OwnScripts ??= Of(ScriptsOf(scUID!, db));
        }

        /// <summary>
        /// Why nothing new may be fixed on the vault's coins (<see cref="BtcVaultKeys.CannotSignRefusal(string?, LiteDatabase?)"/>),
        /// worked out once per pass on its current key (<see cref="CurrentKeyRead"/>). The answer reads only that key's row and the
        /// vault's contract, which nothing a waiting row writes changes; a fix or a settlement drops it with the rest.
        /// </summary>
        private static string? CannotSignRead(string scUID, LiteDatabase? db)
        {
            if (RetryReadsOf(scUID, db) is not { } reads) return BtcVaultKeys.CannotSignRefusal(scUID, db);
            if (!reads.SignChecked)
            {
                reads.CannotSign = BtcVaultKeys.CannotSignRefusalOf(scUID, CurrentKeyRead(scUID, db));
                reads.SignChecked = true;
            }
            return reads.CannotSign;
        }

        /// <summary>The vault's kept payments seen from <paramref name="seenFrom"/> (<see cref="BtcAttestStore.PaymentsOfSeenSince"/>), read once per pass.</summary>
        private static KeptPaymentsCache.KeptSet PaymentsSeenSince(string scUID, long seenFrom, long vfxHeight, LiteDatabase? db)
        {
            if (RetryReadsOf(scUID, db) is not { } reads) return KeptPaymentsCache.PackedSeenSince(scUID, seenFrom, vfxHeight, db);
            if (reads.Payments == null || reads.PaymentsFrom != seenFrom)
            {
                reads.Payments = KeptPaymentsCache.PackedSeenSince(scUID, seenFrom, vfxHeight, db); // kept from block to block, packed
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
            (FirstKeyOfPlan(key.SmartContractUID, db) ?? (db == null ? VaultKeyCheckReads.FirstKey(key.SmartContractUID)
                : BtcAttestStore.FirstScriptRowForVault(key.SmartContractUID, db)))?.ScriptHex == key.ScriptHex;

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
        /// <summary>The most one withdrawal, exit part or sweep counts for being fixed: on as many coins as a transaction spends.</summary>
        private const int LargestFix = PinFixCharge + PinCoinWriteCharge * BtcCanonicalWithdrawal.MaxInputs;
        /// <summary>
        /// From Globals.SweepsInTurnHeight each row noted counts what fixing it did (<see cref="PinFixCharge"/> and <see cref="PinCoinWriteCharge"/>
        /// for each coin), up to all that lets a block fix any: the block's budget, the budget of its own that refunding exit parts has
        /// (<see cref="CountPinWorkApart"/>), the sweeps' allowance, and the fix that may pass a budget once, for the start's half, the rest of the
        /// block and the refunds. So those fixed in a block are noted at the next one's start, and none are left over to be read again for
        /// every figure of their vault. An exit is fixed on all of its vaults at once and can pass a budget by more than one fix. There is
        /// room for that: every try counts more than its fix, and the refunds come once in <see cref="BtcAttestRules.TakeRetryBlocks"/> blocks.
        /// </summary>
        internal static int NotedPerBlockInTurns => 2 * (PinCoinReadBudgetForTests ?? PinCoinReadBudget) + SweepAllowance + 3 * LargestFix;
        /// <summary>Tests only: a smaller <see cref="NotedPerBlock"/> or <see cref="NotedPerBlockInTurns"/>.</summary>
        internal static int? NotedPerBlockForTests;
        /// <summary>Tests only: a smaller budget.</summary>
        internal static int? PinCoinReadBudgetForTests;
        /// <summary>Tests only: a smaller <see cref="HeldRowsBudget"/>.</summary>
        internal static int? HeldRowsBudgetForTests;
        /// <summary>Why a withdrawal waits that the block's budget held back.</summary>
        public const string PinBudgetWaitingReason = "the withdrawals of its block read their share of vault coins first; it is tried again in the next block";

        // Shared even by a refund pass with its own pin budget. The last close can cross
        // its vault's limit. Protect the other vaults from one such overrun, never a sum of them.
        private sealed class CloseBudget
        {
            public long Used;
            private long _largest;
            private readonly Dictionary<string, long> _byVault = new(StringComparer.Ordinal);
            public readonly HashSet<string> Addresses = new(StringComparer.Ordinal);
            public readonly HashSet<string> Payments = new(StringComparer.Ordinal);
            private static long VaultLimit => Math.Max(1, CloseAllowanceNow * 3 / 4);

            public void Count(string vault, long units)
            {
                Used += units;
                var used = _byVault.GetValueOrDefault(vault) + units;
                _byVault[vault] = used;
                _largest = Math.Max(_largest, used);
            }

            public long ExpiryRoom(string vault) =>
                Math.Min(CloseAllowanceNow * 3 / 4 - Used, VaultLimit * 3 / 4 - _byVault.GetValueOrDefault(vault));

            private long Remaining => CloseAllowanceNow - (Used - Math.Max(0, _largest - VaultLimit));

            public long Room(string vault) => Math.Min(Remaining, VaultLimit - _byVault.GetValueOrDefault(vault));

            public bool Spent(string? vault) => vault == null ? Remaining <= 0 : Room(vault) <= 0;
        }

        private sealed class PinBudget
        {
            public LiteDatabase? Db; public long Height; public long Used; public long HeldRows;
            /// <summary>From Globals.WithdrawalMatchBudgetHeight: what closing rows matched first has counted this block (<see cref="CloseAllowance"/>).</summary>
            public CloseBudget Closes = new();
            public readonly Dictionary<string, AwaitedRead> Awaited = new(StringComparer.Ordinal);
            /// <summary>The held and open rows the block's steps have read (<see cref="BtcWithdrawals.PayoutRows"/>).</summary>
            public PayoutRows Payouts = new();
            public readonly HashSet<(string Vault, bool Close, bool Start)> AwaitedTurns = new();
            // Count the full read. One indivisible payment set may exceed even half a block.
            public long LargestNewRead;
            // All the work of a try, including coin selection and writes. A vault with no
            // payments still spends units. Count its two turns separately.
            public readonly Dictionary<(string Vault, bool Start), long> Tries = new();
            public Dictionary<(string Vault, bool Closing), (int Count, string Stamp)>? MarkKeys;
            /// <summary>From Globals.WithdrawalMatchBudgetHeight: what matching to kept payments has counted for each vault (<see cref="ChargeMatch"/>).</summary>
            public Dictionary<string, long>? MatchByVault;
            // A report reaching a vault with no budget left can put its first request into the held queue once per block.
            public HashSet<string>? ReportHolds;
            // Shared across vaults and reports. A stale candidate or one already held also costs a read.
            public int ReportExitReads;
            public bool ReportExitsDeferred;
            /// <summary>From Globals.WithdrawalWorkInTurnsHeight: what closing withdrawals whose coins were spent has counted this block (<see cref="CloseTurnUnits"/>).</summary>
            public long CloseTurnsUsed;
            /// <summary>And how many withdrawals its reports have held for a booking at once (<see cref="MostHeldAtOnce"/>).</summary>
            public int HeldAtOnce;
            /// <summary>From Globals.WithdrawalWorkInTurnsHeight: of how many held already the block's payments have lengthened the wait.</summary>
            public int HeldOn;
            /// <summary>
            /// From Globals.WithdrawalMatchBudgetHeight: whether each vault asked about has a row the budget held back in an earlier block
            /// (<see cref="IsHeldVault"/>, once a block), and what the matching of such vaults has counted for the block's budget together.
            /// </summary>
            public Dictionary<string, bool>? HeldVaults;
            /// <summary>
            /// From Globals.WithdrawalMatchBudgetHeight: what the block's start has counted of the work it does for rows of earlier blocks, all
            /// together (<see cref="StartShare"/>): the retry pass, held rows' tries, a large vault's part, the refunds of exit parts.
            /// </summary>
            public long StartWork;
            /// <summary>While the retry pass or the held rows' pass tries a row: all its work goes to <see cref="StartWork"/>, its matching with it.</summary>
            public bool InRetry;
            // Only for the one draw before older rows can use up the room for a wider window. From Globals.CoinWaitsCountedHeight also for the
            // first turn of those waiting for coin reads.
            public bool Drawn;
            // A payment written later in the block can change even a negative answer.
            public Dictionary<string, (long Version, long Restore, bool Any)>? PaymentWindows;
            /// <summary>What the passes that count read of how long coins wait, and what the block's other searches (its sweeps') did.</summary>
            public CoinWaits? CoinWaits, CoinWaitsUncounted;
            /// <summary>The part of <see cref="Used"/> that is counted once a block, whoever asks first.</summary>
            public long UsedOnceABlock;
        }

        /// <summary>
        /// At a block's start, from Globals.WithdrawalMatchBudgetHeight: the vaults with a row held back since an earlier block are noted as
        /// they are asked about (<see cref="IsHeldVault"/>). Their matching counts for at most half of the block's budget together
        /// (<see cref="MatchSpent"/>), so the other half is left for the vaults that have none: with a tenth of the budget for each vault, ten
        /// vaults whose kept payments spend their share at every try held back every other vault's withdrawal for as long as their own rows
        /// were held, block after block. A vault whose request comes in a block is tried in it within the half its held rows cannot take.
        /// Read whole, every held row was read at every block's start.
        /// </summary>
        private static void NoteHeldVaults(long vfxHeight, LiteDatabase? db)
        {
            if (_pinBudget == null || vfxHeight < Globals.WithdrawalMatchBudgetHeight) return;
            _pinBudget.HeldVaults = new Dictionary<string, bool>(StringComparer.Ordinal);
        }

        /// <summary>Whether the vault has a row the budget held back in an earlier block: looked up once a block, when first asked.</summary>
        private static bool IsHeldVault(string scUID)
        {
            if (_pinBudget is not { HeldVaults: { } known } budget || string.IsNullOrEmpty(scUID)) return false;
            if (!known.TryGetValue(scUID, out var held))
                known[scUID] = held = BtcAttestStore.HasRowHeldBefore(scUID, budget.Height, budget.Db);
            return held;
        }

        /// <summary>
        /// The rows held back by the budget that a block's start tries (<see cref="RetryHeldByPinBudget"/>). From Globals.WithdrawalMatchBudgetHeight
        /// no more than the block's budget can try, the longest held first (<see cref="BtcAttestStore.HeldInOrder"/>): the others keep their
        /// place for the next blocks. Before it all of them.
        /// </summary>
        private static List<VaultWithdrawalRow> HeldRows(long vfxHeight, LiteDatabase? db, out bool partial)
        {
            partial = false;
            if (vfxHeight < Globals.WithdrawalMatchBudgetHeight) return BtcAttestStore.WithdrawalsHeldByPinBudget(db);
            // A pass over the held rows with its place kept in the state: each block goes on from where the last stopped, and starts again
            // from the longest held once the end is reached. A row held and passed over keeps its place, behind which every other is reached.
            var meta = BtcAttestStore.GetMeta(db);
            var (rows, end) = BtcAttestStore.HeldInOrderAfter(meta?.HeldPassAfter, (int)((PinCoinReadBudgetForTests ?? PinCoinReadBudget) / PinTryCharge), db);
            partial = !end || meta?.HeldPassAfter != null;
            var after = end || rows.Count == 0 ? null : BtcAttestStore.HeldOrderKey(rows[^1]);
            if (meta != null && meta.HeldPassAfter != after)
            {
                meta.HeldPassAfter = after;
                BtcAttestStore.SaveMeta(meta, db);
            }
            return rows;
        }

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight: the most the block's start counts for rows of earlier blocks, all together (the 30th block's
        /// retry pass, the tries of rows held from an earlier block, a large vault's part, the refunds of exit parts): half of the
        /// block's budget. The retry, which goes first, takes a quarter while held rows or a large vault's rows wait for this block, the half
        /// otherwise; the part and the held rows' tries then have what it left of the half, a quarter at least. Each stops once its share
        /// is counted, the retry and a part after one row at least; a piece that cannot be cut
        /// (one row's try, one settlement) may pass the half once. What passes it comes off this half, never off the other: the block's own
        /// requests can always count the budget less what the start counted, and never less than the other half (<see cref="PinBudgetSpent"/>).
        /// In all a block counts at most its budget and two such pieces.
        /// </summary>
        public const int StartShare = PinCoinReadBudget / 2;
        private static long StartShareNow => (PinCoinReadBudgetForTests ?? PinCoinReadBudget) / 2;

        /// <summary>Tests only: what the block's start counted of the work for rows of earlier blocks (<see cref="StartShare"/>).</summary>
        internal static long StartWorkUsedForTests => (_pinBudget ?? _blockPins)?.StartWork ?? 0;

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight a vault stops starting matches once it has used this share.
        /// A match already started finishes and counts in full, even when it crosses the share.
        /// </summary>
        public const int VaultMatchShare = PinCoinReadBudget / 10;
        private static long VaultMatchShareNow => (PinCoinReadBudgetForTests ?? PinCoinReadBudget) / 10;

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight: what closing rows whose cancel (or end) is recorded may count in a block, over all
        /// vaults, in the order their vaults' turns come (<see cref="CloseInTurn"/>, <see cref="ResolveRecorded"/>): an allowance of its own,
        /// outside each vault's share and the block's budget, so closes never take from tries, nor tries from closes. A fifth of the
        /// block's budget: about 119 closes of a waiting row (<see cref="CloseCharge"/> and a look-up) a block.
        /// </summary>
        public const int CloseAllowance = PinCoinReadBudget / 5;
        private static long CloseAllowanceNow => (PinCoinReadBudgetForTests ?? PinCoinReadBudget) / 5;

        /// <summary>While set, every charge counts for <see cref="CloseAllowance"/> (a close matched first, on this thread).</summary>
        [ThreadStatic] private static bool _chargingCloses;

        /// <summary>Whether this block's allowance for closes is spent, so rows to close wait for a later block.</summary>
        private static bool ClosesSpent(long vfxHeight, LiteDatabase? db, string? vault = null) =>
            _pinBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db) && budget.Closes.Spent(vault);

        // Ordinary expiries run before the held pass. Leave the last quarter for
        // recorded cancels, including a cancel on the same vault. The first close
        // can always run, even when its own read alone would exceed the allowance.
        private static bool ExpiryShareSpent(VaultWithdrawalRow row, long height, LiteDatabase? db)
        {
            if (!MatchBudgeted(height, db) && !MatchCountedOutsidePass(height, db)) return false;
            var closes = _pinBudget!.Closes;
            if (closes.Used == 0) return false;
            var left = closes.ExpiryRoom(row.SmartContractUID);
            if (left < CloseCharge + PinMatchCharge) return true;
            var vault = row.SmartContractUID;
            var from = height - BtcAttestRules.RememberedPaymentBlocks;
            if (closes.Payments.Contains($"{from}|{vault}")) return false;
            var units = PaymentWindowUnits(vault, height, db);
            return units <= LargeUnits && units + CloseCharge + PinMatchCharge > left;
        }

        /// <summary>Runs <paramref name="close"/> with what it counts going to the closes' allowance.</summary>
        private static T ChargingCloses<T>(Func<T> close)
        {
            var outer = _chargingCloses;
            _chargingCloses = true;
            try { return close(); }
            finally { _chargingCloses = outer; }
        }

        /// <summary>Tests only: what closes counted in this block (<see cref="CloseAllowance"/>).</summary>
        internal static long ClosesUsedForTests => (_pinBudget ?? _blockPins)?.Closes.Used ?? 0;

        /// <summary>A vault's read of its kept payments (<see cref="SizeOf"/>), in full for a close too: a large vault is read at its turn only.</summary>
        private static void ChargePaymentsRead(string scUID, string key, long units, bool inPass)
        {
            if (_pinBudget == null) return;
            if (_chargingCloses)
            {
                if (!_pinBudget.Closes.Payments.Add(key)) return;
            }
            else
            {
                if (inPass && !(_chargedPayments ??= new(StringComparer.Ordinal)).Add(key)) return;
                if (!_pinBudget.InRetry && !IsHeldVault(scUID))
                    _pinBudget.LargestNewRead = Math.Max(_pinBudget.LargestNewRead, units);
            }
            ChargeMatch(scUID, units);
        }

        /// <summary>
        /// What matching a row counts besides <see cref="PinMatchCharge"/>: one for each open kept payment to its address, and from
        /// Globals.WithdrawalMatchBudgetHeight one more for every <see cref="OutputsPerUnit"/> outputs of at least dust they pay it
        /// (<see cref="OutputsTo"/>): the views a row is matched to are made output by output. For a close, once a block for each vault and address: the
        /// closes after it to the same address go through the same list, read once and kept.
        /// </summary>
        private static long OpenPaymentsCharge(VaultWithdrawalRow row, List<VaultPaymentRow> kept, LiteDatabase? db)
        {
            if (_chargingCloses && _pinBudget != null
                && !_pinBudget.Closes.Addresses.Add($"{row.SmartContractUID}|{row.DestinationScriptHex?.ToLowerInvariant()}"))
                return 0;
            var outputs = _pinBudget is { HeldVaults: not null } ? OutputsTo(row.DestinationScriptHex, kept) / OutputsPerUnit : 0;
            return OpenPaymentsTo(row, kept, db) + outputs;
        }

        /// <summary>
        /// The outputs of at least dust the open kept payments pay <paramref name="destination"/>: what a view of each is made of, and
        /// every node counts alike, from the payments alone, whatever it kept of them (a view and a whole row hold the same such outputs).
        /// </summary>
        internal static long OutputsTo(string? destination, IEnumerable<VaultPaymentRow> kept)
        {
            if (string.IsNullOrEmpty(destination)) return 0;
            long outputs = 0;
            foreach (var payment in kept)
            {
                if (payment.ClaimedByRef != null || payment.Dropped || payment.Outputs == null) continue;
                foreach (var output in payment.Outputs)
                    if (output.Sats >= BtcCanonicalWithdrawal.DustSats && string.Equals(output.ScriptHex, destination, StringComparison.OrdinalIgnoreCase)) outputs++;
            }
            return outputs;
        }

        /// <summary>
        /// Count the same work for the vault and the block. The vault's share controls the next try only.
        /// </summary>
        private static void ChargeMatch(string scUID, long units)
        {
            if (_pinBudget == null || units <= 0) return;
            if (_chargingCloses) { _pinBudget.Closes.Count(scUID, units); return; }
            var byVault = _pinBudget.MatchByVault ??= new Dictionary<string, long>(StringComparer.Ordinal);
            byVault[scUID] = byVault.GetValueOrDefault(scUID) + units;
            _pinBudget.Used += units;
            if (!_pinBudget.InRetry && IsHeldVault(scUID)) _pinBudget.StartWork += units;
        }

        /// <summary>Tests only: what matching on the vault counted in this block (<see cref="ChargeMatch"/>).</summary>
        internal static long VaultMatchUsedForTests(string scUID) => (_pinBudget ?? _blockPins)?.MatchByVault?.GetValueOrDefault(scUID) ?? 0;

        /// <summary>Whether matching on this vault has counted its whole share of the block's budget (<see cref="ChargeMatch"/>).</summary>
        private static bool VaultMatchSpent(string? scUID, long vfxHeight, LiteDatabase? db) =>
            _pinBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db) && !string.IsNullOrEmpty(scUID)
            && budget.MatchByVault != null && budget.MatchByVault.GetValueOrDefault(scUID) >= VaultMatchShareNow;

        /// <summary>Whether a row of this vault is not matched now: the block's budget, or the vault's share of it, is spent.</summary>
        private static bool MatchSpent(string? scUID, long vfxHeight, LiteDatabase? db) =>
            PinBudgetSpent(vfxHeight, db) || VaultMatchSpent(scUID, vfxHeight, db) || HeldVaultsSpent(scUID, vfxHeight, db)
            || !string.IsNullOrEmpty(scUID) && MatchBudgeted(vfxHeight, db) && SmallWindowRoomOnly(scUID, _pinBudget!);

        /// <summary>
        /// Whether this vault has rows held from an earlier block and the matching of such vaults has counted its half
        /// (<see cref="NoteHeldVaults"/>). Not a vault with no kept payments to match: its matching takes nothing from the half.
        /// </summary>
        private static bool HeldVaultsSpent(string? scUID, long vfxHeight, LiteDatabase? db)
        {
            if (_pinBudget is not { HeldVaults: not null } budget || budget.Height != vfxHeight || !ReferenceEquals(budget.Db, db)
                || string.IsNullOrEmpty(scUID) || budget.Drawn || budget.StartWork < StartShareNow || !IsHeldVault(scUID)) return false;
            return HasPaymentInWindow(scUID, vfxHeight, db);
        }

        internal static bool HasPaymentInWindow(string vault, long height, LiteDatabase? db)
        {
            bool Read() => BtcAttestStore.HasPaymentsSeenSince(vault, height - BtcAttestRules.RememberedPaymentBlocks, db);
            if (_pinBudget is not { } budget || budget.Height != height || !ReferenceEquals(budget.Db, db)) return Read();
            var windows = budget.PaymentWindows ??= new(StringComparer.Ordinal);
            var (key, version) = KeptPaymentsCache.ChangedVersion(vault, db);
            var restore = BtcAttestStore.AllKeysVersion;
            if (windows.TryGetValue(key, out var saved) && saved.Version == version && saved.Restore == restore) return saved.Any;
            var any = Read();
            windows[key] = (version, restore, any);
            return any;
        }

        // Block application has one writer. Keep its budget between steps, including
        // across awaits. Only a synchronous apply step binds it to its current thread.
        // An independent check, even one started by the step, gets no such binding.
        private static PinBudget? _blockPins;
        [ThreadStatic] private static PinBudget? _pinBudget;

        internal readonly struct ApplyingPins : IDisposable
        {
            private readonly PinBudget? _before;

            public ApplyingPins(long height, LiteDatabase? db)
            {
                _before = _pinBudget;
                var block = _before ?? _blockPins;
                _pinBudget = block != null && block.Height == height && ReferenceEquals(block.Db, db) ? block : null;
            }

            public void Dispose() => _pinBudget = _before;
        }

        internal static (int Awaited, int Windows, int Held, int Matches, long Used, long Start, long Closes) PinTablesForTests =>
            _blockPins is { } block ? (block.Awaited.Count, block.PaymentWindows?.Count ?? 0, block.HeldVaults?.Count ?? 0,
                block.MatchByVault?.Count ?? 0, block.Used, block.StartWork, block.Closes.Used) : default;

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight: the vaults (and the height their kept payments are read from) whose kept payments the
        /// open pass has counted (ClaimRememberedPayment). Counted once a pass, whether the pass still holds them or reads them again:
        /// what a node keeps, drops or reads again (a rollback of its own, a cache let go) never changes what is counted.
        /// </summary>
        [ThreadStatic] private static HashSet<string>? _chargedPayments;

        /// <summary>The vaults whose free coins the open pass has counted since its last fix.</summary>
        [ThreadStatic] private static HashSet<string>? _chargedVaults;
        /// <summary>The vaults whose fixed withdrawals the open pass has counted, and the coins of those it has read, since it last settled a row or fixed an exit (a withdrawal's fix keeps them).</summary>
        [ThreadStatic] private static HashSet<string>? _chargedTakeable;

        /// <summary>At a block's start: the block's budget, from Globals.VaultPinBudgetHeight; none below it.</summary>
        private static void OpenPinBudget(long vfxHeight, LiteDatabase? db) =>
            _blockPins = vfxHeight >= Globals.VaultPinBudgetHeight ? new PinBudget { Db = db, Height = vfxHeight, Used = PinBudgetStartsUsedForTests ?? 0, Closes = new CloseBudget { Used = ClosesStartUsedForTests ?? 0 },
                Payouts = PayoutRows.OfTheCheck() } : null;

        /// <summary>Tests only: what the closes' allowance has counted when a block opens (closes before the try a test looks at).</summary>
        internal static int? ClosesStartUsedForTests;

        /// <summary>Tests only: what a block's budget has counted when it opens (work done before the try a test looks at).</summary>
        internal static int? PinBudgetStartsUsedForTests;

        private static long PinRoom(PinBudget budget) =>
            (PinCoinReadBudgetForTests ?? PinCoinReadBudget) - budget.Used
            + Math.Max(0, budget.StartWork - StartShareNow) + Math.Max(0, budget.LargestNewRead - StartShareNow);

        /// <summary>Whether this block's budget is spent, so a withdrawal is not tried now.</summary>
        private static bool PinBudgetSpent(long vfxHeight, LiteDatabase? db) =>
            _pinBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db) && PinRoom(budget) <= 0;

        // Keep the last quarter of each half for small payment windows. Decide before
        // loading a window, not after a full read has already taken the remaining room.
        // No charge is discounted. A try which has started still finishes and counts in full.
        private static bool SmallWindowRoomOnly(string vault, PinBudget budget)
        {
            var reserve = StartShareNow / 4;
            var left = PinRoom(budget);
            // A request on a vault with an older held row charges the start for its
            // payment read even when the request itself arrived in this block.
            var startLeft = StartShareNow - budget.StartWork;
            if (budget.InRetry) left = Math.Min(left, startLeft);
            if (reserve == 0 || budget.Drawn || (left >= StartShareNow && startLeft >= StartShareNow)) return false;

            // One vault cannot start more tries after spending a quarter of the reserve
            // in this pass, even when the matching itself was free.
            if (left <= reserve && budget.Tries.GetValueOrDefault((vault, budget.InRetry)) >= Math.Max(1, reserve / 4))
                return true;

            var units = PaymentWindowUnits(vault, budget.Height, budget.Db);
            // Above LargeUnits the vault already has its own turn. A standing mark does
            // not read this whole window and must be checked under its existing rule.
            if (units > LargeUnits) return false;
            // Use the same key charge as ChargeVaultKeys, including on a warm node.
            units += BtcAttestStore.ScriptRowCountForVault(vault, budget.Db) / KeyRowsPerUnit;
            if (units <= PinFixCharge) return false;
            if (!budget.InRetry && startLeft < left && IsHeldVault(vault)) left = startLeft;
            return left < StartShareNow && units + PinMatchCharge + PinVaultCharge + PinTryCharge > left - reserve;
        }

        /// <summary>
        /// A step of a block's start whose tries are held back only once they themselves have spent as much as a block may
        /// (<see cref="RefundUnpaidExitParts"/>), whatever the block had spent before it; what they spend counts for the rest of the block.
        /// </summary>
        private static PinWorkApart CountPinWorkApart() => new(_pinBudget);

        private readonly struct PinWorkApart : IDisposable
        {
            private readonly PinBudget? _block;
            private readonly bool _leaving;
            public PinWorkApart(PinBudget? block)
            {
                _block = block;
                // The block shares its closes, payment window lookups, the rows it has read and what it read of its coins' waits with this pass.
                if (block != null) _pinBudget = new PinBudget { Db = block.Db, Height = block.Height, Closes = block.Closes, Payouts = block.Payouts,
                    PaymentWindows = block.PaymentWindows ??= new(StringComparer.Ordinal), CoinWaits = block.CoinWaits ??= new CoinWaits(),
                    CoinWaitsUncounted = block.CoinWaitsUncounted ??= new CoinWaits() };
                _leaving = _pinBudget?.CoinWaits?.Leave(false) ?? false; // no held row has a turn in the blocks this step runs in
            }
            public void Dispose()
            {
                if (_block == null || _pinBudget == null) return;
                _block.CoinWaits!.Leave(_leaving);
                _block.Used += _pinBudget.Used;
                if (_block.HeldVaults != null) _block.StartWork += _pinBudget.Used; // from Globals.WithdrawalMatchBudgetHeight, the start's half (StartShare)
                _block.HeldRows += _pinBudget.HeldRows;
                // And what matching counted for each vault's share (from Globals.WithdrawalMatchBudgetHeight), for the rest of the block.
                if (_pinBudget.MatchByVault is { } apart)
                    foreach (var (vault, units) in apart)
                        (_block.MatchByVault ??= new Dictionary<string, long>(StringComparer.Ordinal))[vault] = _block.MatchByVault.GetValueOrDefault(vault) + units;
                _pinBudget = _block;
            }
        }

        /// <summary>
        /// Counts <paramref name="rows"/> free coins of <paramref name="scUID"/> read for the block's budget: a read outside a
        /// pass's kept reads always (<paramref name="always"/>), one inside them once per vault until the next fix.
        /// </summary>
        private static void ChargePinRead(string scUID, int rows, bool always)
        {
            if (_sweepVisit != null) { _sweepVisit.Used += rows; return; }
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
            if (_sweepVisit != null) { _sweepVisit.Used += units; return; }
            if (_pinBudget == null || _retryReads == null || vfxHeight < Globals.CoinsInValueOrderHeight) return;
            if (_chargingCloses) { _pinBudget.Closes.Used += units; return; }
            _pinBudget.Used += units;
        }

        /// <summary>
        /// Counts the read of a vault's figures for a try (<see cref="PinVaultCharge"/>): once until the next fix, whether or not this node read
        /// them again. From Globals.WithdrawalMatchBudgetHeight one more for every <see cref="KeyRowsPerUnit"/> of the vault's key rows,
        /// which the figures and the signing check read: a flat charge let vaults of thousands of keys cost a block far more than it counted.
        /// </summary>
        private static void ChargeVaultRead(string scUID, long vfxHeight, LiteDatabase? db)
        {
            if (_pinBudget == null || _retryReads == null) return;
            // With the vaults whose free coins are counted, and dropped with them; no contract's id begins so.
            if (!(_chargedVaults ??= new HashSet<string>(StringComparer.Ordinal)).Add("figures|" + scUID)) return;
            ChargeVaultKeys(scUID, vfxHeight, db);
            if (_chargingCloses) ChargeMatch(scUID, PinVaultCharge);
            else ChargePinWork(vfxHeight, PinVaultCharge);
        }

        // Count once in the same interval as the figures. A request can read the keys before it needs the figures.
        private static void ChargeVaultKeys(string scUID, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.WithdrawalMatchBudgetHeight || _pinBudget == null) return;
            // A close has its own allowance. A try on this vault does not pay for the close or vice
            // versa. Outside a pass (e.g. ordinary expiry) each close makes its own read.
            if (_retryReads == null && !_chargingCloses) return;
            var prefix = _chargingCloses ? "closeKeys|" : "keys|";
            if (_retryReads != null && !(_chargedVaults ??= new HashSet<string>(StringComparer.Ordinal)).Add(prefix + scUID)) return;
            var units = BtcAttestStore.ScriptRowCountForVault(scUID, db) / KeyRowsPerUnit;
            if (_chargingCloses) ChargeMatch(scUID, units);
            else ChargePinWork(vfxHeight, units);
        }

        /// <summary>From Globals.WithdrawalMatchBudgetHeight: how many of a vault's key rows its figures' read counts as one (<see cref="ChargeVaultRead"/>).</summary>
        public const int KeyRowsPerUnit = 4;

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
            if (_sweepVisit != null) { _sweepVisit.CountHeld(outpointOrRef, coins); return; }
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

        // A partial page can include no row at all of a vault. Consider its oldest held
        // row too when all ranges fit. One more seek detects overflow. No further reads
        // are needed to skip vaults with no ordinary try among those rows.
        internal const int HeldDrawVaultLimit = 500;

        // A closed row cannot take the turn of another request on its vault. Keep the
        // exit queue intact, then draw the first ordinary try by height and vault.
        internal static (VaultWithdrawalRow? First, IEnumerable<VaultWithdrawalRow> Order) DrawHeldTry(
            List<VaultWithdrawalRow> inTurn, HashSet<string> done,
            bool partial, long height, LiteDatabase? db, Func<VaultWithdrawalRow, bool>? waitsForItsTurn = null)
        {
            bool Eligible(VaultWithdrawalRow row) => !row.IsBridgeExit && !done.Contains(row.Ref) && waitsForItsTurn?.Invoke(row) != true
                && row.State == VaultWithdrawalState.Waiting && row.CancelRequestedAtVfxHeight == null
                && !ClosesUntried(row, height) && !string.IsNullOrEmpty(row.SmartContractUID)
                && !string.IsNullOrEmpty(row.DestinationScriptHex);

            var extra = partial ? BtcAttestStore.FirstHeldRowsByVault(HeldDrawVaultLimit + 1, db).ToList() : null;
            var first = DrawVault(inTurn, extra, HeldDrawVaultLimit, height, Eligible);
            if (first == null) return (null, inTurn);

            var exits = inTurn.TakeWhile(row => row.IsBridgeExit);
            var ordinary = inTurn.SkipWhile(row => row.IsBridgeExit);
            return (first, exits.Append(first).Concat(ordinary.Where(row => row.Ref != first.Ref)));
        }

        // Never choose from a prefix in store order. The page takes precedence within
        // each vault. A vault gets just one place regardless of how many rows it has.
        internal static VaultWithdrawalRow? DrawVault(IEnumerable<VaultWithdrawalRow> page,
            IReadOnlyCollection<VaultWithdrawalRow>? extra, int limit, long height, Func<VaultWithdrawalRow, bool> eligible)
        {
            var rows = extra != null && extra.Count <= limit ? page.Concat(extra) : page;
            return rows.Where(eligible).DistinctBy(row => row.SmartContractUID, StringComparer.Ordinal)
                .OrderBy(row => TurnOf($"{height}|{row.SmartContractUID}"), StringComparer.Ordinal)
                .ThenBy(row => row.SmartContractUID, StringComparer.Ordinal).FirstOrDefault();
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
        /// From Globals.CoinsInValueOrderHeight exits are held back too, and tried here with the withdrawals.
        /// </summary>
        private static void RetryHeldByPinBudget(long vfxHeight, LiteDatabase? db)
        {
            if (_pinBudget == null) return;
            if (vfxHeight % BtcAttestRules.TakeRetryBlocks == 0) // that block retries every waiting row
            {
                CoinWaitsOf(_pinBudget).Leave(true); // and those waiting for coin reads have no turn in it: a new request takes none either
                return;
            }
            var exitsToo = vfxHeight >= Globals.CoinsInValueOrderHeight;
            var rows = HeldRows(vfxHeight, db, out var partial);
            var inTurn = ExitsFirst(HeldInTurn(rows.Where(w => !w.IsBridgeExit || exitsToo), vfxHeight), vfxHeight).ToList();
            var done = new HashSet<string>(StringComparer.Ordinal);
            using (RetryReadsOnce(db))
            {
                // From Globals.WithdrawalMatchBudgetHeight the held rows to close first (a cancel taken, a window passed), within the closes' allowance.
                if (vfxHeight >= Globals.WithdrawalMatchBudgetHeight)
                    foreach (var close in ClosesInTurn(inTurn, vfxHeight, db))
                    {
                        if (ClosesSpent(vfxHeight, db)) break;
                        if (ClosesSpent(vfxHeight, db, close.SmartContractUID)) continue;
                        BeginRowReads();
                        if (close.IsBridgeExit)
                        {
                            foreach (var part in BtcAttestStore.ExitParts(close.RequestHash, close.RequestVfxHeight, db)) done.Add(part.Ref);
                            TryPin(close, vfxHeight, db); // its holder's cancel resolved (ResolveExitCancel), within the allowance
                        }
                        else
                        {
                            ChargingCloses(() => { CloseInTurn(close, vfxHeight, db); return true; });
                            done.Add(close.Ref);
                        }
                    }
                var start = MatchBudgeted(vfxHeight, db) ? _pinBudget : null;
                var turns = start != null && vfxHeight >= Globals.CoinWaitsCountedHeight ? TurnsForCoinReads(inTurn, done, partial, vfxHeight, db) : null;
                var (first, order) = start == null
                    ? (null, inTurn.AsEnumerable())
                    : DrawHeldTry(inTurn, done, partial, vfxHeight, db, turns);
                foreach (var held in order)
                {
                    if (done.Contains(held.Ref)) continue;
                    EnterIfUnmarked(held, vfxHeight, db);
                    if (turns?.Invoke(held) == true) continue; // no turn for its vault yet: it holds up nobody behind it
                    // From Globals.CoinWaitsCountedHeight the drawn row has its try whatever the block's start has counted before it.
                    if (start != null && start.StartWork >= StartShareNow && (turns == null || held != first)) continue;
                    BeginRowReads();
                    if (!held.IsBridgeExit && PinBudgetSpent(vfxHeight, db))
                    {
                        // From Globals.WithdrawalMatchBudgetHeight not matched either (ClaimRememberedPayment does nothing then): it stays held.
                        VaultShortfall? figure = null;
                        if (held.State == VaultWithdrawalState.Waiting && !string.IsNullOrEmpty(held.DestinationScriptHex))
                            ClaimRememberedPayment(held, vfxHeight, db, ref figure);
                        continue;
                    }
                    TryHeld(held, held == first, start, vfxHeight, db);
                }
            }
        }

        private static void TryHeld(VaultWithdrawalRow held, bool drawn, PinBudget? start, long vfxHeight, LiteDatabase? db)
        {
            // Count the whole try as in RetryPass, even on a vault with no payments to match.
            // InRetry keeps ChargeMatch from counting the matching a second time.
            var before = start?.Used ?? 0;
            if (start != null) (start.InRetry, start.Drawn) = (true, drawn);
            try { TryPin(held, vfxHeight, db); }
            finally
            {
                if (start != null)
                {
                    (start.InRetry, start.Drawn) = (false, false);
                    start.StartWork += start.Used - before;
                }
            }
        }

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight, the held rows to close at a block's start, in one order for plain rows and exits alike:
        /// round the vaults, each vault's longest waiting close first, then the second of each, and so on; within a round the vaults in an
        /// order drawn from the block's height and their ids. A plain row whose cancel was taken, or whose window passed, waits from then; an exit (once, by its first part,
        /// under that part's vault) from its holder's cancel. One vault's many closes, or many exits cancelled every block, hold back
        /// another vault's close by a round at most.
        /// </summary>
        internal static List<VaultWithdrawalRow> ClosesInTurn(IEnumerable<VaultWithdrawalRow> held, long vfxHeight, LiteDatabase? db)
        {
            var closes = new List<(VaultWithdrawalRow Row, string Vault, long Since)>();
            var exits = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in held)
            {
                if (row.State != VaultWithdrawalState.Waiting) continue;
                if (row.IsBridgeExit)
                {
                    if (row.CancelRequestedAtVfxHeight == null || !exits.Add($"{row.RequestHash}@{row.RequestVfxHeight}")) continue;
                    var parts = BtcAttestStore.ExitParts(row.RequestHash, row.RequestVfxHeight, db).OrderBy(p => p.Ref, StringComparer.Ordinal).ToList();
                    var first = parts.FirstOrDefault() ?? row;
                    closes.Add((first, first.SmartContractUID ?? "", parts.Where(p => p.CancelRequestedAtVfxHeight != null).Min(p => p.CancelRequestedAtVfxHeight!.Value)));
                }
                else if (row.CancelRequestedAtVfxHeight is { } cancelled) closes.Add((row, row.SmartContractUID ?? "", cancelled));
                else if (ClosesUntried(row, vfxHeight)) closes.Add((row, row.SmartContractUID ?? "", row.RequestVfxHeight + VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS));
            }
            // Finish the recorded cancels before using the remaining allowance on held
            // expiries. An exit in this list always has a recorded cancel on a part.
            // The vaults' order in a round is drawn from the block's height and each vault's id (as HeldInTurnByVault's): of any two vaults
            // with closes waiting, each comes first in about half of the blocks, whatever other vaults have closes waiting: the order
            // follows from the height and the ids alone, the same on every node. By how long their closes had waited, a vault whose every
            // close spends the allowance came first in every block, one close a block, and held back another vault's close behind all of
            // its own; by places that turned with the height among the vaults with closes, cancelling a row on one vault more moved every
            // other vault's place.
            var place = closes.Select(c => c.Vault).Distinct(StringComparer.Ordinal).ToDictionary(v => v, v => TurnOf($"{vfxHeight}|{v}"), StringComparer.Ordinal);
            return closes
                .GroupBy(c => (Expiry: !c.Row.IsBridgeExit && c.Row.CancelRequestedAtVfxHeight == null, c.Vault))
                .SelectMany(vault => vault.OrderBy(c => c.Since).ThenBy(c => c.Row.Ref, StringComparer.Ordinal)
                    .Select((c, round) => (c.Row, c.Vault, vault.Key.Expiry, Round: round)))
                .OrderBy(c => c.Expiry).ThenBy(c => c.Round).ThenBy(c => place[c.Vault], StringComparer.Ordinal).ThenBy(c => c.Vault, StringComparer.Ordinal).ThenBy(c => c.Row.Ref, StringComparer.Ordinal)
                .Select(c => c.Row).ToList();
        }

        /// <summary>Whether a waiting row's window has passed, as the block's start closes rows (BtcWithdrawals.PastTheirWindow).</summary>
        private static bool PastItsWindow(VaultWithdrawalRow row, long vfxHeight) =>
            row.State == VaultWithdrawalState.Waiting && row.RequestVfxHeight < vfxHeight - VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS;

        /// <summary>
        /// Whether a held row is closed at its turn without a try on its vault's coins: its window passed while it was held. From
        /// Globals.CoinWaitsCountedHeight not one held once its window had passed: it was kept for the coins of a withdrawal that pays less
        /// (<see cref="KeptForTakeoverUntil"/>), only the retry of all waiting rows tries it, and that retry held it instead. Its turn is that try.
        /// </summary>
        private static bool ClosesUntried(VaultWithdrawalRow row, long vfxHeight) => PastItsWindow(row, vfxHeight)
            && !(vfxHeight >= Globals.CoinWaitsCountedHeight && HeldSince(row) is { } since && PastItsWindow(row, since));

        /// <summary>
        /// A held row closed at its vault's turn (from Globals.WithdrawalMatchBudgetHeight), matched to the vault's kept payments first,
        /// counted for the closes' allowance (CloseAllowance), not its share: settled when one pays it. Otherwise one whose cancel was taken is cancelled
        /// and refunded in full; one past its window is no longer held, and the next block's start closes it as any row past its window
        /// (refunded, or kept while it waits for a withdrawal that pays less to stop moving). Neither is fixed on coins here.
        /// </summary>
        private static void CloseInTurn(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db)
        {
            if (row.State != VaultWithdrawalState.Waiting) return;
            if (HeldForVaultTurn(row, vfxHeight, db)) return; // a large vault's row without a standing mark: closed after its vault's turn
            VaultShortfall? figure = null;
            if (ClaimRememberedPayment(row, vfxHeight, db, ref figure, evenIfSpent: true)) return;
            if (row.CancelRequestedAtVfxHeight != null)
            {
                ChargeMatch(row.SmartContractUID, CloseCharge);
                Close(row, VaultWithdrawalState.Cancelled, vfxHeight, db, CancelledWhy);
            }
            else NoteWaiting(row, PastItsWindowReason, vfxHeight, db);
        }

        private const string PastItsWindowReason = "its window passed while the block's budget held it back; Bitcoin shows no payment of it";

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight: the exits' parts of <paramref name="rows"/> first, then the rest, each in the order
        /// given. An exit is tried with all its parts or held as a whole: tried after a vault's own rows had spent its share, an exit
        /// with a part on that vault waited behind every row the vault had held before it, one a block. Below the height, as given.
        /// </summary>
        internal static IEnumerable<VaultWithdrawalRow> ExitsFirst(IEnumerable<VaultWithdrawalRow> rows, long vfxHeight)
        {
            if (vfxHeight < Globals.WithdrawalMatchBudgetHeight) return rows;
            var all = rows.ToList();
            return all.Where(r => r.IsBridgeExit).Concat(all.Where(r => !r.IsBridgeExit));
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
        /// <remarks>
        /// From Globals.WithdrawalMatchBudgetHeight a held row does not expire, and a cancel of it taken meanwhile does not close it,
        /// until it is tried: by turns
        /// with that order, every held row of every vault the longest held first (<see cref="VaultWithdrawalRow.HeldSinceVfxHeight"/>,
        /// then the oldest requested, then by reference). A row tried leaves the held rows, and one held again goes behind those held
        /// before it, so each is tried within the blocks it takes to try the rows held before it, however many are held after it: in
        /// the drawn order alone one among many newer ones could wait for good.
        /// </remarks>
        internal static IEnumerable<VaultWithdrawalRow> HeldInTurn(IEnumerable<VaultWithdrawalRow> held, long vfxHeight)
        {
            var rows = held.ToList();
            var inTurn = HeldInTurnByVault(rows, vfxHeight);
            return vfxHeight >= Globals.WithdrawalMatchBudgetHeight ? ByTurns(LongestHeldFirst(rows), inTurn) : inTurn;
        }

        private static IEnumerable<VaultWithdrawalRow> LongestHeldFirst(IEnumerable<VaultWithdrawalRow> rows) =>
            rows.OrderBy(w => HeldSince(w) ?? w.RequestVfxHeight).ThenBy(w => w.RequestVfxHeight).ThenBy(w => w.Ref, StringComparer.Ordinal);

        private static IEnumerable<VaultWithdrawalRow> HeldInTurnByVault(IEnumerable<VaultWithdrawalRow> held, long vfxHeight) =>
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
        internal static long PinBudgetUsedForTests => (_pinBudget ?? _blockPins)?.Used ?? -1;
        /// <summary>Tests only: the rows this block has counted for <see cref="HeldRowsBudget"/> (-1 with none open).</summary>
        internal static long HeldRowsUsedForTests => (_pinBudget ?? _blockPins)?.HeldRows ?? -1;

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
                if (reads.Pinned == null || reads.TakeableHeight != vfxHeight)
                {
                    PinnedSetReads++;
                    (reads.Pinned, reads.PinnedSince) = (KeptFixedRows.Of(scUID, db), null);
                }
                if (reads.PinnedSince != null)
                {
                    reads.Pinned = reads.Pinned.Copy();
                    foreach (var reference in reads.PinnedSince) reads.Pinned.Set(reference, FixedWithdrawal.InShortOf(reference, db ?? BtcAttestStore.Db));
                    reads.PinnedSince = null;
                }
                reads.Held = ReadHeldCoins(scUID, vfxHeight, db, reads.Pinned);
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
        /// Each vault's keys, whether its current key can sign and its kept payments are kept across the fix too, under the
        /// first two conditions only: the fix writes no key and no kept payment.
        /// </summary>
        private static void PinInPass(VaultWithdrawalRow row, BtcCanonicalTx tx, long vfxHeight, LiteDatabase? db)
        {
            var version = BtcAttestStore.WritesVersion;
            var ownWrites = BtcAttestStore.WritesOnThisThread;
            var canKeep = _retryReads != null && _rowReadsOpen && ReferenceEquals(_retryReadsDb, db);
            var takeableToo = canKeep && !KeepTakeableAcrossFixesOffForTests && BtcAttestRules.StuckPinBlocks > 0;
            var kept = canKeep
                ? _retryReads!.Where(e => e.Value.Version == version).Select(e => (Vault: e.Key, Reads: e.Value)).ToList()
                : new List<(string Vault, VaultReads Reads)>();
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
            var takeableOk = takeableToo && !row.IsBridgeExit && !row.IsSweep && row.State == VaultWithdrawalState.Pinned
                && !row.Pins.Take(row.Pins.Count - 1).Any(p => !p.Dead) && !StuckAtAnyRate(row, vfxHeight, db);
            var spent = new HashSet<string>(tx.Inputs, StringComparer.Ordinal);
            var keptTakeable = false;
            foreach (var (vault, old) in kept)
            {
                // The fix writes no key and no kept payment: a vault's keys, whether its current key can sign and its kept payments
                // read before it are what a read now gives (each fix made the next row read them all again).
                var reads = KeepAcrossWritesOffForTests ? new VaultReads { Version = afterFix } : new VaultReads
                {
                    Version = afterFix, Scripts = old.Scripts, CurrentKey = old.CurrentKey, OwnScripts = old.OwnScripts, SignChecked = old.SignChecked, CannotSign = old.CannotSign,
                    Payments = old.Payments, PaymentsFrom = old.PaymentsFrom, PaymentsByDestination = old.PaymentsByDestination,
                };
                if (takeableOk && (old.Takeable != null || old.Held != null || old.Pinned != null) && old.TakeableHeight == vfxHeight)
                {
                    // This ordinary pin added exactly one row to its vault's pinned set.
                    // ReadHeldCoins orders rows by reference before using their coins.
                    if (!KeepAcrossWritesOffForTests && old.Pinned != null)
                    {
                        (reads.Pinned, reads.PinnedSince) = (old.Pinned, old.PinnedSince);
                        if ((db ?? BtcAttestStore.Db).Collation.Compare(vault, row.SmartContractUID) == 0)
                            (reads.PinnedSince ??= new()).Add(row.Ref);
                    }
                    // A vault's list holds only coins that name it as their vault (ReadTakeableFacts): the list of a vault none of
                    // the spent coins name is kept as it is, without looking through it. The others are copied only when the fix
                    // spent one of their coins.
                    var spentSome = vaultsOfSpent.Contains(vault) && old.Takeable?.Any(f => spent.Contains(f.Coin.Outpoint)) == true;
                    if (vaultsOfSpent.Contains(vault)) old.Held?.TakenSince.UnionWith(spent);
                    reads.TakeableHeight = vfxHeight;
                    reads.TakeableKeptAcrossFix = true;
                    reads.Takeable = spentSome ? old.Takeable!.Where(f => !spent.Contains(f.Coin.Outpoint)).ToList() : old.Takeable;
                    reads.Held = old.Held;
                    keptTakeable = true;
                }
                else if (reads.Scripts == null && reads.CurrentKey == null && reads.OwnScripts == null && !reads.SignChecked && reads.Payments == null) continue;
                _retryReads![vault] = reads;
            }
            if (keptTakeable) TakeableKeptAcrossFixes++;
        }


        /// <summary>
        /// A waiting withdrawal settled in a pass by a payment Bitcoin already shows (<paramref name="settle"/>). A withdrawal's
        /// settlement writes its own row, the payment kept for its vault, the coins that payment spent and the rows and coins of
        /// its own transactions, all of its own vault, and its vault's totals, ledger and figures, besides refunds outside this
        /// store (<see cref="KeepAcrossWrites"/>). A row with transactions of its own (reopened by a Bitcoin rewind) can close
        /// holders of coins those created, which may be another vault's: then nothing is kept, as before.
        /// </summary>
        private static void SettleInPass(VaultWithdrawalRow row, LiteDatabase? db, Action settle)
        {
            // The settlement asks whether the row's destination is its own vault's (Settle): on the scripts the pass has, as no key
            // is written by it, not on every key row read again once the pass's reads are closed.
            var outer = _settlingScripts;
            _settlingScripts = KnownScripts(row.SmartContractUID, db) is { } scripts
                ? (row.SmartContractUID, db, scripts, BtcAttestStore.ScriptsVersion) : null;
            try { SettleInPassKeeping(row, db, settle); }
            finally { _settlingScripts = outer; }
        }

        /// <summary>The scripts of the vault a settlement in a pass is for, while no key has been written since (<see cref="SettleInPass"/>).</summary>
        [ThreadStatic] private static (string Vault, LiteDatabase? Db, HashSet<string> Scripts, long ScriptsVersion)? _settlingScripts;

        private static HashSet<string>? SettlingScripts(string scUID, LiteDatabase? db) =>
            _settlingScripts is { } s && string.Equals(s.Vault, scUID, StringComparison.Ordinal) && ReferenceEquals(s.Db, db) && s.ScriptsVersion == BtcAttestStore.ScriptsVersion
                ? s.Scripts : null;

        private static void SettleInPassKeeping(VaultWithdrawalRow row, LiteDatabase? db, Action settle)
        {
            if (row.IsBridgeExit || row.IsSweep || row.Pins.Count > 0 || string.IsNullOrEmpty(row.SmartContractUID))
            {
                EndRowReads();
                settle();
                return;
            }
            KeepAcrossWrites(new[] { row.SmartContractUID }, db, settle);
        }

        /// <summary>
        /// Writes of a pass that touch only the vaults <paramref name="touched"/> (a settlement, an exit's fix): what the pass kept
        /// is dropped first, as for every write (<see cref="EndRowReads"/>), but for what those writes do not change and the block's
        /// budget does not count. None of them writes a key, whether a key can sign (its row and the vault's contract) or another
        /// row's kept payment: every vault's keys, sign check and kept payments are kept (the touched vault's own payments as
        /// written, the very rows it claimed). An ordinary settlement also leaves every other vault's pinned rows untouched.
        /// Use those rows again, recomputing and charging the whole choice. The coins and figures are read afresh. Not kept,
        /// as before, when another write came in between, when one of these writes failed quietly, or when the coins written
        /// (<paramref name="coinsOf"/>, filled by the writes) name a vault not touched.
        /// </summary>
        private static void KeepAcrossWrites(IReadOnlyCollection<string> touched, LiteDatabase? db, Action write, HashSet<string>? coinsOf = null)
        {
            var version = BtcAttestStore.WritesVersion;
            var ownWrites = BtcAttestStore.WritesOnThisThread;
            var store = db ?? BtcAttestStore.Db;
            var kept = !KeepAcrossWritesOffForTests && _retryReads != null && _rowReadsOpen && ReferenceEquals(_retryReadsDb, db) && store != null && touched.All(t => !string.IsNullOrEmpty(t))
                ? _retryReads.Where(e => e.Value.Version == version).Select(e => (Vault: e.Key, Reads: e.Value)).ToList()
                : new List<(string Vault, VaultReads Reads)>();
            EndRowReads();
            if (kept.Count == 0)
            {
                write();
                return;
            }
            using var quietFailures = new VerifiedXCore.Extensions.DbExtensions.FailureScope(
                BtcAttestStore.AllCollections.Concat(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.StoreCollections).ToArray());
            write();
            var afterWrites = version + (BtcAttestStore.WritesOnThisThread - ownWrites);
            if (quietFailures.Count > 0 || BtcAttestStore.WritesVersion != afterWrites || _retryReads == null) return;
            bool IsTouched(string vault) => touched.Any(t => store!.Collation.Compare(t, vault) == 0);
            if (coinsOf != null && coinsOf.Any(v => !IsTouched(v))) return;
            foreach (var (vault, old) in kept)
                _retryReads[vault] = new VaultReads
                {
                    Version = afterWrites, Scripts = old.Scripts, CurrentKey = old.CurrentKey, OwnScripts = old.OwnScripts, SignChecked = old.SignChecked, CannotSign = old.CannotSign,
                    Pinned = coinsOf == null && !IsTouched(vault) ? old.Pinned : null, PinnedSince = coinsOf == null && !IsTouched(vault) ? old.PinnedSince : null,
                    TakeableHeight = old.TakeableHeight,
                    Payments = old.Payments, PaymentsFrom = old.PaymentsFrom, PaymentsByDestination = old.PaymentsByDestination,
                };
            KeptAcrossSettlements++;
        }

        /// <summary>How many times a pass kept other vaults' reads across a settlement (tests).</summary>
        internal static long KeptAcrossSettlements;
        /// <summary>Tests only: nothing is kept across a settlement or an exit's fix, nor anything but the coins of fixed withdrawals across a fix, as before.</summary>
        internal static bool KeepAcrossWritesOffForTests;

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
            && outputs.Any(o => ++OutputsLookedAtForTests > 0 && string.Equals(o.ScriptHex, row.DestinationScriptHex, StringComparison.OrdinalIgnoreCase) && o.Sats >= BtcCanonicalWithdrawal.DustSats);
    }
}
