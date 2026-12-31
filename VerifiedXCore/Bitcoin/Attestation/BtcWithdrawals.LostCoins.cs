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
        /// the coin's own transaction to confirm again. Once another transaction has spent a coin that one needs, the coin can never exist: the
        /// withdrawal could never be paid and, being pinned, neither cancelled nor expire, so it is closed and refunded, or held for a
        /// booking as one whose own coin was spent is (<see cref="TakenByAPaymentNeverFixed"/>): what spent the coin may be its payment. Until
        /// then it stays pinned, whatever settled the withdrawal the coin's transaction was fixed for.
        /// Only a spend can lose a transaction, in whichever vault: the transaction of one vault may have paid another. Last of the report, so
        /// that one another transaction of it paid is settled first.
        /// </summary>
        private static void CloseWhatWaitsForLostCoins(IReadOnlyList<BtcCoinEffect> effects, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.PaymentsOnOtherCoinsHeight || !effects.Any(e => e.IsSpend)) return;
            var known = new Dictionary<string, (string Txid, string Vault)?>(StringComparer.Ordinal);
            foreach (var coin in BtcAttestStore.OrphanedCoinsHeld(db))
            {
                var holders = HoldersOf(coin, db); // as those closed before it left them
                if (holders.Count > 0)
                {
                    if (MakerOf(coin) is not { } maker || LostTo(maker, known, db) is not { } lost) continue;
                    var held = holders.Where(row => row.SmartContractUID == lost.Vault
                        && TakenByAPaymentNeverFixed(row, row.Pins.Where(p => !p.Dead).ToList(), new[] { coin.Outpoint }, lost.Txid, vfxHeight, db)).ToList();
                    foreach (var row in held) HoldForBooking(row, lost.Txid, vfxHeight, db, freeInTurn: false);
                    CloseHoldersOfLost(coin, holders.Except(held).ToList(), maker, lost.Txid, vfxHeight, db);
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
        /// The transaction because of which one of a vault's (<paramref name="txid"/>) can never confirm, and the vault whose coin it spent: one that one
        /// needs, or that the maker of a dropped one it needs does, and so on. Null while it still can, and for a transaction the
        /// chain does not know the coins of (a deposit). A frozen coin is not taken for spent: that is claimed, not proven.
        /// </summary>
        /// <param name="known">What was found of other transactions, with no report between.</param>
        private static (string Txid, string Vault)? LostTo(string txid, Dictionary<string, (string Txid, string Vault)?> known, LiteDatabase? db)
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
                    if (coin.Status == VaultCoinStatus.Spent && coin.SpentByTxid is { } by && by != current) return known[txid] = (by, coin.SmartContractUID);
                    if (coin.Status == VaultCoinStatus.Orphaned && MakerOf(coin) is { } maker && seen.Add(maker)) toLookAt.Enqueue(maker);
                }
            }
            foreach (var stands in seen) known[stands] = null;
            return null;
        }
    }
}
