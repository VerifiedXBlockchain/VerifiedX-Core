using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A creation pays the priority fee once, and it counts for fifty blocks. A validator that fails at the last step costs the creation an
    /// attempt of five minutes, so two of them outlasted the fee, and every full validator refused the creation's next start for want of it:
    /// a creation that had paid ended with 16 of 162 failing slowly, all of which the participation floor can spare. A place taken while the
    /// fee counts is kept for the same leader's next start now. The fee counts no longer for that: a leader that pays takes the place.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private const int SlowAttemptSeconds = 302, FeeCountsSeconds = FrostSessionStorage.DkgTicketBlocks * 12;

        private static IEnumerable<KeptDkgPlace> KeptPlaces() => FrostSessionStorage.DkgPlaceHolders().OfType<KeptDkgPlace>();

        private static int PlacesTaken() => FrostSessionStorage.DkgPlaceHolders().Count(s => FrostSessionStorage.DkgIsUnderWay(s, TimeUtil.GetTime()) && string.IsNullOrEmpty(s.RekeyOf));

        /// <summary>Others, who pay nothing, start in every place that is free.</summary>
        private void OthersTakeEveryFreePlace()
        {
            for (var i = 0; PlacesTaken() < FrostSessionStorage.DkgPlaces(rekey: false); i++) UnderWayFrom($"203.0.{i % 200}.5");
        }

        /// <summary>Time goes by for everything that waits here, and others start in the places that come free by it.</summary>
        private void TimePasses(int seconds)
        {
            foreach (var s in FrostSessionStorage.DKGSessions.Values)
            {
                s.StartTimestamp -= seconds;
                s.LastProgressTimestamp -= seconds;
            }
            foreach (var place in KeptPlaces()) place.TakenAt -= seconds;
            OthersTakeEveryFreePlace();
        }

        private async Task Taken(TestServer server, FrostDKGStartRequest start)
        {
            var (status, body) = await TryStart(server, StartedFrom, start);
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.True(PlacesTaken() <= FrostSessionStorage.DkgPlaces(rekey: false), $"{PlacesTaken()} places are taken");
        }

        private async Task RefusedForTheFee(TestServer server, FrostDKGStartRequest start)
        {
            var (status, body) = await TryStart(server, StartedFrom, start);
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.Contains(DkgPriorityFee.Marker, body);
        }

        /// <summary>
        /// The coordinator's own loop, and this validator's own start route in the place of every validator that does not fail: all are full,
        /// the fee is paid once, and as many validators as the floor can spare fail at the last step, one attempt after another. Or, once
        /// the fee counts no more, a few validators more count on the network, and each of them has places for fewer ceremonies. Or each of
        /// the others has no room for a moment in one start of <paramref name="hasNoRoomOnceIn"/>: this validator's place is had more often then.
        /// </summary>
        [Theory]
        [InlineData(40, true, false)]
        [InlineData(162, true, false)]
        [InlineData(162, false, false)] // the owner's own node, not a web wallet's coordinator
        [InlineData(512, true, false)]
        [InlineData(500, true, true)]
        [InlineData(512, true, false, 1_000)]
        [InlineData(512, false, false, 1_000)]
        public async Task ACreationThatPaid_CompletesWithAsManySlowFailingValidatorsAsTheFloorCanSpare(int n, bool webWallet, bool moreCount, int hasNoRoomOnceIn = 0)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var count = n;
            FrostSessionStorage.CeremonyValidatorsForTests = () => count;
            OthersTakeEveryFreePlace();
            var places = FrostSessionStorage.DkgPlaces(rekey: false);
            var needed = FrostDkgAttestation.RequiredParticipants(n, FrostDkgAttestation.PublicParticipationShare);
            var all = Enumerable.Range(0, n).Select(i => new VBTCValidator { ValidatorAddress = $"xK{i:D3}", IPAddress = "127.0.0.1" }).ToList();
            var failing = all.Skip(needed).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            var (now, paidAt, paid) = (0, 0, 0);
            var random = new Random(1);
            void Passes(int seconds)
            {
                now += seconds;
                TimePasses(seconds);
                if (paid == 0 || now - paidAt < FeeCountsSeconds) return;
                room.Paid = 0M;
                while (moreCount && FrostSessionStorage.DkgPlaces(rekey: false) == places) count++;
            }

            FrostMPCService.AttemptRunnerForTests = async (_, _, participants, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                checks.Now += 60_000;
                var (start, sign) = NextStart(webWallet, owner);
                var (status, body) = await TryStart(server, StartedFrom, start);
                Assert.True(PlacesTaken() <= places);
                var attemptTook = status == HttpStatusCode.OK ? SlowAttemptSeconds : 5;
                if (status != HttpStatusCode.OK)
                {
                    Assert.Contains(DkgPriorityFee.Marker, body);
                    foreach (var a in here.Where(a => !failing.Contains(a)))
                    {
                        attempt.Failed[a] = FrostMPCService.PriorityFeeNeededFailure;
                        attempt.Busy.Add(a);
                    }
                }
                else if (hasNoRoomOnceIn > 0 && here.Where(a => !failing.Contains(a) && random.Next(hasNoRoomOnceIn) == 0).ToList() is { Count: > 0 } full)
                {
                    foreach (var a in full) attempt.Failed[a] = "refused the DKG start (HTTP 429)";
                    attempt.Busy.UnionWith(full);
                    attemptTook = 5;
                }
                else if (here.FirstOrDefault(failing.Contains) is { } slow) attempt.Failed[slow] = "did not finish the key ceremony";
                else
                {
                    attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q", ParticipantAddresses = here };
                    return attempt;
                }
                await Abort(server, AbortOf(start, sign));
                OthersTakeEveryFreePlace();                                         // whatever the abort left free
                Passes(attemptTook);
                return attempt;
            };
            FrostMPCService.FrostDkgRun run;
            var priorLibrary = Globals.FrostFFIAvailable;
            try
            {
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                Globals.FrostFFIAvailable = true;
                run = await FrostMPCService.CoordinateDKGCeremony("c", owner.Address, all, 51, participantShortfall: k => k >= needed ? null : $"Only {k} of the {needed} needed",
                    payPriorityFee: () =>
                    {
                        (paid, paidAt, room.Paid) = (paid + 1, now, FrostSessionStorage.DkgPriorityFeePerPlace);
                        return Task.FromResult(true);
                    });
            }
            finally
            {
                FrostMPCService.AttemptRunnerForTests = null;
                Globals.FrostFFIAvailable = priorLibrary;
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }

            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts");
            Assert.Equal((needed, 1, n - needed), (run.Result!.ParticipantAddresses.Count, paid, run.Excluded.Count));
            if (hasNoRoomOnceIn > 0) Assert.True(run.Attempts > 70, $"{run.Attempts} attempts");  // more than a place was kept for
            Assert.True(now - paidAt >= FeeCountsSeconds, "the fee counted to the end");
        }

        public enum Ended { GivenUp, FinishedHere, WentNoFurther }

        /// <summary>However the start that had the place ended here, the leader's next start has it once the fee counts no more; and the one after that.</summary>
        [Theory]
        [InlineData(true, Ended.GivenUp)]
        [InlineData(false, Ended.GivenUp)]
        [InlineData(true, Ended.FinishedHere)]
        [InlineData(true, Ended.WentNoFurther)]
        public async Task APlaceTakenWithAPaidFee_IsTheSameLeadersNextStarts(bool webWallet, Ended ended)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, other) = (Signers[3], FundedKey());
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(webWallet, owner);
            await Taken(server, start);
            room.Paid = 0M;                                                         // it counts no more
            for (var again = 0; again < 3; again++)
            {
                if (ended == Ended.GivenUp) Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
                if (ended == Ended.FinishedHere) FrostSessionStorage.DKGSessions[start.SessionId].IsCompleted = true;
                TimePasses(SlowAttemptSeconds);                                     // past the time a ceremony without progress has its place
                Assert.Single(KeptPlaces());
                checks.Now += 60_000;
                await RefusedForTheFee(server, NextStart(webWallet, other).Start);  // it is nobody else's
                (start, sign) = NextStart(webWallet, owner);
                await Taken(server, start);
            }
            // Its own: a second ceremony beside the one that has it has none.
            await RefusedForTheFee(server, NextStart(webWallet, owner).Start);
        }

        /// <summary>This validator stops and starts again: what it holds in memory is gone.</summary>
        private static void Restart(int stoppedSeconds = 30)
        {
            foreach (var id in FrostSessionStorage.DKGSessions.Keys.ToList()) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            FrostSessionStorage.ForgetDkgStarts();
            Assert.Empty(KeptPlaces());
            FrostServer.RestoreKeyCeremonyStarts(TimeUtil.GetTime() + stoppedSeconds); // by FrostServer.Start, before the first request
        }

        /// <summary>
        /// A validator restarts between two attempts of a creation that paid, and others fill its places. The place is the creation's still, though
        /// the fee counts no more: for its next start, and the one after that. Its leader can give it back, and so it can after a second restart.
        /// No start from before a restart takes it, sent on by a participant: not the one that had it last, nor one before that, nor one that was
        /// refused, before the fee was paid or while another start had the place.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public async Task APlaceKeptForACreationThatPaid_IsItsOwnAfterARestart(bool webWallet, bool duringTheAttempt)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, other) = (Signers[3], FundedKey());
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(webWallet, owner);
            await RefusedForTheFee(server, start);
            await Abort(server, AbortOf(start, sign));
            var earlier = new List<FrostDKGStartRequest> { start };
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            (start, sign) = NextStart(webWallet, owner);
            await Taken(server, start);
            room.Paid = 0M;                                                         // it counts no more
            for (var again = 0; again < 3; again++)
            {
                checks.Now += 60_000;
                earlier.Add(NextStart(webWallet, owner).Start);                     // of another creation of its own
                await RefusedForTheFee(server, earlier.Last());
                if (!duringTheAttempt) Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
                var before = Assert.Single(KeptPlaces());
                Restart();
                var after = Assert.Single(KeptPlaces());
                Assert.Equal((owner.Address, start.SessionId, before.TakenAt, before.Starts, before.PaidAt, before.SourceIp, before.ContentSigner),
                    (after.KeptFor, after.TakenBy, after.TakenAt, after.Starts, after.PaidAt, after.SourceIp, after.ContentSigner));
                Assert.Equal(1, PlacesTaken());                                     // no other start has it by then
                OthersTakeEveryFreePlace();
                checks.Now += 60_000;
                await RefusedForTheFee(server, NextStart(webWallet, other).Start);

                earlier.Add(start);
                foreach (var copied in earlier)
                {
                    checks.Now += 60_000;
                    var (copyStatus, copyBody) = await TryStart(server, ForwardedFrom, copied);
                    Assert.Equal(HttpStatusCode.TooManyRequests, copyStatus);
                    Assert.Contains(FrostSessionStorage.DkgStartUsedReason, copyBody);
                }
                Assert.Equal(start.SessionId, Assert.Single(KeptPlaces()).TakenBy);

                checks.Now += 60_000;
                (start, sign) = NextStart(webWallet, owner);
                await Taken(server, start);
            }
            // The creation has its key elsewhere: what this validator is told then holds after a restart too.
            await Abort(server, Told(start, sign, finished: true));
            Assert.Empty(KeptPlaces());
            Restart();
            Assert.Empty(KeptPlaces());
        }

        /// <summary>One fee keeps one place. A start of the leader's that had another, there being room, does not take the kept one after a restart, sent on by a participant.</summary>
        [Fact]
        public async Task AStartThatHadAnotherPlace_DoesNotTakeTheKeptOneAfterARestart()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var starts = new[] { NextStart(true, owner), NextStart(true, owner) };
            foreach (var (start, _) in starts) await Taken(server, start);
            foreach (var (start, sign) in starts) Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
            Assert.Equal(starts[0].Start.SessionId, Assert.Single(KeptPlaces()).TakenBy);
            Restart();
            OthersTakeEveryFreePlace();
            foreach (var (start, _) in starts)
            {
                checks.Now += 60_000;
                var (status, body) = await TryStart(server, ForwardedFrom, start);
                Assert.Equal(HttpStatusCode.TooManyRequests, status);
                Assert.Contains(FrostSessionStorage.DkgStartUsedReason, body);
            }
            checks.Now += 60_000;
            await Taken(server, NextStart(true, owner).Start);
        }

        /// <summary>
        /// A validator restarts before a creation has paid, so no place is kept yet. Its starts from before, refused for the fee and taken while there
        /// was room, do not take the place that is kept for it later, sent on by a participant.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AStartFromBeforeTheFee_DoesNotTakeThePlaceKeptAfterARestart(bool webWallet)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var (taken, takenSign) = NextStart(webWallet, owner);
            await Taken(server, taken);
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(taken, takenSign))).Status);
            OthersTakeEveryFreePlace();
            checks.Now += 60_000;
            var refused = NextStart(webWallet, owner).Start;
            await RefusedForTheFee(server, refused);
            Assert.Empty(KeptPlaces());
            Restart(0);
            OthersTakeEveryFreePlace();
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            checks.Now += 60_000;
            var (paid, paidSign) = NextStart(webWallet, owner);
            await Taken(server, paid);
            room.Paid = 0M;                                                         // it counts no more
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(paid, paidSign))).Status);
            foreach (var copied in new[] { taken, refused })
            {
                checks.Now += 60_000;
                var (status, body) = await TryStart(server, ForwardedFrom, copied);
                Assert.Equal(HttpStatusCode.TooManyRequests, status);
                Assert.Contains(FrostSessionStorage.DkgStartUsedReason, body);
            }
            checks.Now += 60_000;
            await Taken(server, NextStart(webWallet, owner).Start);
        }

        /// <summary>
        /// A leader with more starts here than one creation makes, and a validator that restarts twice: no copy of any of them has the place, the
        /// oldest, the newest before the first restart and the ones since then alike.
        /// </summary>
        [Fact]
        public async Task OfALeaderWithManyStarts_NoneTakesTheKeptPlace_AfterTwoRestarts()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var copies = new List<FrostDKGStartRequest>();
            async Task Attempt()
            {
                checks.Now += 60_000;
                var (start, sign) = NextStart(true, owner);
                await Taken(server, start);
                Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
                copies.Add(start);
            }
            await Attempt();
            for (var i = 0; i < 2 * FrostMPCService.MaxDelegatedDkgAttempts; i++) Assert.True(FrostSessionStorage.NoteDkgStart($"another-{i}", TimeUtil.GetTime(), owner.Address));
            await Attempt();
            room.Paid = 0M;
            for (var again = 0; again < 2; again++)
            {
                Restart(0);
                OthersTakeEveryFreePlace();
                foreach (var copied in copies)
                {
                    checks.Now += 60_000;
                    var (status, body) = await TryStart(server, ForwardedFrom, copied);
                    Assert.Equal(HttpStatusCode.TooManyRequests, status);
                    Assert.Contains(FrostSessionStorage.DkgStartUsedReason, body);
                }
                await Attempt();
            }
        }

        /// <summary>
        /// With as many places kept as there can be, one of them for a leader with as many starts here as one may have: every one of its starts is
        /// known after two restarts, those taken and those refused, and none is another leader's.
        /// </summary>
        [Fact]
        public void WithEveryPlaceKept_NoStartIsForgotten()
        {
            var now = TimeUtil.GetTime();
            KeptDkgPlaceStore.Save(Enumerable.Range(0, FrostSessionStorage.MAX_DKG_SESSIONS).Select(p => new KeptDkgPlaceStore.Place
            {
                KeptFor = $"xLeader{p / 4}", TakenBy = $"last-{p}", TakenAt = now, Starts = 1, PaidAt = now,          // four of each leader
            }).ToList());
            var taken = Enumerable.Range(0, FrostSessionStorage.MaxSeenDkgStartsPerLeader).Select(i => $"taken-{i}").ToList();
            var refused = Enumerable.Range(0, FrostSessionStorage.MaxDkgStartsAskedForFeePerLeader).Select(i => $"refused-{i}").ToList();
            foreach (var id in taken) Assert.True(FrostSessionStorage.NoteDkgStart(id, now, "xLeader7"));
            foreach (var id in refused) FrostSessionStorage.NoteDkgStartAskedForFee(id, now, "xLeader7", "xCoordinator", 1M);
            for (var again = 0; again < 2; again++)
            {
                Restart(0);
                Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, KeptPlaces().Count());
                Assert.All(taken.Concat(refused), id => Assert.True(FrostSessionStorage.DkgStartWasSeen(id, "xLeader7", now)));
                Assert.All(refused, id => Assert.False(FrostSessionStorage.DkgStartWasSeen(id, "xLeader8", now)));
                Assert.Equal(new[] { "xCoordinator" }, FrostSessionStorage.SignersOfDkgStartAskedForFee(refused[0], "xLeader7"));
                Assert.Equal(FrostSessionStorage.DkgStartsOfLeaderFullReason, FrostSessionStorage.DkgStartRecordRefusal("xLeader7", now));
                Assert.Null(FrostSessionStorage.DkgStartRecordRefusal("xLeader8", now));
            }
        }

        /// <summary>A start is written down for as long as it is known: the ones past their time are gone from the database too, and so are a leader's oldest refused ones past its limit.</summary>
        [Fact]
        public void AStartKnownNoMore_IsWrittenDownNoMore()
        {
            var (now, kept) = (TimeUtil.GetTime(), 2 * StartMaxAge);
            Assert.Empty(UsedDkgStartStore.Load());
            Assert.True(FrostSessionStorage.NoteDkgStart("first", now - kept, "xLeader"));
            Assert.True(FrostSessionStorage.NoteDkgStart("second", now, "xLeader"));                                   // the first is in time to the second still
            Assert.False(FrostSessionStorage.NoteDkgStart("second", now, "xLeader"));
            Assert.Equal(new[] { "first", "second" }, UsedDkgStartStore.Load().Select(s => s.SessionId));
            Assert.True(FrostSessionStorage.NoteDkgStart("third", now + 1, "xLeader"));
            Assert.Equal(new[] { "second", "third" }, UsedDkgStartStore.Load().Select(s => s.SessionId));

            var most = FrostSessionStorage.MaxDkgStartsAskedForFeePerLeader;
            for (var i = 0; i < most + 3; i++) FrostSessionStorage.NoteDkgStartAskedForFee($"refused-{i}", now + 2, "xLeader", "xLeader", 1M);
            FrostSessionStorage.NoteDkgStartAskedForFee($"refused-{most}", now + 2, "xLeader", "xLeader", 1M);
            Assert.Equal(Enumerable.Range(3, most).Select(i => $"refused-{i}"), UsedDkgStartStore.Load().Where(s => s.RefusedSigner != null).Select(s => s.SessionId));

            Restart((int)kept + 1);                                                 // the second is past its time by then, the others are not
            Assert.False(FrostSessionStorage.DkgStartWasSeen("second", "xLeader", now));
            Assert.True(FrostSessionStorage.DkgStartWasSeen("third", "xLeader", now));
            Assert.Equal(most + 1, UsedDkgStartStore.Load().Count);
            Restart((int)kept + 10);
            Assert.Empty(UsedDkgStartStore.Load());
            Assert.False(FrostSessionStorage.DkgStartWasSeen("third", "xLeader", now));

            // Noted by a clock that was five thousand seconds ahead: known for as long as one that names the latest time a start may at the restart, not for that much longer.
            Assert.True(FrostSessionStorage.NoteDkgStart("ahead", now, "xLeader"));
            Restart(-5000);
            Assert.True(FrostSessionStorage.DkgStartWasSeen("ahead", "xLeader", now));
            Assert.True(FrostSessionStorage.NoteDkgStart("fourth", now - 5000 + StartMaxAge + kept + 10, "xLeader"));
            Assert.False(FrostSessionStorage.DkgStartWasSeen("ahead", "xLeader", now));
        }

        /// <summary>
        /// Many starts past their time are deleted together, a few thousand to a transaction: one by one they wrote the store's log full. This
        /// validator stops after the first transaction and starts again: each start in time is known as before, none past its time is.
        /// </summary>
        [Fact]
        public void ManyStartsPastTheirTime_AreDeletedTogether_AndAStopBetweenTakesNoneThatIsInTime()
        {
            var (now, kept) = (TimeUtil.GetTime(), 2 * StartMaxAge);
            var rows = DbContext.DB_vBTC.GetCollection<UsedDkgStartStore.Start>(UsedDkgStartStore.Collection);
            long LogPages() => DbContext.DB_vBTC.GetCollection("$database").FindAll().First()["logFileSize"].AsInt64 / 8192;
            const int Old = 2 * UsedDkgStartStore.DeletedTogether + 500;
            UsedDkgStartStore.Start Row(string id, int leader, long at, string? refused = null) => new() { SessionId = id, Leader = $"xLeader{leader}", At = at, NamesTime = at, RefusedSigner = refused, Holds = 1M };
            rows.InsertBulk(Enumerable.Range(0, Old).Select(i => Row($"old-{i}", i % 9, now)));
            rows.InsertBulk(Enumerable.Range(0, 300).Select(i => Row($"new-{i}", i % 9, now + 100)).Append(Row("refused", 1, now + 100, "xLeader1")));
            var inTime = Enumerable.Range(0, 300).Select(i => $"new-{i}").Append("refused").OrderBy(id => id).ToList();
            var transactions = 0;
            try
            {
                Restart(0);
                Assert.Equal(Old + 300, FrostSessionStorage.SeenDkgStartCount);
                UsedDkgStartStore.AfterDeleteForTests = () => { transactions++; throw new OperationCanceledException("stopped"); };
                Assert.Null(StoreCheckpoint.Try(DbContext.DB_vBTC));
                Assert.Throws<OperationCanceledException>(() => FrostSessionStorage.NoteDkgStart("next", now + kept + 1, "xLeader0"));
                Assert.Equal(Old - UsedDkgStartStore.DeletedTogether + 301, rows.Count());                  // whole transactions, and only of the old
                Assert.Equal(inTime, UsedDkgStartStore.Load().Where(s => s.At > now).Select(s => s.SessionId).OrderBy(id => id));

                UsedDkgStartStore.AfterDeleteForTests = () => transactions++;
                Restart((int)kept + 1);                                                                     // deletes the rest as it reads them
                Assert.Equal(inTime, UsedDkgStartStore.Load().Select(s => s.SessionId).OrderBy(id => id));
                Assert.Equal((300, 3), (FrostSessionStorage.SeenDkgStartCount, transactions));
                Assert.All(inTime.Where(id => id != "refused"), id => Assert.False(FrostSessionStorage.NoteDkgStart(id, now + kept + 1, "xLeader0")));
                Assert.True(FrostSessionStorage.DkgStartWasSeen("refused", "xLeader1", now + kept + 1));
                Assert.False(FrostSessionStorage.DkgStartWasSeen("old-0", "xLeader0", now + kept + 1));
                Assert.Null(StoreCheckpoint.OnDisk(DbContext.DB_vBTC));
                Assert.InRange(LogPages(), 1, Old / 4);
            }
            finally { UsedDkgStartStore.AfterDeleteForTests = null; }
        }

        /// <summary>
        /// What is forgotten at the limit of all leaders' starts is written down no more either: no more rows than starts that are known. The
        /// others are known after a restart as before it, with the times they name, and nothing that their leader signed up to the forgotten ones is
        /// taken after it either. That is of no use, and gone too, once no start of that time is in date.
        /// </summary>
        [Fact]
        public void StartsForgottenAtTheLimitOfAll_AreWrittenDownNoMore()
        {
            var (now, prior) = (TimeUtil.GetTime(), FrostSessionStorage.MaxSeenDkgStarts);
            FrostSessionStorage.MaxSeenDkgStarts = 9;
            try
            {
                for (var i = 0; i < 8; i++) Assert.True(FrostSessionStorage.NoteDkgStart($"often-{i}", now, "xOften", out _, now - 60 + i));
                for (var i = 0; i < 2; i++) Assert.True(FrostSessionStorage.NoteDkgStart($"other-{i}", now, $"xOther{i}", out _, now - 30));
                var known = new[] { "often-4", "often-5", "often-6", "often-7", "other-0", "other-1" };                  // the older half of the one with the most is not
                for (var again = 0; again < 2; again++)
                {
                    Assert.Equal(known, UsedDkgStartStore.Load().Select(s => s.SessionId).OrderBy(id => id));
                    Assert.All(known, id => Assert.True(FrostSessionStorage.DkgStartWasSeen(id)));
                    Assert.Equal((6, now - 53), (FrostSessionStorage.SeenDkgStartCount, UsedDkgStartStore.Load().Single(s => s.SessionId == "often-7").NamesTime));
                    Assert.Equal(FrostSessionStorage.DkgStartsOfLeaderFullReason, FrostSessionStorage.DkgStartRecordRefusal("xOften", now, now - 57));
                    Assert.Null(FrostSessionStorage.DkgStartRecordRefusal("xOften", now, now - 56));
                    Assert.All(Enumerable.Range(0, 9), i => Assert.Null(FrostSessionStorage.DkgStartRecordRefusal($"xOther{i}", now, now - 60)));
                    Restart(0);
                }
                // At the limit after the restart too: what goes by then goes by the times that were written down.
                for (var i = 2; i < 6; i++) Assert.True(FrostSessionStorage.NoteDkgStart($"other-{i}", now, $"xOther{i}", out _, now));
                Assert.False(FrostSessionStorage.DkgStartWasSeen("often-5"));
                Assert.Equal(FrostSessionStorage.DkgStartsOfLeaderFullReason, FrostSessionStorage.DkgStartRecordRefusal("xOften", now, now - 55));
                Assert.Null(FrostSessionStorage.DkgStartRecordRefusal("xOften", now, now - 54));
                Assert.Equal(FrostSessionStorage.SeenDkgStartCount, UsedDkgStartStore.Load().Count);
                Assert.Equal(now - 55, Assert.Single(UsedDkgStartStore.LoadForgotten(0)).UpTo);
                Restart((int)(2 * StartMaxAge) - 60);
                Assert.NotNull(FrostSessionStorage.DkgStartRecordRefusal("xOften", now, now - 55));
                Restart((int)(2 * StartMaxAge) + 60);
                Assert.Empty(UsedDkgStartStore.LoadForgotten(0));
                Assert.Null(FrostSessionStorage.DkgStartRecordRefusal("xOften", now, now - 55));
            }
            finally { FrostSessionStorage.MaxSeenDkgStarts = prior; }
        }

        /// <summary>
        /// The start that took a paid place is forgotten at the limit of all leaders' starts, and the validator restarts, twice. A copy of it, in date
        /// still and sent on by a participant, does not take the place that is kept: its leader's next start does.
        /// </summary>
        [Fact]
        public async Task AStartForgottenAtTheLimitOfAll_DoesNotTakeTheKeptPlace_AfterARestart()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var prior = FrostSessionStorage.MaxSeenDkgStarts;
            FrostSessionStorage.MaxSeenDkgStarts = 5;
            try
            {
                FrostDKGStartRequest At(int secondsAgo)
                {
                    var start = UnsignedStart(FrostDkgLeaderAuth.NewSessionId(owner.Address), FrostDkgAttestation.NewContractUid(owner.Address), owner, timestamp: TimeUtil.GetTime() - secondsAgo);
                    start.Network = VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName;
                    start.BodySignature = SignedBy(owner, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                    return start;
                }
                OthersTakeEveryFreePlace();
                var took = At(60);
                await Taken(server, took);
                room.Paid = 0M;                                                     // it counts no more
                for (var i = 0; i < 5; i++) Assert.True(FrostSessionStorage.NoteDkgStart("others" + i, TimeUtil.GetTime() + 1, "xOther" + i));
                Assert.False(FrostSessionStorage.DkgStartWasSeen(took.SessionId, owner.Address));
                for (var again = 0; again < 2; again++)
                {
                    Restart(0);
                    OthersTakeEveryFreePlace();
                    checks.Now += 60_000;
                    var (status, body) = await TryStart(server, ForwardedFrom, took);
                    Assert.Equal(HttpStatusCode.TooManyRequests, status);
                    Assert.Contains(FrostSessionStorage.DkgStartsOfLeaderFullReason, body);
                    Assert.Equal(took.SessionId, Assert.Single(KeptPlaces()).TakenBy);
                }
                checks.Now += 60_000;
                await Taken(server, At(0));
            }
            finally { FrostSessionStorage.MaxSeenDkgStarts = prior; }
        }

        /// <summary>
        /// A start that names a time ahead of this validator's clock is in date for longer, and is known for as long: also after a restart, and
        /// where a copy of it that named an earlier time was taken first. It is in one row all along.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AStartThatNamesALaterTime_IsUsedForAsLong_AfterARestart(bool aCopyCameFirst)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var (start, coordinator) = PlainIdStart(owner);
            var (now, signedAt) = (TimeUtil.GetTime(), start.Timestamp - 40);
            (start.Timestamp, start.OwnerTimestamp, start.LeaderSignature) = (now + 200, signedAt, SignedBy(owner, $"{start.SessionId}.{owner.Address}.{signedAt}"));
            start.BodySignature = coordinator.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            if (aCopyCameFirst) await Taken(server, UnsignedStart(start.SessionId, FrostDkgAttestation.NewContractUid(owner.Address), owner, start.LeaderSignature, signedAt));
            await Taken(server, start);
            Assert.Equal((start.SessionId, now + 200, now + 200), UsedDkgStartStore.Load().Select(s => (s.SessionId, s.At, s.NamesTime)).Single());
            Restart(0);
            Assert.False(FrostSessionStorage.NoteDkgStart(start.SessionId, now + 200 + 2 * StartMaxAge, owner.Address));
            Assert.True(FrostSessionStorage.NoteDkgStart(start.SessionId, now + 201 + 2 * StartMaxAge, owner.Address));
        }

        /// <summary>
        /// The starts of two coordinators refused under one id, and one that was ended before it was known here: all are used after a restart, for
        /// their leader alone, and what makes room first is still the one that was not known here. No start is ended under an id the database does not keep.
        /// </summary>
        [Fact]
        public async Task RefusedAndEndedStarts_AreKnownAsBefore_AfterARestart()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var now = TimeUtil.GetTime();
            FrostSessionStorage.NoteDkgStartAskedForFee("refused", now - 1, owner.Address, "xFormer", 1M);
            FrostSessionStorage.NoteDkgStartAskedForFee("refused", now - 1, owner.Address, "xCoordinator", 1M);
            var (ended, sign) = NextStart(false, owner);
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, EndOf(ended, sign, 0))).Status);
            var spaced = NextStart(false, owner).Start;
            spaced.SessionId = "abc ";
            checks.Now += 60_000;
            Assert.Equal(HttpStatusCode.NotFound, (await Abort(server, EndOf(spaced, sign, 0))).Status);
            Assert.Equal(3, UsedDkgStartStore.Load().Count);

            Restart(0);
            Assert.Equal(new[] { "xCoordinator", "xFormer" }, FrostSessionStorage.SignersOfDkgStartAskedForFee("refused", owner.Address).OrderBy(s => s));
            Assert.All(new[] { "refused", ended.SessionId }, id => Assert.True(FrostSessionStorage.DkgStartWasSeen(id, owner.Address)));
            Assert.False(FrostSessionStorage.DkgStartWasSeen("refused", "xOther"));
            checks.Now += 60_000;
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, ForwardedFrom, ended)).Body);
            for (var i = 3; i < FrostSessionStorage.MaxDkgStartsAskedForFeePerLeader + 1; i++)
                FrostSessionStorage.NoteDkgStartAskedForFee($"later-{i}", TimeUtil.GetTime(), owner.Address, "xCoordinator", 1M);
            Assert.False(FrostSessionStorage.DkgStartWasSeen(ended.SessionId, owner.Address));
            Assert.Equal(2, FrostSessionStorage.SignersOfDkgStartAskedForFee("refused", owner.Address).Count);
            Assert.Equal(FrostSessionStorage.MaxDkgStartsAskedForFeePerLeader, UsedDkgStartStore.Load().Count);
        }

        /// <summary>
        /// A start is answered once it is on disk that it is used, one that is taken, one that is refused and one that is given up: what the disk
        /// held when the answer came is enough to know it after a restart.
        /// </summary>
        [Theory]
        [InlineData("taken")]
        [InlineData("refused")]
        [InlineData("given up")]
        public async Task AStart_IsAnsweredOnceItIsOnDiskThatItIsUsed(string way)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = way == "refused" ? new FewPlaces(owner.Address) { Paid = 0M } : null;
            if (way == "refused") OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(false, owner);
            var prior = VerifiedXCore.Data.StoreCheckpoint.DurableWait;
            VerifiedXCore.Data.StoreCheckpoint.DurableWait = TimeSpan.FromSeconds(60);
            Action? held = NodeShutdownTests.HoldTheLogWriter(VerifiedXCore.Data.DbContext.DB_vBTC);
            void Release() { held?.Invoke(); held = null; }
            try
            {
                var asked = Task.Run(async () => way == "given up" ? (await Abort(server, EndOf(start, sign, 0))).Status : (await TryStart(server, StartedFrom, start)).Status);
                Assert.True(SpinWait.SpinUntil(() => UsedDkgStartStore.Load().Count == 1, 30_000));
                await Task.WhenAny(asked, Task.Delay(1_000));
                Assert.False(asked.IsCompleted);
                Release();
                Assert.Equal(way == "refused" ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK, await asked);
            }
            finally { Release(); VerifiedXCore.Data.StoreCheckpoint.DurableWait = prior; }
            Assert.Equal(start.SessionId, NodeShutdownTests.FromFiles(NodeShutdownTests.CopyOfTheFiles(), VerifiedXCore.Data.DbContext.RSRV_DB_VBTC,
                db => db.GetCollection(UsedDkgStartStore.Collection).FindAll().Single()["SessionId"].AsString));
        }

        /// <summary>
        /// The database trims text and keeps an empty one as none. A start under an id that is not the same there is refused, whether or not a place is
        /// free, and leaves nothing to restore. The ids coordinators make are taken as before.
        /// </summary>
        [Theory]
        [InlineData(" ")]
        [InlineData("\u00a0")]
        [InlineData("\n")]
        [InlineData("abc ")]
        [InlineData(" abc")]
        [InlineData("ab\0c")]
        [InlineData("ab\u00e9")]
        public async Task AStartUnderAnIdTheDatabaseDoesNotKeep_IsRefused(string id)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            FrostDKGStartRequest StartUnder(string sessionId)
            {
                var start = NextStart(false, owner).Start;
                start.SessionId = sessionId;
                start.LeaderSignature = SignedBy(owner, $"{start.SessionId}.{start.LeaderAddress}.{start.Timestamp}");
                start.BodySignature = SignedBy(owner, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                return start;
            }
            async Task IsRefused()
            {
                var (status, body) = await TryStart(server, StartedFrom, StartUnder(id));
                Assert.Equal(HttpStatusCode.BadRequest, status);
                Assert.Contains("Invalid SessionId", body);
                Assert.Empty(UsedDkgStartStore.Load());
            }
            await IsRefused();
            OthersTakeEveryFreePlace();
            await IsRefused();
            FrostSessionStorage.DKGSessions.Clear();
            await Taken(server, StartUnder(Guid.NewGuid().ToString()));
            checks.Now += 60_000;
            FrostSessionStorage.DKGSessions.Clear();
            await Taken(server, StartUnder(FrostDkgLeaderAuth.NewSessionId(owner.Address)));
        }

        /// <summary>
        /// The key store trims a contract id and does not tell large letters from small ones, and the rules for who leads a ceremony under an id do. A start
        /// under another spelling of an owner's id is refused, so its key is never filed under that id, whoever leads it; so is one under no id.
        /// The owner's own start under it, and a re-key's under the id of its new key, are taken as before.
        /// </summary>
        [Theory]
        [InlineData("a space behind")]
        [InlineData("a space before")]
        [InlineData("a line break behind")]
        [InlineData("a space that does not break")]
        [InlineData("one large letter")]
        [InlineData("large letters")]
        [InlineData("another alphabet")]
        [InlineData("empty")]
        [InlineData("none")]
        [InlineData("a space alone")]
        public async Task AStartUnderAnotherSpellingOfAnOwnersId_IsRefused(string spelling)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, other) = (Signers[3], Signers[2]);
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            string uid;
            do uid = FrostDkgAttestation.NewContractUid(owner.Address); while (!uid.Any(char.IsLetter));
            var letter = uid.First(char.IsLetter);
            var at = uid.IndexOf(letter);
            var spelled = spelling switch
            {
                "a space behind" => uid + " ",
                "a space before" => " " + uid,
                "a line break behind" => uid + "\n",
                "a space that does not break" => uid + "\u00a0",
                "one large letter" => uid[..at] + char.ToUpperInvariant(letter) + uid[(at + 1)..],
                "large letters" => uid.ToUpperInvariant(),
                "another alphabet" => uid + "\u0660",
                "empty" => "",
                "a space alone" => " ",
                _ => null,
            };
            foreach (var leader in new[] { other, owner })
            {
                var (status, body) = await TryStart(server, StartedFrom, NetworkStart(spelled!, leader));
                Assert.True(status == HttpStatusCode.BadRequest, $"{(int)status} {body}");
                Assert.Contains("Invalid SmartContractUID", body);
            }
            Assert.Empty(FrostSessionStorage.DKGSessions);
            await Taken(server, NetworkStart(uid, owner));
            Assert.True(FrostSessionStorage.IsDkgContractUid(FrostDkgAttestation.NewContractUid()));
        }

        /// <summary>
        /// No id that a start is taken under is an owner's id to the key store, but that id itself: not with one character more anywhere, a hyphen and an
        /// apostrophe among them, nor with another in the place of one. Compared as the store of a node does it (en-US, set by Program.Main).
        /// </summary>
        [Fact]
        public void NoOtherIdThatAStartIsTakenUnder_IsAnOwnersIdToTheKeyStore()
        {
            var asANodeDoes = new LiteDB.Collation(1033, System.Globalization.CompareOptions.IgnoreCase);
            var owner = Signers[3].Address;
            var taken = 0;
            foreach (var id in new[] { FrostDkgAttestation.NewContractUid(), FrostDkgAttestation.NewContractUid(owner), FrostDkgAttestation.NewContractUid() + "123456" })   // the last as a re-key's
                for (var at = 0; at <= id.Length; at++)
                    for (var c = (char)1; c < 128; c++)
                        foreach (var other in new[] { id.Insert(at, c.ToString()), at < id.Length ? id[..at] + c + id[(at + 1)..] : id })
                        {
                            if (other == id || !FrostSessionStorage.IsDkgContractUid(other)) continue;
                            taken++;
                            Assert.True(asANodeDoes.Compare(id, other) != 0, $"{other} is taken for {id}");
                        }
            Assert.True(taken > 20_000, $"{taken} were looked at");

            // Through the store itself: a share filed first under the id with a mark in it leaves the owner's id free, and each is found under its own.
            var (uid, validator) = (FrostDkgAttestation.NewContractUid(owner), Signers[0].Address);
            FrostValidatorKeyStore Share(string under, string group) => new() { SmartContractUID = under, ValidatorAddress = validator, KeyPackage = "key of " + group, GroupPublicKey = group, PubkeyPackage = "{}", ParticipantOrderJson = "[]" };
            var ids = new[] { uid.Insert(7, "-"), uid + "-", uid.Insert(7, "'"), uid + "'", uid.Insert(33, ":"), uid };
            for (var i = 0; i < ids.Length; i++) Assert.True(FrostValidatorKeyStore.SaveKeyPackage(Share(ids[i], "group-" + i)), ids[i]);
            for (var i = 0; i < ids.Length; i++) Assert.Equal("group-" + i, FrostValidatorKeyStore.GetKeyPackage(ids[i], validator)?.GroupPublicKey);
            Assert.False(FrostValidatorKeyStore.SaveKeyPackage(Share(uid.ToUpperInvariant(), "group-large")));   // as a store that takes two for one answers
        }

        /// <summary>
        /// Rows this validator cannot use, a start and a kept place without an id, starts without a leader: a restart comes to its end, what else is
        /// written down is known, and an owner's start is taken after it. Nor does what cannot be read at all keep the server from starting.
        /// </summary>
        [Fact]
        public async Task ARowThatCannotBeUsed_KeepsNothingFromBeingRestored()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var now = TimeUtil.GetTime();
            Assert.NotEqual(0, UsedDkgStartStore.Add(new() { SessionId = " ", Leader = "xLeader", At = now }));
            Assert.NotEqual(0, UsedDkgStartStore.Add(new() { SessionId = "", Leader = "xLeader", At = now, RefusedSigner = "xLeader" }));
            Assert.NotEqual(0, UsedDkgStartStore.Add(new() { SessionId = "refused-of-no-leader", Leader = "", At = now, RefusedSigner = "xLeader" }));
            Assert.True(FrostSessionStorage.NoteDkgStart("of-no-leader", now));
            Assert.True(FrostSessionStorage.NoteDkgStart("of-a-leader", now, "xLeader"));
            KeptDkgPlaceStore.Save(new() { new() { KeptFor = "xLeader", TakenBy = " ", TakenAt = now }, new() { KeptFor = "xOther", TakenBy = "last", TakenAt = now } });

            FrostSessionStorage.ForgetDkgStarts();
            FrostSessionStorage.RestoreDkgStarts(now);                              // neither throws
            FrostSessionStorage.RestoreKeptDkgPlaces(now);
            Assert.True(FrostSessionStorage.DkgStartWasSeen("of-no-leader"));
            Assert.True(FrostSessionStorage.DkgStartWasSeen("of-a-leader", "xLeader"));
            Assert.Equal(new[] { "refused-of-no-leader", "of-no-leader", "of-a-leader" }, UsedDkgStartStore.Load().Select(s => s.SessionId));
            Assert.Equal("xOther", Assert.Single(KeptPlaces()).KeptFor);
            await Taken(server, NextStart(false, owner).Start);

            KeptDkgPlaceStore.Save(new() { null! });
            Restart(0);                                                             // as FrostServer.Start does it
            Assert.True(FrostSessionStorage.DkgStartWasSeen("of-a-leader", "xLeader"));
            Assert.Empty(KeptPlaces());
        }

        private const long StartMaxAge = FrostSessionStorage.DKG_START_MAX_AGE_SECONDS;

        /// <summary>
        /// A start refused for the fee is used for its own leader alone, after a restart too: its id, without a leader's tag, may be the one of
        /// another leader's start, which that leader still has to make.
        /// </summary>
        [Fact]
        public async Task AfterARestart_ARefusedStartIsUsedForItsOwnLeaderAlone()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (payer, honest) = (Signers[3], FundedKey());
            using var room = new FewPlaces(payer.Address);
            OthersTakeEveryFreePlace();
            await Taken(server, NextStart(false, payer).Start);
            room.Paid = 0M;
            FrostDKGStartRequest StartUnder(string id, V by)
            {
                var start = NextStart(false, by).Start;
                start.SessionId = id;
                start.LeaderSignature = SignedBy(by, $"{start.SessionId}.{start.LeaderAddress}.{start.Timestamp}");
                start.BodySignature = SignedBy(by, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                return start;
            }
            var id = Guid.NewGuid().ToString();
            var (theirs, underTheirId) = (StartUnder(id, honest), StartUnder(id, payer));
            checks.Now += 60_000;
            await RefusedForTheFee(server, underTheirId);
            Restart(0);
            checks.Now += 60_000;
            var (status, body) = await TryStart(server, ForwardedFrom, underTheirId);
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, body);
            checks.Now += 60_000;
            await Taken(server, theirs);
        }

        /// <summary>A place is not kept longer for a restart: not past its ten minutes, nor where another leader that paid has it by then; nor without end, where the clock was set back.</summary>
        [Fact]
        public async Task APlaceKeptNoMore_IsNotKeptAfterARestart()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, payer) = (Signers[3], Signers[2]);
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            Restart(FrostSessionStorage.DKG_PLACE_KEPT_SECONDS - 5);
            Assert.Single(KeptPlaces());
            Restart(FrostSessionStorage.DKG_PLACE_KEPT_SECONDS + 5);
            Assert.Empty(KeptPlaces());
            Restart(-FrostSessionStorage.DKG_PLACE_KEPT_SECONDS - 5);
            Assert.Empty(KeptPlaces());

            Restart();
            Assert.Equal(owner.Address, Assert.Single(KeptPlaces()).KeptFor);
            OthersTakeEveryFreePlace();
            // Every other place is one that somebody runs a ceremony in who paid as well.
            FrostSessionStorage.TicketFeesForTests = leader => leader == owner.Address ? 0M : 2M;
            await Taken(server, NextStart(true, payer).Start);
            var kept = KeptPlaces().Select(p => p.KeptFor).ToList();
            Restart();
            Assert.Equal(kept, KeptPlaces().Select(p => p.KeptFor));
            Assert.DoesNotContain(owner.Address, kept);
        }

        /// <summary>One fee keeps one place: a leader that ran two ceremonies while it counted, there being room, has a place for one of them later.</summary>
        [Fact]
        public async Task OneFee_KeepsOnePlace()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var starts = new[] { NextStart(true, owner), NextStart(true, owner) };
            foreach (var (start, _) in starts) await Taken(server, start);
            foreach (var (start, sign) in starts) Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
            Assert.Single(KeptPlaces());
            // Nor do more starts with the same fee, one after another.
            for (var i = 0; i < 3; i++)
            {
                var (start, sign) = NextStart(true, owner);
                await Taken(server, start);
                await Abort(server, AbortOf(start, sign));
                Assert.Single(KeptPlaces());
            }
            room.Paid = 0M;
            OthersTakeEveryFreePlace();
            await Taken(server, NextStart(true, owner).Start);
            await RefusedForTheFee(server, NextStart(true, owner).Start);
        }

        /// <summary>It is kept for the time a failing attempt may take, and for as many starts as a ceremony has attempts; a fee paid again keeps it anew.</summary>
        [Fact]
        public async Task AKeptPlace_ComesFreeAfterItsTime_AndAfterItsStarts()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            async Task HasAPlaceKept()
            {
                room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
                var (start, sign) = NextStart(true, owner);
                await Taken(server, start);
                await Abort(server, AbortOf(start, sign));
                OthersTakeEveryFreePlace();
                room.Paid = 0M;
                checks.Now += 60_000;
            }
            await HasAPlaceKept();
            TimePasses(FrostSessionStorage.DKG_PLACE_KEPT_SECONDS - 5);
            var (inTime, signInTime) = NextStart(true, owner);
            await Taken(server, inTime);
            await Abort(server, AbortOf(inTime, signInTime));

            await HasAPlaceKept();
            TimePasses(FrostSessionStorage.DKG_PLACE_KEPT_SECONDS + 1);
            await RefusedForTheFee(server, NextStart(true, owner).Start);

            await HasAPlaceKept();
            Assert.Single(KeptPlaces()).Starts = FrostMPCService.MaxCreationAttempts(512) - 1; // as many validators as FewPlaces says there are
            var (last, signLast) = NextStart(true, owner);
            await Taken(server, last);
            await Abort(server, AbortOf(last, signLast));
            OthersTakeEveryFreePlace();
            await RefusedForTheFee(server, NextStart(true, owner).Start);
        }

        /// <summary>
        /// The fee counts no longer than before: a leader whose fee counts now takes a place kept for one whose does not, and nothing is kept
        /// for that one then. Those that nothing was paid for go first, whatever their leaders hold.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ALeaderWhoseFeeCountsNow_TakesAKeptPlace_AfterThoseNothingWasPaidFor(bool whileItRuns)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, payer, next) = (FundedKey(100M), FundedKey(5_000M), FundedKey(5_000M));
            var paid = new Dictionary<string, decimal> { [owner.Address] = FrostSessionStorage.DkgPriorityFeePerPlace };
            using var room = new FewPlaces(owner.Address);
            FrostSessionStorage.TicketFeesForTests = a => paid.TryGetValue(a, out var fee) ? fee : 0M;
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            paid.Clear();
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
            OthersTakeEveryFreePlace();
            foreach (var s in FrostSessionStorage.DKGSessions.Values.Where(s => s.SessionId != start.SessionId)) s.LeaderAddress = FundedKey(1_000_000M).Address;

            // Others that paid nothing have the other places: one of theirs goes, not the owner's, whether it waits or runs.
            paid[payer.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, payer).Start);
            Assert.Equal(2, KeptPlaces().Count());
            (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            paid[next.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, next).Start);
            Assert.False(FrostSessionStorage.DKGSessions[start.SessionId].IsAborted);
            if (!whileItRuns) Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);

            // None of those left (all others have their shares by now): the owner's goes to the one that pays.
            foreach (var s in FrostSessionStorage.DKGSessions.Values.Where(s => s.SessionId != start.SessionId)) s.Stage = FrostSessionStorage.DkgStage.SharesIn;
            var last = FundedKey();
            paid[last.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, last).Start);
            await RefusedForTheFee(server, NextStart(true, owner).Start);
            Assert.DoesNotContain(KeptPlaces(), p => p.KeptFor == owner.Address && !p.IsAborted);
            Assert.True(PlacesTaken() <= FrostSessionStorage.DkgPlaces(rekey: false), $"{PlacesTaken()} places are taken");
        }

        /// <summary>
        /// Of two places whose fees count no more, the one paid for longest ago goes to the one that pays now, though its leader holds more:
        /// what a leader holds is not spent, and kept another's paid creation out of its place for free.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task OfTwoPlacesPaidForBefore_TheOlderOneGivesWay(bool olderRuns, bool newerRuns)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (rich, owner, payer) = (FundedKey(1_000_000M), FundedKey(100M), FundedKey());
            var paid = new Dictionary<string, decimal>();
            using var room = new FewPlaces(owner.Address);
            FrostSessionStorage.TicketFeesForTests = a => paid.TryGetValue(a, out var fee) ? fee : 0M;
            OthersTakeEveryFreePlace();
            foreach (var s in FrostSessionStorage.DKGSessions.Values) s.Stage = FrostSessionStorage.DkgStage.SharesIn;
            foreach (var s in FrostSessionStorage.DKGSessions.Values.Take(2)) FrostSessionStorage.DKGSessions.TryRemove(s.SessionId, out _);
            foreach (var leader in new[] { rich, owner })
            {
                paid[leader.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
                var (start, sign) = NextStart(true, leader);
                await Taken(server, start);
                paid.Clear();
                if (!(leader == rich ? olderRuns : newerRuns)) await Abort(server, AbortOf(start, sign));
                foreach (var place in KeptPlaces()) (place.TakenAt, place.PaidAt) = (place.TakenAt - 60, place.PaidAt - 60);
            }

            paid[payer.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, payer).Start);
            Assert.Equal(new[] { owner.Address, payer.Address }.OrderBy(a => a), KeptPlaces().Where(p => !p.IsAborted).Select(p => p.KeptFor).OrderBy(a => a));
        }

        /// <summary>
        /// A leader refused where the one place that can be won is kept for another's creation, whose fee counts no more, is told the priority fee,
        /// and wins the place with it, though the other holds more. While the other's fee counts it is told a step more than that, which wins the place
        /// as well, whether the other's ceremony runs or its next start is still to come: what it paid is not named lower between two attempts.
        /// </summary>
        [Theory]
        [InlineData(false, false, 1.00)]
        [InlineData(true, true, 3.01)]
        [InlineData(true, false, 3.01)]
        public async Task TheFeeNamedForAKeptPlace_WinsIt(bool counts, bool runs, double named)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, payer) = (FundedKey(1_000_000M), FundedKey());
            var paid = new Dictionary<string, decimal> { [owner.Address] = 3 * FrostSessionStorage.DkgPriorityFeePerPlace };
            using var room = new FewPlaces(owner.Address);
            FrostSessionStorage.TicketFeesForTests = a => paid.TryGetValue(a, out var fee) ? fee : 0M;
            OthersTakeEveryFreePlace();
            foreach (var s in FrostSessionStorage.DKGSessions.Values) s.Stage = FrostSessionStorage.DkgStage.SharesIn;
            FrostSessionStorage.DKGSessions.TryRemove(FrostSessionStorage.DKGSessions.Values.First().SessionId, out _);
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            if (!counts) paid.Clear();
            if (!runs) await Abort(server, AbortOf(start, sign));

            var (status, body) = await TryStart(server, StartedFrom, NextStart(true, payer).Start);
            Assert.Equal((HttpStatusCode.TooManyRequests, (decimal?)named), (status, FrostMPCService.FeeThatWinsIn(body)));
            if (counts)
            {
                paid[payer.Address] = paid[owner.Address];
                Assert.Equal(HttpStatusCode.TooManyRequests, (await TryStart(server, StartedFrom, NextStart(true, payer).Start)).Status);
            }
            paid[payer.Address] = (decimal)named;
            await Taken(server, NextStart(true, payer).Start);
            if (runs) return;
            var (outbid, said) = await TryStart(server, StartedFrom, NextStart(true, owner).Start);
            Assert.True(outbid == HttpStatusCode.TooManyRequests, $"its leader's next start took the place back: {outbid} {said}");
        }

        /// <summary>
        /// Of two places that a leader paid for, one of them waiting for its next start, the waiting one can be had for the priority fee once what still
        /// counts is enough for one place only. The ceremony in the other goes on.
        /// </summary>
        [Fact]
        public async Task AWaitingPlace_RanksAsOneOfAllThatItsLeaderHas()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, payer) = (FundedKey(1_000_000M), FundedKey());
            var paid = new Dictionary<string, decimal> { [owner.Address] = 2 * FrostSessionStorage.DkgPriorityFeePerPlace };
            using var room = new FewPlaces(owner.Address);
            FrostSessionStorage.TicketFeesForTests = a => paid.TryGetValue(a, out var fee) ? fee : 0M;
            var ((ended, sign), (goesOn, _)) = (NextStart(true, owner), NextStart(true, owner));
            await Taken(server, ended);
            await Taken(server, goesOn);
            Assert.Equal(2, KeptPlaces().Count(p => !p.IsAborted));
            OthersTakeEveryFreePlace();
            foreach (var s in FrostSessionStorage.DKGSessions.Values.Where(s => s.LeaderAddress != owner.Address)) s.Stage = FrostSessionStorage.DkgStage.SharesIn;
            await Abort(server, AbortOf(ended, sign));

            (paid[owner.Address], paid[payer.Address]) = (FrostSessionStorage.DkgPriorityFeePerPlace, 0M);
            var (status, body) = await TryStart(server, StartedFrom, NextStart(true, payer).Start);
            Assert.Equal((HttpStatusCode.TooManyRequests, (decimal?)FrostSessionStorage.DkgPriorityFeePerPlace), (status, FrostMPCService.FeeThatWinsIn(body)));
            paid[payer.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, payer).Start);
            Assert.Contains(FrostSessionStorage.DKGSessions.Values, s => s.SessionId == goesOn.SessionId && !s.IsAborted);
        }

        /// <summary>
        /// Among leaders whose fees count now, all as much for each place, the one that holds least gives way to one that holds more, as before:
        /// which of them paid first says nothing there.
        /// </summary>
        [Fact]
        public async Task AmongThoseWhoseFeesCountNow_TheOneThatHoldsLeastGivesWay()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (rich, poor, between) = (FundedKey(1_000_000M), FundedKey(100M), FundedKey(5_000M));
            using var room = new FewPlaces(rich.Address);
            FrostSessionStorage.TicketFeesForTests = _ => FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, NextStart(true, rich).Start);
            foreach (var place in KeptPlaces()) place.PaidAt -= 60;
            await Taken(server, NextStart(true, poor).Start);
            OthersTakeEveryFreePlace();
            foreach (var s in FrostSessionStorage.DKGSessions.Values.Where(s => s.LeaderAddress != rich.Address && s.LeaderAddress != poor.Address)) s.Stage = FrostSessionStorage.DkgStage.SharesIn;
            await Taken(server, NextStart(true, between).Start);
            Assert.Equal(new[] { rich.Address, between.Address }.OrderBy(a => a), KeptPlaces().Where(p => !p.IsAborted).Select(p => p.KeptFor).OrderBy(a => a));
        }

        /// <summary>A place is kept for a creation its leader signed in full: nobody else can start in it, nor is it a re-key's.</summary>
        [Fact]
        public async Task AKeptPlace_IsForItsLeadersOwnCreation()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            var now = TimeUtil.GetTime();
            Assert.Null(FrostSessionStorage.KeptPlaceFor(owner.Address, true, null, now)); // its start has it
            await Abort(server, AbortOf(start, sign));
            Assert.NotNull(FrostSessionStorage.KeptPlaceFor(owner.Address, true, null, now));
            Assert.Null(FrostSessionStorage.KeptPlaceFor(owner.Address, false, null, now));
            Assert.Null(FrostSessionStorage.KeptPlaceFor(owner.Address, true, "vault", now));
            Assert.Null(FrostSessionStorage.KeptPlaceFor(Holder.Address, true, null, now));
            Assert.Null(FrostSessionStorage.KeptPlaceFor(null, true, null, now));
            Assert.All(KeptPlaces(), p => Assert.Null(p.LeaderAddress)); // it counts for no leader
        }

        /// <summary>A start's give-up message, or that the creation has its key: what the leader signs differs for each, and the latter for each validator.</summary>
        private static string Told(FrostDKGStartRequest start, Func<string, string> sign, bool finished, bool? signedAs = null, string? at = null)
        {
            var t = TimeUtil.GetTime();
            return JsonConvert.SerializeObject(new FrostDKGAbortRequest
            {
                SessionId = start.SessionId, LeaderAddress = start.LeaderAddress, Timestamp = t, Finished = finished,
                LeaderSignature = sign(FrostDKGAbortRequest.Message(start.SessionId, start.LeaderAddress, t, signedAs ?? finished ? at ?? Globals.ValidatorAddress : null)),
            });
        }

        /// <summary>
        /// A creation that has its key needs no other start: its coordinator says so, and the place is free at once, not ten minutes later. Kept
        /// that long for each creation that was done in one minute, the places of a full room stayed taken with next to nothing under way, and
        /// everybody after them was asked for the fee. Only the leader's word frees it, and only one for this: an attempt that others failed ends as before.
        /// So is a place that was held for the creation at a validator that sat out: its ceremony here never went on. And that of one that was
        /// dropped, whose ceremony was given up when its attempt failed: nothing but the place is left of it here.
        /// </summary>
        [Theory]
        [InlineData(true, true, Here.Finished)]
        [InlineData(false, true, Here.Finished)]
        [InlineData(false, false, Here.Finished)] // the owner's own node, no validator: this one checks few of its signatures once the ceremony is finished
        [InlineData(true, true, Here.UnderWay)]
        [InlineData(false, false, Here.UnderWay)]
        [InlineData(true, true, Here.GivenUp)]
        [InlineData(false, false, Here.GivenUp)]
        public async Task ACreationThatHasItsKey_GivesItsPlaceBack(bool webWallet, bool bonded, Here ceremony)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, other) = (bonded ? Signers[3] : FundedKey(), FundedKey());
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(webWallet, owner);
            await Taken(server, start);
            room.Paid = 0M;
            var places = FrostSessionStorage.DkgPlaces(rekey: false);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            session.IsCompleted = ceremony == Here.Finished;
            if (ceremony == Here.GivenUp) Assert.Equal(HttpStatusCode.OK, (await Abort(server, Told(start, sign, finished: false))).Status);
            foreach (var body in new[]
            {
                Told(start, m => SignedBy(other, m), finished: true), Told(start, sign, finished: true, signedAs: false), Told(start, sign, finished: false, signedAs: true),
                Told(start, sign, finished: true, at: Signers[3].Address), // what another validator was told, passed on
            })
            {
                Assert.NotEqual(HttpStatusCode.OK, (await Abort(server, body)).Status);
                checks.Now += 60_000;
            }
            if (ceremony == Here.Finished) await Abort(server, Told(start, sign, finished: false));
            Assert.Equal((1, places), (KeptPlaces().Count(), PlacesTaken()));
            await RefusedForTheFee(server, NextStart(webWallet, other).Start);

            Assert.Equal(HttpStatusCode.OK, (await Abort(server, Told(start, sign, finished: true))).Status);
            Assert.Equal((0, places - 1, ceremony != Here.Finished), (KeptPlaces().Count(), PlacesTaken(), session.IsAborted));
            await Taken(server, NextStart(webWallet, other).Start);
        }

        public enum Here { Finished, UnderWay, GivenUp }

        /// <summary>
        /// The place of a start given up is taken by a later start of the same leader, which may be another creation's: that the first one's
        /// creation has its key does not free it any more.
        /// </summary>
        [Fact]
        public async Task APlaceTakenByALaterStart_IsNotGivenBackForAnEarlierOne()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var (first, signFirst) = NextStart(true, owner);
            await Taken(server, first);
            await Abort(server, AbortOf(first, signFirst));
            var (second, signSecond) = NextStart(true, owner);
            await Taken(server, second);
            await Abort(server, AbortOf(second, signSecond));
            Assert.Equal(second.SessionId, Assert.Single(KeptPlaces()).TakenBy);

            await Abort(server, Told(first, signFirst, finished: true));
            Assert.Single(KeptPlaces());
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, Told(second, signSecond, finished: true))).Status);
            Assert.Empty(KeptPlaces());
        }

        /// <summary>
        /// A place chosen for one that pays, which goes to another before that one has it, is not given away twice: the room ended over its
        /// size, with one ceremony more each time than its memory is counted for.
        /// </summary>
        [Fact]
        public async Task AKeptPlaceGivenToOneThatPays_IsNotGivenToASecond()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var (owner, payer, other) = (FundedKey(100M), FundedKey(5_000M), FundedKey(5_000M));
            var paid = new Dictionary<string, decimal> { [owner.Address] = FrostSessionStorage.DkgPriorityFeePerPlace };
            using var room = new FewPlaces(owner.Address);
            FrostSessionStorage.TicketFeesForTests = a => paid.TryGetValue(a, out var fee) ? fee : 0M;
            OthersTakeEveryFreePlace();
            foreach (var s in FrostSessionStorage.DKGSessions.Values.Skip(1)) s.Stage = FrostSessionStorage.DkgStage.SharesIn;
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            paid.Clear();
            await Abort(server, AbortOf(start, sign));

            paid[payer.Address] = paid[other.Address] = FrostSessionStorage.DkgPriorityFeePerPlace;
            steps.Hold("before-note", 2);
            var first = TryStart(server, StartedFrom, NextStart(true, payer).Start);        // the owner's place is chosen for it
            await steps.Reached("before-note", 2);
            await Taken(server, NextStart(true, owner).Start);                              // the owner is back in it
            await Taken(server, NextStart(true, other).Start);                              // and it goes to another that pays
            steps.Release("before-note", 2);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await first).Status);
            Assert.Equal(FrostSessionStorage.DkgPlaces(rekey: false), PlacesTaken());
        }

        /// <summary>A start its leader gives up while it is being settled took no place that was counted, and has none kept.</summary>
        [Fact]
        public async Task AStartGivenUpWhileItIsSettled_KeepsNoPlace()
        {
            using var server = await ParticipantServer();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var now = TimeUtil.GetTime();
            var start = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = FrostDkgAttestation.NewContractUid(owner.Address), LeaderAddress = owner.Address, LeaderSigned = true,
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
            };
            FrostSessionStorage.KeepDkgStart(start, s => FrostSessionStorage.AbortDkg(s) && FrostSessionStorage.SettleDkgPlace(null, s, now, out _), now, out _);
            Assert.Empty(KeptPlaces());
            Assert.Equal(FrostSessionStorage.DkgPlaces(rekey: false), PlacesTaken());
        }

        /// <summary>One fee keeps one place anew, not each of those its leader has waiting, one after another: two fees kept two, and one keeps neither longer.</summary>
        [Fact]
        public async Task OneFee_DoesNotKeepSeveralWaitingPlacesAnew()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 2 * FrostSessionStorage.DkgPriorityFeePerPlace };
            var starts = new[] { NextStart(true, owner), NextStart(true, owner) };
            foreach (var (start, _) in starts) await Taken(server, start);
            foreach (var (start, sign) in starts) Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
            Assert.Equal(new[] { 1, 1 }, KeptPlaces().Select(p => p.Starts));
            foreach (var fees in new[] { 1, 2 })
            {
                room.Paid = fees * FrostSessionStorage.DkgPriorityFeePerPlace;
                for (var i = 0; i < 2; i++)
                {
                    foreach (var place in KeptPlaces()) place.TakenAt--;                    // the one that waits longest is taken next
                    var (start, sign) = NextStart(true, owner);
                    await Taken(server, start);
                    await Abort(server, AbortOf(start, sign));
                }
                Assert.Equal(fees == 1 ? new[] { 2, 2 } : new[] { 1, 1 }, KeptPlaces().Select(p => p.Starts));
            }
        }

        /// <summary>
        /// A kept place counts with its network as the ceremony in it did, and as its next one will: others through the same coordinator do not
        /// use that network's places up meanwhile, and a network keeps no more places than it may have ceremonies under way.
        /// </summary>
        [Fact]
        public async Task AKeptPlace_CountsWithItsNetwork_AndItsLeadersNextStartHasIt()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, other) = (Signers[3], FundedKey());
            using var room = new FewPlaces(owner.Address);
            for (var i = 1; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE; i++) UnderWayFrom(StartedFrom);
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            for (var again = 0; again < 2; again++)
            {
                await Abort(server, AbortOf(start, sign));
                room.Paid = 0M;
                var (status, body) = await TryStart(server, StartedFrom, NextStart(true, other).Start);
                Assert.Equal(HttpStatusCode.TooManyRequests, status);
                Assert.Contains("network", body);
                // Nor one that was looked at before the place was kept, nor one that a copy from elsewhere had opened.
                var now = TimeUtil.GetTime();
                DKGSession From(string ip) => new()
                {
                    SessionId = Guid.NewGuid().ToString(), SmartContractUID = FrostDkgAttestation.NewContractUid(other.Address), LeaderAddress = other.Address, LeaderSigned = true,
                    ParticipantAddresses = start.ParticipantAddresses, RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now, SourceIp = RemoteIp.Group(IPAddress.Parse(ip)),
                };
                Assert.Equal(FrostSessionStorage.DkgKeep.LeaderPlacesFull, FrostSessionStorage.KeepDkgStart(From(StartedFrom), _ => true, now, out _));
                var elsewhere = From(ForwardedFrom);
                FrostSessionStorage.CountWithNetwork(elsewhere, RemoteIp.Group(IPAddress.Parse(StartedFrom)), now);
                Assert.Equal(RemoteIp.Group(IPAddress.Parse(ForwardedFrom)), elsewhere.SourceIp);
                (start, sign) = NextStart(true, owner);
                await Taken(server, start);
            }

            // A copy of the start sent on by a participant came first: from the coordinator's own next message on, it is the coordinator's network's.
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            var place = Assert.Single(KeptPlaces());
            session.SourceIp = place.SourceIp = RemoteIp.Group(IPAddress.Parse(ForwardedFrom));
            FrostSessionStorage.CountWithNetwork(session, RemoteIp.Group(IPAddress.Parse(StartedFrom)), TimeUtil.GetTime());
            Assert.Equal((RemoteIp.Group(IPAddress.Parse(StartedFrom)), session.SourceIp), (session.SourceIp, place.SourceIp));
        }

        /// <summary>
        /// A participant's copy of the start without its full signature that comes first, there being room, costs the creation nothing: once the
        /// start itself is here the place is kept as if it had come alone, a place that waited for it too. And given back once the creation has its key.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACopyThatCameFirst_LeavesThePlaceKept(bool onePlaceWaits)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            if (onePlaceWaits)
            {
                var (earlier, signEarlier) = NextStart(false, owner);
                await Taken(server, earlier);
                await Abort(server, AbortOf(earlier, signEarlier));
                foreach (var waits in KeptPlaces()) waits.TakenAt -= SlowAttemptSeconds;
            }
            var start = UnsignedStart(Guid.NewGuid().ToString(), FrostDkgAttestation.NewContractUid(owner.Address), owner);
            Assert.Equal(HttpStatusCode.OK, (await TryStart(server, ForwardedFrom, start)).Status);
            Assert.DoesNotContain(KeptPlaces(), p => p.TakenBy == start.SessionId);
            start.BodySignature = SignedBy(owner, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            await Taken(server, start);
            Assert.True(FrostSessionStorage.DKGSessions[start.SessionId].LeaderSigned);
            var place = Assert.Single(KeptPlaces());
            Assert.Equal((start.SessionId, 1), (place.TakenBy, place.Starts));
            room.Paid = 0M;
            await Abort(server, AbortOf(start, m => SignedBy(owner, m)));
            TimePasses(SlowAttemptSeconds);
            if (onePlaceWaits) await Taken(server, NextStart(false, owner).Start);
            else await Abort(server, Told(start, m => SignedBy(owner, m), finished: true));
            Assert.Equal(onePlaceWaits, KeptPlaces().Any());
        }

        /// <summary>A start refused after it was given the kept place leaves the place as it was, for the one after it.</summary>
        [Fact]
        public async Task AStartThatIsRefusedAfterAll_LeavesThePlaceKept()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            await Abort(server, AbortOf(start, sign));
            room.Paid = 0M;
            var place = Assert.Single(KeptPlaces());
            var before = (place.TakenBy, place.TakenAt, place.Starts, place.SourceIp, place.ContentSigner);
            Assert.NotNull(place.SourceIp);
            Assert.NotEqual(owner.Address, Assert.IsType<string>(place.ContentSigner)); // its coordinator's: what may give it back

            // Its leader has as many ceremonies under way as one may by the time it is kept.
            var now = TimeUtil.GetTime();
            DKGSession Of(V leader) => new()
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = FrostDkgAttestation.NewContractUid(leader.Address), LeaderAddress = leader.Address, LeaderSigned = true,
                ParticipantAddresses = start.ParticipantAddresses, RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
            };
            var running = Enumerable.Range(0, FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER).Select(_ => Of(owner)).ToList();
            foreach (var s in running) FrostSessionStorage.DKGSessions[s.SessionId] = s;
            Assert.Equal(FrostSessionStorage.DkgKeep.LeaderPlacesFull, FrostSessionStorage.KeepDkgStart(Of(owner), _ => true, now, out _));
            Assert.Equal(before, (place.TakenBy, place.TakenAt, place.Starts, place.SourceIp, place.ContentSigner));
            foreach (var s in running) FrostSessionStorage.DKGSessions.TryRemove(s.SessionId, out _);

            await Taken(server, NextStart(true, owner).Start);
        }

        /// <summary>
        /// A ceremony that went no step further for a while, and then does, goes on in the place kept since its own start, in a full room. Also
        /// in one that became smaller meanwhile, as another validator began to count.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACeremonyThatGoesOn_HasThePlaceKeptSinceItsOwnStart(bool smaller)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var count = 500;
            FrostSessionStorage.CeremonyValidatorsForTests = () => count;
            OthersTakeEveryFreePlace();
            var (start, _) = NextStart(false, owner);
            await Taken(server, start);
            room.Paid = 0M;
            TimePasses(FrostSessionStorage.DKG_UNPROGRESSED_SECONDS + 5);
            var places = FrostSessionStorage.DkgPlaces(rekey: false);
            Assert.Equal(places, PlacesTaken());
            while (smaller && FrostSessionStorage.DkgPlaces(rekey: false) == places) count++;
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            Assert.False(FrostSessionStorage.DkgIsUnderWay(session, TimeUtil.GetTime()));

            var (status, body) = await RoundOf(server, owner, "round2", start.SessionId, Dealt(session).Round2);
            Assert.True(status == HttpStatusCode.OK, $"{(int)status} {body}");
            Assert.Equal(places, PlacesTaken());

            // Without a place of its own it takes one that is free, as before.
            FrostSessionStorage.GiveBackDkgPlace(start.SessionId, owner.Address, owner.Address);
            TimePasses(FrostSessionStorage.DKG_UNPROGRESSED_SECONDS + 5);
            Assert.StartsWith("Busy", FrostSessionStorage.MakeRoomForDkgState(session, 0, TimeUtil.GetTime(), out _));
        }

        /// <summary>Where nobody paid, nothing is kept: a place its ceremony leaves is anybody's, as before.</summary>
        [Fact]
        public async Task WithoutAFee_NoPlaceIsKept()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            await Abort(server, AbortOf(start, sign));
            Assert.Empty(KeptPlaces());
            OthersTakeEveryFreePlace();
            await RefusedForTheFee(server, NextStart(true, owner).Start);
        }

        private sealed class ToTheServer : HttpMessageHandler
        {
            private readonly HttpMessageInvoker _server;
            private readonly bool _older;
            private readonly System.Collections.Concurrent.ConcurrentQueue<(string Path, HttpStatusCode Status)> _answers = new();
            public int Answered(string step, HttpStatusCode status) => _answers.Count(a => a.Path.EndsWith("/" + step, StringComparison.Ordinal) && a.Status == status);
            /// <summary>So many requests are lost on the way first.</summary>
            public int Lost;
            /// <summary>An answer is on its way for so long.</summary>
            public TimeSpan Late;
            public ToTheServer(TestServer server, bool older) => (_server, _older) = (new HttpMessageInvoker(server.CreateHandler()), older);
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                if (Interlocked.Decrement(ref Lost) >= 0) throw new System.IO.IOException("lost on the way");
                var answer = await _server.SendAsync(request, cancel).WaitAsync(cancel); // a cancelled request ends here at once, and is only told so there
                if (_older) answer.Headers.Remove(KeptDkgPlace.Header);
                _answers.Enqueue((request.RequestUri!.AbsolutePath, answer.StatusCode));
                await Task.Delay(Late, cancel);
                return answer;
            }
        }

        /// <summary>
        /// The validators of one creation as its coordinator meets them, with the library's own key: every one of them takes part and finishes.
        /// Or, with one that sits out, they ask for the fee at the first attempt, and one of them is busy in the second, at its end or its start.
        /// That one takes every start and does nothing more, should the creation run with it; or it is <see cref="Here"/>, and does what this
        /// validator's own routes do.
        /// </summary>
        private sealed class AWholeCeremony : HttpMessageHandler
        {
            private readonly List<V> _signers;
            private readonly Dictionary<string, string> _commitments = new(StringComparer.Ordinal);
            private readonly string _groupKey, _taproot;
            private FrostDKGStartRequest? _start;
            public readonly System.Collections.Concurrent.ConcurrentQueue<(string By, FrostDKGAbortRequest Request)> Told = new();
            public readonly string Older;
            private readonly V? _sitsOut;
            /// <summary>Every start and every abort, in the order they came.</summary>
            public readonly System.Collections.Concurrent.ConcurrentQueue<(string By, FrostDKGStartRequest? Start, FrostDKGAbortRequest? Abort)> Came = new();

            private readonly string _busyAt;
            private readonly string? _rekeyOf;
            private readonly TaskCompletionSource _resultGiven = new(TaskCreationOptions.RunContinuationsAsynchronously);
            /// <summary>Where a start or an abort goes that is sent to the one that sits out.</summary>
            public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Here;

            public AWholeCeremony(IEnumerable<V> signers, V? sitsOut = null, string busyAt = "result", string? rekeyOf = null)
            {
                (_sitsOut, _busyAt, _rekeyOf) = (sitsOut, busyAt, rekeyOf);
                _signers = signers.OrderBy(s => s.Address, StringComparer.Ordinal).ToList();
                Older = _signers[1].Address;
                var addresses = _signers.Select(s => s.Address).ToList();
                var ids = FrostStartup.BuildAddressToIdentifierMap(addresses);
                var threshold = (ushort)FrostDkgAttestation.CeremonyThreshold(addresses.Count, 51, rekeyOf);
                var secrets = new Dictionary<string, string>();
                foreach (var a in addresses) (_commitments[a], secrets[a], _) = FrostNative.DKGRound1Generate((ushort)Convert.ToInt32(ids[a], 16), (ushort)addresses.Count, threshold);
                string OthersOf(string a) => new Newtonsoft.Json.Linq.JObject(addresses.Where(o => o != a).Select(o => new Newtonsoft.Json.Linq.JProperty(ids[o], Newtonsoft.Json.Linq.JToken.Parse(_commitments[o])))).ToString(Formatting.None);
                var round2 = addresses.ToDictionary(a => a, a => FrostNative.DKGRound2GenerateShares(secrets[a], OthersOf(a)));
                var me = addresses[0];
                var mine = new Newtonsoft.Json.Linq.JObject(addresses.Skip(1).Select(o => new Newtonsoft.Json.Linq.JProperty(ids[o], Newtonsoft.Json.Linq.JObject.Parse(round2[o].Item1)[ids[me]])));
                (_groupKey, _, _, var error) = FrostNative.DKGRound3Finalize(round2[me].Item2, OthersOf(me), mine.ToString(Formatting.None));
                Assert.Equal(FrostNative.SUCCESS, error);
                _taproot = FrostDkgAttestation.DeriveTaprootAddress(_groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            }

            public List<VBTCValidator> Validators() => _signers.Append(_sitsOut).Where(s => s != null).Select((s, i) => new VBTCValidator { ValidatorAddress = s!.Address, IPAddress = $"45.33.0.{i + 1}", IsActive = true }).ToList();

            private int Attempt => Came.Where(c => c.Start != null).Select(c => c.Start!.SessionId).Distinct().Count();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var number = int.Parse(request.RequestUri!.Host.Split('.')[3]) - 1;
                var (by, step) = (number < _signers.Count ? _signers[number] : _sitsOut!, request.RequestUri.AbsolutePath.Split('/')[3]);
                var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancel);
                object? answer = null;
                if (by == _sitsOut) await Task.Delay(700, cancel);   // far away: what is sent to it takes a while
                if (step == "start") Came.Enqueue((by.Address, JsonConvert.DeserializeObject<FrostDKGStartRequest>(body), null));
                if (step == "abort") Came.Enqueue((by.Address, null, JsonConvert.DeserializeObject<FrostDKGAbortRequest>(body)));
                if (_sitsOut != null && ((step == "start" && Attempt == 1) || (step == _busyAt && Attempt == 2 && number == 0)))
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(Attempt == 1 ? DkgPriorityFee.Marker : "busy") };
                if (by == _sitsOut && Here != null && step is "start" or "abort") return await Here(request, cancel);
                // Of the start held beside the last attempt, the answer is still on its way when the creation has its key.
                if (by == _sitsOut && step == "start" && Attempt == 3) { await Task.WhenAny(_resultGiven.Task, Task.Delay(8000, cancel)); await Task.Delay(700, cancel); }
                if (step == "result" && Attempt == 3) _resultGiven.TrySetResult();
                switch (by == _sitsOut ? "" : step)
                {
                    case "start": _start = JsonConvert.DeserializeObject<FrostDKGStartRequest>(body); break;
                    case "round1": answer = new { Success = true, _start!.SessionId, Commitments = new Dictionary<string, string> { [by.Address] = _commitments[by.Address] } }; break;
                    case "round2":
                        var ids = FrostStartup.BuildAddressToIdentifierMap(_commitments.Keys.ToList());
                        answer = new { Success = true, GeneratedShares = JsonConvert.SerializeObject(ids.Where(i => i.Key != by.Address).ToDictionary(i => i.Value, i => FrostShareCrypto.Prefix + "a share")) };
                        break;
                    case "result":
                        answer = new
                        {
                            Success = true, IsCompleted = true, GroupPublicKey = _groupKey, TaprootAddress = _taproot,
                            Attestation = new FrostDkgAttestation.Attestation
                            {
                                ValidatorAddress = by.Address,
                                Signature = SignedBy(by, FrostDkgAttestation.Message(_start!.SmartContractUID, _groupKey, _taproot, _start.LeaderAddress, FrostDkgAttestation.CeremonyThreshold(_signers.Count, 51, _rekeyOf), _commitments.Keys.ToList(), _rekeyOf)),
                            },
                        };
                        break;
                    case "abort": Told.Enqueue((by.Address, JsonConvert.DeserializeObject<FrostDKGAbortRequest>(body)!)); break;
                }
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(answer ?? new { Success = true })) };
                if (by.Address != Older) response.Headers.Add(KeptDkgPlace.Header, "1");
                return response;
            }
        }

        /// <summary>A coordinator whose creation has its key says so to every validator that keeps a place for it, and to no other: one of an older version knows no such message.</summary>
        [Fact]
        public async Task TheCoordinator_GivesTheKeptPlacesBack_OnceTheCreationHasItsKey()
        {
            using var server = await ParticipantServer();                                   // the validators' registered keys
            using var gate = Gate(atTheHeight: true);
            var uid = FrostDkgAttestation.NewContractUid(Signers[3].Address);
            var signed = new PreSignedLeaderAuth { Coordinator = FrostCoordinatorKeys.NewFor(uid) };
            var from = DelegatedStart(uid, Signers[3], signed.Coordinator!, sessionId: FrostDkgLeaderAuth.NewSessionId(Signers[3].Address));
            (signed.SessionId, signed.ContractUid, signed.StartTimestamp, signed.StartSignature, signed.DelegationSignature) = (from.SessionId, uid, from.Timestamp, from.LeaderSignature, from.DelegationSignature);
            var (prior, priorCeremony, priorLibrary, priorNetwork) = (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests, Globals.FrostFFIAvailable, Globals.BTCNetwork);
            try
            {
                var ceremony = new AWholeCeremony(Signers);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (true, FrostDkgAttestation.ConsensusNetwork);
                FrostMPCService.SigningHttpForTests = FrostMPCService.CeremonyHttpForTests = new HttpClient(ceremony) { Timeout = TimeSpan.FromSeconds(10) };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, Signers[3].Address, ceremony.Validators(), 51, preSignedAuths: new[] { signed });
                Assert.True(run.Result != null, $"{run.Error} {string.Join("; ", run.Excluded.Values)}");
                Assert.True(SpinWait.SpinUntil(() => ceremony.Told.Count >= Signers.Count - 1, TimeSpan.FromSeconds(5)));
                Assert.Equal(Signers.Select(s => s.Address).Where(a => a != ceremony.Older).OrderBy(a => a, StringComparer.Ordinal), ceremony.Told.Select(t => t.By).OrderBy(a => a, StringComparer.Ordinal));
                Assert.All(ceremony.Told, t =>
                {
                    Assert.True(t.Request.Finished);
                    Assert.True(VerifiedXCore.Services.SignatureService.VerifySignature(signed.Coordinator!.Address, FrostDKGAbortRequest.Message(from.SessionId, Signers[3].Address, t.Request.Timestamp, finishedAt: t.By), t.Request.LeaderSignature));
                });
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests) = (prior, priorCeremony);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (priorLibrary, priorNetwork);
            }
        }

        /// <summary>
        /// The coordinator's own loop: beside each attempt after the fee a start goes to the validator that sits out, once the others have
        /// answered theirs, also when one of them refused it. It is given up before the next attempt begins, and after the last one that
        /// validator is told that the creation has its key. For that start alone: told for an earlier one too, it freed a second place, which
        /// may be that of another creation of the same leader.
        /// </summary>
        [Theory]
        [InlineData("result")]
        [InlineData("start")]
        public async Task TheCoordinator_HoldsAPlaceAtAValidatorThatSitsOut_BesideEachAttempt(string busyAt)
        {
            using var server = await ParticipantServer();                                   // the validators' registered keys
            using var gate = Gate(atTheHeight: true);
            var (owner, sitsOut, uid) = (Signers[3], Signers[2], FrostDkgAttestation.NewContractUid(Signers[3].Address));
            var signed = Attempts(owner, uid, 8);
            var (prior, priorCeremony, priorLibrary, priorNetwork) = (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests, Globals.FrostFFIAvailable, Globals.BTCNetwork);
            try
            {
                var ceremony = new AWholeCeremony(Signers.Where(s => s != sitsOut), sitsOut, busyAt);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (true, FrostDkgAttestation.ConsensusNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.RecentDkgFailures[sitsOut.Address] = (long.MaxValue, "did not finish the key ceremony");
                FrostMPCService.SigningHttpForTests = FrostMPCService.CeremonyHttpForTests = new HttpClient(ceremony) { Timeout = TimeSpan.FromSeconds(10) };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, ceremony.Validators(), 51, preSignedAuths: signed, participantShortfall: k => k >= 3 ? null : $"Only {k}", payPriorityFee: () => Task.FromResult(true));
                Assert.True(run.Result != null, $"{run.Error} {string.Join("; ", run.Excluded.Values)}");
                Assert.Equal((3, 3), (run.Attempts, run.Result!.ParticipantAddresses.Count));
                int Told() => ceremony.Came.Count(c => c.By == sitsOut.Address && c.Abort is { Finished: true });
                Assert.True(SpinWait.SpinUntil(() => Told() > 0, TimeSpan.FromSeconds(10)));
                Assert.False(SpinWait.SpinUntil(() => Told() > 1, TimeSpan.FromSeconds(1.5)));

                var came = ceremony.Came.ToList();
                var itsOwn = came.Where(c => c.By == sitsOut.Address).ToList();
                Assert.Equal(new[] { (signed[1].SessionId, "start"), (signed[1].SessionId, "ABORT"), (signed[2].SessionId, "start"), (signed[2].SessionId, "FINISHED") },
                    itsOwn.Select(c => c.Start != null ? (c.Start.SessionId, "start") : (c.Abort!.SessionId, c.Abort.Finished ? "FINISHED" : "ABORT")));
                Assert.All(itsOwn.Where(c => c.Start != null), c =>
                {
                    Assert.Equal(Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), c.Start!.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal));
                    Assert.True(came.IndexOf(c) > came.FindLastIndex(o => o.By != sitsOut.Address && o.Start?.SessionId == c.Start.SessionId), "sent before the others had theirs");
                });
                Assert.All(came.Where(c => c.By != sitsOut.Address && c.Start != null), c => Assert.DoesNotContain(sitsOut.Address, c.Start!.ParticipantAddresses));
                Assert.True(came.IndexOf(itsOwn[1]) < came.FindIndex(c => c.Start?.SessionId == signed[2].SessionId), "given up after the next attempt began");
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests) = (prior, priorCeremony);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (priorLibrary, priorNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
            }
        }

        /// <summary>
        /// A re-key pays no fee, and has its place kept by its leader's turn: a start of it goes to the validator that sits out beside each attempt,
        /// from the first one on, as the turn has passed on by the later ones. All of them are told once it has its key.
        /// </summary>
        [Fact]
        public async Task TheCoordinator_HoldsAReKeysPlaces_AndGivesThemBackOnceItHasItsKey()
        {
            using var server = await ParticipantServer();                                   // the validators' registered keys
            using var gate = Gate(atTheHeight: true);
            var (leader, sitsOut, uid) = (Signers[3], Signers[2], FrostDkgAttestation.NewContractUid(Signers[3].Address));
            var signed = Attempts(leader, uid, 8);
            var (prior, priorCeremony, priorLibrary, priorNetwork) = (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests, Globals.FrostFFIAvailable, Globals.BTCNetwork);
            try
            {
                var ceremony = new AWholeCeremony(Signers.Where(s => s != sitsOut), sitsOut, busyAt: "never", rekeyOf: "vault");
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (true, FrostDkgAttestation.ConsensusNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.RecentDkgFailures[sitsOut.Address] = (long.MaxValue, "did not finish the key ceremony");
                FrostMPCService.SigningHttpForTests = FrostMPCService.CeremonyHttpForTests = new HttpClient(ceremony) { Timeout = TimeSpan.FromSeconds(10) };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, leader.Address, ceremony.Validators(), 51, preSignedAuths: signed, participantShortfall: k => k >= 3 ? null : $"Only {k}", rekeyOf: "vault");
                Assert.True(run.Result != null, $"{run.Error} {string.Join("; ", run.Excluded.Values)}");
                Assert.Equal((2, 3), (run.Attempts, run.Result!.ParticipantAddresses.Count));
                Assert.All(ceremony.Came.Where(c => c.Start != null), c => Assert.Equal("vault", c.Start!.RekeyOf));
                Assert.Equal(signed.Take(2).Select(s => s.SessionId), ceremony.Came.Where(c => c.By == sitsOut.Address && c.Start != null).Select(c => c.Start!.SessionId).Distinct()); // one that is full is asked again for a while
                var told = ceremony.Validators().Select(v => v.ValidatorAddress).Where(a => a != ceremony.Older).OrderBy(a => a, StringComparer.Ordinal).ToList();
                List<string> Told() => ceremony.Came.Where(c => c.Abort is { Finished: true } && c.Abort.SessionId == signed[1].SessionId).Select(c => c.By).OrderBy(a => a, StringComparer.Ordinal).ToList();
                SpinWait.SpinUntil(() => Told().Count >= told.Count, TimeSpan.FromSeconds(10));
                Assert.Equal(told, Told());
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests) = (prior, priorCeremony);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (priorLibrary, priorNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
            }
        }

        private sealed class OneGivesNoCommitment : DelegatingHandler
        {
            public OneGivesNoCommitment(HttpMessageHandler inner) : base(inner) { }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
                request.RequestUri!.Host.EndsWith(".1", StringComparison.Ordinal) && request.RequestUri.AbsolutePath.Contains("/round1", StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("no") }) : base.SendAsync(request, cancel);
        }

        /// <summary>
        /// A re-key that ends without its key leaves its vault to the next leader, and its places at once to whoever needs them: all that took its last start
        /// are told. The places of a creation that ends so stay its owner's, who may begin again with the fee it paid.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheCoordinator_GivesTheReKeysPlacesBack_WhenItEndsWithoutItsKey(bool rekey)
        {
            using var server = await ParticipantServer();                                   // the validators' registered keys
            using var gate = Gate(atTheHeight: true);
            var (leader, uid) = (Signers[3], FrostDkgAttestation.NewContractUid(Signers[3].Address));
            var signed = Attempts(leader, uid, 8);
            var (prior, priorCeremony, priorLibrary, priorNetwork) = (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests, Globals.FrostFFIAvailable, Globals.BTCNetwork);
            try
            {
                var ceremony = new AWholeCeremony(Signers, rekeyOf: rekey ? "vault" : null);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (true, FrostDkgAttestation.ConsensusNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.SigningHttpForTests = FrostMPCService.CeremonyHttpForTests = new HttpClient(new OneGivesNoCommitment(ceremony)) { Timeout = TimeSpan.FromSeconds(10) };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, leader.Address, ceremony.Validators(), 51, preSignedAuths: signed, participantShortfall: k => k >= Signers.Count ? null : $"Only {k}", rekeyOf: rekey ? "vault" : null);
                Assert.Null(run.Result);
                Assert.Equal(1, run.Attempts);
                var took = rekey ? Signers.Select(s => s.Address).Where(a => a != ceremony.Older).OrderBy(a => a, StringComparer.Ordinal).ToList() : new List<string>(); // one of an older version keeps none
                List<string> Told() => ceremony.Came.Where(c => c.Abort is { Finished: true } && c.Abort.SessionId == signed[0].SessionId).Select(c => c.By).OrderBy(a => a, StringComparer.Ordinal).ToList();
                if (rekey) SpinWait.SpinUntil(() => Told().Count >= took.Count, TimeSpan.FromSeconds(10)); else await Task.Delay(1000);
                Assert.Equal(took, Told());
                Assert.Equal(Signers.Count, ceremony.Came.Count(c => c.Abort is { Finished: false }));
                // A validator that knows nothing of the start sees by the vault whether its owner may end it.
                Assert.All(ceremony.Came.Where(c => c.Abort != null), c => Assert.Equal(rekey ? "vault" : null, c.Abort!.RekeyOf));
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests) = (prior, priorCeremony);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (priorLibrary, priorNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
            }
        }

        /// <summary>
        /// A validator that took its place and was dropped later keeps it for the start it took: it is told that the creation has its key as
        /// well, and not before that. Here it is this validator, with its own routes: the ceremony was given up when its attempt failed, and the
        /// place kept since is free.
        /// </summary>
        [Fact]
        public async Task TheCoordinator_TellsADroppedValidatorToo_OnceTheCreationHasItsKey()
        {
            using var server = await ParticipantServer();                                   // the validators' registered keys
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, dropped, uid) = (Signers[3], Signers.Single(s => s.Address == Globals.ValidatorAddress), FrostDkgAttestation.NewContractUid(Signers[3].Address));
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            using var here = new HttpMessageInvoker(server.CreateHandler());
            var aborts = new System.Collections.Concurrent.ConcurrentQueue<(int Kept, HttpStatusCode Status)>();
            var signed = Attempts(owner, uid, 8);
            var (prior, priorCeremony, priorLibrary, priorNetwork) = (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests, Globals.FrostFFIAvailable, Globals.BTCNetwork);
            try
            {
                var ceremony = new AWholeCeremony(Signers.Where(s => s != dropped), dropped, busyAt: "none")
                {
                    Here = async (request, cancel) =>
                    {
                        var kept = KeptPlaces().Count();
                        var answer = await here.SendAsync(request, cancel);
                        if (request.RequestUri!.AbsolutePath.EndsWith("/abort", StringComparison.Ordinal)) aborts.Enqueue((kept, answer.StatusCode));
                        return answer;
                    },
                };
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (true, FrostDkgAttestation.ConsensusNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                FrostMPCService.SigningHttpForTests = FrostMPCService.CeremonyHttpForTests = new HttpClient(ceremony) { Timeout = TimeSpan.FromSeconds(10) };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, ceremony.Validators(), 51, preSignedAuths: signed, participantShortfall: k => k >= 3 ? null : $"Only {k}", payPriorityFee: () => Task.FromResult(true));
                Assert.True(run.Result != null, $"{run.Error} {string.Join("; ", run.Excluded.Values)}");
                Assert.Equal((3, dropped.Address), (run.Attempts, Assert.Single(run.Excluded).Key));
                bool Finished((string By, FrostDKGStartRequest? Start, FrostDKGAbortRequest? Abort) c) => c.Abort is { Finished: true };
                Assert.True(SpinWait.SpinUntil(() => ceremony.Came.Count(Finished) >= 3, TimeSpan.FromSeconds(5))); // the older one knows no such message
                var came = ceremony.Came.ToList();
                Assert.Equal(signed[1].SessionId, Assert.Single(came, c => c.By == dropped.Address && Finished(c)).Abort!.SessionId);
                Assert.True(came.FindIndex(Finished) > came.FindLastIndex(c => c.Start != null), "told before the last attempt began");
                Assert.True(SpinWait.SpinUntil(() => !KeptPlaces().Any() && aborts.Count == 3, TimeSpan.FromSeconds(5)));
                // The first attempt, refused for the fee, left nothing here; the second is given up, and then its creation has its key.
                Assert.Equal(new[] { (0, HttpStatusCode.NotFound), (1, HttpStatusCode.OK), (1, HttpStatusCode.OK) }, aborts);
                Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(signed[1].SessionId));
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests) = (prior, priorCeremony);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (priorLibrary, priorNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        /// <summary>The ceremony's result waits, once <see cref="From"/> says so, until <see cref="Until"/>.</summary>
        private sealed class ResultWaits : DelegatingHandler
        {
            public Func<bool> From = () => false;
            public Task Until = Task.CompletedTask;
            public ResultWaits(HttpMessageHandler inner) : base(inner) { }
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                if (From() && request.RequestUri!.AbsolutePath.Contains("/result", StringComparison.Ordinal)) await Until;
                return await base.SendAsync(request, cancel);
            }
        }

        /// <summary>
        /// The validator that holds a place beside the last attempt took its start, restarts before its answer is out, and refuses the start as used when it is asked
        /// again. Once the creation has its key it is told so of each start once: its one place is free then, and the place of its owner's other creation stays.
        /// </summary>
        [Fact]
        public async Task AValidatorThatRestartsAsItTakesAPlace_FreesThatOneAlone()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, me, uid) = (Signers[3], Signers.Single(s => s.Address == Globals.ValidatorAddress), FrostDkgAttestation.NewContractUid(Signers[3].Address));
            using var room = new FewPlaces(owner.Address) { Paid = 2 * FrostSessionStorage.DkgPriorityFeePerPlace };
            using var here = new HttpMessageInvoker(server.CreateHandler());
            var signed = Attempts(owner, uid, 8);
            var other = NextStart(false, owner).Start;
            await Taken(server, other);                                                     // the owner's other creation, with a paid place
            var (starts, askedAgain, told) = (0, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new System.Collections.Concurrent.ConcurrentQueue<string>());
            var (prior, priorCeremony, priorLibrary, priorNetwork, priorAgain) = (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests, Globals.FrostFFIAvailable, Globals.BTCNetwork, FrostMPCService.AskedAgainAfter);
            try
            {
                var ceremony = new AWholeCeremony(Signers.Where(s => s != me), me, busyAt: "result")
                {
                    Here = async (request, cancel) =>
                    {
                        var body = await request.Content!.ReadAsStringAsync(cancel);
                        var ofTheLast = request.RequestUri!.AbsolutePath.EndsWith("/start", StringComparison.Ordinal) && body.Contains(signed[2].SessionId, StringComparison.Ordinal);
                        if (ofTheLast && ++starts == 1)
                        {
                            Assert.True(FrostSessionStorage.AbortDkg(FrostSessionStorage.DKGSessions[other.SessionId]));    // the other creation's attempt failed, its next comes
                            foreach (var p in KeptPlaces().Where(p => p.TakenBy == other.SessionId)) p.TakenAt -= 5;
                        }
                        var answer = await here.SendAsync(new HttpRequestMessage(HttpMethod.Post, request.RequestUri) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") }, cancel);
                        if (JsonConvert.DeserializeObject<FrostDKGAbortRequest>(body) is { Finished: true } word) told.Enqueue(word.SessionId);
                        if (ofTheLast && starts == 1)
                        {
                            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                            Restart(0);
                            throw new HttpRequestException("reset: it restarts");
                        }
                        if (ofTheLast && starts >= 12) askedAgain.TrySetResult();           // as often as one asking goes on: its answer counts then
                        return answer;
                    },
                };
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (true, FrostDkgAttestation.ConsensusNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                FrostMPCService.RecentDkgFailures[me.Address] = (long.MaxValue, "did not finish the key ceremony");
                FrostMPCService.AskedAgainAfter = TimeSpan.FromMilliseconds(20);
                FrostMPCService.SigningHttpForTests = FrostMPCService.CeremonyHttpForTests = new HttpClient(new ResultWaits(ceremony) { From = () => starts > 0, Until = askedAgain.Task }) { Timeout = TimeSpan.FromSeconds(25) };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, ceremony.Validators(), 51, preSignedAuths: signed, participantShortfall: k => k >= 3 ? null : $"Only {k}", payPriorityFee: () => Task.FromResult(true));
                Assert.True(run.Result != null, $"{run.Error} {string.Join("; ", run.Excluded.Values)}");
                Assert.True(SpinWait.SpinUntil(() => told.Count > 0, TimeSpan.FromSeconds(10)));
                SpinWait.SpinUntil(() => told.Count > 2, TimeSpan.FromSeconds(4));                // each is on its way for a while
                Assert.Equal(told.Distinct(), told);
                Assert.Single(KeptPlaces());                                                    // whichever of its starts had it: they serve any of its leader's
                OthersTakeEveryFreePlace();
                room.Paid = 0M;
                await Taken(server, NextStart(false, owner).Start);                             // the other creation's next start
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests, FrostMPCService.AskedAgainAfter) = (prior, priorCeremony, priorAgain);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork) = (priorLibrary, priorNetwork);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        /// <summary>What the owner of a web wallet signs for a creation of so many attempts, and its coordinator's key.</summary>
        private List<PreSignedLeaderAuth> Attempts(V owner, string uid, int count)
        {
            var key = FrostCoordinatorKeys.NewFor(uid)!;
            return Enumerable.Range(0, count).Select(i =>
            {
                var from = DelegatedStart(i == 0 ? uid : FrostDkgAttestation.NewContractUid(owner.Address), owner, key, sessionId: FrostDkgLeaderAuth.NewSessionId(owner.Address));
                return new PreSignedLeaderAuth { Coordinator = key, SessionId = from.SessionId, ContractUid = from.SmartContractUID, StartTimestamp = from.Timestamp, StartSignature = from.LeaderSignature, DelegationSignature = from.DelegationSignature };
            }).ToList();
        }

        /// <summary>
        /// A place held for the creation, by the coordinator's own start to this validator's own route, is there for its next start once the fee
        /// counts no more; and free at once when the creation has its key.
        /// </summary>
        [Theory]
        [InlineData(false, 0, 0)]
        [InlineData(false, 1, 0)]   // the first request is lost: the validator is asked again while the attempt runs
        [InlineData(true, 0, 0)]
        [InlineData(true, 0, 1000)] // it took its place, and its answer is still on the way when the creation has its key
        public async Task APlaceHeldBesideAnAttempt_IsTheCreationsUntilItHasItsKey(bool finished, int lost, int late)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var key = FrostCoordinatorKeys.NewFor(uid)!;
            var from = DelegatedStart(uid, owner, key, sessionId: FrostDkgLeaderAuth.NewSessionId(owner.Address));
            var signed = new PreSignedLeaderAuth { Coordinator = key, SessionId = from.SessionId, ContractUid = uid, StartTimestamp = from.Timestamp, StartSignature = from.LeaderSignature, DelegationSignature = from.DelegationSignature };
            var validators = Signers.Select(s => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = "45.33.0.7" }).ToList();
            var (prior, priorAgain) = (FrostMPCService.SigningHttpForTests, FrostMPCService.HoldPlacesAgainAfter);
            try
            {
                FrostMPCService.HoldPlacesAgainAfter = TimeSpan.FromMilliseconds(10);
                FrostMPCService.SigningHttpForTests = new HttpClient(new ToTheServer(server, older: false) { Lost = lost, Late = TimeSpan.FromMilliseconds(late) });
                var here = validators.Where(v => v.ValidatorAddress == Globals.ValidatorAddress).ToList();
                var letGo = FrostMPCService.HoldPlaces(from.SessionId, uid, owner.Address, validators.Except(here).ToList(), here, 51, signed, new FrostMPCService.DkgAttempt());
                Assert.True(SpinWait.SpinUntil(() => KeptPlaces().Any(p => p.TakenBy == from.SessionId), TimeSpan.FromSeconds(10)));
                var session = FrostSessionStorage.DKGSessions[from.SessionId];
                Assert.Equal(validators.Count, session.ParticipantAddresses.Count);

                await letGo(finished);
                Assert.True(session.IsAborted);
                Assert.Equal(finished ? 0 : 1, KeptPlaces().Count());
                room.Paid = 0M;
                if (finished) await Taken(server, NextStart(true, FundedKey()).Start);
                else
                {
                    TimePasses(SlowAttemptSeconds);
                    await RefusedForTheFee(server, NextStart(true, FundedKey()).Start);
                    await Taken(server, NextStart(true, owner).Start);
                }
            }
            finally { (FrostMPCService.SigningHttpForTests, FrostMPCService.HoldPlacesAgainAfter) = (prior, priorAgain); }
        }

        /// <summary>
        /// A start to hold a place is still being looked at when the attempt is over and the start is given up: it must not take its place after
        /// that. The fee pays for one, and the creation's next start would be asked for a second. Given up before anything is known of it,
        /// while its Round 1 is made, or when it only waits for its turn to be kept, every start being kept one at a time.
        /// </summary>
        [Theory]
        [InlineData("past-open-check", false)]
        [InlineData("before-note", false)]
        [InlineData("before-note", true)]
        public async Task APlaceIsNotHeld_OnceTheAttemptIsOver(string step, bool waitsItsTurn)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address);
            OthersTakeEveryFreePlace();
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var key = FrostCoordinatorKeys.NewFor(uid)!;
            var from = DelegatedStart(uid, owner, key, sessionId: FrostDkgLeaderAuth.NewSessionId(owner.Address));
            var signed = new PreSignedLeaderAuth { Coordinator = key, SessionId = from.SessionId, ContractUid = uid, StartTimestamp = from.Timestamp, StartSignature = from.LeaderSignature, DelegationSignature = from.DelegationSignature };
            var validators = Signers.Select(s => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = "45.33.0.7" }).ToList();
            var prior = FrostMPCService.SigningHttpForTests;
            var gateOfPlaces = typeof(FrostSessionStorage).GetField("DkgPlaceGate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            using var itsTurn = new ManualResetEventSlim();
            using var anothersTurn = new ManualResetEventSlim();
            var another = new Thread(() => { lock (gateOfPlaces) { anothersTurn.Set(); itsTurn.Wait(); } });
            try
            {
                var way = new ToTheServer(server, older: false);
                FrostMPCService.SigningHttpForTests = new HttpClient(way);
                var here = validators.Where(v => v.ValidatorAddress == Globals.ValidatorAddress).ToList();
                steps.Hold(step, 1);
                var letGo = FrostMPCService.HoldPlaces(from.SessionId, uid, owner.Address, validators.Except(here).ToList(), here, 51, signed, new FrostMPCService.DkgAttempt());
                await steps.Reached(step, 1);
                if (waitsItsTurn)
                {
                    another.Start();
                    anothersTurn.Wait();
                    steps.Release(step, 1);
                    await Task.Delay(300);
                }
                var over = letGo(false);
                if (waitsItsTurn)
                {
                    await Task.WhenAny(over, Task.Delay(6000)); // the start has five seconds to answer, and is given up then
                    itsTurn.Set();
                }
                await over;
                Assert.Equal(1, way.Answered("abort", step == "before-note" ? HttpStatusCode.OK : HttpStatusCode.NotFound));
                if (!waitsItsTurn) steps.Release(step, 1);
                Assert.False(SpinWait.SpinUntil(() => FrostSessionStorage.DKGSessions.ContainsKey(from.SessionId), TimeSpan.FromSeconds(1)));
                await Taken(server, NextStart(true, owner).Start);
            }
            finally { itsTurn.Set(); FrostMPCService.SigningHttpForTests = prior; }
        }

        /// <summary>
        /// A start whose sender hangs up is not worked on again each time it is sent: before its Round 1 is made it costs none, and after that it
        /// is kept, and any copy of it answered as open. Otherwise one signed start, sent on by anybody, cost a validator a Round 1 each time.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AStartWhoseSenderHangsUp_IsWorkedOnOnceAtMost(bool whileRound1IsMade)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var (start, _) = NextStart(true, owner);
            var body = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(start));
            var made = 0;
            for (var i = 0; i < 3; i++)
            {
                using var hangsUp = new CancellationTokenSource();
                if (!whileRound1IsMade) hangsUp.Cancel();
                steps.OnReach = (step, _) => { if (step == "before-note") { made++; hangsUp.Cancel(); } };
                await server.SendAsync(c =>
                {
                    (c.Request.Method, c.Request.Path, c.Connection.RemoteIpAddress) = ("POST", "/frost/dkg/start", IPAddress.Parse(StartedFrom));
                    (c.Request.Body, c.Request.ContentLength, c.Request.ContentType, c.RequestAborted) = (new System.IO.MemoryStream(body), body.Length, "application/json", hangsUp.Token);
                });
            }
            steps.OnReach = null;
            Assert.Equal((whileRound1IsMade ? 1 : 0, whileRound1IsMade), (made, FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId)));
            // Dropped, it may be asked again at any time, unlike one refused for want of a place. Among those neither it nor a kept one is
            // remembered: past a leader's limit there, its oldest is forgotten.
            Assert.Equal(whileRound1IsMade, FrostSessionStorage.DkgStartWasSeen(start.SessionId, owner.Address, TimeUtil.GetTime() + 2 * FrostSessionStorage.DKG_FEE_ASKED_SECONDS));
            Assert.Equal(0, FrostSessionStorage.DkgStartsAskedForFeeCount);
            await Taken(server, start); // its sender, asking again, has it
            Assert.Equal(0, FrostSessionStorage.DkgStartsAskedForFeeCount);
            Assert.Empty(FrostSessionStorage.SignersOfDkgStartAskedForFee(start.SessionId, owner.Address));
        }

        /// <summary>
        /// A copy of the start with other content, without its full signature, came first and holds a session. The start is given up while it is
        /// worked on, or before anything is known of it: nothing of it stays, whether the copy's session or its own is held by the time the
        /// message that gives it up is checked.
        /// </summary>
        [Theory]
        [InlineData("before-note", false)]
        [InlineData("before-note", true)]
        [InlineData("past-open-check", true)]
        public async Task AStartGivenUp_WhileItReplacesACopy_IsNotKept(string step, bool replacedMeanwhile)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var copy = UnsignedStart(Guid.NewGuid().ToString(), FrostDkgAttestation.NewContractUid(owner.Address), owner);
            var start = JsonConvert.DeserializeObject<FrostDKGStartRequest>(JsonConvert.SerializeObject(copy))!;
            start.BodySignature = SignedBy(owner, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            copy.RequiredThreshold = 60;
            Assert.Equal(HttpStatusCode.OK, (await TryStart(server, ForwardedFrom, copy)).Status);
            steps.Hold(step, 2);
            var started = Task.Run(() => TryStart(server, StartedFrom, start));
            await steps.Reached(step, 2);
            var once = 0;
            if (replacedMeanwhile)
                FrostSignatureChecks.NowMs = () =>
                {
                    if (Interlocked.Exchange(ref once, 1) == 0)
                    {
                        steps.Release(step, 2);
                        SpinWait.SpinUntil(() => started.IsCompleted, TimeSpan.FromSeconds(5));
                    }
                    return checks.Now;
                };
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, m => SignedBy(owner, m)))).Status);
            if (!replacedMeanwhile) steps.Release(step, 2);
            Assert.Equal(replacedMeanwhile, (await started).Status == HttpStatusCode.OK);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
            Assert.NotEqual(HttpStatusCode.OK, (await TryStart(server, ForwardedFrom, start)).Status);
        }

        public enum FormersStart { InWork, Refused }

        /// <summary>
        /// Under an id without a coordinator's tag, one that the owner delegated another creation to before puts a start of its own. While that is
        /// worked on, or was refused, its word gives up what it signed: not the ceremony of the creation's coordinator under the same id, nor
        /// the place kept for it. And the coordinator's own word is taken, whoever came first.
        /// </summary>
        [Theory]
        [InlineData(FormersStart.InWork)]
        [InlineData(FormersStart.Refused)]
        public async Task AFormerCoordinator_GivesUpOnlyItsOwn_AndTheCoordinatorAlwaysItsOwn(FormersStart formers)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var (start, coordinator) = PlainIdStart(owner);
            var (its, former) = AFormersStart(start, owner);

            Task<(HttpStatusCode Status, string Body)>? itsStart = null;
            if (formers == FormersStart.InWork)
            {
                steps.Hold("before-note", 1);
                itsStart = Task.Run(() => TryStart(server, ForwardedFrom, its));
                await steps.Reached("before-note", 1);
            }
            else
            {
                room.Paid = 0M;
                var others = EveryPlaceTaken();
                await RefusedForTheFee(server, its);
                FrostSessionStorage.AbortDkg(others[0]);
                room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            }
            await Taken(server, start);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];

            foreach (var finished in new[] { false, true, true }) // the last one a copy
                Assert.Equal((HttpStatusCode.OK, false), ((await Abort(server, Told(its, former.Sign, finished))).Status, session.IsAborted));
            Assert.Single(KeptPlaces());

            Assert.Equal(HttpStatusCode.OK, (await Abort(server, Told(start, coordinator.Sign, finished: false))).Status);
            Assert.True(session.IsAborted);
            Assert.Single(KeptPlaces());
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, Told(start, coordinator.Sign, finished: true))).Status);
            Assert.Empty(KeptPlaces());
            if (itsStart != null) { steps.Release("before-note", 1); Assert.NotEqual(HttpStatusCode.OK, (await itsStart).Status); }
        }

        /// <summary>A start of its own that a coordinator the owner delegated another creation to before makes under the id of <paramref name="of"/>.</summary>
        private (FrostDKGStartRequest Start, FrostCoordinatorKey Former) AFormersStart(FrostDKGStartRequest of, V owner)
        {
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var former = FrostCoordinatorKeys.NewFor(uid)!;
            var its = JsonConvert.DeserializeObject<FrostDKGStartRequest>(JsonConvert.SerializeObject(of))!;
            (its.SmartContractUID, its.CoordinatorAddress) = (uid, former.Address);
            its.DelegationSignature = SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName, uid, former.Address));
            its.BodySignature = former.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(its)));
            return (its, former);
        }

        /// <summary>
        /// A former coordinator signs one message after another for its own start, until no more of its own are checked: those of another former
        /// one, of the creation's coordinator and of its owner are checked all the same, while the ceremony is under way and once it has finished.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task AFormerCoordinatorsMessages_UseNothingOfTheCoordinatorsCount(bool finished, bool ownersWord)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var (start, coordinator) = PlainIdStart(owner);
            var (its, former) = AFormersStart(start, owner);
            var (another, anotherFormer) = AFormersStart(start, owner);
            var others = EveryPlaceTaken();
            await RefusedForTheFee(server, another);
            FrostSessionStorage.AbortDkg(others[0]);
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            await Taken(server, start);
            using var inWork = FrostSessionStorage.WorkOnDkgStart(its.SessionId, owner.Address, former.Address);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            session.IsCompleted = finished;

            var now = TimeUtil.GetTime();
            string At(FrostDKGStartRequest of, Func<string, string> sign, int secondsAgo) => JsonConvert.SerializeObject(new FrostDKGAbortRequest
            {
                SessionId = of.SessionId, LeaderAddress = of.LeaderAddress, Timestamp = now - secondsAgo, Finished = finished,
                LeaderSignature = sign(FrostDKGAbortRequest.Message(of.SessionId, of.LeaderAddress, now - secondsAgo, finished ? Globals.ValidatorAddress : null)),
            });
            var itsCount = finished ? FrostSignatureChecks.FinishedResultChecksAMinute : FrostSignatureChecks.ChecksPerSessionSignerAMinute;
            var first = At(its, former.Sign, 0);
            for (var i = 0; i < itsCount; i++)
                Assert.Equal(HttpStatusCode.OK, (await SendFrom(server, ForwardedFrom, "POST", "/frost/dkg/abort", body: i == 0 ? first : At(its, former.Sign, i))).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, ForwardedFrom, "POST", "/frost/dkg/abort", body: At(its, former.Sign, itsCount))).Status);
            // While the ceremony is under way a copy of a message is known by the count it was made in, and not checked again.
            if (!finished) Assert.Equal(HttpStatusCode.OK, (await SendFrom(server, ForwardedFrom, "POST", "/frost/dkg/abort", body: first)).Status);
            Assert.Equal(HttpStatusCode.OK, (await SendFrom(server, ForwardedFrom, "POST", "/frost/dkg/abort", body: At(another, anotherFormer.Sign, 0))).Status);
            Assert.False(session.IsAborted);
            Assert.Single(KeptPlaces());

            Assert.Equal(HttpStatusCode.OK, (await Abort(server, At(start, ownersWord ? m => SignedBy(owner, m) : coordinator.Sign, 0))).Status);
            Assert.Equal((!finished, finished ? 0 : 1), (session.IsAborted, KeptPlaces().Count()));
        }

        /// <summary>
        /// A former coordinator opened the id of a creation that the owner's own node leads, before the owner's start came, and reads its session's
        /// result until no more of its reads are checked: the owner's word is checked all the same, and ends that session. Where the owner's own reads
        /// used its count, its word is not checked, and its address is not charged with one that did not verify.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnOwnersWord_IsChecked_UnlessItsOwnReadsLeaveNoCheck(bool openedByAFormerOne)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var (start, sign) = NextStart(false, owner);
            start.Network = VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName;
            var (its, former) = AFormersStart(start, owner);
            await Taken(server, openedByAFormerOne ? its : start);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            var (reader, signs) = openedByAFormerOne ? (former.Address, former.Sign) : (owner.Address, sign);
            Assert.Equal(reader, session.ContentSigner ?? session.LeaderAddress);
            var (now, asks) = (TimeUtil.GetTime(), 0);
            while ((await SendFrom(server, ForwardedFrom, "GET", $"/frost/dkg/result/{start.SessionId}", FreshResultReadBy(reader, signs, start.SessionId, now - asks))).Status != HttpStatusCode.TooManyRequests)
                Assert.True(++asks <= FrostSignatureChecks.ChecksPerSessionSignerAMinute);
            Assert.Equal(openedByAFormerOne ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests, (await Abort(server, AbortOf(start, sign))).Status);
            Assert.Equal(openedByAFormerOne, session.IsAborted);
            Assert.Equal((0, 0), (FrostSignatureChecks.FailedForTests("own:" + StartedFrom), FrostSignatureChecks.FailedForTests("net:" + RemoteIp.Group(IPAddress.Parse(StartedFrom)))));
        }

        /// <summary>
        /// A former coordinator opened the id of a creation that another one coordinates, and used its own count. The coordinator, whose start is
        /// refused as used, gives it up: that is refused once and for all, so that it is not sent again and charged to its address each time, and
        /// its next start is taken.
        /// </summary>
        [Fact]
        public async Task ACoordinatorsWord_IsNotAskedForAgain_WhereAFormerOneOpenedTheIdAndHasNoChecksLeft()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            var (start, sign) = NextStart(true, owner);
            start.Network = VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName;
            var (its, former) = AFormersStart(start, owner);
            Assert.Equal(HttpStatusCode.OK, (await TryStart(server, ForwardedFrom, its)).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await TryStart(server, StartedFrom, start)).Status);
            var (now, asks) = (TimeUtil.GetTime(), 0);
            while ((await SendFrom(server, ForwardedFrom, "GET", $"/frost/dkg/result/{its.SessionId}", FreshResultReadBy(former.Address, former.Sign, its.SessionId, now - asks))).Status != HttpStatusCode.TooManyRequests)
                Assert.True(++asks <= FrostSignatureChecks.ChecksPerSessionSignerAMinute);
            // As the coordinator sends it (SendRetryingBusy): three times at most, and again only where the validator is busy.
            var answers = new List<HttpStatusCode>();
            do answers.Add((await Abort(server, AbortOf(start, sign))).Status);
            while (answers.Count < 3 && answers[^1] is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable);
            var (status, body) = await TryStart(server, StartedFrom, NextStart(true, owner).Start);
            Assert.True(status == HttpStatusCode.OK, $"{string.Join(", ", answers)}; the next start: {body}");
            Assert.Equal(new[] { HttpStatusCode.Forbidden }, answers);
            Assert.Equal(1, FrostSignatureChecks.FailedForTests("net:" + RemoteIp.Group(IPAddress.Parse(StartedFrom))));
        }

        /// <summary>
        /// A failed attempt is given up at a validator that had finished it: no check is left there for its coordinator, though one is for an
        /// owner that is itself a bonded validator, and for another such one with a start of its own under the id. The coordinator's address is
        /// not charged with a message that did not verify.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AFinishedAttemptGivenUp_IsNotChargedToItsCoordinatorsAddress(bool anothersStart)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            Assert.True(FrostConnectionLimits.HoldsLockedBond(owner.Address));
            using var room = new FewPlaces(owner.Address);
            var (start, sign) = NextStart(true, owner);
            await Taken(server, start);
            FrostSessionStorage.DKGSessions[start.SessionId].IsCompleted = true;
            Assert.True(FrostConnectionLimits.HoldsLockedBond(Holder.Address));
            using var inWork = anothersStart ? FrostSessionStorage.WorkOnDkgStart(start.SessionId, owner.Address, Holder.Address) : null;
            for (var i = 0; i < 2 * FrostSignatureChecks.FailuresPerAddressAMinute; i++)
                Assert.Equal(HttpStatusCode.TooManyRequests, (await Abort(server, AbortOf(start, sign))).Status);
            Assert.Equal((0, 0), (FrostSignatureChecks.FailedForTests("own:" + StartedFrom), FrostSignatureChecks.FailedForTests("net:" + RemoteIp.Group(IPAddress.Parse(StartedFrom)))));
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, Told(start, sign, finished: true))).Status);
        }

        /// <summary>The same, both starts still worked on: the coordinator gives its own up, though the other came first.</summary>
        [Fact]
        public async Task ACoordinatorsStartInWork_IsGivenUp_ThoughAFormerOnesCameFirst()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);
            using var steps = new StartSteps();
            var (start, coordinator) = PlainIdStart(owner);
            using var formers = FrostSessionStorage.WorkOnDkgStart(start.SessionId, owner.Address, Holder.Address);
            steps.Hold("before-note", 1);
            var started = Task.Run(() => TryStart(server, StartedFrom, start));
            await steps.Reached("before-note", 1);
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, coordinator.Sign))).Status);
            steps.Release("before-note", 1);
            Assert.NotEqual(HttpStatusCode.OK, (await started).Status);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
        }

        /// <summary>
        /// The coordinator's own start, sent to this validator's own route: the answer says that it keeps places, a repeated start's and a refusal's too.
        /// Asked for a place beside an attempt, one that takes the start had room, whether or not it says that it keeps places.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task TheCoordinator_IsToldThatPlacesAreKept(bool older, bool full)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            if (full) OthersTakeEveryFreePlace();
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var signed = new PreSignedLeaderAuth { Coordinator = FrostCoordinatorKeys.NewFor(uid) };
            var from = DelegatedStart(uid, owner, signed.Coordinator!, sessionId: FrostDkgLeaderAuth.NewSessionId(owner.Address));
            (signed.SessionId, signed.ContractUid, signed.StartTimestamp, signed.StartSignature, signed.DelegationSignature) = (from.SessionId, uid, from.Timestamp, from.LeaderSignature, from.DelegationSignature);
            var validators = Signers.Select(s => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = "45.33.0.7" }).ToList();
            var prior = FrostMPCService.SigningHttpForTests;
            try
            {
                FrostMPCService.SigningHttpForTests = new HttpClient(new ToTheServer(server, older));
                for (var sent = 0; sent < 2; sent++)
                {
                    var (failed, attempt) = (new Dictionary<string, string>(), new FrostMPCService.DkgAttempt());
                    await FrostMPCService.BroadcastDKGStart(from.SessionId, uid, owner.Address, validators, 51, signed, failed, attempt: attempt);
                    _opened.Add(from.SessionId);
                    Assert.Equal(full ? validators.Count : 0, failed.Values.Count(why => why == FrostMPCService.PriorityFeeNeededFailure));
                    Assert.Equal(full ? validators.Count : 0, failed.Count);
                    Assert.Equal((older ? 0 : validators.Count, older || full ? 0 : validators.Count), (attempt.KeepPlaces.Count, attempt.TookPlace.Count));
                }
                var (beside, last) = (new FrostMPCService.DkgAttempt(), validators.Last());
                await FrostMPCService.HoldPlaces(from.SessionId, uid, owner.Address, validators.SkipLast(1).ToList(), new List<VBTCValidator> { last }, 51, signed, beside)(false);
                Assert.Equal((older || full ? "" : last.ValidatorAddress, full ? "" : last.ValidatorAddress), (string.Join(",", beside.TookPlace), string.Join(",", beside.HadRoom)));
            }
            finally { FrostMPCService.SigningHttpForTests = prior; }
        }
    }
}
