using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// What a block has read to tell how long coins wait before a payment may spend them, kept for all of the block's searches. A coin
        /// a vault made waits for every coin its transaction spent (<see cref="BtcDepositMaturity.Reading"/>), and each coin a search
        /// looked at read all of those again, for each request and after each fix: requests on a vault whose coins were all made by one
        /// payment of many coins, or by many payments one after another, cost every node the two multiplied.
        /// </summary>
        private sealed class CoinWaits
        {
            private long _version;
            private BtcDepositMaturity.Reading? _reading;
            // By what the searches of this block asked for, never by what this node still held: read again, a vault is not counted again.
            private readonly HashSet<string> _counted = new(StringComparer.Ordinal);
            /// <summary>What the searches have read for the first time in this block: one for each vault, and one for each coin read that it spent.</summary>
            public long Units { get; private set; }

            public BtcDepositMaturity.Reading Reading(LiteDatabase? db)
            {
                var version = BtcAttestStore.CoinsVersion;
                if (_reading == null || _version != version)
                    (_reading, _version) = (new BtcDepositMaturity.Reading(db, (vault, coins) => { if (_counted.Add(vault)) Units += 1 + coins; }), version);
                return _reading;
            }

            /// <summary>Tests only: what is held is let go, as a write to a coin does.</summary>
            public void DropForTests() => _reading = null;
        }

        /// <summary>
        /// Runs a search of a vault's coins with what tells how long each waits: the block's own while a block is applied, otherwise one
        /// for this search. From Globals.CoinWaitsCountedHeight what a pass of the block reads so counts for the block's budget, once a
        /// block for each vault. A vault whose coins take more than is left delays the others by blocks and never for good: as with
        /// its kept payments (<see cref="ChargePaymentsRead"/>), what one new request reads beyond half of the budget does not come
        /// off the others' half, and one of a vault with held rows comes off the half for the rows of earlier blocks.
        /// </summary>
        internal static T ReadingHowLongCoinsWait<T>(string scUID, LiteDatabase? db, Func<BtcDepositMaturity.Reading, T> search)
        {
            if (_pinBudget is not { } budget || !ReferenceEquals(budget.Db, db)) return search(new BtcDepositMaturity.Reading(db));
            // Apart from what is counted: a request would otherwise find read, and not count, what a sweep of the same block has read.
            if (_retryReads == null) return search((budget.CoinWaitsUncounted ??= new CoinWaits()).Reading(db));
            var waits = budget.CoinWaits ??= new CoinWaits();
            var before = waits.Units;
            var found = search(waits.Reading(db));
            ChargeCoinWaits(budget, scUID, waits.Units - before);
            return found;
        }

        private static void ChargeCoinWaits(PinBudget budget, string scUID, long units)
        {
            if (units == 0 || budget.Height < Globals.CoinWaitsCountedHeight) return;
            if (_chargingCloses) { budget.Closes.Count(scUID, units); return; }
            budget.Used += units;
            budget.UsedOnceABlock += units;
            if (budget.InRetry) return; // its whole try is counted for the block's start
            if (IsHeldVault(scUID)) budget.StartWork += units;
            else NoteNewRead(budget, units);
        }

        /// <summary>
        /// A read of a new request, for the half of the budget that stays the other vaults' (PinRoom). From Globals.CoinWaitsCountedHeight all
        /// that one try reads counts as one: a request looks for coins twice, and the first of its vault reads what that has spent as well.
        /// </summary>
        private static void NoteNewRead(PinBudget budget, long units)
        {
            if (budget.TryReads is { } earlier && budget.Height >= Globals.CoinWaitsCountedHeight) budget.TryReads = units += earlier;
            budget.LargestNewRead = Math.Max(budget.LargestNewRead, units);
        }

        /// <summary>Tests only: what the last block's searches read to tell how long coins wait (<see cref="CoinWaits"/>).</summary>
        internal static long CoinWaitsReadForTests => (_pinBudget ?? _blockPins)?.CoinWaits?.Units ?? 0;
    }
}
