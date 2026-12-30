using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        // ── Withdrawals closed in turns (from Globals.WithdrawalWorkInTurnsHeight) ────────────────────────────────────────────
        //
        // One Bitcoin transaction can spend coins held for thousands of withdrawals and exit parts, and each of them that it did not pay is
        // closed: its other coins freed, its requester refunded or its part fixed again. All closed by the block of the report, they took it
        // longer than a block lasts. From the height a block does a share of that work (CloseTurnUnits). A report closes those of its own spends
        // within it, in the order of the spends; the coins it does not get to are given places behind those already waiting
        // (VaultCoinRow.HoldersToClose), and each block's start closes what holds the coins of the first places.
        //
        // What a transaction pays is never left for later: every withdrawal it settles is settled in the report's own block. So a transaction
        // that spends several coins answers one withdrawal once, whichever of its coins is looked at (ReportCloses): one that has the
        // very same transaction still holds the next coin when that one is reached, and was paid nothing.
        //
        // Nor, as far as a block has room (MostHeldAtOnce), is which withdrawals are held for the booking of a payment (HoldForBooking): what the
        // vault's others are short of goes by it. Those are held in the report's own block, one row each, and only their other coins are freed in
        // turns. The one a payment pays itself is always held in it. The rest are held at their turn, and until then a later payment that pays
        // one settles it, as it does one that is held.
        //
        // Until its turn a withdrawal stays pinned on a coin that is spent. It cannot be raised, released, cancelled, taken from through that
        // coin nor signed (each needs the coin held), and a Bitcoin rewind that brings the coin back takes the coin's place away: the
        // withdrawal holds it again. A payment of another's settles it no more than it would once closed (IsAsClosed): it may have been signed for
        // an equal withdrawal, which its key holders then sign nothing else for.

        /// <summary>
        /// The most work a block does closing withdrawals whose coins another transaction spent, at its start and in its reports together, in units
        /// of the block's budget (half of <see cref="PinCoinReadBudget"/>): <see cref="PinTryCharge"/> for each withdrawal looked at, and one for
        /// every <see cref="PinCoinsPerLook"/> coins its transactions name, and what closing it counts (<see cref="CountClosing"/>). A block's
        /// start always closes one.
        /// </summary>
        public const int CloseTurnUnits = PinCoinReadBudget / 2;
        /// <summary>How many coins the transactions of a withdrawal name for one unit more, each time it is looked at: it is read whole.</summary>
        public const int PinCoinsPerLook = 4;
        /// <summary>Tests only: another size than <see cref="CloseTurnUnits"/>.</summary>
        internal static long? CloseTurnUnitsForTests;
        /// <summary>Tests only: what the last block that closed any in turns counted.</summary>
        internal static long CloseUnitsForTests;

        /// <summary>
        /// The most withdrawals a block's reports hold for a booking at once, besides those the payments themselves pay (one each at most). A payment
        /// that a chain left behind had signed takes the coins of a few; only the key holders of a vault can take those of thousands. And the
        /// most whose wait they lengthen, held already, besides one for each payment (<see cref="HoldOnFor"/>).
        /// </summary>
        public const int MostHeldAtOnce = 200;
        /// <summary>Tests only: another number than <see cref="MostHeldAtOnce"/>.</summary>
        internal static int? MostHeldAtOnceForTests;

        /// <summary>More coins than a block's reports can spend: the places given at one block all come before those given at the next.</summary>
        private const long PlacesPerBlock = 1_000_000;

        /// <summary>What closings counted on this thread, those that follow from one with it: read before and after one.</summary>
        [ThreadStatic] private static long _closingWork;

        /// <summary>Counts a withdrawal closed, or the coins of one held freed: as a fix does, the coins of its transactions with it.</summary>
        private static void CountClosing(VaultWithdrawalRow row) =>
            _closingWork += PinFixCharge + PinCoinWriteCharge * row.Pins.SelectMany(p => p.Inputs).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        /// <summary>What a report's spends leave to close, and which of its transactions have answered a withdrawal or were asked whether they pay one.</summary>
        private sealed class ReportCloses
        {
            private readonly LiteDatabase? _db;
            public ReportCloses(LiteDatabase? db) => _db = db;

            /// <summary>The spent coins still held for withdrawals their transaction did not pay, in the order of the spends.</summary>
            public readonly List<string> Coins = new();
            // With the place each has and the transaction that spent it, those left behind all that waited when the report began.
            private readonly Dictionary<string, (long Place, string Txid)> _left = new(StringComparer.Ordinal);
            private Dictionary<string, (long Place, string Txid)>? _fromBefore; // no place is given or taken before the report's spends are through
            private readonly HashSet<string> _paidByItself = new(StringComparer.Ordinal);
            private int _heldAtOnce;
            private readonly HashSet<string> _answered = new(StringComparer.Ordinal);
            private readonly HashSet<(string Ref, string Txid)> _asked = new();

            /// <summary>The transaction settled a withdrawal of the vault, or showed one released: it answers no other.</summary>
            public void Answered(string vault, string txid) => _answered.Add(SpendKey(vault, txid));

            public bool HasAnswered(string vault, string txid) => _answered.Contains(SpendKey(vault, txid));

            public void Leave(VaultCoinRow coin)
            {
                if (_left.TryAdd(coin.Outpoint, (long.MaxValue / 2 + Coins.Count, coin.SpentByTxid ?? ""))) Coins.Add(coin.Outpoint);
            }

            /// <summary>
            /// Whether a withdrawal is held for the booking of the transaction in this very block: while there is room, and whatever the room the first
            /// that it pays itself (<paramref name="paysIt"/>). Any other is held at its turn (<see cref="CloseHoldersOf"/>).
            /// </summary>
            public bool HoldsAtOnce(string vault, string txid, Func<bool> paysIt)
            {
                ref var held = ref _heldAtOnce;
                if (_pinBudget != null) held = ref _pinBudget.HeldAtOnce;
                if (held < (MostHeldAtOnceForTests ?? MostHeldAtOnce))
                {
                    held++;
                    return true;
                }
                return !_paidByItself.Contains(SpendKey(vault, txid)) && paysIt() && _paidByItself.Add(SpendKey(vault, txid));
            }

            private int _heldOn;

            /// <summary>For how many withdrawals held already the next payment may lengthen the wait: one always.</summary>
            public int RoomToHoldOn => Math.Max(1, (MostHeldAtOnceForTests ?? MostHeldAtOnce) - (_pinBudget?.HeldOn ?? _heldOn));

            /// <summary>A payment lengthened the wait of so many.</summary>
            public void HeldOn(int rows)
            {
                if (_pinBudget != null) _pinBudget.HeldOn += rows;
                else _heldOn += rows;
            }

            private HashSet<string>? _ofSeveralVaults;

            /// <summary>
            /// Whether a transaction of the report spends coins of more than one vault. It is no withdrawal's payment, whatever it pays: each is paid from its own
            /// vault's coins alone (<see cref="BtcCanonicalWithdrawal"/>). Taken for one, a single output settled a withdrawal in each of the vaults, and all of the
            /// transaction was written with each, or kept for each.
            /// </summary>
            public bool IsOfSeveralVaults(string txid, IReadOnlyList<BtcCoinEffect> effects) =>
                (_ofSeveralVaults ??= effects.Where(e => e.IsSpend).GroupBy(e => e.Txid, StringComparer.Ordinal)
                    .Where(t => t.Any(e => e.SmartContractUID != t.First().SmartContractUID)).Select(t => t.Key).ToHashSet(StringComparer.Ordinal)).Contains(txid);

            /// <summary>
            /// The transactions of a fixed row that can still confirm: not dead, and needing no spent coin that waits for its turn, but for those
            /// <paramref name="spending"/>, the coins the transaction being looked at spends.
            /// </summary>
            public List<VaultPin> CanConfirm(VaultWithdrawalRow row, IReadOnlyCollection<string>? spending = null)
            {
                return row.Pins.Where(p => !p.Dead && !p.Inputs.Any(o => Waits(o) != null && spending?.Contains(o) != true)).ToList();
            }

            /// <summary>The place of a spent coin that waits for its turn, and the transaction that spent it; null for any other coin.</summary>
            public (long Place, string Txid)? Waits(string outpoint)
            {
                _fromBefore ??= BtcAttestStore.LastPlaceToClose(_db) == null ? new(StringComparer.Ordinal)
                    : BtcAttestStore.CoinsToClose(int.MaxValue, _db).ToDictionary(c => c.Outpoint, c => (c.HoldersToClose!.Value, c.SpentByTxid ?? ""), StringComparer.Ordinal);
                return _left.TryGetValue(outpoint, out var left) || _fromBefore.TryGetValue(outpoint, out left) ? left : null;
            }

            private readonly Dictionary<string, HashSet<string>> _spends = new(StringComparer.Ordinal);

            /// <summary>The coins of the vault the transaction spends (<see cref="ReportSpendsOf"/>), to look one up in.</summary>
            public HashSet<string> Spends(string vault, string txid, IReadOnlyList<BtcCoinEffect> effects) =>
                _spends.TryGetValue(SpendKey(vault, txid), out var coins) ? coins
                : _spends[SpendKey(vault, txid)] = ReportSpendsOf(txid, vault, effects).Inputs.ToHashSet(StringComparer.Ordinal);

            // Past this many holders read one by one the vault's fixed rows are read together, once (ReportOpenRows.Fixed).
            private const int MostReadAlone = 200;
            private int _readAlone = ReportOpenRows.FixedReadTogetherForTests ? MostReadAlone : 0;
            private readonly HashSet<VaultWithdrawalRow> _shared = new(ReferenceEqualityComparer.Instance);

            private VaultWithdrawalRow? Holder(string reference, VaultCoinRow coin)
            {
                if (KnownToHold(reference, coin.Outpoint, _db) == false) return null;
                if (_readAlone >= MostReadAlone && ReportOpenRowsOf(coin.SmartContractUID, _db).Fixed(reference) is { } row)
                {
                    if (!row.Pins.Any(p => !p.Dead && p.Inputs.Contains(coin.Outpoint))) return null;
                    _shared.Add(row);
                    return row;
                }
                _readAlone++;
                return HolderAt(reference, coin.Outpoint, _db);
            }

            /// <summary>A holder that is about to be changed, in a copy of its own.</summary>
            public VaultWithdrawalRow ToChange(VaultWithdrawalRow holder) =>
                _shared.Contains(holder) ? BtcAttestStore.Withdrawal(holder.Ref, _db) ?? throw new System.IO.IOException($"Withdrawal {holder.Ref} is gone from the store.") : holder;

            /// <summary>
            /// The holders of the coin that the transaction spending it may pay, or may be held for its booking: once it has <paramref name="answered"/>
            /// one, only when the chain never fixed it, and not one it was compared with at an earlier of its coins (it goes by all it
            /// spends, so the answer is the same). The coin is left for its turn when any of the others holds it. Each is read when it is reached, as
            /// the one before left it, and changed through <see cref="ToChange"/> only.
            /// </summary>
            public IEnumerable<VaultWithdrawalRow> HoldersToAsk(VaultCoinRow coin, string txid, bool answered, string? except, long vfxHeight)
            {
                var paysNone = answered && (vfxHeight < Globals.SignedPaymentSettlesHeight || !NeverFixed(coin.SmartContractUID, txid, _db));
                foreach (var reference in RefsOn(coin))
                {
                    if (reference == except) continue;
                    if (paysNone || _asked.Contains((reference, txid)))
                    {
                        if (!_left.ContainsKey(coin.Outpoint) && Holder(reference, coin) != null) Leave(coin);
                    }
                    else if (Holder(reference, coin) is { } row)
                    {
                        _asked.Add((reference, txid));
                        yield return row;
                    }
                }
            }
        }

        /// <summary>The closings of the report being applied; null outside one, and below the height.</summary>
        [ThreadStatic] private static ReportCloses? _reportCloses;

        /// <summary>
        /// Whether a withdrawal is only still to be closed: each of its transactions needs a spent coin that waits for its turn, and none of those turns
        /// will hold it for a booking (<see cref="CloseHoldersOf"/>). For another's payment it is closed already. One that will be held is as
        /// open to it as one that is. So is an exit part: closed, it is open again, to be paid by any payment that pays it.
        /// </summary>
        private static bool IsAsClosed(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db)
        {
            if (!MayBeAsClosed(row, vfxHeight)) return false;
            Func<string, (long Place, string Txid)?> waits;
            if (_reportCloses is { } closes) waits = closes.Waits;
            else
            {
                var coins = BtcAttestStore.CoinsAt(row.LiveCoins(), db).Values.Where(c => c.HoldersToClose != null).ToDictionary(c => c.Outpoint, StringComparer.Ordinal);
                waits = o => coins.TryGetValue(o, out var coin) ? (coin.HoldersToClose!.Value, coin.SpentByTxid ?? "") : null;
            }
            return AllWait(row.Pins.Where(p => !p.Dead).Select(p => p.Inputs).ToList(), waits, txid => MayAwaitABooking(row, txid, vfxHeight, db));
        }

        /// <summary>
        /// <see cref="IsAsClosed"/> of a row by the coins of each of its <paramref name="live"/> transactions, of which those that do not wait may be left out:
        /// <paramref name="waits"/> gives a coin's place and the transaction that spent it, null for one that does not wait.
        /// </summary>
        private static bool AllWait(List<List<string>> live, Func<string, (long Place, string Txid)?> waits, Func<string, bool> mayAwaitABookingOf)
        {
            if (live.Any(coins => coins.All(o => waits(o) == null))) return false;
            var waiting = live.SelectMany(coins => coins).Distinct(StringComparer.Ordinal).Select(o => (Outpoint: o, Waits: waits(o))).Where(c => c.Waits != null)
                .ToDictionary(c => c.Outpoint, c => c.Waits!.Value, StringComparer.Ordinal);
            foreach (var (outpoint, (_, txid)) in waiting.OrderBy(c => c.Value.Place))
            {
                if (live.Count == 0) return true;
                if (!live.Any(coins => coins.Contains(outpoint))) continue;
                if (live.All(coins => coins.Any(o => waiting.TryGetValue(o, out var by) && by.Txid == txid)) && mayAwaitABookingOf(txid)) return false;
                live.RemoveAll(coins => coins.Contains(outpoint));
            }
            return live.Count == 0;
        }

        private static bool MayBeAsClosed(VaultWithdrawalRow row, long vfxHeight) =>
            vfxHeight >= Globals.WithdrawalWorkInTurnsHeight && row.State == VaultWithdrawalState.Pinned && !row.IsBridgeExit && !row.IsSweep;

        /// <summary>After a report's spends: what holds these coins is closed, as far as the block's share goes; the other coins are given places.</summary>
        private static void CloseHoldersAfterReport(List<string> outpoints, long vfxHeight, LiteDatabase? db)
        {
            if (outpoints.Count == 0) return;
            var last = BtcAttestStore.LastPlaceToClose(db);
            var done = 0;
            if (last == null) // none waits from before: these are the first
            {
                var units = _pinBudget?.CloseTurnsUsed ?? 0;
                while (done < outpoints.Count
                    && (BtcAttestStore.Coin(outpoints[done], db) is not { } coin || CloseHoldersOf(coin, ref units, vfxHeight, db)))
                    done++;
                NoteCloseUnits(units);
            }
            if (done < outpoints.Count)
                BtcAttestStore.SavePlacesToClose(outpoints.Skip(done).ToList(), Math.Max((last ?? 0) + 1, vfxHeight * PlacesPerBlock), db);
        }

        /// <summary>
        /// At a block's start: the withdrawals that still hold spent coins are closed, the coins in the order of their places, within the block's
        /// share. What their other coins can pay for is tried by the stored retry pass, started here when none is running.
        /// </summary>
        private static void CloseHoldersInTurns(long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.WithdrawalWorkInTurnsHeight) return;
            const int page = 32;
            using var rowReads = RowReadsOnce(db); // a row once until it is saved, not again for each of its coins
            var units = _pinBudget?.CloseTurnsUsed ?? 0;
            var before = _closingWork;
            while (true)
            {
                var coins = BtcAttestStore.CoinsToClose(page, db); // read before anything is written
                var done = new List<string>();
                foreach (var coin in coins)
                {
                    if (!CloseHoldersOf(coin, ref units, vfxHeight, db)) break;
                    done.Add(coin.Outpoint);
                    units += PinCoinWriteCharge;
                }
                if (done.Count > 0) BtcAttestStore.SavePlacesToClose(done, null, db);
                if (done.Count < page) break;
            }
            NoteCloseUnits(units);
            if (_closingWork == before || BtcAttestStore.GetMeta(db) is not { RetryPassAfter: null } meta) return;
            meta.RetryPassAfter = RetryPassStart;
            BtcAttestStore.SaveMeta(meta, db);
        }

        private static void NoteCloseUnits(long units)
        {
            if (_pinBudget != null) _pinBudget.CloseTurnsUsed = units;
            CloseUnitsForTests = units;
        }

        /// <summary>
        /// Closes the withdrawals that hold a coin another transaction spent, in the order recorded on it: each of their transactions that needs
        /// the coin is dead, and one with none left is closed, or held for the booking of a payment the chain never fixed. One held for it already
        /// has its other coins freed. False when the block's share is used up first: those closed no longer hold the coin, and the others
        /// are found on it again. Looking past those never uses it up alone: a coin that is begun has at least one closed, so every block's
        /// start gets further.
        /// </summary>
        private static bool CloseHoldersOf(VaultCoinRow coin, ref long units, long vfxHeight, LiteDatabase? db)
        {
            var most = CloseTurnUnitsForTests ?? CloseTurnUnits;
            if (units >= most) return false;
            var any = false;
            foreach (var reference in RefsOn(coin))
            {
                var used = units >= most;
                var row = BtcAttestStore.Withdrawal(reference, db);
                units += PinTryCharge + (row?.Pins.Sum(p => p.Inputs.Count) ?? 0) / PinCoinsPerLook;
                if (row is { State: VaultWithdrawalState.Held, CoinsToFree: true } && row.HeldForTxid == coin.SpentByTxid)
                {
                    if (used && any) return false;
                    any = true;
                    var freed = _closingWork;
                    FreeCoinsOfHeld(row, db);
                    units += _closingWork - freed;
                    continue;
                }
                var needIt = row?.Pins.Where(p => !p.Dead && p.Inputs.Contains(coin.Outpoint)).ToList();
                if (row == null || needIt!.Count == 0) continue;
                if (row.State != VaultWithdrawalState.Pinned && (row.State != VaultWithdrawalState.Settled || row.SettledTxid == coin.SpentByTxid)) continue;
                if (used && any) return false;
                any = true;
                if (row.State != VaultWithdrawalState.Pinned)
                {
                    // Settled meanwhile by one on its other coins. Should a rewind reopen it, what needed this coin must not count as able to confirm.
                    foreach (var pin in needIt) pin.Dead = true;
                    BtcAttestStore.SaveWithdrawal(row, db);
                    units += PinCoinWriteCharge;
                    continue;
                }
                if (TakenByAPaymentNeverFixed(row, coin, vfxHeight, db))
                {
                    var held = _closingWork;
                    HoldForBooking(row, coin.SpentByTxid!, vfxHeight, db, freeInTurn: false);
                    units += _closingWork - held;
                    continue;
                }
                foreach (var pin in needIt) pin.Dead = true;
                if (row.Pins.All(p => p.Dead))
                {
                    var closed = _closingWork;
                    Close(row, VaultWithdrawalState.Void, vfxHeight, db, $"its coin {coin.Outpoint} was spent by another Bitcoin transaction ({coin.SpentByTxid})");
                    units += _closingWork - closed;
                }
                else
                {
                    BtcAttestStore.SaveWithdrawal(row, db);
                    units += PinCoinWriteCharge;
                }
            }
            return true;
        }

        /// <summary>The same (<see cref="TakenByAPaymentNeverFixed(VaultWithdrawalRow, IReadOnlyCollection{VaultPin}, IReadOnlyCollection{string}, string, long, LiteDatabase?)"/>) at its turn: what the payment spent is read from the coins.</summary>
        private static bool TakenByAPaymentNeverFixed(VaultWithdrawalRow row, VaultCoinRow coin, long vfxHeight, LiteDatabase? db)
        {
            if (coin.SpentByTxid is not { } txid || !MayAwaitABooking(row, txid, vfxHeight, db)) return false;
            var live = row.Pins.Where(p => !p.Dead).ToList();
            if (live.All(p => p.Inputs.Contains(coin.Outpoint))) return true;
            var coins = BtcAttestStore.CoinsAt(live.SelectMany(p => p.Inputs), db);
            return live.All(p => p.Inputs.Any(o => coins.GetValueOrDefault(o) is { Status: VaultCoinStatus.Spent } spent && spent.SpentByTxid == txid));
        }

        /// <summary>Frees the coins of a withdrawal held for a booking (<see cref="HoldForBooking"/>) that the payment did not spend.</summary>
        private static void FreeCoinsOfHeld(VaultWithdrawalRow row, LiteDatabase? db)
        {
            CountClosing(row);
            row.CoinsToFree = null;
            BtcAttestStore.SaveWithdrawal(row, db);
            ReleasePinnedCoins(row, db);
        }
    }
}
