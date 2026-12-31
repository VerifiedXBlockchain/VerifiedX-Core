using LiteDB;
using VerifiedXCore.Bitcoin.Models;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        // The same tree as for fixed payments. An open row takes its place by request age,
        // and the share it can leave unpaid depends on this payment as well as the row.
        internal sealed partial class FixedByAmount
        {
            internal void AddOpen(VaultWithdrawalRow row)
            {
                Add(row);
                _byRef[row.Ref].Height = row.RequestVfxHeight;
            }

            private static readonly IComparer<Point> InOrder = Comparer<Point>.Create((a, b) =>
                a.Height != b.Height ? a.Height.CompareTo(b.Height) : string.CompareOrdinal(a.Ref, b.Ref));

            // Visit each span at the age of its oldest live row. A span may contain rows both
            // older and younger than another's, so queue its halves and middle separately.
            internal IEnumerable<string> OpenInOrder(Func<long, long, long, long, bool> fits)
            {
                if (!_built || (long)_since.Count * _since.Count > _tree.Length + 64) Build();
                var next = new PriorityQueue<(int From, int To), Point>(InOrder);
                void Span(int from, int to)
                {
                    if (from >= to) return;
                    int oldest = _oldest[(from + to) / 2];
                    if (oldest >= 0) next.Enqueue((from, to), _tree[oldest]);
                }
                void One(Point row)
                {
                    if (row.Live && fits(row.Lowest, row.Highest, row.Highest, row.Floor))
                        next.Enqueue((0, 0), row);
                }

                Span(0, _tree.Length);
                foreach (var row in _since) One(row);
                while (next.TryDequeue(out var span, out var point))
                {
                    var (from, to) = span;
                    if (from == to)
                    {
                        // The first call of pays may have supplied the vault's figure since this was queued.
                        if (fits(point.Lowest, point.Highest, point.Highest, point.Floor)) yield return point.Ref;
                        continue;
                    }
                    int m = (from + to) / 2;
                    if (!fits(_minLowest[m], _minHighest[m], _maxHighest[m], _minFloor[m])) continue;
                    One(_tree[m]);
                    Span(from, m);
                    Span(m + 1, to);
                }
            }
        }

        /// <summary>
        /// The rows of a vault that a payment's booking is judged by, read once for one operation (a block's check, its apply, one
        /// admission: <see cref="VaultFigureReads"/>): those held for a booking, and the open ones at an address a payment pays. Every
        /// booking of a block read all of them again, twice when it was applied, and for each held one the whole payment it waits
        /// for: a block with a hundred bookings on a vault with thousands of held withdrawals took every node minutes.
        ///
        /// <para>What is kept is what a read now would give. <see cref="BtcAttestStore.PayoutWrites"/> moves before and after every write of
        /// a withdrawal row or a kept payment, after every write of a vault's key, and with every rollback, wipe and restore. The
        /// operation's own writes, and every one a block's apply makes, are taken over as they are saved, in between
        /// (<see cref="NoteSaved(ValueTuple{long, long}, LiteDatabase, IReadOnlyCollection{VaultWithdrawalRow})"/>);
        /// after any other everything is read again. Nothing kept is ever charged for less: the block's budget counts what the
        /// rows hold, not what was read (<see cref="AwaitedRead"/>).</para>
        ///
        /// <para>A step of a block's apply keeps them with the block's budget (<see cref="ApplyingPins"/>), where no reader on another thread
        /// reaches, not one the step started either, until the block's apply ends. It begins with those the block's check has read
        /// (<see cref="OfTheCheck"/>), under the same rule: what was written in between has them read again. Elsewhere such a reader may share the operation's: whoever
        /// comes while another thread is at them reads for itself (<see cref="Enter"/>). Admissions share one another's, vault by vault, whatever
        /// is written of others (<see cref="AdmissionRows"/>): a booking that is only sent to a node costs it no reading of its own.</para>
        ///
        /// <para>What the held rows wait for changes with nearly every booking. What that is worked out from does not, and is kept with them (<see cref="HeldMatch"/>).</para>
        ///
        /// <para>The rows are copies without their transactions, never changed and never saved (<see cref="WithdrawalsInShort"/>).</para>
        /// </summary>
        internal sealed class PayoutRows
        {
            /// <summary>
            /// The most kept of all vaults together, in kilobytes at about one a row, before the vaults least recently asked for are let go. A
            /// vault is kept whole: a block with bookings on several in turn would read one that is let go again for each. So there is room for
            /// every withdrawal request that can wait on the chain at one time: a block takes BlockWithdrawalCap.MaxWithdrawalsPerBlock, and one waits
            /// for no more than VBTCWithdrawalRequest.EXPIRY_BLOCKS.
            /// </summary>
            internal static int MostKept = 400_000;

            private long _seen = -1, _commits, _places, _height, _asked;
            private LiteDatabase? _store;
            private int _kept;
            private Dictionary<string, OfVault> _vaults = new(StringComparer.Ordinal); // by VaultKeyOf
            private readonly AdmissionRows? _of;

            public PayoutRows() { }

            /// <summary>Of one vault, as admissions keep them between them (<paramref name="of"/>): they stand until they are let go there, whatever is written meanwhile.</summary>
            internal PayoutRows(AdmissionRows of) => _of = of;

            internal sealed class OfVault
            {
                public string Key = "";
                public long Asked;
                public SortedDictionary<string, VaultWithdrawalRow>? Held;
                /// <summary><see cref="Held"/> as last asked for; null once it changed.</summary>
                public VaultWithdrawalRow[]? HeldNow;
                /// <summary>How many of <see cref="Held"/> each address has.</summary>
                public readonly Dictionary<string, int> HeldAt = new(StringComparer.OrdinalIgnoreCase);
                /// <summary>
                /// What the held ones wait for, by the vault as it was asked for (another spelling of it is worked out apart), whole, with what it
                /// is charged for: it stands until a held row, a key of the vault, or a payment it was worked out from is written.
                /// </summary>
                public readonly Dictionary<string, AwaitedRead> Awaited = new(StringComparer.Ordinal);
                public readonly Dictionary<string, AtAddress> Open = new(StringComparer.Ordinal); // by OpenPayoutKeyOf
                /// <summary>Whether <see cref="Open"/> has every open row of the vault: nothing is open at any other address.</summary>
                public bool OpenWhole;
                /// <summary>The addresses looked up on their own, and how many before all open rows are read, if there are no more than those cost.</summary>
                public int LookUps, WholeAfter = LookUpsBeforeWhole;
                public readonly Dictionary<string, (AtAddress At, OpenRow Row)> ByRef = new(StringComparer.Ordinal);
                /// <summary>The held ones of <see cref="Open"/> by the payment they are held for: it is read once for all of them.</summary>
                public readonly Dictionary<string, HashSet<OpenRow>> ByPayment = new(StringComparer.Ordinal);
                /// <summary>The key in <see cref="ByPayment"/> of each payment rows are held for.</summary>
                public readonly Dictionary<(string Txid, string Vault), string> PaymentKeys = new();
                /// <summary>What <see cref="Awaited"/> is worked out from (<see cref="HeldMatch"/>), for the <see cref="Held"/> there are.</summary>
                public HeldMatch? Match;
                public int Kept;
            }

            internal sealed class AtAddress
            {
                /// <summary>Rows with a least payout of at most this are read; none yet with -1.</summary>
                public long ReadTo = -1;
                public readonly SortedDictionary<(long Height, string Ref), OpenRow> OldestFirst = new(ByAge);
                private FixedByAmount? _amounts;

                public void Put(OpenRow row)
                {
                    OldestFirst[(row.Row.RequestVfxHeight, row.Row.Ref)] = row;
                    _amounts?.AddOpen(row.Row);
                }

                public void Remove(OpenRow row)
                {
                    OldestFirst.Remove((row.Row.RequestVfxHeight, row.Row.Ref));
                    if (OldestFirst.Count <= 8) _amounts = null;
                    else _amounts?.Remove(row.Row.Ref);
                }

                public IEnumerable<OpenRow> Candidates(OfVault vault, VaultPaymentRow payment, IEnumerable<string> scripts, long most,
                    Func<(VaultShortfall? Figure, long? Left)> terms)
                {
                    if (OldestFirst.Count <= 8 || PaymentIndexOffForTests) return OldestFirst.Values;
                    if (_amounts == null)
                    {
                        var amounts = new FixedByAmount(0, booking: true);
                        foreach (var row in OldestFirst.Values) amounts.AddOpen(row.Row);
                        _amounts = amounts;
                    }

                    var outputs = PaymentOutputs.Of(payment.Outputs, payment.InputSats);
                    var offers = scripts.SelectMany(outputs.AmountsTo).OrderBy(o => o.Amount).ToArray();
                    return _amounts.OpenInOrder(Fits).Select(reference => vault.ByRef[reference].Row);

                    bool Fits(long savedLeast, long leastOwed, long mostOwed, long floor)
                    {
                        OwedStepsForTests++;
                        if (floor > most) return false;
                        // Let pays read the figures on the same first row as the walk.
                        if (terms() is not ({ } figure, { } left)) return true;
                        int lo = 0, hi = offers.Length;
                        while (lo < hi)
                        {
                            var mid = (lo + hi) / 2;
                            if (offers[mid].Amount <= mostOwed) lo = mid + 1; else hi = mid;
                        }
                        // Every output has the same fee. The last within the upper bound also
                        // offers the most toward the minimum payout.
                        if (lo == 0 || payment.Outputs[offers[lo - 1].Index].Sats < floor) return false;
                        var offered = offers[lo - 1].Amount;
                        if (offered >= savedLeast) return true;

                        // A row may also leave its current share unpaid. With nonnegative backing,
                        // that share rises at most one sat per sat owed, so the least owed bounds
                        // every current payout in the span. A sweep's sentinel gives no bound.
                        if (leastOwed <= 0 || figure.BackingSats < 0) return true;
                        return offered >= leastOwed - ShareOf(figure, leastOwed, left) - BtcCanonicalWithdrawal.DustSats;
                    }
                }
            }

            internal sealed class OpenRow
            {
                public VaultWithdrawalRow Row = null!;
                public string? Payment;
                /// <summary>Whether the payment it is held for is kept and pays it, by the share it was saved with; null when not asked since either changed.</summary>
                public bool? ItsPaymentIsKept;
                /// <summary>
                /// Whether it is only still to be closed (<see cref="BtcWithdrawals.IsAsClosed"/>); null when not asked since it was saved. That goes by its own
                /// transactions and the places of their coins, with whose writes everything is read again, and by transactions Bitcoin has confirmed.
                /// Of the transactions its row has only the coins that wait (<see cref="AsKept"/>).
                /// </summary>
                public bool? AsClosed;
            }

            private static readonly Comparer<(long Height, string Ref)> ByAge = Comparer<(long Height, string Ref)>.Create((a, b) =>
                a.Height != b.Height ? a.Height.CompareTo(b.Height) : string.CompareOrdinal(a.Ref, b.Ref));

            /// <summary>The rows kept for the operation this flow is in; null outside one, and for an admission (<see cref="AdmissionRows"/>).</summary>
            private static PayoutRows? Kept(long vfxHeight, LiteDatabase? db) =>
                VaultFigureReads.OffForTests || PaymentIndexOffForTests ? null
                : _pinBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db) ? budget.Payouts
                : VaultFigureReads.PayoutRows;

            // The managed id of the thread that is at them, 0 for none, and how many times over it is.
            private int _thread, _depth;

            private bool Enter()
            {
                var me = Environment.CurrentManagedThreadId;
                if (Volatile.Read(ref _thread) != me && Interlocked.CompareExchange(ref _thread, me, 0) != 0) return false;
                _depth++;
                return true;
            }

            private void Leave()
            {
                if (--_depth == 0) Volatile.Write(ref _thread, 0);
            }

            /// <summary>What <paramref name="ask"/> says of the rows kept for the operation; of none kept, outside one or while another thread is at them.</summary>
            private static T Ask<T>(string vault, long vfxHeight, LiteDatabase? db, Func<PayoutRows, T> ask)
            {
                if (AdmissionRows.Of(vault, db) is { } admissions) return admissions.Ask(ask);
                if (Kept(vfxHeight, db) is not { } rows || !rows.Enter()) return ask(new PayoutRows());
                try { return ask(rows); }
                finally { rows.Leave(); }
            }

            /// <summary>The vault's withdrawals held for a booking (<see cref="HeldRows(string, long, LiteDatabase?)"/>).</summary>
            public static IReadOnlyCollection<VaultWithdrawalRow> HeldOf(string vault, long vfxHeight, LiteDatabase? db) => Ask(vault, vfxHeight, db, rows => rows.Held(vault, vfxHeight, db));

            /// <summary>
            /// What the vault's held withdrawals wait for, as the operation keeps it: it stands across the writes that cannot change it. And where
            /// it is kept, asked for before it is worked out: if another flow writes meanwhile, that place is no longer looked in.
            /// </summary>
            public static (AwaitedRead? Read, object? Place) AwaitedOf(string vault, long vfxHeight, LiteDatabase? db)
            {
                if (AdmissionRows.Of(vault, db) is { } admissions) return (admissions.Awaited(vault, vfxHeight), admissions);
                if (Kept(vfxHeight, db) is not { } rows || !rows.Enter()) return default;
                try { return rows.Of(vault, vfxHeight, db) is { } place ? (place.Awaited.GetValueOrDefault(vault), place) : default; }
                finally { rows.Leave(); }
            }

            public static void Keep(string vault, AwaitedRead read, object? place, long vfxHeight, LiteDatabase? db)
            {
                if (place is AdmissionRows admissions) admissions.Keep(vault, vfxHeight, read);
                if (place is not OfVault kept || Kept(vfxHeight, db) is not { } rows || !rows.Enter()) return;
                try { if (rows._vaults.TryGetValue(kept.Key, out var now) && ReferenceEquals(now, kept)) kept.Awaited[vault] = read; }
                finally { rows.Leave(); }
            }

            /// <summary>
            /// What <paramref name="ask"/> makes of the match of the vault's held rows to the payments of <paramref name="set"/>. It is kept while
            /// the operation keeps the rows, and made anew for any other than those it keeps.
            /// </summary>
            public static T WithMatch<T>(string vault, IReadOnlyCollection<VaultWithdrawalRow> held, KeptPaymentsCache.KeptSet set, long vfxHeight, LiteDatabase? db,
                Func<HeldMatch, T> ask)
            {
                if (Kept(vfxHeight, db) is { } rows && rows.Enter())
                    try
                    {
                        if (rows.Of(vault, vfxHeight, db) is { } kept && ReferenceEquals(kept.HeldNow, held)) return ask(rows.MatchOf(kept, held, set, vault));
                    }
                    finally { rows.Leave(); }
                return ask(new HeldMatch(vault, held, set, vfxHeight, db)); // an admission's is made once for each height, and what it gives is kept
            }

            // A claim or a drop changes a payment within its set; any other write of one makes another set.
            private HeldMatch MatchOf(OfVault kept, IReadOnlyCollection<VaultWithdrawalRow> held, KeptPaymentsCache.KeptSet set, string vault)
            {
                // KeySaved drops this match and Of forgets it on any untracked write, commit or change of store.
                if (kept.Match is { } match && ReferenceEquals(match.Set, set)) return match;
                DropMatch(kept);
                kept.Match = new HeldMatch(vault, held, set, _height, _store);
                Count(kept, kept.Match.Units);
                return kept.Match;
            }

            private void DropMatch(OfVault kept)
            {
                if (kept.Match is not { } match) return;
                kept.Match = null;
                Count(kept, -match.Units);
            }

            private OfVault? Of(string vault, long vfxHeight, LiteDatabase? db)
            {
                var store = db ?? BtcAttestStore.Db;
                // A commit too: rows read before one were another thread's as they stood before its writes.
                var (writes, commits, places) = (BtcAttestStore.PayoutWrites, BtcAttestStore.Commits, BtcAttestStore.PlacesToCloseWrites);
                if (_of != null) _store = store; // what they are kept with goes by the vault's writes; and by the height where it counts (OpenAsOf)
                else if (writes != _seen || commits != _commits || places != _places || vfxHeight != _height || !ReferenceEquals(store, _store))
                {
                    Forget();
                    (_seen, _commits, _places, _height, _store) = (writes, commits, places, vfxHeight, store);
                }
                if (string.IsNullOrEmpty(vault)) return null; // no vault: nothing to keep it under
                var key = VaultKeyOf(store, vault);
                if (!_vaults.TryGetValue(key, out var kept)) _vaults[key] = kept = new OfVault { Key = key };
                kept.Asked = ++_asked;
                return kept;
            }

            /// <summary>
            /// For a block's apply: the rows this flow's operation has read until now, which is the block's check where one was just made, or none.
            /// They are taken from there: work the check left running finds nothing in its place, and what it still reads stays out of the apply.
            /// </summary>
            internal static PayoutRows OfTheCheck()
            {
                var rows = new PayoutRows();
                if (HandOverOffForTests || VaultFigureReads.PayoutRows is not { } check || !check.Enter()) return rows;
                try
                {
                    (rows._vaults, rows._neverFixed, rows._waiting) = (check._vaults, check._neverFixed, check._waiting);
                    (rows._seen, rows._commits, rows._places, rows._height, rows._store) = (check._seen, check._commits, check._places, check._height, check._store);
                    (rows._asked, rows._kept) = (check._asked, check._kept);
                    (check._vaults, check._neverFixed) = (new(StringComparer.Ordinal), new());
                    check.Forget();
                    return rows;
                }
                finally { check.Leave(); }
            }

            /// <summary>Tests only: an apply reads the rows for itself.</summary>
            internal static bool HandOverOffForTests;

            private void Forget()
            {
                _vaults.Clear();
                _waiting = null;
                _neverFixed.Clear();
                (_seen, _kept) = (-1, 0);
            }

            private void Count(OfVault vault, int units)
            {
                if (!_vaults.TryGetValue(vault.Key, out var now) || !ReferenceEquals(now, vault)) return; // let go meanwhile
                vault.Kept += units;
                _kept += units;
                while (units > 0 && _kept > MostKept && _vaults.Count > 1)
                {
                    var least = _vaults.Values.Where(v => !ReferenceEquals(v, vault)).MinBy(v => v.Asked)!;
                    _vaults.Remove(least.Key);
                    _kept -= least.Kept;
                }
            }

            /// <summary>The block's apply ended (StateData.UpdateTreis): what it kept is let go.</summary>
            internal static void BlockEnded()
            {
                if (_blockPins?.Payouts is { } kept && kept.Enter())
                    try { kept.Forget(); }
                    finally { kept.Leave(); }
            }

            /// <summary>How much is kept, in rows; four of the coins that were looked at count as one.</summary>
            internal int Units => _kept + (_waiting?.Known ?? 0) / 4;
            internal static PayoutRows? OfBlockForTests => _blockPins?.Payouts;

            // ── What held withdrawals wait for ────────────────────────────────────────────────────────────

            private IReadOnlyCollection<VaultWithdrawalRow> Held(string vault, long vfxHeight, LiteDatabase? db)
            {
                if (vfxHeight < Globals.SignedPaymentSettlesHeight) return Array.Empty<VaultWithdrawalRow>();
                if (Of(vault, vfxHeight, db) is not { } kept) return HeldRows(vault, vfxHeight, db);
                if (_of != null)
                {
                    if (kept.HeldNow != null) return kept.HeldNow;
                    kept.HeldNow = HeldInShort(vault, db).OrderBy(r => r.Ref, StringComparer.Ordinal).ToArray();
                    Count(kept, kept.HeldNow.Length);
                    return kept.HeldNow;
                }
                if (kept.Held == null)
                {
                    var held = HeldInShort(vault, db);
                    kept.Held = new SortedDictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal);
                    foreach (var row in held) TakeHeld(kept, kept.ByRef.TryGetValue(row.Ref, out var open) && open.Row.Row.State == VaultWithdrawalState.Held ? open.Row.Row : row);
                }
                return kept.HeldNow ??= kept.Held.Values.ToArray();
            }

            // As HeldRows from the height on.
            private static List<VaultWithdrawalRow> HeldInShort(string vault, LiteDatabase? db)
            {
                var rows = BtcAttestStore.HeldInShort(vault, db);
                HeldLookupsForTests++;
                AwaitedRowsReadForTests += rows.Count;
                return rows;
            }

            private void TakeHeld(OfVault kept, VaultWithdrawalRow row)
            {
                DropHeld(kept, row.Ref);
                DropMatch(kept);
                kept.HeldNow = null;
                kept.Held![row.Ref] = row;
                if (!string.IsNullOrEmpty(row.DestinationScriptHex)) kept.HeldAt[row.DestinationScriptHex] = kept.HeldAt.GetValueOrDefault(row.DestinationScriptHex) + 1;
                if (!kept.ByRef.ContainsKey(row.Ref)) Count(kept, 1);
            }

            private bool DropHeld(OfVault kept, string reference)
            {
                if (!kept.Held!.Remove(reference, out var was)) return false;
                kept.HeldNow = null;
                kept.Match?.Remove(was);
                if (!string.IsNullOrEmpty(was.DestinationScriptHex) && --kept.HeldAt[was.DestinationScriptHex] == 0) kept.HeldAt.Remove(was.DestinationScriptHex);
                if (!kept.ByRef.ContainsKey(reference)) Count(kept, -1);
                return true;
            }

            // ── Whom a payment is owed to ─────────────────────────────────────────────────────────────────

            /// <summary>
            /// Of the vault's open rows at the addresses the payment pays, the one it is owed to: of those <paramref name="pays"/> takes,
            /// one whose own payment is not kept before one whose is, then the oldest, then by reference; none that is only still to be closed. <paramref name="pays"/> is given a
            /// copy it may change, and the vault's own scripts among the row's destination. <paramref name="lookedIn"/>: the rows it was looked for
            /// in, none to begin with. Asked for a second time, that one was not in the store as it is in those: of rows read now.
            /// </summary>
            public static string? OwedTo(string vault, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db, Func<VaultWithdrawalRow, HashSet<string>, bool> pays,
                Func<(VaultShortfall? Figure, long? Left)> terms, ref PayoutRows? lookedIn)
            {
                PayoutRows? asked = null;
                string? Owed(PayoutRows rows) => (asked = rows).FirstOwed(vault, payment, vfxHeight, db, pays, terms);
                var owed = lookedIn == null ? Ask(vault, vfxHeight, db, Owed)
                    : AdmissionRows.Of(vault, db) is { } admissions ? admissions.AskAnew(lookedIn, Owed) : Owed(new PayoutRows());
                lookedIn = asked;
                return owed;
            }

            [ThreadStatic] internal static long OwedRowsForTests, OwedStepsForTests;

            private string? FirstOwed(string vault, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db, Func<VaultWithdrawalRow, HashSet<string>, bool> pays,
                Func<(VaultShortfall? Figure, long? Left)> terms)
            {
                if (_of != null) OpenAsOf(vfxHeight);
                if (Of(vault, vfxHeight, db) is not { } kept) return null;
                var paid = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var output in payment.Outputs)
                    if (!string.IsNullOrEmpty(output.ScriptHex) && output.Sats >= BtcCanonicalWithdrawal.DustSats)
                        paid[output.ScriptHex] = Math.Max(output.Sats, paid.GetValueOrDefault(output.ScriptHex));

                OpenRow? other = null, itsOwn = null; // the first not held for a payment that is kept, and the first that is
                static bool Before(OpenRow? first, OpenRow row) => first != null && ByAge.Compare((first.Row.RequestVfxHeight, first.Row.Ref), (row.Row.RequestVfxHeight, row.Row.Ref)) < 0;
                foreach (var address in paid.GroupBy(p => BtcAttestStore.OpenPayoutKeyOf(p.Key), StringComparer.Ordinal))
                {
                    HashSet<string>? own = null;
                    var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var maximum = address.Max(p => p.Value);
                    var at = At(kept, vault, address.Key, maximum, db);
                    foreach (var row in at.Candidates(kept, payment, address.Select(p => p.Key), maximum, terms))
                    {
                        OwedRowsForTests++;
                        if (Before(other, row)) break; // and every later one here
                        if (!paid.TryGetValue(row.Row.DestinationScriptHex, out var most) || row.Row.MinPayoutShareSats > most) continue;
                        // Its own payment is judged by the share it was saved with, before the one this payment would leave it.
                        if (row.AsClosed == true || row.ItsPaymentIsKept == true && (other != null || Before(itsOwn, row))) continue;
                        // Whether an address is the vault's own is the same for every row there.
                        if (asked.Add(row.Row.DestinationScriptHex) && PaysOwnVault(row.Row, row.Row.DestinationScriptHex, vfxHeight, db))
                            (own ??= new(StringComparer.OrdinalIgnoreCase)).Add(row.Row.DestinationScriptHex);
                        if (own?.Contains(row.Row.DestinationScriptHex) == true && terms() is ({ }, { }))
                        {
                            // Nothing pays a row there, and pays has read the vault's figures. In a bucket of one address no other row is left.
                            if (address.Key != "|long") break;
                            continue;
                        }
                        if (!pays(WithoutTransactions(row.Row), own ?? NoScripts)) continue;
                        if (row.AsClosed ??= IsAsClosedOf(row.Row, db)) continue;
                        if (!ItsPaymentIsKeptOf(kept, row, vfxHeight, db)) { other = row; break; }
                        if (other == null && !Before(itsOwn, row)) itsOwn = row;
                    }
                }
                return (other ?? itsOwn)?.Row.Ref;
            }

            /// <summary>
            /// The open rows admissions keep are the same at every height, but for the rules that hold from one on. So they outlast the tip, and only
            /// whether their own payments are kept for them is asked again. Beside a block that writes the vault they stay as they were before it.
            /// </summary>
            private void OpenAsOf(long vfxHeight)
            {
                static (bool, bool) Rules(long height) => (height >= Globals.SignedPaymentSettlesHeight, height >= Globals.WithdrawalWorkInTurnsHeight);
                if (vfxHeight == _height || _of!.BeingWritten && _vaults.Values.Any(v => v.Open.Count > 0)) return;
                if (_height > 0 && Rules(vfxHeight) != Rules(_height)) Forget();
                _height = vfxHeight;
                foreach (var row in _vaults.Values.SelectMany(v => v.ByPayment.Values).SelectMany(held => held)) row.ItsPaymentIsKept = null;
            }

            private static readonly HashSet<string> NoScripts = new();

            // ── Which are only still to be closed ─────────────────────────────────────────────────────────

            // The spent coins that wait for their turn, kept for all rows: a payment takes the coins of thousands of withdrawals, and each of those
            // with all its coins took seconds to read. And which of what spent them the chain never fixed.
            private WaitingCoins? _waiting;
            private WaitingCoins WaitingOf(LiteDatabase? db) => _waiting ??= new WaitingCoins(db);
            private Dictionary<(string Vault, string Txid), bool> _neverFixed = new();

            /// <summary>
            /// An open row as it is kept: without its transactions, but for the coins of each live one that wait, when each has such a coin. Any
            /// other withdrawal has a transaction that can confirm, and is not to be closed.
            /// </summary>
            private VaultWithdrawalRow AsKept(VaultWithdrawalRow row, LiteDatabase? db)
            {
                var kept = WithCoins(row, null);
                KeepThoseWaiting(kept, db);
                return kept;
            }

            /// <summary>
            /// The row with only the coins of each live transaction, when it may be only still to be closed (<see cref="KeepThoseWaiting"/>), or with none.
            /// Given <paramref name="texts"/>, a coin that many rows are on is one text for all of them.
            /// </summary>
            private VaultWithdrawalRow WithCoins(VaultWithdrawalRow row, Dictionary<string, string>? texts)
            {
                if (row.Pins == null) return row; // read so (BtcAttestStore.InShort)
                var kept = WithoutTransactions(row);
                if (MayBeAsClosed(row, _height))
                    kept.Pins = row.Pins.Where(p => !p.Dead).Select(p => new VaultPin { Inputs = texts == null ? p.Inputs : p.Inputs.Select(One).ToList() }).ToList();
                return kept;

                string One(string outpoint) => texts.TryGetValue(outpoint, out var one) ? one : texts[outpoint] = outpoint;
            }

            private void KeepThoseWaiting(VaultWithdrawalRow kept, LiteDatabase? db)
            {
                if (kept.Pins == null) return;
                var waiting = WaitingOf(db);
                foreach (var pin in kept.Pins)
                {
                    pin.Inputs = pin.Inputs.Select(waiting.At).Where(c => c != null).Select(c => c!.Value.Outpoint).ToList();
                    if (pin.Inputs.Count > 0) continue;
                    kept.Pins = null!;
                    return;
                }
            }

            private bool IsAsClosedOf(VaultWithdrawalRow row, LiteDatabase? db)
            {
                if (row.Pins == null) return false;
                var waiting = WaitingOf(db);
                return AllWait(row.Pins.Select(p => p.Inputs).ToList(), o => waiting.At(o) is { } coin ? (coin.Place, coin.Txid) : null, txid =>
                    _neverFixed.TryGetValue((row.SmartContractUID, txid), out var may) ? may
                        : _neverFixed[(row.SmartContractUID, txid)] = MayAwaitABooking(row, txid, _height, db));
            }

            // An address costs about as much to look up as this many rows to read. A payment may pay thousands nothing is open at, and each
            // booking others: after some look-ups all of the vault's open rows are read, unless they are more than those cost, and then
            // again after twice as many. So neither ever costs much more than the other would have.
            private const int RowsPerLookUp = 32;
            internal static int LookUpsBeforeWhole = 16;
            private static readonly AtAddress NothingOpen = new() { ReadTo = long.MaxValue };

            private AtAddress At(OfVault kept, string vault, string key, long most, LiteDatabase? db)
            {
                if (kept.Open.TryGetValue(key, out var at) && at.ReadTo >= most) return at;
                if (!kept.OpenWhole && ++kept.LookUps > kept.WholeAfter) ReadWhole(kept, vault, db);
                if (kept.OpenWhole) return kept.Open.GetValueOrDefault(key) ?? NothingOpen;
                at = OpenAt(kept, key); // one nothing is open at is kept too
                foreach (var row in BtcAttestStore.OpenPayoutsAt(vault, key, at.ReadTo, most, _height >= Globals.SignedPaymentSettlesHeight, db)) Put(kept, at, AsKept(row, db));
                at.ReadTo = most;
                return at;
            }

            private AtAddress OpenAt(OfVault kept, string key)
            {
                if (kept.Open.TryGetValue(key, out var at)) return at;
                kept.Open[key] = at = new AtAddress { ReadTo = kept.OpenWhole ? long.MaxValue : -1 };
                Count(kept, 1);
                return at;
            }

            private void ReadWhole(OfVault kept, string vault, LiteDatabase? db)
            {
                kept.WholeAfter = 2 * kept.LookUps;
                var includeHeld = _height >= Globals.SignedPaymentSettlesHeight;
                // Nothing is looked up in the middle of the rows: unless all coins that wait are known, once they are read.
                var texts = _height < Globals.WithdrawalWorkInTurnsHeight || WaitingOf(db).AllKnown ? null : new Dictionary<string, string>(StringComparer.Ordinal);
                Func<VaultWithdrawalRow, VaultWithdrawalRow> cut = texts == null ? row => AsKept(row, db) : row => WithCoins(row, texts);
                // Those held for a booking are kept already, as a rule.
                IEnumerable<VaultWithdrawalRow>? held = _of != null ? kept.HeldNow : kept.Held?.Values;
                if (BtcAttestStore.OpenPayoutsOf(vault, includeHeld && held == null, RowsPerLookUp * kept.LookUps, cut, db) is not { } rows) return;
                if (texts != null) rows.ForEach(row => KeepThoseWaiting(row, db));
                if (includeHeld && held != null) rows.AddRange(held.Where(r => !string.IsNullOrEmpty(r.DestinationScriptHex)));
                kept.OpenWhole = true;
                foreach (var row in rows)
                    if (!kept.ByRef.ContainsKey(row.Ref)) Put(kept, OpenAt(kept, BtcAttestStore.OpenPayoutKeyOf(row.DestinationScriptHex)), row);
                foreach (var (key, at) in kept.Open.ToList())
                {
                    at.ReadTo = long.MaxValue;
                    if (at.OldestFirst.Count > 0) continue;
                    kept.Open.Remove(key);
                    Count(kept, -1);
                }
            }

            private void Put(OfVault kept, AtAddress at, VaultWithdrawalRow row)
            {
                TakeOut(kept, row.Ref);
                // One that is kept as held already is the same row there and here, and counts once.
                VaultWithdrawalRow? held = null;
                if (row.State == VaultWithdrawalState.Held && kept.Held?.TryGetValue(row.Ref, out held) == true) row = held!;
                var open = new OpenRow { Row = row };
                if (row.State == VaultWithdrawalState.Held)
                {
                    if (!kept.PaymentKeys.TryGetValue((row.HeldForTxid ?? "", row.SmartContractUID), out open.Payment)) // the same for thousands of them
                        kept.PaymentKeys[(row.HeldForTxid ?? "", row.SmartContractUID)] = open.Payment = VaultKeyOf(_store!, VaultPaymentRow.IdOf(row.HeldForTxid ?? "", row.SmartContractUID));
                    if (!kept.ByPayment.TryGetValue(open.Payment, out var group)) kept.ByPayment[open.Payment] = group = new HashSet<OpenRow>();
                    group.Add(open);
                }
                else open.ItsPaymentIsKept = false; // held for none
                at.Put(open);
                kept.ByRef[row.Ref] = (at, open);
                if (kept.Held?.ContainsKey(row.Ref) != true) Count(kept, 1);
            }

            private void TakeOut(OfVault kept, string reference)
            {
                if (!kept.ByRef.Remove(reference, out var was)) return;
                was.At.Remove(was.Row);
                if (was.Row.Payment is { } payment && kept.ByPayment.TryGetValue(payment, out var group) && group.Remove(was.Row) && group.Count == 0)
                    kept.ByPayment.Remove(payment);
                if (kept.Held?.ContainsKey(reference) != true) Count(kept, -1);
            }

            private static bool ItsPaymentIsKeptOf(OfVault kept, OpenRow row, long vfxHeight, LiteDatabase? db)
            {
                if (row.ItsPaymentIsKept is { } known) return known;
                var payment = BtcAttestStore.Payment(row.Row.HeldForTxid ?? "", row.Row.SmartContractUID, db);
                foreach (var held in kept.ByPayment[row.Payment!])
                    held.ItsPaymentIsKept ??= IsKeptFor(held.Row, payment, vfxHeight, db);
                return row.ItsPaymentIsKept!.Value;
            }

            // ── The operation's own writes ────────────────────────────────────────────────────────────────

            /// <summary>This flow saved withdrawal rows, as they stand now: what it keeps follows.</summary>
            public static void NoteSaved((long Began, long Ended) write, LiteDatabase store, IReadOnlyCollection<VaultWithdrawalRow> rows)
            {
                string? last = null;
                foreach (var row in rows)
                    if (row.SmartContractUID != last) VaultFigureReads.PayoutRowsChanged(store, last = row.SmartContractUID);
                Note(kept => kept.Saved(write, store, rows));
            }

            /// <summary>This flow saved a kept payment (<see cref="Saved(ValueTuple{long, long}, LiteDatabase, VaultPaymentRow, bool)"/>).</summary>
            public static void NoteSaved((long Began, long Ended) write, LiteDatabase store, VaultPaymentRow payment, bool sameWindow)
            {
                VaultFigureReads.PayoutRowsChanged(store, payment.SmartContractUID);
                Note(kept => kept.Saved(write, store, payment, sameWindow));
            }

            /// <summary>This flow saved a key of the vault.</summary>
            public static void NoteKeySaved(long written, LiteDatabase store, string vault)
            {
                VaultFigureReads.PayoutRowsChanged(store, vault);
                Note(kept => kept.KeySaved((written, written), store, vault));
            }

            // The block's follow every write, also of a step that counts nothing against the block's budget (a request's own row, a new key):
            // the chain's state has one writer at a time (StateWriteContext), so while a block is applied it is its apply that writes.
            // Not followed, by the writer's own or by one another thread is at, all of it is read again when next asked for.
            private static void Note(Action<PayoutRows> note)
            {
                var (block, step, operation) = (_blockPins?.Payouts, _pinBudget?.Payouts, VaultFigureReads.PayoutRows);
                foreach (var kept in new[] { block, ReferenceEquals(step, block) ? null : step, operation })
                    if (kept != null && kept.Enter())
                        try { note(kept); }
                        finally { kept.Leave(); }
            }

            /// <summary>Whether nothing but this write was made since the rows were read: what is kept then follows it.</summary>
            private bool Follows((long Began, long Ended) write)
            {
                if (_seen < 0 || _seen != write.Began - 1 || write.Ended > write.Began + 1) return false; // all of it is read again when next asked for
                _seen = write.Ended;
                return true;
            }

            private void Saved((long Began, long Ended) write, LiteDatabase store, IReadOnlyCollection<VaultWithdrawalRow> rows)
            {
                if (!Follows(write) || _vaults.Count == 0 || !ReferenceEquals(store, _store)) return;
                foreach (var row in rows)
                {
                    if (string.IsNullOrEmpty(row.SmartContractUID) || !_vaults.TryGetValue(VaultKeyOf(store, row.SmartContractUID), out var kept)) continue;
                    if (kept.Held == null) kept.Awaited.Clear(); // worked out from rows read elsewhere: whether it was one of them is not known
                    else
                    {
                        var held = DropHeld(kept, row.Ref);
                        if (row.State == VaultWithdrawalState.Held)
                        {
                            TakeHeld(kept, WithoutTransactions(row));
                            held = true;
                        }
                        if (held) kept.Awaited.Clear();
                    }
                    TakeOut(kept, row.Ref);
                    if (string.IsNullOrEmpty(row.DestinationScriptHex) || !BtcAttestStore.IsOpenPayout(row.State, _height >= Globals.SignedPaymentSettlesHeight)) continue;
                    var key = BtcAttestStore.OpenPayoutKeyOf(row.DestinationScriptHex);
                    if (kept.OpenWhole || kept.Open.TryGetValue(key, out var at) && row.MinPayoutShareSats <= at.ReadTo) Put(kept, OpenAt(kept, key), AsKept(row, store));
                }
            }

            /// <summary>
            /// A kept payment was saved: the rows held for it are asked again whether it is kept for them. <paramref name="sameWindow"/>: it
            /// was there before, seen in the same block and of the same size. What the held rows wait for is then worked out again only if it
            /// pays an address one of them is held at: any other is counted by its size alone, whether claimed, dropped or neither.
            /// </summary>
            private void Saved((long Began, long Ended) write, LiteDatabase store, VaultPaymentRow payment, bool sameWindow)
            {
                if (!Follows(write) || _vaults.Count == 0 || !ReferenceEquals(store, _store) || string.IsNullOrEmpty(payment.SmartContractUID)
                    || !_vaults.TryGetValue(VaultKeyOf(store, payment.SmartContractUID), out var kept)) return;
                if (kept.Awaited.Count > 0 && (!sameWindow || kept.Held == null || payment.Outputs?.Any(o => o.ScriptHex != null && kept.HeldAt.ContainsKey(o.ScriptHex)) == true))
                    kept.Awaited.Clear();
                if (kept.ByPayment.TryGetValue(VaultKeyOf(store, payment.Id), out var group))
                    foreach (var row in group) row.ItsPaymentIsKept = null;
            }

            /// <summary>A key of the vault was saved: a payment to it now pays the vault itself.</summary>
            private void KeySaved((long Began, long Ended) write, LiteDatabase store, string vault)
            {
                if (!Follows(write) || _vaults.Count == 0 || !ReferenceEquals(store, _store) || !_vaults.TryGetValue(VaultKeyOf(store, vault), out var kept)) return;
                kept.Awaited.Clear();
                DropMatch(kept);
                foreach (var row in kept.ByPayment.Values.SelectMany(g => g)) row.ItsPaymentIsKept = null;
            }

            /// <summary>What judging a payment reads of a row (<see cref="PaidOutput"/> for a vouched payment, <see cref="ShareLeftUnpaid(VaultWithdrawalRow, VaultShortfall, long)"/>).</summary>
            private static VaultWithdrawalRow WithoutTransactions(VaultWithdrawalRow row) => new()
            {
                Ref = row.Ref, SmartContractUID = row.SmartContractUID, DestinationScriptHex = row.DestinationScriptHex, AmountSats = row.AmountSats,
                ShortfallShareSats = row.ShortfallShareSats, MinPayoutShareSats = row.MinPayoutShareSats, RequestVfxHeight = row.RequestVfxHeight,
                IsBridgeExit = row.IsBridgeExit, IsSweep = row.IsSweep, State = row.State, HeldForTxid = row.HeldForTxid, Pins = null!,
                ShareGivenBackOnLocks = row.ShareGivenBackOnLocks is not { Count: > 0 } given ? null
                    : given.ConvertAll(a => new PoolUnlockAllocation { LockId = a.LockId, UnlockAmount = a.UnlockAmount, SmartContractUID = a.SmartContractUID }),
            };
        }
    }
}
