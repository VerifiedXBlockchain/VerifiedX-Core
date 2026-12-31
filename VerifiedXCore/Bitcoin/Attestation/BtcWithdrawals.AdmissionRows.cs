using LiteDB;
using VerifiedXCore.Bitcoin.Models;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// What admissions keep between them of one vault's withdrawal rows (<see cref="PayoutRows"/>), and what its held ones wait for. It goes by
        /// the vault: only a write of its own rows, payments, keys or of its coins' places ends it, not one of another vault, and not a block that is
        /// refused. Else a booking that is only sent to a node, refused ones included, had all the held withdrawals of its vault read again
        /// after every write of any.
        ///
        /// <para>What a block's apply writes of the vault counts from the end of that apply on (<see cref="VaultFigureReads.ForABlocksWrites"/>): until
        /// then an admission is judged by what was kept before the first of those writes, as if it had come a moment earlier. No block, no check of
        /// one and no choice for the next takes anything from here, and each of them judges again what was admitted.</para>
        ///
        /// <para>One admission reads for all that ask of the vault at that moment; those of other vaults do not wait for it. Of a vault that has to
        /// make room only the rows go (<see cref="MostKept"/>): what its held ones wait for stays, so it is not read again for each.</para>
        /// </summary>
        internal sealed class AdmissionRows
        {
            private const int MostVaults = 4_096;
            /// <summary>
            /// The most kept of all vaults together, counted as <see cref="PayoutRows.MostKept"/>, before those nobody has asked for in
            /// <see cref="KeptForBlocks"/> blocks make room. The others stay up to four times that, as many as there: with bookings on several
            /// vaults in turn, the one asked for longest ago is the next to be asked for, and would be read again for each.
            /// </summary>
            internal static int MostKept = 100_000;
            internal const long KeptForBlocks = 2 * BtcAttestRules.TakeRetryBlocks;
            private const int MostHeights = 3; // the tip's and the next, and one behind while the tip moves

            private static readonly object _gate = new(); // of the table and what is counted there; nothing is read under it
            private static readonly Dictionary<string, AdmissionRows> _vaults = new(StringComparer.Ordinal); // by VaultKeyOf
            private static LiteDatabase? _store;
            private static long _asks, _keptOfAll;

            private readonly string _key;
            private long _asked, _askedAt, _counted, _answers; // what is kept of it as last counted, and of that what is in _awaited
            private volatile bool _beingWritten;
            private volatile PayoutRows? _rows;
            // What the held ones wait for, by height and by the vault as it was asked for. The lock of all that is kept of the vault, too.
            private readonly SortedList<long, Dictionary<string, AwaitedRead>> _awaited = new();

            private AdmissionRows(string key) => _key = key;

            /// <summary>Whether a block is writing the vault's rows now. Its height is the tip's already, and so the one asked for is the next.</summary>
            public bool BeingWritten => _beingWritten;

            /// <summary>What is kept of the vault, for a flow that is one transaction's admission; null for any other.</summary>
            public static AdmissionRows? Of(string vault, LiteDatabase? db)
            {
                if (!VaultFigureReads.InAdmission || VaultFigureReads.OffForTests || PaymentIndexOffForTests || string.IsNullOrEmpty(vault) || (db ?? BtcAttestStore.Db) is not { } store) return null;
                var key = VaultKeyOf(store, vault);
                lock (_gate)
                {
                    if (!ReferenceEquals(store, _store)) DropAll();
                    _store = store;
                    if (!_vaults.TryGetValue(key, out var kept)) _vaults[key] = kept = new AdmissionRows(key);
                    (kept._asked, kept._askedAt) = (++_asks, Globals.LastBlock?.Height ?? 0);
                    return kept;
                }
            }

            /// <summary>What <paramref name="ask"/> says of the rows kept of the vault; whoever asks of the same vault meanwhile waits for it.</summary>
            public T Ask<T>(Func<PayoutRows, T> ask)
            {
                try
                {
                    lock (_awaited)
                    {
                        var rows = _rows;
                        if (rows == null) _rows = rows = new PayoutRows(this);
                        return ask(rows);
                    }
                }
                finally { MakeRoom(); }
            }

            /// <summary>
            /// A row that was found among <paramref name="lookedIn"/> is no longer as it was there: looked for among the vault's rows as they are now.
            /// They take the place of the others, for the next that ask.
            /// </summary>
            public T AskAnew<T>(PayoutRows lookedIn, Func<PayoutRows, T> ask)
            {
                var now = new PayoutRows(this);
                var said = ask(now);
                lock (_awaited)
                    if (ReferenceEquals(_rows, lookedIn)) _rows = now;
                MakeRoom();
                return said;
            }

            /// <summary>What the held ones wait for at the height; while a block writes the vault, as last worked out before it. Null when not known.</summary>
            public AwaitedRead? Awaited(string vault, long vfxHeight)
            {
                lock (_awaited)
                    return _awaited.TryGetValue(vfxHeight, out var at) || _beingWritten && _awaited.Count > 0 && (at = _awaited.Values[^1]) != null ? at.GetValueOrDefault(vault) : null;
            }

            public void Keep(string vault, long vfxHeight, AwaitedRead read)
            {
                lock (_awaited)
                {
                    if (!_awaited.TryGetValue(vfxHeight, out var at))
                    {
                        if (_awaited.Count >= MostHeights) _awaited.RemoveAt(0);
                        _awaited[vfxHeight] = at = new(StringComparer.Ordinal);
                    }
                    at[vault] = read;
                }
                MakeRoom();
            }

            // ── What ends it ──────────────────────────────────────────────────────────────────────────────

            /// <summary>Rows of the vault were written, or with none named may have been of any: what is kept of them is let go.</summary>
            public static void Drop(LiteDatabase? store, string? vault)
            {
                if (store == null) return;
                var key = string.IsNullOrEmpty(vault) ? null : VaultKeyOf(store, vault);
                lock (_gate)
                {
                    if (!ReferenceEquals(store, _store)) return;
                    if (key == null) DropAll();
                    else if (_vaults.Remove(key, out var kept)) _keptOfAll -= kept._counted;
                }
                DroppedForTests?.Invoke();
            }

            /// <summary>Test seam: runs in the writer's flow each time what is kept was let go, before the write returns.</summary>
            internal static Action? DroppedForTests;

            /// <summary>A block has begun to write rows of the vault, and lets go what is kept of them when it is through.</summary>
            public static void WrittenByABlock(LiteDatabase store, string vault)
            {
                var key = VaultKeyOf(store, vault);
                lock (_gate)
                    if (ReferenceEquals(store, _store) && _vaults.TryGetValue(key, out var kept)) kept._beingWritten = true;
            }

            private static void DropAll()
            {
                _vaults.Clear();
                _keptOfAll = 0;
            }

            // ── Room ──────────────────────────────────────────────────────────────────────────────────────

            private void MakeRoom()
            {
                long units;
                lock (_awaited)
                {
                    _answers = _awaited.Values.Sum(at => at.Values.Sum(read => 1L + read.Payments.Count));
                    units = _answers + (_rows?.Units ?? 0);
                }
                lock (_gate)
                {
                    if (!_vaults.TryGetValue(_key, out var now) || !ReferenceEquals(now, this)) return; // let go meanwhile
                    _keptOfAll += units - _counted;
                    _counted = units;
                    while ((_keptOfAll > MostKept || _vaults.Count > MostVaults) && _vaults.Count > 1)
                    {
                        var any = _keptOfAll > 4L * MostKept || _vaults.Count > MostVaults;
                        var others = _vaults.Values.Where(v => !ReferenceEquals(v, this) && (any || v._askedAt < _askedAt - KeptForBlocks)).ToList();
                        if (others.Count == 0) break;
                        if (_vaults.Count <= MostVaults && others.Where(v => v._rows != null).MinBy(v => v._asked) is { } withRows)
                        {
                            withRows._rows = null; // whoever is at them ends with what it has
                            _keptOfAll += withRows._answers - withRows._counted;
                            withRows._counted = withRows._answers;
                        }
                        else
                        {
                            var least = others.MinBy(v => v._asked)!;
                            _vaults.Remove(least._key);
                            _keptOfAll -= least._counted;
                        }
                    }
                }
            }

            /// <summary>Tests only: how much is kept, of how many vaults.</summary>
            internal static (long Units, int Vaults) KeptForTests { get { lock (_gate) return (_keptOfAll, _vaults.Count); } }
        }
    }
}
