using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// What matching needs of each vault's kept payments, kept in memory from one block to the next: a vault whose requests are
    /// tried in every block (held back, tried again first) read every one of its kept payments, all of their outputs and their
    /// whole text, in each of them. Node-local and time only: what is kept is what a read gives, so matching gives the same
    /// answers, and what the budget counts for a read (BtcWithdrawals.SizeOf) is the same whether it is read or kept.
    /// </summary>
    /// <remarks>
    /// A payment is kept as a matching view (<see cref="VaultPaymentRow.IsMatchingView"/>): its outputs of at least dust, in their
    /// order, then its outputs of less, summed by the script they pay and put back as outputs of less than dust each (an output
    /// of less than dust pays no row and makes no row one it could pay, and what matters of them, what left the vault and the fee,
    /// is their sum by script, worked out on the vault's scripts when it is used); no transaction text. A settlement reads the
    /// payment whole again (BtcWithdrawals.ClaimKept). A vault's views are dropped when any of its payments is written, and every
    /// vault's when the store may have changed under them (a rollback, a wipe, a restore: <see cref="BtcAttestStore.AllKeysVersion"/>),
    /// and the views of all vaults take at most <see cref="MaxBytes"/>, the vaults least recently used let go first.
    /// </remarks>
    internal static class KeptPaymentsCache
    {
        private sealed class Entry
        {
            public LiteDatabase Db = null!;
            public long AllKeys;
            public long SeenFrom;
            public List<VaultPaymentRow> Views = new();
            public long Bytes;
            public long LastUse;
        }

        public const long MaxBytes = 64L << 20;
        private static readonly object Gate = new();
        private static readonly Dictionary<string, Entry> _byVault = new(StringComparer.Ordinal);
        /// <summary>Moves on with every kept payment written, of any vault: a read with a write in between is not kept.</summary>
        private static long _writes;
        private static long _bytes, _clock;
        /// <summary>What an entry takes besides its views: the entry, its key and the dictionary's slot.</summary>
        private const long EntryBytes = 512;

        /// <summary>Tests only: every read goes to the store, as before.</summary>
        internal static bool OffForTests;
        private static long _storeReads;
        /// <summary>Tests only: how many times a vault's kept payments were read from the store through this.</summary>
        internal static long StoreReadsForTests => Interlocked.Read(ref _storeReads);

        /// <summary>The vault's kept payments seen from <paramref name="seenFrom"/>, as matching views (<see cref="BtcAttestStore.PaymentsOfSeenSince"/>).</summary>
        public static List<VaultPaymentRow> SeenSince(string scUID, long seenFrom, LiteDatabase? db)
        {
            var store = db ?? BtcAttestStore.Db;
            if (OffForTests || store == null || string.IsNullOrEmpty(scUID))
            {
                Interlocked.Increment(ref _storeReads);
                return BtcAttestStore.PaymentsOfSeenSince(scUID, seenFrom, db);
            }
            var key = KeyOf(store, scUID);
            long writes;
            lock (Gate)
            {
                if (_byVault.TryGetValue(key, out var kept))
                {
                    if (ReferenceEquals(kept.Db, store) && kept.AllKeys == BtcAttestStore.AllKeysVersion && kept.SeenFrom <= seenFrom)
                    {
                        kept.LastUse = ++_clock;
                        var current = kept.Views.Where(p => p.SeenAtVfxHeight >= seenFrom).ToList();
                        if (current.Count < kept.Views.Count)
                        {
                            // Those seen before the window are never asked for again: let go of them.
                            current.TrimExcess();
                            _bytes -= kept.Bytes;
                            (kept.Views, kept.SeenFrom, kept.Bytes) = (current, seenFrom, EntryBytes + current.Sum(BytesOf));
                            _bytes += kept.Bytes;
                        }
                        return current.ToList();
                    }
                    Remove(key);
                }
                writes = _writes;
            }
            var allKeys = BtcAttestStore.AllKeysVersion;
            Interlocked.Increment(ref _storeReads);
            var views = BtcAttestStore.PaymentsOfSeenSince(scUID, seenFrom, db).Select(ViewOf).ToList();
            views.TrimExcess();
            var bytes = EntryBytes + views.Sum(BytesOf);
            lock (Gate)
            {
                // Not kept when the store may have moved while it was read, or when it alone would take more than all may.
                if (bytes <= MaxBytes && allKeys == BtcAttestStore.AllKeysVersion && writes == _writes)
                {
                    while (_bytes + bytes > MaxBytes && _byVault.Count > 0) Remove(_byVault.MinBy(e => e.Value.LastUse).Key);
                    _byVault[key] = new Entry { Db = store, AllKeys = allKeys, SeenFrom = seenFrom, Views = views, Bytes = bytes, LastUse = ++_clock };
                    _bytes += bytes;
                }
            }
            return views.ToList();
        }

        /// <summary>A kept payment of the vault was written (<see cref="BtcAttestStore.SavePayment"/>): its views are read again.</summary>
        public static void NoteWritten(string? scUID, LiteDatabase? db)
        {
            var store = db ?? BtcAttestStore.Db;
            if (store == null || string.IsNullOrEmpty(scUID)) return;
            var key = KeyOf(store, scUID);
            lock (Gate)
            {
                _writes++;
                Remove(key);
            }
        }

        /// <summary>Tests only: nothing is kept.</summary>
        internal static void ClearForTests()
        {
            lock (Gate) { _byVault.Clear(); _bytes = 0; }
        }

        private static void Remove(string key)
        {
            if (_byVault.Remove(key, out var gone)) _bytes -= gone.Bytes;
        }

        /// <summary>The same for every spelling the store takes for one vault (its collation), as the payments are read by it.</summary>
        private static string KeyOf(LiteDatabase store, string uid) =>
            Convert.ToBase64String(store.Collation.Culture.CompareInfo.GetSortKey(uid, store.Collation.SortOptions).KeyData);

        /// <summary>A payment as matching reads it (<see cref="KeptPaymentsCache"/>).</summary>
        internal static VaultPaymentRow ViewOf(VaultPaymentRow whole)
        {
            var outputs = new List<BtcTxOutput>(whole.Outputs.Count);
            var underDust = new Dictionary<string, long>(StringComparer.Ordinal);
            var scripts = new List<string>();
            foreach (var output in whole.Outputs)
            {
                if (output.Sats >= BtcCanonicalWithdrawal.DustSats) { outputs.Add(output); continue; }
                var script = output.ScriptHex ?? "";
                if (!underDust.ContainsKey(script)) { underDust[script] = 0; scripts.Add(script); }
                underDust[script] += output.Sats;
            }
            foreach (var script in scripts)
            {
                var sum = underDust[script];
                // A sum of no more than nothing as it is (what is read does not hold one; the sums must come out the same).
                if (sum <= 0) { if (sum < 0) outputs.Add(new BtcTxOutput { ScriptHex = script, Sats = sum }); continue; }
                for (var left = sum; left > 0; left -= BtcCanonicalWithdrawal.DustSats - 1)
                    outputs.Add(new BtcTxOutput { ScriptHex = script, Sats = Math.Min(left, BtcCanonicalWithdrawal.DustSats - 1) });
            }
            outputs.TrimExcess(); // what is kept is counted as held (BytesOf)
            return new VaultPaymentRow
            {
                Id = whole.Id, Txid = whole.Txid, SmartContractUID = whole.SmartContractUID, TxHex = "", Inputs = whole.Inputs, InputSats = whole.InputSats,
                Outputs = outputs, BitcoinHeight = whole.BitcoinHeight, SeenAtVfxHeight = whole.SeenAtVfxHeight, ReportHash = whole.ReportHash,
                ReportTimestamp = whole.ReportTimestamp, ClaimedByRef = whole.ClaimedByRef, Dropped = whole.Dropped, LastModifiedHeight = whole.LastModifiedHeight,
                IsMatchingView = true, WholeOutputCount = whole.Outputs.Count,
            };
        }

        private static long BytesOf(VaultPaymentRow view) =>
            256 + view.Outputs.Sum(o => 48L + 2L * (o.ScriptHex?.Length ?? 0)) + view.Inputs.Sum(i => 48L + 2L * i.Length);

        /// <summary>
        /// The output of the payment as stored whole that is <paramref name="paid"/> of its matching view: the same output of at least
        /// dust, by its place among those (a view keeps them all, in their order, first).
        /// </summary>
        internal static BtcTxOutput WholeOutputOf(VaultPaymentRow view, VaultPaymentRow whole, BtcTxOutput paid)
        {
            var place = view.Outputs.FindIndex(o => ReferenceEquals(o, paid));
            foreach (var output in whole.Outputs)
                if (output.Sats >= BtcCanonicalWithdrawal.DustSats && place-- == 0) return output;
            throw new System.IO.IOException($"Kept payment {whole.Id} reads back without the output it was matched on.");
        }
    }
}
