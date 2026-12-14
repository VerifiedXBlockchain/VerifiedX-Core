using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SlashBurnHeight an address whose bond was slashed by a block below a change point is ejected there, the first change
    /// point after its slash: out of P and out of the queue without waiting for the leave pace, never queued again, and the
    /// reference drops by it at once (previous - LeavesAt(n) + new seats - ejected). Until then it is still in the set stored.
    /// Below the gate a slash mark is never read. Blocks are applied with StateData.UpdateTreis; the burn's write to the bond
    /// (ValidatorBond.MarkSlashed) stands in for the evidence that makes it, tested on its own (SlashingEvidenceTests).
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        private static void Slash(V who, long height) => ValidatorBond.MarkSlashed(who.Address, height, null);

        private async Task<T> WithBurnHeight<T>(long gate, Func<Task<T>> run)
        {
            var prior = Globals.SlashBurnHeight;
            try
            {
                Globals.SlashBurnHeight = gate;
                return await run();
            }
            finally { Globals.SlashBurnHeight = prior; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OneEjectionBesideAPacedExit_LowersTheReferenceByTwo_AndCeremoniesCarryOn(bool gateSet)
        {
            await WithBurnHeight(gateSet ? 620 : long.MaxValue, async () =>
            {
                Globals.SeatLeaveWindowBlocks = 100;                   // one leave a change point at this size
                await EightSeats();
                var (leaving, slashed) = (_old[0], _old[1]);
                await Apply(640, Heartbeats(_old.Take(8).Skip(1)).Append(LifecycleTx(leaving, TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
                await Apply(650);
                Slash(slashed, 650);

                // Until the change point it is still in the set in force (the funds paths leave it out from block 651).
                Assert.True(ValidatorSeats.IsSeatAt(slashed.Address, 700));
                Assert.Equal(gateSet, ValidatorBond.SlashedAmong(new[] { slashed.Address }, 651).Count == 1);

                await Apply(700, Heartbeats(_old.Take(8).Skip(2)));
                var set = ValidatorSeats.SetAt(700)!;
                Assert.DoesNotContain(leaving.Address, set.Members);  // served at the pace
                Assert.Equal(700, ValidatorBond.Row(leaving.Address)!.ExitHeight);
                if (gateSet)
                {
                    Assert.DoesNotContain(slashed.Address, set.Members);
                    Assert.Equal(6, set.Members.Count);
                    Assert.Equal(6, set.Reference);                    // 8 - LeavesAt(8) + 0 - 1: two below the last set's
                    Assert.False(ValidatorSeats.CeremoniesStoppedAt(701));
                    var row = ValidatorSeats.Row(slashed.Address)!;
                    Assert.Equal(SeatState.Out, row.State);
                    Assert.Equal(0, row.ExitPointHeight);              // not an exit: nothing recorded on the bond
                    Assert.Equal(0, ValidatorBond.Row(slashed.Address)!.ExitHeight);
                }
                else
                {
                    Assert.Contains(slashed.Address, set.Members);     // as before: the mark is not read
                    Assert.Equal(7, set.Members.Count);
                    Assert.Equal(7, set.Reference);
                }

                // Its sign of life at 640 is recent enough to queue, but an ejected address never queues again.
                await Apply(800, Heartbeats(_old.Take(8).Skip(2)));
                Assert.Equal(gateSet, !Members(800).Contains(slashed.Address));
                if (gateSet) Assert.Equal(SeatState.Out, ValidatorSeats.Row(slashed.Address)!.State);
                return 0;
            });
        }

        /// <summary>
        /// A slash in a block below the change point ejects at it; one in the change point's own block (its transactions are
        /// applied after the seats are judged) or after it, at the next one. Two ejections at one change point both lower the
        /// reference, outside the pace.
        /// </summary>
        [Fact]
        public async Task AnEjection_JustBeforeAtAndJustAfterAChangePoint_TakesEffectAtTheFirstChangePointAboveTheSlash()
        {
            await WithBurnHeight(620, async () =>
            {
                Globals.SeatLeaveWindowBlocks = 100;
                await EightSeats();
                var (before, at, after) = (_old[0], _old[1], _old[2]);
                await Apply(640, Heartbeats(_old.Take(8)));
                await Apply(699);
                Slash(before, 699);
                Slash(at, 700);                                        // written by block 700, read only from block 701

                await Apply(700, Heartbeats(_old.Take(8).Skip(3)));
                Assert.DoesNotContain(before.Address, Members(700));
                Assert.Contains(at.Address, Members(700));
                Assert.Equal(7, ValidatorSeats.SetAt(700)!.Reference);

                await Apply(701);
                Slash(after, 701);
                await Apply(800, Heartbeats(_old.Take(8).Skip(3)));
                Assert.DoesNotContain(at.Address, Members(800));
                Assert.DoesNotContain(after.Address, Members(800));
                Assert.Equal(5, Members(800).Count);
                Assert.Equal(5, ValidatorSeats.SetAt(800)!.Reference); // 7 - 1 - 2, floored at the 5 counted
                Assert.False(ValidatorSeats.CeremoniesStoppedAt(801));
                return 0;
            });
        }

        /// <summary>
        /// Three of eight ejected in one window. At the pace alone the reference would stay at 7 and P (5) would be below 90% of
        /// it, stopping every ceremony, re-keys included; with the ejections taken off at once it is 5 and they carry on.
        /// </summary>
        [Fact]
        public async Task SeveralEjectionsInOneWindow_LowerTheReferenceTogether_SoCeremoniesDoNotStop()
        {
            await WithBurnHeight(620, async () =>
            {
                await EightSeats();
                await Apply(640, Heartbeats(_old.Take(8)));
                await Apply(650);
                foreach (var v in _old.Take(3)) Slash(v, 650);
                await Apply(700, Heartbeats(_old.Take(8).Skip(3)));
                Assert.Equal(_old.Take(8).Skip(3).Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal), Members(700));
                Assert.Equal(5, ValidatorSeats.SetAt(700)!.Reference);
                Assert.False(ValidatorSeats.CeremoniesStoppedAt(701));
                return 0;
            });
        }

        /// <summary>
        /// A suspended seat is in the reference, so its ejection lowers it at once; a queued join is not, so its ejection takes
        /// it out of the queue and leaves the reference alone.
        /// </summary>
        [Fact]
        public async Task AnEjectedSuspendedSeat_LeavesTheReference_AndAnEjectedJoin_LeavesTheQueue()
        {
            await WithBurnHeight(620, async () =>
            {
                Globals.SeatLeaveWindowBlocks = 100;
                await EightSeats();
                Globals.SeatSuspendBlocks = 250;                      // a join is admitted with a sign of life at most 150 blocks old
                var ordered = _late.OrderBy(v => v.Address, StringComparer.Ordinal).ToList();
                await Apply(640, ordered.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).Concat(Heartbeats(_old.Take(8))).ToArray());
                await Apply(700);
                Assert.Contains(ordered[0].Address, Members(700));
                Assert.Equal(SeatState.Queued, ValidatorSeats.Row(ordered[1].Address)!.State);
                Assert.Equal(9, ValidatorSeats.SetAt(700)!.Reference);

                // The queued join is slashed: out of the queue at 800, the reference as it was.
                await Apply(750, Heartbeats(_old.Take(7).Append(ordered[0])).Append(LifecycleTx(ordered[1], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)).ToArray());
                Slash(ordered[1], 750);
                await Apply(800);
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(ordered[1].Address)!.State);
                Assert.DoesNotContain(ordered[1].Address, Members(800));
                Assert.Equal(9, ValidatorSeats.SetAt(800)!.Reference);

                // _old[7], silent since 640, is suspended at 900 and slashed; _old[0] asks to leave. Both go at 1,000.
                await Apply(850, Heartbeats(_old.Take(7).Append(ordered[0])));
                await Apply(900);
                Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(_old[7].Address)!.State);
                Assert.Equal(9, ValidatorSeats.SetAt(900)!.Reference);
                await Apply(950, Heartbeats(_old.Take(7).Skip(1).Append(ordered[0])).Append(LifecycleTx(_old[0], TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
                Slash(_old[7], 950);
                await Apply(1_000);
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(_old[7].Address)!.State);
                Assert.DoesNotContain(_old[0].Address, Members(1_000));
                Assert.Equal(7, Members(1_000).Count);
                Assert.Equal(7, ValidatorSeats.SetAt(1_000)!.Reference); // 9 - 1 - 1
                return 0;
            });
        }

        /// <summary>
        /// A seat queued on its return from a suspension is in the reference, so its ejection lowers it at once, beside a paced
        /// leave and a fresh join at the same change point: nine seats, the returning seat queued and a reference of ten; the
        /// returning seat is slashed, one seat's leave is served and a newcomer enters, so P and the reference are both nine
        /// (max(9, 10 - 1 + 1 - 1)). The returning row goes Out with Returning cleared and stays out, sign of life or not.
        /// </summary>
        [Fact]
        public async Task AnEjectedReturningSeatInTheQueue_LeavesTheReference_BesideAPacedLeaveAndANewJoin()
        {
            await WithBurnHeight(620, async () =>
            {
                Globals.SeatLeaveWindowBlocks = 100;                   // one leave a change point at this size
                await EightSeats();
                var steady = _old.Take(6).Concat(_old.Skip(8).Take(2)).ToList();
                await Apply(640, Heartbeats(_old.Take(10)));
                await Apply(700);                                      // _old[8] and _old[9] queue; one enters a change point
                await Apply(750, Heartbeats(steady));
                await Apply(800);
                Assert.Equal(10, Members(800).Count);
                Assert.Equal(10, ValidatorSeats.SetAt(800)!.Reference);

                // _old[6] and _old[7], silent since 640, are suspended at 1,000; both show life and queue on their return at
                // 1,100, where one of them enters (one join a change point at this size) and the other waits, still counted.
                await Apply(850, Heartbeats(steady));
                await Apply(950, Heartbeats(steady));
                await Apply(1_000);
                Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(_old[6].Address)!.State);
                Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(_old[7].Address)!.State);
                await Apply(1_050, Heartbeats(_old.Take(10)));
                await Apply(1_100);
                var (back, returning) = ValidatorSeats.Row(_old[6].Address)!.State == SeatState.Seat ? (_old[6], _old[7]) : (_old[7], _old[6]);
                Assert.Equal(SeatState.Seat, ValidatorSeats.Row(back.Address)!.State);
                var queued = ValidatorSeats.Row(returning.Address)!;
                Assert.Equal((SeatState.Queued, true), (queued.State, queued.Returning));
                Assert.Equal(9, Members(1_100).Count);
                Assert.Equal(10, ValidatorSeats.SetAt(1_100)!.Reference);

                // A seat asks to leave, a newcomer shows life, the returning seat shows life too (it is ahead of the newcomer
                // in the queue, aged earlier) and is slashed.
                var (leaving, newcomer) = (_old[0], _late[0]);
                var seats = steady.Skip(1).Append(back).ToList();
                await Apply(1_120, Heartbeats(seats.Append(returning).Append(newcomer)).Append(LifecycleTx(leaving, TransactionType.VBTC_V2_VALIDATOR_EXIT)).ToArray());
                await Apply(1_150, Heartbeats(seats.Append(returning).Append(newcomer)));
                Slash(returning, 1_150);

                await Apply(1_200);
                var row = ValidatorSeats.Row(returning.Address)!;
                Assert.Equal((SeatState.Out, false), (row.State, row.Returning));
                Assert.DoesNotContain(leaving.Address, Members(1_200)); // served at the pace
                Assert.Equal(1_200, ValidatorBond.Row(leaving.Address)!.ExitHeight);
                Assert.Contains(newcomer.Address, Members(1_200));      // the join the returning seat would have taken
                Assert.Equal(9, Members(1_200).Count);
                Assert.Equal(9, ValidatorSeats.SetAt(1_200)!.Reference); // max(9, 10 - 1 + 1 - 1)
                Assert.False(ValidatorSeats.CeremoniesStoppedAt(1_201));

                // A sign of life does not bring it back: it is never queued again.
                await Apply(1_250, Heartbeats(seats.Append(returning).Append(newcomer)));
                await Apply(1_300);
                row = ValidatorSeats.Row(returning.Address)!;
                Assert.Equal((SeatState.Out, false), (row.State, row.Returning));
                Assert.DoesNotContain(returning.Address, Members(1_300));
                Assert.Equal(9, Members(1_300).Count);
                Assert.Equal(9, ValidatorSeats.SetAt(1_300)!.Reference);
                return 0;
            });
        }
    }
}
