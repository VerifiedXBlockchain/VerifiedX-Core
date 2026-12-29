using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A later rung passes over the members two thirds of the electors found down. The electors need not have found the same: a node can answer some of them and not others.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>The dishonest electors, by seat, and the one honest elector whose probe each of them answers.</summary>
        private void AnswerOneElectorEach(List<string> ranked, IReadOnlyList<int> dishonest, IReadOnlyList<int> answered, Func<int, IEnumerable<string>> say)
        {
            var seats = dishonest.Select(rank => Place(ranked, rank)).ToList();
            _answers = (seat, path, query) =>
            {
                var n = seats.IndexOf(seat);
                if (n < 0) return null;
                if (path == "Health") return Globals.ValidatorAddress == ranked[answered[n]] ? null : throw new HttpRequestException("no answer");
                if (!path.StartsWith("GetElectionSignature/")) return null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReportsDown(_seats[seat], path, query, say(dishonest[n]).ToArray())) };
            };
        }

        /// <summary>The answer of an elector that says these are down to a rung's collector, gives it a mark, reports those the rung can replace, and signs nothing.</summary>
        private static string ReportsDown(Seat elector, string path, string query, params string[] down)
        {
            var (view, rung) = (VreeService.CurrentView()!, int.Parse(path.Split('/')[2]));
            var answer = new VreeSignatureAnswer { SignerAddress = elector.Address, Refusal = "no", Down = down.ToList(), Mark = Guid.NewGuid().ToString("N") };
            if (!Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query).TryGetValue("round", out var round)) return JsonConvert.SerializeObject(answer);
            down = view.Epoch.Ranked.Take(5 * (rung + 1)).Where(down.Contains).ToArray();
            answer.Report = new VreeDownReport { Elector = elector.Address, Down = down.ToList(), Signature = SignatureService.CreateSignature(VreeService.ReportMessage(view, rung, round.ToString(), down), elector.Key, elector.Pub) };
            return JsonConvert.SerializeObject(answer);
        }

        /// <summary>
        /// Members of the first five are off, and every dishonest elector answers the probe of one honest elector, another one each, so no two of those found the same. Asked whom they
        /// found down the dishonest ones say everyone is, or that only they are themselves, and they sign nothing. As many honest electors are left as it takes to ratify, so each has to sign.
        /// A five with three honest members that are there is elected within three minutes.
        /// </summary>
        [Theory]
        [InlineData(15, "0,1,2", "5,12", true)]
        [InlineData(15, "0,1,2,9", "5", true)]
        [InlineData(21, "0,1,2", "5,6,12,13", true)]
        [InlineData(21, "0,3,4", "1,2,5,7", true)]
        [InlineData(21, "0,1,2", "5,6,12,13", false)]
        public async Task AFiveThatCanBeginIsElected_WhereDishonestElectorsAnswerWhomTheyLike(int electors, string off, string dishonest, bool sayEveryone)
        {
            var ranked = await StoppedCommittee(electors, 610);
            var (gone, liars) = (off.Split(',').Select(int.Parse).ToList(), dishonest.Split(',').Select(int.Parse).ToList());
            var honest = Enumerable.Range(0, electors).Except(gone).Except(liars).ToList();
            Assert.Equal(VreeElection.RatifyNeed(electors), honest.Count);
            _off.UnionWith(gone.Select(rank => Place(ranked, rank)));
            AnswerOneElectorEach(ranked, liars, honest.Take(liars.Count).ToList(), rank => sayEveryone ? ranked : liars.Select(r => ranked[r]));

            for (var from = 610L; ;)
            {
                var next = await NextElected(from, 790, null, liars.Select(rank => Place(ranked, rank)).ToArray());
                Assert.True(next != null, "no five that can begin was elected");
                if (next!.Value.Record.Casters.Count(c => honest.Contains(ranked.IndexOf(c.Address))) >= 3) break;
                from = next.Value.At + 20;
            }
        }

        /// <summary>
        /// Members of the first five are off, and its other two are dishonest. The rungs open now begin with one of those, and the dishonest report that one only. They answer just enough electors
        /// for it to be replaced, and those that found it up back the list no more. The first five elected can begin all the same: the collector found those that are off down itself.
        /// </summary>
        [Theory]
        [InlineData("0,1,2")]
        [InlineData("0,1,9")]
        public async Task WhereTheRungBeginsWithADishonestMember_ThoseThatAreDownDoNotStay(string off)
        {
            var ranked = await StoppedCommittee(15, 610);
            var (gone, liars) = (off.Split(',').Select(int.Parse).ToList(), new[] { 3, 4 });
            var honest = Enumerable.Range(0, 15).Except(gone).Except(liars).ToList();
            var seats = liars.Select(rank => Place(ranked, rank)).ToArray();
            _off.UnionWith(gone.Select(rank => Place(ranked, rank)));
            _answers = (seat, path, query) =>
            {
                if (!seats.Contains(seat)) return null;
                if (path == "Health") return honest.TakeLast(2).Any(rank => ranked[rank] == Globals.ValidatorAddress) ? null : throw new HttpRequestException("no answer");
                if (!path.StartsWith("GetElectionSignature/")) return null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReportsDown(_seats[seat], path, query, ranked[(int.Parse(path.Split('/')[2]) - 1) % 5])) };
            };

            var next = await NextElected(610, 650, null, seats);
            Assert.True(next != null, "nobody was elected");
            Assert.InRange(next!.Value.Record.Casters.Count(c => honest.Contains(ranked.IndexOf(c.Address))), 3, 5);
        }

        /// <summary>
        /// 0, 1 and 9 are off, 2 and 3 dishonest. The first five are ratified and never begin. The dishonest answer <paramref name="waiting"/> of the honest electors only, which wait for that five
        /// to begin, and report just 0. Those that wait are asked whom they found down as well: the next five elected does not have 1 in it, and it is elected when the wait is over.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task WhileSomeElectorsWaitForTheFirstFive_ThoseThatAreDownAreReported(int waiting)
        {
            _ownMarks = true;
            var ranked = await StoppedCommittee(15, 310);
            _casts = seat => seat >= 5;
            var seats = new[] { 2, 3 }.Select(rank => Place(ranked, rank)).ToArray();
            _off.UnionWith(new[] { 0, 1, 9 }.Select(rank => Place(ranked, rank)));
            _answers = (seat, path, query) =>
            {
                if (!seats.Contains(seat)) return null;
                if (path == "Health") return ranked.TakeLast(waiting).Contains(Globals.ValidatorAddress!) ? null : throw new HttpRequestException("no answer");
                if (path.StartsWith("GetElectionSignature/") && path.EndsWith("/0"))
                {
                    var record = VreeService.CurrentView()!.Build(0, Array.Empty<string>());
                    var signature = SignatureService.CreateSignature(CasterMembershipStore.CanonicalPayload(record), _seats[seat].Key, _seats[seat].Pub);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(new VreeSignatureAnswer { SignerAddress = _seats[seat].Address, RecordHash = record.RecordHash, Signature = signature })) };
                }
                return !path.StartsWith("GetElectionSignature/") ? null : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReportsDown(_seats[seat], path, query, ranked[0])) };
            };

            var first = await NextElected(310, 330, null, seats);
            Assert.Equal(0, first?.Record.Rung);
            var next = await NextElected(first!.Value.At + 20, first.Value.At + 240, null, seats);
            Assert.True(next != null, "nobody was elected");
            Assert.Equal(new[] { 2, 3, 4, 5, 6 }, next!.Value.Record.Casters.Select(c => ranked.IndexOf(c.Address)).OrderBy(rank => rank));
        }

        /// <summary>
        /// Three of the first five are off, and the five elected in their places never begin. Their time ends while a rung is collected. Whom the electors reported for it before does not hold any
        /// more. Nor does the list its collector proposed, where one of the five went off and the electors were <paramref name="tooLate"/> to sign: it seats the other four again. The next five are
        /// elected at once.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhenTheTimeOfThoseElectedEnds_WhileARungIsCollected_TheNextFiveAreElected(bool tooLate)
        {
            string Ranks(CasterMembershipRecord record, List<string> ranked) => string.Join(",", record.Casters.Select(c => ranked.IndexOf(c.Address)).OrderBy(rank => rank));
            _ownMarks = true;
            var ranked = await StoppedCommittee();
            _off.UnionWith(Enumerable.Range(0, 3).Select(rank => Place(ranked, rank)));
            Assert.Equal("3,4,5,6,7", Ranks((await NextElected(630, 630))!.Value.Record, ranked));

            if (tooLate)
            {
                _off.Add(Place(ranked, 4));
                _answers = (_, path, query) => _stood < 1_230 && path.StartsWith("GetElectionSignature/") && (query == "" || query.Contains("replaced")) ? throw new HttpRequestException("too late") : null;
            }
            var next = await NextElected(1_210, 1_310);
            Assert.True(next != null, "nobody was elected");
            Assert.Equal(("8,9,10,11,12", 1_230), (Ranks(next!.Value.Record, ranked), next.Value.At));
        }

        /// <summary>
        /// The committee announced a hold of 45 minutes, in which all nodes were started again: they count the stall from then on, and collect rungs that opened a while ago by the tip's age. It
        /// does not come back, and three of the first five go off a minute before the hold ends. The first five elected can begin: an elector goes by whom it found down lately, not back when the
        /// rung opened.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(300)]
        [InlineData(1_000)]
        public async Task WhereNodesStartedAgainInAHold_TheNextFiveElectedCanBegin(long startedAgain)
        {
            await NetworkThatEndsTerms(seats: 20);
            Globals.VreeRungReplaceHeight = Globals.MembershipUncarriedReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest);
            Pending(VreeElection.MaintenanceHoldChangeType, 701, holdSeconds: 2_700);
            TipMade(1_500);
            Stands(1_500);
            var ranked = VreeService.CurrentView()!.Epoch.Ranked;
            EachItsOwn(1_500);
            if (startedAgain > 0) foreach (var address in ranked) _startedAgain[_seats.FindIndex(s => s.Address == address)] = startedAgain;
            _casts = seat => seat >= 5;
            for (var stood = 1_500L; stood < 2_700; stood += 60)
            {
                if (stood >= 2_640) _off.UnionWith(Enumerable.Range(0, 3).Select(rank => Place(ranked, rank)));
                Assert.Null(await NextElected(stood, stood));
            }
            var next = await NextElected(2_700, 3_000);
            Assert.True(next != null, "nobody was elected");
            Assert.Equal(new[] { 3, 4, 5, 6, 7 }, next!.Value.Record.Casters.Select(c => ranked.IndexOf(c.Address)).OrderBy(rank => rank));
        }

        /// <summary>
        /// Three of the first five are off. One honest elector is slow and misses the first question of every collector, and the dishonest ones report only one of the three down. The
        /// collector found all three down itself, so it asks again, and the first five elected after rung 0 can begin: not one with two of those that are off in it.
        /// </summary>
        [Fact]
        public async Task WithOneElectorSlow_TheDishonestDoNotChooseWhoOfThoseDownIsReplaced()
        {
            var ranked = await StoppedCommittee();
            var (liars, slow, asked) = (new[] { 5, 12 }.Select(rank => Place(ranked, rank)).ToArray(), Place(ranked, 14), new HashSet<string>());
            _off.UnionWith(Enumerable.Range(0, 3).Select(rank => Place(ranked, rank)));
            _answers = (seat, path, query) =>
                !path.StartsWith("GetElectionSignature/") || path.EndsWith("/0") ? null
                : liars.Contains(seat) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReportsDown(_seats[seat], path, query, ranked[0])) }
                : seat == slow && !query.Contains("replaced") && asked.Add(path) ? throw new HttpRequestException("too late") : null;

            var next = await NextElected(610, 790, null, liars);
            if (next is { Record.Rung: 0 }) next = await NextElected(next.Value.At + 20, 790, null, liars);
            Assert.True(next != null, "nobody was elected");
            Assert.Equal(new[] { 3, 4, 5, 6, 7 }, next!.Value.Record.Casters.Select(c => ranked.IndexOf(c.Address)).OrderBy(rank => rank));
            Assert.NotEmpty(asked);
        }

        /// <summary>
        /// Three of the first five are off, and one honest elector's node was started again after the chain stopped: by its own clock it may sign later than the others. It says whom it found down
        /// all the same, so the dishonest ones, which report only one of the three, do not get two of those that are off seated. The five is elected once that elector may sign.
        /// </summary>
        [Theory]
        [InlineData(15, "5,12", 30)]
        [InlineData(15, "5,12", 100)]
        [InlineData(12, "5", 30)]
        public async Task WithOneElectorLate_TheNextFiveElectedCanBegin(int electors, string dishonest, int late)
        {
            _ownMarks = true;
            var ranked = await StoppedCommittee(electors, 610);
            var liars = dishonest.Split(',').Select(rank => Place(ranked, int.Parse(rank))).ToArray();
            _off.UnionWith(Enumerable.Range(0, 3).Select(rank => Place(ranked, rank)));
            _startedAgain[Place(ranked, electors - 1)] = late;
            _answers = (seat, path, query) => !path.StartsWith("GetElectionSignature/") || !liars.Contains(seat) ? null
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReportsDown(_seats[seat], path, query, ranked[0])) };

            // The first five can be elected too at last, from the time on when enough may sign: it is collected beside the later rungs, and three of its members are off.
            var next = await NextElected(610, 610 + late + 40, null, liars);
            if (next is { Record.Rung: 0 }) next = await NextElected(next.Value.At + 20, 610 + late + 180, null, liars);
            Assert.True(next != null, "nobody was elected");
            Assert.Equal(new[] { 3, 4, 5, 6, 7 }, next!.Value.Record.Casters.Select(c => ranked.IndexOf(c.Address)).OrderBy(rank => rank));
        }
    }
}
