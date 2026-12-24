using LiteDB;
using VerifiedXCore.Models;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// Reads stored blocks by height for a loop that awaits between them. LiteDB ties an open read to the thread it began on:
    /// a loop that goes on on another thread leaves the store's lock held, also once it has read to the end, and no checkpoint
    /// gets the store after that. Here a page of blocks is read, the read is ended, and only then are its blocks given out.
    /// </summary>
    internal static class BlocksInOrder
    {
        /// <summary>The heights a page spans at most.</summary>
        internal const int PageHeights = 1_000;

        /// <summary>A page ends with the height that brings it to this many characters of transactions, about 16 MB in memory.</summary>
        internal const long PageWeight = 8_000_000;

        /// <summary>
        /// The blocks above <paramref name="above"/> up to <paramref name="through"/> (the store's highest as the read begins, when
        /// null), in the order one read of the height index gives them: a height that is missing is passed over, and every
        /// block of a height that is there twice comes, in the order they were stored.
        /// </summary>
        public static IEnumerable<Block> Read(ILiteCollection<Block> blocks, long above = long.MinValue, long? through = null) =>
            Pages(blocks, above, through).SelectMany(page => page);

        internal static IEnumerable<List<Block>> Pages(ILiteCollection<Block> blocks, long above, long? through)
        {
            var last = through ?? blocks.Find(Query.All("Height", Query.Descending), limit: 1).FirstOrDefault()?.Height ?? long.MinValue;
            while (above < last)
            {
                var page = Page(blocks, above, last);
                if (page.Count == 0) yield break;
                above = page[^1].Height;
                yield return page;
            }
        }

        /// <summary>
        /// One page, which ends between two heights, never inside one. The read begins above a height, not at one: LiteDB gives
        /// the blocks of the height a read begins at in another order.
        /// </summary>
        private static List<Block> Page(ILiteCollection<Block> blocks, long above, long last)
        {
            var page = new List<Block>();
            long weight = 0;
            foreach (var block in blocks.Query().Where(DbQuery.GT("Height", above)).OrderBy("Height").ToEnumerable())
            {
                if (block.Height > last) break;
                if (page.Count > 0 && block.Height != page[^1].Height && (weight >= PageWeight || block.Height - page[0].Height >= PageHeights)) break;
                page.Add(block);
                weight += Weight(block);
            }
            return page;
        }

        internal static long Weight(Block block) => 1_000 + (block.Transactions?.Sum(tx => 500L + (tx.Data?.Length ?? 0)) ?? 0);
    }
}
