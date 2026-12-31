using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        private static HashSet<string>? KnownScripts(string vault, LiteDatabase? db)
        {
            if (string.IsNullOrEmpty(vault)) return null;
            if (SettlingScripts(vault, db) is { } settling) return settling;
            if (_reportOpenRows != null && _reportOpenRows.TryGetValue(vault, out var report) && report.Of(db)
                && report.KnownScripts is { } known) return known;
            if (_rowReadsOpen && ReferenceEquals(db, _retryReadsDb) && _retryReads != null
                && _retryReads.TryGetValue(vault, out var reads) && reads.Version == BtcAttestStore.WritesVersion)
            {
                if (reads.OwnScripts != null) return reads.OwnScripts;
                if (reads.Scripts != null) return reads.OwnScripts = reads.Scripts.Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            return VaultKeyCheckReads.ListedScripts(vault, db ?? BtcAttestStore.Db);
        }

        private static bool OwnOutput(string vault, string? script, LiteDatabase db, bool asListed = false) =>
            !string.IsNullOrEmpty(vault) && VaultKeyCheckReads.AtOutput(script, db, asListed) is { } key
            && string.Equals(key.Script, script, StringComparison.OrdinalIgnoreCase)
            && db.Collation.Compare(key.Vault, vault) == 0;

        /// <summary>Only the scripts among these outputs matter. Never use this set for another payment.
        /// A short vault list, or one already read in this pass, can answer all of them at once.</summary>
        private static HashSet<string> OutputScripts(string vault, IReadOnlyList<BtcTxOutput> outputs, LiteDatabase? db, BtcTxOutput? paid = null) =>
            OutputScripts(vault, outputs.Where(o => o != paid).Select(o => o.ScriptHex), db);

        private static HashSet<string> OutputScripts(string vault, IEnumerable<string?> destinations, LiteDatabase? db) =>
            KnownScripts(vault, db) ?? OwnAmong(vault, destinations, db);

        private static HashSet<string> OwnAmong(string vault, IEnumerable<string?> destinations, LiteDatabase? db)
        {
            if (string.IsNullOrEmpty(vault)) return new(StringComparer.OrdinalIgnoreCase);
            var store = db ?? BtcAttestStore.Db;
            var scripts = destinations.Select(s => s ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = scripts.Count(s => !VaultKeyCheckReads.HasOutputAnswer(s, store));
            if (VaultKeyCheckReads.ListedScripts(vault, store, unknown) is { } shorter) return shorter;
            scripts.RemoveWhere(s => !OwnOutput(vault, s, store, asListed: true));
            return scripts;
        }

        /// <summary>What the outputs pay the vault's own keys, in all.</summary>
        private static long SatsToOwn(string vault, IReadOnlyList<BtcTxOutput> outputs, LiteDatabase? db) =>
            KnownScripts(vault, db) is { } known ? SatsTo(known, outputs) : PaidBack.Of(vault, outputs, db);

        private static long SatsTo(HashSet<string> scripts, IReadOnlyList<BtcTxOutput> outputs) =>
            outputs.Where(o => scripts.Contains(o.ScriptHex ?? "")).Sum(o => o.Sats);

        /// <summary>
        /// What a payment paid back to its vault's own keys, worked out once and kept from one check to the next. A payment can have thousands of
        /// outputs, each of them looked up by itself on a vault with more keys than that, and every booking of the payment asks for it.
        /// </summary>
        /// <remarks>
        /// Kept by the vault's name and a digest of all the outputs: a payment whose row changes is another one here. It stands from one revision of
        /// the key rows to a later one while nothing but keys was saved between them and none of the outputs pays one that is new or was another
        /// vault's (KeyHolderIndex.NewKeysSince); after any other write it is worked out again. A thread with a transaction open reads for itself and
        /// keeps nothing: it can see rows that no other does. Each takes about 250 bytes whatever the payment's size, and there are at most twice
        /// <see cref="MostKept"/> of a store.
        /// </remarks>
        private sealed class PaidBack
        {
            /// <summary>With fewer outputs than this, looking them up is no more work than finding what is kept.</summary>
            private const int FewestOutputs = 8;
            private const int MostKept = 4_096;

            private sealed record Known(long Keys, long Sats);
            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase,
                VerifiedXCore.Utilities.TwoGenerationCache<(string Vault, Guid, Guid), PaidBack>> _kept = new();
            private volatile Known? _known;

            public static long Of(string vault, IReadOnlyList<BtcTxOutput> outputs, LiteDatabase? db)
            {
                var store = db ?? BtcAttestStore.Db;
                if (outputs.Count < FewestOutputs || string.IsNullOrEmpty(vault) || VaultFigureReads.OffForTests
                    || BtcVaultKeys.KeyHolderIndex.NewKeysSince(store) == null) return SatsTo(OwnAmong(vault, outputs.Select(o => o.ScriptHex), store), outputs);
                var ofStore = _kept.GetValue(store, _ => new(MostKept));
                var key = KeyOf(vault, outputs);
                PaidBack kept;
                lock (ofStore)
                    if (!ofStore.TryGet(key, out kept)) ofStore.Set(key, kept = new());
                if (kept.Now(outputs, store) is { } sats) return sats;
                if (!VaultFigureReads.InAdmission) return kept.Read(vault, outputs, store);
                // One admission reads for all that ask of the same payment meanwhile. A block never waits for it.
                lock (kept) return kept.Now(outputs, store) ?? kept.Read(vault, outputs, store);
            }

            private long? Now(IReadOnlyList<BtcTxOutput> outputs, LiteDatabase store)
            {
                if (_known is not { } known || BtcVaultKeys.KeyHolderIndex.NewKeysSince(store, known.Keys) is not { } since || PaysOneOf(since.Scripts, outputs)) return null;
                if (since.Revision != known.Keys) _known = known with { Keys = since.Revision };
                return known.Sats;
            }

            private long Read(string vault, IReadOnlyList<BtcTxOutput> outputs, LiteDatabase store)
            {
                var before = BtcVaultKeys.KeyHolderIndex.NewKeysSince(store);
                long sats;
                // Every row is read after that revision, none taken from what the check around this has read already.
                using (VaultKeyCheckReads.Open(apart: true)) sats = SatsTo(OwnAmong(vault, outputs.Select(o => o.ScriptHex), store), outputs);
                if (before is { } from && BtcVaultKeys.KeyHolderIndex.NewKeysSince(store, from.Revision) is { } since && !PaysOneOf(since.Scripts, outputs))
                    _known = new(since.Revision, sats);
                return sats;
            }

            private static bool PaysOneOf(string[] keys, IReadOnlyList<BtcTxOutput> outputs)
            {
                if (keys.Length == 0) return false;
                var scripts = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                return outputs.Any(o => scripts.Contains(o.ScriptHex ?? ""));
            }

            private static (string, Guid, Guid) KeyOf(string vault, IReadOnlyList<BtcTxOutput> outputs)
            {
                var bytes = ArrayPool<byte>.Shared.Rent(outputs.Sum(o => 12 + 2 * (o.ScriptHex?.Length ?? 0)));
                try
                {
                    var length = 0;
                    foreach (var output in outputs)
                    {
                        var script = MemoryMarshal.AsBytes((output.ScriptHex ?? "").AsSpan());
                        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(length), output.Sats);
                        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(length + 8), script.Length);
                        script.CopyTo(bytes.AsSpan(length + 12));
                        length += 12 + script.Length;
                    }
                    var digest = SHA256.HashData(bytes.AsSpan(0, length));
                    return (vault, new Guid(digest.AsSpan(0, 16)), new Guid(digest.AsSpan(16)));
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
            }
        }
    }
}
