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
        /// The most a vault's kept payments may count (payments and one for every <see cref="OutputsPerUnit"/> outputs and coins they
        /// hold, over the blocks the store sums them by) for its rows to be matched as any row: a vault counting more is large.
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
        /// The most rows a large vault's turn matches: its turn is outside the block's budget, and each row matched costs its views and a
        /// write. Those left wait, with their place, for the vault's next turn.
        /// </summary>
        public const int LargeTurnRows = 500;
        /// <summary>Tests only: another number of rows a turn takes than <see cref="LargeTurnRows"/>.</summary>
        internal static int? LargeTurnRowsForTests;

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
            // Asked for each row tried: the answer is kept while the sums are not written (one read of them per vault and block).
            var key = $"{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(db ?? BtcAttestStore.Db)}|{vfxHeight}|{LargeUnits}|{scUID}";
            var known = _largeAnswers ??= new Dictionary<string, (long Version, bool Large)>(StringComparer.Ordinal);
            if (known.TryGetValue(key, out var answer) && answer.Version == BtcAttestStore.PaymentSizesVersion) return answer.Large;
            if (known.Count > 10_000) known.Clear();
            var version = BtcAttestStore.PaymentSizesVersion;
            var (payments, items) = BtcAttestStore.PaymentSizeSince(scUID, vfxHeight - BtcAttestRules.RememberedPaymentBlocks, db);
            var large = payments + (items + OutputsPerUnit - 1) / OutputsPerUnit > LargeUnits;
            known[key] = (version, large);
            return large;
        }

        [ThreadStatic] private static Dictionary<string, (long Version, bool Large)>? _largeAnswers;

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

        private static int KeyRowsOf(string scUID, LiteDatabase? db) => ScriptsOf(scUID, db).Count;

        /// <summary>
        /// Whether a row's mark stands now: the vault no shorter and its backing no less than the mark allows (or not short at all: then
        /// no row has a share), the same key rows and the same given back. Then no payment written before the mark pays the row now:
        /// a row's share rises with the shortfall and falls with the backing, and the outputs that pay it are those from its amount
        /// less its share (less dust and the fee) up to what it is owed (less the fee), so a smaller share pays fewer of them.
        /// </summary>
        internal static bool MarkStands(VaultWithdrawalRow row, VaultShortfall figure, int keyRows)
        {
            if (row.MatchMark is not { Void: false } mark) return false;
            if (LargeRuleOffForTests != "keys" && keyRows != mark.KeyRows) return false;
            if (LargeRuleOffForTests != "givenBack" && ShareGivenBackSats(row) != mark.GivenBackSats) return false;
            var shortSats = ShortSatsOf(figure);
            if (shortSats == 0) return true;
            if (LargeRuleOffForTests == "shorter") return true;
            return shortSats <= mark.ShortSats && figure.BackingSats >= mark.BackingSats;
        }

        /// <summary>
        /// What reading a mark's payments since found, while no payment is written: how much was read, and whether it was too much. The
        /// payments themselves are held for the block with its other reads (KeptPaymentsCache.HoldChanged), within its limit.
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
            if (!MarkStands(row, figure.Value, KeyRowsOf(row.SmartContractUID, db)))
            {
                VoidMark(row, vfxHeight, db);
                return null;
            }
            var mark = row.MatchMark!;
            var seenFrom = vfxHeight - BtcAttestRules.RememberedPaymentBlocks;
            readKey = $"{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(db ?? BtcAttestStore.Db)}|{vfxHeight}|{seenFrom}|{mark.Height}|{row.SmartContractUID}";
            var reads = _changedReads ??= new Dictionary<string, (long, bool, long)>(StringComparer.Ordinal);
            KeptPaymentsCache.KeptSet? set = null;
            if (!reads.TryGetValue(readKey, out var known) || known.Version != KeptPaymentsCache.WritesVersion
                || !known.TooMany && (set = KeptPaymentsCache.ChangedHeld(readKey, vfxHeight)) == null)
            {
                // Read, or read again when the block let go of what it held (the same payments while none is written).
                if (reads.Count > 1_000) reads.Clear();
                var after = LargeRuleOffForTests == "sameBlock" ? mark.Height : mark.Height - 1;
                var writes = KeptPaymentsCache.WritesVersion;
                set = KeptPaymentsCache.ChangedSince(row.SmartContractUID, after, seenFrom, LargeUnits, db, out var units);
                reads[readKey] = known = (writes, set == null, units);
                if (set != null) KeptPaymentsCache.HoldChanged(readKey, vfxHeight, writes, set);
            }
            unitsRead = known.Units;
            if (known.TooMany && LargeRuleOffForTests != "tooMany") VoidMark(row, vfxHeight, db);
            return set;
        }

        /// <summary>What reading the payments written since a mark counts for the vault's share of the block's budget: as any read of payments, once a pass.</summary>
        private static void ChargeChanged(VaultWithdrawalRow row, string? readKey, long unitsRead, long vfxHeight, LiteDatabase? db)
        {
            if (readKey == null) return;
            var budgeted = MatchBudgeted(vfxHeight, db);
            if (!budgeted && !MatchCountedOutsidePass(vfxHeight, db)) return;
            if (!budgeted || (_chargedPayments ??= new HashSet<string>(StringComparer.Ordinal)).Add("changed|" + readKey))
                ChargePaymentsRead(row.SmartContractUID, (int)Math.Min(unitsRead, int.MaxValue));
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
        private static bool HeldForVaultTurn(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db)
        {
            if (LargeRuleOffForTests == "hold" || !Matchable(row, vfxHeight) || !IsLargeVault(row.SmartContractUID, vfxHeight, db)) return false;
            VaultShortfall? figure = null;
            if (ChangedForMark(row, vfxHeight, db, ref figure, out var readKey, out var unitsRead) != null) return false;
            ChargeChanged(row, readKey, unitsRead, vfxHeight, db); // read and found too many: held, so counting it holds back nothing unmatched
            return true;
        }

        /// <summary>
        /// <see cref="ClaimRememberedPayment"/> on a large vault: a row with a standing mark is matched to the payments written since it;
        /// one without is not matched (it waits for its vault's turn, <see cref="HeldForVaultTurn"/>).
        /// </summary>
        private static bool ClaimOnLargeVault(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db, ref VaultShortfall? figure, bool counted)
        {
            if (ChangedForMark(row, vfxHeight, db, ref figure, out var readKey, out var unitsRead) is not { } changed) return false;
            ChargeChanged(row, readKey, unitsRead, vfxHeight, db);
            var kept = KeptPaymentsCache.Reduced(changed, row.DestinationScriptHex!, OwnScriptsOf(row.SmartContractUID, db));
            if (counted) ChargeMatch(row.SmartContractUID, PinMatchCharge + OpenPaymentsCharge(row, kept, db));
            return ClaimRememberedPaymentIndexed(row, kept, vfxHeight, db, ref figure);
        }

        /// <summary>
        /// At a block's start (from Globals.WithdrawalMatchBudgetHeight), before the held rows are tried: the large vault whose rows have
        /// waited longest for a turn, if any has a held row without a standing mark, has its turn. Its kept payments are read once, in one
        /// pass over the store (KeptPaymentsCache.TurnSet), and every waiting row of the vault, exit parts too, is matched to them once: a
        /// row a payment pays is settled; any other is marked (<see cref="MatchMark"/>). Its rows are then tried, closed and cancelled
        /// below as any row, in this block, on their marks. A row waits from its vault's last turn, or from when it was first held.
        /// Outside the block's budget: one vault a block, a read no larger than a large vault's.
        /// </summary>
        internal static void RunLargeVaultTurn(long vfxHeight, LiteDatabase? db)
        {
            (_changedReads, _largeAnswers) = (null, null); // what a block before this one read (one rolled back included)
            if (vfxHeight < Globals.WithdrawalMatchBudgetHeight || !BtcAttestRules.PaysByDestination(vfxHeight)) return;
            string? chosen = null;
            VaultWithdrawalRow? chosenRow = null;
            var chosenSince = long.MaxValue;
            foreach (var vault in BtcAttestStore.WithdrawalsHeldByPinBudget(db).Where(w => Matchable(w, vfxHeight))
                         .GroupBy(w => w.SmartContractUID ?? "", StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                if (!IsLargeVault(vault.Key, vfxHeight, db)) continue;
                var figure = ShortfallOf(vault.Key, vfxHeight, db);
                var keyRows = KeyRowsOf(vault.Key, db);
                foreach (var row in vault)
                {
                    if (MarkStands(row, figure, keyRows)) continue;
                    var since = TurnWaitOf(row);
                    // A tie within the vault by when asked for, then by ref: the row it was chosen by is the same on every node, whatever
                    // order the store gives the rows in.
                    var first = since < chosenSince || (since == chosenSince && chosen == vault.Key
                        && (row.RequestVfxHeight < chosenRow!.RequestVfxHeight || (row.RequestVfxHeight == chosenRow.RequestVfxHeight && string.CompareOrdinal(row.Ref, chosenRow.Ref) < 0)));
                    if (first) (chosen, chosenSince, chosenRow) = (vault.Key, since, row);
                }
            }
            if (chosen == null) return;
            LargeTurnsForTests?.Add((vfxHeight, chosen));
            // The rows without a standing mark (a row whose mark stands is matched to the payments written since it anyway), exit parts
            // first, then by how long they have waited for a turn, as the vault was chosen (TurnWaitOf: a row that had a turn waits from
            // it, behind those that had none); at most LargeTurnRows of them, the row the vault was chosen by always among them. The rest
            // keep their place and are the vault's next turn's. Taken by when they were first held instead, a vault whose marks its owner
            // voided every two blocks (moving its key) had the turn in every block, its first rows taken again and again, the row that
            // chose it never, and another large vault's rows waited for its window to end.
            var standing = ShortfallOf(chosen, vfxHeight, db);
            var chosenKeys = KeyRowsOf(chosen, db);
            var most = LargeTurnRowsForTests ?? LargeTurnRows;
            var waiting = BtcAttestStore.WithdrawalsOf(chosen, VaultWithdrawalState.Waiting, db)
                .Where(w => Matchable(w, vfxHeight) && (LargeRuleOffForTests == "allRows" || !MarkStands(w, standing, chosenKeys)))
                .OrderBy(w => w.IsBridgeExit ? 0 : 1).ThenBy(w => LargeRuleOffForTests == "heldOrder" ? HeldSince(w) ?? w.MatchMark?.Since ?? w.RequestVfxHeight : TurnWaitOf(w))
                .ThenBy(w => w.RequestVfxHeight).ThenBy(w => w.Ref, StringComparer.Ordinal).ToList();
            var rows = waiting.Take(most).ToList();
            if (LargeRuleOffForTests != "chosenRow" && rows.All(w => w.Ref != chosenRow!.Ref) && waiting.FirstOrDefault(w => w.Ref == chosenRow!.Ref) is { } choosing)
                rows = rows.Take(most - 1).Append(choosing).ToList();
            var own = OwnScriptsOf(chosen, db);
            var turn = KeptPaymentsCache.TurnSet(chosen, vfxHeight - BtcAttestRules.RememberedPaymentBlocks,
                // Not an address of the vault's own: its change is the vault's (a row asking for one is never paid by it).
                rows.Select(w => w.DestinationScriptHex!).Where(d => !own.Contains(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), own, db);
            var keys = KeyRowsOf(chosen, db);
            // The vault's figures read once, and again after each settlement (it moves them): what a row is matched and marked on. Its key
            // scripts held for the whole turn while no key is written (as a settlement holds them), not read again for each row's match.
            VaultShortfall? current = null;
            var outerScripts = _settlingScripts;
            try
            {
            foreach (var row in rows)
            {
                if (row.State != VaultWithdrawalState.Waiting) continue;
                if (LargeTurnReadsAfreshForTests) current = null;
                _settlingScripts = LargeTurnReadsAfreshForTests ? null : (chosen, db, own, BtcAttestStore.ScriptsVersion);
                VaultShortfall? figure = current ??= ShortfallOf(chosen, vfxHeight, db);
                var kept = KeptPaymentsCache.TurnViews(turn, row.DestinationScriptHex!, own);
                if (ClaimRememberedPaymentIndexed(row, kept, vfxHeight, db, ref figure)) { current = null; continue; }
                var at = figure ?? ShortfallOf(chosen, vfxHeight, db);
                var (shortSats, backing) = (ShortSatsOf(at), at.BackingSats);
                var (markShort, markBacking) = (shortSats, backing);
                // Within a margin when no payment pays the row there either: the mark stands while the vault is no shorter than that.
                var margin = (shortSats + backing + MarkMarginParts - 1) / MarkMarginParts;
                var wide = new VaultShortfall(-(decimal)(shortSats + margin) / BtcAttestBalance.SatsPerBtc, Math.Max(0, backing - margin));
                if (margin > 0 && (LargeRuleOffForTests == "margin" || !AnyPays(row, kept, wide, own, vfxHeight, db)))
                    (markShort, markBacking) = (shortSats + margin, Math.Max(0, backing - margin));
                row.MatchMark = new MatchMark
                {
                    Height = vfxHeight, ShortSats = markShort, BackingSats = markBacking, KeyRows = keys, GivenBackSats = ShareGivenBackSats(row),
                    Since = HeldSince(row) ?? row.MatchMark?.Since ?? vfxHeight,
                };
                BtcAttestStore.SaveWithdrawal(row, db, reasonOnly: true);
            }
            }
            finally { _settlingScripts = outerScripts; }
        }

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
            && !MarkStands(row, ShortfallOf(row.SmartContractUID, vfxHeight, db), BtcAttestStore.ScriptRowsForVault(row.SmartContractUID, db).Count);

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
                    row.ShortfallShareSats = ShareLeftUnpaid(row, figure, outputs.LeftTheVault(payment.Outputs, own));
                    if (outputs.Paid(row, payment.Outputs, vfxHeight, db, own) != null) return true;
                }
                return false;
            }
            finally { row.ShortfallShareSats = share; }
        }
    }
}
