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
        internal sealed class PackedOutputs
        {
            public long[] Sats = Array.Empty<long>();
            /// <summary>Every output's script bytes, one after another; <see cref="Ends"/> gives where each ends.</summary>
            public byte[] Scripts = Array.Empty<byte>();
            public int[] Ends = Array.Empty<int>();
            /// <summary>The outputs whose script is not lower-case hex of whole bytes, by place, kept as given.</summary>
            public Dictionary<int, string?>? Odd;
            /// <summary>Of a large vault's turn (<see cref="TurnSet"/>): each output's place among the payment's outputs of at least dust (-1 for a sum).</summary>
            public int[]? Places;
            public int Users;
            public long Bytes;
        }

        /// <summary>A vault's kept payment, packed (its outputs those of its transaction, kept once for every vault).</summary>
        internal sealed class PackedPayment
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
            public KeptSet? Set;
            public long Bytes;
            public LinkedListNode<string> Use = null!;
        }

        /// <summary>
        /// A vault's kept payments in the window, packed, as a block's matching asks for them (<see cref="PackedSeenSince"/>): the rows of the
        /// cache's entry, or of the block's own read. Matching never makes objects of all of them: it asks for the views of one destination
        /// at a time (<see cref="Reduced"/>).
        /// </summary>
        internal sealed class KeptSet
        {
            internal List<PackedPayment> Payments = new();
            /// <summary>How many payments, and how many outputs and coins they hold as stored whole: what reading them counts (BtcWithdrawals.SizeOf).</summary>
            public long PaymentCount, Items;
            internal (string Destination, HashSet<string> Own, long Version, List<VaultPaymentRow> Views)? Last;
            /// <summary>
            /// The set's payments by the destinations they pay at least dust (<see cref="PayersOf"/>): a hash of each such output's script and
            /// the payment's place, sorted; and the payments' places by Bitcoin height and txid. Built once, on the first ask; the set's
            /// payments and their outputs never change (a write that changes more than a claim or a drop makes a new set).
            /// </summary>
            internal (uint Hash, int At, int Output, int Place)[]? ByDestination;
            internal int[]? ByAge;
            /// <summary>Each payment's outputs summed (<see cref="IndexOf"/>), and what each paid the vault's own keys (<see cref="OwnSumsOf"/>).</summary>
            internal long[]? Totals;
            /// <summary>The set's last open payment (<see cref="LastOpenOf"/>), while no payment is written or claimed.</summary>
            internal (long Writes, long Claims, int At)? LastOpen;
            internal (HashSet<string> Scripts, long Version, long[] ToOwn, OwnKeys Keys)? Own;
            /// <summary>Of a large vault's turn: the token each asked destination's outputs are kept under (<see cref="TurnSet"/>).</summary>
            internal Dictionary<string, string>? Tokens;
            internal static KeptSet Of(List<PackedPayment> payments) => new()
            {
                Payments = payments, PaymentCount = payments.Count,
                Items = payments.Sum(p => (long)p.WholeOutputCount + (p.Inputs != null ? p.Inputs.Length / 36 : p.OddInputs!.Count)),
            };
        }

        /// <summary>A vault's kept payments read for one block and not kept from block to block (<see cref="BlockMaxBytes"/>).</summary>
        private sealed class BlockEntry
        {
            public long AllKeys;
            public long SeenFrom;
            /// <summary>Of a large vault's payments since a mark (<see cref="HoldChanged"/>): the payment writes they were read under.</summary>
            public long Writes;
            public KeptSet Set = new();
            public long Bytes;
            public LinkedListNode<string> Use = null!;
        }

        /// <summary>
        /// The most all vaults' kept payments read for a block and not kept in the cache may take together, counted as they are packed and
        /// before each is: the least recently used are let go first. With <see cref="MaxBytes"/> and the views of one destination at a time
        /// it bounds what matching holds of kept payments in a block. A vault whose payments alone are more is read for each ask.
        /// </summary>
        public const long BlockMaxBytes = 96L << 20;
        /// <summary>Tests only: a smaller block limit than <see cref="BlockMaxBytes"/>.</summary>
        internal static long? BlockMaxBytesForTests;
        private static long BlockLimit => BlockMaxBytesForTests ?? BlockMaxBytes;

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
        private static readonly Dictionary<string, BlockEntry> _thisBlock = new(StringComparer.Ordinal);
        private static readonly LinkedList<string> _blockUses = new();
        private static long _blockBytes;
        /// <summary>Tests only: the most the block's reads have taken together since the last <see cref="ClearForTests"/>.</summary>
        internal static long BlockPeakBytesForTests;
        /// <summary>Moves on with every kept payment written, of any vault: a read with a write in between is not kept.</summary>
        private static long _writes;
        private static long _bytes;
        /// <summary>What an entry takes besides its payments: the entry, its key, its place among the uses and the dictionary's slot.</summary>
        private const long EntryBytes = 512;

        /// <summary>Moves on with every kept payment written, of any vault (what is made of a list of them is made again after one).</summary>
        public static long WritesVersion { get { lock (Gate) return _writes; } }

        /// <summary>
        /// The block's apply ended (StateData.UpdateTreis): what it read of each vault's payments, held for its matching only, is let go,
        /// and so are the views of the last destination each kept vault was asked for (<see cref="Reduced"/>), which no limit counts.
        /// What is kept from block to block, packed, stays.
        /// </summary>
        public static void BlockEnded()
        {
            lock (Gate)
            {
                ClearBlock();
                foreach (var set in _withViews) set.Last = null;
                _withViews.Clear();
            }
        }

        /// <summary>The sets holding the views of their last destination (<see cref="KeptSet.Last"/>), let go when the block ends.</summary>
        private static readonly List<KeptSet> _withViews = new();

        /// <summary>Tests only: how many sets hold the views of their last destination.</summary>
        internal static int SetsWithViewsForTests { get { lock (Gate) return _withViews.Count(s => s.Last != null); } }

        /// <summary>
        /// A large vault's payments written since a mark (BtcWithdrawals.ChangedForMark), held for the block <paramref name="vfxHeight"/> under
        /// <paramref name="key"/> while no payment is written: with the block's reads, within <see cref="BlockMaxBytes"/>, the least recently
        /// used let go first and none held that alone is more. Let go when the block ends. Null when not held: it is read again, the same.
        /// </summary>
        internal static KeptSet? ChangedHeld(string key, long vfxHeight)
        {
            lock (Gate)
            {
                if (vfxHeight != _blockHeight || !_thisBlock.TryGetValue(ChangedKey(key), out var held)) return null;
                if (held.Writes != _writes) { RemoveBlock(ChangedKey(key)); return null; }
                _blockUses.Remove(held.Use);
                _blockUses.AddLast(held.Use);
                return held.Set;
            }
        }

        /// <summary>Holds a large vault's payments since a mark for its block (<see cref="ChangedHeld"/>), read while <paramref name="writes"/> was <see cref="WritesVersion"/>.</summary>
        internal static void HoldChanged(string key, long vfxHeight, long writes, KeptSet set)
        {
            lock (Gate)
            {
                if (vfxHeight != _blockHeight) { var height = vfxHeight; ClearBlock(); _blockHeight = height; }
                if (writes != _writes) return;
                var bytes = EntryBytes + set.Payments.Sum(p => BytesOf(p) + p.Outputs.Bytes);
                RemoveBlock(ChangedKey(key));
                while (_blockBytes + bytes > BlockLimit && _blockUses.First is { } least) RemoveBlock(least.Value);
                if (bytes > BlockLimit) return;
                _thisBlock[ChangedKey(key)] = new BlockEntry { Writes = writes, Set = set, Bytes = bytes, Use = _blockUses.AddLast(ChangedKey(key)) };
                _blockBytes += bytes;
                BlockPeakBytesForTests = Math.Max(BlockPeakBytesForTests, _blockBytes);
            }
        }

        /// <summary>Where a large vault's payments since a mark are held among the block's reads: never a vault's key (those are the store's collation keys).</summary>
        private static string ChangedKey(string key) => "changed|" + key;

        private static void ClearBlock() { _thisBlock.Clear(); _blockUses.Clear(); _blockBytes = 0; _blockHeight = long.MinValue; }

        /// <summary>Tests only: how many vaults' reads the block holds for its matching (none once its apply has ended).</summary>
        internal static int BlockReadsForTests { get { lock (Gate) return _thisBlock.Count; } }

        /// <summary>Tests only: every read goes to the store, as before.</summary>
        internal static bool OffForTests;
        private static long _storeReads;
        /// <summary>Tests only: how many times a vault's kept payments were read from the store through this.</summary>
        internal static long StoreReadsForTests => Interlocked.Read(ref _storeReads);
        /// <summary>Tests only: what all kept payments are counted at, and how many transactions' outputs are kept.</summary>
        internal static (long Bytes, int Transactions) SizeForTests { get { lock (Gate) return (_bytes, _byTxid.Count); } }

        /// <summary>
        /// Tests only: the vault's kept payments seen from <paramref name="seenFrom"/> as whole matching views, every output of each
        /// (<see cref="BtcAttestStore.PaymentsOfSeenSince"/>), from what <see cref="PackedSeenSince"/> holds. Matching itself never makes them.
        /// </summary>
        internal static List<VaultPaymentRow> SeenSince(string scUID, long seenFrom, long vfxHeight, LiteDatabase? db)
        {
            if (OffForTests || (db ?? BtcAttestStore.Db) == null || string.IsNullOrEmpty(scUID))
            {
                Interlocked.Increment(ref _storeReads);
                return BtcAttestStore.PaymentsOfSeenSince(scUID, seenFrom, db);
            }
            var set = PackedSeenSince(scUID, seenFrom, vfxHeight, db);
            lock (Gate) return set.Payments.Select(Unpack).ToList();
        }

        /// <summary>
        /// The vault's kept payments seen from <paramref name="seenFrom"/>, packed (<see cref="BtcAttestStore.PaymentsOfSeenSince"/>, in its
        /// order), for the block at <paramref name="vfxHeight"/>: kept from block to block when they fit the cache (<see cref="MaxBytes"/>),
        /// else held for the block within <see cref="BlockMaxBytes"/>. A cold read takes the store's rows one at a time, each packed and let
        /// go before the next. The same set for the same window in a block, so what is made of it is made once.
        /// </summary>
        internal static KeptSet PackedSeenSince(string scUID, long seenFrom, long vfxHeight, LiteDatabase? db)
        {
            var store = db ?? BtcAttestStore.Db;
            if (OffForTests || store == null || string.IsNullOrEmpty(scUID))
            {
                Interlocked.Increment(ref _storeReads);
                return KeptSet.Of(BtcAttestStore.EachPaymentSeenSince(scUID, seenFrom, db).Select(w => Pack(ViewOf(w), store, share: false)).ToList());
            }
            var key = KeyOf(store, scUID);
            long writes;
            lock (Gate)
            {
                if (vfxHeight != _blockHeight) { var height = vfxHeight; ClearBlock(); _blockHeight = height; }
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
                            (kept.Payments, kept.Set, kept.Bytes) = (current, null, EntryBytes + current.Sum(BytesOf));
                            _bytes += kept.Bytes;
                        }
                        kept.SeenFrom = seenFrom;
                        return kept.Set ??= KeptSet.Of(kept.Payments);
                    }
                    Remove(key);
                }
                if (_thisBlock.TryGetValue(key, out var read))
                {
                    if (read.AllKeys == BtcAttestStore.AllKeysVersion && read.SeenFrom == seenFrom)
                    {
                        _blockUses.Remove(read.Use);
                        _blockUses.AddLast(read.Use);
                        return read.Set;
                    }
                    RemoveBlock(key);
                }
                writes = _writes;
            }
            var allKeys = BtcAttestStore.AllKeysVersion;
            Interlocked.Increment(ref _storeReads);
            // Row by row: each is cut down to what matching reads of it (no transaction text, the outputs under dust summed) and packed,
            // and the row let go, before the next is read. What the block holds is counted as it grows, the least recently used vaults
            // let go first to make room for it (never one kept in the cache).
            var packed = new List<PackedPayment>();
            long bytes = EntryBytes;
            var heldForBlock = true;
            foreach (var whole in BtcAttestStore.EachPaymentSeenSince(scUID, seenFrom, db))
            {
                var one = Pack(ViewOf(whole), store, share: false);
                bytes += BytesOf(one) + one.Outputs.Bytes;
                packed.Add(one);
                if (!heldForBlock) continue;
                lock (Gate)
                {
                    while (_blockBytes + bytes > BlockLimit && _blockUses.First is { } least) RemoveBlock(least.Value);
                    if (bytes > BlockLimit) heldForBlock = false;
                    BlockPeakBytesForTests = Math.Max(BlockPeakBytesForTests, _blockBytes + bytes);
                }
            }
            packed.TrimExcess();
            var set = KeptSet.Of(packed);
            lock (Gate)
            {
                if (vfxHeight != _blockHeight) { var height = vfxHeight; ClearBlock(); _blockHeight = height; }
                // Not kept when the store may have moved while it was read.
                if (allKeys != BtcAttestStore.AllKeysVersion || writes != _writes) return set;
                if (bytes <= Limit)
                {
                    // Kept from block to block: what the block held for it is the cache's now.
                    var needed = EntryBytes + packed.Sum(p => BytesOf(p) + (_byTxid.ContainsKey(p.TxKey) ? 0 : p.Outputs.Bytes));
                    while (_bytes + needed > Limit && _uses.First is { } least) Remove(least.Value);
                    foreach (var payment in packed) Share(payment);
                    var rowBytes = EntryBytes + packed.Sum(BytesOf);
                    _byVault[key] = new Entry { AllKeys = allKeys, SeenFrom = seenFrom, Payments = packed, Set = set, Bytes = rowBytes, Use = _uses.AddLast(key) };
                    _bytes += rowBytes;
                }
                else if (heldForBlock)
                {
                    while (_blockBytes + bytes > BlockLimit && _blockUses.First is { } least) RemoveBlock(least.Value);
                    _thisBlock[key] = new BlockEntry { AllKeys = allKeys, SeenFrom = seenFrom, Set = set, Bytes = bytes, Use = _blockUses.AddLast(key) };
                    _blockBytes += bytes;
                    BlockPeakBytesForTests = Math.Max(BlockPeakBytesForTests, _blockBytes);
                }
            }
            return set;
        }

        private static void RemoveBlock(string key)
        {
            if (!_thisBlock.Remove(key, out var gone)) return;
            _blockUses.Remove(gone.Use);
            _blockBytes -= gone.Bytes;
        }

        /// <summary>
        /// The kept payments of <paramref name="set"/> as matching a row to <paramref name="destination"/> reads them, one view each, in their
        /// order: of each payment only its outputs of at least dust to that destination, in their order (each with its place among the
        /// payment's outputs of at least dust: <see cref="WholeOutputOf"/>), one output summing what it paid to an address of the vault
        /// (<paramref name="ownScripts"/>) besides those, and one of no script holding the rest of its outputs' value. A payment's fee, what it
        /// paid each address, what of that is at least dust, and what left the vault come out as from all of its outputs; nothing else of
        /// them is asked when matching a row to that destination. The views of the last destination asked are kept until a kept payment is
        /// written. Tests: matching on them gives what matching on whole views gives (KeptPaymentsMatchedAsKeptInMemory_..., the histories).
        /// </summary>
        internal static List<VaultPaymentRow> Reduced(KeptSet set, string destination, HashSet<string> ownScripts, byte[]? askedAs = null)
        {
            lock (Gate)
            {
                if (set.Last is { } last && last.Version == _writes && (ReferenceEquals(last.Own, ownScripts) || last.Own.SetEquals(ownScripts))
                    && string.Equals(last.Destination, destination, StringComparison.OrdinalIgnoreCase)) return last.Views;
                var asked = askedAs ?? TryBytes(destination);
                // What a payment paid the vault besides its outputs to the destination, under an address of the vault that is not the destination
                // (so it is no output to the destination); under the destination itself, when that is the vault's only address, in pieces under
                // dust (so none is one of at least dust to it).
                var ownScript = ownScripts.FirstOrDefault(o => !string.Equals(o, destination, StringComparison.OrdinalIgnoreCase)) ?? ownScripts.FirstOrDefault();
                var ownIsDestination = ownScript != null && string.Equals(ownScript, destination, StringComparison.OrdinalIgnoreCase);
                // Only the open payments that pay the destination at least dust, and the last open payment of all (whose share a row is left
                // with when none pays it): matching a row reads no other, so no other is made a view of. Each view costs the payment's outputs
                // to the destination, found by the index: its total and what it paid the vault's own keys are worked out once a key version.
                var lastOpen = LastOpenOf(set);
                var own = OwnSumsOf(set, ownScripts);
                var destinationIsOwn = asked != null && own.Keys.Contains(asked);
                var payers = PayersOf(set, asked, destination);
                if (lastOpen >= 0 && !payers.ContainsKey(lastOpen)) payers[lastOpen] = new List<(int, int)>();
                var views = new List<VaultPaymentRow>(payers.Count);
                foreach (var (at, candidates) in payers)
                {
                    var payment = set.Payments[at];
                    if (at != lastOpen && (payment.ClaimedByRef != null || payment.Dropped)) continue; // matching reads open payments only
                    var packed = payment.Outputs;
                    Interlocked.Increment(ref _viewPaymentsVisited);
                    Interlocked.Add(ref _viewOutputsVisited, candidates.Count);
                    var outputs = new List<BtcTxOutput>();
                    var places = new List<int>();
                    long toDestination = 0, ownToDestination = 0;
                    foreach (var (i, place) in candidates)
                    {
                        var isOdd = packed.Odd != null && packed.Odd.ContainsKey(i);
                        var odd = isOdd ? packed.Odd![i] : null;
                        var from = i == 0 ? 0 : packed.Ends[i - 1];
                        var toAsked = isOdd ? string.Equals(odd, destination, StringComparison.OrdinalIgnoreCase)
                            : asked != null && new ReadOnlySpan<byte>(packed.Scripts, from, packed.Ends[i] - from).SequenceEqual(asked);
                        if (!toAsked) continue; // another script under the same hash
                        outputs.Add(new BtcTxOutput { ScriptHex = destination, Sats = packed.Sats[i] });
                        places.Add(place);
                        toDestination += packed.Sats[i];
                        if (isOdd ? odd != null && ownScripts.Contains(odd) : destinationIsOwn) ownToDestination += packed.Sats[i];
                    }
                    var toOwn = own.ToOwn[at] - ownToDestination;
                    if (toOwn != 0 && ownScript != null)
                    {
                        if (!ownIsDestination || toOwn < BtcCanonicalWithdrawal.DustSats) { outputs.Add(new BtcTxOutput { ScriptHex = ownScript, Sats = toOwn }); places.Add(-1); }
                        else
                            for (var left = toOwn; left > 0; left -= BtcCanonicalWithdrawal.DustSats - 1)
                            {
                                outputs.Add(new BtcTxOutput { ScriptHex = ownScript, Sats = Math.Min(left, BtcCanonicalWithdrawal.DustSats - 1) });
                                places.Add(-1);
                            }
                    }
                    if (toDestination == 0 && at != lastOpen) continue; // it pays the destination nothing
                    outputs.Add(new BtcTxOutput { ScriptHex = "", Sats = set.Totals![at] - toDestination - toOwn });
                    places.Add(-1);
                    views.Add(new VaultPaymentRow
                    {
                        Id = payment.Id, Txid = payment.Txid, SmartContractUID = payment.SmartContractUID, TxHex = "", Inputs = new List<string>(),
                        InputSats = payment.InputSats, Outputs = outputs, BitcoinHeight = payment.BitcoinHeight, SeenAtVfxHeight = payment.SeenAtVfxHeight,
                        ReportHash = payment.ReportHash, ReportTimestamp = payment.ReportTimestamp, ClaimedByRef = payment.ClaimedByRef, Dropped = payment.Dropped,
                        LastModifiedHeight = payment.LastModifiedHeight, IsMatchingView = true, WholeOutputCount = payment.WholeOutputCount,
                        WholeInputCount = payment.Inputs != null ? payment.Inputs.Length / 36 : payment.OddInputs!.Count, WholePlaces = places.ToArray(),
                        PackedOrigin = payment,
                    });
                }
                if (set.Last == null) _withViews.Add(set);
                set.Last = (destination, ownScripts, _writes, views);
                return views;
            }
        }

        private static long _viewPaymentsVisited, _viewOutputsVisited;
        /// <summary>Moves on with every claim noted on a packed payment (<see cref="NoteClaimed"/>).</summary>
        private static long _claimsNoted;
        /// <summary>Tests only: how many payments, and outputs of them, the views of one destination went through (<see cref="Reduced"/>).</summary>
        internal static (long Payments, long Outputs) ViewsVisitedForTests => (Interlocked.Read(ref _viewPaymentsVisited), Interlocked.Read(ref _viewOutputsVisited));
        private static long _indexBytes;
        /// <summary>Tests only: what the sets' indexes by destination have taken, in bytes, since the last <see cref="ClearForTests"/> (built ones only add).</summary>
        internal static long IndexBytesForTests => Interlocked.Read(ref _indexBytes);

        /// <summary>
        /// Where the index's hashes start: a random number drawn once per process, so scripts prepared to share a hash (all of them would
        /// be gone through for each) share it on nearly no node, not on every one. Nothing nodes must agree on depends on it: the index
        /// only finds the payments that may pay a destination, and every view compares the whole scripts (<see cref="Reduced"/> leaves out
        /// a payment that only shares the hash), so two nodes with different numbers make the same views.
        /// </summary>
        private static readonly uint HashStart = BitConverter.ToUInt32(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));

        /// <summary>A script's hash for the index by destination: its bytes when hex, else its text (either case alike).</summary>
        private static uint HashOf(ReadOnlySpan<byte> bytes, bool text)
        {
            var hash = ((0x811c9dc5u ^ HashStart) * 0x01000193u ^ (text ? 1u : 0u)) * 0x01000193u;
            foreach (var b in bytes) hash = (hash ^ b) * 0x01000193u;
            return hash;
        }

        /// <summary>Tests only: the index's hash of a script written as hex.</summary>
        internal static uint HashForTests(byte[] script) => HashOf(script, false);

        private static uint HashOfText(string text) => HashOf(System.Text.Encoding.UTF8.GetBytes(text.ToLowerInvariant()), true);

        private static void IndexOf(KeptSet set)
        {
            if (set.ByDestination != null) return;
            var entries = new List<(uint Hash, int At, int Output, int Place)>();
            var totals = new long[set.Payments.Count];
            for (var at = 0; at < set.Payments.Count; at++)
            {
                var packed = set.Payments[at].Outputs;
                var place = 0;
                for (var i = 0; i < packed.Sats.Length; i++)
                {
                    totals[at] += packed.Sats[i];
                    if (packed.Sats[i] < BtcCanonicalWithdrawal.DustSats) continue;
                    var placed = packed.Places != null ? packed.Places[i] : place;
                    place++;
                    if (packed.Odd != null && packed.Odd.TryGetValue(i, out var odd))
                    {
                        // Kept as text (hex in capitals, or not hex): under its bytes' hash when it is hex, as the destination is looked up.
                        if (odd != null) entries.Add((TryBytes(odd) is { } bytes ? HashOf(bytes, false) : HashOfText(odd), at, i, placed));
                        continue;
                    }
                    var from = i == 0 ? 0 : packed.Ends[i - 1];
                    entries.Add((HashOf(new ReadOnlySpan<byte>(packed.Scripts, from, packed.Ends[i] - from), false), at, i, placed));
                }
            }
            entries.Sort();
            (set.ByDestination, set.Totals) = (entries.ToArray(), totals);
            set.ByAge = Enumerable.Range(0, set.Payments.Count)
                .OrderBy(at => set.Payments[at].BitcoinHeight).ThenBy(at => set.Payments[at].Txid, StringComparer.Ordinal).ToArray();
            Interlocked.Add(ref _indexBytes, 16L * set.ByDestination.Length + 12L * set.ByAge.Length);
        }

        /// <summary>
        /// Of the set's payments, those with an output of at least dust to the destination (or one under the same hash), in the set's
        /// order, each with those outputs and their places among its outputs of at least dust.
        /// </summary>
        private static SortedDictionary<int, List<(int Output, int Place)>> PayersOf(KeptSet set, byte[]? asked, string destination)
        {
            IndexOf(set);
            var hash = asked != null ? HashOf(asked, false) : HashOfText(destination);
            var index = set.ByDestination!;
            int from = 0, to = index.Length;
            while (from < to)
            {
                var middle = (from + to) / 2;
                if (index[middle].Hash < hash) from = middle + 1; else to = middle;
            }
            var payers = new SortedDictionary<int, List<(int, int)>>();
            for (var i = from; i < index.Length && index[i].Hash == hash; i++)
            {
                if (!payers.TryGetValue(index[i].At, out var outputs)) payers[index[i].At] = outputs = new List<(int, int)>();
                outputs.Add((index[i].Output, index[i].Place));
            }
            return payers; // each payment's outputs in their order: the index is sorted by hash, place, then output
        }

        /// <summary>
        /// What each payment of the set paid the vault's own keys, in all, and those keys' bytes: worked out once for a set of keys, kept while
        /// no key is written (<see cref="BtcAttestStore.ScriptsVersion"/>), each output looked up in a set, not compared with every key.
        /// </summary>
        private static (long[] ToOwn, OwnKeys Keys) OwnSumsOf(KeptSet set, HashSet<string> ownScripts)
        {
            var version = BtcAttestStore.ScriptsVersion;
            if (set.Own is { } kept && (ReferenceEquals(kept.Scripts, ownScripts) || kept.Version == version && kept.Scripts.Count == ownScripts.Count))
                return (kept.ToOwn, kept.Keys);
            var keys = new OwnKeys(ownScripts);
            var toOwn = new long[set.Payments.Count];
            for (var at = 0; at < set.Payments.Count; at++)
            {
                var packed = set.Payments[at].Outputs;
                for (var i = 0; i < packed.Sats.Length; i++)
                {
                    var from = i == 0 ? 0 : packed.Ends[i - 1];
                    var isOwn = packed.Odd != null && packed.Odd.TryGetValue(i, out var odd)
                        ? odd != null && ownScripts.Contains(odd)
                        : keys.Contains(new ReadOnlySpan<byte>(packed.Scripts, from, packed.Ends[i] - from));
                    if (isOwn) toOwn[at] += packed.Sats[i];
                }
            }
            set.Own = (ownScripts, version, toOwn, keys);
            return (toOwn, keys);
        }

        /// <summary>A vault's key scripts as bytes, looked up by their hash.</summary>
        internal sealed class OwnKeys
        {
            private readonly Dictionary<uint, List<byte[]>> _byHash = new();
            public OwnKeys(IEnumerable<string> scripts)
            {
                foreach (var bytes in scripts.Select(TryBytes))
                {
                    if (bytes == null) continue;
                    var hash = HashOf(bytes, false);
                    if (!_byHash.TryGetValue(hash, out var same)) _byHash[hash] = same = new List<byte[]>();
                    same.Add(bytes);
                }
            }
            public bool Contains(ReadOnlySpan<byte> script)
            {
                if (!_byHash.TryGetValue(HashOf(script, false), out var same)) return false;
                foreach (var one in same) if (script.SequenceEqual(one)) return true;
                return false;
            }
        }

        /// <summary>The place of the set's last open payment by Bitcoin height and txid (claimed by nobody, not dropped), or -1.</summary>
        private static int LastOpenOf(KeptSet set)
        {
            IndexOf(set);
            // Kept while no payment is written or claimed: a vault of many claimed payments was gone through back to its last open one for each row.
            if (set.LastOpen is { } known && known.Writes == _writes && known.Claims == _claimsNoted) return known.At;
            var at = -1;
            for (var i = set.ByAge!.Length - 1; i >= 0 && at < 0; i--)
                if (set.Payments[set.ByAge[i]] is { ClaimedByRef: null, Dropped: false }) at = set.ByAge[i];
            set.LastOpen = (_writes, _claimsNoted, at);
            return at;
        }

        /// <summary>
        /// A claim made through a view (BtcWithdrawals.ClaimKept): made on the packed payment it came from too, so the views made of it
        /// next are as a read would give them, also of a set held by nothing but the pass that read it.
        /// </summary>
        internal static void NoteClaimed(VaultPaymentRow view)
        {
            if (view.PackedOrigin is not PackedPayment origin) return;
            lock (Gate) { origin.ClaimedByRef = view.ClaimedByRef; _claimsNoted++; }
        }

        /// <summary>
        /// A large vault's kept payments for its one turn (BtcWithdrawals.RunLargeVaultTurn): the store's rows read one at a time, and of each
        /// only what matching a row to one of <paramref name="destinations"/> reads (its outputs of at least dust to them, with their places,
        /// what it paid the vault besides, and the rest of its value in one), packed before the next row is read. About 19 bytes an output to
        /// one of those destinations and about 100 a payment; held by the turn alone. <see cref="Reduced"/> makes of it what it makes of a
        /// whole set for each of those destinations.
        /// </summary>
        internal static KeptSet TurnSet(string scUID, long seenFrom, IReadOnlyCollection<string> destinations, HashSet<string> ownScripts, LiteDatabase? db)
        {
            var store = db ?? BtcAttestStore.Db;
            var asked = new HashSet<string>(destinations, StringComparer.OrdinalIgnoreCase);
            var ownScript = ownScripts.FirstOrDefault(o => !asked.Contains(o));
            var payments = new List<PackedPayment>();
            // Each asked destination's outputs are kept under a three-byte token of it, not its script: about 19 bytes an output.
            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var destination in asked) tokens[destination] = TurnToken(tokens.Count);
            long bytes = 0;
            Interlocked.Increment(ref _storeReads);
            foreach (var whole in BtcAttestStore.EachPaymentSeenSince(scUID, seenFrom, db))
            {
                var view = ViewOf(whole);
                var outputs = new List<BtcTxOutput>();
                var places = new List<int>();
                long total = 0, toOwn = 0, toAsked = 0;
                var place = 0;
                foreach (var output in view.Outputs)
                {
                    total += output.Sats;
                    var atLeastDust = output.Sats >= BtcCanonicalWithdrawal.DustSats;
                    // An address of the vault's own first: its change is the vault's whoever else asks for it (a row asking for an address
                    // that has since become the vault's key is never paid by it, PaysOwnVault). Kept under a token, it counted as paid
                    // to nobody, and every other row's payment seemed to take more out of the vault than it did.
                    if (output.ScriptHex != null && ownScripts.Contains(output.ScriptHex)) toOwn += output.Sats;
                    else if (atLeastDust && output.ScriptHex != null && tokens.TryGetValue(output.ScriptHex, out var token))
                    {
                        outputs.Add(new BtcTxOutput { ScriptHex = token, Sats = output.Sats });
                        places.Add(place);
                        toAsked += output.Sats;
                    }
                    if (atLeastDust) place++;
                }
                if (toOwn != 0)
                {
                    if (ownScript != null || toOwn < BtcCanonicalWithdrawal.DustSats) { outputs.Add(new BtcTxOutput { ScriptHex = ownScript ?? ownScripts.First(), Sats = toOwn }); places.Add(-1); }
                    else
                        for (var left = toOwn; left > 0; left -= BtcCanonicalWithdrawal.DustSats - 1)
                        {
                            outputs.Add(new BtcTxOutput { ScriptHex = ownScripts.First(), Sats = Math.Min(left, BtcCanonicalWithdrawal.DustSats - 1) });
                            places.Add(-1);
                        }
                }
                outputs.Add(new BtcTxOutput { ScriptHex = "", Sats = total - toAsked - toOwn });
                places.Add(-1);
                view.Outputs = outputs;
                var one = Pack(view, store!, share: false);
                one.Outputs.Places = places.ToArray();
                bytes += BytesOf(one) + one.Outputs.Bytes + 4L * places.Count;
                payments.Add(one);
            }
            lock (Gate) TurnPeakBytesForTests = Math.Max(TurnPeakBytesForTests, bytes);
            var set = KeptSet.Of(payments);
            set.Tokens = tokens;
            return set;
        }

        private static string TurnToken(int index) => "fe" + (index & 0xff).ToString("x2") + ((index >> 8) & 0xff).ToString("x2") + (index >> 16 > 0 ? (index >> 16).ToString("x2") : "");

        /// <summary>
        /// What <see cref="Reduced"/> gives for a large vault's turn (<see cref="TurnSet"/>), of only the payments that could pay the destination
        /// and the last open payment of all (whose share a row is left with when no payment pays it): matching a row reads no other.
        /// </summary>
        internal static List<VaultPaymentRow> TurnViews(KeptSet set, string destination, HashSet<string> ownScripts) =>
            Reduced(set, destination, ownScripts, set.Tokens != null && set.Tokens.TryGetValue(destination, out var token) ? TryBytes(token) : null);

        /// <summary>Tests only: the most a large vault's turn has held of its payments since the last <see cref="ClearForTests"/>.</summary>
        internal static long TurnPeakBytesForTests;

        /// <summary>
        /// The vault's kept payments written after <paramref name="afterHeight"/> (BtcAttestStore.EachPaymentChangedSince), packed one at a time,
        /// held by nobody; null once what they hold counts more than <paramref name="mostUnits"/> (BtcWithdrawals.SizeOf), read no further.
        /// <paramref name="unitsRead"/> is what was read either way.
        /// </summary>
        internal static KeptSet? ChangedSince(string scUID, long afterHeight, long seenFrom, long mostUnits, LiteDatabase? db, out long unitsRead)
        {
            var store = db ?? BtcAttestStore.Db;
            Interlocked.Increment(ref _storeReads);
            var payments = new List<PackedPayment>();
            long count = 0, items = 0;
            unitsRead = 0;
            foreach (var whole in BtcAttestStore.EachPaymentChangedSince(scUID, afterHeight, seenFrom, db))
            {
                count++;
                items += (whole.Outputs?.Count ?? 0) + (whole.Inputs?.Count ?? 0);
                unitsRead = count + (items + BtcWithdrawals.OutputsPerUnit - 1) / BtcWithdrawals.OutputsPerUnit;
                if (unitsRead > mostUnits) return null;
                payments.Add(Pack(ViewOf(whole), store!, share: false));
            }
            return KeptSet.Of(payments);
        }

        /// <summary>A script's bytes when it is hex of whole bytes (either case), as a packed script holds them; else null.</summary>
        private static byte[]? TryBytes(string? hex)
        {
            if (hex == null || hex.Length % 2 != 0) return null;
            var lower = hex.ToLowerInvariant();
            if (!IsHex(lower)) return null;
            var bytes = new byte[lower.Length / 2];
            for (var c = 0; c < lower.Length; c += 2) bytes[c / 2] = (byte)(Nibble(lower[c]) << 4 | Nibble(lower[c + 1]));
            return bytes;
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
                var readAt = _thisBlock.TryGetValue(key, out var read) ? read.Set.Payments.FindIndex(v => v.Id == row.Id) : -1;
                var inPlace = (kept == null || (keptAt >= 0 && SameButClaim(kept.Payments[keptAt], row)))
                    && (read == null || (readAt >= 0 && SameButClaim(read.Set.Payments[readAt], row)));
                if (!inPlace)
                {
                    Remove(key);
                    RemoveBlock(key);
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
                if (read != null)
                {
                    var payment = read.Set.Payments[readAt];
                    var grown = Str(row.ClaimedByRef) - Str(payment.ClaimedByRef);
                    (payment.ClaimedByRef, payment.Dropped, payment.LastModifiedHeight) = (row.ClaimedByRef, row.Dropped, row.LastModifiedHeight);
                    (read.Bytes, _blockBytes) = (read.Bytes + grown, _blockBytes + grown);
                    while (_blockBytes > BlockLimit && _blockUses.First is { } least && least.Value != key) RemoveBlock(least.Value);
                    if (_blockBytes > BlockLimit) RemoveBlock(key);
                }
            }
        }

        private static bool SameButClaim(PackedPayment kept, VaultPaymentRow row) =>
            kept.Txid == row.Txid && kept.SmartContractUID == row.SmartContractUID && kept.SeenAtVfxHeight == row.SeenAtVfxHeight
            && kept.BitcoinHeight == row.BitcoinHeight && kept.ReportHash == row.ReportHash && kept.ReportTimestamp == row.ReportTimestamp
            && kept.InputSats == row.InputSats && kept.WholeOutputCount == row.Outputs.Count;

        /// <summary>Nothing is kept: a store is opened or closed (BtcAttestStore.EnsureIndexes, DbContext.CloseDB), and in tests.</summary>
        internal static void ForgetAll()
        {
            lock (Gate) { _byVault.Clear(); _byTxid.Clear(); _uses.Clear(); ClearBlock(); BlockPeakBytesForTests = 0; TurnPeakBytesForTests = 0; _bytes = 0; _writes++; _indexBytes = 0; foreach (var set in _withViews) set.Last = null; _withViews.Clear(); }
        }

        /// <summary>Tests only: nothing is kept (<see cref="ForgetAll"/>).</summary>
        internal static void ClearForTests() => ForgetAll();

        /// <summary>Tests only: what is kept from block to block stays, what a block read is let go (as at the next block).</summary>
        internal static void NextBlockForTests()
        {
            lock (Gate) ClearBlock();
        }

        private static void Remove(string key)
        {
            if (!_byVault.Remove(key, out var gone)) return;
            _uses.Remove(gone.Use);
            _bytes -= gone.Bytes;
            foreach (var payment in gone.Payments) Release(payment);
        }

        private static PackedPayment Pack(VaultPaymentRow view, LiteDatabase store, bool share = true)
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
            if (share)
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
            var packed = payment.Outputs;
            var outputs = new List<BtcTxOutput>(packed.Sats.Length);
            for (var i = 0; i < packed.Sats.Length; i++)
            {
                var from = i == 0 ? 0 : packed.Ends[i - 1];
                outputs.Add(new BtcTxOutput
                {
                    Sats = packed.Sats[i],
                    ScriptHex = packed.Odd != null && packed.Odd.TryGetValue(i, out var odd) ? odd! : Hex(packed.Scripts.AsSpan(from, packed.Ends[i] - from)),
                });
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
            + (payment.Inputs is { } inputs ? 24 + inputs.Length : 32 + payment.OddInputs!.Sum(i => 8 + Str(i))) + IndexBytesOf(payment);

        /// <summary>The most a payment takes in its set's index by destination once built (<see cref="IndexOf"/>): counted with it from the start.</summary>
        private static long IndexBytesOf(PackedPayment payment)
        {
            var bytes = 20L; // its place by age, its total and what it paid the vault's keys
            foreach (var sats in payment.Outputs.Sats) if (sats >= BtcCanonicalWithdrawal.DustSats) bytes += 16;
            return bytes;
        }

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
            var at = view.Outputs.FindIndex(o => ReferenceEquals(o, paid));
            var place = view.WholePlaces is { } places && at >= 0 ? places[at] : at;
            foreach (var output in whole.Outputs)
                if (output.Sats >= BtcCanonicalWithdrawal.DustSats && place-- == 0) return output;
            throw new System.IO.IOException($"Kept payment {whole.Id} reads back without the output it was matched on.");
        }
    }
}
