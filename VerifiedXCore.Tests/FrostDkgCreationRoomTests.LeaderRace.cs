using System;
using System.Linq;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A start's per-leader and per-network caps were judged before its session was kept, with no place held for it: starts
    /// of one leader under different session ids at once each passed, and the leader held more places than its cap. Once
    /// kept, a start's places are counted again with it (FrostSessionStorage.SettleLeaderPlaces, one start at a time): of
    /// starts at once, exactly as many as the cap allows keep theirs.
    /// </summary>
    public partial class FrostDkgCreationRoomTests
    {
        [Fact]
        public void StartsOfOneLeaderAtOnce_KeepNoMorePlacesThanItsCap()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            // The leader at its cap less one, then two starts that both passed the check before either was kept.
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER - 1; i++) Place("xRacer", $"10.{i}.0.0/24");
            var first = Place("xRacer", "10.200.0.0/24");
            var second = Place("xRacer", "10.201.0.0/24");

            Assert.True(FrostSessionStorage.SettleLeaderPlaces(first, now) ^ FrostSessionStorage.SettleLeaderPlaces(second, now));
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER,
                FrostSessionStorage.DKGSessions.Values.Count(s => s.LeaderAddress == "xRacer" && FrostSessionStorage.DkgIsUnderWay(s, now)));
            var gaveBack = first.IsAborted ? first : second;
            Assert.True(gaveBack.IsAborted);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(gaveBack.SessionId));
            Assert.Null(gaveBack.Round1SecretPackage);
        }

        [Fact]
        public void StartsFromOneNetworkAtOnce_KeepNoMorePlacesThanItsCap()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1; i++) Place("xLeader" + i, "10.9.0.0/24");
            var first = Place("xNewA", "10.9.0.0/24");
            var second = Place("xNewB", "10.9.0.0/24");

            Assert.True(FrostSessionStorage.SettleLeaderPlaces(first, now) ^ FrostSessionStorage.SettleLeaderPlaces(second, now));
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE,
                FrostSessionStorage.DKGSessions.Values.Count(s => s.SourceIp == "10.9.0.0/24" && FrostSessionStorage.DkgIsUnderWay(s, now)));
        }

        [Fact]
        public void ReKeyStartsOfOneLeaderAtOnce_KeepNoMoreThanTwoPlaces()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            DKGSession Rekey(string vault)
            {
                var s = Place("xSeat", "10.7.0.0/24");
                s.RekeyOf = vault;
                return s;
            }
            Rekey("vaultA");
            var first = Rekey("vaultB");
            var second = Rekey("vaultC");

            Assert.True(FrostSessionStorage.SettleLeaderPlaces(first, now) ^ FrostSessionStorage.SettleLeaderPlaces(second, now));
            Assert.Equal(FrostSessionStorage.MAX_REKEY_DKG_SESSIONS_PER_LEADER,
                FrostSessionStorage.DKGSessions.Values.Count(s => s.LeaderAddress == "xSeat" && FrostSessionStorage.DkgIsUnderWay(s, now)));
        }

        /// <summary>The start route settles a kept start's places this way before it answers (a production caller).</summary>
        [Fact]
        public void TheStartRoute_SettlesAKeptStartsLeaderPlaces()
        {
            var source = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRootForRace(), "VerifiedXCore", "Bitcoin", "FROST", "FrostStartup.cs"));
            Assert.Contains("FrostSessionStorage.SettleLeaderPlaces(session, dkgNow)", source);
        }

        private static string RepoRootForRace([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(thisFile))!;
    }
}
