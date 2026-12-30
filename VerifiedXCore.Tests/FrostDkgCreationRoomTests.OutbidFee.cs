using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An owner that paid the priority fee, and is outbid by the leaders holding a full room's places, was told only that the room is
    /// full. It is told the fee that would win a place now: by the validator, by the ceremony's status, and paid only when the owner begins
    /// the creation again with it. Never by itself: a ceremony left to itself pays the priority fee at the most, and not even that where it
    /// would not win a place.
    /// </summary>
    public partial class FrostDkgCreationRoomTests
    {
        /// <summary>The fee named is the least, in its steps, that takes a place, whatever the room looks like: rooms made at random.</summary>
        [Fact]
        public void TheFeeNamed_TakesAPlace_AndAStepLessDoesNot()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var now = TimeUtil.GetTime();
            var random = new Random(1041);
            var (named, evenWins) = (0, 0);
            for (var round = 0; round < 3_000; round++)
            {
                var leaders = Enumerable.Range(0, random.Next(1, 5)).Select(i => "xRival" + i).ToList();
                var tickets = leaders.ToDictionary(l => l, _ => random.Next(4) switch { 0 => random.Next(0, 8), 1 => random.Next(0, 800) / 100M, _ => random.Next(0, 800_000_000) / 100_000_000M });
                var balances = leaders.ToDictionary(l => l, _ => random.Next(3) == 0 ? 1_000_000M : random.Next(0, 5_000) / 10M);
                var sessions = leaders.SelectMany(l => Enumerable.Range(0, random.Next(1, 5)).Select(_ => l)).Concat(Enumerable.Repeat("xOwner", random.Next(0, 4)))
                    .Select(l => new DKGSession { SessionId = Guid.NewGuid().ToString(), LeaderAddress = l, StartTimestamp = now, LastProgressTimestamp = now }).ToList();
                var (paid, holds) = (random.Next(3) == 0 ? 0M : random.Next(0, 500) / 100M, random.Next(0, 6_000) / 10M);
                DKGSession? TakenWith(decimal fees) => FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner",
                    a => a == "xOwner" ? holds - Math.Max(0M, fees - paid) : balances[a], a => a == "xOwner" ? fees : tickets[a]);
                if (TakenWith(paid) != null) continue;                                                      // not refused

                var (why, wins) = FrostSessionStorage.DkgFullRoomRefusal(sessions, now, "xOwner", a => a == "xOwner" ? paid : tickets[a], a => a == "xOwner" ? holds : balances[a]);
                Assert.NotNull(wins);
                Assert.Contains($" {wins} VFX in fees", why);
                Assert.Equal(paid < 1M * (sessions.Count(s => s.LeaderAddress == "xOwner") + 1), why.StartsWith(DkgPriorityFee.Marker));
                Assert.True(TakenWith(wins!.Value) != null, $"round {round}: {wins} wins no place");
                Assert.Equal(wins, Math.Round(wins.Value, 2));
                if (wins - FrostSessionStorage.DkgFeeStep >= paid) Assert.True(TakenWith(wins.Value - FrostSessionStorage.DkgFeeStep) == null, $"round {round}: less than {wins} wins one");
                named++;
                if (wins.Value % 1M == 0M) evenWins++;
            }
            Assert.True(named > 500 && evenWins > 50, $"{named} {evenWins}");

            // Every place held by the owner itself: no fee takes one, and none is named.
            var own = Enumerable.Range(0, 3).Select(_ => new DKGSession { SessionId = Guid.NewGuid().ToString(), LeaderAddress = "xOwner", StartTimestamp = now, LastProgressTimestamp = now }).ToList();
            var (told, fee) = FrostSessionStorage.DkgFullRoomRefusal(own, now, "xOwner", _ => 50M, _ => 1M);
            Assert.Equal((FrostSessionStorage.DkgRoomFullReason, (decimal?)null), (told, fee));
        }

        /// <summary>
        /// Through /frost/dkg/start: every place is held by leaders that paid the priority fee and hold far more. An owner that paid it too is
        /// told the fee that wins a place, without being asked to pay (an earlier version's coordinator pays when asked); having paid
        /// that, it gets the place. One that paid nothing is asked for the fee, and told that fee. Other refusals name none.
        /// </summary>
        [Fact]
        public async Task AFullRoom_TellsAnOutbidLeaderTheFeeThatWins_AndLetsItInWithThatFee()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var client = await Participant();
            FrostSessionStorage.DKGSessions.Clear();
            var fillers = new List<DKGSession>();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS; i++)
            {
                Holds("xRival" + i, 1_000_000M);
                fillers.Add(Place("xRival" + i, $"10.{i / 200}.{i % 200}.0/24"));
            }
            var owner = NewKey();
            Holds(owner.Address, 5_000M);
            var paid = 1M;
            async Task<JObject> Refused()
            {
                var (status, body) = await Post(client, StartBy(owner));
                Assert.Equal(HttpStatusCode.TooManyRequests, status);
                return JObject.Parse(body);
            }
            try
            {
                FrostSessionStorage.TicketFeesForTests = a => a == owner.Address ? paid : 1M;
                var outbid = await Refused();
                Assert.Equal(1.01M, (decimal)outbid["PriorityFeeThatWins"]!);
                Assert.DoesNotContain(DkgPriorityFee.Marker, (string)outbid["Message"]!);
                Assert.Contains("1.01 VFX in fees over the last 50 blocks would win one", (string)outbid["Message"]!);
                Assert.Equal(1.01M, FrostMPCService.FeeThatWinsIn(outbid.ToString()));

                paid = 0M;
                var asked = await Refused();
                Assert.StartsWith(DkgPriorityFee.Marker, (string)asked["Message"]!);
                Assert.Equal(1.01M, (decimal)asked["PriorityFeeThatWins"]!);

                // A refusal that no fee answers names none.
                paid = 1M;
                var old = StartBy(owner);
                old.Timestamp -= FrostSessionStorage.DKG_START_MAX_AGE_SECONDS + 60;
                old.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{old.SessionId}.{owner.Address}.{old.Timestamp}", owner.Key, owner.Pub);
                old.BodySignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(old)), owner.Key, owner.Pub);
                Assert.Null(FrostMPCService.FeeThatWinsIn((await Post(client, old)).Body));
                Assert.All(fillers, f => Assert.False(f.IsAborted));

                paid = 1.01M;
                var (taken, answer) = await Post(client, StartBy(owner));
                Assert.True(taken == HttpStatusCode.OK, answer);
                Assert.Single(fillers, f => f.IsAborted);
            }
            finally { FrostSessionStorage.TicketFeesForTests = null; }
        }

        /// <summary>What a validator's answer names is taken only as a fee that a leader could have to pay by this node's own blocks; anything else is as if none was named.</summary>
        [Theory]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":1.01}", 1.01)]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":2}", 2)]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":1.123456789}", 1.13)]                  // as an owner can choose it
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":14.01}", 14.01)]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":14.02}", 0)]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":1000000}", 0)]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":1e300}", 0)]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":0.5}", 0)]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":-3}", 0)]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":\"1.01\"}", 0)]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":null}", 0)]
        [InlineData("{\"Success\":false,\"Message\":\"m\",\"PriorityFeeThatWins\":{\"a\":[1]}}", 0)]
        [InlineData("{\"Success\":false,\"Message\":\"m\"}", 0)]                                              // an earlier version's
        [InlineData("[1.01]", 0)]
        [InlineData("busy", 0)]
        [InlineData("", 0)]
        public void AValidatorsWord_IsTakenOnlyAsAFeeALeaderCouldHaveToPay(string answer, decimal taken)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            FrostSessionStorage.ForgetTicketFees();
            Assert.Equal(taken == 0M ? (decimal?)null : taken, FrostMPCService.FeeThatWinsIn(answer));
        }

        /// <summary>
        /// The coordinator of an owner's creation among 20 validators, 15 of which it needs. The first of each kind named in
        /// <paramref name="outbid"/> say the fee that wins a place there; once the owner's fee is mined, those it is enough for take part.
        /// </summary>
        private static async Task<(FrostMPCService.FrostDkgRun Run, int Paid)> Create(decimal? priorityFee, (int Count, decimal Wins)[] outbid, int failing = 0,
            decimal paidBefore = 0M, bool canPay = true, int sessions = 0, bool aloneSigned = false, Func<bool>? stillWanted = null, int refuseAnyway = 0)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var wins = outbid.SelectMany(o => Enumerable.Repeat(o.Wins, o.Count)).Select((fee, i) => (validators[i].ValidatorAddress, fee)).ToDictionary(o => o.ValidatorAddress, o => o.fee);
            var fails = validators.TakeLast(failing).Select(v => v.ValidatorAddress).ToHashSet();
            var (ticket, times, attempts) = (paidBefore, 0, 0);
            FrostSessionStorage.TicketFeesForTests = a => a == "xOwner" ? ticket : 0M;
            FrostMPCService.RecentDkgFailures.Clear();
            FrostMPCService.UnshownDkgFailures.Clear();
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "places full" };
                attempts++;
                foreach (var a in participants.Select(p => p.ValidatorAddress))
                {
                    if (fails.Contains(a)) attempt.Failed[a] = "did not answer the DKG start";
                    if (!wins.TryGetValue(a, out var fee) || (fee <= ticket && attempts > refuseAnyway)) continue;
                    attempt.Failed[a] = ticket < 1M ? FrostMPCService.PriorityFeeNeededFailure : "refused the DKG start (HTTP 429)";
                    attempt.Busy.Add(a);
                    attempt.FeeThatWins[a] = fee;
                }
                if (attempt.Failed.Count == 0) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() };
                return Task.FromResult(attempt);
            };
            try
            {
                var key = aloneSigned || sessions == 0 ? null : FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString());
                var auths = sessions == 0 ? null : Enumerable.Range(0, sessions).Select(_ => new PreSignedLeaderAuth { SessionId = Guid.NewGuid().ToString(), StartSignature = "s", StartTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Coordinator = key }).ToList();
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", validators, 51, preSignedAuths: auths,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable",
                    payPriorityFee: () =>
                    {
                        times++;
                        if (canPay) ticket = priorityFee is > 1M ? Math.Max(ticket, priorityFee.Value) : ticket + 1M;
                        return Task.FromResult(canPay);
                    }, stillWanted: stillWanted, priorityFee: priorityFee);
                return (run, times);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; FrostSessionStorage.TicketFeesForTests = null; FrostMPCService.UnshownDkgFailures.Clear(); }
        }

        /// <summary>
        /// Outbid where the floor needs them: the creation ends, names the least fee it would have completed with, and completes when begun again
        /// with it. The priority fee is not paid where it would not win a place; more than it only when the owner chose to.
        /// </summary>
        [Theory]
        [InlineData(0, 0)]       // it paid nothing: 1 VFX is asked for, and would not be enough
        [InlineData(1, 0)]       // it paid the priority fee before
        [InlineData(1, 2)]       // and some fail besides
        public async Task ACreationOutbidWhereItNeedsPlaces_NamesTheLeastFeeItCompletesWith(decimal paidBefore, int failing)
        {
            // 5 can be spared: without those that fail, 3 (or 5) more of the 8 outbid are needed, those that ask least first.
            var outbid = new[] { (2, 1.01M), (2, 2.5M), (4, 7M) };
            var enough = failing == 0 ? 2.5M : 7M;
            var (run, paid) = await Create(null, outbid, failing, paidBefore);
            Assert.Null(run.Result);
            Assert.Equal(0, paid);
            Assert.Equal(enough, run.PriorityFeeThatWins);
            Assert.Contains($"a priority fee of {enough} VFX would have won it places", run.Error);
            Assert.Equal(paidBefore > 0M, run.Error!.Contains("1 VFX of it is paid and still counts"));
            Assert.Contains("nothing is paid above 1 VFX unless its owner chooses to", run.Error);

            // One step less does not complete it, and is not paid for nothing.
            (run, paid) = await Create(enough - 0.01M, outbid, failing);
            Assert.Null(run.Result);
            Assert.Equal((0, enough), (paid, run.PriorityFeeThatWins));

            (run, paid) = await Create(enough, outbid, failing, paidBefore);
            Assert.True(run.Result != null, run.Error);
            Assert.Equal(1, paid);
            Assert.Null(run.PriorityFeeThatWins);
            Assert.DoesNotContain(run.Result!.ParticipantAddresses, a => run.Excluded.ContainsKey(a));
        }

        /// <summary>
        /// None is named where no fee would have completed the creation, where it completes without those outbid, and for a ceremony cancelled.
        /// </summary>
        [Fact]
        public async Task NoFeeIsNamed_WhereNoneWouldHaveCompletedTheCreation()
        {
            var (run, paid) = await Create(null, new[] { (6, 3M) }, failing: 6, paidBefore: 1M);              // too many fail besides
            Assert.Equal((false, (decimal?)null, 0), (run.Result != null, run.PriorityFeeThatWins, paid));
            Assert.DoesNotContain("priority fee", run.Error);

            (run, paid) = await Create(null, new[] { (5, 3M) }, paidBefore: 1M);                              // spared
            Assert.Equal((true, (decimal?)null, 0), (run.Result != null, run.PriorityFeeThatWins, paid));
            Assert.Null(run.Error);

            var asks = 0;
            (run, paid) = await Create(null, new[] { (6, 3M) }, paidBefore: 1M, stillWanted: () => ++asks < 3);
            Assert.Equal((false, (decimal?)null, 0), (run.Result != null, run.PriorityFeeThatWins, paid));
            Assert.Equal("The ceremony was cancelled.", run.Error);

            // Most of those outbid ask far more: what the others ask is named, as they are enough.
            (run, paid) = await Create(null, new[] { (5, 14.01M), (3, 1.01M) }, paidBefore: 1M);
            Assert.Equal((false, (decimal?)1.01M, 0), (run.Result != null, run.PriorityFeeThatWins, paid));
        }

        /// <summary>
        /// The fee an owner chose is paid once: at the start it needs it, whether the validators ask for it or only say that a higher one wins; and
        /// not where it could not be paid, nor for starts it signed alone (no fee wins a place for those), nor where they can be spared.
        /// </summary>
        [Fact]
        public async Task TheFeeAnOwnerChose_IsPaidOnce_AndOnlyWhereItIsNeededAndWins()
        {
            var (run, paid) = await Create(3M, new[] { (6, 3M) });
            Assert.Equal((true, 1), (run.Result != null, paid));
            Assert.Equal(20, run.Result!.ParticipantAddresses.Count);

            (run, paid) = await Create(3M, new[] { (5, 3M) });
            Assert.Equal((true, 0), (run.Result != null, paid));

            (run, paid) = await Create(3M, new[] { (6, 3M) }, canPay: false);
            Assert.Equal((false, 1, (decimal?)3M), (run.Result != null, paid, run.PriorityFeeThatWins));
            Assert.Contains("The priority fee of 3 VFX was to be paid, and was not in time", run.Error);
            Assert.DoesNotContain("begin the creation again", run.Error);

            // Validators that a fee the owner paid already is enough for refuse all the same: the higher one it agreed to is kept.
            (run, paid) = await Create(5M, new[] { (6, 1M) }, paidBefore: 1M, refuseAnyway: 1);
            Assert.Equal((true, 0), (run.Result != null, paid));

            (run, paid) = await Create(3M, new[] { (6, 3M) }, paidBefore: 1M, sessions: 6, aloneSigned: true);
            Assert.Equal((false, 0), (run.Result != null, paid));

            // Left to itself it pays the priority fee where that wins, as before.
            (run, paid) = await Create(null, new[] { (6, 1M) });
            Assert.Equal((true, 1), (run.Result != null, paid));
        }

        /// <summary>
        /// The fee named is all an owner is to have paid, as validators count it, and told so with what counts of it already. One above what an
        /// owner can choose is named as well, as that.
        /// </summary>
        [Fact]
        public async Task TheFeeNamed_IsWhatValidatorsCountInAll_AndIsNamedHoweverHighItIs()
        {
            var (run, _) = await Create(null, new[] { (6, 5.01M) }, paidBefore: 5M);
            Assert.Equal(5.01M, run.PriorityFeeThatWins);
            Assert.Contains("5.01 VFX would have won it places there; 5 VFX of it is paid and still counts", run.Error);

            (run, _) = await Create(null, new[] { (6, 20.5M) }, paidBefore: 19M);
            Assert.Equal(20.5M, run.PriorityFeeThatWins);
            Assert.Contains("more than the 20 VFX an owner can choose", run.Error);
            Assert.DoesNotContain("begin the creation again", run.Error);
        }

        /// <summary>
        /// Few signed sessions, where some validators ask for what the fee pays and others that are needed too for more: nothing is paid, as it would
        /// not complete the creation, and what would is named. A fee signed with no session left to run with it: that is said.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(6)]
        [InlineData(64)]
        public async Task NoFeeIsPaid_WhereValidatorsTheFloorNeedsAskForMore(int sessions)
        {
            var (run, paid) = await Create(null, new[] { (6, 1M), (6, 3M) }, sessions: sessions);
            Assert.Equal((false, 0, (decimal?)3M), (run.Result != null, paid, run.PriorityFeeThatWins));
            (run, paid) = await Create(10M, new[] { (6, 1M), (6, 12M) }, sessions: sessions);
            Assert.Equal((false, 0, (decimal?)12M), (run.Result != null, paid, run.PriorityFeeThatWins));

            (run, paid) = await Create(null, new[] { (6, 1M) }, sessions: sessions);
            Assert.Equal((sessions > 1, sessions > 1 ? 1 : 0), (run.Result != null, paid));
            if (sessions == 1) Assert.Contains("no attempt was left to run with it", run.Error);
        }

        /// <summary>
        /// A validator that took the start and then gave the place away names no fee with that answer: the fee it named before stands, and where it
        /// named none, the owner is told that a higher fee may keep the places. One dropped earlier that the owner's fee is enough for counts
        /// as won. A re-key, and a start its owner signed alone, are told of no fee: none keeps their places.
        /// </summary>
        [Theory]
        [InlineData("named, then taken and given away", 1.51)]
        [InlineData("named, then refused without a fee", 1.51)]
        [InlineData("given away each time", 0)]
        [InlineData("given away at the last session", 0)]
        [InlineData("given away at the last session, the chosen fee paid before", 0)]
        [InlineData("named, paid, then taken and given away", 0)]
        [InlineData("given away, signed by its owner alone", -1)]
        [InlineData("given away, a re-key", -1)]
        [InlineData("another is a block behind and dropped", 1.5)]
        [InlineData("given away, and another names more", 5)]
        [InlineData("given away, and the fee could not be paid", 0)]
        [InlineData("given away, then named for more, and the fee could not be paid", 5)]
        [InlineData("given away, no fee signed", 0)]
        [InlineData("given away for more than an owner can choose", 0)]
        [InlineData("given away, what was paid counts no more, for more than an owner can choose", 0)]
        public async Task AnOwnerOutbidWhileItsCeremonyRuns_IsToldSo(string how, decimal named)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var validators = Enumerable.Range(0, 10).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var key = FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString());
            var alone = how.EndsWith("alone");
            var (none, rekey) = (how.EndsWith("no fee signed"), how.EndsWith("re-key"));
            var sessions = how.Contains("last session") || alone || none ? Enumerable.Range(0, how.Contains("last session") ? 1 : 3).Select(_ => new PreSignedLeaderAuth { SessionId = Guid.NewGuid().ToString(), StartSignature = "s", StartTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Coordinator = alone ? null : key }).ToList() : null;
            var attempts = 0;
            var (most, unpaid) = (how.EndsWith("can choose"), how.EndsWith("could not be paid"));
            var (lapsed, sent, paidBefore) = (how.Contains("counts no more"), false, how.EndsWith("paid before"));
            FrostSessionStorage.TicketFeesForTests = _ => paidBefore ? 3M : most ? (lapsed ? 0M : DkgPriorityFee.Most) : unpaid || none ? 0M : 1M;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                attempts++;
                var attempt = new FrostMPCService.DkgAttempt { Error = "e" };
                void Outbid(string a, string reason, decimal? fee, bool lost = false)
                {
                    if (participants.All(p => p.ValidatorAddress != a)) return;
                    attempt.Failed[a] = reason;
                    attempt.Busy.Add(a);
                    if (lost) attempt.LostPlace.Add(a);
                    if (fee != null) attempt.FeeThatWins[a] = fee.Value;
                }
                if (how.StartsWith("another"))
                {
                    Outbid("xV00", FrostMPCService.PriorityFeeNeededFailure, 1M);
                    Outbid("xV01", "refused the DKG start (HTTP 429)", 1.5M);
                }
                else if (how.StartsWith("named, paid") && attempts == 1) Outbid("xV00", FrostMPCService.PriorityFeeNeededFailure, 1M);
                else if (how.StartsWith("named") && attempts == 1) Outbid("xV00", "refused the DKG start (HTTP 429)", 1.51M);
                else if (how.EndsWith("without a fee")) Outbid("xV00", "refused the DKG start (HTTP 429)", null);
                else
                {
                    Outbid("xV00", "did not provide a Round 1 commitment (HTTP 404)", null, lost: true);
                    if (how.EndsWith("names more")) Outbid("xV01", "refused the DKG start (HTTP 429)", 5M);
                    if (how.Contains("then named for more") && attempts > 2)
                    {
                        attempt.LostPlace.Clear();
                        attempt.FeeThatWins["xV00"] = 5M;
                    }
                }
                return Task.FromResult(attempt);
            };
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", validators, 51, preSignedAuths: sessions,
                    participantShortfall: n => n >= 10 ? null : $"Only {n} validator(s) are reachable", payPriorityFee: none || rekey ? null : () => { sent = true; return Task.FromResult(!unpaid); }, priorityFee: most ? DkgPriorityFee.Most : paidBefore ? 3M : null,
                    rekeyOf: rekey ? "vault" : null);
                Assert.Null(run.Result);
                Assert.Equal(named <= 0M ? (decimal?)null : named, run.PriorityFeeThatWins);
                if (named < 0M) Assert.DoesNotContain("priority fee", run.Error);
                else if (named > 0M) Assert.Contains($"a priority fee of {(how.EndsWith("names more") ? "at least " : "")}{named} VFX would have won", run.Error);
                else Assert.EndsWith(most ? "As much as an owner can choose was paid. Places cost less once fewer ceremonies run." : none ? "or hold more. A priority fee may keep them."
                    : unpaid ? "and it must be mined within a few blocks." : how.EndsWith("last session") ? "a web wallet's owner signs more sessions." : "or hold more. A higher priority fee may keep them.", run.Error);
                Assert.Equal(unpaid, run.Error!.Contains("The priority fee of 1 VFX was to be paid, and was not in time"));
                if (named > 0M) Assert.Contains("To pay that, begin the creation again with it", run.Error);
                Assert.Equal(how is not ("named, then refused without a fee" or "given away at the last session" or "given away at the last session, the chosen fee paid before" or "another is a block behind and dropped" or "given away, and another names more")
                    && !alone && !none && !rekey, sent);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; FrostSessionStorage.TicketFeesForTests = null; }
        }

        /// <summary>
        /// A validator that named more than the fee, and then took the start and gave the place away to leaders that paid, may keep it for the fee:
        /// it is paid, once, and the ceremony completes. Its earlier word does not keep the owner from it for every attempt there is.
        /// </summary>
        [Theory]
        [InlineData(null, 0)]
        [InlineData(null, 6)]
        [InlineData(2.0, 0)]
        [InlineData(2.0, 6)]
        public async Task AFeeNamedBeforeThePlaceWasGivenAway_DoesNotKeepTheFeeFromBeingPaid(double? chosen, int sessions)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var validators = Enumerable.Range(0, 10).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var key = FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString());
            var auths = sessions == 0 ? null : Enumerable.Range(0, sessions).Select(_ => new PreSignedLeaderAuth { SessionId = Guid.NewGuid().ToString(), StartSignature = "s", StartTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Coordinator = key }).ToList();
            var fee = (decimal?)chosen;
            var (paid, attempts) = (0, 0);
            FrostSessionStorage.TicketFeesForTests = _ => paid > 0 ? fee ?? 1M : 0M;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                attempts++;
                var attempt = new FrostMPCService.DkgAttempt { Error = "e" };
                if (paid > 0)
                {
                    attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() };
                    return Task.FromResult(attempt);
                }
                attempt.Failed["xV00"] = attempts == 1 ? FrostMPCService.PriorityFeeNeededFailure : "did not provide a Round 1 commitment (HTTP 404)";
                attempt.Busy.Add("xV00");
                if (attempts == 1) attempt.FeeThatWins["xV00"] = (fee ?? 1M) + 0.5M;
                else attempt.LostPlace.Add("xV00");
                return Task.FromResult(attempt);
            };
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", validators, 51, preSignedAuths: auths,
                    participantShortfall: n => n >= 10 ? null : $"Only {n} validator(s) are reachable", payPriorityFee: () => { paid++; return Task.FromResult(true); }, priorityFee: fee);
                Assert.Equal((true, 1, 3), (run.Result != null, paid, attempts));
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; FrostSessionStorage.TicketFeesForTests = null; }
        }

        /// <summary>
        /// What an owner paid that will count no more once a fee sent now is mined is no part of what it has: the fee is judged, named and told without
        /// it, on real blocks.
        /// </summary>
        [Theory]
        [InlineData(30, 1)]
        [InlineData(42, 0)]
        public async Task WhatStopsCountingSoon_IsNoPartOfWhatTheOwnerPaid(int blocksAgo, decimal counts)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var key = NewKey();
            Holds(key.Address, 100M);
            using var chain = new Miner(key.Address);
            Assert.True(await chain.Until(DkgPriorityFee.SendAndWaitAsync(SignedFee(key))));
            for (var i = 0; i < blocksAgo; i++) await chain.Mine();
            Assert.Equal(1M, FrostSessionStorage.LeaderTicketNow(key.Address));

            var validators = Enumerable.Range(0, 10).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var paid = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "e" };
                if (participants.Any(p => p.ValidatorAddress == "xV00"))
                {
                    attempt.Failed["xV00"] = "refused the DKG start (HTTP 429)";
                    attempt.Busy.Add("xV00");
                    attempt.FeeThatWins["xV00"] = 1.5M;
                }
                return Task.FromResult(attempt);
            };
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony("c", key.Address, validators, 51,
                    participantShortfall: n => n >= 10 ? null : $"Only {n} validator(s) are reachable", payPriorityFee: () => { paid++; return Task.FromResult(true); });
                Assert.Equal((0, (decimal?)1.5M), (paid, run.PriorityFeeThatWins));
                Assert.Equal(counts > 0M, run.Error!.Contains("VFX of it is paid and still counts"));
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>A fee is carried by transactions a block takes: they add up to it.</summary>
        [Fact]
        public void AFee_IsSplitIntoPartsBelowOneVfx_ThatAddUpToIt()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            foreach (var fee in Enumerable.Range(1, 2_000).Select(cents => cents / 100M).Concat(new[] { 1.00000001M, 1.98000001M, 19.99999999M, 0.00000001M }))
            {
                var parts = DkgPriorityFee.Split(fee);
                Assert.Equal(fee, parts.Sum());
                Assert.All(parts, part => Assert.True(part is > 0M and < 1M && decimal.Round(part, 8) == part, $"{fee}: {part}"));
                Assert.InRange(parts.Count, 1, DkgPriorityFee.MostTransactions);
            }
            Assert.Null(DkgPriorityFee.ChoiceRefusal(1M));
            Assert.Null(DkgPriorityFee.ChoiceRefusal(20M));
            Assert.NotNull(DkgPriorityFee.ChoiceRefusal(0.99M));
            Assert.NotNull(DkgPriorityFee.ChoiceRefusal(20.01M));
            Assert.NotNull(DkgPriorityFee.ChoiceRefusal(-1M));
            Assert.NotNull(DkgPriorityFee.ChoiceRefusal(1.000000001M));
        }

        /// <summary>
        /// A fee signed before it is sent: whatever its owner paid in the blocks that count, and however much of that has stopped counting by then,
        /// the first of its transactions that add up to what is missing come to no more than that, but for a step.
        /// </summary>
        [Fact]
        public void AFeeSignedBeforehand_IsCutWhereMoreOfItComesToBeMissing()
        {
            var random = new Random(1041);
            for (var round = 0; round < 5_000; round++)
            {
                var all = 1M + random.Next(1, 1_900) / 100M;
                var payments = random.Next(0, 41);                                                       // one in each of the forty blocks at the most
                var counts = new List<decimal> { 0M };
                for (var i = 0; i < payments; i++)
                    counts.Insert(0, counts[0] + (random.Next(3) switch { 0 => random.Next(1, 100_000) / 100_000_000M, 1 => random.Next(1, 100) / 100M, _ => random.Next(1, 2_000_000_000 / (payments * 10)) / 10_000_000M }));
                var parts = DkgPriorityFee.Shares(all, counts);
                Assert.Equal(all, parts.Sum());
                Assert.InRange(parts.Count, 1, DkgPriorityFee.MostTransactions);
                Assert.All(parts, part => Assert.True(part is >= DkgPriorityFee.LeastPerTransaction and < 1M && decimal.Round(part, 8) == part, $"{part}"));
                foreach (var missing in counts.Select(paid => all - paid).Where(missing => missing > 0M))
                {
                    var sent = 0M;
                    foreach (var part in parts) if (sent < missing) sent += part;
                    Assert.InRange(sent - missing, 0M, payments < 20 ? FrostSessionStorage.DkgFeeStep + DkgPriorityFee.LeastPerTransaction : DkgPriorityFee.MostPerTransaction);
                }
            }
        }

        /// <summary>
        /// What an owner's earlier fees count for falls while the creation it signed a fee for is under way: what is missing when the fee is sent is
        /// paid, and no more. They are 0.6 VFX, then an ordinary transaction's, then 0.4, in blocks of their own; it chose 2.
        /// </summary>
        [Theory]
        [InlineData("all count", 0.99999)]
        [InlineData("the first counts no more", 1.59999)]
        [InlineData("the ordinary one neither", 1.6)]
        [InlineData("none does", 2)]
        public async Task OfAFeeSignedBeforehand_OnlyWhatIsMissingWhenItIsSentIsPaid(string how, decimal missing)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var key = NewKey();
            Holds(key.Address, 100M);
            using var chain = new Miner(key.Address);
            foreach (var paid in new[] { 0.6M, 0.00001M, 0.4M })
            {
                await chain.Mine(true, Signed(new Transaction
                {
                    FromAddress = key.Address, ToAddress = key.Address, Amount = 0M.ToNormalizeDecimal(), Fee = paid, Nonce = chain.Mined.Count,
                    Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.TX,
                }, key));
                for (var i = 0; i < 3; i++) await chain.Mine();
            }
            var fee = SignedFee(key, 2M);
            Assert.Null(DkgPriorityFee.Refusal(fee, key.Address));
            decimal Counts() => FrostSessionStorage.LeaderTicketAhead(key.Address, DkgPriorityFee.MinedWithinBlocks);
            Assert.Equal(1.00001M, Counts());
            for (var i = 0; 2M - Counts() < missing; i++)
            {
                Assert.True(i < FrostSessionStorage.DkgTicketBlocks, how);
                await chain.Mine();
            }
            Assert.Equal(missing, 2M - Counts());
            var before = chain.Paid;
            Assert.True(await chain.Until(DkgPriorityFee.SendAndWaitAsync(fee)));
            Assert.InRange(chain.Paid - before, missing, missing + (how == "the ordinary one neither" ? FrostSessionStorage.DkgFeeStep : 0M));
        }

        /// <summary>
        /// How many of the owner's transactions, beside <paramref name="others"/>, a producer sees at once that reads the pool all the while
        /// <paramref name="work"/> goes on, until one is mined.
        /// </summary>
        private static async Task<(T Result, HashSet<int> Seen)> SeenInThePoolDuring<T>(string owner, Miner chain, IEnumerable<Transaction> others, Func<Task<T>> work)
        {
            var (seen, known, over) = (new HashSet<int>(), others.Select(t => t.Hash).ToHashSet(), false);
            var reads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = Task.Run(() =>
            {
                while (!Volatile.Read(ref over))
                {
                    var count = TransactionData.GetPool().Find(t => t.FromAddress == owner).Count(t => !known.Contains(t.Hash));
                    if (chain.Mined.Count == 0) seen.Add(count);                                             // a mined one leaves the pool by itself
                    reads.TrySetResult();
                }
            });
            await Task.WhenAny(reads.Task, reader);
            try { return (await work(), seen); }
            finally { Volatile.Write(ref over, true); await reader; }
        }

        /// <summary>
        /// The transactions a web wallet's owner signs come back as they were given, from a wallet that reads numbers as JavaScript does (no zeros at
        /// their end, no more digits than a double has): each is taken, before and from the height that asks for one spelling, whatever was paid before.
        /// </summary>
        [Theory]
        [InlineData(1, 0)]
        [InlineData(1, 1.0000061)]
        [InlineData(1.01, 1.0000061)]
        [InlineData(1.51, 1.0000061)]
        [InlineData(1.51, 0.30000000000000004)]
        [InlineData(5, 0)]
        [InlineData(20, 0)]
        [InlineData(20, 19.99995)]
        [InlineData(20, 25)]
        public async Task AFeeSignedInAWebWallet_IsTakenAsItReadsTheNumbers(decimal fee, double paidBefore)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var prior = (Globals.CanonicalInputHeight, Globals.FeeBelowOneVfxHeight);
            FrostSessionStorage.TicketFeesForTests = _ => decimal.Parse(paidBefore.ToString("R", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                Globals.FeeBelowOneVfxHeight = 0;
                foreach (var height in new[] { long.MaxValue, 0L })
                {
                    Globals.CanonicalInputHeight = height;
                    var key = NewKey();
                    Holds(key.Address, 100M);
                    var given = Newtonsoft.Json.Linq.JArray.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(DkgPriorityFee.Templates(key.Address, fee)));
                    Assert.All(given, tx => Assert.Equal(Newtonsoft.Json.Linq.JTokenType.Float, tx["Fee"]!.Type));
                    var signed = given.Select(tx => tx.ToObject<Transaction>()!).ToList();
                    foreach (var tx in signed)
                    {
                        if (tx.Fee < 0.001M) tx.Fee = decimal.Parse("1.0E-4", System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);  // as some write 0.0001
                        tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, key.Key, key.Pub);
                        DkgPriorityFee.Normalize(tx);
                    }
                    Assert.Null(DkgPriorityFee.Refusal(signed, key.Address));
                    Assert.Equal(fee, signed.Sum(tx => tx.Fee));
                    foreach (var tx in signed)
                    {
                        var (ok, why) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(tx);
                        Assert.True(ok, $"{tx.Fee}: {why}");
                    }
                }
            }
            finally { (Globals.CanonicalInputHeight, Globals.FeeBelowOneVfxHeight) = prior; FrostSessionStorage.TicketFeesForTests = null; }
        }

        /// <summary>
        /// A fee goes out whole, for one block, or not at all: not where one of its transactions is too old or not to be admitted, nor where only
        /// some could be paid because the rest is the owner's stake. As a web wallet's owner signed it, and from this wallet. Nor does a producer
        /// that reads the pool meanwhile ever see some of its transactions only.
        /// </summary>
        [Theory]
        [InlineData("", 20)]
        [InlineData("has a stake and enough beside it", 20)]
        [InlineData("has a stake and less than the fee beside it", 0)]
        [InlineData("one is too old", 0)]
        [InlineData("the pool takes only some", 0)]
        [InlineData("the pool has room for only some", 0)]
        [InlineData("a payment that waits leaves enough for only some", 0)]
        [InlineData("payments that wait take more than it holds", 0)]
        [InlineData("cancelled", 0)]
        [InlineData("cancelled while it is checked", 0)]
        public async Task AFee_IsSentWhole_OrNotAtAll(string how, decimal paid)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            foreach (var webWallet in new[] { true, false })
            {
                if (!webWallet && how == "one is too old") continue;                                         // signed as it is sent
                var key = NewKey();
                var stake = how.StartsWith("has a stake");
                var held = !stake ? 100M : VerifiedXCore.Services.ValidatorService.ValidatorRequiredAmount() + (how.Contains("enough") ? 20.5M : 19.5M);
                Holds(key.Address, held);
                if (!webWallet) AccountData.GetAccounts().InsertSafe(new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = key.Key.secret.ToString("x"), Balance = held });
                using var chain = new Miner(key.Address);
                var start = Globals.LastBlock.Height;
                var priorBonds = Globals.ValidatorBondHeight;
                if (stake)
                {
                    Globals.ValidatorBondHeight = 1;
                    DbContext.DB_BtcAttest.GetCollection<VerifiedXCore.Services.ValidatorBondRow>(VerifiedXCore.Services.ValidatorBond.Collection)
                        .Upsert(new VerifiedXCore.Services.ValidatorBondRow { Address = key.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
                }
                var fee = SignedFee(key, 20M);
                Assert.Equal(21, fee.Count);
                if (how == "one is too old") { fee[20].Timestamp -= Globals.MaxTxAgeSeconds + 60; Signed(fee[20], key); }
                Assert.Null(DkgPriorityFee.Refusal(fee, key.Address));
                // Forty of the owner's wait already: the pool takes no more than eleven others.
                var waiting = how != "the pool takes only some" ? new List<Transaction>() : Enumerable.Range(0, 40).Select(i => Signed(new Transaction
                {
                    FromAddress = key.Address, ToAddress = NewKey().Address, Amount = 0.1M, Fee = 0.00001M, Nonce = i, Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.TX,
                }, key)).ToList();
                foreach (var amount in how.StartsWith("a payment") ? new[] { 90M } : how.StartsWith("payments") ? new[] { 60M, 50M } : new decimal[0])
                    waiting.Add(Signed(new Transaction
                    {
                        FromAddress = key.Address, ToAddress = NewKey().Address, Amount = amount, Fee = 0.00001M, Nonce = 30 + waiting.Count, Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.TX,
                    }, key));
                foreach (var tx in waiting) TransactionData.GetPool().InsertSafe(tx);
                var full = how == "the pool has room for only some";
                if (full)
                    TransactionData.GetPool().InsertBulk(Enumerable.Range(0, Globals.MaxMempoolEntries - 10).Select(i => new Transaction
                    {
                        Hash = $"full{i}", FromAddress = $"xOther{i}", ToAddress = "xOthers", Amount = 1M, Fee = 1M, Timestamp = i, TransactionType = TransactionType.TX, TransactionRating = TransactionRating.A,
                    }));
                MempoolEvictionUtility.InvalidateAdmissionStats();
                HashSet<int> seen;
                try
                {
                    var asked = 0;
                    var wanted = () => how != "cancelled" && (how != "cancelled while it is checked" || asked++ == 0);
                    (var sent, seen) = await SeenInThePoolDuring(key.Address, chain, waiting, () =>
                    {
                        var work = webWallet ? DkgPriorityFee.SendAndWaitAsync(fee, stillWanted: wanted) : DkgPriorityFee.PayFromThisWalletAsync(key.Address, fee: 20M, stillWanted: wanted);
                        return waiting.Count > 0 || full ? work.WaitAsync(TimeSpan.FromMinutes(1)) : chain.Until(work);
                    });
                    Assert.Equal(paid > 0M, sent);
                }
                finally
                {
                    Globals.ValidatorBondHeight = priorBonds;
                    if (full) Assert.Equal(Globals.MaxMempoolEntries - 10, TransactionData.GetPool().DeleteManySafe(t => t.ToAddress == "xOthers"));
                    MempoolEvictionUtility.InvalidateAdmissionStats();
                }
                Assert.Contains(0, seen);
                Assert.All(seen, count => Assert.True(count == 0 || paid > 0M && count == 21, $"{count} of 21 seen in the pool"));
                Assert.Equal(waiting.Select(t => t.Hash).OrderBy(h => h), chain.Waiting().Select(t => t.Hash).OrderBy(h => h));
                foreach (var tx in waiting) TransactionData.GetPool().DeleteManySafe(t => t.Hash == tx.Hash);
                Assert.Equal(paid, chain.Paid);
                Assert.Empty(chain.Waiting());
                Assert.Equal(paid > 0M ? 1 : 0, Globals.LastBlock.Height - start);
                if (!webWallet) Assert.Equal(held - paid, AccountData.GetSingleAccount(key.Address)!.Balance);
            }
        }

        /// <summary>
        /// Of a fee its owner chose, what it paid in the last blocks is not paid again, whatever paid it, as validators count it all; what no longer
        /// counts soon is. The usual fee is asked for beside what was paid before.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OfAChosenFee_OnlyWhatIsMissingIsPaid(bool webWallet)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var key = NewKey();
            Holds(key.Address, 100M);
            if (!webWallet) AccountData.GetAccounts().InsertSafe(new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = key.Key.secret.ToString("x"), Balance = 100M });
            using var chain = new Miner(key.Address);
            async Task<decimal> Pays(decimal fee)
            {
                var before = chain.Paid;
                Assert.True(await chain.Until(webWallet ? DkgPriorityFee.SendAndWaitAsync(SignedFee(key, fee)) : DkgPriorityFee.PayFromThisWalletAsync(key.Address, fee: fee)));
                return chain.Paid - before;
            }
            Assert.Equal(1M, await Pays(1M));
            Assert.Equal(0.01M, await Pays(1.01M));
            var counts = chain.Paid;
            Assert.Equal(0M, await Pays(1.01M));
            Assert.Equal(1M, await Pays(1M));                                                            // another ceremony's
            Assert.Equal(counts + 1M, FrostSessionStorage.LeaderTicketNow(key.Address));

            // Forty blocks on, those fees count for no more than the time a new one may take to be mined.
            while (FrostSessionStorage.LeaderTicketAhead(key.Address, DkgPriorityFee.MinedWithinBlocks) > 0M) await chain.Mine();
            Assert.Equal(counts + 1M, FrostSessionStorage.LeaderTicketNow(key.Address));
            Assert.Equal(1.5M, await Pays(1.5M));

            // However little is missing, what is sent is a fee that a block takes.
            Assert.Equal(DkgPriorityFee.LeastPerTransaction, await Pays(1.50000001M));
            Assert.Equal(0M, await Pays(1.50000001M));
        }

        /// <summary>Validators as the controller finds and asks them: reachable, and taking delegated starts. Made before the chain is read.</summary>
        internal sealed class Reachable : IDisposable
        {
            private static readonly FieldInfo Handler = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.NonPublic | BindingFlags.Instance)!;
            private readonly object _prior = Handler.GetValue(FrostMPCService.ProbeHttpForTests)!;
            private sealed class Health : HttpMessageHandler
            {
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Success\":true,\"" + FrostDkgLeaderAuth.DelegatedStartsField + "\":true}", Encoding.UTF8, "application/json") });
            }

            public Reachable()
            {
                Handler.SetValue(FrostMPCService.ProbeHttpForTests, new Health());
                Globals.IsChainSynced = true;
                var i = 1;
                foreach (var block in BlockchainData.GetBlocks().FindAll().Where(b => b.Transactions?.Any(tx => tx.Data?.Contains("10.0.0.1") == true) == true).ToList())
                {
                    foreach (var tx in block.Transactions) tx.Data = tx.Data?.Replace("10.0.0.1", $"45.33.{i++}.7");
                    BlockchainData.GetBlocks().DeleteManySafe(b => b.Height == block.Height);
                    BlockchainData.GetBlocks().InsertSafe(new Block { Height = block.Height, Hash = block.Hash, Transactions = block.Transactions });
                }
                VBTCValidatorRegistry.InvalidateCache();
            }

            public void Dispose()
            {
                Handler.SetValue(FrostMPCService.ProbeHttpForTests, _prior);
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        private static async Task<JObject> Ended(string ceremonyId)
        {
            for (var i = 0; i < 6_000; i++)
            {
                var status = JObject.Parse(new VBTCController().GetCeremonyStatus(ceremonyId).Result);
                if ((string?)status["Status"] is "Failed" or "Completed" or "TimedOut") return status;
                await Task.Delay(10);
            }
            throw new TimeoutException("the ceremony did not end");
        }

        /// <summary>
        /// The whole way for both kinds of wallet: every validator's places are held by leaders that paid the priority fee and hold more. The
        /// creation ends unpaid, and its status names the fee; begun again with that fee it is paid, and the
        /// ceremony runs. The web wallet signs what the prepare route gives for that fee.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheCeremonysStatus_NamesTheFeeThatWins_AndTheOwnerBeginsAgainWithIt(bool webWallet)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            using var validators = new Reachable();
            await Start();
            var owner = NewKey();
            Holds(owner.Address, 100M);
            if (!webWallet)
                AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x"), Balance = 100M });
            using var chain = new Miner(owner.Address);
            var ran = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "places full" };
                if (chain.Paid >= 1.01M) { ran++; attempt.Error = "ran with its places"; return Task.FromResult(attempt); }
                foreach (var a in participants.Select(p => p.ValidatorAddress))
                {
                    attempt.Failed[a] = FrostMPCService.PriorityFeeNeededFailure;
                    attempt.Busy.Add(a);
                    attempt.FeeThatWins[a] = 1.01M;
                }
                return Task.FromResult(attempt);
            };
            var controller = new VBTCController();
            async Task<JObject> Begin(decimal? fee)
            {
                if (!webWallet) return JObject.Parse(await controller.InitiateMPCCeremony(owner.Address, priorityFee: fee));
                var prepared = JObject.Parse(await controller.PrepareMPCCeremonyRaw(new PrepareMPCCeremonyRawPayload { OwnerAddress = owner.Address, PriorityFee = fee }));
                if (!(bool)prepared["Success"]!) return prepared;
                string Sign(string message) => VerifiedXCore.Services.SignatureService.CreateSignature(message, owner.Key, owner.Pub);
                var parts = prepared["PriorityFeeTransactions"]!.ToObject<List<Transaction>>()!;
                foreach (var part in parts) part.Signature = Sign(part.Hash);
                Assert.Equal(fee ?? 1M, parts.Sum(part => part.Fee));
                var payload = JObject.FromObject(new ExecuteMPCCeremonyRawPayload
                {
                    OwnerAddress = owner.Address, CeremonyId = (string)prepared["CeremonyId"]!, SessionId = (string)prepared["SessionId"]!,
                    StartTimestamp = (long)prepared["StartTimestamp"]!, StartSignature = Sign((string)prepared["StartMessage"]!),
                    ShareDistributionTimestamp = (long)prepared["ShareDistributionTimestamp"]!, ShareDistributionSignature = Sign((string)prepared["ShareDistributionMessage"]!),
                    DelegationSignature = Sign((string)prepared["DelegationMessage"]!), PriorityFeeTransactions = parts,
                    RetrySessions = prepared["RetrySessions"]!.Select(r => new RawCeremonySession
                    {
                        SessionId = (string)r["SessionId"]!, StartTimestamp = (long)r["StartTimestamp"]!, StartSignature = Sign((string)r["StartMessage"]!),
                        ShareDistributionTimestamp = (long)r["ShareDistributionTimestamp"]!, ShareDistributionSignature = Sign((string)r["ShareDistributionMessage"]!),
                        ContractUid = (string)r["ContractUid"]!, DelegationSignature = Sign((string)r["DelegationMessage"]!),
                    }).ToList(),
                });
                return JObject.Parse(await controller.ExecuteMPCCeremonyRaw(JsonConvert.DeserializeObject<ExecuteMPCCeremonyRawPayload>(payload.ToString())!));
            }
            try
            {
                foreach (var refused in new[] { 0.5M, 20.5M, 1.000000001M }) Assert.Contains("priority fee", (string)(await Begin(refused))["Message"]!);

                var begun = await Begin(null);
                Assert.True((bool)begun["Success"]!, begun.ToString());
                var status = await chain.Until(Ended((string)begun["CeremonyId"]!));
                Assert.Equal(("Failed", 1.01M), ((string)status["Status"]!, (decimal?)status["PriorityFeeThatWins"] ?? 0M));
                Assert.Contains("a priority fee of 1.01 VFX would have won it places", (string)status["ErrorMessage"]!);
                Assert.Equal(1.01M, (decimal)JObject.Parse(VBTCController.GetCeremonyStatusStatic((string)begun["CeremonyId"]!))["PriorityFeeThatWins"]!);
                Assert.Equal((0M, 0), (chain.Paid, ran));                                       // 1 VFX would not have won: not paid

                begun = await Begin((decimal)status["PriorityFeeThatWins"]!);
                Assert.True((bool)begun["Success"]!, begun.ToString());
                status = await chain.Until(Ended((string)begun["CeremonyId"]!));
                Assert.Contains("ran with its places", (string)status["ErrorMessage"]!);
                Assert.Equal((1.01M, 2, 1), (chain.Paid, chain.Mined.Count, ran));
                Assert.DoesNotContain("priority fee", (string)status["ErrorMessage"]!);
                Assert.Equal(JTokenType.Null, status["PriorityFeeThatWins"]!.Type);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>
        /// The companion vault of an S3C bridge is created by this wallet itself: outbid, the bridge's own status says why and names the fee, and
        /// a bridge begun with that fee pays it.
        /// </summary>
        [Fact]
        public async Task ABridgesCompanion_NamesTheFeeThatWins_AndIsCreatedWithTheOneItsOwnerChose()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            using var validators = new Reachable();
            await Start();
            var owner = NewKey();
            Holds(owner.Address, 100M);
            AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x"), Balance = 100M });
            using var chain = new Miner(owner.Address);
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = chain.Paid >= 1.01M ? "ran with its places" : "places full" };
                if (chain.Paid < 1.01M)
                    foreach (var a in participants.Select(p => p.ValidatorAddress)) { attempt.Failed[a] = "refused the DKG start (HTTP 429)"; attempt.Busy.Add(a); attempt.FeeThatWins[a] = 1.01M; }
                return Task.FromResult(attempt);
            };
            var poll = S3CAutoBridgeService.CeremonyPoll;
            S3CAutoBridgeService.CeremonyPoll = TimeSpan.FromMilliseconds(10);
            async Task<S3CAutoBridgeState> Bridge(decimal? fee)
            {
                var id = S3CAutoBridgeService.StartAutoBridge("s3c:" + Guid.NewGuid().ToString("N"), owner.Address, 0.001M, "0x0000000000000000000000000000000000000001", fee).OrchestrationId;
                async Task<S3CAutoBridgeState> Done()
                {
                    while (S3CAutoBridgeService.GetStatus(id)?.Status is not (S3CAutoBridgeStatus.Failed or S3CAutoBridgeStatus.Abandoned or S3CAutoBridgeStatus.Completed)) await Task.Delay(10);
                    return S3CAutoBridgeService.GetStatus(id)!;
                }
                return await chain.Until(Done());
            }
            try
            {
                var outbid = await Bridge(null);
                Assert.Contains("a priority fee of 1.01 VFX would have won it places", outbid.Error);
                Assert.Equal(0M, chain.Paid);
                Assert.Contains("ran with its places", (await Bridge(1.01M)).Error);
                Assert.Equal(1.01M, chain.Paid);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; S3CAutoBridgeService.CeremonyPoll = poll; }
        }
    }
}
