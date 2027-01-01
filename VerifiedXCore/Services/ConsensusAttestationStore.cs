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

        /// <summary>
        /// Heights taken ahead of the tip: as many as are kept behind it. Attestations are sent out while their block is made and
        /// taken, not later, so a caster up to this many blocks behind keeps what it is sent; one further behind reads the blocks'
        /// certificates, or asks the casters once it is there. An entry leaves only when the tip has passed its height, so one for
        /// a height far ahead would stay.
        /// There is no such limit below the tip: a second text for an old height is still shown to the evidence watcher.
        /// </summary>
        private const int TakenHeightsAheadOfTip = RetainHeightsBehindTip;

        public const string HeightTooFarAhead = "Height too far ahead of the tip";

        /// <summary>Whether <paramref name="height"/> is further ahead of the tip than the store takes.</summary>
        public static bool TooFarAhead(long height) => height > Globals.LastBlock.Height + TakenHeightsAheadOfTip;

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
        /// is kept as the signed message spells it (lower case): one signature under another spelling is the same entry, and
        /// a second entry of the caster's over a hash is refused. Except: the witnesses an entry carries are not signed, so
        /// anyone holding a caster's text could hand it in first with witnesses that prove nothing. With
        /// <paramref name="proofCounts"/> (the release proof as the block's certificate reads it, where the block is in hand)
        /// an entry whose proof passes replaces a kept one over the same hash whose proof does not. A signature longer than one a
        /// block is passed on with is refused: it counts for no certificate, and would keep the caster's own spelling of it out.
        /// </summary>
        public static bool TryAdd(long height, string casterAddress, string blockHash, CasterAttestation attestation, out string? error,
            Func<CasterAttestation, bool>? proofCounts = null)
        {
            error = null;
            if (TooFarAhead(height))
            {
                error = HeightTooFarAhead;
                return false;
            }
            if (attestation.Signature is { Length: > BlockStaging.MaxAttestationSignatureChars })
            {
                error = "Signature too long";
                return false;
            }
            blockHash = (blockHash ?? "").ToLowerInvariant();
            // What the evidence watcher is shown once the lock is released (node-local; it never changes what is kept).
            CasterAttestation? kept;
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

                kept = mine.FirstOrDefault(x => string.Equals(x.Hash, blockHash, StringComparison.Ordinal)).Attestation;
                if (kept == null)
                {
                    otherBlocks = mine.Select(x => x.Attestation).ToList();
                    if (mine.Count >= MaxBlocksPerCaster)
                        mine.RemoveAt(0);
                    mine.Add((blockHash, attestation));
                }
            }
            if (kept == null)
            {
                EvidenceWatcher.SawAttestation(height, casterAddress, attestation, otherBlocks!);
                return true;
            }
            EvidenceWatcher.SawSameBlock(height, casterAddress, kept, attestation);

            error = "Duplicate attestation for caster";
            // The text kept, sent again with no witnesses, says nothing the kept one does not: anyone can send that, and judging the two reads the block.
            if (string.Equals(kept.Text, attestation.Text, StringComparison.Ordinal) && !(attestation.Proof?.Count > 0)) return false;
            // The signature checks of a proof are made outside the lock; the kept entry is replaced only if it is still there.
            if (proofCounts == null || ReferenceEquals(kept, attestation) || proofCounts(kept) || !proofCounts(attestation))
                return false;
            lock (Mut)
            {
                if (!Store.TryGetValue(height, out var inner) || !inner.TryGetValue(casterAddress, out var mine)) return false;
                var at = mine.FindIndex(x => string.Equals(x.Hash, blockHash, StringComparison.Ordinal) && ReferenceEquals(x.Attestation, kept));
                if (at < 0) return false;
                mine[at] = (blockHash, attestation);
            }
            error = null;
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

        /// <summary>The casters heard at the height by the block each signed (one that signed several is under each).</summary>
        public static IReadOnlyDictionary<string, List<string>> SignersByBlock(long height)
        {
            lock (Mut)
                return Store.TryGetValue(height, out var inner)
                    ? inner.SelectMany(kv => kv.Value.Select(x => (x.Hash, Caster: kv.Key))).GroupBy(x => x.Hash, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Select(x => x.Caster).ToList(), StringComparer.Ordinal)
                    : new Dictionary<string, List<string>>();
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
