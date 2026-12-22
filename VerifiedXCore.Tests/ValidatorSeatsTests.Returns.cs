using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.SeatReturnsUnpacedHeight a seat back from a suspension is a seat again at the next change point and takes no
    /// new seat's place; new seats enter in the order they queued; and the Base list keeps none that waits outside P.
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        private static SeatState StateOf(V v) => ValidatorSeats.Row(v.Address)!.State;
        private static Transaction Heartbeat(V v) => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);

        /// <summary>Runs with the rule from the seats' start or not at all, over the rules it builds on, and puts the heights back.</summary>
        private static async Task WithReturns(bool rule, Func<Task> run)
        {
            var prior = (Globals.SeatReturnsUnpacedHeight, Globals.KeptSeatsHoldJoinsHeight, Globals.BaseListReferenceRuleHeight, Globals.CeremonyLivenessHeight, ValidatorSeats.MaxSeats);
            try
            {
                Globals.SeatReturnsUnpacedHeight = rule ? Seats : long.MaxValue;
                Globals.KeptSeatsHoldJoinsHeight = Globals.BaseListReferenceRuleHeight = Globals.CeremonyLivenessHeight = Seats;
                await run();
            }
            finally
            {
                (Globals.SeatReturnsUnpacedHeight, Globals.KeptSeatsHoldJoinsHeight, Globals.BaseListReferenceRuleHeight, Globals.CeremonyLivenessHeight, ValidatorSeats.MaxSeats) = prior;
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// Four of eight seats take turns: each shows life once in four change points, is suspended and comes back, so one is on
        /// its way back at every change point. Below the height each takes the one place the pace gives, and a new seat never
        /// enters. From the height the new seat enters at the change point it queues at, and the four come back beside it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task SeatsThatFallSilentAndComeBackInTurn_KeepNoNewSeatOut_FromTheHeight(bool rule) => WithReturns(rule, async () =>
        {
            await EightSeats();
            Globals.SeatSuspendedExitBlocks = 50_000;
            var (steady, turning) = (_old.Take(4).ToList(), _old.Skip(4).Take(4).ToList());
            Task Round(int k, params V[] others) => Apply(k * 100 - 50, Heartbeats(steady.Append(turning[k % 4]).Concat(others)));
            for (var k = 7; k <= 14; k++)                             // the four fall into their turns
            {
                await Round(k);
                await Apply(k * 100);
            }
            var cameBack = 0;
            for (var k = 15; k <= 26; k++)
            {
                await Round(k, _late[0]);
                Assert.Equal(SeatState.Suspended, StateOf(turning[k % 4]));
                await Apply(k * 100);
                if (StateOf(turning[k % 4]) == SeatState.Seat) cameBack++;
                Assert.Equal(rule ? SeatState.Seat : SeatState.Queued, StateOf(_late[0]));
            }
            Assert.Equal(12, cameBack);                               // one at every change point, below the height as from it
        });

        /// <summary>Three seats suspended together come back together, so key ceremonies start again a change point after they show life, not one seat at a time.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task SeatsSuspendedTogether_ComeBackTogether_FromTheHeight(bool rule) => WithReturns(rule, async () =>
        {
            await EightSeats();
            await Apply(850, Heartbeats(_old.Take(5)));
            await Apply(900);                                         // _old[5.._7] suspended
            await Apply(950, Heartbeats(_old.Take(8)));
            await Apply(1_000);
            Assert.Equal(rule ? 8 : 6, Members(1_000).Count);
            Assert.Equal(8, ValidatorSeats.SetAt(1_000)!.Reference);  // their return raises nothing: they were counted all along
            Assert.Equal(!rule, ValidatorSeats.CeremoniesStoppedAt(1_001));
        });

        /// <summary>
        /// Two new seats queue; one enters, the other waits. At the next change point a validator with an older bond queues, or a
        /// seat whose exit time ran out while it was away shows life again (it joins as a new seat). Below the height the one
        /// that came later goes ahead; from it the one that waited enters, and the other a change point after.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public Task NewSeats_EnterInTheOrderTheyQueued_FromTheHeight(bool rule, bool exitTimeRanOut) => WithReturns(rule, async () =>
        {
            await EightSeats();
            Globals.SeatSuspendedExitBlocks = 500;
            var steady = _old.Take(7).ToList();
            var later = exitTimeRanOut ? _old[7] : _old[8];           // _old[7] is suspended at 900, its exit time counted from there
            await Apply(850, Heartbeats(steady));
            await Apply(900);
            await Apply(1_050, Heartbeats(steady));
            await Apply(1_100);
            await Apply(1_250, Heartbeats(steady.Concat(_late)));
            await Apply(1_300);                                       // both late validators queue, one enters
            var waiting = _late.Single(v => StateOf(v) == SeatState.Queued);
            await Apply(1_350, Heartbeats(steady.Concat(_late).Append(later)));
            await Apply(1_400);
            Assert.Equal(rule ? SeatState.Seat : SeatState.Queued, StateOf(waiting));
            Assert.Equal(rule ? SeatState.Queued : SeatState.Seat, StateOf(later));
            var row = ValidatorSeats.Row((rule ? later : waiting).Address)!;
            Assert.False(row.Returning);
            Assert.Equal(row.Address, ValidatorSeats.InQueueOrder(ValidatorSeats.AllRows(), 1_500).First().Address);
            await Apply(1_500);
            Assert.Equal(SeatState.Seat, ValidatorSeats.Row(row.Address)!.State);
        });

        /// <summary>
        /// P is full with one of its seats suspended. Below the height a new seat takes its place, and the seat that comes back finds
        /// none. From the height the new seat waits and the seat comes back; the new one enters once a seat has left for good.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task AFullP_KeepsThePlaceOfASuspendedSeat_FromTheHeight(bool rule) => WithReturns(rule, async () =>
        {
            ValidatorSeats.MaxSeats = 8;
            await EightSeats();
            var away = _old[7];
            await Apply(850, Heartbeats(_old.Take(7).Append(_late[0])));
            await Apply(900);                                         // suspended; the new seat queues
            Assert.Equal(rule ? SeatState.Queued : SeatState.Seat, StateOf(_late[0]));
            await Apply(950, Heartbeats(_old.Take(8).Append(_late[0])));
            await Apply(1_000);
            Assert.Equal(rule ? SeatState.Seat : SeatState.Queued, StateOf(away));
            Assert.Equal(8, Members(1_000).Count);
            await Apply(1_050, Heartbeats(_old.Take(8).Append(_late[0])).Append(LifecycleTx(_old[0], TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
            await Apply(1_100);
            Assert.Equal(SeatState.Seat, StateOf(away));
            Assert.Equal(SeatState.Seat, StateOf(_late[0]));
            Assert.Equal(8, Members(1_100).Count);
        });

        /// <summary>
        /// One party has two seats of eight. One falls silent; then an outage suspends the other, which the Base list keeps; then the
        /// first comes back into P. Before the rule both are on the list, though the party never had two in P together since. From
        /// it the list is no more than P as the outage came, whoever comes back meanwhile, an outage of its own included; a seat that
        /// fell silent after the outage came is on it as it returns; and with the kept seat back the list is P again.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task TheBaseList_TakesNoSeatThatWasOutOfP_AsTheOutageCame_WhileItKeepsTheOutagesSeats(bool rule) => WithReturns(rule, async () =>
        {
            await EightSeats();
            Globals.SeatSuspendedExitBlocks = 50_000;
            var (silent, kept, later) = (_old[7], _old[6], _old[5]);
            var steady = _old.Take(5).ToList();
            List<string> OnBase(IEnumerable<string> of) => of.Select(a => BaseSignerSetPolicy.BaseAddressOf(_old.Concat(_late).Single(v => v.Address == a).Pub).ToLowerInvariant()).OrderBy(a => a, StringComparer.Ordinal).ToList();
            List<string> Target()
            {
                VBTCValidatorRegistry.InvalidateCache();
                return BaseSignerSetPolicy.TargetV6(ValidatorSeats.ChangePointAtOrBelow(Globals.LastBlock.Height), Globals.LastBlock.Height + 1)!;
            }
            void SuspendForAnOutage(V v, long at)
            {
                var row = ValidatorSeats.Row(v.Address)!;
                (row.State, row.SuspendedForFinality, row.SuspendedAtHeight) = (SeatState.Suspended, true, at);
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(row);
                var set = ValidatorSeats.SetAt(at)!;
                set.Members.Remove(v.Address);
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(set);
            }
            await Apply(850, Heartbeats(steady.Append(later).Append(kept)));
            await Apply(900);
            Assert.Equal(SeatState.Suspended, StateOf(silent));
            await Apply(950, Heartbeats(steady.Append(later).Append(kept)));
            await Apply(1_000);
            SuspendForAnOutage(kept, 1_000);
            var asItCame = OnBase(steady.Append(later).Append(kept).Select(v => v.Address));
            Assert.Equal(asItCame, Target());

            await Apply(1_050, Heartbeats(steady.Append(later).Append(silent)));
            await Apply(1_100);
            Assert.Equal(SeatState.Seat, StateOf(silent));                     // in P at once, either way
            Assert.Equal(rule ? asItCame : asItCame.Concat(OnBase(new[] { silent.Address })).OrderBy(a => a, StringComparer.Ordinal), Target());
            if (!rule) return;

            SuspendForAnOutage(silent, 1_100);                                 // and out again, by an outage this time
            Assert.Equal(asItCame, Target());
            await Apply(1_150, Heartbeats(steady.Append(silent)));             // "later" falls silent from here
            await Apply(1_200);
            Assert.Equal(SeatState.Seat, StateOf(silent));
            Assert.Equal(asItCame, Target());
            await Apply(1_350, Heartbeats(steady.Append(silent)));
            await Apply(1_400);
            Assert.Equal(SeatState.Suspended, StateOf(later));
            Assert.Equal(OnBase(steady.Append(kept).Select(v => v.Address)), Target());
            await Apply(1_450, Heartbeats(steady.Append(silent).Append(later)));
            await Apply(1_500);
            Assert.Equal(SeatState.Seat, StateOf(later));
            Assert.Equal(asItCame, Target());                                  // it was in P as the outage came

            await Apply(1_550, Heartbeats(_old.Take(8)));
            await Apply(1_600);
            Assert.Equal(SeatState.Seat, StateOf(kept));
            Assert.Equal(OnBase(_old.Take(8).Select(v => v.Address)), Target()); // nobody is kept from outside P: the list is P
            Assert.Equal(OnBase(Members(1_600)), Target());
            Assert.All(ValidatorSeats.AllRows(), r => Assert.Null(r.OffBaseListFromHeight));
        });

        /// <summary>
        /// P is full with one of its seats suspended, and a new seat waits. The suspended one shows life only as its exit time
        /// runs out: it is a new seat then, behind the one that was waiting, which takes the place it leaves.
        /// </summary>
        [Fact]
        public Task InAFullP_ASeatBackAfterItsExitTime_TakesNoPlaceFromTheOneWaiting() => WithReturns(true, async () =>
        {
            ValidatorSeats.MaxSeats = 8;
            await EightSeats();
            Globals.SeatSuspendedExitBlocks = 500;
            var away = _old[7];
            var others = _old.Take(7).Append(_late[0]).ToList();
            await Apply(850, Heartbeats(others));
            await Apply(900);                                         // suspended; the new seat queues
            await Apply(1_050, Heartbeats(others));
            await Apply(1_100);
            await Apply(1_250, Heartbeats(others));
            await Apply(1_300);
            Assert.Equal(SeatState.Queued, StateOf(_late[0]));
            await Apply(1_350, Heartbeats(others.Append(away)));
            await Apply(1_400);                                       // back in the block its exit time has run at
            Assert.Equal(SeatState.Seat, StateOf(_late[0]));
            Assert.Equal(SeatState.Queued, StateOf(away));
            Assert.False(ValidatorSeats.Row(away.Address)!.Returning);
            Assert.Equal(8, Members(1_400).Count);
        });

        /// <summary>
        /// Two seats fall silent and a new one enters in the meantime; then both come back. Below the height one of them waits
        /// outside P and is on the Base list all the same: the list holds a seat more than P. From the height the list is P at every
        /// change point. A seat an outage suspended stays on the list either way, and a returning seat a full P has no place for only below it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task TheBaseList_IsP_WhileSeatsThatFellSilentComeBack_FromTheHeight(bool rule) => WithReturns(rule, async () =>
        {
            await EightSeats();
            Globals.SeatSuspendedExitBlocks = 50_000;
            var everyone = _old.Concat(_late).ToDictionary(v => v.Address, v => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant());
            List<string> OnBase(IEnumerable<string> of) => of.Select(a => everyone[a]).OrderBy(a => a, StringComparer.Ordinal).ToList();
            List<string> Target(long changePoint)
            {
                VBTCValidatorRegistry.InvalidateCache();
                return BaseSignerSetPolicy.TargetV6(changePoint, Globals.LastBlock.Height + 1)!;
            }
            await Apply(850, Heartbeats(_old.Take(6).Append(_late[0])));
            await Apply(900);                                         // _old[6], _old[7] suspended; the new seat enters
            Assert.Equal(SeatState.Seat, StateOf(_late[0]));
            Assert.Equal(OnBase(Members(900)), Target(900));
            await Apply(950, Heartbeats(_old.Take(8).Append(_late[0])));
            await Apply(1_000);
            var outside = _old.Skip(6).Take(2).Where(v => StateOf(v) != SeatState.Seat).Select(v => v.Address).ToList();
            Assert.Equal(rule ? 0 : 1, outside.Count);
            Assert.Equal(OnBase(Members(1_000).Concat(outside)), Target(1_000));

            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
            void Put(V v, Action<ValidatorSeatRow> change)
            {
                var row = ValidatorSeats.Row(v.Address)!;
                change(row);
                rows.Upsert(row);
            }
            await Apply(1_050, Heartbeats(_old.Take(8).Append(_late[0])));
            await Apply(1_100);                                       // all of them in P now
            Assert.Equal(9, Members(1_100).Count);
            Put(_old[7], r => { r.State = SeatState.Suspended; r.SuspendedForFinality = true; r.SuspendedAtHeight = 1_100; });
            var set = ValidatorSeats.SetAt(1_100)!;
            set.Members.Remove(_old[7].Address);
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(set);
            Assert.Equal(OnBase(set.Members.Append(_old[7].Address)), Target(1_100));
            Put(_old[7], r => { r.State = SeatState.Queued; r.SuspendedForFinality = false; r.Returning = true; });
            Assert.Equal(OnBase(rule ? set.Members : set.Members.Append(_old[7].Address)), Target(1_100));
        });
    }
}
