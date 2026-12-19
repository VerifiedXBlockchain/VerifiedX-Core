using System;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Block validation's bridge guard claims every lock a bridge transaction names, its outer LockId too, and refuses a
    /// block whose transactions claim one lock twice. It read Data with JObject.Parse, which turns date-shaped text into a
    /// date in the node's own time zone, so two different outer lock ids could read as one on a node in one zone and as two
    /// elsewhere: validators in that zone refused a block the others took. From CanonicalReadsHeight the guard reads each
    /// string as written, so its verdict is the same in every zone. Driven as block validation calls it, at the block's
    /// height, with the node's time zone switched.
    /// </summary>
    public class BridgeGuardDatesAsTextTests
    {
        private const long Height = 5_000;

        private static Transaction PoolUnlock(string burn, string outerLockId, string drawnLock) => new()
        {
            TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
            Hash = burn,
            Data = JsonConvert.SerializeObject(new
            {
                Function = "VBTCBridgePoolUnlock()",
                ExitBurnTxHash = burn,
                LockId = outerLockId,
                Allocations = new[] { new { LockId = drawnLock, SmartContractUID = "sc", UnlockAmount = 0.001M } },
            }),
        };

        /// <summary>The guard's verdict on two pool unlocks of different burns and locks whose outer ids are two spellings of one instant.</summary>
        private static (bool Ok, string Reason) SecondOfTwo(string zone)
        {
            var prior = Environment.GetEnvironmentVariable("TZ");
            try
            {
                Environment.SetEnvironmentVariable("TZ", zone);
                TimeZoneInfo.ClearCachedData();
                var state = new BridgeIntraBlockGuard.State();
                Assert.True(BridgeIntraBlockGuard.TryRegister(PoolUnlock("0x01", "2026-12-11T10:00:00+01:00", "L1"), state, Height).Ok);
                return BridgeIntraBlockGuard.TryRegister(PoolUnlock("0x02", "2026-12-11T09:00:00Z", "L2"), state, Height);
            }
            finally
            {
                Environment.SetEnvironmentVariable("TZ", prior);
                TimeZoneInfo.ClearCachedData();
            }
        }

        /// <summary>
        /// Whether the TZ variable sets this process's time zone. It does on Linux and macOS; .NET on Windows reads the
        /// zone from the system and ignores it, so there the zones below cannot be switched.
        /// </summary>
        private static bool ZoneFollowsTz()
        {
            var prior = Environment.GetEnvironmentVariable("TZ");
            try
            {
                Environment.SetEnvironmentVariable("TZ", "Asia/Tokyo");
                TimeZoneInfo.ClearCachedData();
                var tokyo = TimeZoneInfo.Local.BaseUtcOffset;
                Environment.SetEnvironmentVariable("TZ", "America/New_York");
                TimeZoneInfo.ClearCachedData();
                return tokyo != TimeZoneInfo.Local.BaseUtcOffset;
            }
            finally
            {
                Environment.SetEnvironmentVariable("TZ", prior);
                TimeZoneInfo.ClearCachedData();
            }
        }

        [Fact]
        public void FromTheHeight_TheGuardReadsALockIdAsWritten_SoItsVerdictIsTheSameInEveryTimeZone()
        {
            var priors = (Globals.CanonicalReadsHeight, Globals.BridgeAllocationsArrayHeight, Globals.BridgeAllocationsDrawnHeight, Globals.PathAuditRulesHeight);
            try
            {
                // The guard claims the outer LockId beside the allocations' locks.
                (Globals.BridgeAllocationsArrayHeight, Globals.BridgeAllocationsDrawnHeight, Globals.PathAuditRulesHeight) = (1, 1, 1);

                // Below the height: the verdict depended on the zone. In UTC both ids read as one date and the second
                // transaction (so its block) was refused; in Berlin they read as two and it was taken. Shown only where
                // the zone can be switched (ZoneFollowsTz); the rule from the height is checked everywhere.
                if (ZoneFollowsTz())
                {
                    Globals.CanonicalReadsHeight = Height + 1;
                    var utc = SecondOfTwo("UTC");
                    Assert.False(utc.Ok);
                    Assert.Contains("is already drawn on by an earlier bridge transaction within this block", utc.Reason);
                    Assert.True(SecondOfTwo("Europe/Berlin").Ok);
                }

                // From it: two different ids are two locks in every zone, and the same id twice is still one lock.
                Globals.CanonicalReadsHeight = Height;
                foreach (var zone in new[] { "UTC", "Europe/Berlin", "America/New_York", "Asia/Tokyo" })
                {
                    var (ok, reason) = SecondOfTwo(zone);
                    Assert.True(ok, $"{zone}: {reason}");
                }
                var state = new BridgeIntraBlockGuard.State();
                Assert.True(BridgeIntraBlockGuard.TryRegister(PoolUnlock("0x03", "2026-12-11T10:00:00+01:00", "L3"), state, Height).Ok);
                var (again, why) = BridgeIntraBlockGuard.TryRegister(PoolUnlock("0x04", "2026-12-11T10:00:00+01:00", "L4"), state, Height);
                Assert.False(again);
                Assert.Contains("bridge lock 2026-12-11t10:00:00+01:00 is already drawn on", why, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                (Globals.CanonicalReadsHeight, Globals.BridgeAllocationsArrayHeight, Globals.BridgeAllocationsDrawnHeight, Globals.PathAuditRulesHeight) = priors;
            }
        }
    }
}
