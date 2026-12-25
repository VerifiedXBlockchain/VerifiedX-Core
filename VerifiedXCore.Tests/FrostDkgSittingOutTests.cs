using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator that has no room for a key ceremony, or asks for the priority fee, did nothing wrong. It was dropped as a failing one
    /// is, and used up what the participation floor can spare: with 16 of 162 full and one failing, 145 of the 146 needed were left and
    /// the creation ended, its fee never paid. It sits out now and comes back before a shortfall is declared, so only as many failing
    /// validators as the floor can spare are borne, whoever else is full, and however they take turns.
    /// </summary>
    [Collection("FrostDkgRetry")]
    public partial class FrostDkgSittingOutTests : IDisposable
    {
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly TimeSpan _priorPlaceLeftFor = FrostMPCService.PlaceLeftFor;
        private readonly Func<TimeSpan, Task> _priorWaitBetweenAttempts = FrostMPCService.WaitBetweenAttempts;

        public FrostDkgSittingOutTests()
        {
            ForgetFailures();
            Globals.FrostFFIAvailable = true;
            FrostMPCService.PlaceLeftFor = TimeSpan.Zero;                          // no validator here holds a place for a start signed alone
            FrostMPCService.WaitBetweenAttempts = _ => Task.CompletedTask;
        }

        public void Dispose()
        {
            Globals.FrostFFIAvailable = _priorLibrary;
            FrostMPCService.PlaceLeftFor = _priorPlaceLeftFor;
            FrostMPCService.WaitBetweenAttempts = _priorWaitBetweenAttempts;
            FrostMPCService.AttemptRunnerForTests = null;
            ForgetFailures();
        }

        private static void ForgetFailures()
        {
            FrostMPCService.RecentDkgFailures.Clear();
            FrostMPCService.UnshownDkgFailures.Clear();
        }

        private static List<VBTCValidator> Validators(int n) =>
            Enumerable.Range(0, n).Select(i => new VBTCValidator { ValidatorAddress = $"xS{i:D3}", IPAddress = "127.0.0.1" }).ToList();

        private static int Needed(int n) => FrostDkgAttestation.RequiredParticipants(n, FrostDkgAttestation.PublicParticipationShare);

        /// <summary>What a validator does the next time it is its turn to do something.</summary>
        public enum Does { TakesPart, AsksForTheFee, HasNoRoom, LosesItsPlace, IsOverTheBudget, Fails }

        /// <summary>Validators as a coordinator meets them: a refused start ends the attempt before anybody can fail a later step.</summary>
        private sealed class Network
        {
            public readonly List<VBTCValidator> All;
            /// <summary>Full, and asking for the fee until it is paid.</summary>
            public readonly HashSet<string> Full = new(StringComparer.Ordinal);
            /// <summary>Full from this attempt on.</summary>
            public readonly Dictionary<string, int> FullFrom = new(StringComparer.Ordinal);
            /// <summary>In good faith: loses its place at a later step of this attempt, or of the first after it that gets so far, and is full from then on.</summary>
            public readonly Dictionary<string, int> LosesItsPlaceAt = new(StringComparer.Ordinal);
            /// <summary>In good faith: has no room at the start of this attempt, and has room again after it.</summary>
            public readonly Dictionary<string, int> HasNoRoomAt = new(StringComparer.Ordinal);
            /// <summary>What each does in turn; past the end, it fails, or takes part if it is one of <see cref="TakesPartAfterwards"/>.</summary>
            public readonly Dictionary<string, Queue<Does>> Acting = new(StringComparer.Ordinal);
            public readonly HashSet<string> TakesPartAfterwards = new(StringComparer.Ordinal);
            /// <summary>One of them at a time, the first that takes part; else all of them at once.</summary>
            public bool InTurn;
            /// <summary>Attempts for which a full validator does not see the fee yet, once it is paid.</summary>
            public int SeesTheFeeAfter;
            public bool CanPay = true;
            public int Paid, Attempts;
            private int _paidAt;

            public Network(int n) => All = Validators(n);
            public int N => All.Count;
            public int Spare => N - Needed(N);
            public List<string> Names(int from, int count) => All.Skip(from).Take(count).Select(v => v.ValidatorAddress).ToList();

            public Task<bool> Pay() { Paid++; _paidAt = Attempts; return Task.FromResult(CanPay); }

            public Task<FrostMPCService.DkgAttempt> Run(string uid, string session, List<VBTCValidator> participants, PreSignedLeaderAuth? auth, bool wholeSet)
            {
                Attempts++;
                var here = participants.Select(p => p.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
                var (atTheStart, later) = (new FrostMPCService.DkgAttempt { Error = "start" }, new FrostMPCService.DkgAttempt { Error = "later" });
                var seen = Paid > 0 && CanPay && Attempts > _paidAt + SeesTheFeeAfter;
                foreach (var a in here.Where(a => !seen && (Full.Contains(a) || (FullFrom.TryGetValue(a, out var from) && Attempts >= from))))
                {
                    atTheStart.Failed[a] = FrostMPCService.PriorityFeeNeededFailure;
                    atTheStart.Busy.Add(a);
                }
                foreach (var a in here.Where(a => HasNoRoomAt.TryGetValue(a, out var at) && Attempts == at))
                {
                    atTheStart.Failed[a] = "refused the DKG start (HTTP 429)";
                    atTheStart.Busy.Add(a);
                }
                var acting = Acting.Keys.Where(here.Contains).ToList();
                foreach (var a in InTurn ? acting.Take(1) : acting)
                {
                    var does = Acting[a].Count > 0 ? Acting[a].Peek() : TakesPartAfterwards.Contains(a) ? Does.TakesPart : Does.Fails;
                    if (does == Does.TakesPart) { if (Acting[a].Count > 0) Acting[a].Dequeue(); continue; }
                    var refuses = does is Does.AsksForTheFee or Does.HasNoRoom;
                    if (!refuses && atTheStart.Failed.Count > 0) continue;      // the attempt ends before its turn comes
                    if (Acting[a].Count > 0) Acting[a].Dequeue();
                    var attempt = refuses ? atTheStart : later;
                    if (does == Does.IsOverTheBudget && wholeSet) does = Does.Fails;
                    attempt.Failed[a] = does switch
                    {
                        Does.AsksForTheFee => FrostMPCService.PriorityFeeNeededFailure,
                        Does.HasNoRoom => "refused the DKG start (HTTP 429)",
                        Does.LosesItsPlace => "did not provide a Round 1 commitment (HTTP 404)",
                        Does.IsOverTheBudget => FrostMPCService.UploadBudgetLeftOutFailure,
                        _ => "did not generate Round 2 shares",
                    };
                    if (does is not (Does.Fails or Does.IsOverTheBudget)) attempt.Busy.Add(a);
                    if (does == Does.LosesItsPlace) attempt.LostPlace.Add(a);
                }
                if (atTheStart.Failed.Count == 0)
                    foreach (var a in here.Where(a => !seen && LosesItsPlaceAt.TryGetValue(a, out var at) && Attempts >= at).ToList()) // not once this leader paid
                    {
                        later.Failed[a] = "did not provide a Round 1 commitment (HTTP 404)";
                        later.Busy.Add(a);
                        later.LostPlace.Add(a);
                        LosesItsPlaceAt.Remove(a);
                        FullFrom[a] = Attempts + 1;
                    }
                var outcome = atTheStart.Failed.Count > 0 ? atTheStart : later;
                if (outcome.Failed.Count == 0)
                {
                    outcome.Error = null;
                    outcome.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() };
                }
                return Task.FromResult(outcome);
            }

            public async Task<FrostMPCService.FrostDkgRun> Create(bool mayPay = true, IReadOnlyList<PreSignedLeaderAuth>? signed = null)
            {
                FrostMPCService.AttemptRunnerForTests = Run;
                return await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", All, 51, preSignedAuths: signed,
                    participantShortfall: k => k >= Needed(N) ? null : $"Only {k} validator(s) are reachable; {Needed(N)} needed",
                    payPriorityFee: mayPay ? Pay : () => throw new InvalidOperationException("no fee is to be paid"));
            }
        }

        /// <summary>
        /// As many full as the floor can spare, one fewer and one more, with one failure more and with as many as the floor can spare, at
        /// several sizes: every creation completes with all but the failing, and its fee is paid once where it is needed.
        /// </summary>
        [Theory]
        [InlineData(10)]
        [InlineData(20)]
        [InlineData(40)]
        [InlineData(162)]
        [InlineData(350)]
        [InlineData(512)]
        public async Task FullValidators_ComeBackBeforeTheCreationFallsShort(int n)
        {
            var spare = new Network(n).Spare;
            foreach (var full in new[] { spare - 1, spare, spare + 1, 2 * spare, n - spare }.Where(f => f >= 0).Distinct())
                foreach (var failing in new[] { 0, 1, spare }.Distinct())
                    foreach (var inTurn in new[] { false, true })
                    {
                        var network = new Network(n) { InTurn = inTurn };
                        foreach (var a in network.Names(0, full)) network.Full.Add(a);
                        foreach (var a in network.Names(n - failing, failing)) network.Acting[a] = new Queue<Does>();
                        ForgetFailures();
                        var run = await network.Create();
                        var what = $"n={n} full={full} failing={failing} inTurn={inTurn}: {run.Error} after {run.Attempts}";
                        Assert.True(run.Result != null, what);
                        Assert.True(network.Paid == (full + failing > spare ? 1 : 0), $"{what}, paid {network.Paid}");
                        Assert.Equal(n - failing - (network.Paid == 0 ? full : 0), run.Result!.ParticipantAddresses.Count);
                        Assert.Equal(n - run.Result.ParticipantAddresses.Count, run.Excluded.Count);     // each one not in the key is named
                    }
        }

        /// <summary>
        /// Validators as many as the floor can spare do their worst, each its own list of refusals and claims and then a failure, together
        /// or one after another, while others fill up one by one: the creation completes within its attempts, for one fee at most.
        /// </summary>
        [Theory]
        [InlineData(10)]
        [InlineData(20)]
        [InlineData(40)]
        [InlineData(100)]
        [InlineData(162)]
        [InlineData(300)]
        [InlineData(350)]
        [InlineData(512)]
        public async Task HoweverTheFloorsSpareTakesTurns_TheCreationCompletes(int n)
        {
            var lists = new[]
            {
                Array.Empty<Does>(),
                new[] { Does.AsksForTheFee },
                new[] { Does.HasNoRoom },
                new[] { Does.LosesItsPlace },
                new[] { Does.IsOverTheBudget },
                new[] { Does.LosesItsPlace, Does.AsksForTheFee, Does.HasNoRoom },
                new[] { Does.IsOverTheBudget, Does.HasNoRoom, Does.AsksForTheFee, Does.LosesItsPlace, Does.HasNoRoom },
                Enumerable.Repeat(Does.HasNoRoom, 200).ToArray(),
                Enumerable.Repeat(Does.AsksForTheFee, 200).ToArray(),
            };
            var random = new Random(n);
            var spare = new Network(n).Spare;
            var cases = lists.SelectMany(l => new[] { true, false }, (l, inTurn) => (Lists: Enumerable.Repeat(l, spare).ToList(), InTurn: inTurn))
                .Concat(Enumerable.Range(0, 20).Select(i => (Lists: Enumerable.Range(0, spare).Select(_ => lists[random.Next(lists.Length)]).ToList(), InTurn: i % 4 != 0)));
            foreach (var (does, inTurn) in cases)
                foreach (var (full, oneByOne) in new[] { (0, false), (spare, false), (spare + 1, false), (n / 2, false), (n / 2, true) })
                {
                    var network = new Network(n) { InTurn = inTurn, SeesTheFeeAfter = random.Next(2) };
                    foreach (var (list, a) in does.Zip(network.Names(n - spare, spare))) network.Acting[a] = new Queue<Does>(list);
                    var filling = network.Names(0, full);
                    for (var i = 0; i < full; i++)
                        if (oneByOne) network.FullFrom[filling[i]] = i + 1;
                        else network.Full.Add(filling[i]);
                    ForgetFailures();
                    var run = await network.Create();
                    var what = $"n={n} full={full} oneByOne={oneByOne} inTurn={inTurn} [{string.Join(" ", does.Take(5).Select(l => string.Join(",", l.Take(5)) + ";"))}]: {run.Error} after {run.Attempts}";
                    Assert.True(run.Result != null, what);
                    Assert.True(network.Paid <= 1, $"{what}, paid {network.Paid}");
                    Assert.True(run.Result!.ParticipantAddresses.Count >= Needed(n), what);
                }
        }

        /// <summary>
        /// Validators that lose their place, one more than the floor can spare, are asked again, ask for the fee, and once it is paid may be a
        /// block behind it: that is no third refusal, and the creation completes with them.
        /// </summary>
        [Theory]
        [InlineData(5)]
        [InlineData(9)]
        [InlineData(18)]
        [InlineData(162)]
        [InlineData(512)]
        public async Task OneThatLostItsPlace_AndIsABlockBehindTheFee_IsAskedOnceMore(int n)
        {
            var network = new Network(n) { SeesTheFeeAfter = 1 };
            foreach (var a in network.Names(0, network.Spare + 1)) network.LosesItsPlaceAt[a] = 1;
            var run = await network.Create();
            Assert.True(run.Result != null, run.Error);
            Assert.Equal((n, 1), (run.Result!.ParticipantAddresses.Count, network.Paid));
        }

        /// <summary>
        /// Beside validators that asked for the fee, others lose their place in the attempt before it is paid, and others fail in it. All but
        /// the failing come back together, and all may be a block behind the fee: each is asked once more after it, whichever way it sat out.
        /// </summary>
        [Theory]
        [InlineData(10)]
        [InlineData(40)]
        [InlineData(162)]
        [InlineData(512)]
        public async Task WhoeverComesBackWithTheFee_MayBeABlockBehindIt(int n)
        {
            var spare = new Network(n).Spare;
            foreach (var asking in new[] { 1, (spare + 1) / 2, spare }.Distinct().Where(k => k > 0))
                foreach (var losing in new[] { 1, spare, 8 * n / 10 }.Distinct().Where(k => k > 0))
                {
                    var failing = spare + 1 - asking;
                    var network = new Network(n) { SeesTheFeeAfter = 1 };
                    foreach (var a in network.Names(0, asking)) network.FullFrom[a] = 1;
                    foreach (var a in network.Names(asking, losing)) network.LosesItsPlaceAt[a] = 1;
                    foreach (var a in network.Names(n - failing, failing)) network.Acting[a] = new Queue<Does>();
                    ForgetFailures();
                    var run = await network.Create();
                    Assert.True(run.Result != null, $"n={n} asking={asking} losing={losing}: {run.Error} after {run.Attempts}");
                    Assert.Equal((n - failing, 1), (run.Result!.ParticipantAddresses.Count, network.Paid));
                }
        }

        /// <summary>
        /// The attempts kept for validators that fail in turn are free again once as many failed as the floor can spare: honest ones that
        /// have no room for a moment, one after another, are asked once more then, though the attempts to spare were few before.
        /// </summary>
        [Theory]
        [InlineData(350, 40)]
        [InlineData(512, 40)]
        public async Task OnceTheFloorsSpareIsGone_NoAttemptIsKeptForIt(int n, int honest)
        {
            var network = new Network(n);
            foreach (var a in network.Names(n - network.Spare, network.Spare)) network.Acting[a] = new Queue<Does>();      // fail at once
            for (var i = 0; i < honest; i++) network.HasNoRoomAt[network.Names(i, 1)[0]] = 2 + i;
            var run = await network.Create();
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts}");
            Assert.Equal((Needed(n), honest + 2, 0), (run.Result!.ParticipantAddresses.Count, run.Attempts, network.Paid));
        }

        /// <summary>
        /// With no attempt left to spare, those that asked for the fee come back though the floor holds without them; those that had no
        /// room do not, as asking them again takes attempts and the ceremony can do without them.
        /// </summary>
        [Theory]
        [InlineData(350)]
        [InlineData(512)]
        public async Task ThoseThatHadNoRoom_AreNotAskedAgain_WhileTheFloorHolds(int n)
        {
            var network = new Network(n) { InTurn = true };
            foreach (var a in network.Names(1, network.Spare)) network.Acting[a] = new Queue<Does>(Enumerable.Repeat(Does.HasNoRoom, 3));
            network.FullFrom[network.Names(0, 1)[0]] = 1;
            var run = await network.Create();
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts}");
            Assert.Equal((Needed(n), 1), (run.Result!.ParticipantAddresses.Count, network.Paid));
            Assert.Equal(network.Spare + 1, run.Attempts);
        }

        /// <summary>
        /// At a large network, validators that say one after another that they have no room use up the attempts there are to spare on that.
        /// Those that lose their place after it were dropped, the fee never asked for. It is paid for them, and they come back.
        /// </summary>
        [Theory]
        [InlineData(162)]
        [InlineData(250)]
        [InlineData(310)]
        [InlineData(400)]
        [InlineData(512)]
        public async Task ThoseThatLoseTheirPlace_AfterNoAttemptIsLeftToSpare_ComeBackWithTheFee(int n)
        {
            var spare = new Network(n).Spare;
            for (var saying = 1; saying <= spare; saying += Math.Max(1, spare / 12))
            {
                var network = new Network(n) { InTurn = true };
                foreach (var a in network.Names(n - saying, saying)) network.Acting[a] = new Queue<Does>(new[] { Does.HasNoRoom });
                foreach (var a in network.Names(0, spare + 2 - saying)) network.LosesItsPlaceAt[a] = saying + 1;
                ForgetFailures();
                var run = await network.Create();
                Assert.True(run.Result != null && network.Paid <= 1, $"n={n} saying={saying}: {run.Error} after {run.Attempts}, paid {network.Paid}");
            }
        }

        /// <summary>An owner's attempts, signed for a coordinator that may win a place with the fee.</summary>
        private static List<PreSignedLeaderAuth> Delegated(int attempts)
        {
            var coordinator = VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString());
            return Enumerable.Range(0, attempts).Select(i => new PreSignedLeaderAuth { SessionId = "s" + i, StartSignature = "x", StartTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Coordinator = coordinator }).ToList();
        }

        /// <summary>
        /// A web wallet's owner signs six attempts beforehand. Two validators that had no room, asked once more before the fee is paid, used
        /// them up; the fee goes first there, and the creation completes as it did when they were not asked at all.
        /// </summary>
        [Theory]
        [InlineData(20)]
        [InlineData(40)]
        [InlineData(162)]
        [InlineData(350)]
        public async Task WithAnOwnersSixAttempts_TheFeeComesBeforeASecondChance(int n)
        {
            var network = new Network(n) { InTurn = true };
            foreach (var a in network.Names(0, 2)) network.Acting[a] = new Queue<Does>(new[] { Does.HasNoRoom, Does.AsksForTheFee });
            foreach (var a in network.Names(2, network.Spare)) network.FullFrom[a] = 3;
            var signed = Delegated(FrostMPCService.MaxPreSignedDkgAttempts);
            var run = await network.Create(signed: signed);
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts}");
            Assert.Equal((4, 1), (run.Attempts, network.Paid));
        }

        /// <summary>
        /// With an owner's few attempts no more come back with the fee than the floor needs, the last to ask first: validators that asked
        /// sooner, and would use up the attempts there are by failing one after another, are not asked again where nobody needs them.
        /// </summary>
        [Theory]
        [InlineData(40)]
        [InlineData(162)]
        [InlineData(350)]
        public async Task WithAnOwnersSixAttempts_NoMoreComeBackThanTheFloorNeeds(int n)
        {
            var network = new Network(n);
            foreach (var a in network.Names(0, 3)) network.Acting[a] = new Queue<Does>(new[] { Does.AsksForTheFee });      // all at once, then they fail
            foreach (var a in network.Names(3, network.Spare)) network.FullFrom[a] = 2;
            var signed = Delegated(3);
            var run = await network.Create(signed: signed);
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts}");
            Assert.Equal((n - 3, 3, 1), (run.Result!.ParticipantAddresses.Count, run.Attempts, network.Paid));

            // Nor does one left out for the upload budget, which would come first, where those that asked for the fee are enough.
            var overTheBudget = new Network(n);
            overTheBudget.Acting[overTheBudget.Names(0, 1)[0]] = new Queue<Does>(new[] { Does.IsOverTheBudget });           // then it fails
            foreach (var a in overTheBudget.Names(1, overTheBudget.Spare + 1)) overTheBudget.FullFrom[a] = 2;
            run = await overTheBudget.Create(signed: Delegated(3));
            Assert.True(run.Result != null, $"{run.Error} after {run.Attempts}");
            Assert.Equal((n - 1, 3, 1), (run.Result!.ParticipantAddresses.Count, run.Attempts, overTheBudget.Paid));

            // Needed after all, they come back, and no second fee is paid for them.
            var needed = new Network(n);
            foreach (var a in needed.Names(0, 3)) needed.Acting[a] = new Queue<Does>(new[] { Does.AsksForTheFee });
            foreach (var a in needed.Names(3, needed.Spare)) needed.FullFrom[a] = 2;
            foreach (var a in needed.Names(n - needed.Spare, needed.Spare)) needed.Acting[a] = new Queue<Does>(new[] { Does.IsOverTheBudget, Does.HasNoRoom, Does.HasNoRoom });
            var six = Delegated(FrostMPCService.MaxPreSignedDkgAttempts);
            await needed.Create(signed: six);
            Assert.True(needed.Paid <= 1, $"paid {needed.Paid}");
        }

        /// <summary>
        /// The fee wins a place in a full room, and nothing else: validators that say again and again that they have no room for another
        /// reason (their limit for one network, their checks, the start's age) are not answered by it, however many the ceremony lacks. Nor
        /// does it win one for a start that a web wallet's owner signed alone.
        /// </summary>
        [Theory]
        [InlineData(10)]
        [InlineData(162)]
        [InlineData(512)]
        public async Task NoFeeIsPaid_ForARefusalItCannotAnswer(int n)
        {
            foreach (var turns in new[] { false, true })
            {
                var network = new Network(n) { InTurn = turns };
                foreach (var a in network.Names(0, network.Spare + 1)) network.Acting[a] = new Queue<Does>(Enumerable.Repeat(Does.HasNoRoom, 100));
                ForgetFailures();
                var run = await network.Create(mayPay: false);
                Assert.Null(run.Result);
                Assert.Empty(FrostMPCService.UnshownDkgFailures);

                // A moment only: they are asked again, and it completes.
                var forAMoment = new Network(n) { InTurn = turns };
                foreach (var a in forAMoment.Names(0, forAMoment.Spare + 1)) forAMoment.HasNoRoomAt[a] = 1;
                Assert.Equal(n, (await forAMoment.Create(mayPay: false)).Result!.ParticipantAddresses.Count);
            }
            var signed = Enumerable.Range(0, FrostMPCService.MaxPreSignedDkgAttempts).Select(i => new PreSignedLeaderAuth { SessionId = "s" + i, StartSignature = "x", StartTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime() }).ToList();
            foreach (var does in new[] { Does.LosesItsPlace, Does.AsksForTheFee })
            {
                var alone = new Network(n);
                foreach (var a in alone.Names(0, alone.Spare + 1)) alone.Acting[a] = new Queue<Does>(Enumerable.Repeat(does, 100));
                Assert.Null((await alone.Create(mayPay: false, signed: signed)).Result);
            }
        }

        /// <summary>
        /// The ceremony lacks one that asks for the fee, and others that have no room for a reason no fee answers. Those are asked again
        /// before the fee is paid, also with an owner's few attempts: it was paid for nothing where they refuse once more.
        /// </summary>
        [Theory]
        [InlineData(5)]
        [InlineData(10)]
        [InlineData(20)]
        [InlineData(40)]
        [InlineData(162)]
        [InlineData(350)]
        [InlineData(512)]
        public async Task TheFeeWaitsForOthersWithoutRoom_ThatAreNeededToo(int n)
        {
            foreach (var signed in new[] { null, Delegated(FrostMPCService.MaxPreSignedDkgAttempts) })
                foreach (var asking in new[] { 1, new Network(n).Spare + 1 })
                {
                    Network Asking(int noRoomTimes)
                    {
                        var network = new Network(n);
                        foreach (var a in network.Names(0, asking)) network.FullFrom[a] = 1;
                        foreach (var a in network.Names(asking, network.Spare + 1)) network.Acting[a] = new Queue<Does>(Enumerable.Repeat(Does.HasNoRoom, noRoomTimes));
                        ForgetFailures();
                        return network;
                    }
                    Assert.Null((await Asking(100).Create(mayPay: false, signed: signed)).Result);

                    var forAMoment = Asking(1);
                    foreach (var a in forAMoment.Acting.Keys.ToList()) { forAMoment.Acting.Remove(a); forAMoment.HasNoRoomAt[a] = 1; }
                    var run = await forAMoment.Create(signed: signed);
                    Assert.True(run.Result != null && forAMoment.Paid <= 1 && run.Attempts <= 4, $"n={n} asking={asking}: {run.Error} after {run.Attempts}, paid {forAMoment.Paid}");

                    // One that asked, and has no room for another reason while the fee waits, has the fee paid for it all the same.
                    var busyMeanwhile = new Network(n);
                    var (asker, other, bad) = (busyMeanwhile.Names(0, 1)[0], busyMeanwhile.Names(1, 1)[0], busyMeanwhile.Names(2, busyMeanwhile.Spare));
                    busyMeanwhile.Acting[asker] = new Queue<Does>(new[] { Does.TakesPart, Does.AsksForTheFee, Does.HasNoRoom, Does.AsksForTheFee }.Take(asking == 1 ? 4 : 3));
                    busyMeanwhile.HasNoRoomAt[other] = 2;
                    foreach (var a in bad) busyMeanwhile.Acting[a] = new Queue<Does>();                                          // failed at once: all others are needed
                    busyMeanwhile.TakesPartAfterwards.Add(asker);
                    ForgetFailures();
                    run = await busyMeanwhile.Create(signed: signed);
                    Assert.True(run.Result != null && busyMeanwhile.Paid <= 1, $"n={n} busy meanwhile: {run.Error} after {run.Attempts}, paid {busyMeanwhile.Paid}");
                }
        }

        /// <summary>
        /// Down to the attempts that are kept back, the fee does not wait for others that had no room: a validator that has no room for the
        /// first time would not be asked again then, and a ceremony all of whose validators mean well would end.
        /// </summary>
        [Theory]
        [InlineData(10)]
        [InlineData(18)]
        [InlineData(19)]
        public async Task TheFeeDoesNotWait_DownToTheAttemptsKeptBack(int n)
        {
            var network = new Network(n);
            network.FullFrom[network.Names(0, 1)[0]] = 1;
            network.HasNoRoomAt[network.Names(1, 1)[0]] = 2;
            foreach (var a in network.Names(2, 2)) network.HasNoRoomAt[a] = 3;

            var run = await network.Create(signed: Delegated(FrostMPCService.MaxPreSignedDkgAttempts));
            Assert.True(run.Result != null && network.Paid == 1, $"n={n}: {run.Error} after {run.Attempts}, paid {network.Paid}");
        }

        /// <summary>
        /// One validator that asks for the fee, or that has no room, is not paid for while the floor holds without it; and where the fee
        /// cannot be paid, those that asked are asked once more, and the creation goes on if a place came free.
        /// </summary>
        [Fact]
        public async Task TheFee_IsPaidOnlyWhereTheCeremonyCannotDoWithoutThoseAsking()
        {
            foreach (var n in new[] { 10, 20, 162, 512 })
            {
                var one = new Network(n);
                one.Acting[one.Names(3, 1)[0]] = new Queue<Does>(Enumerable.Repeat(Does.AsksForTheFee, 100));
                var alone = await one.Create(mayPay: false);
                Assert.Equal(n - 1, alone.Result!.ParticipantAddresses.Count);
                Assert.Equal(FrostMPCService.PriorityFeeNeededFailure, Assert.Single(alone.Excluded).Value);

                var stillFull = new Network(n) { CanPay = false };                              // asked twice, and full both times
                foreach (var a in stillFull.Names(0, stillFull.Spare + 1)) stillFull.Acting[a] = new Queue<Does>(new[] { Does.AsksForTheFee, Does.HasNoRoom });
                var refused = await stillFull.Create();
                Assert.Null(refused.Result);
                Assert.Equal((1, stillFull.Spare + 1), (stillFull.Paid, refused.Excluded.Count));

                var freeLater = new Network(n) { CanPay = false };
                foreach (var a in freeLater.Names(0, freeLater.Spare + 1)) freeLater.FullFrom[a] = 1;
                var run = await RunWith(freeLater, untilAttempt: 1);
                Assert.Equal(n, run.Result!.ParticipantAddresses.Count);
                Assert.Empty(run.Excluded);
            }
        }

        /// <summary>The network's places come free after <paramref name="untilAttempt"/>.</summary>
        private static async Task<FrostMPCService.FrostDkgRun> RunWith(Network network, int untilAttempt)
        {
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                if (network.Attempts >= untilAttempt) network.FullFrom.Clear();
                return network.Run(uid, session, participants, auth, wholeSet);
            };
            return await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", network.All, 51,
                participantShortfall: k => k >= Needed(network.N) ? null : $"Only {k} validator(s) are reachable", payPriorityFee: network.Pay);
        }

        private sealed class Answers : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _answer;
            public Answers(Func<HttpRequestMessage, (HttpStatusCode, string)> answer) => _answer = answer;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var (status, body) = _answer(request);
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }
        }

        /// <summary>
        /// At every step after its start a validator that holds the ceremony no more, or is too busy for the step, is told from one that
        /// refuses it or gives nothing: the first had no room, the others failed. One whose connection breaks off is asked whether it still
        /// holds the ceremony.
        /// </summary>
        [Theory]
        [InlineData("round2")]
        [InlineData("shares")]
        [InlineData("result")]
        public async Task AValidatorWhoseRoomWasTaken_IsToldFromOneThatFails_AtEveryStep(string step)
        {
            const int count = 8, hadNoRoom = 5;
            var validators = Validators(count);
            for (var i = 0; i < count; i++) validators[i].IPAddress = $"45.33.{i}.7";
            const HttpStatusCode breaksOff = 0;
            var answers = new[] { HttpStatusCode.NotFound, HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable, HttpStatusCode.RequestEntityTooLarge, breaksOff,
                breaksOff, HttpStatusCode.Forbidden, HttpStatusCode.InternalServerError };
            var ids = FrostStartup.BuildAddressToIdentifierMap(validators.Select(v => v.ValidatorAddress).ToList());
            var client = new HttpClient(new Answers(request =>
            {
                var i = int.Parse(request.RequestUri!.Host.Split('.')[2]);
                if (request.RequestUri.AbsolutePath.Contains("/round1/")) return (i == 4 ? HttpStatusCode.NotFound : HttpStatusCode.OK, "{}"); // asked after breaking off
                if (answers[i] == breaksOff && step == "result") return (i == 4 ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden, "{}");
                if (answers[i] == breaksOff && request.RequestUri.AbsolutePath.Contains("/" + step + "/")) throw new HttpRequestException("reset");
                if (step == "result" || request.RequestUri.AbsolutePath.Contains("/" + step + "/")) return (answers[i], "{\"Success\":false}");
                var others = ids.Where(kv => kv.Key != validators[i].ValidatorAddress).ToDictionary(kv => kv.Value, _ => FrostShareCrypto.Prefix + "00");
                return (HttpStatusCode.OK, JsonConvert.SerializeObject(new { Success = true, GeneratedShares = JsonConvert.SerializeObject(others) }));
            }));
            var (failed, busy, lostPlace) = (new Dictionary<string, string>(), new HashSet<string>(), new HashSet<string>());
            var (priorCeremony, priorSigning) = (FrostMPCService.CeremonyHttpForTests, FrostMPCService.SigningHttpForTests);
            try
            {
                FrostMPCService.CeremonyHttpForTests = FrostMPCService.SigningHttpForTests = client;
                if (step == "result")
                    Assert.Null(await FrostMPCService.AggregateDKGResult("sid", "uid", validators, 51, "xLeader", failed, reader: ("xLeader", _ => null), busy: busy, lostPlace: lostPlace));
                else
                    await FrostMPCService.CoordinateShareDistribution("sid", validators, validators.ToDictionary(v => v.ValidatorAddress, _ => "{}"), "xLeader",
                        new PreSignedLeaderAuth { ShareDistributionSignature = "signed", ShareDistributionTimestamp = 1 }, failed, busy: busy, lostPlace: lostPlace);
            }
            finally { (FrostMPCService.CeremonyHttpForTests, FrostMPCService.SigningHttpForTests) = (priorCeremony, priorSigning); }
            Assert.Equal(count, failed.Count);
            Assert.Equal(new[] { "xS000", "xS003", "xS004" }, lostPlace.OrderBy(a => a, StringComparer.Ordinal)); // not those that were busy
            Assert.Equal(validators.Take(hadNoRoom).Select(v => v.ValidatorAddress), busy.OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// A validator whose session is held by others' requests says "busy" each time its wait for it ends, and the time for its tries ends
        /// before the last of them. It was busy, and is not booked as one that gave no answer.
        /// </summary>
        [Theory]
        [InlineData("round2")]
        [InlineData("shares")]
        [InlineData("result")]
        public async Task AValidatorBusyToTheEndOfItsTime_IsToldFromOneThatGivesNoAnswer(string step)
        {
            var validators = Validators(4);
            for (var i = 0; i < validators.Count; i++) validators[i].IPAddress = $"45.33.{i}.7";
            var ids = FrostStartup.BuildAddressToIdentifierMap(validators.Select(v => v.ValidatorAddress).ToList());
            var client = new HttpClient(new Answers(request =>
            {
                var i = int.Parse(request.RequestUri!.Host.Split('.')[2]);
                if (i == 1 && request.RequestUri.AbsolutePath.Contains("/" + step + "/")) return (HttpStatusCode.ServiceUnavailable, "{\"Success\":false}");
                if (i == 2 && request.RequestUri.AbsolutePath.Contains("/" + step + "/")) throw new TaskCanceledException();
                var others = ids.Where(kv => kv.Key != validators[i].ValidatorAddress).ToDictionary(kv => kv.Value, _ => FrostShareCrypto.Prefix + "00");
                return (HttpStatusCode.OK, JsonConvert.SerializeObject(new { Success = true, GeneratedShares = JsonConvert.SerializeObject(others) }));
            })) { Timeout = TimeSpan.FromSeconds(3) };                                    // asked twice, two seconds apart, and cut off before the third
            var (failed, busy, lostPlace) = (new Dictionary<string, string>(), new HashSet<string>(), new HashSet<string>());
            var (priorCeremony, priorSigning) = (FrostMPCService.CeremonyHttpForTests, FrostMPCService.SigningHttpForTests);
            try
            {
                FrostMPCService.CeremonyHttpForTests = FrostMPCService.SigningHttpForTests = client;
                if (step == "result") // the others' answers carry no key here, so all are booked as not finished
                    Assert.Null(await FrostMPCService.AggregateDKGResult("sid", "uid", validators, 51, "xLeader", failed, reader: ("xLeader", _ => null), busy: busy, lostPlace: lostPlace));
                else
                    await FrostMPCService.CoordinateShareDistribution("sid", validators, validators.ToDictionary(v => v.ValidatorAddress, _ => "{}"), "xLeader",
                        new PreSignedLeaderAuth { ShareDistributionSignature = "signed", ShareDistributionTimestamp = 1 }, failed, busy: busy, lostPlace: lostPlace);
            }
            finally { (FrostMPCService.CeremonyHttpForTests, FrostMPCService.SigningHttpForTests) = (priorCeremony, priorSigning); }
            if (step != "result") Assert.Equal(new[] { "xS001", "xS002" }, failed.Keys.OrderBy(a => a, StringComparer.Ordinal));
            Assert.Equal(new[] { "xS001" }, busy);
            Assert.Empty(lostPlace);
        }

        /// <summary>
        /// A validator that takes part and gives nothing, once, is asked by the next creation. Doing it again within a day, it is left out
        /// from the start, an hour and then longer, and costs the next creation no attempt; a creation it completed in between does not
        /// clear the count, a day without a failure does. It comes back all the same before a creation falls short.
        /// </summary>
        [Fact]
        public async Task OneThatWithholdsAgainAndAgain_IsLeftOutFromTheStart_AndComesBackWhereItIsNeeded()
        {
            const string withholds = "xS100";
            Network Withholding(bool fails = true)
            {
                var network = new Network(162);
                if (fails) network.Acting[withholds] = new Queue<Does>();
                return network;
            }
            async Task<(int Attempts, bool TookPart)> Creation(Network network)
            {
                var run = await network.Create();
                Assert.NotNull(run.Result);
                return (network.Attempts, run.Result!.ParticipantAddresses.Contains(withholds));
            }
            void HoursPass(int hours)
            {
                foreach (var (a, f) in FrostMPCService.RecentDkgFailures.ToList()) FrostMPCService.RecentDkgFailures[a] = (f.Until - hours * 3600, f.Reason);
                foreach (var (a, f) in FrostMPCService.UnshownDkgFailures.ToList()) FrostMPCService.UnshownDkgFailures[a] = (f.Times, f.Last - hours * 3600);
            }

            Assert.Equal((2, false), await Creation(Withholding()));                 // the first time: asked again by the next
            Assert.Empty(FrostMPCService.RecentDkgFailures);
            Assert.Equal((2, false), await Creation(Withholding()));                 // a moment later: the same failure still, not a second
            Assert.Empty(FrostMPCService.RecentDkgFailures);
            Assert.Equal((1, true), await Creation(Withholding(fails: false)));      // a creation it completes
            HoursPass(1);
            Assert.Equal((2, false), await Creation(Withholding()));                 // the second time
            Assert.Equal((1, false), await Creation(Withholding()));                 // left out from the start
            HoursPass(2);
            Assert.Equal((2, false), await Creation(Withholding()));                 // its hour over, a third time
            HoursPass(1);
            Assert.Equal((1, false), await Creation(Withholding()));                 // left out longer than an hour

            // With as many full as the floor can spare, the fee brings those back, not the one that failed.
            var full = Withholding();
            foreach (var a in full.Names(0, full.Spare)) full.Full.Add(a);
            Assert.Equal((2, false), await Creation(full));
            Assert.Equal(1, full.Paid);

            // Needed, it is asked: as many others as the floor can spare are gone.
            var needed = Withholding(fails: false);
            foreach (var a in needed.Names(0, needed.Spare)) needed.Acting[a] = new Queue<Does>();
            Assert.Equal((2, true), await Creation(needed));

            HoursPass(48);
            Assert.Equal((2, false), await Creation(Withholding()));
            Assert.False(FrostMPCService.RecentDkgFailures.ContainsKey(withholds));  // counted anew
        }

        /// <summary>
        /// What is counted is a validator that gives no answer, or not what it was asked for. An answer that it has no room or is busy is
        /// not, at any step, nor a refusal of the start: others can bring those about at an honest validator. Nor is anything of a ceremony
        /// its owner signed alone, nor more failures at once than the floor can spare: those are likely the coordinator's own connection.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhatIsCounted_IsAFailure_NotWhatAnotherCanBringAbout(bool signedByTheOwnerAlone)
        {
            FrostMPCService.DkgAttempt Outcome(string address, string reason, bool busy = false, bool refusedStart = false)
            {
                var outcome = new FrostMPCService.DkgAttempt { Error = "failed" };
                outcome.Failed[address] = reason;
                if (busy) outcome.Busy.Add(address);
                if (refusedStart) outcome.RefusedStart.Add(address);
                return outcome;
            }
            var outcomes = new Queue<FrostMPCService.DkgAttempt>(new[]
            {
                Outcome("xS001", "did not provide a Round 1 commitment"),
                Outcome("xS002", "did not answer the DKG start"),
                Outcome("xS003", "did not generate Round 2 shares (HTTP 404)", busy: true),
                Outcome("xS004", "refused the DKG start (HTTP 429)", busy: true),
                Outcome("xS005", FrostMPCService.PriorityFeeNeededFailure, busy: true),
                Outcome("xS006", FrostMPCService.UploadBudgetLeftOutFailure),
                Outcome("xS007", "refused the DKG start (HTTP 409)", refusedStart: true),
                Outcome("xS008", "did not generate Round 2 shares (HTTP 500)"),
            });
            var validators = Validators(162);
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) => Task.FromResult(outcomes.TryDequeue(out var next) ? next
                : new FrostMPCService.DkgAttempt { Result = new FrostDKGResult { TaprootAddress = "tb1q", ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() } });
            Func<int, string?> floor = k => k >= 146 ? null : $"Only {k} validator(s) are reachable";
            Task<FrostMPCService.FrostDkgRun> Creation(IReadOnlyList<PreSignedLeaderAuth>? signed) =>
                FrostMPCService.CoordinateDKGCeremony("c", "xOwner", validators, 51, preSignedAuths: signed, participantShortfall: floor, payPriorityFee: () => Task.FromResult(false));
            IReadOnlyList<PreSignedLeaderAuth>? alone = signedByTheOwnerAlone ? Enumerable.Range(0, 6).Select(i => new PreSignedLeaderAuth { SessionId = "s" + i, StartSignature = "x", StartTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime() }).ToList() : null;
            while (outcomes.Count > 0) await Creation(alone);
            Assert.Equal(signedByTheOwnerAlone ? Array.Empty<string>() : new[] { "xS001", "xS002", "xS008" }, FrostMPCService.UnshownDkgFailures.Keys.OrderBy(a => a, StringComparer.Ordinal));

            ForgetFailures();
            var outage = new FrostMPCService.DkgAttempt { Error = "failed" };
            foreach (var v in validators.Take(17)) outage.Failed[v.ValidatorAddress] = "did not answer the DKG start";
            outcomes.Enqueue(outage);
            Assert.Null((await Creation(null)).Result);
            Assert.Empty(FrostMPCService.UnshownDkgFailures);
        }
    }
}
