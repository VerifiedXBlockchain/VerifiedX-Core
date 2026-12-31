using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcAttestStore
    {
        /// <summary>
        /// A vault's keys with their coins, as <see cref="CoinsByKey"/> gives them, and what is needed to read again only the rows that were
        /// written since.
        /// </summary>
        /// <remarks>
        /// Whoever writes rows of a vault's keys gives the vault a new mark in the same transaction, after the rows (<see cref="MarkVault"/>), and
        /// a mark is never used again. So the mark a reader finds says which rows it sees: a writer its own, a reader beside it those from before,
        /// and after a rollback the old ones again. The writes this operation makes itself are noted with the mark before and after. When every one
        /// since the last reading is known, only the rows they name are read again. Otherwise all of them are, so also when a write that was read
        /// has been taken back.
        /// </remarks>
        private sealed class KeyList
        {
            private readonly string _vault;
            private readonly LiteDatabase _db;
            private readonly Dictionary<string, KeyCoinRow> _named = new(StringComparer.Ordinal); // by script, as stored
            private KeyCoinRow? _early; // of the coins that name no script, under the vault's first key
            private readonly List<KeyCoinRow> _order; // as handed out: no row in it is changed any more, another takes its place
            private readonly Dictionary<long, (long Before, string?[] Scripts)> _steps = new();
            private long _mark;

            public KeyList(string vault, LiteDatabase db, long mark)
            {
                (_vault, _db, _mark, Followed) = (vault, db, mark, true);
                var prefix = KeyCoinPart(vault) + "|";
                foreach (var row in db.GetCollection<KeyCoinRow>(KeyCoins).Find(DbQuery.Between("_id", prefix, prefix + "2")))
                {
                    if (row.Vault != vault || string.IsNullOrEmpty(row.ScriptHex)) continue;
                    if (row.Id == prefix + "0") _early = Taken(row, early: true);
                    else
                    {
                        Followed &= row.Id == KeyCoinId(vault, row.ScriptHex); // or it could not be found again by its script
                        Taken(row, early: false);
                        if (_named.TryGetValue(row.ScriptHex, out var same)) same.Add(row);
                        else _named.Add(row.ScriptHex, row);
                    }
                }
                _named.TrimExcess(); // grown by doubling, up to half of it can be empty
                _order = new(_named.Count + 1);
                foreach (var script in _named.Keys) _order.Add(Of(script)!);
                if (_early != null && !_named.ContainsKey(_early.ScriptHex)) _order.Add(_early);
                _order.Sort(InOrder);
            }

            /// <summary>Whether the rows can be read again one by one.</summary>
            public bool Followed { get; }
            public int Count => _order.Count;
            public bool IsOf(LiteDatabase db) => ReferenceEquals(_db, db);
            public List<KeyCoinRow> Rows() => new(_order);

            // Beside its script a row's own keys in the store are long, and nobody asks for them here.
            private KeyCoinRow Taken(KeyCoinRow row, bool early)
            {
                (row.Id, row.KeyLookup, row.SweepOrder, row.Vault) = ("", "", null, _vault);
                if (early) row.EarlyMark = row.FreeMark;
                else row.NamedMark = row.FreeMark;
                return row;
            }

            private static int InOrder(KeyCoinRow a, KeyCoinRow b)
            {
                var by = a.Generation.CompareTo(b.Generation);
                if (by == 0) by = b.Sibling.CompareTo(a.Sibling);
                return by != 0 ? by : string.CompareOrdinal(a.ScriptHex, b.ScriptHex);
            }

            /// <summary>What is handed out for a script. The first key's two rows are added up in a third, so that either can be read again alone.</summary>
            private KeyCoinRow? Of(string script)
            {
                var named = _named.GetValueOrDefault(script);
                if (_early == null || _early.ScriptHex != script) return named;
                if (named == null) return _early;
                var both = _early.Copy();
                both.Add(named);
                return both;
            }

            public void Note(long mark, long before, string?[] scripts)
            {
                if (_steps.Count >= MostKeyListSteps) _steps.Clear(); // all rows are read again then
                _steps[mark] = (before, scripts);
            }

            /// <summary>Brings the list to what this reader sees now. False when all of it has to be read again.</summary>
            public bool Follow()
            {
                var now = KeysMarkOf(_vault, _db);
                if (now == 0) return false;
                if (now != _mark)
                {
                    if (WrittenUpTo(now) is not { } scripts || scripts.Count > LeastKeptKeys + Count / 4) return false;
                    if (!ReadAgain(scripts) || KeysMarkOf(_vault, _db) != now) return false;
                    _mark = now;
                }
                _steps.Clear();
                return true;
            }

            // Back from the mark that stands now to the one last read. Null when a write between them is not known.
            private HashSet<string?>? WrittenUpTo(long mark)
            {
                var scripts = new HashSet<string?>(StringComparer.Ordinal);
                while (mark != _mark)
                {
                    if (mark < _mark || !_steps.TryGetValue(mark, out var step)) return null;
                    scripts.UnionWith(step.Scripts);
                    mark = step.Before;
                }
                return scripts;
            }

            private bool ReadAgain(HashSet<string?> scripts)
            {
                var rows = _db.GetCollection<KeyCoinRow>(KeyCoins);
                var read = new List<(string? Script, KeyCoinRow? Row)>(scripts.Count);
                var changed = new HashSet<string>(StringComparer.Ordinal);
                foreach (var script in scripts)
                {
                    var row = rows.FindById(KeyCoinId(_vault, script));
                    if (row != null && (row.Vault != _vault || string.IsNullOrEmpty(row.ScriptHex))) row = null;
                    if (script == null)
                    {
                        if (_early != null) changed.Add(_early.ScriptHex);
                        if (row != null) changed.Add(row.ScriptHex);
                    }
                    else if (row != null && row.ScriptHex != script) return false;
                    else changed.Add(script);
                    read.Add((script, row == null ? null : Taken(row, early: script == null)));
                }
                foreach (var script in changed)
                {
                    if (Of(script) is not { } old) continue;
                    var at = _order.BinarySearch(old, Comparer<KeyCoinRow>.Create(InOrder));
                    if (at < 0) return false;
                    _order.RemoveAt(at);
                }
                foreach (var (script, row) in read)
                {
                    if (script == null) _early = row;
                    else if (row == null) _named.Remove(script);
                    else _named[script] = row;
                }
                foreach (var script in changed)
                {
                    if (Of(script) is not { } next) continue;
                    var at = _order.BinarySearch(next, Comparer<KeyCoinRow>.Create(InOrder));
                    if (at >= 0) return false;
                    _order.Insert(~at, next);
                }
                return true;
            }
        }

        private const int LeastKeptKeys = 16; // fewer are read as quickly as their mark
        internal static int? LeastKeptKeysForTests;
        private const int MostKeyListSteps = 8_192;
        /// <summary>
        /// The keys one operation keeps at most, of all vaults together: about 510 MB, at some 340 bytes each. A vault that no longer fits is read each
        /// time it is asked for, at each booking of a block. So there is room for more keys than a block can read even once in its time, at about 8
        /// microseconds each: with less, a block that asks about many large vaults would read some of them again and again.
        /// </summary>
        /// <remarks>Two operations hold lists at the same time: the block that is checked and applied, and the choice for the next one. An admission has
        /// them only while it reads one figure (<see cref="VaultFigureReads.Read"/>).</remarks>
        internal const int MostKeptKeys = 1_500_000;
        internal static int? MostKeptKeysForTests;

        /// <summary>
        /// The lists of one operation (<see cref="VaultFigureReads"/>). A vault's sweep fees are worked out again after most writes of a block, and
        /// each time they ask for all its keys, of which a write changes one or two. Another operation starts with none, and the lists go when their
        /// operation ends: work that a block starts and leaves running keeps none of them, and goes by the marks like every other reader. No list is
        /// read while the lock here is held: a write noted meanwhile is one the list does not know, and all its rows are read again.
        /// </summary>
        internal sealed class KeyLists
        {
            private readonly Dictionary<string, KeyList> _lists = new(StringComparer.Ordinal);
            private int _keys;
            private bool _ended;

            /// <summary>Tests only: the keys kept now, in these lists and in those of all operations.</summary>
            internal int KeysForTests { get { lock (_lists) return _keys; } }
            internal static long KeysOfAllForTests => Interlocked.Read(ref _keysOfAll);
            private static long _keysOfAll;

            private void Count(int change)
            {
                _keys += change;
                Interlocked.Add(ref _keysOfAll, change);
            }

            /// <summary>Lets the lists go. With <paramref name="ended"/> none is kept from here on either.</summary>
            internal void LetGo(bool ended = false)
            {
                lock (_lists)
                {
                    _ended |= ended;
                    Count(-_keys);
                    _lists.Clear();
                }
            }

            internal List<KeyCoinRow> Of(string vault, LiteDatabase db)
            {
                KeyList? list;
                lock (_lists)
                    if (_lists.Remove(vault, out list)) Count(-list.Count);
                if (list != null && list.IsOf(db) && list.Follow()) Interlocked.Increment(ref _keyListsFollowed);
                else
                {
                    var mark = KeysMarkOf(vault, db);
                    list = new KeyList(vault, db, mark);
                    if (mark == 0 || !list.Followed || list.Count < (LeastKeptKeysForTests ?? LeastKeptKeys) || KeysMarkOf(vault, db) != mark) return list.Rows();
                }
                var rows = list.Rows();
                lock (_lists)
                    if (!_ended && _keys + list.Count <= (MostKeptKeysForTests ?? MostKeptKeys) && _lists.TryAdd(vault, list)) Count(list.Count);
                return rows;
            }

            internal void Note(LiteDatabase db, string vault, long mark, long before, string?[] scripts)
            {
                lock (_lists)
                    if (_lists.TryGetValue(vault, out var list) && list.IsOf(db)) list.Note(mark, before, scripts);
            }
        }

        private static long _keyListsFollowed;
        /// <summary>Tests only: how often a kept list was given, with none or some of its rows read again.</summary>
        internal static long KeyListsFollowedForTests => Interlocked.Read(ref _keyListsFollowed);
        /// <summary>Tests only: runs in the writer's transaction after each new mark of a vault.</summary>
        internal static Action<LiteDatabase, string>? VaultMarkedForTests;

        private static long KeysMarkOf(string vault, LiteDatabase db) => db.GetCollection<SweptRow>(KeyCoins).FindById(SweptId(vault))?.KeysMark ?? 0;

        /// <summary>
        /// A vault's keys that have free coins or coins held for a payment, the oldest first. Within one operation a list once read is kept and
        /// follows what is written. The rows are for reading only.
        /// </summary>
        internal static List<KeyCoinRow> CoinsByKey(string vault, LiteDatabase? db = null) =>
            VaultFigureReads.KeyLists is { } lists ? lists.Of(vault, db ?? Db) : ReadCoinsByKey(vault, db);

        /// <summary>The same, read from the store whatever is kept.</summary>
        internal static List<KeyCoinRow> ReadCoinsByKey(string vault, LiteDatabase? db = null) => new KeyList(vault, db ?? Db, 0).Rows();
    }
}
