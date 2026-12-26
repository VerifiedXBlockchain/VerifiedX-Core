using System.Collections.Concurrent;
using System.Globalization;
using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// The locks of a watched vault that a small give-back can be placed on (VBTCBridgeLockState.PlaceOnVault), and which of
    /// them an exit that can still give back has drawn on. Read from the store once for a vault in a block and kept until the
    /// block is applied: a block can give back for many exits of one vault (they expire together), and each used to read every
    /// exit the vault had paid lately and every open lock it has again.
    ///
    /// <para>What is kept is always what the store holds. Every write of a lock, an exit part, a coin an exit part spent, or
    /// an exit's record only notes which one it was (<see cref="LockWritten"/> and the others below it); before the next use
    /// those are read again, and nothing else. Where rows are replaced behind those writes (a wipe, a restore, a rollback of
    /// open writes) all of it is dropped (<see cref="Forget"/>), as it is at every block's start. So a note too many costs a
    /// read, and there is no value here that was worked out instead of read.</para>
    ///
    /// Read by the one flow that applies blocks. Node-local; never stored.
    /// </summary>
    internal static class GiveBackLocks
    {
        /// <summary>
        /// An exit's part that can still give back what the exit drew on the vault. The same parts as ever count: one waiting
        /// or fixed on coins, or paid with a share of the vault's shortfall still owed back (its share is given back on its
        /// locks, however old the payment); or one paid by a Bitcoin spend fewer than <see cref="BtcAttestRules.RewindWindowBlocks"/>
        /// blocks below the attested tip, which a rewind can still take back (BtcWithdrawals.Unsettle). Closed parts (void,
        /// expired) are final.
        /// </summary>
        /// <param name="Burn">The exit's burn, by which its record is read.</param>
        /// <param name="Held">A part on this vault that counts until its row says otherwise.</param>
        /// <param name="PaidIn">Counts until this Bitcoin block, its payment's, is past the window; null: not paid.</param>
        private readonly record struct Part(string Burn, bool Held, long? PaidIn);

        /// <summary>One vault's locks. Lock ids are compared and sorted by their characters, as the placing does.</summary>
        internal sealed class OfVault
        {
            private readonly string _uid;
            private readonly long _height;
            private readonly IEqualityComparer<string> _asStored;
            private readonly Dictionary<string, HashSet<string>> _keptBy;
            private long _tip;
            private readonly Dictionary<string, Part> _parts;                                  // by reference
            private readonly Dictionary<string, (int Parts, HashSet<string> Locks)> _burns;    // the exits those are parts of, and what each drew
            private readonly Dictionary<string, int> _drawn = new(StringComparer.Ordinal);     // by lock: how many of those exits drew it
            private readonly SortedSet<string> _open = new(StringComparer.Ordinal);
            private readonly SortedSet<string> _free = new(StringComparer.Ordinal);
            private SortedSet<(bool Blacklisted, string LockId)>? _closed;

            /// <param name="keptBy">By a part's reference, the vaults that keep it here: this one adds and removes itself.</param>
            internal OfVault(string uid, long height, long tip, IEqualityComparer<string> asStored, Dictionary<string, HashSet<string>> keptBy)
            {
                _uid = uid;
                _height = height;
                _tip = tip;
                _asStored = asStored;
                _keptBy = keptBy;
                _parts = new(asStored);
                _burns = new(asStored);
                foreach (var row in BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Waiting)
                             .Concat(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned))
                             .Concat(BtcAttestStore.SharesStillOwed(uid)))
                    Set(row.Ref, row, null);
                // The paid ones are found from the vault's coins spent in the window, not from all its history.
                foreach (var spent in BtcAttestStore.CoinsOfVaultSpentAbove(uid, tip - BtcAttestRules.RewindWindowBlocks)
                             .SelectMany(c => ExitPartsOn(c).Select(r => (Ref: r, Coin: c))).GroupBy(x => x.Ref, asStored))
                    if (!_parts.ContainsKey(spent.Key) && BtcAttestStore.Withdrawal(spent.Key) is { } row)
                        Set(row.Ref, row, PaidInOf(row, spent.Select(x => x.Coin)));
                foreach (var rec in VBTCBridgeLockState.OpenLocksOf(uid)) Set(rec);
            }

            /// <summary>Whether an exit that can still give back has drawn on the lock.</summary>
            public bool IsDrawn(string lockId) => _drawn.ContainsKey(lockId);

            /// <summary>The vault's open locks (not unlocked, not blacklisted) with something drawn on them that no such exit drew on, in the order of their ids.</summary>
            public IReadOnlyCollection<string> Free => _free;

            /// <summary>All the vault's open locks with something drawn on them, in the order of their ids.</summary>
            public IReadOnlyCollection<string> Open => _open;

            /// <summary>The vault's closed locks with something drawn on them, in the order of their ids; the blacklisted ones after all others. Read when first asked for: few give-backs come to them.</summary>
            public IEnumerable<string> Closed
            {
                get
                {
                    if (_closed == null)
                    {
                        var closed = new SortedSet<(bool Blacklisted, string LockId)>(Comparer<(bool Blacklisted, string LockId)>.Create((a, b) =>
                            a.Blacklisted != b.Blacklisted ? a.Blacklisted.CompareTo(b.Blacklisted) : string.CompareOrdinal(a.LockId, b.LockId)));
                        foreach (var rec in VBTCBridgeLockState.LocksOf(_uid))
                            if (VBTCBridgeLockState.RoomOf(rec) > 0 && (rec.IsUnlocked || rec.IsBlacklisted)) closed.Add((rec.IsBlacklisted, rec.LockId));
                        _closed = closed; // once all are read: a lock that can't be leaves none kept, not some of them
                    }
                    return _closed.Select(x => x.LockId);
                }
            }

            /// <summary>A part's row as the store has it, and the Bitcoin block it was paid in from the vault's coins.</summary>
            internal void Set(string reference, VaultWithdrawalRow? row, long? paidIn)
            {
                Part? now = row is { IsBridgeExit: true } && !string.IsNullOrEmpty(row.ExitBurnHash)
                    ? new Part(row.ExitBurnHash, _asStored.Equals(row.SmartContractUID, _uid)
                        && (row.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned || BtcAttestStore.StillOwesAShare(row)), paidIn)
                    : null;
                if (now is { } n && !CanGiveBack(n)) now = null;
                var was = _parts.TryGetValue(reference, out var before) ? before.Burn : null;
                if (now is { } part) _parts[reference] = part; else _parts.Remove(reference);
                if (was == null != (now == null)) NoteKept(reference, now != null);
                if (was == now?.Burn) return; // the exit counts, or does not, as before
                if (now?.Burn is { } burn) _burns[burn] = _burns.TryGetValue(burn, out var exit) ? (exit.Parts + 1, exit.Locks) : (1, Draw(burn));
                if (was != null) Leave(was);
            }

            /// <summary>A lock's row as the store has it.</summary>
            internal void Set(VBTCBridgeLockState rec)
            {
                var drawnOn = VBTCBridgeLockState.RoomOf(rec) > 0;
                var open = !rec.IsUnlocked && !rec.IsBlacklisted;
                if (open && drawnOn) _open.Add(rec.LockId); else _open.Remove(rec.LockId);
                NoteFree(rec.LockId);
                if (_closed == null) return;
                _closed.Remove((false, rec.LockId));
                _closed.Remove((true, rec.LockId));
                if (!open && drawnOn) _closed.Add((rec.IsBlacklisted, rec.LockId));
            }

            /// <summary>The exit's record was written: what it drew is read again.</summary>
            internal void ReadAgain(string burn)
            {
                if (!_burns.TryGetValue(burn, out var exit)) return;
                Undraw(exit.Locks);
                _burns[burn] = (exit.Parts, Draw(burn));
            }

            /// <summary>The attested Bitcoin chain grew to <paramref name="tip"/>: payments now past the rewind window can't be taken back any more. (Shorter, it would have them back: the vault is read again.)</summary>
            internal void GrowTo(long tip)
            {
                if (tip == _tip) return;
                _tip = tip;
                foreach (var (reference, part) in _parts.Where(p => !CanGiveBack(p.Value)).ToList())
                {
                    _parts.Remove(reference);
                    NoteKept(reference, false);
                    Leave(part.Burn);
                }
            }

            private void NoteKept(string reference, bool kept)
            {
                if (kept) (_keptBy.TryGetValue(reference, out var by) ? by : _keptBy[reference] = new(_asStored)).Add(_uid);
                else if (_keptBy.TryGetValue(reference, out var vaults) && vaults.Remove(_uid) && vaults.Count == 0) _keptBy.Remove(reference);
            }

            internal long Tip => _tip;
            internal string Uid => _uid;

            private bool CanGiveBack(Part part) => part.Held || part.PaidIn > _tip - BtcAttestRules.RewindWindowBlocks;

            private void Leave(string burn)
            {
                var exit = _burns[burn];
                if (exit.Parts > 1) { _burns[burn] = (exit.Parts - 1, exit.Locks); return; }
                _burns.Remove(burn);
                Undraw(exit.Locks);
            }

            /// <summary>What the exit drew, from its record (read by the burn id its parts hold, its key); one not found adds nothing, which only changes where a give-back goes first.</summary>
            private HashSet<string> Draw(string burn)
            {
                var locks = VBTCBridgeLockState.LocksDrawnBy(NodeStateFaultException.OnRead("the bridge exit records", () => VBTCBridgeBtcExitState.GetCollection().FindById(burn)), _height);
                foreach (var id in locks) { _drawn[id] = _drawn.GetValueOrDefault(id) + 1; NoteFree(id); }
                return locks;
            }

            private void Undraw(HashSet<string> locks)
            {
                foreach (var id in locks)
                {
                    if (_drawn[id] > 1) _drawn[id]--;
                    else _drawn.Remove(id);
                    NoteFree(id);
                }
            }

            private void NoteFree(string lockId)
            {
                if (_open.Contains(lockId) && !_drawn.ContainsKey(lockId)) _free.Add(lockId);
                else _free.Remove(lockId);
            }
        }

        private enum Written { Part, Exit, Lock }

        /// <summary>What is kept: for one block, of one pair of databases.</summary>
        private sealed class Kept
        {
            public readonly long Height;
            public readonly LiteDatabase Attested = BtcAttestStore.Db;
            public readonly LiteDatabase Bridge = DbContext.DB_VBTCWithdrawalRequests;
            /// <summary>Equal as the database compares ids and vault UIDs.</summary>
            public readonly StringComparer AsStored;
            public readonly Dictionary<string, OfVault> Vaults;
            /// <summary>By a part's reference, the vaults that keep it.</summary>
            public readonly Dictionary<string, HashSet<string>> KeptBy;
            /// <summary>What was written since it was last looked at: its id and, for a lock, its vault.</summary>
            public readonly ConcurrentQueue<(Written What, string Vault, string Id)> Notes = new();

            public Kept(long height)
            {
                Height = height;
                AsStored = Attested.Collation.Culture.CompareInfo.GetStringComparer(Attested.Collation.SortOptions);
                Vaults = new(AsStored);
                KeptBy = new(AsStored);
            }

            /// <summary>Reads again what was written, each once, for the vaults that are kept.</summary>
            public void CatchUp()
            {
                if (Notes.IsEmpty) return;
                var parts = new HashSet<string>(AsStored);
                var burns = new HashSet<string>(AsStored);
                var locks = new Dictionary<string, OfVault>(StringComparer.Ordinal);
                while (Notes.TryDequeue(out var note))
                    if (note.What == Written.Part) parts.Add(note.Id);
                    else if (note.What == Written.Exit) burns.Add(note.Id);
                    else if (Vaults.TryGetValue(note.Vault, out var vault)) locks[note.Id] = vault;
                foreach (var reference in parts)
                {
                    var row = BtcAttestStore.Withdrawal(reference);
                    var coins = row is { State: VaultWithdrawalState.Settled, SettledTxid: { } txid }
                        ? BtcAttestStore.CoinsSpentBy(txid).Where(c => ExitPartsOn(c).Contains(reference, AsStored)).ToList() : new List<VaultCoinRow>();
                    // Its own vault, those of the coins that paid it and those that keep it already: to any other it is nothing.
                    var of = new HashSet<string>(coins.Select(c => c.SmartContractUID).Append(row?.SmartContractUID ?? ""), AsStored);
                    if (KeptBy.TryGetValue(reference, out var keptBy)) of.UnionWith(keptBy);
                    foreach (var uid in of)
                        if (Vaults.TryGetValue(uid, out var vault))
                        {
                            PartsLookedAt++;
                            vault.Set(reference, row, PaidInOf(row, coins.Where(c => AsStored.Equals(c.SmartContractUID, vault.Uid))));
                        }
                }
                foreach (var burn in burns)
                    foreach (var vault in Vaults.Values) vault.ReadAgain(burn);
                foreach (var (lockId, vault) in locks)
                    if (VBTCBridgeLockState.GetByLockId(lockId) is { } rec) vault.Set(rec);
            }
        }

        private static volatile Kept? _kept;

        /// <summary>Tests only: how often a written part was looked at for a vault, on this thread.</summary>
        [ThreadStatic] internal static long PartsLookedAt;

        /// <summary>Tests only: called with each answer given, to be compared with one read from the store alone.</summary>
        internal static Action<OfVault, string, long>? AnsweredForTests;

        /// <summary>The locks of the watched vault <paramref name="uid"/> in the block at <paramref name="height"/>, as the store holds them now.</summary>
        public static OfVault Of(string uid, long height)
        {
            try
            {
                var kept = _kept;
                if (kept == null || kept.Height != height || !ReferenceEquals(kept.Attested, BtcAttestStore.Db) || !ReferenceEquals(kept.Bridge, DbContext.DB_VBTCWithdrawalRequests))
                    _kept = kept = new Kept(height);
                kept.CatchUp();
                var tip = BtcAttestStore.GetMeta()?.TipHeight ?? 0;
                if (kept.Vaults.TryGetValue(uid, out var vault) && vault.Tip <= tip) vault.GrowTo(tip);
                else kept.Vaults[uid] = vault = new OfVault(uid, height, tip, kept.AsStored, kept.KeptBy);
                AnsweredForTests?.Invoke(vault, uid, height);
                return vault;
            }
            catch { Forget(); throw; } // a read that failed half-way leaves nothing behind
        }

        /// <summary>Drops all that is kept: at a block's start, and where rows were replaced or taken back behind the writes noted below.</summary>
        internal static void Forget() => _kept = null;

        // Called just before the write; what was written is read when it is next needed.

        internal static void PartWritten(VaultWithdrawalRow row)
        {
            if (row.IsBridgeExit) _kept?.Notes.Enqueue((Written.Part, "", row.Ref));
        }

        /// <summary>A coin spent, or no longer spent, changes until when the parts it paid can give back.</summary>
        internal static void CoinWritten(VaultCoinRow coin, VaultCoinRow? previous)
        {
            if (_kept is not { } kept || coin.SpentByTxid == null && previous?.SpentByTxid == null) return;
            foreach (var reference in ExitPartsOn(coin).Concat(previous == null ? Enumerable.Empty<string>() : ExitPartsOn(previous)))
                kept.Notes.Enqueue((Written.Part, "", reference));
        }

        internal static void ExitWritten(string burn) => _kept?.Notes.Enqueue((Written.Exit, "", burn));

        internal static void LockWritten(VBTCBridgeLockState rec) => _kept?.Notes.Enqueue((Written.Lock, rec.SmartContractUID ?? "", rec.LockId));

        /// <summary>The exit parts among the withdrawals a coin names.</summary>
        private static IEnumerable<string> ExitPartsOn(VaultCoinRow coin) =>
            BtcWithdrawals.RefsOn(coin).Where(r => r.StartsWith(BtcWithdrawals.ExitRefStart, StringComparison.Ordinal));

        /// <summary>The Bitcoin block that paid a part: the highest in which one of <paramref name="coins"/> was spent by the transaction that settled it.</summary>
        private static long? PaidInOf(VaultWithdrawalRow? row, IEnumerable<VaultCoinRow> coins) =>
            row is not { State: VaultWithdrawalState.Settled } ? null : coins.Where(c => c.SpentByTxid != null && c.SpentByTxid == row.SettledTxid).Max(c => (long?)c.SpentInHeight);
    }
}
