using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The re-key room was 100 places shared by every vault, so 50 seats holding the turns of some due keys kept every
    /// other due key out. The room now holds two places for every due key when more than 50 are due: each due key's turn
    /// holder (who takes the place of a ceremony led out of turn) always finds one.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostRekeyRoomSizeTests : IDisposable
    {
        public void Dispose()
        {
            FrostSessionStorage.DueKeysForTests = null;
            FrostSessionStorage.ForgetDueKeys();
        }

        private static List<DKGSession> RekeysUnderWay(int count, long now) =>
            Enumerable.Range(0, count).Select(i => new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), LeaderAddress = "xSeat" + (i / 2), RekeyOf = "vault" + i, StartTimestamp = now, LastProgressTimestamp = now,
            }).ToList();

        [Theory]
        [InlineData(0, 100)]
        [InlineData(50, 100)]
        [InlineData(80, 160)]
        [InlineData(600, 1200)]
        public void TheRoom_HoldsTwoPlacesForEveryDueKey_AndNeverFewerThanBefore(int due, int places)
        {
            FrostSessionStorage.DueKeysForTests = () => due;
            Assert.Equal(places, FrostSessionStorage.RekeyRoomSize());
        }

        [Fact]
        public void ARoomFullAtTheOldSize_TakesAnotherStart_WhenMoreKeysAreDue()
        {
            var now = TimeUtil.GetTime();
            var underWay = RekeysUnderWay(FrostSessionStorage.MAX_REKEY_DKG_SESSIONS, now);

            FrostSessionStorage.DueKeysForTests = () => 10;
            Assert.Equal(FrostSessionStorage.RekeyRoomFullReason,
                FrostSessionStorage.DkgStartRefusal(underWay, now, Guid.NewGuid().ToString(), now, null, null, rekeyOf: "vaultNew"));

            FrostSessionStorage.DueKeysForTests = () => 80;
            Assert.Null(FrostSessionStorage.DkgStartRefusal(underWay, now, Guid.NewGuid().ToString(), now, null, null, rekeyOf: "vaultNew"));
        }
    }
}
