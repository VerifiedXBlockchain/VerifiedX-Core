using System;
using System.Collections.Generic;
using System.Threading;
using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcAttestStore
    {
        // ── What a Bitcoin report writes, in groups ───────────────────────────────────────────────────────────────
        //
        // A write or a read that opens its own transaction costs several times what it does inside one that is open. A report can make or spend
        // coins of over two thousand vaults, each with four or five rows to read and write, and row by row that took longer than a block lasts.
        // So its coins, and the payments it leaves to be kept, are written in groups of one transaction each: the same rows, with the same
        // content, as written one by one.
        //
        // Other threads see a group's rows only once it is committed, and keep figures under the versions a write moves (NoteWritten). A figure
        // one of them reads between a write and the commit is the old one under the new version, so everything a write notes is noted
        // once more after the commit.

        /// <summary>The most coins, and the most payments, written in one transaction.</summary>
        internal const int MostWrittenTogether = 200;
        /// <summary>The most text and outputs, in characters (an output as <see cref="CharsPerOutput"/>), of the payments written in one transaction: what they hold in memory until it is committed.</summary>
        internal const long MostCharsWrittenTogether = 4_000_000;
        private const int CharsPerOutput = 100;
        /// <summary>Tests only: another size than <see cref="MostWrittenTogether"/>, for the reads too; 0: every row in a transaction of its own.</summary>
        internal static int? WrittenTogetherForTests;
        /// <summary>Tests only: called with a group's rows written and not yet committed.</summary>
        internal static Action? BeforeCommitForTests;

        /// <summary>The group of coin writes open on this thread, which <see cref="SaveCoin"/> tells what it wrote.</summary>
        [ThreadStatic] private static CoinsTogether? _coinsTogether;

        /// <summary>
        /// Groups the coin writes of this thread, and the reads between them, until disposed. <see cref="Next"/> before each coin,
        /// <see cref="Done"/> after the last. Disposed without it (something failed), the coins written before the failure stay, as they do
        /// written one by one: the group is taken back, and they are. A failure the report's data causes happens on every node, and must
        /// leave them all alike.
        /// </summary>
        internal sealed class CoinsTogether : IDisposable
        {
            private readonly LiteDatabase _db;
            private readonly List<(VaultCoinRow Coin, VaultCoinRow? Previous)> _written = new();
            private readonly CoinsTogether? _outer;
            private bool _began, _otherThanHolders;

            public CoinsTogether(LiteDatabase? db)
            {
                _db = db ?? Db;
                _outer = _coinsTogether;
                _coinsTogether = this;
            }

            public void Next()
            {
                if (_written.Count >= (WrittenTogetherForTests ?? MostWrittenTogether)) End();
                if (!_began && WrittenTogetherForTests != 0) _began = _db.BeginTrans();
            }

            public void Done()
            {
                End();
                _coinsTogether = _outer;
            }

            /// <summary><paramref name="holdersOfSpent"/>: only who holds it was written, and it was spent before.</summary>
            internal void Wrote(VaultCoinRow coin, VaultCoinRow? previous, bool holdersOfSpent)
            {
                _written.Add((coin, previous));
                _otherThanHolders |= !holdersOfSpent;
            }

            private void End()
            {
                if (_began)
                {
                    Commit(_db);
                    _began = false;
                    foreach (var (coin, previous) in _written) GiveBackLocks.CoinWritten(coin, previous);
                    if (_otherThanHolders)
                    {
                        NoteCommitted();
                        NoteWritten();
                    }
                    else NotePaymentWrite(); // noted as each of these writes was: what is kept of keys and open withdrawals still stands
                    // An admission can have kept the pre-commit figures at the same tip.
                    foreach (var (coin, previous) in _written)
                    {
                        VaultFigureReads.TransferInputsChanged(_db, coin.SmartContractUID);
                        if (previous != null && previous.SmartContractUID != coin.SmartContractUID)
                            VaultFigureReads.TransferInputsChanged(_db, previous.SmartContractUID);
                        if (coin.HoldersToClose != previous?.HoldersToClose) VaultFigureReads.PayoutRowsChanged(_db, coin.SmartContractUID);
                    }
                }
                _written.Clear();
                _otherThanHolders = false;
            }

            public void Dispose()
            {
                _coinsTogether = _outer;
                if (!_began) return;
                _began = false;
                _db.Rollback(); // nothing is left to take back when it was the store that failed: it did so itself
                foreach (var (coin, previous) in _written) SaveCoin(coin, previous, _db, new List<VaultCoinRow>()); // the heights are noted after the last coin only
            }
        }

        /// <summary>
        /// Commits a group. The store takes a transaction back when a read or write in it fails, and throws there; should something have
        /// passed over that, the rows written before it are gone, and this node's state is not the others'.
        /// </summary>
        private static void Commit(LiteDatabase db)
        {
            BeforeCommitForTests?.Invoke();
            if (!db.Commit()) throw new VerifiedXCore.Data.NodeStateFaultException("Rows of a Bitcoin report written together were not committed: the store had taken them back.");
        }

        /// <summary>
        /// Payments not kept before, waiting to be written together (<see cref="Write"/>): for their vaults, nothing may read the
        /// payments meanwhile. What is read to find that a payment is one of these is read in one transaction too (<see cref="Reading"/>):
        /// <see cref="Write"/> ends it, and is called before anything is written.
        /// </summary>
        internal sealed class NewPayments
        {
            /// <summary>The spends looked at in one read transaction: until it ends it keeps the pages it read, and the store's log from being moved into its file.</summary>
            private const int SpendsPerReadTransaction = 50;
            private readonly LiteDatabase? _db;
            private readonly List<VaultPaymentRow> _rows = new();
            private readonly HashSet<string> _vaults;
            private long _chars;
            private bool _reading;
            private int _spends;
            private long _writesOfOthers;

            /// <summary>
            /// What <see cref="WritesVersion"/> moved by as payments added before were written: each moved it when it was added, as a
            /// payment written there and then does. What a report counts for its budget goes by whether something was written since, so
            /// it must not depend on when a group is.
            /// </summary>
            public long NotedAgain { get; private set; }

            public NewPayments(LiteDatabase? db) =>
                (_db, _vaults) = (db, new(StringComparer.Create((db ?? Db).Collation.Culture, (db ?? Db).Collation.SortOptions)));

            /// <summary>Before each spend is looked at. What another thread wrote meanwhile is seen from the next spend.</summary>
            public void Reading()
            {
                var others = WritesVersion - WritesOnThisThread;
                if (_reading && (++_spends >= Math.Min(SpendsPerReadTransaction, WrittenTogetherForTests ?? SpendsPerReadTransaction) || others != _writesOfOthers)) EndReading();
                if (_reading || WrittenTogetherForTests == 0) return;
                (_spends, _writesOfOthers) = (0, others);
                _reading = (_db ?? Db).BeginTrans();
            }

            private void EndReading()
            {
                if (!_reading) return;
                _reading = false;
                (_db ?? Db).Commit();
            }

            /// <summary>Before anything is written, or read that a payment waiting here is part of; and after the last spend.</summary>
            public void Write()
            {
                EndReading();
                if (!Any) return;
                var noted = WritesOnThisThread;
                try { SaveNewPayments(this, _db); }
                finally { NotedAgain += WritesOnThisThread - noted; }
            }

            public bool Any => _rows.Count > 0;
            public bool Full => _rows.Count >= (WrittenTogetherForTests ?? MostWrittenTogether) || _chars >= MostCharsWrittenTogether;
            /// <summary>Whether one of them is of this vault, as the store compares vaults.</summary>
            public bool Of(string vault) => _vaults.Contains(vault);

            public void Add(VaultPaymentRow row)
            {
                _rows.Add(row);
                _vaults.Add(row.SmartContractUID);
                _chars += row.TxHex.Length + (long)CharsPerOutput * (row.Outputs.Count + row.Inputs.Count);
                NoteWrittenNotOfCoins();
            }

            internal List<VaultPaymentRow> Take()
            {
                var rows = new List<VaultPaymentRow>(_rows);
                _rows.Clear();
                _vaults.Clear();
                _chars = 0;
                return rows;
            }
        }

        /// <summary>
        /// Writes them in one transaction, as <see cref="SavePayment(VaultPaymentRow, LiteDatabase?)"/> writes each, and lets them go. When
        /// that fails they are written one by one, so that one that can't be written leaves those before it, as before.
        /// </summary>
        internal static void SaveNewPayments(NewPayments payments, LiteDatabase? db = null)
        {
            var rows = payments.Take();
            if (rows.Count == 0) return;
            var store = db ?? Db;
            if (WrittenTogetherForTests != 0 && rows.Count > 1 && store.BeginTrans())
            {
                var (began, added) = (new List<long>(), new List<bool>());
                var committed = false;
                try
                {
                    var built = PaymentSizesBuilt(store);
                    foreach (var row in rows) began.Add(BeforePaymentWritten(row, db));
                    foreach (var row in rows) added.Add(WritePayment(row, null, built, store));
                    Commit(store);
                    committed = true;
                }
                catch (Exception ex)
                {
                    store.Rollback();
                    VerifiedXCore.Utilities.ErrorLogUtility.LogError($"{rows.Count} kept payments could not be written together, and are written one by one: {ex}", "BtcAttestStore.SaveNewPayments()");
                }
                for (var i = 0; i < began.Count; i++) AfterPaymentWritten(rows[i], db, committed && added[i], began[i], sameWindow: false);
                if (committed) return;
            }
            foreach (var row in rows) SavePayment(row, db, new PaymentWas(true, 0));
        }
    }
}
