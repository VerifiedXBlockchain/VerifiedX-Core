using LiteDB;
using VerifiedXCore.Models;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        // ── Large vaults (from Globals.WithdrawalMatchBudgetHeight) ─────────────────────────────────────────────────────────────
        //
        // A vault whose kept payments count more than LargeVaultUnits is matched in its turn only: one large vault a block, the one
        // that has waited longest, its kept payments read once for all of its waiting rows. A row its turn matched and nothing paid is
        // marked (VaultWithdrawalRow.MatchMark): while the mark stands only the payments written since are matched to it, and it is
        // fixed, closed or cancelled as any row; while it does not it waits for its vault's next turn. Other vaults are as before.

        /// <summary>
        /// The most a vault's kept payments may count (payments and one for every <see cref="OutputsPerUnit"/> items including transaction bytes,
        /// over the blocks the store sums them by) for its rows to be matched as any row: a vault counting more is large.
        /// </summary>
        public const long LargeVaultUnits = 17_500;
        /// <summary>Tests only: a lower size than <see cref="LargeVaultUnits"/>.</summary>
        internal static long? LargeVaultUnitsForTests;
        private static long LargeUnits => LargeVaultUnitsForTests ?? LargeVaultUnits;

        /// <summary>
        /// What a mark allows the vault's shortfall to rise by, and its backing to fall by, as a part of its claims (shortfall and backing)
        /// at the turn: a row is marked so only when no payment pays it at the shortfall raised and the backing lowered by that much.
        /// </summary>
        public const int MarkMarginParts = 20;

        /// <summary>
        /// The most rows a large vault's pass holds: the rows that need one when it starts, the oldest held first. Rows that come during a
        /// pass wait and join the next one together.
        /// </summary>
        public const int PassRows = 100;
        /// <summary>The most a part of a pass reads of the vault's kept payments, in units (<see cref="SizeOf"/>), whole payments, at least one.</summary>
        public const long TurnUnits = 10_000;
        /// <summary>The most work a part does matching its rows: payments gone through for each, the wide check included; at least one row a part.</summary>
        public const long TurnWork = 100_000;
        /// <summary>
        /// What a part counts for the block's budget: one for every <see cref="PartUnitsPerCharge"/> units it read, every
        /// <see cref="PartWorkPerCharge"/> steps of its work and every <see cref="OutputsPerUnit"/> outputs to its rows' addresses it made views
        /// of, so the tries after it have that much less (a part and a full budget's tries
        /// together take about what a full budget does).
        /// </summary>
        public const int PartUnitsPerCharge = 2, PartWorkPerCharge = 20;
        /// <summary>
        /// The most a part counts, its reading, its matching and its settlements (each as a fix: PinFixCharge and PinCoinWriteCharge a coin)
        /// together: a share of its own, a fifth of the block's budget, at least one row a part. It is added to the block's budget, so a
        /// block with a part tries that much less elsewhere, never more than the share.
        /// </summary>
        public const int PartShare = PinCoinReadBudget / 5;
        private static long PartShareNow => (PinCoinReadBudgetForTests ?? PinCoinReadBudget) / 5;
        /// <summary>What the settlements of the part being run have counted; null outside one.</summary>
        [ThreadStatic] private static long? _partCharges;
        /// <summary>The most a standing mark reads of the payments written since it; past that the row needs a part again, from where it was.</summary>
        public const long MarkUnits = 2_000;
        /// <summary>The most rows a block's turn takes out of the turns as no longer belonging there, before it gives a part.</summary>
        public const int TurnJudged = 8;
        /// <summary>Tests only: other sizes than <see cref="PassRows"/>, <see cref="TurnUnits"/>, <see cref="TurnWork"/> and <see cref="MarkUnits"/>.</summary>
        internal static int? PassRowsForTests;
        internal static long? TurnUnitsForTests, TurnWorkForTests, MarkUnitsForTests;

        /// <summary>Tests only: one rule of the large vaults' matching left out, to show a history fails without it.</summary>
        internal static string? LargeRuleOffForTests;
        /// <summary>Tests only: each large vault's turn, at its block, while a test has set it (null on a node: nothing is kept).</summary>
        internal static List<(long Height, string Vault)>? LargeTurnsForTests;
        /// <summary>Tests only: the turn reads the vault's figures and key scripts again for every row, as a read outside a pass did.</summary>
        internal static bool LargeTurnReadsAfreshForTests;

        /// <summary>
        /// Whether a vault is large at <paramref name="vfxHeight"/>: the one place it is decided, for a block's check and its apply alike,
        /// from the store's sums of its kept payments (BtcAttestStore.PaymentSizeSince), never from what a node keeps in memory.
        /// </summary>
        internal static bool IsLargeVault(string? scUID, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.WithdrawalMatchBudgetHeight || string.IsNullOrEmpty(scUID)) return false;
            return PaymentWindowUnits(scUID, vfxHeight, db) > LargeUnits;
        }

        // Admission uses the same upper bound as the large-vault decision, without opening a payment.
        private static long PaymentWindowUnits(string scUID, long vfxHeight, LiteDatabase? db)
        {
            // Asked for each row tried: the answer is kept while the sums are not written (one read of them per vault and block).
            var key = $"{BtcAttestStore.StoreKey(db ?? BtcAttestStore.Db)}|{vfxHeight}|{LargeUnits}|{scUID}";
            var known = _largeAnswers ??= new Dictionary<string, (long Sums, long Store, long Units)>(StringComparer.Ordinal);
            if (known.TryGetValue(key, out var answer) && answer.Sums == BtcAttestStore.PaymentSizesVersion && answer.Store == BtcAttestStore.AllKeysVersion) return answer.Units;
            if (known.Count > 10_000) known.Clear();
            var (sums, store) = (BtcAttestStore.PaymentSizesVersion, BtcAttestStore.AllKeysVersion);
            var (payments, items) = BtcAttestStore.PaymentSizeSince(scUID, vfxHeight - BtcAttestRules.RememberedPaymentBlocks, db);
            var units = payments + (items + OutputsPerUnit - 1) / OutputsPerUnit;
            known[key] = (sums, store, units);
            return units;
        }

        /// <summary>
        /// Answers of <see cref="IsLargeVault"/> on this thread, each under the store it was read of (<see cref="BtcAttestStore.StoreKey"/>, never
        /// another's), the block it was for, and two counts that every change of the sums moves: every write of them
        /// (<see cref="BtcAttestStore.PaymentSizesVersion"/>) and every rollback, wipe and restore of the store
        /// (<see cref="BtcAttestStore.AllKeysVersion"/>, moved by each: the sums are taken back with it without a write). An answer kept is
        /// then what a read now gives, whatever thread or block read it first. Let go at each block's start too.
        /// </summary>
        [ThreadStatic] private static Dictionary<string, (long Sums, long Store, long Units)>? _largeAnswers;

        /// <summary>
        /// Since when a row has waited for its large vault's turn: its last turn (its mark's block), or when it was first held, or asked for.
        /// The one order a turn's vault is chosen by and its rows are taken in.
        /// </summary>
        private static long TurnWaitOf(VaultWithdrawalRow row) => row.MatchMark?.Height ?? HeldSince(row) ?? row.RequestVfxHeight;

        /// <summary>Whether a row is matched to its vault's kept payments at all (ClaimRememberedPayment).</summary>
        private static bool Matchable(VaultWithdrawalRow row, long vfxHeight) =>
            BtcAttestRules.PaysByDestination(vfxHeight) && row.State == VaultWithdrawalState.Waiting && !row.IsSweep && !string.IsNullOrEmpty(row.DestinationScriptHex);

        /// <summary>The vault's shortfall in sats as a row's share of it is worked out from (ShareOf): 0 when it is not short.</summary>
        private static long ShortSatsOf(VaultShortfall figure) =>
            figure.Owner is { } owner && owner < 0M ? (long)Math.Ceiling(-owner * BtcAttestBalance.SatsPerBtc) : 0;

        // A sibling sorts ahead of its generation's current key. For a pass use the order in which keys
        // were recorded, with a fixed order within a block. A changed prefix means the pass must start over.
        private static List<VaultDepositScriptRow> InCreationOrder(string vault, LiteDatabase? db) =>
            BtcAttestStore.ScriptRowsForVault(vault, db).OrderBy(k => k.CreatedAtVfxHeight)
                .ThenBy(k => k.ScriptHex, StringComparer.Ordinal).ToList();

        private static string ScriptStamp(IEnumerable<VaultDepositScriptRow> keys, Dictionary<int, string>? prefixes = null)
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var count = 0;
            foreach (var key in keys)
            {
                // A prefix ends just before this script. GetCurrentHash leaves the running hash intact.
                if (prefixes?.ContainsKey(count) == true) prefixes[count] = Convert.ToHexString(hash.GetCurrentHash());
                // ScriptHex is hex. A zero byte separates the scripts even when their lengths differ.
                hash.AppendData(System.Text.Encoding.UTF8.GetBytes(key.ScriptHex + "\0"));
                count++;
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        private static readonly Dictionary<(long Store, string Vault), ((long Vault, long All, long Commits) Version, int Count, string Stamp)> _markedKeys = new();

        private static (long Vault, long All, long Commits) MarkVersion(string vault, LiteDatabase? db) =>
            (BtcAttestStore.KeysVersionOf(vault, db ?? BtcAttestStore.Db), BtcAttestStore.AllKeysVersion, BtcAttestStore.Commits);

        internal static (int Count, string Stamp) KeyRowsOf(string vault, LiteDatabase? db = null)
        {
            var key = (BtcAttestStore.StoreKey(db ?? BtcAttestStore.Db), vault);
            var version = MarkVersion(vault, db);
            lock (_markedKeys)
                if (_markedKeys.TryGetValue(key, out var known) && known.Version == version)
                    return (known.Count, known.Stamp);
            var keys = InCreationOrder(vault, db);
            var result = (keys.Count, ScriptStamp(keys));
            RememberKeys(key, version, result);
            return result;
        }

        private static void RememberKeys((long Store, string Vault) key, (long Vault, long All, long Commits) version, (int Count, string Stamp) keys)
        {
            lock (_markedKeys)
            {
                if (_markedKeys.Count >= 1_024) _markedKeys.Clear();
                _markedKeys[key] = (version, keys.Count, keys.Stamp);
            }
        }

        private static (int Count, string? Stamp) MatchedKeys(MatchMark mark) => (mark.KeyRows, mark.KeyStamp);

        private static (long Height, string? Id) PaymentPlace(MatchMark mark) =>
            mark.RecheckHeight is { } height ? (height, mark.RecheckId) : (mark.UptoHeight, mark.UptoId);

        private static IOrderedEnumerable<VaultWithdrawalRow> InPaymentOrder(IEnumerable<VaultWithdrawalRow> rows) =>
            rows.OrderBy(r => PaymentPlace(r.MatchMark!).Height).ThenBy(r => PaymentPlace(r.MatchMark!).Id ?? "", StringComparer.Ordinal)
                .ThenBy(r => r.MatchMark!.Since).ThenBy(r => r.Ref, StringComparer.Ordinal);

        /// <summary>
        /// Whether a row's mark stands now: the vault no shorter and its backing no less than the mark allows (or not short at all: then
        /// no row has a share), the same key rows and the same given back. Then no payment written before the mark pays the row now:
        /// a row's share rises with the shortfall and falls with the backing, and the outputs that pay it are those from its amount
        /// less its share (less dust and the fee) up to what it is owed (less the fee), so a smaller share pays fewer of them.
        /// </summary>
        internal static bool MarkStands(VaultWithdrawalRow row, VaultShortfall figure, (int Count, string Stamp) keys)
        {
            if (row.MatchMark is not { Void: false, RecheckHeight: null } mark) return false;
            if (mark.Pass > 0 && LargeRuleOffForTests != "partial") return false; // half done: matched to some of the vault's payments only
            if (LargeRuleOffForTests != "keys" && MatchedKeys(mark) != keys) return false;
            if (LargeRuleOffForTests != "givenBack" && ShareGivenBackSats(row) != mark.GivenBackSats) return false;
            var shortSats = ShortSatsOf(figure);
            if (shortSats == 0) return true;
            if (LargeRuleOffForTests == "shorter") return true;
            return shortSats <= mark.ShortSats && figure.BackingSats >= mark.BackingSats && mark.AwaitedStamp == figure.AwaitedStamp;
        }

        /// <summary>
        /// What reading a mark's payments since found, while no payment of that vault is written: how much was read, and whether it was too much. The
        /// payments themselves are held for the block with its other reads (KeptPaymentsCache.HoldChanged), within its limit. Kept, as
        /// they are, under a key of the store (<see cref="BtcAttestStore.StoreKey"/>), the block, the window, the mark and the count of the
        /// store's rollbacks, wipes and restores (<see cref="BtcAttestStore.AllKeysVersion"/>, which each moves: the payments are taken back
        /// without a write), and read again once a payment of that vault is written (<see cref="KeptPaymentsCache.ChangedVersion"/>): what is kept is what a
        /// read now gives, whatever thread or block read it first. Let go at each block's start too.
        /// </summary>
        [ThreadStatic] private static Dictionary<string, (long Version, bool TooMany, long Units)>? _changedReads;

        /// <summary>
        /// A large vault's row with a standing mark: the payments written since its mark's block (that block included: a report in it
        /// came after the turn), read once for the vault's rows of one mark while no payment is written. Null, and the mark void (the row
        /// waits for the vault's next turn, its place kept), when the mark does not stand or those payments count more than a large vault.
        /// What was read is counted by the caller (<see cref="ChargeChanged"/>).
        /// </summary>
        private static KeptPaymentsCache.KeptSet? ChangedForMark(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db, ref VaultShortfall? figure, out string? readKey, out long unitsRead)
        {
            (readKey, unitsRead) = (null, 0);
            figure ??= ShortfallOf(row.SmartContractUID, vfxHeight, db);
            var keys = KeyRowsOf(row.SmartContractUID, db);
            // Charge by the ordered list the block used, independent of the node's cache or commit count.
            if (MatchBudgeted(vfxHeight, db) || MatchCountedOutsidePass(vfxHeight, db))
            {
                var counted = _pinBudget!.MarkKeys ??= new();
                var key = (row.SmartContractUID, _chargingCloses);
                if (!counted.TryGetValue(key, out var before) || before != keys)
                {
                    counted[key] = keys;
                    ChargeMatch(row.SmartContractUID, 1 + keys.Count / KeyRowsPerUnit);
                }
            }
            if (!MarkStands(row, figure.Value, keys))
            {
                VoidMark(row, vfxHeight, db);
                EnterTurns(row, db);
                return null;
            }
            var mark = row.MatchMark!;
            var seenFrom = vfxHeight - BtcAttestRules.RememberedPaymentBlocks;
            readKey = $"{BtcAttestStore.StoreKey(db ?? BtcAttestStore.Db)}|{BtcAttestStore.AllKeysVersion}|{vfxHeight}|{seenFrom}|{mark.Height}|{row.SmartContractUID}";
            var reads = _changedReads ??= new Dictionary<string, (long, bool, long)>(StringComparer.Ordinal);
            KeptPaymentsCache.KeptSet? set = null;
            var read = KeptPaymentsCache.ChangedVersion(row.SmartContractUID, db);
            if (!reads.TryGetValue(readKey, out var known) || known.Version != read.Version
                || !known.TooMany && (set = KeptPaymentsCache.ChangedHeld(readKey, vfxHeight, read)) == null)
            {
                // Read, or read again when the block let go of what it held (the same payments while none is written).
                if (reads.Count > 1_000) reads.Clear();
                var after = LargeRuleOffForTests == "sameBlock" ? mark.Height : mark.Height - 1;
                set = KeptPaymentsCache.ChangedSince(row.SmartContractUID, after, seenFrom, MarkUnitsForTests ?? MarkUnits, db, out var units);
                reads[readKey] = known = (read.Version, set == null, units);
                if (set != null) KeptPaymentsCache.HoldChanged(readKey, vfxHeight, read, set);
            }
            unitsRead = known.Units;
            if (known.TooMany && LargeRuleOffForTests != "tooMany") { VoidMark(row, vfxHeight, db); EnterTurns(row, db); }
            return set;
        }

        /// <summary>What reading the payments written since a mark counts for the vault's share of the block's budget: as any read of payments, once a pass.</summary>
        private static void ChargeChanged(VaultWithdrawalRow row, string? readKey, long unitsRead, long vfxHeight, LiteDatabase? db)
        {
            if (readKey == null) return;
            var budgeted = MatchBudgeted(vfxHeight, db);
            if (!budgeted && !MatchCountedOutsidePass(vfxHeight, db)) return;
            ChargePaymentsRead(row.SmartContractUID, $"changed|{row.MatchMark!.Height}|{row.SmartContractUID}", unitsRead, budgeted);
        }

        /// <summary>A mark that no longer stands is kept void, with the place it holds (its row waits for its vault's next turn).</summary>
        private static void VoidMark(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db)
        {
            if (row.MatchMark is not { Void: false } mark) return;
            mark.Void = true;
            if (!KeepNote(row, vfxHeight, db)) BtcAttestStore.SaveWithdrawal(row, db, reasonOnly: true);
        }

        /// <summary>
        /// Whether a row waits for its vault's turn before it is matched, fixed or closed: on a large vault with no standing mark, or with
        /// more payments written since its mark than a large vault holds.
        /// </summary>
        internal static bool HeldForVaultTurn(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db)
        {
            if (LargeRuleOffForTests == "hold" || !Matchable(row, vfxHeight)) return false;
            if (!IsLargeVault(row.SmartContractUID, vfxHeight, db)) return WaitForAwaited(row.SmartContractUID, vfxHeight, db);
            // No mark, one written void or one half done: held, nothing of the vault read for it.
            if (row.MatchMark is not { Void: false, Pass: 0 }) { EnterTurns(row, db); return true; }
            if (WaitForAwaited(row.SmartContractUID, vfxHeight, db)) return true;
            ChargeVaultRead(row.SmartContractUID, vfxHeight, db); // whether its mark stands reads the vault's figures: counted as a try's are
            VaultShortfall? figure = null;
            if (ChangedForMark(row, vfxHeight, db, ref figure, out var readKey, out var unitsRead) != null) return false;
            ChargeChanged(row, readKey, unitsRead, vfxHeight, db); // read and found too many: held, so counting it holds back nothing unmatched
            EnterTurns(row, db);
            return true;
        }

        // A retry pass needs only the existence of a place, never a choice of row. A save (including
        // a batch of waiting reasons), rollback, wipe or restore changes WithdrawalWritesVersion.
        [ThreadStatic] private static Dictionary<string, long>? _turnsFound;
        internal static bool ReadTurnEachTimeForTests;
        internal static List<(long Height, string Ref)>? PinOrderForTests;

        private static bool HasPlace(string vault, LiteDatabase? db)
        {
            if (_retryReads == null || !ReferenceEquals(_retryReadsDb, db) || ReadTurnEachTimeForTests)
                return BtcAttestStore.HasRowInTurns(vault, db);
            var version = BtcAttestStore.WithdrawalWritesVersion;
            var found = _turnsFound ??= new(StringComparer.Ordinal);
            if (found.TryGetValue(vault, out var read) && read == version) return true;
            if (!BtcAttestStore.HasRowInTurns(vault, db)) return false;
            found[vault] = version;
            return true;
        }

        /// <summary>
        /// A row that needs a part of its vault's pass, and is in none: it leads its vault into the turns when the vault has no row there (one
        /// row a vault waits there between passes). Otherwise it joins the vault's next pass, found then by since when it is held.
        /// </summary>
        private static void EnterTurns(VaultWithdrawalRow row, LiteDatabase? db, bool save = true)
        {
            if (row.TurnKey != null || row.MatchMark is { Pass: > 0 } || HasPlace(row.SmartContractUID, db)) return;
            row.TurnKey = TurnKeyOf(TurnWaitOf(row), row);
            if (!save) return; // its caller can still defer the write to the end of the pass
            BtcAttestStore.SaveWithdrawal(row, db, reasonOnly: true);
            if (_turnsFound != null && ReferenceEquals(_retryReadsDb, db) && row.TurnKey != null
                && row.SmartContractUID.Length != 0 && row.SmartContractUID == row.SmartContractUID.Trim())
                _turnsFound[row.SmartContractUID] = BtcAttestStore.WithdrawalWritesVersion;
        }

        /// <summary>
        /// At a block's start, a held row the turns may not know of: on a large vault, with no mark or one written void. It enters the turns
        /// whether or not the block's budget lets it be tried (a row whose complete mark no longer stands is found by its own counted try).
        /// </summary>
        private static void EnterIfUnmarked(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db, bool save = true)
        {
            if (vfxHeight < Globals.WithdrawalMatchBudgetHeight || row.MatchMark is { Void: false } || !Matchable(row, vfxHeight)) return;
            if (IsLargeVault(row.SmartContractUID, vfxHeight, db)) EnterTurns(row, db, save);
        }

        /// <summary>A row's place in the turns: the height it waits from, then its tag (BtcAttestStore.TurnKeyOf).</summary>
        private static string TurnKeyOf(long height, VaultWithdrawalRow row) => BtcAttestStore.TurnKeyOf(height, row);

        /// <summary>
        /// <see cref="ClaimRememberedPayment"/> on a large vault: a row with a standing mark is matched to the payments written since it;
        /// one without is not matched (it waits for its vault's turn, <see cref="HeldForVaultTurn"/>).
        /// </summary>
        private static bool ClaimOnLargeVault(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db, ref VaultShortfall? figure, bool counted)
        {
            if (ChangedForMark(row, vfxHeight, db, ref figure, out var readKey, out var unitsRead) is not { } changed) return false;
            ChargeChanged(row, readKey, unitsRead, vfxHeight, db);
            var own = OwnScriptsOf(row.SmartContractUID, db);
            var kept = KeptPaymentsCache.Reduced(changed, row.DestinationScriptHex!, own);
            if (counted) ChargeMatch(row.SmartContractUID, PinMatchCharge + OpenPaymentsCharge(row, kept, db));
            return ClaimRememberedPaymentIndexed(row, kept, vfxHeight, db, own, ref figure);
        }

        /// <summary>
        /// At a block's start (from Globals.WithdrawalMatchBudgetHeight), before the held rows are tried: one part of one large vault's pass.
        /// The vault is the one of the first row in the turns (<see cref="VaultWithdrawalRow.TurnKey"/>); rows that no longer belong there
        /// are taken out first, at most <see cref="TurnJudged"/>. A part reads the vault's kept payments in the change index's order from
        /// where its pass's rows stopped, at most <see cref="TurnUnits"/>, and matches the pass's rows to them, the furthest behind first,
        /// within <see cref="TurnWork"/>: a row a payment pays is settled; any other moves on, and once matched to every payment its mark
        /// stands (<see cref="MatchMark"/>). The pass's rows then wait behind every other vault's in the turns. Outside the block's budget:
        /// the same size of work a block, whatever the vault's payments, keys or rows.
        /// </summary>
        internal static void RunLargeVaultTurn(long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.WithdrawalMatchBudgetHeight || !BtcAttestRules.PaysByDestination(vfxHeight)) return;
            for (var judged = 0; judged < TurnJudged; judged++)
            {
                if (BtcAttestStore.FirstInTurns(1, db).FirstOrDefault() is not { } front) return;
                var vault = front.SmartContractUID;
                if (!IsLargeVault(vault, vfxHeight, db))
                {
                    // No longer large: its pass ends, and its rows are matched as any vault's.
                    foreach (var row in BtcAttestStore.PassRowsOf(vault, db).Append(front).DistinctBy(r => r.Ref, StringComparer.Ordinal)) LeaveTurns(row, db);
                    continue;
                }
                if (!Matchable(front, vfxHeight))
                {
                    LeaveTurns(front, db);
                    continue;
                }
                if (RunPart(vault, front, vfxHeight, db)) return;
            }
        }

        /// <summary>A row out of the turns and out of its pass (its matching so far is kept: a pass takes it on from there).</summary>
        private static void LeaveTurns(VaultWithdrawalRow row, LiteDatabase? db)
        {
            row.TurnKey = null;
            if (row.MatchMark is { Pass: > 0 } mark) (mark.Pass, mark.Void) = (0, true);
            BtcAttestStore.SaveWithdrawal(row, db, reasonOnly: true);
        }

        /// <summary>One part of the vault's pass, started with <paramref name="front"/> and the vault's oldest held rows when it has none.</summary>
        private static bool RunPart(string vault, VaultWithdrawalRow front, long vfxHeight, LiteDatabase? db)
        {
            // Like the first whole payment, finish the first lookup even if it alone takes the part.
            using var decision = new AwaitedScope();
            var awaited = FullAwaited(vault, vfxHeight, db);
            var awaitedCharge = awaited.Charge;
            var awaitedUnits = awaited.Units;
            var figure = ShortfallOf(vault, vfxHeight, db);
            var pass = BtcAttestStore.PassRowsOf(vault, db);
            var most = PassRowsForTests ?? PassRows;
            // Collect the same first 2 * most candidates before looking at their stamps. This tells
            // the single hash pass which prefixes to keep, including in a newly opened pass.
            var candidates = pass.Count > 0 ? pass : BtcAttestStore.OldestHeldOf(vault, 2 * most,
                r => r.Ref != front.Ref && Matchable(r, vfxHeight), db, 2 * most).Prepend(front).ToList();
            var keyReads = new PartKeys(vault, candidates, vfxHeight, db, awaitedCharge);
            var keys = keyReads.All;
            if (front.MatchMark is not { Pass: > 0 } && MarkStands(front, figure, keys))
            {
                LeaveTurns(front, db);
                // A stale leader has used this turn's key read even though its mark still stands.
                var countedKeys = keyReads.Units / PartUnitsPerCharge + awaitedCharge;
                ChargePart(countedKeys, vfxHeight, db);
                return countedKeys >= PartShareNow || (_pinBudget?.StartWork ?? 0) >= StartShareNow;
            }
            LargeTurnsForTests?.Add((vfxHeight, vault));
            if (pass.Count == 0)
            {
                pass = candidates.Where(r => !MarkStands(r, figure, keys)).Take(most).ToList();
                foreach (var row in pass)
                {
                    // Matched so far is kept (a mark that fell void, or too much written since): the cover check below decides.
                    var was = row.MatchMark;
                    row.MatchMark = was is { Covered: true }
                        ? new MatchMark { Height = vfxHeight, ShortSats = was.ShortSats, BackingSats = was.BackingSats, KeyRows = was.KeyRows, KeyStamp = was.KeyStamp, GivenBackSats = was.GivenBackSats,
                                          AwaitedStamp = was.AwaitedStamp, Since = was.Since, Covered = true, UptoHeight = was.UptoHeight, UptoId = was.UptoId, RecheckHeight = was.RecheckHeight, RecheckId = was.RecheckId, Pass = vfxHeight }
                        : new MatchMark { Height = vfxHeight, KeyRows = keys.Count, KeyStamp = keys.Stamp, GivenBackSats = ShareGivenBackSats(row), Since = HeldSince(row) ?? was?.Since ?? vfxHeight, Pass = vfxHeight };
                    row.TurnKey = TurnKeyOf(vfxHeight, row);
                    BtcAttestStore.SaveWithdrawal(row, db, reasonOnly: true);
                }
            }
            // A row whose cover the vault's figure has left (or what it was given back changed) starts again from the first payment. New keys
            // do not move its place: the kept payments that pay them, the only ones whose answer a key changes, are matched to it in addition
            // (PartKeys.Paying), unless there are too many of them.
            // If the added scripts do not fit, match just the newly covered interval against
            // payments the rows have passed. Their places in the change index must not move.
            var shortNow = ShortSatsOf(figure);
            // The earliest cursor has the first claim on the read allowance, just as it does on matching.
            pass = InPaymentOrder(pass).ToList();
            var through = keyReads.Through(pass[0].MatchMark!);
            var partialKeys = through != keys;
            var payingNewKeys = new Dictionary<(int Count, string? Stamp), List<VaultPaymentRow>?>();
            var packedAgain = new Dictionary<string, KeptPaymentsCache.PackedPayment>(StringComparer.Ordinal);
            var ready = new List<VaultWithdrawalRow>();
            foreach (var row in pass)
            {
                var mark = row.MatchMark!;
                var matched = MatchedKeys(mark);
                if (partialKeys && matched.Count >= through.Count) break;
                if (ready.Count > 0 && keyReads.Spent) break;
                var outside = mark.Covered && (mark.AwaitedStamp != figure.AwaitedStamp
                    || shortNow > 0 && (shortNow > mark.ShortSats || figure.BackingSats < mark.BackingSats) && LargeRuleOffForTests != "cover");
                List<VaultPaymentRow>? paying = null;
                if (matched != keys && !payingNewKeys.TryGetValue(matched, out paying))
                {
                    if (ready.Count > 0 && !keyReads.FitsMark(matched.Count)) break;
                    payingNewKeys[matched] = paying = keyReads.Paying(matched);
                    if (keyReads.Recheck)
                    {
                        // Only the first script can need this. Continue in the ordered payment index.
                        // No partial answer from an unordered index may affect the mark or a claim.
                        (mark.KeyRows, mark.KeyStamp) = keys;
                        (mark.RecheckHeight, mark.RecheckId) = (0, null);
                        BtcAttestStore.SaveWithdrawal(row, db, reasonOnly: true);
                        var used = keyReads.Units / PartUnitsPerCharge + awaitedCharge;
                        PartCountedForTests = used;
                        TurnPartUnitsForTests = awaitedUnits;
                        ChargePart(used, vfxHeight, db);
                        RotatePass(vault, vfxHeight, db, figure, keys);
                        return true;
                    }
                }
                if (outside || matched != keys && paying == null || mark.GivenBackSats != ShareGivenBackSats(row))
                {
                    (mark.UptoHeight, mark.UptoId, mark.Covered, mark.ShortSats, mark.BackingSats) = (0, null, false, 0, 0);
                    (mark.RecheckHeight, mark.RecheckId) = (null, null);
                    (mark.KeyRows, mark.KeyStamp, mark.GivenBackSats) = (keys.Count, keys.Stamp, ShareGivenBackSats(row));
                }
                ready.Add(row);
            }
            if (!partialKeys && keyReads.Spent && ready.Any(r => MatchedKeys(r.MatchMark!) != keys))
            {
                partialKeys = true;
                ready.RemoveAll(r => MatchedKeys(r.MatchMark!) == keys);
            }
            var ordered = InPaymentOrder(ready).ToList();
            var first = PaymentPlace(ordered[0].MatchMark!);
            // The part's payments: from where the furthest behind stopped, in the change index's order, whole payments within its size.
            var store = db ?? BtcAttestStore.Db;
            var packed = new List<KeptPaymentsCache.PackedPayment>();
            var placeOf = new Dictionary<string, (long Height, string Id)>(StringComparer.Ordinal);
            var (endHeight, endId) = (first.Height, first.Id);
            long units = 0;
            var reachedEnd = !partialKeys;
            var changes = partialKeys ? Enumerable.Empty<(VaultPaymentRow?, long, string)>() :
                BtcAttestStore.EachPaymentChangedAfter(vault, first.Height, first.Id, vfxHeight - BtcAttestRules.RememberedPaymentBlocks, db);
            foreach (var (payment, height, id) in changes)
            {
                // Written in this block (claimed by its retry, or kept by a report): a part ends before them, as at the last payment, so its
                // rows' marks stand and read them, with any this block writes later. A place among them would pass over a payment a later
                // report of the block keeps with an id before it (the change index orders this block's writes by id, not by when).
                if (height >= vfxHeight && LargeRuleOffForTests != "partInBlock") break;
                var size = payment == null ? 1 : PaymentUnits(payment);
                if (units > 0 && (awaitedUnits + units + size > (TurnUnitsForTests ?? TurnUnits) || !keyReads.Fits(units + size))) { reachedEnd = false; break; }
                units += size;
                (endHeight, endId) = (height, id);
                if (payment == null) continue;
                packed.Add(KeptPaymentsCache.PackOne(payment, store));
                placeOf[payment.Id] = (height, id);
            }
            var paymentUnits = units;
            TurnPartUnitsForTests = paymentUnits + awaitedUnits;
            foreach (var inPart in packed) packedAgain[inPart.Id] = inPart; // one packed payment for every row of the part, whichever way it comes to it
            units += keyReads.Units;
            var set = KeptPaymentsCache.KeptSet.Of(packed);
            var turnScripts = LargeTurnReadsAfreshForTests ? null : keyReads.Own;
            long work = 0, awaitedWork = awaited.Work;
            var finished = 0;
            VaultShortfall? current = figure;
            var earlier = new Dictionary<(int Count, long Height, string? Id), KeptPaymentsCache.KeptSet>();
            var outerScripts = _settlingScripts;
            long outputsViewed = 0;
            long Counted() => awaitedCharge + units / PartUnitsPerCharge + work / PartWorkPerCharge + outputsViewed / OutputsPerUnit + (_partCharges ?? 0);
            long counted;
            _partCharges = 0;
            try
            {
                foreach (var row in ordered)
                {
                    if ((work + awaitedWork >= (TurnWorkForTests ?? TurnWork) || Counted() >= PartShareNow || (_pinBudget?.StartWork ?? 0) + Counted() >= StartShareNow) && finished > 0) break;
                    var mark = row.MatchMark!;
                    if (row.State != VaultWithdrawalState.Waiting) continue;
                    if (!Matchable(row, vfxHeight)) { LeaveTurns(row, db); continue; }
                    // A settlement changes the answer. Count the new walk before using any of it.
                    if (current == null)
                    {
                        var left = Math.Min(PartShareNow, StartShareNow - (_pinBudget?.StartWork ?? 0)) - Counted();
                        var complete = TryAwaited(vault, vfxHeight, db, out var after, Math.Max(0, left),
                            Math.Max(0, (TurnUnitsForTests ?? TurnUnits) - awaitedUnits - paymentUnits),
                            Math.Max(0, (TurnWorkForTests ?? TurnWork) - work - awaitedWork));
                        awaitedCharge += after.Charge;
                        awaitedWork += after.Work;
                        awaitedUnits += after.Units;
                        TurnPartUnitsForTests += after.Units;
                        if (!complete) break;
                    }
                    // The per-row test control must refresh the scripts used to select the views as well as the figure.
                    if (turnScripts == null) current = null;
                    var own = turnScripts ?? OwnScriptsOf(vault, db);
                    _settlingScripts = turnScripts == null ? null : (vault, db, own, BtcAttestStore.ScriptsVersion);
                    VaultShortfall? at = current ??= ShortfallOf(vault, vfxHeight, db);
                    // An earlier settlement in this part may have changed which payments count
                    // toward backing. The next part will restart this row from the first payment.
                    if (mark.Covered && mark.AwaitedStamp != at.Value.AwaitedStamp) break;
                    // Only the part's payments after where this row stopped (rows ahead of the furthest behind have been matched to the earlier ones).
                    var views = KeptPaymentsCache.Reduced(set, row.DestinationScriptHex!, own);
                    // The outputs to its address the views are made of count too (one for every OutputsPerUnit), as a match outside a part counts them.
                    outputsViewed += OutputsTo(row.DestinationScriptHex, views);
                    var cursor = PaymentPlace(mark);
                    var kept = views.Where(v => placeOf.TryGetValue(v.Id, out var place) && After(place, cursor.Height, cursor.Id)).ToList();
                    // Payments of new keys the row has gone by: matched again, as the new keys see them.
                    if (MatchedKeys(mark) != keys)
                    {
                        var place = (mark.KeyRows, cursor.Height, cursor.Id);
                        if (!earlier.TryGetValue(place, out var passed))
                        {
                            // Only a verified prefix gets here. Rows at the same key count and payment
                            // cursor need the same set, including the last open payment of that set.
                            var paying = payingNewKeys[MatchedKeys(mark)]!;
                            var behind = paying.Where(p => !After(BtcAttestStore.ChangePlaceOf(p), cursor.Height, cursor.Id));
                            passed = KeptPaymentsCache.KeptSet.Of(behind.Select(p => packedAgain.TryGetValue(p.Id, out var known)
                                ? known : packedAgain[p.Id] = KeptPaymentsCache.PackOne(p, store)).ToList());
                            earlier.Add(place, passed);
                        }
                        // Count the filtering work on every use, even on a hit. All sets share the part's
                        // packed payments (including claims) and the same index of its own scripts.
                        work += payingNewKeys[MatchedKeys(mark)]!.Count;
                        if (passed.Payments.Count > 0)
                        {
                            var again = KeptPaymentsCache.Reduced(passed, row.DestinationScriptHex!, own, sameScriptsAs: set);
                            outputsViewed += OutputsTo(row.DestinationScriptHex, again);
                            kept = again.Concat(kept).ToList();
                        }
                        (mark.KeyRows, mark.KeyStamp) = through;
                    }
                    work += 1 + 2L * kept.Count;
                    finished++;
                    if (ClaimRememberedPaymentIndexed(row, kept, vfxHeight, db, own, ref at)) { current = null; continue; }
                    var figureNow = at ?? ShortfallOf(vault, vfxHeight, db);
                    var (shortSats, backing) = (ShortSatsOf(figureNow), figureNow.BackingSats);
                    var (markShort, markBacking) = (shortSats, backing);
                    // Within a margin when no payment of this part pays the row there either.
                    var margin = (shortSats + backing + MarkMarginParts - 1) / MarkMarginParts;
                    var wide = new VaultShortfall(-(decimal)(shortSats + margin) / BtcAttestBalance.SatsPerBtc, Math.Max(0, backing - margin));
                    if (margin > 0 && (LargeRuleOffForTests == "margin" || !AnyPays(row, kept, wide, own, vfxHeight, db)))
                        (markShort, markBacking) = (shortSats + margin, Math.Max(0, backing - margin));
                    // The cover of every part so far: the strictest of them.
                    (mark.ShortSats, mark.BackingSats) = mark.Covered ? (Math.Min(mark.ShortSats, markShort), Math.Max(mark.BackingSats, markBacking)) : (markShort, markBacking);
                    mark.AwaitedStamp = figureNow.AwaitedStamp;
                    (mark.Covered, mark.Height) = (true, vfxHeight);
                    if (!partialKeys && After((endHeight, endId ?? ""), cursor.Height, cursor.Id))
                    {
                        if (mark.RecheckHeight != null && After((mark.UptoHeight, mark.UptoId ?? ""), endHeight, endId))
                            (mark.RecheckHeight, mark.RecheckId) = (endHeight, endId);
                        else
                        {
                            (mark.UptoHeight, mark.UptoId) = (endHeight, endId);
                            (mark.RecheckHeight, mark.RecheckId) = (null, null);
                        }
                    }
                    if (reachedEnd)
                    {
                        // Matched to every kept payment of the vault: its mark stands, and only those written from this block on are read for it.
                        (mark.Pass, mark.Void) = (0, false);
                        (mark.RecheckHeight, mark.RecheckId) = (null, null);
                        row.TurnKey = null;
                    }
                    else row.TurnKey = TurnKeyOf(vfxHeight, row);
                    BtcAttestStore.SaveWithdrawal(row, db, reasonOnly: true);
                }
            }
            finally
            {
                _settlingScripts = outerScripts;
                PartCountedForTests = counted = Counted();
                _partCharges = null;
            }
            ChargePart(counted, vfxHeight, db);
            // Without any held bookings there is no range to reopen after settlement.
            if (current == null && awaitedUnits == 0) current = ShortfallOf(vault, vfxHeight, db);
            RotatePass(vault, vfxHeight, db, current, keys);
            return true;
        }

        private static void RotatePass(string vault, long vfxHeight, LiteDatabase? db, VaultShortfall? current, (int Count, string Stamp) keys)
        {
            // Every row still in the pass goes behind the other vaults' rows in the turns.
            var left = BtcAttestStore.PassRowsOf(vault, db);
            foreach (var row in left.Where(r => r.TurnKey != TurnKeyOf(vfxHeight, r)))
            {
                row.TurnKey = TurnKeyOf(vfxHeight, row);
                BtcAttestStore.SaveWithdrawal(row, db, reasonOnly: true);
            }
            if (left.Count == 0)
            {
                // The vault's next pass, led by its oldest held row that needs one (read past those whose marks stand, at most a pass's rows).
                // With no current figure let the next turn check the leader before using its mark.
                if (BtcAttestStore.OldestHeldOf(vault, 1, r => Matchable(r, vfxHeight) && (current == null || !MarkStands(r, current.Value, keys)), db, 2 * (PassRowsForTests ?? PassRows)).FirstOrDefault() is { } next)
                    EnterTurns(next, db);
            }
        }

        /// <summary>At a block's start: what this thread kept of an earlier block's reads is let go (it would be read again in any case, see their keys).</summary>
        internal static void ForgetLargeVaultReads() => (_changedReads, _largeAnswers) = (null, null);

        private static void ChargePart(long counted, long vfxHeight, LiteDatabase? db)
        {
            if (_pinBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db))
            {
                budget.Used += counted; // the part's share counts for the block's budget
                budget.StartWork += counted; // and for the start's half (StartShare)
            }
        }

        private static long PaymentUnits(VaultPaymentRow payment) =>
            1 + (BtcAttestStore.PaymentItems(payment) + OutputsPerUnit - 1) / OutputsPerUnit;

        /// <summary>The scripts of one part. The same ordered read supplies its stamps and its own-output set.
        /// Only the count and stamp on the row survive the part. A restart thus resumes at the same key.</summary>
        internal sealed class PartKeys
        {
            private readonly string _vault;
            private readonly LiteDatabase? _db;
            private readonly long _seenFrom;
            private readonly List<VaultDepositScriptRow> _rows;
            private readonly Dictionary<int, string> _prefixes = new();
            private readonly int _lastUnindexed;
            private readonly long _room;
            private readonly int _span;
            private int _from;
            private long _payments;
            private readonly List<(int Position, VaultPaymentRow Payment)> _hits = new();
            public readonly (int Count, string Stamp) All;
            public readonly HashSet<string> Own = new(StringComparer.OrdinalIgnoreCase);
            public long Units { get; private set; }
            public bool Recheck { get; private set; }
            public bool Spent => Units >= _room;
            public bool Fits(long more) => Units + more <= _room;

            // A script can have many payments. Reserve the rest of the mark allowance, including
            // the one unit for overflow, before opening its cursor. Never split an unordered answer.
            public bool FitsMark(int count) => Fits(1 + Math.Max(0L, (long)_from - count)
                + Math.Max(0, (MarkUnitsForTests ?? MarkUnits) + 1 - _payments));

            public PartKeys(string vault, List<VaultWithdrawalRow> candidates, long height, LiteDatabase? db, long awaitedCharge)
            {
                _vault = vault;
                _db = db;
                _seenFrom = height - BtcAttestRules.RememberedPaymentBlocks;
                _room = (Math.Min(PartShareNow, StartShareNow - (_pinBudget?.StartWork ?? 0)) - awaitedCharge) * PartUnitsPerCharge;
                var store = BtcAttestStore.StoreKey(db ?? BtcAttestStore.Db);
                var version = MarkVersion(vault, db);
                _rows = InCreationOrder(vault, db);
                Units = 1 + _rows.Count / KeyRowsPerUnit;
                // Leave room for the payments returned by the script index. As for a whole payment
                // and a whole request, always allow the first script so a very small share advances.
                var left = Math.Max(1, _room - Units);
                _span = (int)Math.Min(_rows.Count, Math.Max(1, left - (MarkUnitsForTests ?? MarkUnits) - 1));
                foreach (var row in candidates)
                    if (row.MatchMark is { KeyRows: >= 0 } m && m.KeyRows < _rows.Count)
                    {
                        _prefixes[m.KeyRows] = "";
                        if (_span < _rows.Count - m.KeyRows) _prefixes[m.KeyRows + _span] = "";
                    }
                _lastUnindexed = -1;
                for (var i = 0; i < _rows.Count; i++)
                {
                    var script = _rows[i].ScriptHex;
                    Own.Add(script);
                    if (script.Length != 68 || !script.StartsWith("5120", StringComparison.Ordinal)) _lastUnindexed = i;
                }
                All = (_rows.Count, ScriptStamp(_rows, _prefixes));
                RememberKeys((store, vault), version, All);
            }

            public (int Count, string Stamp) Through(MatchMark leading)
            {
                var first = leading.KeyRows >= 0 && leading.KeyRows < All.Count ? leading.KeyRows : All.Count;
                _from = first + Math.Min(All.Count - first, _span);
                return _from == All.Count ? All : (_from, _prefixes[_from]);
            }

            /// <summary>Each mark needs a suffix of the same interval. Extend it backwards only
            /// when a mark needs earlier keys. Remember hits in descending key order, so a miss is
            /// never visited again. Each link counts once per part. Each distinct mark counts its hits again, before
            /// filtering by vault and window and removing duplicates.</summary>
            public List<VaultPaymentRow>? Paying((int Count, string? Stamp) mark)
            {
                var limit = MarkUnitsForTests ?? MarkUnits;
                if (_payments > limit || mark.Count < 0 || mark.Count >= All.Count || mark.Stamp == null || LargeRuleOffForTests == "rekey") return null;
                if (LargeRuleOffForTests == "rekeyLook") return new List<VaultPaymentRow>();
                if (mark.Count <= _lastUnindexed || _prefixes[mark.Count] != mark.Stamp) return null;
                var collation = (_db ?? BtcAttestStore.Db).Collation;
                var found = new Dictionary<string, VaultPaymentRow>(StringComparer.Ordinal);
                bool Charge(long units)
                {
                    // Links and payment rows share the reserve in FitsMark. Charge exactly one over on overflow.
                    var before = _payments;
                    var next = Math.Min(limit + 1, before + units);
                    if (!Fits(next - before))
                    {
                        Units = Math.Max(Units, _room);
                        Recheck = true;
                        return false;
                    }
                    _payments = next;
                    Units += _payments - before;
                    return _payments <= limit;
                }
                bool TakeLink() => Charge(1);
                bool Take(VaultPaymentRow payment)
                {
                    if (!Charge(PaymentUnits(payment))) return false;
                    if (!string.IsNullOrEmpty(payment.SmartContractUID) && collation.Compare(payment.SmartContractUID, _vault) == 0 && payment.SeenAtVfxHeight >= _seenFrom)
                        found[payment.Id] = payment;
                    return true;
                }
                foreach (var (index, payment) in _hits)
                {
                    if (index < mark.Count) break;
                    if (!Take(payment)) return null;
                }
                while (_from > mark.Count)
                {
                    if (Spent) { Recheck = true; return null; }
                    Units++; // one index lookup, including a miss
                    var added = _rows[--_from];
                    foreach (var payment in BtcAttestStore.PaymentsPayingKeyScript(_vault, added.ScriptHex, _db, TakeLink))
                    {
                        if (!Take(payment)) return null;
                        _hits.Add((_from, payment));
                    }
                    if (Recheck || _payments > limit) return null;
                }
                return found.Values.OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
            }
        }

        /// <summary>Whether a payment's place in the change index is after the place a row was matched up to.</summary>
        private static bool After((long Height, string Id) place, long height, string? id) =>
            place.Height > height || place.Height == height && string.CompareOrdinal(place.Id, id ?? "") > 0;

        /// <summary>Tests only: what the last part counted (reading, matching, settlements).</summary>
        internal static long PartCountedForTests;
        /// <summary>Tests only: the units the last part read.</summary>
        internal static long TurnPartUnitsForTests;

        /// <summary>
        /// Tests only: every waiting row fixed on coins, cancelled or expired is first matched to every kept payment of its vault as a read of
        /// the store gives them; one that pays it is noted (it would be paid twice, or paid and refunded). Never on a node.
        /// </summary>
        internal static bool CheckFixesAgainstKeptForTests;
        internal static readonly List<string> FixMismatchesForTests = new();

        private static void CheckNotPaidAlready(VaultWithdrawalRow row, string what, long vfxHeight, LiteDatabase? db)
        {
            if (row.State != VaultWithdrawalState.Waiting) return;
            var outer = KeptPaymentsCache.OffForTests;
            KeptPaymentsCache.OffForTests = true;
            try
            {
                if (KeptPaymentThatPaysForTests(row, vfxHeight, db) is { } txid)
                    FixMismatchesForTests.Add($"{row.Ref} {what} at {vfxHeight} while kept payment {txid} pays it ({(IsLargeVault(row.SmartContractUID, vfxHeight, db) ? "large" : "ordinary")} vault, mark {(row.MatchMark is { } m ? $"{m.Height}{(m.Void ? " void" : "")}" : "none")})");
            }
            finally { KeptPaymentsCache.OffForTests = outer; }
        }

        /// <summary>Tests only: told of every row as it is closed unpaid (cancelled, expired, void, refunded by rule), before it is written.</summary>
        internal static Action<VaultWithdrawalRow, LiteDatabase?>? OnClosingForTests;

        /// <summary>Tests only: whether a row waits for its large vault's turn (no standing mark), as the turn chooses.</summary>
        internal static bool WaitsForTurnForTests(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db = null) =>
            Matchable(row, vfxHeight) && IsLargeVault(row.SmartContractUID, vfxHeight, db)
            && !MarkStands(row, ShortfallOf(row.SmartContractUID, vfxHeight, db), KeyRowsOf(row.SmartContractUID, db));

        /// <summary>Whether a payment of <paramref name="kept"/> pays the row with its share of the vault's shortfall at <paramref name="figure"/>; the row is left as it was.</summary>
        internal static bool AnyPays(VaultWithdrawalRow row, List<VaultPaymentRow> kept, VaultShortfall figure, HashSet<string> own, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.VaultShortfallSharedFromStartHeight) return false; // the share is not the figure's
            var share = row.ShortfallShareSats;
            try
            {
                foreach (var payment in kept)
                {
                    if (payment.ClaimedByRef != null || payment.Dropped) continue;
                    var outputs = PaymentOutputs.Of(payment.Outputs, payment.InputSats);
                    if (!outputs.CouldPay(row)) continue;
                    row.ShortfallShareSats = ShareLeftUnpaid(row, figure, CountedAsLost(row.SmartContractUID, payment.Txid, payment.InputSats, payment.Outputs, vfxHeight, db, own, outputs));
                    if (outputs.Paid(row, payment.Outputs, vfxHeight, db, own) != null) return true;
                }
                return false;
            }
            finally { row.ShortfallShareSats = share; }
        }
    }
}
