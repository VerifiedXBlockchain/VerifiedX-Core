using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Lane = VerifiedXCore.Utilities.MempoolSizeUtility.Lane;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// Who makes room in a full pool. Each part of the pool's places and of its bytes is as large as that part of a block's room
    /// (<see cref="Lane"/>), and may use what the others leave free until they need it. Within a part the lowest rated go first; of equally
    /// rated ones, those of the kind that has the most waiting there, and within a kind those of the sender with the most of it. So what
    /// anyone can send many of, from however many addresses, takes no room from another kind that has less. It decides from the rows it is
    /// given and reads no store. Node-local: a block is judged as before.
    /// </summary>
    internal sealed class MempoolParts
    {
        /// <summary>What a transaction takes of the pool, and what the pool has: places, and bytes.</summary>
        private const int Places = 0, Bytes = 1;

        /// <summary>A waiting transaction, or one that asks for room, without its Data.</summary>
        internal sealed class Row
        {
            public Transaction Tx { get; init; } = null!;
            public Lane Part { get; init; }
            /// <summary>Its type, and for a reserve's call that a deadline ends which one it is.</summary>
            public (TransactionType Type, string Call) Kind { get; init; }
            public TransactionRating Rating { get; init; }
            /// <summary>Whose it is, a payment booking its vault's; null for one of another type whose sender is a name that others share, which stands for itself.</summary>
            public string? Sender { get; init; }
            public DateTime ArrivedAt { get; init; }
            /// <summary>The places and the bytes it takes.</summary>
            public long[] Takes { get; init; } = new long[2];
            /// <summary>What its sender has waiting of its kind, up to and with this one.</summary>
            public long[] Load { get; set; } = new long[2];
            /// <summary>What is left of its kind once it goes: those that go after it.</summary>
            public long[] Leaves { get; } = new long[2];
        }

        /// <summary>
        /// The rows of one kind: as they came, and in the order they go, worked out when it is first asked and then followed as rows enter
        /// and leave, so that an arrival at a full pool does not put all of them in order again.
        /// </summary>
        private sealed class KindRows
        {
            private readonly List<Row> _arrived = new();
            private readonly List<Row>?[] _goFirst = new List<Row>?[2];
            /// <summary>What each sender has waiting of the kind; null until it is first asked.</summary>
            private Dictionary<string, long[]>? _loads;
            /// <summary>The most rows followed one by one as one enters or as others leave: more than one sender may have waiting. For more it is quicker to put all in order again.</summary>
            private const int MostFollowed = 200;
            private int _followed;

            public int Count => _arrived.Count;

            private Dictionary<string, long[]> Loads()
            {
                if (_loads != null) return _loads;
                _loads = new(StringComparer.Ordinal);
                foreach (var row in _arrived)
                {
                    row.Load = LoadWith(row);
                    if (row.Sender != null) _loads[row.Sender] = row.Load;
                }
                return _loads;
            }

            public long[] LoadWith(Row row) => LoadOf(row, row.Sender != null && Loads().TryGetValue(row.Sender, out var others) ? others : null);

            /// <summary>Of those that differ in nothing else, the latest to arrive goes first.</summary>
            private static Comparer<Row> GoingOrder(int of) => Comparer<Row>.Create((a, b) => WithinKind(a, b, of) is var order && order != 0 ? order : Came(b, a));

            public List<Row> GoFirst(int of)
            {
                if (_goFirst[of] is { } known) return known;
                Loads();
                var rows = _arrived.OrderBy(x => x, GoingOrder(of)).ToList();
                for (var i = rows.Count - 1; i >= 0; i--) rows[i].Leaves[of] = i == rows.Count - 1 ? 0 : rows[i + 1].Leaves[of] + rows[i + 1].Takes[of];
                return _goFirst[of] = rows;
            }

            public void Enter(Row row)
            {
                var at = _arrived.Count; // the latest: only one of this node's own counts as earlier than others
                while (at > 0 && Came(_arrived[at - 1], row) > 0) at--;
                _arrived.Insert(at, row);
                _followed = 0;
                Follow(row, entered: true);
            }

            public List<Row> Leave(IReadOnlySet<string> hashes)
            {
                bool Leaves(Row row) => row.Tx.Hash != null && hashes.Contains(row.Tx.Hash);
                var left = _arrived.FindAll(Leaves);
                if (left.Count > 0) _arrived.RemoveAll(Leaves);
                _followed = 0;
                foreach (var row in left)
                    if (Follows()) TakeOut(row);
                foreach (var row in left) Follow(row, entered: false);
                return left;
            }

            /// <summary>Whether one more row is followed. Past <see cref="MostFollowed"/> the loads and the orders are dropped, and worked out again when next asked.</summary>
            private bool Follows()
            {
                if (_loads == null) return false;
                if (++_followed <= MostFollowed) return true;
                (_loads, _goFirst[Places], _goFirst[Bytes]) = (null, null, null);
                return false;
            }

            /// <summary>Works out again what the sender of a row that entered or left has waiting, and moves those of its rows that this changes.</summary>
            private void Follow(Row changed, bool entered)
            {
                if (_loads == null) return;
                if (changed.Sender == null)
                {
                    if (!entered) return;
                    changed.Load = LoadOf(changed, null);
                    PutIn(changed);
                    return;
                }
                long[]? before = null;
                foreach (var row in _arrived.FindAll(x => x.Sender == changed.Sender))
                {
                    var load = LoadOf(row, before);
                    var isNew = entered && ReferenceEquals(row, changed);
                    if (isNew || load[Places] != row.Load[Places] || load[Bytes] != row.Load[Bytes])
                    {
                        if (!Follows()) return;
                        if (!isNew) TakeOut(row);
                        row.Load = load;
                        PutIn(row);
                    }
                    before = load;
                }
                if (before == null) _loads.Remove(changed.Sender);
                else _loads[changed.Sender] = before;
            }

            private void PutIn(Row row)
            {
                for (var of = Places; of <= Bytes; of++)
                {
                    if (_goFirst[of] is not { } rows) continue;
                    var at = rows.BinarySearch(row, GoingOrder(of));
                    if (at < 0) at = ~at;
                    row.Leaves[of] = at == rows.Count ? 0 : rows[at].Leaves[of] + rows[at].Takes[of];
                    for (var i = 0; i < at; i++) rows[i].Leaves[of] += row.Takes[of];
                    rows.Insert(at, row);
                }
            }

            private void TakeOut(Row row)
            {
                for (var of = Places; of <= Bytes; of++)
                {
                    if (_goFirst[of] is not { } rows) continue;
                    var at = rows.IndexOf(row);
                    for (var i = 0; i < at; i++) rows[i].Leaves[of] -= row.Takes[of];
                    rows.RemoveAt(at);
                }
            }
        }

        private readonly Dictionary<(TransactionType Type, string Call), KindRows>[] _kinds = { new(), new(), new() };
        private readonly long[][] _used = { new long[2], new long[2], new long[2] };

        /// <param name="all">The waiting transactions in the order they came (<see cref="ByArrival"/>).</param>
        internal MempoolParts(IEnumerable<Row> all)
        {
            foreach (var row in all) Enter(row);
        }

        /// <summary>Takes in one that now waits.</summary>
        internal void Enter(Row row)
        {
            var kinds = _kinds[(int)row.Part];
            if (!kinds.TryGetValue(row.Kind, out var kind)) kinds[row.Kind] = kind = new KindRows();
            kind.Enter(row);
            for (var of = Places; of <= Bytes; of++) _used[(int)row.Part][of] += row.Takes[of];
        }

        /// <summary>Takes out those that no longer wait, by their hashes, and returns the rows they had.</summary>
        internal List<Row> Leave(IReadOnlySet<string> hashes)
        {
            var left = _kinds.SelectMany(x => x.Values).SelectMany(x => x.Leave(hashes)).ToList();
            foreach (var row in left)
                for (var of = Places; of <= Bytes; of++) _used[(int)row.Part][of] -= row.Takes[of];
            return left;
        }

        internal static List<Row> ByArrival(IEnumerable<Row> rows) => rows.OrderBy(x => x, Comparer<Row>.Create(Came)).ToList();

        /// <summary>Below zero when <paramref name="a"/> came before <paramref name="b"/>; by their row ids, given as they were put in the pool, where the times say nothing.</summary>
        private static int Came(Row a, Row b) => a.ArrivedAt.CompareTo(b.ArrivedAt) is var order && order != 0 ? order : Comparer<LiteDB.ObjectId>.Default.Compare(a.Tx.Id, b.Tx.Id);

        /// <summary>
        /// The part a transaction waits in. A payment that reads a contract waits among the contract calls, where a block takes it from too
        /// (<see cref="Data.CandidateFacts.PaymentReads"/>). One whose text this node has not read yet, as after a restart, counts as an ordinary one until it has.
        /// </summary>
        /// <param name="facts">What was read of its text, for one that does not wait yet; of one that waits the pool holds them.</param>
        internal static Lane PartOf(Transaction tx, Data.CandidateFacts? facts = null) => tx.TransactionType switch
        {
            TransactionType.TX => (facts ?? Data.CandidateFacts.AsLastRead(tx)) is { PaymentReads: true } ? Lane.Rest : Lane.Payments,
            // A withdrawal from its request on, and a validator's exit, beside what a block takes first and what a deadline ends.
            TransactionType.VBTC_V2_WITHDRAWAL_REQUEST or TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE or TransactionType.VBTC_V2_COIN_PIN
                or TransactionType.VBTC_V2_VALIDATOR_EXIT => Lane.Priority,
            _ => MempoolSizeUtility.PriorityKind(tx) || MempoolEvictionUtility.IsDeadlineBound(tx) ? Lane.Priority : Lane.Rest,
        };

        /// <summary>The row of a transaction, which keeps none of its Data.</summary>
        /// <param name="tx">One that waits, or that asks for room.</param>
        /// <param name="bytes">Its size as the pool measures it, with those that enter with it.</param>
        /// <param name="arrivedAt">When it came, if it waits.</param>
        /// <param name="places">How many enter: more than one for a sender's transfers that are taken together.</param>
        /// <param name="facts">What was read of its text, if it asks for room.</param>
        internal static Row RowOf(Transaction tx, long bytes, DateTime arrivedAt = default, int places = 1, Data.CandidateFacts? facts = null) => new()
        {
            Tx = new Transaction { Id = tx.Id, Hash = tx.Hash, FromAddress = tx.FromAddress, TransactionType = tx.TransactionType },
            Part = PartOf(tx, facts),
            Kind = (tx.TransactionType, tx.TransactionType != TransactionType.RESERVE ? "" : MempoolSizeUtility.IsRecover(tx) ? "Recover()" : MempoolEvictionUtility.IsDeadlineBound(tx) ? "CallBack()" : ""),
            Rating = tx.TransactionRating ?? TransactionRating.F,
            // A block takes a few bookings only (BlockWithdrawalCap.MaxBookingsPerBlock): one vault's do not keep another's out while they wait.
            Sender = tx.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED ? BlockWithdrawalCap.VaultOfBooking(tx) : LedgerIntegrityRules.ProposalCutSender(tx),
            ArrivedAt = arrivedAt,
            Takes = new[] { places, bytes },
        };

        /// <summary>
        /// What the sender of <paramref name="row"/>, with <paramref name="others"/> waiting of its kind, has once it is in. Its first counts for
        /// no more bytes than an ordinary transaction may have: of two owners' vault creations, larger than those, the one that came first stays.
        /// </summary>
        private static long[] LoadOf(Row row, long[]? others) =>
            others != null
                ? new[] { others[Places] + row.Takes[Places], others[Bytes] + row.Takes[Bytes] }
                : new[] { row.Takes[Places], row.Takes[Places] == 1 ? Math.Min(row.Takes[Bytes], LedgerIntegrityRules.DefaultMaxTxSizeBytes) : row.Takes[Bytes] };

        /// <summary>Below zero when <paramref name="a"/> goes before <paramref name="b"/>, of the same kind.</summary>
        private static int WithinKind(Row a, Row b, int of)
        {
            var order = b.Rating.CompareTo(a.Rating); // F is the highest enum value
            return order != 0 ? order : b.Load[of].CompareTo(a.Load[of]);
        }

        /// <summary>
        /// The waiting transactions that go so that <paramref name="asks"/> fits, or null when it finds no room: then none goes. While its
        /// part is within its share, the parts above theirs give back what they borrowed, the one furthest above first; the share of
        /// the priority part is no limit to that. Otherwise it takes the place of those of its own part that go before it. No more go
        /// than it needs.
        /// </summary>
        /// <param name="asks">What asks for room.</param>
        /// <param name="held">The places and bytes the pool has taken.</param>
        /// <param name="most">The most it takes.</param>
        internal List<Transaction>? MakeRoom(Row asks, (long Places, long Bytes) held, (long Places, long Bytes) most)
        {
            var own = _kinds[(int)asks.Part].GetValueOrDefault(asks.Kind);
            asks.Load = own?.LoadWith(asks) ?? LoadOf(asks, null);
            var (holds, limit) = (new[] { held.Places, held.Bytes }, new[] { most.Places, most.Bytes });
            var going = new Going(this);
            for (var of = Places; of <= Bytes; of++)
            {
                bool Short() => holds[of] - going.Freed[of] + asks.Takes[of] > limit[of];
                if (!Short()) continue;
                if (asks.Part == Lane.Priority || going.Left(asks.Part, of) + asks.Takes[of] <= MempoolSizeUtility.PartOf(limit[of], asks.Part))
                    while (Short() && going.FurthestAbove(limit[of], of, but: asks.Part) is { } above) going.Take(above);
                if (Short())
                {
                    var stays = own?.GoFirst(of).Find(x => WithinKind(x, asks, of) >= 0);
                    asks.Leaves[of] = stays == null ? 0 : stays.Leaves[of] + stays.Takes[of];
                    while (Short() && going.Next(asks.Part, of, asks) is { } next && GoesFor(next, asks, of)) going.Take(next);
                }
                if (Short()) return null;
            }
            return going.Rows;
        }

        /// <summary>
        /// Whether <paramref name="row"/> goes to make room for <paramref name="asks"/> in the part of both: for another kind, when its own has
        /// as much left without it as the other has with the new one. None goes for one that would then itself go for it, so two
        /// cannot keep taking each other's place.
        /// </summary>
        private static bool GoesFor(Row row, Row asks, int of) => row.Kind == asks.Kind ? WithinKind(row, asks, of) < 0
            : row.Rating != asks.Rating ? row.Rating > asks.Rating : row.Leaves[of] >= asks.Leaves[of] + asks.Takes[of];

        /// <summary>The waiting transactions that go so that no more than <paramref name="most"/> is left: each part gives what it has above its share of that.</summary>
        internal List<Transaction> Excess((long Places, long Bytes) most)
        {
            var limit = new[] { most.Places, most.Bytes };
            var going = new Going(this);
            for (var of = Places; of <= Bytes; of++)
                while (_used.Sum(x => x[of]) - going.Freed[of] > limit[of] && going.FurthestAbove(limit[of], of) is { } above) going.Take(above);
            return going.Rows;
        }

        /// <summary>Those chosen to go so far.</summary>
        private sealed class Going
        {
            private readonly MempoolParts _pool;
            private readonly HashSet<Row> _taken = new(ReferenceEqualityComparer.Instance);
            private readonly Dictionary<(KindRows Kind, int Of), int> _at = new();
            private readonly long[,] _freed = new long[3, 2];
            public readonly List<Transaction> Rows = new();
            public readonly long[] Freed = new long[2];

            public Going(MempoolParts pool) => _pool = pool;

            public long Left(Lane part, int of) => _pool._used[(int)part][of] - _freed[(int)part, of];

            /// <summary>
            /// The first of the part to go that is not going yet, null when none is left. Those of the kind of <paramref name="asks"/> that go
            /// before it count it as waiting already.
            /// </summary>
            public Row? Next(Lane part, int of, Row? asks = null)
            {
                (Row? Row, long Leaves) first = (null, 0);
                foreach (var kind in _pool._kinds[(int)part].Values)
                {
                    if (kind.Count == 0) continue;
                    var rows = kind.GoFirst(of);
                    var at = _at.GetValueOrDefault((kind, of));
                    while (at < rows.Count && _taken.Contains(rows[at])) at++;
                    _at[(kind, of)] = at;
                    if (at == rows.Count) continue;
                    var row = rows[at];
                    var leaves = row.Leaves[of] + (asks != null && row.Kind == asks.Kind && WithinKind(row, asks, of) < 0 ? asks.Takes[of] : 0);
                    if (first.Row == null || row.Rating > first.Row.Rating
                        || row.Rating == first.Row.Rating && (leaves > first.Leaves || leaves == first.Leaves && Came(row, first.Row) > 0))
                        first = (row, leaves);
                }
                return first.Row;
            }

            /// <summary>The first to go of the part that has the most above its share of <paramref name="whole"/>, or null when none has more than its share.</summary>
            public Row? FurthestAbove(long whole, int of, Lane? but = null)
            {
                (Lane? Part, long Above) furthest = (null, 0);
                foreach (var part in MempoolSizeUtility.Lanes)
                    if (part != but && Left(part, of) - MempoolSizeUtility.PartOf(whole, part) is var above && above > furthest.Above)
                        furthest = (part, above);
                return furthest.Part is { } most ? Next(most, of) : null;
            }

            public void Take(Row row)
            {
                _taken.Add(row);
                Rows.Add(row.Tx);
                for (var of = Places; of <= Bytes; of++)
                {
                    Freed[of] += row.Takes[of];
                    _freed[(int)row.Part, of] += row.Takes[of];
                }
            }
        }
    }
}
