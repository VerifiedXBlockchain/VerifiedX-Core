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
            FrostSessionStorage.DueKeysReadForTests = null;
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

        /// <summary>
        /// Through the store: the due keys are read once a block. A second read in the same block gives the count kept for
        /// it; the next block reads again; a read that fails is not kept, so the next start in the same block reads again,
        /// and meanwhile the last count read holds.
        /// </summary>
        [Fact]
        public void TheDueKeys_AreReadFromTheStoreOnceABlock_AndAFailedReadIsNotKept()
        {
            var priorStore = VerifiedXCore.Data.DbContext.DB_BtcAttest;
            using var store = new LiteDB.LiteDatabase(new System.IO.MemoryStream());
            VerifiedXCore.Data.DbContext.DB_BtcAttest = store;
            var scripts = store.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts);
            scripts.Insert(new VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow { ScriptHex = "51retired", RekeyDueSinceVfxHeight = 5, RetiredAtVfxHeight = 9 }); // retired: not due
            const int baseline = 0;
            var priorTip = Globals.LastBlock;
            var added = new List<string>();
            void Due(int count)
            {
                for (var i = 0; i < count; i++)
                {
                    var row = new VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow
                    {
                        ScriptHex = "51" + Guid.NewGuid().ToString("N"), SmartContractUID = "due-" + Guid.NewGuid().ToString("N"),
                        CreatedAtVfxHeight = 1, RekeyDueSinceVfxHeight = 5,
                    };
                    scripts.Insert(row);
                    added.Add(row.ScriptHex);
                }
            }
            try
            {
                FrostSessionStorage.ForgetDueKeys();
                Globals.LastBlock = new VerifiedXCore.Models.Block { Height = 700_000 };
                Due(60);
                var first = baseline + 60;
                Assert.Equal(Math.Max(100, 2 * first), FrostSessionStorage.RekeyRoomSize());     // read from the store

                Due(20);                                                                          // more come due in the same block
                Assert.Equal(Math.Max(100, 2 * first), FrostSessionStorage.RekeyRoomSize());     // the count kept for the block

                Globals.LastBlock = new VerifiedXCore.Models.Block { Height = 700_001 };
                FrostSessionStorage.DueKeysReadForTests = () => throw new InvalidOperationException("the store could not be read");
                Assert.Equal(Math.Max(100, 2 * first), FrostSessionStorage.RekeyRoomSize());     // failed: the last count holds

                FrostSessionStorage.DueKeysReadForTests = null;
                VerifiedXCore.Data.DbContext.DB_BtcAttest = null!;                                // the store not open: a failed read
                Assert.Equal(Math.Max(100, 2 * first), FrostSessionStorage.RekeyRoomSize());     // the last count holds, nothing kept
                VerifiedXCore.Data.DbContext.DB_BtcAttest = store;
                Assert.Equal(Math.Max(100, 2 * (first + 20)), FrostSessionStorage.RekeyRoomSize()); // not kept: read again, same block
            }
            finally
            {
                VerifiedXCore.Data.DbContext.DB_BtcAttest = priorStore;
                Globals.LastBlock = priorTip;
            }
        }

        /// <summary>
        /// A block becomes the tip before its state is applied, and a branch can have another block at the same height. A count read before
        /// the state was there, or on the other branch, is not the one of this block: it is read again.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TheDueKeys_AreReadAgain_OnceTheBlocksStateIsApplied_AndForAnotherBlockAtItsHeight(bool anotherBlock)
        {
            var (priorTip, priorApplied) = (Globals.LastBlock, VerifiedXCore.Data.StateData.StateAppliedThrough);
            var (due, reads) = (60, 0);
            try
            {
                FrostSessionStorage.ForgetDueKeys();
                FrostSessionStorage.DueKeysReadForTests = () => { reads++; return due; };
                VerifiedXCore.Data.StateData.NoteStateAppliedThrough(anotherBlock ? 700_001 : 700_000);
                Globals.LastBlock = new VerifiedXCore.Models.Block { Height = 700_001, Hash = "one" };
                Assert.Equal((120, 120, 1), (FrostSessionStorage.RekeyRoomSize(), FrostSessionStorage.RekeyRoomSize(), reads));

                due = 80;
                if (anotherBlock) Globals.LastBlock = new VerifiedXCore.Models.Block { Height = 700_001, Hash = "another" };
                else VerifiedXCore.Data.StateData.NoteStateAppliedThrough(700_001);
                Assert.Equal((160, 160, 2), (FrostSessionStorage.RekeyRoomSize(), FrostSessionStorage.RekeyRoomSize(), reads));
            }
            finally
            {
                Globals.LastBlock = priorTip;
                VerifiedXCore.Data.StateData.NoteStateAppliedThrough(priorApplied);
            }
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
