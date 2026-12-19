using System.Collections.Concurrent;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// The finished signatures this node led for each input it signed, kept for a while by group key and sighash. A
    /// transaction with many inputs is signed one ceremony per input; a run that failed at a later input used to throw away
    /// the inputs already signed, and the next run signed them all again, so with enough inputs a run might never get
    /// through. The sighash commits to the transaction and the input, so a kept signature fits only that same input of
    /// that same transaction. It is a finished Schnorr signature: public once the transaction is broadcast, and nothing to
    /// protect.
    ///
    /// Kept on disk too (a node-local collection, in no checkpoint), so a node that restarts does not sign again what it
    /// had; and passed between leaders through the key's holders (FrostKeptSignatures). Whatever its source, a kept
    /// signature is checked on its input before it is used, so a wrong one only means the input is signed again.
    /// </summary>
    public static class FrostSignatureStore
    {
        /// <summary>Signatures kept at most; the oldest are dropped past it.</summary>
        public const int MaxKept = 10_000;
        /// <summary>How long a signature is kept.</summary>
        public static readonly TimeSpan KeptFor = TimeSpan.FromHours(24);

        private const string Collection = "rsrv_frost_kept_signatures";
        private sealed class Row
        {
            [BsonId] public string Id { get; set; } = "";
            public string Signature { get; set; } = "";
            public long AtTicks { get; set; }
        }

        private static readonly ConcurrentDictionary<string, (string Signature, DateTime At)> Kept = new(StringComparer.Ordinal);
        private static int _loaded;

        private static ILiteCollection<Row>? Rows() => DbContext.DB_vBTC?.GetCollection<Row>(Collection);

        /// <summary>Reads what was kept on disk, once: what is past <see cref="KeptFor"/> is dropped there too.</summary>
        private static void LoadOnce()
        {
            if (Interlocked.Exchange(ref _loaded, 1) == 1) return;
            try
            {
                var rows = Rows();
                if (rows == null) { _loaded = 0; return; } // no database yet: read when there is one
                var now = DateTime.UtcNow;
                foreach (var row in rows.FindAll().ToList())
                {
                    var at = new DateTime(row.AtTicks, DateTimeKind.Utc);
                    if (now - at > KeptFor || row.Signature.Length != 128) rows.Delete(row.Id);
                    else Kept.TryAdd(row.Id, (row.Signature, at));
                }
                Trim();
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"The kept signatures could not be read: {ex.Message}", "FrostSignatureStore.LoadOnce"); }
        }

        private static string KeyOf(string? groupKey, string sighash) => $"{groupKey?.ToLowerInvariant()}|{sighash.ToLowerInvariant()}";

        private static void Trim()
        {
            if (Kept.Count <= MaxKept) return;
            foreach (var old in Kept.OrderBy(kv => kv.Value.At).Take(Kept.Count - MaxKept).Select(kv => kv.Key).ToList())
            {
                Kept.TryRemove(old, out _);
                try { Rows()?.Delete(old); } catch { }
            }
        }

        /// <summary>Keeps the 64-byte Schnorr signature (hex) made for <paramref name="sighash"/> under <paramref name="groupKey"/>.</summary>
        public static void Keep(string? groupKey, string sighash, string signatureHex)
        {
            if (string.IsNullOrEmpty(sighash) || string.IsNullOrEmpty(signatureHex) || signatureHex.Length != 128) return;
            LoadOnce();
            var key = KeyOf(groupKey, sighash);
            var at = DateTime.UtcNow;
            Kept[key] = (signatureHex.ToLowerInvariant(), at);
            try { Rows()?.Upsert(new Row { Id = key, Signature = signatureHex.ToLowerInvariant(), AtTicks = at.Ticks }); }
            catch (Exception ex) { ErrorLogUtility.LogError($"A kept signature could not be written: {ex.Message}", "FrostSignatureStore.Keep"); }
            Trim();
        }

        /// <summary>The signature kept for <paramref name="sighash"/> under <paramref name="groupKey"/>, if it is still kept.</summary>
        public static bool TryGet(string? groupKey, string sighash, out string signatureHex)
        {
            signatureHex = "";
            if (string.IsNullOrEmpty(sighash)) return false;
            LoadOnce();
            var key = KeyOf(groupKey, sighash);
            if (!Kept.TryGetValue(key, out var kept)) return false;
            if (DateTime.UtcNow - kept.At > KeptFor)
            {
                Kept.TryRemove(key, out _);
                try { Rows()?.Delete(key); } catch { }
                return false;
            }
            signatureHex = kept.Signature;
            return true;
        }

        /// <summary>Tests only: forgets everything, on disk too.</summary>
        internal static void Clear()
        {
            Kept.Clear();
            try { Rows()?.DeleteAll(); } catch { }
            _loaded = 0;
        }

        /// <summary>Tests only: forgets what is in memory, as a restart does; what is on disk is read again.</summary>
        internal static void ForgetInMemoryForTests()
        {
            Kept.Clear();
            _loaded = 0;
        }
    }
}
