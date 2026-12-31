using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block is the tip before its state is written. The seat feed answers through the last block whose state is written, so a reader
    /// that asks on from each answer is told every notice, whenever it asks.
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        private static (long AsOf, List<SeatNotices.SeatEvent> Events, long AlarmAsOf, int N) Feed(long since)
        {
            var r = JObject.Parse((string)((OkObjectResult)new ValidatorController().GetSeatNotices(since).Result!).Value!);
            return (r["AsOfHeight"]!.Value<long>(), r["Events"]!.ToObject<List<SeatNotices.SeatEvent>>()!, r["Alarm"]!["AsOfHeight"]!.Value<long>(), r["Alarm"]!["N"]!.Value<int>());
        }

        /// <summary>Makes a block the tip and then applies it, as block validation does, and asks <paramref name="ask"/> before, during and after the apply.</summary>
        private static async Task Take(long height, Action<string> ask, params Transaction[] txs)
        {
            var block = new Block { Height = height, Hash = $"b{height}-{Guid.NewGuid():N}", StateRoot = "root" + height, Timestamp = TimeUtil.GetTime(), Transactions = txs.ToList() };
            await BlockchainData.AddBlock(block);
            Assert.Equal(height, Globals.LastBlock.Height);
            ask("tip moved");
            StateData.BlockStartStepForTests = _ => ask("being applied");
            StateData.TxApplyForTests = _ => ask("before a transaction");                          // the bonds and seats of the block are written
            try { Assert.True(await BlockValidatorService.ApplyStateAsync(block)); }
            finally { (StateData.BlockStartStepForTests, StateData.TxApplyForTests) = (null, null); }
            ask("applied");
        }

        [Fact]
        public async Task TheFeed_AskedWhileABlocksStateIsNotWritten_TellsItsNoticesOnceItIs()
        {
            await StartWithBonds(400, 500, 400, 600);
            var first = _old.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var answers = new List<(string When, long AsOf, List<SeatNotices.SeatEvent> Events, long AlarmAsOf, int N)>();
            await Take(600, when => { var f = Feed(501); answers.Add((when, f.AsOf, f.Events, f.AlarmAsOf, f.N)); });

            Assert.Equal(new[] { "tip moved", "being applied", "applied" }, answers.Select(a => a.When));
            foreach (var before in answers.Take(2))
            {
                Assert.Equal((501L, 501L), (before.AsOf, before.AlarmAsOf));                     // not 600: its state is not written
                Assert.Empty(before.Events);
            }
            Assert.Equal((600L, 600L, 10), (answers[2].AsOf, answers[2].AlarmAsOf, answers[2].N));
            Assert.Equal(first, answers[2].Events.Where(e => e.Kind == SeatNotices.SeatAged).Select(e => e.Address));
            Assert.Equal(first, answers[2].Events.Where(e => e.Kind == SeatNotices.EnteredP).Select(e => e.Address));
            Assert.Equal(20, answers[2].Events.Count);
        }

        /// <summary>
        /// A seat that is suspended and comes back is told as aged again, with the same kind, address and height it aged at. A reader that asks
        /// on from each answer at every step of every block, and drops what it had, has each notice once.
        /// </summary>
        [Fact]
        public async Task TheFeed_ReadFromAnswerToAnswer_GivesEachNoticeOnce_AlsoWhenASeatComesBack()
        {
            Globals.SeatAnchorAgeHeight = Seats;
            Globals.SeatAgeBlocks = FullAge;
            await BondEveryone();
            long h = 560;
            foreach (var v in _old.Take(8)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
            Globals.SeatSuspendBlocks = 300;
            Globals.SeatSuspendedExitBlocks = 200;

            var cursor = 0L;
            var told = new List<SeatNotices.SeatEvent>();
            void Ask(string when)
            {
                var (asOf, events, _, _) = Feed(cursor);
                Assert.True(asOf >= cursor, $"{when}: {asOf} after {cursor}");
                told.AddRange(events);
                cursor = asOf;
            }
            var back = _old[7];
            Ask("start");
            await Take(Seats, Ask);
            await Take(850, Ask, Heartbeats(_old.Take(7)));
            await Take(900, Ask);
            Assert.Equal(SeatState.Suspended, ValidatorSeats.Row(back.Address)!.State);
            await Take(950, Ask, Heartbeats(new[] { back }));
            await Take(1_000, Ask);
            Assert.Equal(SeatState.Seat, ValidatorSeats.Row(back.Address)!.State);
            Assert.Equal(1_000, cursor);

            long aged = 201 - ValidatorBond.CeremonyAgeBlocks;
            Assert.Equal(new[] { Seats, 1_000L }, told.Where(e => e.Kind == SeatNotices.SeatAged && e.Address == back.Address).Select(e => e.Height));
            var shown = told.Select(e => (e.Kind, e.Address, e.At)).Distinct().ToList();
            Assert.Equal(told.Count - 1, shown.Count);                                             // the age told again, and nothing else twice
            Assert.Equal(12, shown.Count(e => e.Kind == SeatNotices.BondFunded));                  // the ten, and the two after them
            Assert.Equal(_old.Take(8).Select(v => (SeatNotices.SeatAged, v.Address, aged)).OrderBy(e => e.Address, StringComparer.Ordinal),
                shown.Where(e => e.Kind == SeatNotices.SeatAged).OrderBy(e => e.Address, StringComparer.Ordinal));
            Assert.Equal(_old.Take(8).Select(v => (v.Address, Seats)).Append((back.Address, 1_000L)).OrderBy(e => e.Address, StringComparer.Ordinal).ThenBy(e => e.Item2),
                shown.Where(e => e.Kind == SeatNotices.EnteredP).Select(e => (e.Address, e.At)).OrderBy(e => e.Address, StringComparer.Ordinal).ThenBy(e => e.At));
        }

        /// <summary>
        /// A block writes its bonds and seats before it is applied in full. The alarm asked meanwhile is that of the block before, as its
        /// height says: without the bonds this one funds, with those it lets go, and with who was S3C then.
        /// </summary>
        [Fact]
        public async Task TheFeedsAlarm_AskedWhileABlockIsApplied_IsThatOfTheBlockBefore()
        {
            var last = (AsOf: 300L, N: 10, Waiting: 10);
            async Task Changes(long height, int n, int waiting, params Transaction[] txs)
            {
                var asked = new List<(string When, (long, int, int) Alarm)>();
                await Take(height, when =>
                {
                    var a = JObject.Parse((string)((OkObjectResult)new ValidatorController().GetSeatNotices(0).Result!).Value!)["Alarm"]!;
                    asked.Add((when, (a["AsOfHeight"]!.Value<long>(), a["N"]!.Value<int>(), a["Waiting"]!.Value<int>())));
                }, txs);
                Assert.Equal(txs.Length, asked.Count(a => a.When == "before a transaction"));
                Assert.All(asked.SkipLast(1), a => Assert.Equal((a.When, last), a));
                last = (height, n, waiting);
                Assert.Equal(("applied", last), asked[^1]);
            }
            Transaction Beat(V v, bool isS3C = false) => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, isS3C);
            Transaction BeatThatSaysNothing(V v)
            {
                var tx = Beat(v);
                var data = JObject.Parse(tx.Data);
                Assert.True(data.Remove("IsS3C"));
                tx.Data = data.ToString(Newtonsoft.Json.Formatting.None);
                tx.Build();
                return tx;
            }

            await Apply(BondRule);
            await Apply(BondRule + 1);
            await Apply(300, _late.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER)).ToArray());
            await Changes(400, 12, 12, Beat(_old[0]));                                              // two bonds funded
            await Changes(450, 11, 11, LifecycleTx(_old[9], TransactionType.VBTC_V2_VALIDATOR_EXIT), Beat(_old[0]));
            Globals.SeatSuspendBlocks = 300;
            await Changes(560, 11, 11, Heartbeats(_old.Take(8)));
            await Changes(Seats, 8, 3, Beat(_old[0]));                                              // eight sit; the ninth and the two after them wait
            await Changes(620, 8, 3, Beat(_old[8]), Beat(_old[0]));
            await Changes(650, 8, 2, Beat(_old[8], isS3C: true), Beat(_old[0]));                    // one goes S3C
            await Changes(660, 8, 2, Beat(_old[8], isS3C: true), Beat(_old[0]));                    // and says so again
            await Changes(700, 8, 2);
            await Changes(800, 8, 2);
            await Changes(870, 8, 2, BeatThatSaysNothing(_old[8]), Beat(_old[0]));                  // its declaration is older than the window: it still is
            await Changes(880, 8, 3, Beat(_old[8]), Beat(_old[0]));                                 // and is public again
        }

        /// <summary>While the state is replayed, by a rebuild from the first block or from a snapshot, it is not the chain's yet: no notice and no alarm.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheFeed_AskedWhileTheStateIsRebuilt_TellsNothing_AndAllOfItAfter(bool fromTheFirstBlock)
        {
            await StartWithBonds(400, 500, 400, 599);
            StateTreiStatusService.SetSynced(501);
            await StateSnapshotService.UpdateCycleAsync(501, Globals.LastBlock.Hash);
            for (var h = 502L; h <= 600; h++) await Apply(h);
            StateTreiStatusService.SetSynced(600);
            var before = Feed(0);
            Assert.Equal((600L, 30), (before.AsOf, before.Events.Count));

            var during = new List<(long AsOf, int Events, long AlarmAsOf, int N)>();
            StateData.ApplyStepForTests = height =>
            {
                if (height == 0) foreach (var v in _old) Fund(v, Stake + 10M);                     // (the stakes are not from these blocks)
                var f = Feed(0);
                during.Add((f.AsOf, f.Events.Count, f.AlarmAsOf, f.N));
            };
            try
            {
                Assert.True(fromTheFirstBlock ? await BlockRollbackUtility.ResetTreis() : await SnapshotRestoreUtility.TryRestoreAsync(600));
            }
            finally { StateData.ApplyStepForTests = null; }
            Assert.True(during.Count >= 99, $"{during.Count}");
            Assert.All(during, f => Assert.Equal((-1L, 0, -1L, 0), f));

            var after = Feed(0);
            Assert.Equal((before.AsOf, before.AlarmAsOf, before.N), (after.AsOf, after.AlarmAsOf, after.N));
            Assert.Equal(before.Events, after.Events);
        }
    }
}
