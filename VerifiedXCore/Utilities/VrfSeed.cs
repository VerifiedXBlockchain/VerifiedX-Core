using System.Security.Cryptography;
using System.Text;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Services;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// The block producer's VRF seed from Globals.VrfSeedHeight. Before it the VRF of height h hashed the parent's block
    /// hash, and the parent's producer chose fields of that hash, so it could try variants until it won the next round.
    /// From the height the seed of h is SHA256("vfx-vrf-seed|" + hash of the epoch's anchor block + "|" + h): the anchor is
    /// VrfAnchorLagBlocks below the epoch's first height, final before the epoch starts, and within an epoch the seed is a
    /// function of the anchor and the height alone, so a block withheld or varied changes no later seed. A key made after
    /// the anchor could be ground against the known schedule, so a validator produces in an epoch only if the active set at
    /// its anchor lists it as registered before the anchor.
    /// </summary>
    public static class VrfSeed
    {
        /// <summary>Block hash at a height, from block storage (never Globals.BlockHashes), read without the rest of the block. Test seam.</summary>
        internal static Func<long, string?> BlockHashAt = BlockchainData.GetBlockHashByHeight;

        /// <summary>A block's VRF mix (BlockVrf), from block storage, read without the rest of the block. Test seam.</summary>
        internal static Func<long, string?> MixAt = BlockchainData.GetBlockVrfMixByHeight;

        /// <summary>
        /// What a block at <paramref name="height"/> gives as a seed to whatever is drawn from it (the producers of an epoch,
        /// the emergency committee, the Base signer order): its VRF mix from Globals.VrfMixHeight, which its producer could
        /// only publish or withhold, else its hash, which its producer could choose. Null when the block is not in storage.
        /// </summary>
        public static string? SeedMaterialAt(long height) =>
            BlockVrf.Active(height) ? NullIfEmpty(MixAt(height)) : NullIfEmpty(BlockHashAt(height));

        private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

        /// <summary>The active validator set as of a height, from committed blocks. Test seam.</summary>
        internal static Func<long, List<VBTCValidator>> ActiveAt = VBTCValidatorRegistry.GetActiveValidatorsAt;

        /// <summary>The validators active at <paramref name="anchor"/> and registered before it.</summary>
        public static IEnumerable<string> EligibleAt(long anchor) =>
            ActiveAt(anchor)
                .Where(v => v.RegistrationBlockHeight < anchor && !string.IsNullOrEmpty(v.ValidatorAddress))
                .Select(v => v.ValidatorAddress);

        /// <summary>
        /// The producers of an epoch anchored at <paramref name="anchor"/>: <see cref="EligibleAt"/> and, for a block from
        /// Globals.SeatRollCallHeight, the seats in force at the anchor. The registry lists who had a heartbeat carried in the blocks
        /// before it, so a committee that left heartbeats out chose the producers of the next epoch; a seat has been bonded for
        /// longer than any epoch, so its key cannot have been made for the seed either.
        /// </summary>
        private static IEnumerable<string> ProducersAt(long anchor, SeatSetRow? seats) =>
            seats == null ? EligibleAt(anchor) : EligibleAt(anchor).Concat(seats.Members);

        public const string IneligibleReason = "vrf-epoch";

        public static bool Active(long height) => height >= Globals.VrfSeedHeight;

        public static long Epoch(long height) => (height - Globals.VrfSeedHeight) / Globals.VrfEpochBlocks;

        public static long EpochStart(long height) => Globals.VrfSeedHeight + Epoch(height) * Globals.VrfEpochBlocks;

        public static long AnchorHeight(long height) => EpochStart(height) - Globals.VrfAnchorLagBlocks;

        /// <summary>The seed of <paramref name="height"/> (at or above the height), or null when the anchor block is not in storage.</summary>
        public static string? SeedFor(long height)
        {
            var anchorHash = SeedMaterialAt(AnchorHeight(height));
            if (string.IsNullOrEmpty(anchorHash))
                return null;
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes($"vfx-vrf-seed|{anchorHash}|{height}"))).ToLowerInvariant();
        }

        /// <summary>
        /// The VRF's third input for <paramref name="height"/>: the parent's hash below the height, the epoch seed from it
        /// (null when the anchor is not in storage, so no proof is made or accepted).
        /// </summary>
        public static string? ThirdInput(long height, string prevBlockHash) => Active(height) ? SeedFor(height) : prevBlockHash;

        private sealed record EligibleSet(long Anchor, string AnchorHash, bool Seats, HashSet<string> Addresses);
        private static volatile EligibleSet? _eligibleCache;

        internal static void ClearCacheForTests() => _eligibleCache = null;

        /// <summary>Why an address slashed by a block below the one it would produce may not produce it (Globals.SlashBurnHeight).</summary>
        public const string SlashedReason = "slashed";

        /// <summary>
        /// Null when <paramref name="address"/> may produce at <paramref name="height"/>, else <see cref="IneligibleReason"/>. Below
        /// the height everyone may. From Globals.SlashBurnHeight an address slashed by a block below the height never may
        /// (<see cref="SlashedReason"/>), in any epoch: the proofs this node makes and those it accepts are both judged here.
        /// </summary>
        public static string? Ineligibility(string? address, long height)
        {
            if (VerifiedXCore.Services.ValidatorBond.SlashedBefore(address, height)) return SlashedReason;
            if (!Active(height))
                return null;
            if (string.IsNullOrEmpty(address))
                return IneligibleReason;
            var anchor = AnchorHeight(height);
            var anchorHash = BlockHashAt(anchor);
            if (string.IsNullOrEmpty(anchorHash))
                return IneligibleReason;
            var seats = height >= Globals.SeatRollCallHeight;
            var cached = _eligibleCache;
            if (cached == null || cached.Anchor != anchor || cached.AnchorHash != anchorHash || cached.Seats != seats)
            {
                var set = seats ? ValidatorSeats.SetInForceAt(anchor) : null;
                cached = new EligibleSet(anchor, anchorHash, seats, new HashSet<string>(ProducersAt(anchor, set), StringComparer.Ordinal));
                // Not kept while the seats of an anchor that has them cannot be read (the state is being restored).
                if (set != null || !seats || ValidatorSeats.ChangePointAtOrBelow(anchor - 1) < 0) _eligibleCache = cached;
            }
            return cached.Addresses.Contains(address) ? null : IneligibleReason;
        }
    }
}
