using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// A vault's figures kept as running totals in state, from <see cref="Globals.VaultFiguresHeight"/>. Block validation and
    /// application read them on every transfer, request and retry; worked out from rows each time, they read rows that only
    /// grow (every coin a Bitcoin block credited to any vault), so cheap transactions made every node fall behind.
    ///
    /// At the first block start at or after the height they are built from the rows once, and a marker is written; from then
    /// on every write that moves a figure moves its total by the difference, at the one place the rows are written. Reads use
    /// a total only once the marker is there. A total answers exactly what the rows answer, so a node that builds at a later
    /// block (it was upgraded after the height, or restored a slot an older release made) judges every block as one that
    /// built at the height: only how much it reads differs. For the same reason the totals sit in tables of their own, none
    /// of them in what a checkpoint commits (StateSnapshotService.CommittedTags). They are stamped with their block's height
    /// and kept in snapshots, so a rollback across the build restores them with the rows.
    /// </summary>
    public static class VaultFigures
    {
        /// <summary>What each Bitcoin block credited to vaults, by its height; and the marker that the totals are built.</summary>
        public const string BlockCredits = "btc_block_credits";

        /// <summary>The id of the marker row in <see cref="BlockCredits"/>: no Bitcoin block is at height -1.</summary>
        private const long BuiltMarker = -1;

        /// <summary>A watched vault's completed withdrawals, in all, by vault UID.</summary>
        public const string Completed = "btc_vault_completed";

        public sealed class CompletedRow
        {
            [BsonId] public string SmartContractUID { get; set; } = "";
            public decimal Btc { get; set; }
            public long LastModifiedHeight { get; set; }
        }

        private static ILiteCollection<CompletedRow> CompletedRows(LiteDatabase? db) =>
            (db ?? BtcAttestStore.Db).GetCollection<CompletedRow>(Completed);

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

        /// <summary>At every block start: from the height on, the totals are built from the rows if they are not yet, once.</summary>
        public static void OnBlockStart(long vfxHeight, LiteDatabase? db = null)
        {
            if (vfxHeight >= Globals.SweepRateRingHeight && SweepRateRing(db) == null) BuildSweepRates(db);
            if (vfxHeight < Globals.VaultFiguresHeight || Built(db)) return;
            Build(db);
        }

        // ── The sweep rate's samples (Globals.SweepRateRingHeight) ───────────────────────────────────────────────

        /// <summary>The last paid withdrawals' fee rates, one row: what a new sweep's rate is read from (BtcWithdrawals.SweepRateAt).</summary>
        public const string SweepRates = "btc_sweep_rates";

        /// <summary>Paid withdrawals the ring keeps, the newest.</summary>
        public const int SweepRateRingSize = 64;

        public sealed class SweepRateSample
        {
            public long Rate { get; set; }
            /// <summary>The withdrawal's amount, in sats: a sample counts by what was paid, so splitting one over many addresses gains nothing.</summary>
            public long Weight { get; set; }
        }

        public sealed class SweepRateRow
        {
            [BsonId(false)] public int Id { get; set; } = 1;
            public List<SweepRateSample> Samples { get; set; } = new();
            public long LastModifiedHeight { get; set; }
        }

        private static ILiteCollection<SweepRateRow> SweepRateRows(LiteDatabase? db) =>
            (db ?? BtcAttestStore.Db).GetCollection<SweepRateRow>(SweepRates);

        /// <summary>The ring, once built (from Globals.SweepRateRingHeight's block start on); null before.</summary>
        public static SweepRateRow? SweepRateRing(LiteDatabase? db = null) =>
            (db ?? BtcAttestStore.Db) == null ? null : SweepRateRows(db).FindById(1);

        /// <summary>The rate a paid withdrawal's transaction paid: its settling transaction's, else the rate it asked for.</summary>
        internal static long PaidRate(VaultWithdrawalRow w) =>
            w.Pins.FirstOrDefault(p => p.Txid == w.SettledTxid)?.FeeRate is > 0 and var r ? r : w.FeeRate;

        /// <summary>Built once from the paid withdrawals' rows (the newest <see cref="SweepRateRingSize"/>), at the height's block start.</summary>
        private static void BuildSweepRates(LiteDatabase? db)
        {
            var paid = (db ?? BtcAttestStore.Db).GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Find(x => x.State == VaultWithdrawalState.Settled)
                .Where(w => w.State == VaultWithdrawalState.Settled && !w.IsSweep && !w.IsBridgeExit)
                .OrderBy(w => w.ClosedAtVfxHeight).ThenBy(w => w.Ref, StringComparer.Ordinal)
                .TakeLast(SweepRateRingSize)
                .Select(w => new SweepRateSample { Rate = PaidRate(w), Weight = Math.Max(1, w.AmountSats) }).ToList();
            SweepRateRows(db).Upsert(new SweepRateRow { Samples = paid, LastModifiedHeight = StateWriteContext.StampHeight });
        }

        /// <summary>An ordinary withdrawal was paid (BtcWithdrawals.Settle): its rate joins the ring, the oldest leaving it.</summary>
        internal static void OnWithdrawalPaid(VaultWithdrawalRow w, LiteDatabase? db = null)
        {
            if (w.IsSweep || w.IsBridgeExit || SweepRateRing(db) is not { } ring) return;
            ring.Samples.Add(new SweepRateSample { Rate = PaidRate(w), Weight = Math.Max(1, w.AmountSats) });
            if (ring.Samples.Count > SweepRateRingSize) ring.Samples.RemoveRange(0, ring.Samples.Count - SweepRateRingSize);
            ring.LastModifiedHeight = StateWriteContext.StampHeight;
            SweepRateRows(db).Upsert(ring);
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
            // A watched vault's completed withdrawals, in all, as the owner's figure adds them back. Every vault that has
            // ever paid one has coins, and so a totals row.
            var completed = CompletedRows(d);
            completed.DeleteAll();
            foreach (var total in d.GetCollection<VaultDepositTotalRow>(BtcAttestStore.Totals).FindAll().ToList())
            {
                if (!BtcAttestBalance.IsAttestedVault(total.SmartContractUID, d)) continue;
                var btc = VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.GetCompletedWithdrawalRows(total.SmartContractUID, long.MaxValue).Sum(x => x.Amount);
                if (btc != 0M) completed.Insert(new CompletedRow { SmartContractUID = total.SmartContractUID, Btc = btc, LastModifiedHeight = stamp });
            }
            // Each holder's open claims on a vault's ledger, and each vault's claimants at zero (the holder limit's count).
            VaultClaims.Build(d);
            credits.Insert(new BlockCreditRow { BitcoinHeight = BuiltMarker, LastModifiedHeight = stamp });
        }

        /// <summary>
        /// A watched vault's completed withdrawals, in all, once built and from the height where the owner's figure adds every
        /// requester's back (Globals.V2WithdrawalOwnerAddBackFixHeight); null otherwise (read from the rows).
        /// </summary>
        public static decimal? CompletedBtc(string? scUID, long height, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(scUID) || height < Globals.V2WithdrawalOwnerAddBackFixHeight || !Built(db) || !BtcAttestBalance.IsAttestedVault(scUID, db))
                return null;
            return CompletedRows(db).FindById(scUID)?.Btc ?? 0M;
        }

        /// <summary>
        /// A watched vault's withdrawal request became Completed (<paramref name="btc"/> above 0) or stopped being Completed
        /// (below 0): the total moves with it. Called where a watched vault's request is completed and where a Bitcoin rewind
        /// opens it again, the only two places (a watched vault takes no completion transaction).
        /// </summary>
        internal static void AddCompleted(string scUID, decimal btc, LiteDatabase? db = null)
        {
            var d = db ?? BtcAttestStore.Db;
            if (btc == 0M || !Built(d)) return;
            var rows = CompletedRows(d);
            var row = rows.FindById(scUID) ?? new CompletedRow { SmartContractUID = scUID };
            row.Btc += btc;
            row.LastModifiedHeight = StateWriteContext.StampHeight;
            rows.Upsert(row);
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
            Credits(db).Exists(x => x.LastModifiedHeight > vfxHeight) || CompletedRows(db).Exists(x => x.LastModifiedHeight > vfxHeight)
            || SweepRateRows(db).Exists(x => x.LastModifiedHeight > vfxHeight);
    }
}
