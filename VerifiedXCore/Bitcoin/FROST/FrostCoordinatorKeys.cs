using System.Collections.Concurrent;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// A single-use key the coordinating node makes for one web wallet's vault creation (TM-K1). The owner signs once, naming
    /// it (FrostDkgLeaderAuth.DelegationMessage); it then signs each attempt's whole start and its Round 2 set and share
    /// batches, which the owner's wallet cannot sign while the ceremony runs. It lives in this process's memory only.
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

    /// <summary>The coordinator keys made at PrepareMPCCeremonyRaw, waiting for ExecuteMPCCeremonyRaw (an hour at most).</summary>
    public static class FrostCoordinatorKeys
    {
        private static readonly ConcurrentDictionary<string, (FrostCoordinatorKey Key, DateTime At)> _pending = new(StringComparer.Ordinal);
        private static readonly TimeSpan Kept = TimeSpan.FromHours(1);

        /// <summary>A new key for the ceremony <paramref name="ceremonyId"/> (the vault's UID).</summary>
        public static FrostCoordinatorKey NewFor(string ceremonyId)
        {
            foreach (var old in _pending.Where(kv => DateTime.UtcNow - kv.Value.At > Kept).Select(kv => kv.Key).ToList()) _pending.TryRemove(old, out _);
            var key = new FrostCoordinatorKey();
            _pending[ceremonyId] = (key, DateTime.UtcNow);
            return key;
        }

        /// <summary>The key made for the ceremony, taken (once), or null when none was made or it is older than an hour.</summary>
        public static FrostCoordinatorKey? Take(string ceremonyId) =>
            _pending.TryRemove(ceremonyId, out var held) && DateTime.UtcNow - held.At <= Kept ? held.Key : null;
    }
}
