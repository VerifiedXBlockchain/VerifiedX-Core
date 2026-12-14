using System.Linq;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Follow-up hardening: the committee used to verify bridge votes decides block validity, so it
    /// must come only from deterministic sources (the signed membership record for the height, else
    /// the hard-coded seed allowlist). Node-local live caster views (BlockCasters, KnownCasters) are
    /// excluded.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CommitteeDeterminismTests
    {
        [Fact]
        public void WithoutMembershipRecord_FallbackIsExactlyTheSeedAllowlist()
        {
            // No DB / no record era: the fallback must be the seed set, and must NOT include whatever happens to be in
            // the live caster bag. (A config store an earlier test closed is not "no DB": it is a fault, and throws.)
            Globals.BlockCasters.Add(new Models.Peers { ValidatorAddress = "xLiveOnlyCaster", PeerIP = "1.2.3.4" });
            var config = VerifiedXCore.Data.DbContext.DB_Config;
            VerifiedXCore.Data.DbContext.DB_Config = null;
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            try
            {
                var committee = BridgeCasterConsensus.GetCommitteeForHeight(123);
                Assert.Equal(BridgeCasterConsensus.SeedCommitteeForNetwork(Globals.IsTestNet).OrderBy(x => x), committee.OrderBy(x => x));
                Assert.DoesNotContain("xLiveOnlyCaster", committee);
            }
            finally
            {
                VerifiedXCore.Data.DbContext.DB_Config = config;
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                var kept = Globals.BlockCasters.Where(p => p.ValidatorAddress != "xLiveOnlyCaster").ToList();
                Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Models.Peers>(kept);
            }
        }

        [Fact]
        public void SeedFallback_IsNetworkSpecific()
        {
            var testnet = BridgeCasterConsensus.SeedCommitteeForNetwork(true);
            var mainnet = BridgeCasterConsensus.SeedCommitteeForNetwork(false);
            Assert.All(testnet, a => Assert.StartsWith("x", a));
            Assert.All(mainnet, a => Assert.StartsWith("R", a));
            Assert.Empty(testnet.Intersect(mainnet));
            Assert.Equal(Globals.BootstrapCasterAddresses.Count, testnet.Count + mainnet.Count);
        }

        [Fact]
        public void RequiredVotes_IsMajorityOfCommittee_WithFloorOfTwo()
        {
            Assert.Equal(2, BridgeCasterConsensus.RequiredVotesFor(new System.Collections.Generic.HashSet<string> { "a" }));
            Assert.Equal(2, BridgeCasterConsensus.RequiredVotesFor(new System.Collections.Generic.HashSet<string> { "a", "b", "c" }));
            Assert.Equal(3, BridgeCasterConsensus.RequiredVotesFor(new System.Collections.Generic.HashSet<string> { "a", "b", "c", "d", "e" }));
        }
    }
}
