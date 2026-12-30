using System.Collections.Concurrent;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// A single-use key the coordinating node makes for one web wallet's vault creation (TM-K1). The owner signs once per
    /// attempt, naming it (FrostDkgLeaderAuth.DelegationMessage); it then signs each attempt's whole start and its Round 2 set
    /// and share batches, which the owner's wallet cannot sign while the ceremony runs. It lives in this process's memory only.
    /// </summary>
    public sealed class FrostCoordinatorKey
    {
        private readonly PrivateKey _key;
        public string PublicKey { get; }
        public string Address { get; }

        /// <param name="draw">Tests only: the keys drawn, in place of random ones.</param>
        internal FrostCoordinatorKey(Func<PrivateKey>? draw = null)
        {
            do
            {
                _key = draw?.Invoke() ?? new PrivateKey("secp256k1");
                PublicKey = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            }
            // A signature leaves out the zero bytes its key begins with, and below Globals.CanonicalReadsHeight only one is put back
            // (SignatureSpelling.KeyHexAsRead): validators would refuse every start such a key signs. One key in 65,536.
            while (PublicKey.StartsWith("040000", StringComparison.Ordinal));
            Address = AccountData.GetHumanAddress(PublicKey);
        }

        public string Sign(string message) => VerifiedXCore.Services.SignatureService.CreateSignature(message, _key, PublicKey);
    }

    /// <summary>
    /// The coordinator keys made at PrepareMPCCeremonyRaw, waiting for ExecuteMPCCeremonyRaw: an hour at most, and at most
    /// <see cref="MaxPending"/> at once, so preparations nobody runs cannot pile up. A waiting key is never dropped for
    /// another: Prepare does not prove its owner, so a burst of them could otherwise break the Execute of users who had
    /// already signed their delegation. When the store is full a new Prepare is refused until keys run out their hour.
    /// </summary>
    public static class FrostCoordinatorKeys
    {
        /// <summary>A key is a few hundred bytes: far above what users prepare in an hour. Lowered in tests.</summary>
        public static int MaxPending { get; internal set; } = 4_096;
        private static readonly ConcurrentDictionary<string, (FrostCoordinatorKey Key, DateTime At)> _pending = new(StringComparer.Ordinal);
        private static readonly TimeSpan Kept = TimeSpan.FromHours(1);
        private static readonly object Mut = new();

        /// <summary>Whether a new key can be made now (keys past their hour are dropped first).</summary>
        public static bool HasRoom()
        {
            lock (Mut)
            {
                DropExpired();
                return _pending.Count < MaxPending;
            }
        }

        private static void DropExpired()
        {
            foreach (var old in _pending.Where(kv => DateTime.UtcNow - kv.Value.At > Kept).Select(kv => kv.Key).ToList()) _pending.TryRemove(old, out _);
        }

        /// <summary>
        /// A new key for the ceremony <paramref name="ceremonyId"/> (its first attempt's vault UID); null when the store is
        /// full, or when no more than <paramref name="keepFree"/> places are left in it.
        /// </summary>
        public static FrostCoordinatorKey? NewFor(string ceremonyId, int keepFree = 0)
        {
            lock (Mut)
            {
                DropExpired();
                if (_pending.Count >= MaxPending - keepFree) return null;
                var key = new FrostCoordinatorKey();
                _pending[ceremonyId] = (key, DateTime.UtcNow);
                return key;
            }
        }

        // A move can be prepared more than once before its owner signs. Keep the same time until the
        // preparation expires or is taken. The next key alone can be the same for a later move.
        private static readonly Dictionary<(string Next, string Owner, long? Requested, bool Signed), (string? Id, DateTime At)> _moves = new();

        internal static (string? Id, string? Coordinator, bool Wait) PrepareMove(string next, string owner, long? requested, bool signed, Func<string> newId, DateTime? nowForTests = null)
        {
            lock (Mut)
            {
                var move = (next, owner, requested, signed);
                var now = nowForTests ?? DateTime.UtcNow;
                if (_moves.TryGetValue(move, out var held) && now - held.At <= Kept)
                {
                    if (held.Id == null)
                    {
                        // The ID was used. Wait one second before assigning a new time to the same move.
                        if (now - held.At < TimeSpan.FromSeconds(1)) return (null, null, true);
                    }
                    else if (!signed) return (held.Id, null, false);
                    else if (Peek(held.Id) is { } waiting) return (held.Id, waiting.Address, false);
                }

                DropExpired();
                foreach (var old in _moves.Where(m => m.Value.Id == null ? now - m.Value.At >= TimeSpan.FromSeconds(1)
                    : now - m.Value.At > Kept || (m.Key.Signed && !_pending.ContainsKey(m.Value.Id))).ToList())
                    _moves.Remove(old.Key);
                // Before signed starts a move has no key. Its place must not count against the keys needed afterwards.
                if (_pending.Count >= MaxPending || _moves.Keys.Count(m => m.Signed == signed) >= MaxPending) return default;

                var coordinator = signed ? new FrostCoordinatorKey() : null;
                var id = newId();
                if (coordinator != null) _pending[id] = (coordinator, now);
                _moves[move] = (id, now);
                return (id, coordinator?.Address, false);
            }
        }

        internal static bool TakeMove(string id, FrostCoordinatorKey? coordinator, DateTime at)
        {
            lock (Mut)
            {
                if (coordinator != null && !Claim(id, coordinator)) return false;
                foreach (var move in _moves.Where(m => m.Key.Signed == (coordinator != null) && m.Value.Id == id).ToList())
                    _moves[move.Key] = (null, at);
                return true;
            }
        }

        /// <summary>The key made for the ceremony, left in place (for checking a request), or null when none is waiting.</summary>
        public static FrostCoordinatorKey? Peek(string ceremonyId) =>
            _pending.TryGetValue(ceremonyId, out var held) && DateTime.UtcNow - held.At <= Kept ? held.Key : null;

        /// <summary>Takes the key once the ceremony is admitted; false when it is no longer this one (taken, or replaced).</summary>
        public static bool Claim(string ceremonyId, FrostCoordinatorKey key) =>
            _pending.TryGetValue(ceremonyId, out var held) && ReferenceEquals(held.Key, key)
            && ((ICollection<KeyValuePair<string, (FrostCoordinatorKey, DateTime)>>)_pending).Remove(new KeyValuePair<string, (FrostCoordinatorKey, DateTime)>(ceremonyId, held));

        /// <summary>Test hook.</summary>
        internal static int PendingCount => _pending.Count;

        /// <summary>
        /// The places a delegation offered where it is optional (below the signed-start height) leaves free: Prepare is not
        /// signed, so preparations nobody runs could otherwise fill the store just before the height, where every Prepare
        /// needs a key, and keep it full for an hour after.
        /// </summary>
        public static int OptionalKeepFree => MaxPending / 2;
    }
}
