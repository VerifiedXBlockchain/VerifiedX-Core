using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        // Share the store's answer at each payment. Only when there is no fixed row does
        // the payment asked about first supply alternatives, in its own order.
        internal sealed class SignedWalk
        {
            private readonly record struct Key(string Vault, string Txid, bool Exits, string? Note = null);
            private sealed record Link(string Reference, VaultPin Pin);
            private sealed record Tail(long Version, VaultPin End);
            private sealed record Step(Key Key, Link? Next)
            {
                public int Units => 1 + (Next?.Pin.Inputs.Count ?? 0);
                public string? Reference => Key.Note ?? Next?.Reference;
                // A walk without notes that reached a miss can skip this suffix until a write.
                public volatile Tail? Through;
            }

            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, Book> Books = new();
            internal static void Watch(LiteDatabase db, StoreRoom.CollectionRevision rows) => Books.Add(db, new Book(db, rows));
            internal static int? CapacityForTests;

            private sealed class Book
            {
                private readonly StoreRoom.CollectionRevision _rows;
                private readonly Dictionary<Key, LinkedListNode<Step>> _steps = new();
                private readonly LinkedList<Step> _used = new();
                private readonly SortedDictionary<string, HashSet<Key>> _byReference;
                private readonly Dictionary<string, HashSet<Key>> _byPayment = new(StringComparer.Ordinal);
                private long _at;
                private int _units;

                public Book(LiteDatabase db, StoreRoom.CollectionRevision rows)
                {
                    _rows = rows;
                    _byReference = new(Comparer<string>.Create(db.Collation.Compare));
                    _at = rows.Version;
                }

                // No store reads under the book lock. A changed row may have lost its old
                // pin, or become the first choice for any of the payments it now names.
                public long? Ready(LiteDatabase db)
                {
                    if (_rows.CommittedVersion is not long now) return null;
                    long prior;
                    lock (_steps)
                    {
                        prior = _at;
                        if (prior == now) return now;
                        if (prior > now) return null;
                    }
                    var (_, ids) = _rows.Since(prior);
                    var clear = ids == null || ids.Any(id => !id.IsString);
                    var payments = new HashSet<string>(StringComparer.Ordinal);
                    if (!clear)
                        foreach (var some in ids!.Chunk(256))
                            foreach (var row in db.GetCollection(BtcAttestStore.Withdrawals).Query().Where(DbQuery.In("_id", some))
                                .Select("{ Pins: $.Pins[*].Txid }").ToEnumerable())
                                foreach (var pin in row["Pins"].AsArray)
                                    if (pin.IsString) payments.Add(pin.AsString);

                    lock (_steps)
                    {
                        if (_at == now) return now;
                        if (_at != prior || _rows.CommittedVersion != now) return null;
                        if (clear)
                        {
                            _steps.Clear();
                            _byReference.Clear();
                            _byPayment.Clear();
                            _used.Clear();
                            _units = 0;
                        }
                        else
                        {
                            foreach (var id in ids!) Drop(_byReference.GetValueOrDefault(id.AsString));
                            foreach (var txid in payments) Drop(_byPayment.GetValueOrDefault(txid));
                        }
                        return _at = now;
                    }
                }

                private void Drop(HashSet<Key>? keys)
                {
                    if (keys != null)
                        foreach (var key in keys.ToArray()) Remove(_steps[key]);
                }

                private void Remove(LinkedListNode<Step> node)
                {
                    var step = node.Value;
                    _steps.Remove(step.Key);
                    _used.Remove(node);
                    _units -= step.Units;
                    if (step.Reference is { } r && _byReference[r].Remove(step.Key) && _byReference[r].Count == 0)
                        _byReference.Remove(r);
                    if (step.Key.Note == null && _byPayment[step.Key.Txid].Remove(step.Key) && _byPayment[step.Key.Txid].Count == 0)
                        _byPayment.Remove(step.Key.Txid);
                }

                public Step? Get(Key key, long version)
                {
                    lock (_steps)
                    {
                        if (_at != version || !_steps.TryGetValue(key, out var node)) return null;
                        _used.Remove(node);
                        _used.AddLast(node);
                        return node.Value;
                    }
                }

                public void Keep(long version, List<Step>? reads, List<Step>? path, VaultPin? end)
                {
                    lock (_steps)
                    {
                        if (_at != version || _rows.CommittedVersion != version) return;
                        if (reads != null)
                            foreach (var step in reads) Add(step);
                        if (path != null && end != null)
                        {
                            var tail = new Tail(version, end);
                            foreach (var step in path) step.Through = tail;
                        }
                    }
                }

                private void Add(Step step)
                {
                    if (_steps.ContainsKey(step.Key)) return;
                    var capacity = CapacityForTests ?? 100_000;
                    if (step.Units > capacity) return;
                    while (_units + step.Units > capacity) Remove(_used.First!);
                    _steps.Add(step.Key, _used.AddLast(step));
                    _units += step.Units;
                    if (step.Reference is { } r)
                    {
                        if (!_byReference.TryGetValue(r, out var keys)) _byReference.Add(r, keys = new());
                        keys.Add(step.Key);
                    }
                    if (step.Key.Note == null)
                    {
                        if (!_byPayment.TryGetValue(step.Key.Txid, out var keys)) _byPayment.Add(step.Key.Txid, keys = new());
                        keys.Add(step.Key);
                    }
                }
            }

            public static VaultPin? End(LiteDatabase db, string vault, string first, bool exits, List<PaymentSignedFor>? told)
            {
                Books.TryGetValue(db, out var book);
                var version = book?.Ready(db);
                var own = false;
                List<Step>? reads = null;
                Step Read(Key key)
                {
                    if (version is long at && book!.Get(key, at) is { } found) return found;
                    if (reads == null)
                    {
                        own = db.BeginTrans();
                        reads = new();
                    }
                    SignedLinksReadForTests++;
                    var step = new Step(key, Next(db, key));
                    if (version.HasValue) reads.Add(step);
                    return step;
                }

                var seen = new HashSet<string>(StringComparer.Ordinal);
                var path = version.HasValue && told is not { Count: > 0 } ? new List<Step>() : null;
                VaultPin? last = null;
                try
                {
                    for (var id = first; ; id = last.Txid)
                    {
                        if (!seen.Add(id))
                        {
                            path = null; // a cycle ends according to where the walk began
                            break;
                        }
                        var step = Read(new(vault, id, exits));
                        if (path != null && step.Through is { } tail && tail.Version == version)
                        {
                            last = tail.End;
                            break;
                        }
                        var next = step.Next;
                        if (next == null && told != null)
                            foreach (var note in told)
                                if (note.Txid == id && !string.IsNullOrEmpty(note.Ref)
                                    && Read(new(vault, id, exits, note.Ref)).Next is { } noted)
                                {
                                    next = noted;
                                    break;
                                }
                        if (next == null) break;
                        path?.Add(step);
                        last = next.Pin;
                    }
                }
                finally { if (own) db.Commit(); }
                if (version is long at && (reads != null || path?.Count > 0)) book!.Keep(at, reads, path, last);
                return last;
            }

            // Only the identity of each pin and the figures of the one that paid are needed.
            // Do not bring the Bitcoin transactions into a booking, or fetch the same row by id.
            private const string Short = "{ _id: $._id, SmartContractUID: $.SmartContractUID, State: $.State, IsSweep: $.IsSweep, "
                + "IsBridgeExit: $.IsBridgeExit, SettledTxid: $.SettledTxid, Pins: MAP($.Pins[*] => { Txid: @.Txid, "
                + "ByUnfixedPayment: @.ByUnfixedPayment, Inputs: @.Inputs, DestinationSats: @.DestinationSats, ChangeSats: @.ChangeSats, FeeSats: @.FeeSats }) }";

            private static Link? Next(LiteDatabase db, Key key)
            {
                var (vault, txid, exits, note) = key;
                IEnumerable<VaultWithdrawalRow> Read(BsonExpression where) =>
                    db.GetCollection(BtcAttestStore.Withdrawals).Query().Where(where).Select(Short).ToEnumerable()
                        .Select(doc => db.Mapper.ToObject<VaultWithdrawalRow>(doc));

                var pins = BsonExpression.Create(BtcAttestStore.PinTxidIndexExpression + " ANY = @0", new BsonValue(txid));
                var candidates = note != null ? Read(DbQuery.EQ("_id", note)) : Read(pins).Where(r => (string.IsNullOrEmpty(vault) ? vault == r.SmartContractUID
                        : !string.IsNullOrEmpty(r.SmartContractUID) && db.Collation.Compare(r.SmartContractUID, vault) == 0)
                    && r.Pins.Any(p => p.Txid == txid && p.ByUnfixedPayment != true))
                    .OrderBy(r => r.Ref, StringComparer.Ordinal);
                foreach (var row in candidates)
                    if (row.State == VaultWithdrawalState.Settled && !row.IsSweep && row.SettledTxid != txid && (exits || !row.IsBridgeExit)
                        && row.Pins.FirstOrDefault(p => p.Txid == row.SettledTxid && p.ByUnfixedPayment == true) is { } by)
                        return new(row.Ref, by);
                return null;
            }
        }
    }
}
