using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The seeds' reset of a stopped chain and the elections of the same stall have one place in the records, and anyone can announce any of them again at any time. Neither undoes
    /// the other by being shown: each has its time to begin, and only an election made since takes the reset's place before that.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>The seeds' reset of this stall on <paramref name="below"/>. Two of the last committee stand in for the seeds that sign it, whose keys no test has.</summary>
        private CasterMembershipRecord SeedsReset(CasterMembershipRecord below)
        {
            var reset = new CasterMembershipRecord
            {
                RecordSeq = below.RecordSeq + 1, EffectiveFromHeight = Globals.LastBlock.Height + 1, PrevRecordHash = below.RecordHash, ChangeType = CasterMembershipStore.BootstrapResetChangeType,
                Casters = SeedNodeService.GetBootstrapSeedPeers().Where(p => !string.IsNullOrEmpty(p.ValidatorAddress))
                    .Select(p => new CasterInfo { Address = p.ValidatorAddress!, PeerIP = (p.PeerIP ?? "").Replace("::ffff:", ""), PublicKey = p.ValidatorPublicKey ?? "" }).OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
            };
            reset.RecordHash = CasterMembershipStore.ComputeRecordHash(reset);
            reset.Signatures = _seats.Take(2).Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(CasterMembershipStore.CanonicalPayload(reset), s.Key, s.Pub) }).ToList();
            return reset;
        }

        private async Task WithSeeds(Func<Task> act)
        {
            var seeds = _seats.Take(2).Select(s => s.Address).Where(Globals.BootstrapCasterAddresses.Add).ToList();
            try { await act(); }
            finally { foreach (var seed in seeds) Globals.BootstrapCasterAddresses.Remove(seed); }
        }

        /// <summary>Somebody announces the record to this seat's node, over HTTP. The type of the record it holds in that place then, with an election's rung.</summary>
        private async Task<string> Announced(int seat, CasterMembershipRecord record)
        {
            using var host = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            await At(seat, async () =>
            {
                using var content = new StringContent(JsonConvert.SerializeObject(record), Encoding.UTF8, "application/json");
                using var client = host.CreateClient();
                using var reply = await client.PostAsync("/valapi/validator/AnnounceMembershipRecord", content);
            });
            return Holds(seat, record.RecordSeq);
        }

        private string Holds(int seat, long seq) => _own[seat].Records.Single(r => r.RecordSeq == seq) is var held && held.ChangeType == CasterMembershipStore.BootstrapResetChangeType
            ? "the reset" : $"rung {held.Rung}";

        /// <summary>
        /// The first five were elected and never began, and the seeds reset the chain past twenty minutes. Somebody announces that election again, or a node that holds it still hands it out
        /// when it is asked for its records; it announces one that two thirds signed before the reset and that was kept back; to an elector, to a member of it, and to a node that
        /// restarted since. All keep the reset. An election ratified after the reset takes its place at once.
        /// </summary>
        [Theory]
        [InlineData(7)]
        [InlineData(2)]
        [InlineData(7, true)]
        public async Task TheSeedsReset_IsNotUndoneByAnEarlierElection_AndIsByALaterOne(int rank, bool restarted = false)
        {
            var ranked = await StoppedCommittee();
            var elected = (await NextElected(610, 610))!.Value.Record;
            var (seat, holder) = (Place(ranked, rank), Place(ranked, 12));
            await WithSeeds(async () =>
            {
                StoodFor(1_300);
                var keptBack = RatifiedRung(13, ranked.Take(5));                                      // the last that nobody collects any more at 1,300 s
                var reset = SeedsReset(_own[seat].Records.Single(r => r.RecordSeq == elected.RecordSeq - 1));
                Assert.Equal("the reset", await Announced(seat, reset));
                var (asked, later) = restarted ? (1_630, 23) : (1_300, 18);                           // one that just started again takes no election for five minutes
                if (restarted)
                {
                    Restarted(seat);
                    StoodFor(asked);
                }

                Assert.Equal("the reset", await Announced(seat, elected));
                Assert.Equal("the reset", await Announced(seat, keptBack));
                Assert.Equal("rung 0", Holds(holder, elected.RecordSeq));
                await OverHttp(Array.Empty<int>(), _ => At(seat, () => VreeService.RunSurveyAsync(VreeService.CurrentView()!)));
                Assert.Equal("the reset", Holds(seat, elected.RecordSeq));

                StoodFor(asked + 200);
                Assert.Equal("the reset", await Announced(seat, elected));
                Assert.Equal("the reset", await Announced(seat, keptBack));
                Assert.Equal($"rung {later}", await Announced(seat, RatifiedRung(later, ranked.Take(5))));      // nobody signed it before the reset was there, 1,320 s or 1,620 s
            });
        }

        /// <summary>
        /// An election took the reset's place, and the seeds, or anyone, announce the reset again. The election keeps its place until it has had its five minutes. The reset is taken
        /// again then, which keeps no later election out. When its own five minutes are over an election from before it has another time, until the reset is announced again.
        /// </summary>
        [Fact]
        public async Task TheResetAndAnElection_TakeTurns()
        {
            var ranked = await StoppedCommittee();
            var elected = (await NextElected(610, 610))!.Value.Record;
            var seat = Place(ranked, 7);
            await WithSeeds(async () =>
            {
                StoodFor(1_300);
                var reset = SeedsReset(_own[seat].Records.Single(r => r.RecordSeq == elected.RecordSeq - 1));
                Assert.Equal("the reset", await Announced(seat, reset));
                StoodFor(1_500);
                Assert.Equal("rung 20", await Announced(seat, RatifiedRung(20, ranked.Take(5))));    // rung 20 opens at 1,500 s
                Assert.Equal("rung 20", await Announced(seat, reset));
                StoodFor(1_770);
                Assert.Equal("rung 20", await Announced(seat, reset));
                StoodFor(1_810);
                Assert.Equal("the reset", await Announced(seat, reset));
                Assert.Equal("the reset", await Announced(seat, elected));
                StoodFor(1_830);
                Assert.Equal("the reset", await Announced(seat, RatifiedRung(20, ranked.Take(5))));
                Assert.Equal("rung 25", await Announced(seat, RatifiedRung(25, ranked.Take(6))));    // one made since is taken at once
                Assert.Equal("rung 25", await Announced(seat, reset));
                StoodFor(2_160);
                Assert.Equal("the reset", await Announced(seat, reset));
                StoodFor(2_430);
                Assert.Equal("the reset", await Announced(seat, elected));
                StoodFor(2_480);
                Assert.Equal("rung 0", await Announced(seat, elected));
                Assert.Equal("the reset", await Announced(seat, reset));                             // that one had its time long ago
                Assert.Equal("the reset", await Announced(seat, elected));
                Assert.Equal("rung 36", await Announced(seat, RatifiedRung(36, ranked.Take(10))));
            });
        }

        /// <summary>
        /// An election is made at 1,500 s, after the reset of 1,300 s, and a member holds it that restarted since, or was off when the reset came, or held the first five until then. Somebody
        /// shows it the reset 20 s later. It keeps the election.
        /// </summary>
        [Theory]
        [InlineData("restarted")]
        [InlineData("was off when the reset came")]
        [InlineData("held the first five")]
        public async Task TheReset_DoesNotUndoAnElectionMadeSince(string member)
        {
            var ranked = await StoppedCommittee();
            var (seat, below) = (Place(ranked, 7), _own[Place(ranked, 7)].Records[^1]);
            await NextElected(610, 610);
            await WithSeeds(async () =>
            {
                if (member == "was off when the reset came") _own[seat].Records = new() { below };
                StoodFor(1_300);
                var reset = SeedsReset(below);
                if (member == "restarted") Assert.Equal("the reset", await Announced(seat, reset));
                StoodFor(1_500);
                Assert.Equal("rung 20", await Announced(seat, RatifiedRung(20, ranked.Take(5))));
                if (member != "held the first five") Restarted(seat);
                StoodFor(1_520);
                Assert.Equal("rung 20", await Announced(seat, reset));
            });
        }

        /// <summary>
        /// Five electors elected themselves and three were off, so nothing began. All are back after the seeds' reset, which its seeds do not follow up. After every turn of the loop somebody
        /// shows each that election, where it holds the reset, and the reset, where it holds the election. With five nobody else can be elected: once the reset had its five minutes they all
        /// hold their election, for the time a committee has to begin. The reset has its five minutes again then, and the election after it. With six the next rung is elected.
        /// </summary>
        [Theory]
        [InlineData(5)]
        [InlineData(6)]
        public async Task ElectorsThatAreBack_HoldAnElection_HoweverOftenTheResetIsShown(int electors)
        {
            await StoppedCommittee(electors, 610);
            var (below, all) = (_own[5].Records[^1], Enumerable.Range(5, electors).ToList());
            var elected = (await NextElected(610, 610))!.Value.Record;
            await NextElected(630, 630);
            await WithSeeds(async () =>
            {
                StoodFor(1_300);
                var reset = SeedsReset(below);
                foreach (var seat in Enumerable.Range(0, electors + 5)) Assert.Equal("the reset", await Announced(seat, reset));
                CasterMembershipRecord? Held(int seat) => _own[seat].Records.FirstOrDefault(r => r.RecordSeq == reset.RecordSeq && VreeElection.IsElectionRecord(r));
                var (since, looks) = (0L, 0);
                for (var stood = 1_320L; looks < 12; stood += 20)
                {
                    Assert.True(stood <= 1_900, $"{electors} electors: no election is held for long, last since {since}");
                    StoodFor(stood);
                    await NextElected(stood, stood);
                    var held = all.Select(seat => (Seat: seat, Record: Held(seat))).Where(h => h.Record != null).ToList();
                    if (held.GroupBy(h => h.Record!.RecordHash).Any(g => g.Count(h => h.Record!.Casters.Any(c => c.Address == _seats[h.Seat].Address)) >= 3)) { if (looks++ == 0) since = stood; }
                    else looks = 0;
                    foreach (var seat in all) await Announced(seat, Held(seat) == null ? elected : reset);
                }
                Assert.InRange(since, 1_480, 1_640);
                if (electors > 5) return;
                var (turns, held5) = (new List<long>(), true);
                for (var stood = since + 240; stood <= since + 700; stood += 20)
                {
                    StoodFor(stood);
                    await NextElected(stood, stood);
                    if (all.All(seat => Held(seat) != null) != held5 && all.All(seat => Held(seat) == null) == held5) { held5 = !held5; turns.Add(stood - since); }
                    foreach (var seat in all) await Announced(seat, Held(seat) == null ? elected : reset);
                }
                Assert.Equal(2, turns.Count);
                Assert.InRange(turns[0], 300, 340);
                Assert.InRange(turns[1] - turns[0], 280, 340);
            });
        }

        /// <summary>This seat's node restarts, and knows of nothing but the records it holds and what it has on disk. Its own clock begins again.</summary>
        private void Restarted(int seat)
        {
            _startedAgain[seat] = _stood;
            (_own[seat].Reset, _own[seat].Survey, _own[seat].Signed) = (null, null, null);
            foreach (var seen in _own[seat].Seen.Values) seen.Clear();
            var given = (IDictionary)typeof(VreeService).GetField("_mySignatures", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            foreach (var key in given.Keys.Cast<string>().Where(k => k.StartsWith(_seats[seat].Address)).ToList()) given.Remove(key);
        }

        /// <summary>
        /// The first five were elected and never begin. Before each turn of the loop somebody looks at what each elector holds and shows it the reset, which two seeds signed that make no block;
        /// where the elector holds that, the first election and the reset again. The next five are elected all the same, when the electors have waited three minutes for the seeds, and hold
        /// their election.
        /// </summary>
        [Fact]
        public async Task OthersAreElected_HoweverOftenTheResetIsShown()
        {
            var ranked = await StoppedCommittee();
            var (below, electors) = (_own[Place(ranked, 7)].Records[^1], Enumerable.Range(5, 15).ToList());
            var elected = (await NextElected(630, 630))!.Value.Record;
            await WithSeeds(async () =>
            {
                var reset = SeedsReset(below);
                (CasterMembershipRecord Record, long At)? next = null;
                for (var stood = 1_210L; stood <= 1_430 && next == null; stood += 20)
                {
                    StoodFor(stood);
                    await ShowsTheReset(electors, elected, reset);
                    next = await NextElected(stood, stood);
                }
                Assert.True(next != null, "nobody was elected");
                Assert.Equal(ranked.Skip(5).Take(5).OrderBy(a => a), Seated(next!.Value.Record));
                StoodFor(next.Value.At + 20);
                await ShowsTheReset(electors, elected, reset);
                Assert.All(electors, seat => Assert.Equal($"rung {next.Value.Record.Rung}", Holds(seat, reset.RecordSeq)));
            });
        }

        /// <summary>Somebody shows each of these electors the reset, and where it holds that already, the first election and the reset again.</summary>
        private Task ShowsTheReset(List<int> electors, CasterMembershipRecord elected, CasterMembershipRecord reset) => OverHttp(Array.Empty<int>(), async host =>
        {
            foreach (var record in new[] { elected, reset })
            {
                foreach (var seat in electors.Where(seat => record == reset || Holds(seat, reset.RecordSeq) == "the reset")) _announced.Enqueue((seat, JsonConvert.SerializeObject(record)));
                await Deliver(host, _ => true);
            }
        });

        /// <summary>
        /// Every elector restarts 200 s after the reset, which its seeds do not follow up. Their own clocks begin again, and so do their rungs: by its rung, an election they make seems older than
        /// the reset. Before each turn of the loop somebody shows them an older election and the reset again. The five elected hold their election all the same once the reset had its five minutes.
        /// </summary>
        [Fact]
        public async Task ElectorsThatAllRestartedAfterTheReset_ElectOthers()
        {
            var ranked = await StoppedCommittee();
            var (below, absent) = (_own[Place(ranked, 7)].Records[^1], Enumerable.Range(0, 3).Select(rank => Place(ranked, rank)).ToList());
            var (kept, there) = (RatifiedRung(0), Enumerable.Range(5, 15).Except(absent).ToList());
            _off.UnionWith(absent);
            await WithSeeds(async () =>
            {
                StoodFor(1_300);
                var reset = SeedsReset(below);
                foreach (var seat in there) Assert.Equal("the reset", await Announced(seat, reset));
                StoodFor(1_500);
                there.ForEach(Restarted);
                for (var stood = 1_820L; ; stood += 20)
                {
                    StoodFor(stood);
                    await ShowsTheReset(there, kept, reset);
                    var held = there.Select(seat => _own[seat].Records.Single(r => r.RecordSeq == reset.RecordSeq)).Where(VreeElection.IsElectionRecord).GroupBy(r => r.RecordHash).ToList();
                    if (held.Any(g => g.First().Rung > 0 && g.Count() == there.Count)) break;
                    Assert.True(stood <= 1_820 + 420, "nobody was elected");
                    await NextElected(stood, stood);
                }
            });
        }

        /// <summary>
        /// The electors are back right after the reset, which its seeds do not follow up. They leave the seeds three minutes, in the election at the end of a term too, and none before the
        /// reset takes the place of an election for good. The election they make then is taken by every one of them.
        /// </summary>
        [Theory]
        [InlineData(false, 1_300, 1_480)]
        [InlineData(true, 1_300, 1_480)]
        [InlineData(false, 1_160, 1_160)]
        public async Task TheElectorsLeaveTheSeedsThreeMinutes_AndTakeTheElectionAfterThem(bool rotation, long at, long until)
        {
            List<string> ranked;
            if (rotation)
            {
                await AtTheEndOfATerm(false, seats: 20);
                ranked = VreeService.CurrentView()!.Epoch.Ranked;
                await RunCommittee(1_204, _ => _seats, Honest);
                foreach (var node in _own.Values) foreach (var seen in node.Seen.Values) seen.Clear();
                StandsFor(at);
            }
            else ranked = await StoppedCommittee(15, at);
            Assert.Equal(rotation, VreeService.CurrentView()!.IsRotation);
            _off.UnionWith(Enumerable.Range(0, 5).Select(rank => Place(ranked, rank)));
            var there = Enumerable.Range(5, 15).Except(_off).ToList();
            await WithSeeds(async () =>
            {
                var reset = SeedsReset(_own[there[0]].Records[^1]);
                foreach (var seat in there) Assert.Equal("the reset", await Announced(seat, reset));
                var next = await NextElected(at + 5, at + 265);
                Assert.True(next != null, "nobody was elected");
                Assert.InRange(next!.Value.At, until, until + 60);
                Assert.All(there, seat => Assert.Equal($"rung {next.Value.Record.Rung}", Holds(seat, reset.RecordSeq)));
            });
        }

        /// <summary>
        /// The electors are back right after the reset, all of them, and nobody was elected before. When the seeds had their three minutes the first five are elected. Their rung does not say
        /// that it was made since, but every elector signed it only now and takes it at once.
        /// </summary>
        [Fact]
        public async Task TheFirstFive_ElectedAfterTheReset_TakeItsPlace()
        {
            _ownMarks = true;
            var ranked = await StoppedCommittee(15, 1_300);
            var electors = Enumerable.Range(5, 15).ToList();
            await WithSeeds(async () =>
            {
                var reset = SeedsReset(_own[5].Records[^1]);
                foreach (var seat in electors) Assert.Equal("the reset", await Announced(seat, reset));
                var next = await NextElected(1_305, 1_545);
                Assert.True(next != null, "nobody was elected");
                Assert.Equal((0, true), (next!.Value.Record.Rung, Seated(next.Value.Record).SequenceEqual(ranked.Take(5).OrderBy(a => a))));
                Assert.InRange(next.Value.At, 1_480, 1_540);
                Assert.All(electors, seat => Assert.Equal("rung 0", Holds(seat, reset.RecordSeq)));

                Restarted(electors[3]);                                                               // it signed that before now, whoever asks for it again
                StoodFor(next.Value.At + 380);
                Assert.Equal("the reset", await Announced(electors[3], reset));
                StoodFor(next.Value.At + 620);                                                        // the seeds have had their three minutes, and nobody else's word counts any more
                _casts = _ => false;                                                                  // it finds nobody casting, and nobody shows it the election
                await SignsTheFirstRung(electors[3], Enumerable.Range(0, _seats.Count).Where(s => s != electors[3]).ToArray());
                Assert.Equal("the reset", await Announced(electors[3], next.Value.Record));
            });
        }

        /// <summary>This seat's node surveys the others and then gives its signature on rung 0 to whoever asks.</summary>
        private async Task SignsTheFirstRung(int seat, params int[] silent)
        {
            VreeSignatureAnswer? answer = null;
            await OverHttp(silent, _ => At(seat, async () =>
            {
                await VreeService.RunSurveyAsync(VreeService.CurrentView()!);
                answer = Answered<VreeSignatureAnswer>(Api().GetElectionSignature(700, 0));
            }));
            Assert.True(!string.IsNullOrEmpty(answer!.Signature), $"it does not sign rung 0: {answer.Refusal}");
        }

        /// <summary>An elector that did not sign the first five's election saw it ratified at 1,000 s. Asked for its signature at 1,280 s it gives it, and the reset takes the place of those all the same.</summary>
        [Fact]
        public async Task ASignatureOnTheFirstRung_GivesThoseItSeatsNoMoreTime()
        {
            _ownMarks = true;
            var ranked = await StoppedCommittee(15, 1_000);
            var (seat, below) = (Place(ranked, 12), _own[5].Records[^1]);
            await WithSeeds(async () =>
            {
                Assert.Equal("rung 0", await Announced(seat, RatifiedRung(0)));
                StoodFor(1_280);
                await SignsTheFirstRung(seat);
                Assert.Equal("rung 0", await Announced(seat, SeedsReset(below)));
                StoodFor(1_310);
                Assert.Equal("the reset", await Announced(seat, SeedsReset(below)));
            });
        }

        /// <summary>
        /// The collector of the election restarted at 1,620 s, so its rung is one that nobody else collects any more by then. Its members take it for a new one all the same, as does an elector
        /// that restarted too, and keep it when the reset is shown.
        /// </summary>
        [Fact]
        public async Task AMemberTakesAnElection_WhoseCollectorIsSomeRungsBehind()
        {
            var ranked = await StoppedCommittee();
            var (member, alike) = (Place(ranked, 7), Place(ranked, 12));
            await WithSeeds(async () =>
            {
                StoodFor(1_300);
                var reset = SeedsReset(_own[member].Records[^1]);
                foreach (var seat in new[] { member, alike }) Assert.Equal("the reset", await Announced(seat, reset));
                StoodFor(1_620);
                Restarted(alike);
                StoodFor(2_460);
                Assert.Equal("the reset", await Announced(alike, RatifiedRung(3, ranked.Take(5))));    // its five minutes for the reset count from the first election it is shown
                StoodFor(2_770);
                var election = RatifiedRung(13, ranked.Take(5));                                       // rung 14 is open for who restarted at 1,620 s, and 41 for the others
                foreach (var seat in new[] { member, alike })
                {
                    Assert.Equal("rung 13", await Announced(seat, election));
                    Assert.Equal("rung 13", await Announced(seat, reset));
                }
            });
        }

        /// <summary>
        /// The next five were elected after the reset, and never begin. The reset is taken again when they had their five minutes, and nobody is elected for three more: not the same five
        /// either, which the electors do not count as down yet. The same when half of the electors restarted and one of them collected the rung, which nobody collected any more by the
        /// clock of its members.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheReset_TakenAgain_HasThreeMinutesBeforeTheSameFiveAreElected(bool behind)
        {
            var ranked = await StoppedCommittee(15, 1_000);
            _off.UnionWith(Enumerable.Range(0, 5).Select(rank => Place(ranked, rank)));
            var there = Enumerable.Range(5, 15).Except(_off).ToList();
            if (behind) for (var rank = 10; rank < 15; rank++) Restarted(Place(ranked, rank));
            await WithSeeds(async () =>
            {
                StoodFor(1_300);
                var reset = SeedsReset(_own[there[0]].Records[^1]);
                foreach (var seat in there) Assert.Equal("the reset", await Announced(seat, reset));
                (CasterMembershipRecord Record, long At) next = (RatifiedRung(8, ranked.Take(5)), 1_830);
                if (behind)
                {
                    StoodFor(next.At);
                    foreach (var seat in there) Assert.Equal("rung 8", await Announced(seat, next.Record));
                }
                else next = (await NextElected(1_305, 1_545))!.Value;
                StoodFor(next.At + 330);
                foreach (var seat in there) Assert.Equal("the reset", await Announced(seat, reset));
                Assert.Null(await NextElected(next.At + 335, next.At + 495));
                var again = await NextElected(next.At + 520, next.At + 580);
                Assert.Equal(Seated(next.Record), Seated(again!.Value.Record));
            });
        }

        /// <summary>
        /// A seed that is no elector took the reset. It heard of no election, and is shown those of the stall one after the other. When the reset had its five minutes it takes one, but as
        /// that was made long ago, the reset is back as soon as it is announced and has five minutes more. An election that was made since has its time. When those never begin,
        /// none that seats three of them again has. The same when it restarted, and its five minutes count from the first election it is shown.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASeedThatIsNoElector_IsNotKeptFromTheReset_ByOneOldElectionAfterAnother(bool restarted)
        {
            var ranked = await StoppedCommittee();
            await WithSeeds(async () =>
            {
                StoodFor(1_300);
                var reset = SeedsReset(_own[0].Records[^1]);
                Assert.Equal("the reset", await Announced(0, reset));
                if (restarted) Restarted(0);
                foreach (var (stood, rung) in new[] { (1_580, 2), (1_620, 5), (1_640, 9), (1_930, 12) })
                {
                    StoodFor(stood);
                    Assert.Equal(stood == 1_930 || (stood == 1_620 && !restarted) ? $"rung {rung}" : "the reset", await Announced(0, RatifiedRung(rung, ranked.Take(5))));
                    Assert.Equal("the reset", await Announced(0, reset));
                }
                Assert.Equal("rung 26", await Announced(0, RatifiedRung(26, ranked.Take(5))));         // it opens at 1,860 s
                Assert.Equal("rung 26", await Announced(0, reset));
                StoodFor(2_270);
                Assert.Equal("the reset", await Announced(0, reset));
                StoodFor(2_550);
                Assert.Equal("the reset", await Announced(0, RatifiedRung(37, ranked.Take(7))));       // seats three of them
                Assert.Equal("rung 36", await Announced(0, RatifiedRung(36, ranked.Take(8))));
            });
        }

        /// <summary>
        /// The seeds reset the chain at 1,600 s and do not answer. A rung with the next five, made before that and kept back, is shown to every elector when their three minutes are over.
        /// Nobody takes it, so the next five are elected with a rung of their own. The same when all but its members are shown it after the reset had its five minutes, and take it, and then
        /// the reset again.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARungFromBeforeTheReset_ShownAfterIt_KeepsItsMembersFromNoOtherRung(bool takenAgain)
        {
            var ranked = await StoppedCommittee();
            var elected = (await NextElected(610, 610))!.Value.Record;
            var there = Enumerable.Range(5, 15).Except(Enumerable.Range(0, 5).Select(rank => Place(ranked, rank))).ToList();
            await WithSeeds(async () =>
            {
                StoodFor(1_600);
                var reset = SeedsReset(_own[there[0]].Records.Single(r => r.RecordSeq == elected.RecordSeq - 1));
                foreach (var seat in Enumerable.Range(5, 15)) Assert.Equal("the reset", await Announced(seat, reset));
                var shown = takenAgain ? 1_910 : 1_790;
                StoodFor(shown);
                var keptBack = RatifiedRung(16, ranked.Take(5));
                foreach (var seat in takenAgain ? Enumerable.Range(5, 15).Where(seat => keptBack.Casters.All(c => c.Address != _seats[seat].Address)) : there)
                {
                    Assert.Equal(takenAgain ? "rung 16" : "the reset", await Announced(seat, keptBack));
                    Assert.Equal("the reset", await Announced(seat, reset));
                }
                var next = await NextElected(shown + 5, shown + 65);
                Assert.True(next != null, "nobody was elected");
                Assert.Equal(Seated(keptBack), Seated(next!.Value.Record));
                Assert.All(there, seat => Assert.Equal($"rung {next.Value.Record.Rung}", Holds(seat, elected.RecordSeq)));
            });
        }

        /// <summary>
        /// Until twenty minutes an election takes the reset's place whenever it was made, and past them the reset takes it back at once. An election of members that never began, with one
        /// more, does not take the reset's place though it was made since: they cannot begin. The electors sign nothing for three minutes after they took the reset past twenty minutes.
        /// </summary>
        [Fact]
        public async Task AnElectionThatOutranksTheReset_DoesSoForTwentyMinutes_AndOneThatCannotBegin_NotAfterThem()
        {
            var ranked = await StoppedCommittee();
            var elected = (await NextElected(610, 610))!.Value.Record;
            var seat = Place(ranked, 7);
            var below = _own[seat].Records.Single(r => r.RecordSeq == elected.RecordSeq - 1);
            var reset = SeedsReset(below);
            _own[seat].Records.Remove(_own[seat].Records.Single(r => r.RecordSeq == elected.RecordSeq));  // a node that was off when they were elected
            await WithSeeds(async () =>
            {
                StoodFor(1_000);
                Assert.Equal("the reset", await Announced(seat, reset));
                Assert.False(await Holds());
                StoodFor(1_190);
                Assert.Equal("rung 0", await Announced(seat, elected));
                Assert.Equal("rung 0", await Announced(seat, reset));
                StoodFor(1_230);
                Assert.Equal("the reset", await Announced(seat, reset));

                var other = Place(ranked, 8);                                                         // this one takes it without an election before it
                _own[other].Records = new() { below };
                _own[other].Seen.Values.ToList().ForEach(seen => seen.Clear());
                Assert.Equal("the reset", await Announced(other, reset));
                foreach (var each in new[] { seat, other }) Assert.True(await Holds(each));

                async Task<bool> Holds(int? at = null)
                {
                    var holds = false;
                    await At(at ?? seat, () => { holds = VreeElection.WithinRatifiedHold(CasterMembershipStore.HeldElection(), elected.EpochHash, TimeUtil.GetTime()); return Task.CompletedTask; });
                    return holds;
                }

                StoodFor(1_470);
                await OverHttp(Array.Empty<int>(), _ => At(seat, () => VreeService.RunSurveyAsync(VreeService.CurrentView()!)));
                Assert.Equal("the reset", await Announced(seat, RatifiedRung(19, ranked.Take(1))));
                Assert.Equal("rung 20", await Announced(seat, RatifiedRung(20, ranked.Take(5))));
            });
        }
    }
}
