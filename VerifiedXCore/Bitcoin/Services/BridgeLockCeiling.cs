using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Services;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// The ceiling on the Bitcoin locked for vBTC.b (trust model of 3 December 2026, section 7): from
    /// Globals.SeatRolesHeight a bridge lock is refused when it would take the Bitcoin locked for vBTC.b past one bitcoin for
    /// each seat in P, read at the last change point. The pool's exposure then grows only as the set that guards it grows.
    ///
    /// <list type="bullet">
    /// <item>Nothing already locked is forced out: if the pool is above the ceiling when the rule starts, or after P falls,
    /// only new locks are refused.</item>
    /// <item>"Locked" is every lock not yet unlocked, blacklisted ones included, less what has been drawn from it: Bitcoin
    /// that still backs vBTC.b.</item>
    /// <item>Locks in one block are counted together (BridgeIntraBlockGuard), so two that each fit cannot pass it together,
    /// in block validation and in the producer's selection alike.</item>
    /// </list>
    /// </summary>
    public static class BridgeLockCeiling
    {
        /// <summary>One bitcoin, in sats, for each seat.</summary>
        public const long SatsPerSeat = 100_000_000L;

        public static bool Active(long height) => height >= Globals.SeatRolesHeight;

        /// <summary>The ceiling for a block at <paramref name="height"/>, in sats; 0 when no set of seats is in force.</summary>
        public static long CeilingSats(long height) => (ValidatorSeats.SetInForceAt(height)?.Members.Count ?? 0) * SatsPerSeat;

        /// <summary>
        /// The Bitcoin locked for vBTC.b in committed state, in sats. Reads the locks not yet unlocked, by their index, once for
        /// each state of the store: the sum is kept with the tip it was read at and the store's change count
        /// (VBTCBridgeLockState.Changes), and read again when either moves or the store is another, so every lock judged
        /// against one committed state does not read every open lock again. Node-local: the answer is the same sum.
        /// </summary>
        public static long LockedSats()
        {
            var store = VerifiedXCore.Data.DbContext.DB_VBTCWithdrawalRequests;
            var tip = Globals.LastBlock;
            var changes = VBTCBridgeLockState.Changes; // before the read: a write during it moves the count past this
            if (_locked is { } kept && ReferenceEquals(kept.Store, store) && kept.Height == tip?.Height && kept.Hash == tip?.Hash && kept.Changes == changes)
                return kept.Sats;
            var sats = VBTCBridgeLockState.GetCollection().Find(VerifiedXCore.Data.DbQuery.EQ(nameof(VBTCBridgeLockState.IsUnlocked), false))
                .Sum(x => Math.Max(0L, x.AmountSats - x.UnlockedAmountSats));
            _locked = new LockedAt(store, tip?.Height, tip?.Hash, changes, sats);
            return sats;
        }

        private sealed record LockedAt(object? Store, long? Height, string? Hash, long Changes, long Sats);
        private static volatile LockedAt? _locked;

        /// <summary>
        /// Why a lock of <paramref name="amountSats"/> in a block at <paramref name="height"/> is refused by the ceiling, after
        /// <paramref name="earlierInBlockSats"/> sats of the block's earlier locks; null when it fits or the rule is not active.
        /// </summary>
        public static string? Refusal(long amountSats, long height, long earlierInBlockSats = 0, long? committedLockedSats = null)
        {
            if (!Active(height) || amountSats <= 0) return null;
            var ceiling = CeilingSats(height);
            var locked = (committedLockedSats ?? LockedSats()) + earlierInBlockSats;
            if (locked + amountSats <= ceiling) return null;
            return $"{CeilingPrefix}: {locked} sats are locked for vBTC.b and the ceiling is {ceiling} (one bitcoin for each of the {ceiling / SatsPerSeat} validator seats); this lock of {amountSats} sats would pass it.";
        }

        public const string CeilingPrefix = "The vBTC.b lock ceiling is reached";

        /// <summary>
        /// Whether a refusal is the ceiling's. Such a lock is not invalid: it fits again once locks are drawn or P grows, so a
        /// producer leaves it in the pool for a later block (the pool's timestamp rule removes it if it never fits).
        /// </summary>
        public static bool IsCeilingRefusal(string? reason) => reason != null && reason.StartsWith(CeilingPrefix, StringComparison.Ordinal);
    }
}
