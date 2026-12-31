using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// Which spent coins wait for their turn (<see cref="VaultCoinRow.HoldersToClose"/>), for one operation, in which no place is given or
        /// taken. Any number of them may wait, and a report or a booking may ask about one withdrawal or about thousands. So a coin asked for
        /// is looked up, and with every few look-ups the next page of those that wait is read, until all are known: what is read goes by the
        /// coins asked for, and never takes much more than twice as long as reading all that wait once.
        /// </summary>
        internal sealed class WaitingCoins
        {
            internal const int Page = 512, LookUpsForAPage = 8; // so many look-ups take about as long as the page

            private static long _coinsRead;
            /// <summary>Tests only: how many coins were read, looked up or in a page.</summary>
            internal static long CoinsReadForTests => Interlocked.Read(ref _coinsRead);

            private readonly LiteDatabase? _db;
            private readonly Dictionary<string, (string Outpoint, long Place, string Txid)?> _known = new(StringComparer.Ordinal); // null: it does not wait
            private readonly Dictionary<string, string> _spentBy = new(StringComparer.Ordinal); // one text for all coins of a transaction
            private long _readTo; // the last place of the pages read
            private bool _all;
            private int _lookUps;

            public WaitingCoins(LiteDatabase? db) => _db = db;

            /// <summary>How many coins it has looked at: those that wait and those that do not.</summary>
            public int Known => _known.Count;

            /// <summary>Whether all that wait are known: most often after the first page. Then nothing more is read.</summary>
            public bool AllKnown
            {
                get
                {
                    if (!_all && _readTo == 0) ReadPage();
                    return _all;
                }
            }

            /// <summary>The coin's place and the transaction that spent it; null when it does not wait. Not asked while a read of the store is open.</summary>
            public (string Outpoint, long Place, string Txid)? At(string outpoint)
            {
                if (!AllKnown && !_known.ContainsKey(outpoint) && ++_lookUps % LookUpsForAPage == 0) ReadPage();
                if (_known.TryGetValue(outpoint, out var known) || _all) return known;
                Interlocked.Increment(ref _coinsRead);
                return _known[outpoint] = BtcAttestStore.Coin(outpoint, _db) is { HoldersToClose: not null } coin && coin.Outpoint == outpoint ? Of(coin) : null;
            }

            private void ReadPage()
            {
                var coins = BtcAttestStore.CoinsToClose(Page, _db, _readTo);
                Interlocked.Add(ref _coinsRead, coins.Count);
                foreach (var coin in coins) _known[coin.Outpoint] = Of(coin);
                _all = coins.Count < Page;
                if (!_all) _readTo = coins[^1].HoldersToClose!.Value;
            }

            private (string Outpoint, long Place, string Txid) Of(VaultCoinRow coin)
            {
                var txid = coin.SpentByTxid ?? "";
                if (!_spentBy.TryGetValue(txid, out var one)) _spentBy[txid] = one = txid;
                return (coin.Outpoint, coin.HoldersToClose!.Value, one);
            }
        }
    }
}
