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

            // The link a walk ended with: the payment it was found at, and the one it leads to.
            private sealed record Tail(long Version, Key From, string To);

            // Where one payment leads, and the row that says so. What the payments spend is read once, at the end of a walk:
            // a step takes the same room for each of them.
            private sealed class Step
            {
                public readonly Key Key;
                public readonly string? Next;
                // The marks a write drops this step by: of the row that decided it, and of the payment, which another row can come
                // to decide. What a note says hangs on its row alone. Two that share a mark only cost a read.
                public readonly int? Row, Payment;
                public Step? NextOfRow, NextOfPayment, PriorOfRow, PriorOfPayment, Older, Newer;
                // A walk without notes that reached a miss can skip this suffix until a write.
                public volatile Tail? Through;

                public Step(Key key, string? next, int? row) => (Key, Next, Row, Payment) = (key, next, row, key.Note == null ? key.Txid.GetHashCode() : null);
            }

            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, Book> Books = new();
            internal static void Watch(LiteDatabase db, StoreRoom.CollectionRevision rows) => Books.Add(db, new Book(rows));

            /// <summary>The most steps kept: about 93 MB, a step with the id of its payment takes 343 bytes.</summary>
            private const int MostSteps = 260_000;
            internal static int? CapacityForTests;

            // The mark of a row's id is the same for each spelling the store takes for one.
            private static int MarkOf(LiteDatabase db, string reference) => db.Collation.Culture.CompareInfo.GetHashCode(reference, db.Collation.SortOptions);

            private sealed class Book
            {
                private readonly StoreRoom.CollectionRevision _rows;
                private readonly Dictionary<Key, Step> _steps = new();
                private Step? _oldest, _newest;
                // By the end of each mark the first step that has it; the others follow through the steps themselves.
                private Step?[]? _byRow, _byPayment;
                private long _at;

                public Book(StoreRoom.CollectionRevision rows) => (_rows, _at) = (rows, rows.Version);

                private ref Step? First(int mark, bool row) => ref (row ? _byRow : _byPayment)![mark & (_byRow!.Length - 1)];
                private static ref Step? Next(Step step, bool row) => ref row ? ref step.NextOfRow : ref step.NextOfPayment;
                private static ref Step? Prior(Step step, bool row) => ref row ? ref step.PriorOfRow : ref step.PriorOfPayment;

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
                        if (_steps.Count == 0) return _at = now;
                    }
                    var (_, ids) = _rows.Since(prior);
                    var clear = ids == null || ids.Any(id => !id.IsString);
                    HashSet<int> written = new(), pinned = new();
                    if (!clear)
                        foreach (var some in ids!.Chunk(256))
                        {
                            foreach (var id in some) written.Add(MarkOf(db, id.AsString));
                            foreach (var row in db.GetCollection(BtcAttestStore.Withdrawals).Query().Where(DbQuery.In("_id", some))
                                .Select("{ Pins: $.Pins[*].Txid }").ToEnumerable())
                                foreach (var pin in row["Pins"].AsArray)
                                    if (pin.IsString) pinned.Add(pin.AsString.GetHashCode());
                        }

                    lock (_steps)
                    {
                        if (_at == now) return now;
                        if (_at != prior || _rows.CommittedVersion != now) return null;
                        if (clear)
                        {
                            _steps.Clear();
                            _oldest = _newest = null;
                            _byRow = _byPayment = null;
                        }
                        else if (_steps.Count > 0)
                        {
                            foreach (var mark in written) Drop(mark, row: true);
                            foreach (var mark in pinned) Drop(mark, row: false);
                        }
                        return _at = now;
                    }
                }

                public Step? Get(Key key, long version)
                {
                    lock (_steps) return _at == version && _steps.TryGetValue(key, out var step) ? step : null;
                }

                // The steps used longest ago make room. A walk is used from its end to its start:
                // of one longer than the room the start stays, and leads on to the end by itself until a write.
                public void Keep(long version, List<Step> walked, List<Step>? path, Tail? end)
                {
                    lock (_steps)
                    {
                        if (_at != version || _rows.CommittedVersion != version) return;
                        if (path != null && end != null)
                            foreach (var step in path) step.Through = end;
                        _byRow ??= new Step?[1 << 18];
                        _byPayment ??= new Step?[1 << 18];
                        for (var i = walked.Count - 1; i >= 0; i--)
                        {
                            var step = walked[i];
                            if (_steps.TryGetValue(step.Key, out var kept)) Remove(kept);
                            else if (_steps.Count >= (CapacityForTests ?? MostSteps)) Remove(_oldest!);
                            _steps.Add(step.Key, step);
                            Mark(step, step.Row, row: true);
                            Mark(step, step.Payment, row: false);
                            step.Older = _newest;
                            if (_newest != null) _newest.Newer = step;
                            _newest = step;
                            _oldest ??= step;
                        }
                    }
                }

                private void Mark(Step step, int? mark, bool row)
                {
                    if (mark is not int own) return;
                    ref var first = ref First(own, row);
                    if (first != null) Prior(first, row) = step;
                    Next(step, row) = first;
                    first = step;
                }

                private void Unmark(Step step, int? mark, bool row)
                {
                    if (mark is not int own) return;
                    var (prior, next) = (Prior(step, row), Next(step, row));
                    if (prior != null) Next(prior, row) = next; else First(own, row) = next;
                    if (next != null) Prior(next, row) = prior;
                    Prior(step, row) = Next(step, row) = null;
                }

                private void Drop(int mark, bool row)
                {
                    for (var step = First(mark, row); step != null;)
                    {
                        var next = Next(step, row);
                        if ((row ? step.Row : step.Payment) == mark) Remove(step);
                        step = next;
                    }
                }

                private void Remove(Step step)
                {
                    _steps.Remove(step.Key);
                    Unmark(step, step.Row, row: true);
                    Unmark(step, step.Payment, row: false);
                    if (step.Older != null) step.Older.Newer = step.Newer; else _oldest = step.Newer;
                    if (step.Newer != null) step.Newer.Older = step.Older; else _newest = step.Older;
                    step.Older = step.Newer = null;
                }
            }

            /// <summary>Takes up what was written since the last block: left until the next booking, it could be more than the store tells apart.</summary>
            public static void TakeUpWrites(LiteDatabase db)
            {
                if (Books.TryGetValue(db, out var book)) book.Ready(db);
            }

            public static VaultPin? End(LiteDatabase db, string vault, string first, bool exits, List<PaymentSignedFor>? told)
            {
                Books.TryGetValue(db, out var book);
                // The row a kept walk ends on was written since: the store alone is followed.
                return Follow(db, book, vault, first, exits, told, out var end) || Follow(db, null, vault, first, exits, told, out end) ? end : null;
            }

            private static bool Follow(LiteDatabase db, Book? book, string vault, string first, bool exits, List<PaymentSignedFor>? told, out VaultPin? end)
            {
                var version = book?.Ready(db);
                bool own = false, reading = false;
                var walked = new List<Step>();
                (Key From, VaultPin By)? read = null;
                Step Read(Key key)
                {
                    if (version is long at && book!.Get(key, at) is { } found)
                    {
                        walked.Add(found);
                        return found;
                    }
                    if (!reading) (reading, own) = (true, db.BeginTrans());
                    SignedLinksReadForTests++;
                    var step = Next(db, key, out var by);
                    if (by != null) read = (key, by);
                    if (version.HasValue) walked.Add(step);
                    return step;
                }

                var seen = new HashSet<string>(StringComparer.Ordinal);
                var path = version.HasValue && told is not { Count: > 0 } ? new List<Step>() : null;
                Tail? last = null;
                try
                {
                    for (var id = first; ; id = last.To)
                    {
                        if (!seen.Add(id))
                        {
                            path = null; // a cycle ends according to where the walk began
                            break;
                        }
                        var step = Read(new(vault, id, exits));
                        if (path != null && step.Through is { } tail && tail.Version == version)
                        {
                            last = tail;
                            break;
                        }
                        if (step.Next == null && told != null)
                            foreach (var note in told)
                                if (note.Txid == id && !string.IsNullOrEmpty(note.Ref)
                                    && Read(new(vault, id, exits, note.Ref)) is { Next: not null } noted)
                                {
                                    step = noted;
                                    break;
                                }
                        if (step.Next == null) break;
                        path?.Add(step);
                        last = new(version ?? 0, step.Key, step.Next);
                    }
                    end = null;
                    if (last != null)
                    {
                        end = read is { } it && it.From == last.From ? it.By : null;
                        if (end == null)
                        {
                            ReadingTheEndForTests?.Invoke();
                            Next(db, last.From, out end);
                        }
                        if (end?.Txid != last.To) return false;
                    }
                }
                finally { if (own) db.Commit(); }
                if (version is long now && walked.Count > 0) book!.Keep(now, walked, path, last);
                return true;
            }

            /// <summary>Tests only: before the last payment of a walk over kept steps is read once more, for what it spends.</summary>
            internal static Action? ReadingTheEndForTests;

            // Only the identity of each pin and the figures of the one that paid are needed.
            // Do not bring the Bitcoin transactions into a booking, or fetch the same row by id.
            private static readonly BsonExpression Short = BsonExpression.Create("{ _id: $._id, SmartContractUID: $.SmartContractUID, State: $.State, IsSweep: $.IsSweep, "
                + "IsBridgeExit: $.IsBridgeExit, SettledTxid: $.SettledTxid, Pins: MAP($.Pins[*] => { Txid: @.Txid, "
                + "ByUnfixedPayment: @.ByUnfixedPayment, Inputs: @.Inputs, DestinationSats: @.DestinationSats, ChangeSats: @.ChangeSats, FeeSats: @.FeeSats }) }");

            private static Step Next(LiteDatabase db, Key key, out VaultPin? by)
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
                        && row.Pins.FirstOrDefault(p => p.Txid == row.SettledTxid && p.ByUnfixedPayment == true) is { } paid)
                    {
                        by = paid;
                        return new(key, paid.Txid, MarkOf(db, note ?? row.Ref));
                    }
                by = null;
                return new(key, null, note == null ? null : MarkOf(db, note));
            }
        }
    }
}
