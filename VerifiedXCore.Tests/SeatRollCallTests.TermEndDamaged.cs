using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class SeatRollCallTests
    {
        /// <summary>
        /// An order this node keeps and can no longer read is left out, and the node goes on with the others and takes the next block: it
        /// is asked for them at each. The peers that hold it bring it again, and then it is kept as before.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnOrderThisNodeCannotRead_IsLeftOut_AndTakenAgain(bool misshapen)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), due: new List<(FinalityVotePool.Received Vote, long At)>());
            var order = Order(750, Outside.Take(4));
            Assert.True(TermEnd.Keep(Order(740, Outside.Take(4)), out var why), why);
            Assert.True(TermEnd.Keep(order, out why), why);
            var id = $"750|{Hex(750).ToLowerInvariant()}";
            if (misshapen) StoreBufferPoolTests.Misshape(DbContext.DB_Config, TermEnd.Collection, id, nameof(TermEnd.KeptOrder.Checkpoint));
            else StoreBufferPoolTests.DamageOnDisk(DbContext.RSRV_DB_CONFIG, TermEnd.Collection, id);
            void StartAgain()
            {
                TermEnd.ResetForTests();
                TermEnd.Seconds = () => _seconds;
            }

            StartAgain();
            var tip = Globals.LastBlock.Height;
            var (taken, step) = await Takes(RealBlock(Office));
            Assert.True(taken, step);
            Assert.Equal(tip + 1, Globals.LastBlock.Height);
            Assert.Equal(new long[] { 740 }, TermEnd.Kept().Select(k => k.Checkpoint));
            Assert.Equal(740, TermEnd.Standing()?.Checkpoint);

            Assert.True(TermEnd.Keep(order, out why), why);
            StartAgain();
            Assert.Equal(new long[] { 750, 740 }, TermEnd.Kept().Select(k => k.Checkpoint));
        }

        /// <summary>A disk that fails for a moment loses no order: it is asked again.</summary>
        [Fact]
        public async Task AnOrderThatCannotBeReadForAMoment_IsReadAgain()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), due: new List<(FinalityVotePool.Received Vote, long At)>());
            Assert.True(TermEnd.Keep(Order(750, Outside.Take(4)), out var why), why);
            var fails = false;
            DbContext.DB_Config = WatchedStore.InPlaceOf(DbContext.DB_Config, DbContext.RSRV_DB_CONFIG, (call, collection) =>
            {
                if (fails && call == "Query" && collection == TermEnd.Collection) throw new System.IO.IOException("The device is not ready.");
            });
            TermEnd.ResetForTests();
            TermEnd.Seconds = () => _seconds;
            fails = true;
            Assert.Throws<NodeStateFaultException>(() => TermEnd.Kept());
            fails = false;
            Assert.Equal(new long[] { 750 }, TermEnd.Kept().Select(k => k.Checkpoint));
        }
    }
}
