using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        // One walk belongs to the payment asked about. Its list of signed-for references comes
        // from that payment, not from the intermediate payments. A different list can give a
        // different answer even for the same first transaction.
        internal sealed class SignedWalk
        {
            private sealed class Book
            {
                public readonly StoreRoom.CollectionRevision Rows;
                public Book(StoreRoom.CollectionRevision rows) => Rows = rows;
                public readonly Dictionary<(string Vault, string First, bool Exits), Entry> Paths = new();
                public int Units;
            }

            private sealed class Entry
            {
                public SignedWalk? Walk;
                public int Units;
            }

            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, Book> Books = new();
            internal static void Watch(LiteDatabase db, StoreRoom.CollectionRevision rows) => Books.Add(db, new Book(rows));

            private long _version;
            private readonly HashSet<string> _followed = new(StringComparer.Ordinal);
            private readonly SortedSet<string> _references;
            private (string Txid, string Ref)[] _told = Array.Empty<(string, string)>();
            private VaultPin? _last;

            private SignedWalk(LiteDatabase db) =>
                _references = new(Comparer<string>.Create(db.Collation.Compare));

            // A transaction may see older rows or its own uncommitted changes. Outside one,
            // share only a completed read at a single revision, and wait only for this payment.
            public static VaultPin? End(LiteDatabase db, string vault, string first, bool exits, List<PaymentSignedFor>? told)
            {
                if (!Books.TryGetValue(db, out var book) || !book.Rows.SameForAll)
                    return new SignedWalk(db).Follow(db, vault, first, exits, told);

                var key = (vault, first, exits);
                Entry entry;
                lock (book)
                {
                    if (!book.Paths.TryGetValue(key, out entry!))
                    {
                        if (book.Paths.Count >= 4096) { book.Paths.Clear(); book.Units = 0; }
                        book.Paths[key] = entry = new Entry();
                    }
                }
                lock (entry)
                {
                    var version = book.Rows.Version;
                    if (!book.Rows.SameForAll) return new SignedWalk(db).Follow(db, vault, first, exits, told);
                    var walk = entry.Walk;
                    entry.Walk = null; // a failed read must not publish a partial walk
                    if (walk == null || !walk.StillHolds(db, book.Rows, version, first, told, out var again))
                    {
                        walk = new SignedWalk(db);
                        again = true;
                    }
                    if (again) walk.Follow(db, vault, first, exits, told);
                    if (book.Rows.SameForAll && book.Rows.Version == version)
                    {
                        walk._version = version;
                        lock (book)
                        {
                            if (book.Paths.GetValueOrDefault(key) == entry)
                            {
                                book.Units -= entry.Units;
                                entry.Units = walk._followed.Count + walk._told.Length + (walk._last?.Inputs.Count ?? 0);
                                book.Units += entry.Units;
                                if (book.Units > 100_000 && book.Paths.Count > 1)
                                {
                                    book.Paths.Clear();
                                    book.Paths[key] = entry;
                                    book.Units = entry.Units;
                                }
                                entry.Walk = walk;
                            }
                        }
                    }
                    return walk._last;
                }
            }

            // The last id, unless it closed a cycle, was asked for but did not lead anywhere.
            // A new pin or a new note there extends the walk. An earlier link changing starts it
            // over. A write elsewhere, including on another vault, leaves the answer alone.
            private bool StillHolds(LiteDatabase db, StoreRoom.CollectionRevision rows, long version, string first,
                List<PaymentSignedFor>? told, out bool again)
            {
                again = false;
                var end = _last?.Txid ?? first;
                if ((told?.Count ?? 0) < _told.Length) return false;
                for (int i = 0; i < (told?.Count ?? 0); i++)
                {
                    var note = told![i];
                    if (i < _told.Length)
                    {
                        if (_told[i] != (note.Txid, note.Ref)) return false;
                    }
                    else
                    {
                        if (_followed.Contains(note.Txid)) return false;
                        again = true;
                    }
                }
                if (_version == version) return true;
                var (_, ids) = rows.Since(_version);
                if (ids == null || ids.Any(id => !id.IsString || _references.Contains(id.AsString))) return false;
                foreach (var some in ids.Chunk(256))
                    foreach (var row in db.GetCollection(BtcAttestStore.Withdrawals).Query().Where(DbQuery.In("_id", some))
                        .Select("{ Pins: $.Pins[*].Txid }").ToEnumerable())
                        foreach (var pin in row["Pins"].AsArray)
                        {
                            if (_followed.Contains(pin.AsString)) return false;
                            if (pin.AsString == end) again = true;
                        }
                return true;
            }

            private VaultPin? Follow(LiteDatabase db, string vault, string first, bool exits, List<PaymentSignedFor>? told)
            {
                if (told != null)
                {
                    _told = told.Select(t => (t.Txid, t.Ref)).ToArray();
                    foreach (var note in _told) _references.Add(note.Ref);
                }
                var txid = _last?.Txid ?? first;
                // One collection view for the walk. Opening its indexes once matters for long chains.
                var own = db.BeginTrans();
                try
                {
                    while (!_followed.Contains(txid))
                    {
                        SignedLinksReadForTests++;
                        var next = Next(db, vault, txid, exits);
                        if (next == null) break;
                        _references.Add(next.Value.Reference);
                        _followed.Add(txid);
                        _last = next.Value.Pin;
                        txid = _last.Txid;
                    }
                    return _last;
                }
                finally { if (own) db.Commit(); }
            }

            // Only the identity of each pin and the figures of the one that paid are needed.
            // Do not bring the Bitcoin transactions into a booking, or fetch the same row by id.
            private const string Short = "{ _id: $._id, SmartContractUID: $.SmartContractUID, State: $.State, IsSweep: $.IsSweep, "
                + "IsBridgeExit: $.IsBridgeExit, SettledTxid: $.SettledTxid, Pins: MAP($.Pins[*] => { Txid: @.Txid, "
                + "ByUnfixedPayment: @.ByUnfixedPayment, Inputs: @.Inputs, DestinationSats: @.DestinationSats, ChangeSats: @.ChangeSats, FeeSats: @.FeeSats }) }";

            private (string Reference, VaultPin Pin)? Next(LiteDatabase db, string vault, string txid, bool exits)
            {
                IEnumerable<VaultWithdrawalRow> Read(BsonExpression where) =>
                    db.GetCollection(BtcAttestStore.Withdrawals).Query().Where(where).Select(Short).ToEnumerable()
                        .Select(doc => db.Mapper.ToObject<VaultWithdrawalRow>(doc));

                var pins = BsonExpression.Create(BtcAttestStore.PinTxidIndexExpression + " ANY = @0", new BsonValue(txid));
                var fixedFor = Read(pins).Where(r => (string.IsNullOrEmpty(vault) ? vault == r.SmartContractUID
                        : !string.IsNullOrEmpty(r.SmartContractUID) && db.Collation.Compare(r.SmartContractUID, vault) == 0)
                    && r.Pins.Any(p => p.Txid == txid && p.ByUnfixedPayment != true))
                    .OrderBy(r => r.Ref, StringComparer.Ordinal);
                var noted = _told.Where(t => t.Txid == txid && !string.IsNullOrEmpty(t.Ref)).SelectMany(t => Read(DbQuery.EQ("_id", t.Ref)));
                foreach (var row in fixedFor.Concat(noted))
                    if (row.State == VaultWithdrawalState.Settled && !row.IsSweep && row.SettledTxid != txid && (exits || !row.IsBridgeExit)
                        && row.Pins.FirstOrDefault(p => p.Txid == row.SettledTxid && p.ByUnfixedPayment == true) is { } by)
                        return (row.Ref, by);
                return null;
            }
        }
    }
}
