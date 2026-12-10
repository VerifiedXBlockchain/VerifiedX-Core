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

        /// <summary>
        /// Heights kept behind the tip: 64, and never past the evidence window (<see cref="SlashingEvidence.WindowBlocks"/>),
        /// whose texts no evidence can name. Every network's window is longer (600 blocks on devnet, 14,400 elsewhere).
        /// </summary>
        private static long RetainHeights => Math.Min(RetainHeightsBehindTip, SlashingEvidence.WindowBlocks);

        private static void PruneUnsafe(long lastCommittedHeight)
        {
            var floor = lastCommittedHeight - RetainHeights;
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
            // What the evidence watcher is shown once the lock is released (node-local; it never changes what is kept).
            CasterAttestation? sameBlock = null;
            List<CasterAttestation>? otherBlocks = null;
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

                var held = mine.FirstOrDefault(x => string.Equals(x.Hash, blockHash, StringComparison.Ordinal));
                if (held.Attestation != null)
                {
                    error = "Duplicate attestation for caster";
                    sameBlock = held.Attestation;
                }
                else
                {
                    otherBlocks = mine.Select(x => x.Attestation).ToList();
                    if (mine.Count >= MaxBlocksPerCaster)
                        mine.RemoveAt(0);
                    mine.Add((blockHash, attestation));
                }
            }
            if (sameBlock != null)
            {
                EvidenceWatcher.SawSameBlock(height, casterAddress, sameBlock, attestation);
                return false;
            }
            EvidenceWatcher.SawAttestation(height, casterAddress, attestation, otherBlocks!);
            return true;
        }

        /// <summary>The kept attestations of <paramref name="casterAddress"/> at the height, newest first (for the evidence watcher).</summary>
        public static IReadOnlyList<CasterAttestation> GetForCaster(long height, string casterAddress)
        {
            lock (Mut)
                return Store.TryGetValue(height, out var inner) && inner.TryGetValue(casterAddress, out var mine)
                    ? Enumerable.Reverse(mine).Select(x => x.Attestation).ToList()
                    : Array.Empty<CasterAttestation>();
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
