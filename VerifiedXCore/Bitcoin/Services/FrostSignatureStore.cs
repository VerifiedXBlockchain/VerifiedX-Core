using System.Collections.Concurrent;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// The finished signatures this node led for each input it signed, kept for a while by group key and sighash. A
    /// transaction with many inputs is signed one ceremony per input; a run that failed at a later input used to throw away
    /// the inputs already signed, and the next run signed them all again, so with enough inputs a run might never get
    /// through. The sighash commits to the transaction and the input, so a kept signature fits only that same input of
    /// that same transaction. It is a finished Schnorr signature: public once the transaction is broadcast, and nothing to
    /// protect.
    /// </summary>
    public static class FrostSignatureStore
    {
        /// <summary>Signatures kept at most; the oldest are dropped past it.</summary>
        public const int MaxKept = 10_000;
        /// <summary>How long a signature is kept.</summary>
        public static readonly TimeSpan KeptFor = TimeSpan.FromHours(24);

        private static readonly ConcurrentDictionary<string, (string Signature, DateTime At)> Kept = new(StringComparer.Ordinal);

        private static string KeyOf(string? groupKey, string sighash) => $"{groupKey?.ToLowerInvariant()}|{sighash.ToLowerInvariant()}";

        /// <summary>Keeps the 64-byte Schnorr signature (hex) made for <paramref name="sighash"/> under <paramref name="groupKey"/>.</summary>
        public static void Keep(string? groupKey, string sighash, string signatureHex)
        {
            if (string.IsNullOrEmpty(sighash) || string.IsNullOrEmpty(signatureHex) || signatureHex.Length != 128) return;
            Kept[KeyOf(groupKey, sighash)] = (signatureHex.ToLowerInvariant(), DateTime.UtcNow);
            if (Kept.Count <= MaxKept) return;
            foreach (var old in Kept.OrderBy(kv => kv.Value.At).Take(Kept.Count - MaxKept).Select(kv => kv.Key).ToList())
                Kept.TryRemove(old, out _);
        }

        /// <summary>The signature kept for <paramref name="sighash"/> under <paramref name="groupKey"/>, if it is still kept.</summary>
        public static bool TryGet(string? groupKey, string sighash, out string signatureHex)
        {
            signatureHex = "";
            if (string.IsNullOrEmpty(sighash) || !Kept.TryGetValue(KeyOf(groupKey, sighash), out var kept)) return false;
            if (DateTime.UtcNow - kept.At > KeptFor)
            {
                Kept.TryRemove(KeyOf(groupKey, sighash), out _);
                return false;
            }
            signatureHex = kept.Signature;
            return true;
        }

        /// <summary>Tests only.</summary>
        internal static void Clear() => Kept.Clear();
    }
}
