using System;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The header pre-check remembers the hashes of blocks it passed, to refuse repeats. It remembers only hashes of a
    /// block hash's length, and at most <see cref="InputValidationHelper.MAX_RECENT_BLOCKS"/> of them.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockHeaderCacheBoundTests : IDisposable
    {
        public BlockHeaderCacheBoundTests() { InputValidationHelper.ClearRecentlySeenBlocksForTests(); }
        public void Dispose() { InputValidationHelper.ClearRecentlySeenBlocksForTests(); }

        private static Block HeaderOnly(string hash) => new()
        {
            Height = 0, Version = BlockVersionUtility.GetBlockVersion(0), Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Hash = hash, PrevHash = "Genesis Block", ChainRefId = "RBX", Size = 1000,
        };

        private static string Hash(string seed) => Services.HashingService.GenerateHash(seed);

        [Fact]
        public void BlockWithAHashLongerThanABlockHash_IsRefused_AndNotRemembered()
        {
            var before = InputValidationHelper.RecentlySeenBlockCount;
            var longHash = new string('a', 1_000_008);

            var first = InputValidationHelper.ValidateBlockHeaders(HeaderOnly(longHash), "10.0.0.1");
            var again = InputValidationHelper.ValidateBlockHeaders(HeaderOnly(longHash), "10.0.0.1");

            Assert.False(first.IsValid);
            Assert.False(first.IsDuplicate);
            Assert.Contains("longer than a block hash", first.ErrorMessage);
            Assert.DoesNotContain(longHash, first.ErrorMessage);
            Assert.False(again.IsDuplicate); // refused for its length again, not as a repeat: it was never remembered
            Assert.Equal(before, InputValidationHelper.RecentlySeenBlockCount);

            Assert.False(InputValidationHelper.ValidateBlockHeaders(HeaderOnly(new string('a', 65)), "10.0.0.1").IsValid);
        }

        [Fact]
        public void BlockWithAnOrdinaryHash_Passes_AndItsRepeatIsRefusedAsADuplicate()
        {
            var hash = Hash("ordinary " + Guid.NewGuid());
            Assert.Equal(InputValidationHelper.MAX_BLOCK_HASH_LENGTH, hash.Length);

            Assert.True(InputValidationHelper.ValidateBlockHeaders(HeaderOnly(hash), "10.0.0.1").IsValid);
            var repeat = InputValidationHelper.ValidateBlockHeaders(HeaderOnly(hash), "10.0.0.1");

            Assert.False(repeat.IsValid);
            Assert.True(repeat.IsDuplicate);
        }

        [Fact]
        public void BlocksArrivingTogether_DoNotTakeTheCachePastItsLimit()
        {
            var run = Guid.NewGuid().ToString();
            for (var i = 0; i < InputValidationHelper.MAX_RECENT_BLOCKS - 8; i++)
                InputValidationHelper.ValidateBlockHeaders(HeaderOnly(Hash(run + i)), "10.0.0.1");

            System.Threading.Tasks.Parallel.For(0, 400, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 16 },
                i => Assert.True(InputValidationHelper.ValidateBlockHeaders(HeaderOnly(Hash(run + "together" + i)), "10.0.0.2").IsValid));

            Assert.Equal(InputValidationHelper.MAX_RECENT_BLOCKS, InputValidationHelper.RecentlySeenBlockCount);
        }

        [Fact]
        public void TheCacheStopsGrowingAtItsLimit_AndBlocksStillPass()
        {
            var run = Guid.NewGuid().ToString();
            for (var i = 0; i < InputValidationHelper.MAX_RECENT_BLOCKS + 500; i++)
                Assert.True(InputValidationHelper.ValidateBlockHeaders(HeaderOnly(Hash(run + i)), "10.0.0.1").IsValid);

            Assert.Equal(InputValidationHelper.MAX_RECENT_BLOCKS, InputValidationHelper.RecentlySeenBlockCount);

            // What was remembered before the cache filled is still refused as a repeat.
            Assert.True(InputValidationHelper.ValidateBlockHeaders(HeaderOnly(Hash(run + 0)), "10.0.0.1").IsDuplicate);
        }
    }
}
