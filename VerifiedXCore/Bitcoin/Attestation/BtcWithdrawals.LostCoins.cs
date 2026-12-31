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
        /// withdrawal could never be paid and, being pinned, neither cancelled nor expire, so it is closed and refunded. Until
        /// then it stays pinned, whatever settled the withdrawal the coin's transaction was fixed for.
        /// Only a spend can lose a transaction, and a vault pays from its own coins: only the vaults that spent any in the report are
        /// looked at, and of their coins only the dropped ones still held. Last of the report, so that one another transaction of it paid is settled first.
        /// </summary>
        private static void CloseWhatWaitsForLostCoins(IReadOnlyList<BtcCoinEffect> effects, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.PaymentsOnOtherCoinsHeight) return;
            var dropped = BtcAttestStore.OrphanedCoinsHeld(db);
            if (dropped.Count == 0) return;
            var spending = effects.Where(e => e.IsSpend).Select(e => e.SmartContractUID).ToHashSet(StringComparer.Ordinal);
            foreach (var coin in dropped.Where(c => spending.Contains(c.SmartContractUID)))
            {
                var holders = HoldersOf(coin, db); // as those closed before it left them
                if (holders.Count == 0 || MakerOf(coin) is not { } maker || LostTo(coin.SmartContractUID, maker, db) is not { } lostTo) continue;
                CloseHoldersOfLost(coin, holders, maker, lostTo, vfxHeight, db);
            }
        }

        /// <summary>The Bitcoin transaction that makes a coin.</summary>
        private static string? MakerOf(VaultCoinRow coin) => coin.Outpoint.IndexOf(':') is > 0 and var end ? coin.Outpoint[..end] : null;

        /// <summary>
        /// The transaction because of which one of the vault's own (<paramref name="txid"/>) can never confirm: it spent a coin that one needs, or
        /// a coin that the maker of a dropped one it needs does, and so on. Null while it still can, and for a transaction the
        /// chain does not know the coins of (a deposit). A frozen coin is not taken for spent: that is claimed, not proven.
        /// </summary>
        private static string? LostTo(string vault, string txid, LiteDatabase? db)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { txid };
            var toLookAt = new Queue<string>(seen);
            while (toLookAt.TryDequeue(out var current))
                foreach (var coin in BtcAttestStore.CoinsAt(CoinsOfTransaction(vault, current, db), db).Values.OrderBy(c => c.Outpoint, StringComparer.Ordinal))
                {
                    if (coin.Status == VaultCoinStatus.Spent && coin.SpentByTxid != current) return coin.SpentByTxid;
                    if (coin.Status == VaultCoinStatus.Orphaned && MakerOf(coin) is { } maker && seen.Add(maker)) toLookAt.Enqueue(maker);
                }
            return null;
        }

        /// <summary>The vault's coins a transaction of it spends: as a withdrawal, exit part or sweep has it, or as it was kept with none that did.</summary>
        private static IEnumerable<string> CoinsOfTransaction(string vault, string txid, LiteDatabase? db) =>
            BtcAttestStore.WithdrawalsPinnedBy(vault, txid, db).SelectMany(r => r.Pins).Where(p => p.Txid == txid).SelectMany(p => p.Inputs)
                .Concat(BtcAttestStore.Payment(txid, vault, db)?.Inputs ?? new List<string>());
    }
}
