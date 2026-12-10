using System.Globalization;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The chain epochs: from each entry's height on, a signed message names that epoch in its chain id
    /// (<see cref="ConsensusMessageFormatter.ChainIdAt"/>). The epoch is raised wherever the chain was rolled back or a node's
    /// signing record may be lost (a whole-network rollback, a restored or copied disk), so a signature made before is
    /// never evidence against one made after. Pinned in the release on mainnet and testnet; read from the node's
    /// configuration (ChainEpochs=height:number,...) on a custom testnet. Empty: every height is epoch 0.
    /// </summary>
    public static class ChainEpochs
    {
        public readonly record struct Entry(long FromHeight, long Number);

        /// <summary>The epoch at <paramref name="height"/>: the number of the last entry from at or below it, 0 with none.</summary>
        public static long EpochAt(IReadOnlyList<Entry> epochs, long height)
        {
            long epoch = 0;
            foreach (var e in epochs)
            {
                if (e.FromHeight > height) break;
                epoch = e.Number;
            }
            return epoch;
        }

        /// <summary>
        /// Reads "height:number,height:number,..." (empty or null: no epochs). Both heights and numbers strictly increase and
        /// numbers start at 1. Anything else throws: a node that cannot read its epochs cannot name its chain.
        /// </summary>
        public static IReadOnlyList<Entry> Parse(string? text)
        {
            var list = new List<Entry>();
            if (string.IsNullOrEmpty(text)) return list;
            foreach (var item in text.Split(','))
            {
                var parts = item.Split(':');
                if (parts.Length != 2
                    || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var from)
                    || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                    throw new FormatException($"ChainEpochs: '{item}' is not height:number.");
                if (number < 1)
                    throw new FormatException($"ChainEpochs: epoch numbers start at 1 ('{item}').");
                if (list.Count > 0 && (from <= list[^1].FromHeight || number <= list[^1].Number))
                    throw new FormatException($"ChainEpochs: '{item}' does not come after '{list[^1].FromHeight}:{list[^1].Number}' in both height and number.");
                list.Add(new Entry(from, number));
            }
            return list;
        }
    }
}
