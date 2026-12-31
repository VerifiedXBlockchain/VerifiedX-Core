using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// TM-V3: the feed of a bond funded, a seat aged, queued or entering P, and the alarm when the stake waiting to join
    /// reaches a tenth, a third or a half of P (of the eligible set before P exists). Read through the validator route; the
    /// console lines through the step block commit runs.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SeatNoticesTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly (long, long) _prior = (Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks);
        private readonly long _priorApplied = StateData.StateAppliedThrough;

        public SeatNoticesTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"seatnotices_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.SeatPopulationHeight = 1_000;
            Globals.SeatChangePointBlocks = 100;
            Globals.LastBlock = new Block { Height = 2_050 };
            StateData.NoteStateAppliedThrough(2_050);
            SeatNotices.ResetForTests();
        }

        public void Dispose()
        {
            SeatNotices.ResetForTests();
            (Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks) = _prior;
            Globals.LastBlock = _priorLastBlock;
            StateData.NoteStateAppliedThrough(_priorApplied);
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Bond(string address, long fundedSince) =>
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = address, BondedAtHeight = 1, FundedSinceHeight = fundedSince });

        private static void Seat(ValidatorSeatRow row) => DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(row);

        private static void P(params string[] members) =>
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                .Upsert(new SeatSetRow { ChangePointHeight = 2_000, Members = members.OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = members.Length });

        private static JObject Route(long since) =>
            JObject.Parse((string)((OkObjectResult)new ValidatorController().GetSeatNotices(since).Result!).Value!);

        [Fact]
        public void TheFeedShowsEachStepIntoP_AndTheAlarmCountsTheWaitingStakeAgainstP()
        {
            var seats = Enumerable.Range(0, 9).Select(i => $"xSeat{i}").ToArray();
            foreach (var s in seats) { Bond(s, 100); Seat(new ValidatorSeatRow { Address = s, State = SeatState.Seat, AgedAtHeight = 900, EnteredAtHeight = 1_000 }); }
            P(seats);
            Bond("xNewcomer", 1_500);                                                        // funded, young
            Bond("xQueued", 1_200);
            Seat(new ValidatorSeatRow { Address = "xQueued", State = SeatState.Queued, AgedAtHeight = 1_900, QueuedAtHeight = 2_000 });
            Bond("xS3C", 1_200);
            Seat(new ValidatorSeatRow { Address = "xS3C", State = SeatState.Queued, IsS3C = true, AgedAtHeight = 1_900 });

            var r = Route(1_000);
            var events = r["Events"]!.Select(e => (e["Height"]!.Value<long>(), e["Kind"]!.Value<string>(), e["Address"]!.Value<string>())).ToList();
            Assert.Contains((1_500L, SeatNotices.BondFunded, "xNewcomer"), events);
            Assert.Contains((2_000L, SeatNotices.SeatAged, "xQueued"), events);              // paged by when it was recorded (on queuing)
            Assert.Equal(1_900, r["Events"]!.First(e => e["Kind"]!.Value<string>() == SeatNotices.SeatAged && e["Address"]!.Value<string>() == "xQueued")["At"]!.Value<long>());
            // A reader that had already paged past the age's own height still gets it.
            Assert.Contains(Route(1_950)["Events"]!, e => e["Kind"]!.Value<string>() == SeatNotices.SeatAged && e["Address"]!.Value<string>() == "xQueued");
            Assert.Contains((2_000L, SeatNotices.SeatQueued, "xQueued"), events);
            Assert.DoesNotContain(events, e => e.Item1 <= 1_000);                           // only above the height asked for

            var alarm = r["Alarm"]!;
            Assert.True(alarm["PInForce"]!.Value<bool>());
            Assert.Equal(9, alarm["N"]!.Value<int>());
            Assert.Equal(2, alarm["Waiting"]!.Value<int>());                                 // the newcomer and the queued seat; S3C is not waiting
            Assert.Equal("tenth", alarm["Level"]!.Value<string>());                          // 2 of 9
            Assert.Equal("third", SeatNotices.LevelOf(3, 9));
            Assert.Equal("half", SeatNotices.LevelOf(5, 9));
            Assert.Equal("none", SeatNotices.LevelOf(0, 9));
        }

        /// <summary>A heartbeat from <paramref name="address"/> declaring <paramref name="operatorName"/>, mined at <paramref name="height"/>.</summary>
        private static void Declares(long height, string address, string operatorName) =>
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = height, Hash = $"hb{height}", PrevHash = $"hb{height - 1}",
                Transactions = new List<Transaction>
                {
                    new Transaction
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, FromAddress = address, ToAddress = address, Hash = "t" + height,
                        Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = address, IPAddress = "10.0.0.1", Operator = operatorName }),
                    },
                },
            });

        [Fact]
        public void EachDeclaredOperator_HasItsOwnAlarm_OnItsWaitingStake()
        {
            var seats = Enumerable.Range(0, 9).Select(i => $"xSeat{i}").ToArray();
            foreach (var s in seats) { Bond(s, 100); Seat(new ValidatorSeatRow { Address = s, State = SeatState.Seat, AgedAtHeight = 900, EnteredAtHeight = 1_000 }); }
            P(seats);
            foreach (var w in new[] { "xW1", "xW2", "xW3", "xW4" }) Bond(w, 1_500);
            Declares(2_010, "xW1", "Acme");
            Declares(2_011, "xW2", "acme");
            Declares(2_012, "xW3", "Acme");
            Declares(2_013, "xSeat0", "Acme");                                              // a seat it already holds
            Declares(2_014, "xW4", "Solo");

            var alarm = Route(0)["Alarm"]!;
            Assert.Equal(4, alarm["Waiting"]!.Value<int>());
            Assert.Equal("third", alarm["Level"]!.Value<string>());                          // 4 of 9
            var acme = alarm["Operators"]![0]!;
            Assert.Equal("Acme", acme["Operator"]!.Value<string>());
            Assert.Equal(3, acme["Waiting"]!.Value<int>());
            Assert.Equal(1, acme["Seats"]!.Value<int>());
            Assert.Equal("third", acme["Level"]!.Value<string>());                           // 3 of 9
            Assert.Equal("Solo", alarm["Operators"]![1]!["Operator"]!.Value<string>());
            Assert.Equal("tenth", alarm["Operators"]![1]!["Level"]!.Value<string>());        // 1 of 9
        }

        [Fact]
        public void BeforeP_AnS3CValidatorsStake_IsNotWaiting()
        {
            foreach (var a in new[] { "xA", "xB", "xC", "xD" }) Bond(a, 100);
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = 2_020, Hash = "s3c2020", Transactions = new List<Transaction>
                {
                    new Transaction
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, FromAddress = "xD", ToAddress = "xD", Hash = "s3c",
                        Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = "xD", IPAddress = "10.0.0.1", IsS3C = true }),
                    },
                },
            });
            var alarm = Route(0)["Alarm"]!;
            Assert.False(alarm["PInForce"]!.Value<bool>());
            Assert.Equal(3, alarm["N"]!.Value<int>());
            Assert.Equal(3, alarm["Waiting"]!.Value<int>());
            Assert.DoesNotContain("xD", alarm["WaitingAddresses"]!.Select(t => t.Value<string>()));
        }

        [Fact]
        public void AHeightIsNeverCutInTwo_SoTheCursorReachesEveryEvent()
        {
            foreach (var a in new[] { "xA", "xB", "xC" }) Bond(a, 1_500);
            Bond("xD", 1_600);
            var first = SeatNotices.Events(0, 2_050, max: 2);
            Assert.Equal(3, first.Count);                                                    // all three at 1,500, not two of them
            var next = SeatNotices.Events(first[^1].Height, 2_050, max: 2);
            Assert.Equal("xD", Assert.Single(next).Address);
        }

        /// <summary>
        /// A wipe that begins while the feed is read takes rows away under it: the answer does not name a height, whose notices a reader
        /// asking on from there would never be told.
        /// </summary>
        [Fact]
        public void StateTakenBackWhileTheFeedIsRead_IsNotAnsweredAsOfTheTip()
        {
            Bond("xA", 1_500);
            Seat(new ValidatorSeatRow { Address = "xA", State = SeatState.Seat, AgedAtHeight = 1_600, EnteredAtHeight = 1_700 });
            Assert.Equal((2_050L, 3), (Route(0)["AsOfHeight"]!.Value<long>(), Route(0)["Events"]!.Count()));

            var wiped = false;
            StoreRoom.OpenForTests = collection =>
            {
                if (wiped || collection != ValidatorBond.Collection) return;                  // the bonds are being read, the seats not yet
                wiped = true;
                System.Threading.Tasks.Task.Run(() =>
                {
                    using var block = StoreRoom.ForABlock();
                    StateData.NoteStateAppliedThrough(-1);                                     // as a wipe does before it removes the first row
                    DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).DeleteAll();
                    StateData.NoteStateAppliedThrough(2_050);
                }).Wait();
            };
            JObject answer;
            try { using var request = StoreRoom.ForARequest("a"); answer = Route(0); }
            finally { StoreRoom.OpenForTests = null; }
            Assert.True(wiped);
            Assert.Equal((-1L, 0, -1L), (answer["AsOfHeight"]!.Value<long>(), answer["Events"]!.Count(), answer["Alarm"]!["AsOfHeight"]!.Value<long>()));
        }

        /// <summary>
        /// A state that misses writes stays at its height while blocks go on, until it is repaired. The feed says nothing meanwhile, and
        /// asks nothing of the stores: the window of a height left behind would be read from the block store at every question.
        /// </summary>
        [Fact]
        public void AStateThatWaitsForItsRepair_TellsNothing_UntilItIsRepaired()
        {
            Bond("xA", 1_500);
            Seat(new ValidatorSeatRow { Address = "xA", State = SeatState.Seat, AgedAtHeight = 1_600, EnteredAtHeight = 1_700 });
            StateTreiStatusService.SetIncompleteApply("a write of block 2050 is missing");
            Assert.Equal(2_049, StateData.StateAppliedThrough);
            Globals.LastBlock = new Block { Height = 9_000 };
            Bond("xB", 8_000);

            var asked = new List<string>();
            StoreRoom.OpenForTests = asked.Add;
            JObject answer;
            try { using var request = StoreRoom.ForARequest("a"); answer = Route(0); }
            finally { StoreRoom.OpenForTests = null; }
            Assert.Equal((-1L, 0, -1L), (answer["AsOfHeight"]!.Value<long>(), answer["Events"]!.Count(), answer["Alarm"]!["AsOfHeight"]!.Value<long>()));
            Assert.All(asked, collection => Assert.Equal("state_trei_status", collection));    // what says that it waits, and no more

            StateTreiStatusService.SetSynced(9_000);                                          // rebuilt
            Assert.Equal((9_000L, 4), (Route(0)["AsOfHeight"]!.Value<long>(), Route(0)["Events"]!.Count()));
        }

        /// <summary>Notices are told once the block's state is in: block application drives them.</summary>
        [Fact]
        public async System.Threading.Tasks.Task TheNotices_FollowTheBlocksState_ThroughBlockApplication()
        {
            var priorSynced = Globals.IsChainSynced;
            Globals.IsChainSynced = true;
            try
            {
                var seats = Enumerable.Range(0, 9).Select(i => $"xSeat{i}").ToArray();
                foreach (var s in seats) { Bond(s, 100); Seat(new ValidatorSeatRow { Address = s, State = SeatState.Seat, AgedAtHeight = 900, EnteredAtHeight = 1_000 }); }
                P(seats);
                SeatNotices.AfterCommit(2_050);                                              // primed
                Bond("xNewcomer", 2_051);
                var block = new Block { Height = 2_051, Hash = "b2051", PrevHash = "b2050", StateRoot = "r", Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Transactions = new List<Transaction>() };
                Assert.True(await BlockValidatorService.ApplyStateAsync(block));
                await SeatNotices.WhenToldForTests();
                Assert.Contains(SeatNotices.LastLinesForTests, l => l.Contains("Bond funded: xNewcomer"));
            }
            finally { Globals.IsChainSynced = priorSynced; }
        }

        /// <summary>
        /// The notices are told off the apply path: a block's apply returns while they are still being worked out, and blocks
        /// applied meanwhile are told together on the runner's next pass, every change in them included.
        /// </summary>
        [Fact]
        public async System.Threading.Tasks.Task TheNotices_AreToldOffTheApplyPath_AndBlocksAppliedMeanwhileTogether()
        {
            var priorSynced = Globals.IsChainSynced;
            Globals.IsChainSynced = true;
            using var gate = new System.Threading.ManualResetEventSlim(false);
            using var started = new System.Threading.ManualResetEventSlim(false);
            var runs = new List<(long From, long To)>();
            var told = new List<string>();
            SeatNotices.BeforeRunForTests = (from, to) =>
            {
                lock (runs) { runs.Add((from, to)); told.AddRange(SeatNotices.LastLinesForTests ?? new List<string>()); }
                started.Set();
                gate.Wait(TimeSpan.FromSeconds(30));
            };
            try
            {
                var seats = Enumerable.Range(0, 9).Select(i => $"xSeat{i}").ToArray();
                foreach (var s in seats) { Bond(s, 100); Seat(new ValidatorSeatRow { Address = s, State = SeatState.Seat, AgedAtHeight = 900, EnteredAtHeight = 1_000 }); }
                P(seats);
                SeatNotices.AfterCommit(2_050);                                              // primed
                Block At(long h) => new() { Height = h, Hash = $"b{h}", PrevHash = $"b{h - 1}", StateRoot = "r", Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Transactions = new List<Transaction>() };

                Bond("xFirst", 2_051);
                Assert.True(await BlockValidatorService.ApplyStateAsync(At(2_051)));       // returns with the runner held
                Assert.True(started.Wait(TimeSpan.FromSeconds(30)));                       // the runner has taken 2,051 alone
                Bond("xSecond", 2_052);
                Assert.True(await BlockValidatorService.ApplyStateAsync(At(2_052)));
                Bond("xThird", 2_053);
                Assert.True(await BlockValidatorService.ApplyStateAsync(At(2_053)));
                lock (runs) Assert.Equal(new[] { (2_051L, 2_051L) }, runs);

                gate.Set();
                await SeatNotices.WhenToldForTests();
                lock (runs) Assert.Equal(new[] { (2_051L, 2_051L), (2_052L, 2_053L) }, runs);   // the two applied meanwhile: one pass
                told.AddRange(SeatNotices.LastLinesForTests);
                foreach (var name in new[] { "xFirst", "xSecond", "xThird" })
                    Assert.Single(told, l => l.Contains($"Bond funded: {name}"));          // each told, once
            }
            finally
            {
                gate.Set();
                SeatNotices.BeforeRunForTests = null;
                await SeatNotices.WhenToldForTests();
                Globals.IsChainSynced = priorSynced;
            }
        }

        /// <summary>
        /// Closing the stores waits for a batch the runner is telling: it reads the stores, and a store disposed under a
        /// running read leaves that read's transaction open, whose finalizer ends the process later.
        /// </summary>
        [Fact]
        public async System.Threading.Tasks.Task ClosingTheStores_WaitsForTheRunnersBatch()
        {
            var priorSynced = Globals.IsChainSynced;
            Globals.IsChainSynced = true;
            using var hold = new System.Threading.ManualResetEventSlim(false);
            using var started = new System.Threading.ManualResetEventSlim(false);
            var runs = new List<(long From, long To)>();
            SeatNotices.BeforeRunForTests = (from, to) =>
            {
                lock (runs) runs.Add((from, to));
                started.Set();
                hold.Wait(TimeSpan.FromSeconds(30));
            };
            try
            {
                var seats = Enumerable.Range(0, 9).Select(i => $"xSeat{i}").ToArray();
                foreach (var s in seats) { Bond(s, 100); Seat(new ValidatorSeatRow { Address = s, State = SeatState.Seat, AgedAtHeight = 900, EnteredAtHeight = 1_000 }); }
                P(seats);
                SeatNotices.AfterCommit(2_050);                                              // primed
                Block At(long h) => new() { Height = h, Hash = $"b{h}", PrevHash = $"b{h - 1}", StateRoot = "r", Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Transactions = new List<Transaction>() };

                Bond("xNewcomer", 2_051);
                Assert.True(await BlockValidatorService.ApplyStateAsync(At(2_051)));
                Assert.True(started.Wait(TimeSpan.FromSeconds(30)));                       // the runner is inside its batch

                var close = System.Threading.Tasks.Task.Run(DbContext.CloseDB);
                Assert.False(close.Wait(TimeSpan.FromMilliseconds(500)));                  // the close waits for the batch
                hold.Set();
                Assert.True(close.Wait(TimeSpan.FromSeconds(30)));
                await SeatNotices.WhenToldForTests();
                Assert.Equal(0, DbBackgroundWork.InsideForTests);
                Assert.Contains(SeatNotices.LastLinesForTests, l => l.Contains("Bond funded: xNewcomer"));   // told from the open stores
                lock (runs) Assert.Equal(new[] { (2_051L, 2_051L) }, runs);
                DbContext.Initialize();                                                      // open again for Dispose
            }
            finally
            {
                hold.Set();
                SeatNotices.BeforeRunForTests = null;
                await SeatNotices.WhenToldForTests();
                Globals.IsChainSynced = priorSynced;
            }
        }

        [Fact]
        public void AnOperatorsAlarm_IsToldWhenItRises_NotWhenItFalls_AndAgainAfterItCleared()
        {
            var seats = Enumerable.Range(0, 9).Select(i => $"xSeat{i}").ToArray();
            foreach (var s in seats) { Bond(s, 100); Seat(new ValidatorSeatRow { Address = s, State = SeatState.Seat, AgedAtHeight = 900, EnteredAtHeight = 1_000 }); }
            P(seats);
            SeatNotices.AfterCommit(2_050);
            Declares(2_010, "xW1", "Acme");
            Declares(2_011, "xW2", "Acme");
            Declares(2_012, "xW3", "Acme");
            foreach (var w in new[] { "xW1", "xW2", "xW3" }) Bond(w, 2_051);
            Assert.Contains(SeatNotices.AfterCommit(2_051), l => l.Contains("operator Acme") && l.Contains("third"));
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Delete("xW3");   // down to a tenth
            Assert.DoesNotContain(SeatNotices.AfterCommit(2_052), l => l.Contains("operator Acme"));
            foreach (var w in new[] { "xW1", "xW2" }) DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Delete(w);
            SeatNotices.AfterCommit(2_053);                                                  // none waiting: cleared
            Bond("xW1", 2_054);
            Assert.Contains(SeatNotices.AfterCommit(2_054), l => l.Contains("operator Acme") && l.Contains("tenth"));
        }

        /// <summary>The first block a node applies once synced is told like any other: only what the node held before is not.</summary>
        [Fact]
        public void TheFirstLiveBlock_IsToldLikeAnyOther()
        {
            var seats = Enumerable.Range(0, 9).Select(i => $"xSeat{i}").ToArray();
            foreach (var s in seats) { Bond(s, 100); Seat(new ValidatorSeatRow { Address = s, State = SeatState.Seat, AgedAtHeight = 900, EnteredAtHeight = 1_000 }); }
            P(seats);
            SeatNotices.PrimeIfNeeded(2_050);                                               // as block application does, before the block
            // The block funds a newcomer, and a heartbeat touches a seat the node held before.
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                .Upsert(new ValidatorBondRow { Address = "xNewcomer", BondedAtHeight = 1, FundedSinceHeight = 2_051, LastModifiedHeight = 2_051 });
            Seat(new ValidatorSeatRow { Address = "xSeat0", State = SeatState.Seat, AgedAtHeight = 900, EnteredAtHeight = 1_000, LastSignOfLifeHeight = 2_051, LastModifiedHeight = 2_051 });
            var lines = SeatNotices.AfterCommit(2_051);
            Assert.Contains(lines, l => l.Contains("Bond funded: xNewcomer"));
            Assert.DoesNotContain(lines, l => l.Contains("xSeat"));                          // held before: not told again
            Assert.Contains(lines, l => l.Contains("ALARM") && l.Contains("tenth"));        // raised by this block
        }

        [Fact]
        public void BeforeP_TheAlarmIsCountedAgainstTheEligibleSet()
        {
            foreach (var a in new[] { "xA", "xB", "xC", "xD" }) Bond(a, 100);
            var alarm = Route(0)["Alarm"]!;
            Assert.False(alarm["PInForce"]!.Value<bool>());
            Assert.Equal(4, alarm["N"]!.Value<int>());
            Assert.Equal(4, alarm["Waiting"]!.Value<int>());
            Assert.Equal("half", alarm["Level"]!.Value<string>());
        }

        /// <summary>The first bonds of a new chain are dated before block 0: they are stake like any other. A date of 0 is not funded.</summary>
        [Theory]
        [InlineData(false, 3, 3, "half")]
        [InlineData(true, 9, 1, "tenth")]
        public void TheAlarmCountsABondDatedBeforeBlockZero(bool seated, int n, int waiting, string level)
        {
            var seats = Enumerable.Range(0, 9).Select(i => $"xSeat{i}").ToArray();
            if (seated)
            {
                foreach (var s in seats) { Bond(s, -13_899); Seat(new ValidatorSeatRow { Address = s, State = SeatState.Seat, AgedAtHeight = -13_899, EnteredAtHeight = 1_000 }); }
                P(seats);
            }
            else foreach (var a in new[] { "xA", "xB" }) Bond(a, -13_899);
            Bond("xNext", -13_899);
            Bond("xUnfunded", 0);
            var alarm = Route(0)["Alarm"]!;
            Assert.Equal(seated, alarm["PInForce"]!.Value<bool>());
            Assert.Equal(n, alarm["N"]!.Value<int>());
            Assert.Equal(waiting, alarm["Waiting"]!.Value<int>());
            Assert.Equal(level, alarm["Level"]!.Value<string>());
            Assert.Contains("xNext", alarm["WaitingAddresses"]!.Select(t => t.Value<string>()));
        }

        /// <summary>
        /// A bond that has exited but is still held (its wait, or a current key listing it) is leaving: the alarm counts it
        /// neither as stake waiting to join nor, before P, in the eligible set.
        /// </summary>
        [Fact]
        public void AnExitedBondStillHeld_IsNotWaitingToJoin()
        {
            var seats = Enumerable.Range(0, 9).Select(i => $"xSeat{i}").ToArray();
            foreach (var s in seats) { Bond(s, 100); Seat(new ValidatorSeatRow { Address = s, State = SeatState.Seat, AgedAtHeight = 900, EnteredAtHeight = 1_000 }); }
            P(seats);
            Bond("xNewcomer", 1_500);
            Bond("xLeaving", 1_200);
            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
            var leaving = bonds.FindById("xLeaving");
            leaving.ExitHeight = 2_040;                                                      // exited ten blocks ago: still in its wait
            bonds.Upsert(leaving);
            Assert.True(ValidatorBond.Holds(leaving, 2_051, DbContext.DB_BtcAttest));

            var alarm = Route(0)["Alarm"]!;
            Assert.Equal(1, alarm["Waiting"]!.Value<int>());
            Assert.Equal(new[] { "xNewcomer" }, alarm["WaitingAddresses"]!.Select(t => t.Value<string>()));
        }

        [Fact]
        public void BeforeP_AnExitedBondStillHeld_IsNotInTheEligibleSet()
        {
            foreach (var a in new[] { "xA", "xB", "xC", "xD" }) Bond(a, 100);
            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
            var leaving = bonds.FindById("xD");
            leaving.ExitHeight = 2_040;
            bonds.Upsert(leaving);
            Assert.True(ValidatorBond.Holds(leaving, 2_051, DbContext.DB_BtcAttest));

            var alarm = Route(0)["Alarm"]!;
            Assert.False(alarm["PInForce"]!.Value<bool>());
            Assert.Equal(3, alarm["N"]!.Value<int>());
            Assert.Equal(3, alarm["Waiting"]!.Value<int>());
            Assert.DoesNotContain("xD", alarm["WaitingAddresses"]!.Select(t => t.Value<string>()));
        }

        [Fact]
        public void TheConsole_PrintsWhatChangesAsBlocksAreCommitted_AndTheAlarmWhenItsLevelMoves()
        {
            var seats = Enumerable.Range(0, 9).Select(i => $"xSeat{i}").ToArray();
            foreach (var s in seats) { Bond(s, 100); Seat(new ValidatorSeatRow { Address = s, State = SeatState.Seat, AgedAtHeight = 900, EnteredAtHeight = 1_000 }); }
            P(seats);
            Assert.Empty(SeatNotices.AfterCommit(2_050));                                   // what the node held at start is taken as seen

            Bond("xNewcomer", 2_051);
            var lines = SeatNotices.AfterCommit(2_051);
            Assert.Contains(lines, l => l.Contains("Bond funded: xNewcomer"));
            Assert.Contains(lines, l => l.Contains("ALARM") && l.Contains("tenth"));         // 1 of 9 reaches a tenth
            Assert.Empty(SeatNotices.AfterCommit(2_052));                                   // nothing new, the level unchanged

            Seat(new ValidatorSeatRow { Address = "xNewcomer", State = SeatState.Queued, AgedAtHeight = 2_040, QueuedAtHeight = 2_100 });
            lines = SeatNotices.AfterCommit(2_100);
            Assert.Contains(lines, l => l.Contains("Seat aged: xNewcomer"));                // recorded late, still told once
            Assert.Contains(lines, l => l.Contains("Seat queued: xNewcomer"));
        }

        [Fact]
        public void TheConsole_NamesTheFirstValidatorsOfANewChain_WhoseBondsAreDatedBeforeBlockZero()
        {
            Assert.Empty(SeatNotices.AfterCommit(2_050));
            Bond("xFirst", -13_899);
            Bond("xUnfunded", 0);
            var lines = SeatNotices.AfterCommit(2_051);
            Assert.Contains("[SEATS] Bond funded: xFirst (from the start of the chain).", lines);
            Seat(new ValidatorSeatRow { Address = "xFirst", State = SeatState.Seat, AgedAtHeight = -13_899, EnteredAtHeight = 2_100 });
            Seat(new ValidatorSeatRow { Address = "xUnfunded", State = SeatState.Out });
            P("xFirst");
            lines = SeatNotices.AfterCommit(2_100);
            Assert.Contains("[SEATS] Seat aged: xFirst (from the start of the chain).", lines);
            Assert.Contains(lines, l => l.Contains("Seat entered P: xFirst"));
            Assert.DoesNotContain(lines, l => l.Contains("xUnfunded"));
            Assert.DoesNotContain(SeatNotices.AfterCommit(2_101), l => l.Contains("xFirst"));  // told once
        }

        /// <summary>
        /// Whether a block is a key step of some bond's exit, answered from heights kept until a bond row is written: the
        /// same answer as reading every bond row (BtcVaultKeys.KeyMayReachAStepAt), without reading them on every block.
        /// </summary>
        [Fact]
        public void TheKeyStepBlocks_AreKeptUntilABondIsWritten_WithTheAnswerOfReadingEveryBond()
        {
            var prior = Globals.UnsweptResponseHeight;
            try
            {
                Globals.UnsweptResponseHeight = 0;
                var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                bonds.Upsert(new ValidatorBondRow { Address = "xLeft", BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = 1_000, LastModifiedHeight = 1_000 });
                var response = 1_000 + VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptResponseBlocks;
                var publish = 1_000 + VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptPublishBlocks;
                foreach (var at in new[] { response - 1, response, response + 1, publish })
                    Assert.Equal(VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyMayReachAStepAt(at), SeatNotices.KeyMayReachAStepAt(at, null));
                Assert.True(SeatNotices.KeyMayReachAStepAt(response, null));

                // Another bond exits: written, so the kept heights are read again.
                bonds.Upsert(new ValidatorBondRow { Address = "xAlsoLeft", BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = 2_000, LastModifiedHeight = 2_000 });
                Assert.True(SeatNotices.KeyMayReachAStepAt(2_000 + VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptResponseBlocks, null));
            }
            finally { Globals.UnsweptResponseHeight = prior; }
        }

        /// <summary>
        /// Bond rows replaced by others written at the same height, with as many rows (a fork's other exit at the same block,
        /// after the state is wiped and restored, or a bond put back): the kept key-step heights are read again, so they are
        /// the replacing rows' and not the replaced ones'.
        /// </summary>
        [Fact]
        public void TheKeyStepBlocks_AreReadAgain_WhenTheBondsAreReplacedAtTheSameHeight()
        {
            var prior = Globals.UnsweptResponseHeight;
            try
            {
                Globals.UnsweptResponseHeight = 0;
                var steps = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptResponseBlocks;
                var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                bonds.Upsert(new ValidatorBondRow { Address = "xLeft", BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = 1_000, LastModifiedHeight = 1_000 });
                bonds.Upsert(new ValidatorBondRow { Address = "xStays", BondedAtHeight = 1, FundedSinceHeight = 1, LastModifiedHeight = 1_000 });
                Assert.True(SeatNotices.KeyMayReachAStepAt(1_000 + steps, null));

                // The state wiped and the other branch's rows in its place: one exit at 999 instead, same height, same count.
                VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.WipeAll(DbContext.DB_BtcAttest);
                bonds.Upsert(new ValidatorBondRow { Address = "xLeft", BondedAtHeight = 1, FundedSinceHeight = 1, LastModifiedHeight = 1_000 });
                bonds.Upsert(new ValidatorBondRow { Address = "xStays", BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = 999, LastModifiedHeight = 1_000 });
                Assert.False(SeatNotices.KeyMayReachAStepAt(1_000 + steps, null));
                Assert.True(SeatNotices.KeyMayReachAStepAt(999 + steps, null));

                // A bond put back as it was before its exit, at the same height: its step is gone.
                ValidatorBond.PutBack(new ValidatorBondRow { Address = "xStays", BondedAtHeight = 1, FundedSinceHeight = 1, LastModifiedHeight = 1_000 }, DbContext.DB_BtcAttest);
                Assert.False(SeatNotices.KeyMayReachAStepAt(999 + steps, null));
            }
            finally { Globals.UnsweptResponseHeight = prior; }
        }
    }
}
