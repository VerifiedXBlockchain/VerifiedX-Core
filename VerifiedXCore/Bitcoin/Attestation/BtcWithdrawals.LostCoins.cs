using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// After a report's spends, from Globals.PaymentsOnOtherCoinsHeight: a withdrawal fixed on a coin that a Bitcoin rewind dropped waits for
        /// the coin's own transaction to confirm again. Once another transaction has spent a coin that one needs, the coin cannot exist: the
        /// withdrawal could not be paid and, being pinned, neither cancelled nor expire. It is held as one taken by a payment never fixed is
        /// (<see cref="HoldForBooking"/>), and refunded when that wait ends: what spent the coin may be its payment, and a rewind that drops it
        /// lets the withdrawal's own transaction confirm again (<see cref="ReopenHeld"/>), which refunded by then was paid as well. An exit's part waits as any
        /// voided one does. Until then it stays pinned, whatever settled the withdrawal the coin's transaction was fixed for.
        /// Only a spend can lose a transaction, in whichever vault: the transaction of one vault may have paid another. Last of the report, so
        /// that one another transaction of it paid is settled first.
        /// </summary>
        private static void CloseWhatWaitsForLostCoins(IReadOnlyList<BtcCoinEffect> effects, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.PaymentsOnOtherCoinsHeight || !effects.Any(e => e.IsSpend)) return;
            var known = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var coin in BtcAttestStore.OrphanedCoinsHeld(db))
            {
                var holders = HoldersOf(coin, db); // as those closed before it left them
                if (holders.Count > 0)
                {
                    if (MakerOf(coin) is not { } maker || LostTo(maker, known, db) is not { } lost) continue;
                    var held = holders.Where(row => vfxHeight >= Globals.SignedPaymentSettlesHeight && !row.IsBridgeExit && !row.IsSweep
                        && row.Pins.All(p => p.Dead || p.Inputs.Contains(coin.Outpoint))).ToList();
                    foreach (var row in held)
                        HoldForBooking(row, lost, vfxHeight, db, freeInTurn: false, $"its coin {coin.Outpoint} was to come of Bitcoin transaction {maker}, which lost to {lost}");
                    CloseHoldersOfLost(coin, holders.Except(held).ToList(), maker, lost, vfxHeight, db);
                }
                // Nobody waits for it now: it is not looked at again.
                var next = Copy(coin);
                SetHolders(next, db);
                BtcAttestStore.SaveCoin(next, coin, db);
            }
        }

        /// <summary>Whether a Bitcoin transaction of a vault can never confirm, as another has spent a coin it needs.</summary>
        internal static bool CanNeverConfirm(string txid) => LostTo(txid, new(StringComparer.Ordinal), null) != null;

        /// <summary>The Bitcoin transaction that makes a coin.</summary>
        private static string? MakerOf(VaultCoinRow coin) => coin.Outpoint.IndexOf(':') is > 0 and var end ? coin.Outpoint[..end] : null;

        /// <summary>
        /// The transaction because of which one of a vault's (<paramref name="txid"/>) can never confirm: it spent a coin that one
        /// needs, or that the maker of a dropped one it needs does, and so on. Null while it still can, and for a transaction the
        /// chain does not know the coins of (a deposit). A frozen coin is not taken for spent: that is claimed, not proven.
        /// </summary>
        /// <param name="known">What was found of other transactions, with no report between.</param>
        private static string? LostTo(string txid, Dictionary<string, string?> known, LiteDatabase? db)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { txid };
            var toLookAt = new Queue<string>(seen);
            while (toLookAt.TryDequeue(out var current))
            {
                if (known.TryGetValue(current, out var before))
                {
                    if (before != null) return known[txid] = before;
                    continue;
                }
                foreach (var coin in BtcAttestStore.CoinsAt(BtcAttestStore.InputsOf(current, db), db).Values.OrderBy(c => c.Outpoint, StringComparer.Ordinal))
                {
                    if (coin.Status == VaultCoinStatus.Spent && coin.SpentByTxid is { } by && by != current) return known[txid] = by;
                    if (coin.Status == VaultCoinStatus.Orphaned && MakerOf(coin) is { } maker && seen.Add(maker)) toLookAt.Enqueue(maker);
                }
            }
            foreach (var stands in seen) known[stands] = null;
            return null;
        }

        /// <summary>
        /// Before a Bitcoin rewind writes anything: the parts of bridge exits voided by a spend it may drop and not fixed again since, each with its
        /// transactions that are lost now (<see cref="ReviveLostExitParts"/>).
        /// </summary>
        private static List<(string Part, HashSet<string> Lost)> ExitPartsLostAbove(long bitcoinHeight, long vfxHeight, LiteDatabase? db)
        {
            var known = new Dictionary<string, string?>(StringComparer.Ordinal);
            return vfxHeight < Globals.PaymentsOnOtherCoinsHeight ? new()
                : BtcAttestStore.WaitingExitPartsBefore(long.MaxValue, db).Where(p => p.ReopenedAtBitcoinHeight > bitcoinHeight).OrderBy(p => p.Ref, StringComparer.Ordinal)
                    .Select(p => (p.Ref, p.Pins.Where(t => t.Dead && !t.IsRelease && LostTo(t.Txid, known, db) != null).Select(t => t.Txid).ToHashSet(StringComparer.Ordinal))).ToList();
        }

        /// <summary>
        /// Once the rewind has written its coins: a part one of whose lost transactions can confirm again is paid by it, as one whose own coins the rewind
        /// gives back is (<see cref="ReviveVoidedExitParts"/>). What was spent may be a coin the maker of its own needs, in another vault, or one the rewind drops with its spend: the
        /// part is not found through the coins given back.
        /// </summary>
        private static void ReviveLostExitParts(List<(string Part, HashSet<string> Lost)> parts, long bitcoinHeight, LiteDatabase? db)
        {
            var known = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (reference, lost) in parts)
            {
                if (BtcAttestStore.Withdrawal(reference, db) is not { State: VaultWithdrawalState.Waiting } part) continue; // its transaction is its payment again already
                var back = part.Pins.Where(p => lost.Contains(p.Txid) && LostTo(p.Txid, known, db) == null).ToList();
                if (back.Count == 0) continue;
                // Not one on other coins than the newest: both could pay it.
                var revived = back.Where(p => p.Inputs.Intersect(back[^1].Inputs, StringComparer.Ordinal).Any()).ToList();
                PaidByThemAgain(part, revived, bitcoinHeight, db);
                foreach (var coin in BtcAttestStore.CoinsAt(revived.SelectMany(p => p.Inputs), db).Values.OrderBy(c => c.Outpoint, StringComparer.Ordinal))
                    HoldAgain(coin, part.Ref, db);
            }
        }
    }
}
