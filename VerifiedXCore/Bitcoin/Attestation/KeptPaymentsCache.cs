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
    /// A payment is kept as what a matching view (<see cref="VaultPaymentRow.IsMatchingView"/>) holds: its outputs of at least dust, in
    /// their order, then its outputs of less, summed by the script they pay and put back as outputs of less than dust each (an output
    /// of less than dust pays no row and makes no row one it could pay, and what matters of them, what left the vault and the fee, is
    /// their sum by script, worked out on the vault's scripts when it is used); no transaction text. Kept from block to block packed:
    /// each output a value and its script's bytes, about its own size on Bitcoin, the outputs of one transaction once for every vault
    /// of it; made into objects once a block for the vaults read in it. A settlement reads the payment whole again
    /// (BtcWithdrawals.ClaimKept). A claim or a drop of a payment changes it where it is kept; any other write of a vault's payments
    /// makes it read again, and every vault's are read again when the store may have changed under them (a rollback, a wipe, a
    /// restore: <see cref="BtcAttestStore.AllKeysVersion"/>). All kept take at most <see cref="MaxBytes"/>, the vaults least recently
    /// used let go first; a vault whose payments alone would take more is not kept from block to block (nothing else is let go for
    /// it), and is read once in each block it is asked for, however many of its rows are tried.
    /// </remarks>
    internal static class KeptPaymentsCache
    {
        /// <summary>One transaction's matching outputs, packed: each a value and its script's bytes, no object of its own.</summary>
        private sealed class PackedOutputs
        {
            public long[] Sats = Array.Empty<long>();
            /// <summary>Every output's script bytes, one after another; <see cref="Ends"/> gives where each ends.</summary>
            public byte[] Scripts = Array.Empty<byte>();
            public int[] Ends = Array.Empty<int>();
            /// <summary>The outputs whose script is not lower-case hex of whole bytes, by place, kept as given.</summary>
            public Dictionary<int, string?>? Odd;
            public int Users;
            public long Bytes;
        }

        /// <summary>A vault's kept payment, packed (its outputs those of its transaction, kept once for every vault).</summary>
        private sealed class PackedPayment
        {
            public string Id = "", Txid = "", SmartContractUID = "";
            /// <summary>Its coins spent, 32 bytes of txid then 4 of output each, or as given when one is not of that form.</summary>
            public byte[]? Inputs;
            public List<string>? OddInputs;
            public long InputSats, BitcoinHeight, SeenAtVfxHeight, ReportTimestamp, LastModifiedHeight;
            public string? ReportHash, ClaimedByRef;
            public bool Dropped;
            public int WholeOutputCount;
            public PackedOutputs Outputs = null!;
            public string TxKey = "";
        }

        private sealed class Entry
        {
            public long AllKeys;
            public long SeenFrom;
            public List<PackedPayment> Payments = new();
            public long Bytes;
            public LinkedListNode<string> Use = null!;
        }

        /// <summary>A vault's kept payments as one block's matching reads them (objects), read or unpacked once in the block.</summary>
        private sealed class BlockRead
        {
            public long AllKeys;
            public long SeenFrom;
            public List<VaultPaymentRow> Views = new();
        }

        public const long MaxBytes = 64L << 20;
        /// <summary>Tests only: a smaller limit than <see cref="MaxBytes"/>.</summary>
        internal static long? MaxBytesForTests;
        private static long Limit => MaxBytesForTests ?? MaxBytes;
        private static readonly object Gate = new();
        private static readonly Dictionary<string, Entry> _byVault = new(StringComparer.Ordinal);
        /// <summary>
        /// A number of its own for each database read (held weakly): every key starts with it, so two databases of one process (tests,
        /// a snapshot's) never share an entry or a transaction's outputs, and an entry holds no database alive.
        /// </summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, System.Runtime.CompilerServices.StrongBox<long>> _ids = new();
        private static long _nextId;
        private static readonly Dictionary<string, PackedOutputs> _byTxid = new(StringComparer.Ordinal);
        /// <summary>The vaults least recently used first.</summary>
        private static readonly LinkedList<string> _uses = new();
        /// <summary>
        /// The block the reads below are of, and each vault's kept payments as its matching read them in it: a vault is read (or
        /// unpacked) once a block, however many of its rows are tried, also one too large to be kept from block to block. Let go when
        /// the next block's are asked for; a transaction's outputs are made once for every vault of it.
        /// </summary>
        private static long _blockHeight = long.MinValue;
        private static readonly Dictionary<string, BlockRead> _thisBlock = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, List<BtcTxOutput>> _outputsThisBlock = new(StringComparer.Ordinal);
        /// <summary>Moves on with every kept payment written, of any vault: a read with a write in between is not kept.</summary>
        private static long _writes;
        private static long _bytes;
        /// <summary>What an entry takes besides its payments: the entry, its key, its place among the uses and the dictionary's slot.</summary>
        private const long EntryBytes = 512;

        /// <summary>Moves on with every kept payment written, of any vault (what is made of a list of them is made again after one).</summary>
        public static long WritesVersion { get { lock (Gate) return _writes; } }

        /// <summary>
        /// The block's apply ended (StateData.UpdateTreis): what it read of each vault's payments, held for its matching only, is let go.
        /// What is kept from block to block, packed, stays.
        /// </summary>
        public static void BlockEnded()
        {
            lock (Gate) { _thisBlock.Clear(); _outputsThisBlock.Clear(); _blockHeight = long.MinValue; }
        }

        /// <summary>Tests only: how many vaults' reads the block holds for its matching (none once its apply has ended).</summary>
        internal static int BlockReadsForTests { get { lock (Gate) return _thisBlock.Count + _outputsThisBlock.Count; } }

        /// <summary>Tests only: every read goes to the store, as before.</summary>
        internal static bool OffForTests;
        private static long _storeReads;
        /// <summary>Tests only: how many times a vault's kept payments were read from the store through this.</summary>
        internal static long StoreReadsForTests => Interlocked.Read(ref _storeReads);
        /// <summary>Tests only: what all kept payments are counted at, and how many transactions' outputs are kept.</summary>
        internal static (long Bytes, int Transactions) SizeForTests { get { lock (Gate) return (_bytes, _byTxid.Count); } }

        /// <summary>
        /// The vault's kept payments seen from <paramref name="seenFrom"/>, as matching views (<see cref="BtcAttestStore.PaymentsOfSeenSince"/>),
        /// for the block at <paramref name="vfxHeight"/>.
        /// </summary>
        public static List<VaultPaymentRow> SeenSince(string scUID, long seenFrom, long vfxHeight, LiteDatabase? db)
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
                if (vfxHeight != _blockHeight) { _thisBlock.Clear(); _outputsThisBlock.Clear(); _blockHeight = vfxHeight; }
                if (_byVault.TryGetValue(key, out var kept))
                {
                    if (kept.AllKeys == BtcAttestStore.AllKeysVersion && kept.SeenFrom <= seenFrom)
                    {
                        _uses.Remove(kept.Use);
                        _uses.AddLast(kept.Use);
                        if (kept.Payments.Any(p => p.SeenAtVfxHeight < seenFrom))
                        {
                            // Those seen before the window are never asked for again: let go of them.
                            foreach (var gone in kept.Payments.Where(p => p.SeenAtVfxHeight < seenFrom)) Release(gone);
                            var current = kept.Payments.Where(p => p.SeenAtVfxHeight >= seenFrom).ToList();
                            current.TrimExcess();
                            _bytes -= kept.Bytes;
                            (kept.Payments, kept.SeenFrom, kept.Bytes) = (current, seenFrom, EntryBytes + current.Sum(BytesOf));
                            _bytes += kept.Bytes;
                        }
                    }
                    else Remove(key);
                }
                if (_thisBlock.TryGetValue(key, out var read))
                {
                    // The same list for the same window, so what is made of it is made once a block (BtcWithdrawals.IndexOf); nobody changes it.
                    if (read.AllKeys == BtcAttestStore.AllKeysVersion && read.SeenFrom == seenFrom) return read.Views;
                    if (read.AllKeys == BtcAttestStore.AllKeysVersion && read.SeenFrom < seenFrom)
                        return read.Views.Where(v => v.SeenAtVfxHeight >= seenFrom).ToList();
                    _thisBlock.Remove(key);
                }
                if (_byVault.TryGetValue(key, out kept))
                {
                    var unpacked = kept.Payments.Where(p => p.SeenAtVfxHeight >= seenFrom).Select(Unpack).ToList();
                    _thisBlock[key] = new BlockRead { AllKeys = kept.AllKeys, SeenFrom = seenFrom, Views = unpacked };
                    return unpacked;
                }
                writes = _writes;
            }
            var allKeys = BtcAttestStore.AllKeysVersion;
            Interlocked.Increment(ref _storeReads);
            // Row by row: each is cut down to what matching reads of it (no transaction text, the outputs under dust summed), and
            // packed while all of them could still be kept; the rows themselves are let go as they are read.
            var views = new List<VaultPaymentRow>();
            List<PackedPayment>? packed = new();
            long bytes = EntryBytes;
            foreach (var whole in BtcAttestStore.EachPaymentSeenSince(scUID, seenFrom, db))
            {
                var view = ViewOf(whole);
                views.Add(view);
                if (packed == null) continue;
                var one = Pack(view, store);
                bytes += BytesOf(one) + one.Outputs.Bytes;
                if (bytes > Limit) packed = null; // more than all may take: not kept, and nothing kept let go for it
                else packed.Add(one);
            }
            views.TrimExcess();
            lock (Gate)
            {
                if (vfxHeight != _blockHeight) { _thisBlock.Clear(); _outputsThisBlock.Clear(); _blockHeight = vfxHeight; }
                // A transaction's outputs made once in the block for every vault of it, as when unpacked.
                foreach (var view in views)
                {
                    var txKey = TxKey(store, view.Txid);
                    if (_outputsThisBlock.TryGetValue(txKey, out var made)) view.Outputs = made;
                    else _outputsThisBlock[txKey] = view.Outputs;
                }
                // Not kept when the store may have moved while it was read.
                if (allKeys != BtcAttestStore.AllKeysVersion || writes != _writes) return views.ToList();
                _thisBlock[key] = new BlockRead { AllKeys = allKeys, SeenFrom = seenFrom, Views = views };
                if (packed != null)
                {
                    var needed = EntryBytes + packed.Sum(p => BytesOf(p) + (_byTxid.ContainsKey(p.TxKey) ? 0 : p.Outputs.Bytes));
                    while (_bytes + needed > Limit && _uses.First is { } least) Remove(least.Value);
                    foreach (var payment in packed) Share(payment);
                    packed.TrimExcess();
                    var rowBytes = EntryBytes + packed.Sum(BytesOf);
                    _byVault[key] = new Entry { AllKeys = allKeys, SeenFrom = seenFrom, Payments = packed, Bytes = rowBytes, Use = _uses.AddLast(key) };
                    _bytes += rowBytes;
                }
            }
            return views;
        }

        /// <summary>The payment takes the outputs kept for its transaction, or its own become them (counted once).</summary>
        private static void Share(PackedPayment payment)
        {
            if (!_byTxid.TryGetValue(payment.TxKey, out var shared))
            {
                _byTxid[payment.TxKey] = shared = payment.Outputs;
                _bytes += shared.Bytes;
            }
            payment.Outputs = shared;
            shared.Users++;
        }

        private static void Release(PackedPayment payment)
        {
            if (!_byTxid.TryGetValue(payment.TxKey, out var shared) || !ReferenceEquals(shared, payment.Outputs) || --shared.Users > 0) return;
            _byTxid.Remove(payment.TxKey);
            _bytes -= shared.Bytes;
        }

        private static long IdOf(LiteDatabase store) => _ids.GetValue(store, _ => new System.Runtime.CompilerServices.StrongBox<long>(Interlocked.Increment(ref _nextId))).Value;

        private static string TxKey(LiteDatabase store, string txid) => $"{IdOf(store)}|{txid}";

        /// <summary>A kept payment of the vault is about to be written (<see cref="BtcAttestStore.SavePayment"/>): a read under way is not kept.</summary>
        public static void NoteWriting()
        {
            lock (Gate) _writes++;
        }

        /// <summary>
        /// A kept payment of the vault was written (<see cref="BtcAttestStore.SavePayment"/>). One claimed or marked dropped, nothing
        /// else of it changed, is changed as kept, where a read again would give it, in the same place (the store's order is by vault and
        /// the height it was seen at, which did not change); any other write (a new one, one confirmed again) makes the vault read again.
        /// </summary>
        public static void NoteWritten(VaultPaymentRow row, LiteDatabase? db)
        {
            var store = db ?? BtcAttestStore.Db;
            if (store == null || string.IsNullOrEmpty(row.SmartContractUID)) return;
            var key = KeyOf(store, row.SmartContractUID);
            lock (Gate)
            {
                _writes++;
                var keptAt = _byVault.TryGetValue(key, out var kept) ? kept.Payments.FindIndex(p => p.Id == row.Id) : -1;
                var readAt = _thisBlock.TryGetValue(key, out var read) ? read.Views.FindIndex(v => v.Id == row.Id) : -1;
                var inPlace = (kept == null || (keptAt >= 0 && SameButClaim(kept.Payments[keptAt], row)))
                    && (read == null || (readAt >= 0 && SameButClaim(read.Views[readAt], row)));
                if (!inPlace)
                {
                    Remove(key);
                    _thisBlock.Remove(key);
                    return;
                }
                if (kept != null)
                {
                    var payment = kept.Payments[keptAt];
                    var grown = Str(row.ClaimedByRef) - Str(payment.ClaimedByRef); // the claim's reference is counted as kept
                    (payment.ClaimedByRef, payment.Dropped, payment.LastModifiedHeight) = (row.ClaimedByRef, row.Dropped, row.LastModifiedHeight);
                    (kept.Bytes, _bytes) = (kept.Bytes + grown, _bytes + grown);
                    // Held to the limit as any entry is: the least recently used others first, then this one if it alone is too large.
                    while (_bytes > Limit && _uses.First is { } least && least.Value != key) Remove(least.Value);
                    if (_bytes > Limit) Remove(key);
                }
                if (read != null) (read.Views[readAt].ClaimedByRef, read.Views[readAt].Dropped, read.Views[readAt].LastModifiedHeight) = (row.ClaimedByRef, row.Dropped, row.LastModifiedHeight);
            }
        }

        private static bool SameButClaim(PackedPayment kept, VaultPaymentRow row) =>
            kept.Txid == row.Txid && kept.SmartContractUID == row.SmartContractUID && kept.SeenAtVfxHeight == row.SeenAtVfxHeight
            && kept.BitcoinHeight == row.BitcoinHeight && kept.ReportHash == row.ReportHash && kept.ReportTimestamp == row.ReportTimestamp
            && kept.InputSats == row.InputSats && kept.WholeOutputCount == row.Outputs.Count;

        private static bool SameButClaim(VaultPaymentRow view, VaultPaymentRow row) =>
            view.Txid == row.Txid && view.SmartContractUID == row.SmartContractUID && view.SeenAtVfxHeight == row.SeenAtVfxHeight
            && view.BitcoinHeight == row.BitcoinHeight && view.ReportHash == row.ReportHash && view.ReportTimestamp == row.ReportTimestamp
            && view.InputSats == row.InputSats && view.WholeOutputCount == row.Outputs.Count;

        /// <summary>Nothing is kept: a store is opened or closed (BtcAttestStore.EnsureIndexes, DbContext.CloseDB), and in tests.</summary>
        internal static void ForgetAll()
        {
            lock (Gate) { _byVault.Clear(); _byTxid.Clear(); _uses.Clear(); _thisBlock.Clear(); _outputsThisBlock.Clear(); _bytes = 0; _writes++; }
        }

        /// <summary>Tests only: nothing is kept (<see cref="ForgetAll"/>).</summary>
        internal static void ClearForTests() => ForgetAll();

        /// <summary>Tests only: what is kept from block to block stays, what a block read is let go (as at the next block).</summary>
        internal static void NextBlockForTests()
        {
            lock (Gate) { _thisBlock.Clear(); _outputsThisBlock.Clear(); _blockHeight = long.MinValue; }
        }

        private static void Remove(string key)
        {
            if (!_byVault.Remove(key, out var gone)) return;
            _uses.Remove(gone.Use);
            _bytes -= gone.Bytes;
            foreach (var payment in gone.Payments) Release(payment);
        }

        private static PackedPayment Pack(VaultPaymentRow view, LiteDatabase store)
        {
            var payment = new PackedPayment
            {
                Id = view.Id, Txid = view.Txid, SmartContractUID = view.SmartContractUID, InputSats = view.InputSats, BitcoinHeight = view.BitcoinHeight,
                SeenAtVfxHeight = view.SeenAtVfxHeight, ReportHash = view.ReportHash, ReportTimestamp = view.ReportTimestamp, ClaimedByRef = view.ClaimedByRef,
                Dropped = view.Dropped, LastModifiedHeight = view.LastModifiedHeight, WholeOutputCount = view.WholeOutputCount ?? view.Outputs.Count,
                TxKey = TxKey(store, view.Txid),
            };
            var inputs = new byte[36 * view.Inputs.Count];
            for (var i = 0; i < view.Inputs.Count && inputs != null; i++)
                if (!TryPackOutpoint(view.Inputs[i], inputs.AsSpan(36 * i, 36))) inputs = null;
            if (inputs != null) payment.Inputs = inputs;
            else payment.OddInputs = view.Inputs.ToList();
            lock (Gate)
                if (_byTxid.TryGetValue(payment.TxKey, out var shared)) { payment.Outputs = shared; return payment; }
            payment.Outputs = PackOutputs(view.Outputs);
            return payment;
        }

        private static PackedOutputs PackOutputs(List<BtcTxOutput> outputs)
        {
            var packed = new PackedOutputs { Sats = new long[outputs.Count], Ends = new int[outputs.Count] };
            var length = 0;
            foreach (var output in outputs) if (IsHex(output.ScriptHex)) length += output.ScriptHex.Length / 2;
            packed.Scripts = new byte[length];
            var at = 0;
            for (var i = 0; i < outputs.Count; i++)
            {
                packed.Sats[i] = outputs[i].Sats;
                var script = outputs[i].ScriptHex;
                if (IsHex(script))
                    for (var c = 0; c < script.Length; c += 2) packed.Scripts[at++] = (byte)(Nibble(script[c]) << 4 | Nibble(script[c + 1]));
                else (packed.Odd ??= new())[i] = script;
                packed.Ends[i] = at;
            }
            packed.Bytes = 3 * 24 + 48 + 12L * outputs.Count + length + (packed.Odd?.Sum(o => 64L + 2L * (o.Value?.Length ?? 0)) ?? 0);
            return packed;
        }

        /// <summary>A payment as the block's matching reads it, from its packed form; outputs of one transaction made once a block.</summary>
        private static VaultPaymentRow Unpack(PackedPayment payment)
        {
            if (!_outputsThisBlock.TryGetValue(payment.TxKey, out var outputs))
            {
                var packed = payment.Outputs;
                outputs = new List<BtcTxOutput>(packed.Sats.Length);
                for (var i = 0; i < packed.Sats.Length; i++)
                {
                    var from = i == 0 ? 0 : packed.Ends[i - 1];
                    outputs.Add(new BtcTxOutput
                    {
                        Sats = packed.Sats[i],
                        ScriptHex = packed.Odd != null && packed.Odd.TryGetValue(i, out var odd) ? odd! : Hex(packed.Scripts.AsSpan(from, packed.Ends[i] - from)),
                    });
                }
                _outputsThisBlock[payment.TxKey] = outputs;
            }
            List<string> inputs;
            if (payment.Inputs is { } packedInputs)
            {
                inputs = new List<string>(packedInputs.Length / 36);
                for (var i = 0; i < packedInputs.Length; i += 36)
                    inputs.Add(Hex(packedInputs.AsSpan(i, 32)) + ":" + BitConverter.ToUInt32(packedInputs, i + 32).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else inputs = payment.OddInputs!.ToList();
            return new VaultPaymentRow
            {
                Id = payment.Id, Txid = payment.Txid, SmartContractUID = payment.SmartContractUID, TxHex = "", Inputs = inputs, InputSats = payment.InputSats,
                Outputs = outputs, BitcoinHeight = payment.BitcoinHeight, SeenAtVfxHeight = payment.SeenAtVfxHeight, ReportHash = payment.ReportHash,
                ReportTimestamp = payment.ReportTimestamp, ClaimedByRef = payment.ClaimedByRef, Dropped = payment.Dropped, LastModifiedHeight = payment.LastModifiedHeight,
                IsMatchingView = true, WholeOutputCount = payment.WholeOutputCount,
            };
        }

        /// <summary>Lower-case hex of whole bytes (what a script is written as), which packs and comes back the same.</summary>
        private static bool IsHex(string? text)
        {
            if (text == null || text.Length % 2 != 0) return false;
            foreach (var c in text) if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
            return true;
        }

        private static int Nibble(char c) => c <= '9' ? c - '0' : c - 'a' + 10;

        private static string Hex(ReadOnlySpan<byte> bytes)
        {
            const string digits = "0123456789abcdef";
            Span<char> chars = bytes.Length <= 256 ? stackalloc char[bytes.Length * 2] : new char[bytes.Length * 2];
            for (var i = 0; i < bytes.Length; i++) { chars[2 * i] = digits[bytes[i] >> 4]; chars[2 * i + 1] = digits[bytes[i] & 15]; }
            return new string(chars);
        }

        /// <summary>A coin "txid:output" of 64 lower-case hex digits and an output number written plainly, packed in 36 bytes.</summary>
        private static bool TryPackOutpoint(string outpoint, Span<byte> into)
        {
            if (outpoint.Length < 66 || outpoint[64] != ':' || !IsHex(outpoint[..64])) return false;
            var number = outpoint[65..];
            if (!uint.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var vout)
                || vout.ToString(System.Globalization.CultureInfo.InvariantCulture) != number) return false;
            for (var c = 0; c < 64; c += 2) into[c / 2] = (byte)(Nibble(outpoint[c]) << 4 | Nibble(outpoint[c + 1]));
            BitConverter.TryWriteBytes(into[32..], vout);
            return true;
        }

        /// <summary>
        /// What a packed payment takes besides its outputs, as the runtime holds it: the object and its strings, and its coins.
        /// </summary>
        private static long BytesOf(PackedPayment payment) =>
            160 + 8 + Str(payment.Id) + Str(payment.Txid) + Str(payment.SmartContractUID) + Str(payment.ReportHash) + Str(payment.ClaimedByRef) + Str(payment.TxKey)
            + (payment.Inputs is { } inputs ? 24 + inputs.Length : 32 + payment.OddInputs!.Sum(i => 8 + Str(i)));

        private static long Str(string? text) => text == null ? 0 : 24 + 2L * text.Length;

        /// <summary>The same for every spelling the store takes for one vault (its collation), as the payments are read by it.</summary>
        private static string KeyOf(LiteDatabase store, string uid) =>
            IdOf(store) + "|" + Convert.ToBase64String(store.Collation.Culture.CompareInfo.GetSortKey(uid, store.Collation.SortOptions).KeyData);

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
