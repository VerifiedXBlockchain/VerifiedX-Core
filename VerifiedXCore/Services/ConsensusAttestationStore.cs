using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The casters' attestations heard for each height, served to certificate collectors. A caster signs one block at a
    /// height unless that block was proven never to be certified, and then only a block made after it
    /// (<see cref="AttestationGuard"/>), so a caster's later attestation at a height is kept beside its earlier ones and served
    /// first: a collector counts one entry per caster, the newest.
    /// </summary>
    public static class ConsensusAttestationStore
    {
        private static readonly object Mut = new object();
        private static readonly Dictionary<long, Dictionary<string, List<(string Hash, CasterAttestation Attestation)>>> Store = new();
        /// <summary>Casters kept per height.</summary>
        public const int MaxPerHeight = 12;
        /// <summary>
        /// Blocks kept per caster per height; past it the first heard gives way. A caster moves on only from a block proven
        /// never to be certified, so it signs few at one height; replaying its older signatures cannot crowd out its newest.
        /// </summary>
        public const int MaxBlocksPerCaster = 8;
        private const int RetainHeightsBehindTip = 64;

        private static void PruneUnsafe(long lastCommittedHeight)
        {
            var floor = lastCommittedHeight - RetainHeightsBehindTip;
            foreach (var key in Store.Keys.Where(k => k < floor).ToList())
                Store.Remove(key);
        }

        public static void Prune(long lastCommittedHeight)
        {
            lock (Mut)
                PruneUnsafe(lastCommittedHeight);
        }

        /// <summary>
        /// Keeps <paramref name="attestation"/>, the caster's signature over <paramref name="blockHash"/> at the height. A hash
        /// is kept as the signed message spells it (lower case): one signature under another spelling is the same entry.
        /// </summary>
        public static bool TryAdd(long height, string casterAddress, string blockHash, CasterAttestation attestation, out string? error)
        {
            error = null;
            blockHash = (blockHash ?? "").ToLowerInvariant();
            lock (Mut)
            {
                PruneUnsafe(Globals.LastBlock.Height);

                if (!Store.TryGetValue(height, out var inner))
                {
                    inner = new Dictionary<string, List<(string, CasterAttestation)>>(StringComparer.Ordinal);
                    Store[height] = inner;
                }

                if (!inner.TryGetValue(casterAddress, out var mine))
                {
                    if (inner.Count >= MaxPerHeight)
                    {
                        error = "Attestation cap for height";
                        return false;
                    }
                    mine = new List<(string, CasterAttestation)>();
                    inner[casterAddress] = mine;
                }

                if (mine.Any(x => string.Equals(x.Hash, blockHash, StringComparison.Ordinal)))
                {
                    error = "Duplicate attestation for caster";
                    return false;
                }

                if (mine.Count >= MaxBlocksPerCaster)
                    mine.RemoveAt(0);
                mine.Add((blockHash, attestation));
                return true;
            }
        }

        /// <summary>
        /// The kept attestations at the height, each caster's newest first; with <paramref name="blockHash"/>, only those
        /// over that block (a collector counts one entry per caster, so it asks for the block it collects for).
        /// </summary>
        public static IReadOnlyList<CasterAttestation> GetForHeight(long height, string? blockHash = null)
        {
            blockHash = blockHash?.ToLowerInvariant();
            lock (Mut)
            {
                if (!Store.TryGetValue(height, out var inner))
                    return Array.Empty<CasterAttestation>();
                return inner.Values.SelectMany(list => Enumerable.Reverse(list)
                        .Where(x => string.IsNullOrEmpty(blockHash) || string.Equals(x.Hash, blockHash, StringComparison.Ordinal))
                        .Select(x => x.Attestation)).ToList();
            }
        }
    }
}
