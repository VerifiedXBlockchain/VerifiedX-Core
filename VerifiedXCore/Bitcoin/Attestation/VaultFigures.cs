using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// A vault's figures kept as running totals in state, from <see cref="Globals.VaultFiguresHeight"/>. Block validation and
    /// application read them on every transfer, request and retry; worked out from rows each time, they read rows that only
    /// grow (every coin a Bitcoin block credited to any vault), so cheap transactions made every node fall behind.
    ///
    /// At the height's block start they are built from the rows once, and a marker is written; from then on every write that
    /// moves a figure moves its total by the difference, at the one place the rows are written. Reads use a total only once
    /// the marker is there, so every node switches at the same block. Totals and marker are stamped with their block's height
    /// and kept in snapshots, so a rollback across the height restores them with the rows.
    /// </summary>
    public static class VaultFigures
    {
        /// <summary>What each Bitcoin block credited to vaults, by its height; and the marker that the totals are built.</summary>
        public const string BlockCredits = "btc_block_credits";

        /// <summary>The id of the marker row in <see cref="BlockCredits"/>: no Bitcoin block is at height -1.</summary>
        private const long BuiltMarker = -1;

        public sealed class BlockCreditRow
        {
            [BsonId(false)] public long BitcoinHeight { get; set; }
            public long Sats { get; set; }
            public long LastModifiedHeight { get; set; }
        }

        private static ILiteCollection<BlockCreditRow> Credits(LiteDatabase? db) =>
            (db ?? BtcAttestStore.Db).GetCollection<BlockCreditRow>(BlockCredits);

        /// <summary>Whether the totals have been built (from <see cref="Globals.VaultFiguresHeight"/>'s block start on).</summary>
        public static bool Built(LiteDatabase? db = null) =>
            (db ?? BtcAttestStore.Db) != null && Credits(db).FindById(BuiltMarker) != null;

        /// <summary>At every block start: at the height's block, the totals are built from the rows, once.</summary>
        public static void OnBlockStart(long vfxHeight, LiteDatabase? db = null)
        {
            if (vfxHeight != Globals.VaultFiguresHeight || Built(db)) return;
            Build(db);
        }

        private static void Build(LiteDatabase? db)
        {
            var d = db ?? BtcAttestStore.Db;
            var credits = Credits(d);
            credits.DeleteAll();
            var stamp = StateWriteContext.StampHeight;
            foreach (var g in d.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().GroupBy(c => c.CreatedInHeight))
            {
                var sats = g.Sum(Credit);
                if (sats != 0) credits.Insert(new BlockCreditRow { BitcoinHeight = g.Key, Sats = sats, LastModifiedHeight = stamp });
            }
            credits.Insert(new BlockCreditRow { BitcoinHeight = BuiltMarker, LastModifiedHeight = stamp });
        }

        /// <summary>What a coin adds to its Bitcoin block's credits (<see cref="BtcDepositMaturity.BlockCreditSats"/>): its value, unless the vault made it or it was orphaned.</summary>
        private static long Credit(VaultCoinRow c) => !c.VaultMade && c.Status != VaultCoinStatus.Orphaned ? c.ValueSats : 0;

        /// <summary>Called by <see cref="BtcAttestStore.SaveCoin"/>, the one place coins are written: moves the block credits by the change.</summary>
        internal static void OnCoinSaved(VaultCoinRow coin, VaultCoinRow? previous, LiteDatabase d)
        {
            if (!Built(d)) return;
            var before = previous == null ? 0 : Credit(previous);
            var after = Credit(coin);
            if (previous != null && previous.CreatedInHeight != coin.CreatedInHeight)
            {
                AddCredit(previous.CreatedInHeight, -before, d);
                AddCredit(coin.CreatedInHeight, after, d);
            }
            else if (after != before)
                AddCredit(coin.CreatedInHeight, after - before, d);
        }

        private static void AddCredit(long bitcoinHeight, long sats, LiteDatabase d)
        {
            if (sats == 0) return;
            var credits = Credits(d);
            var row = credits.FindById(bitcoinHeight) ?? new BlockCreditRow { BitcoinHeight = bitcoinHeight };
            row.Sats += sats;
            row.LastModifiedHeight = StateWriteContext.StampHeight;
            credits.Upsert(row);
        }

        /// <summary>What the Bitcoin block at <paramref name="bitcoinHeight"/> credited to vaults, once built; null before.</summary>
        public static long? CreditSats(long bitcoinHeight, LiteDatabase? db = null) =>
            Built(db) ? Credits(db).FindById(bitcoinHeight)?.Sats ?? 0 : null;

        /// <summary>Whether a row of these totals was written by a block above <paramref name="vfxHeight"/> (BtcAttestStore.ChangedAbove).</summary>
        public static bool ChangedAbove(long vfxHeight, LiteDatabase? db = null) =>
            Credits(db).Exists(x => x.LastModifiedHeight > vfxHeight);
    }
}
