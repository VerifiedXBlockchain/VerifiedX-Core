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

        internal FrostCoordinatorKey()
        {
            _key = new PrivateKey("secp256k1");
            PublicKey = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            Address = AccountData.GetHumanAddress(PublicKey);
        }

        public string Sign(string message) => VerifiedXCore.Services.SignatureService.CreateSignature(message, _key, PublicKey);
    }

    /// <summary>
    /// The coordinator keys made at PrepareMPCCeremonyRaw, waiting for ExecuteMPCCeremonyRaw: an hour at most, and at most
    /// <see cref="MaxPending"/> at once (the oldest go first), so preparations nobody runs cannot pile up.
    /// </summary>
    public static class FrostCoordinatorKeys
    {
        public const int MaxPending = 256;
        private static readonly ConcurrentDictionary<string, (FrostCoordinatorKey Key, DateTime At)> _pending = new(StringComparer.Ordinal);
        private static readonly TimeSpan Kept = TimeSpan.FromHours(1);
        private static readonly object Mut = new();

        /// <summary>A new key for the ceremony <paramref name="ceremonyId"/> (its first attempt's vault UID).</summary>
        public static FrostCoordinatorKey NewFor(string ceremonyId)
        {
            lock (Mut)
            {
                foreach (var old in _pending.Where(kv => DateTime.UtcNow - kv.Value.At > Kept).Select(kv => kv.Key).ToList()) _pending.TryRemove(old, out _);
                while (_pending.Count >= MaxPending && _pending.OrderBy(kv => kv.Value.At).Select(kv => kv.Key).FirstOrDefault() is { } oldest)
                    _pending.TryRemove(oldest, out _);
                var key = new FrostCoordinatorKey();
                _pending[ceremonyId] = (key, DateTime.UtcNow);
                return key;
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
    }
}
