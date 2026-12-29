using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VreeRungReplaceHeight a later rung keeps the members of the one before and replaces only those its electors
    /// found down. Under the old scheme every rung drew a fresh window of five, so electors able to block ratification
    /// could withhold their signatures until a window gave them a majority of the seats, and then sign it.
    /// </summary>
    public partial class VreeElectionTests
    {
        private static readonly List<string> Twenty = Enumerable.Range(0, 20).Select(i => $"a{i:00}").ToList();

        private static VreeElection.SignFacts AllowedWithDown(params string[] down) => new()
        {
            IsElector = true, CommitteeUnreachable = true, SurveyFresh = true, Down = new HashSet<string>(down, StringComparer.Ordinal),
        };

        private List<Member> Ratifiers(VreeElection.ElectionView view) =>
            view.Epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal).Take(view.Epoch.RatifyNeeded).Select(Of).ToList();

        [Fact]
        public void Scheme2_ALaterRungKeepsTheMembersThatAnswer_AndReplacesOnlyThoseFoundDown()
        {
            Assert.Equal(Twenty.Take(5), VreeElection.Composition(Twenty, null));

            var replaced = VreeElection.ReplacementsFor(Twenty, 1, a => a is "a01" or "a03");
            Assert.Equal(new[] { "a01", "a03" }, replaced);
            Assert.Equal(new[] { "a00", "a02", "a04", "a05", "a06" }, VreeElection.Composition(Twenty, replaced));

            // A replacement found down too is passed over in its turn.
            replaced = VreeElection.ReplacementsFor(Twenty, 1, a => a is "a01" or "a05");
            Assert.Equal(new[] { "a01", "a05" }, replaced);
            Assert.Equal(new[] { "a00", "a02", "a03", "a04", "a06" }, VreeElection.Composition(Twenty, replaced));
            Assert.Null(VreeElection.ReplacedRefusal(Twenty, 1, replaced));

            // Nobody down: no later rung, however late. At most five a rung.
            Assert.Empty(VreeElection.ReplacementsFor(Twenty, 6, _ => false));
            Assert.Equal(5, VreeElection.ReplacementsFor(Twenty, 1, _ => true).Count);
            Assert.Equal(10, VreeElection.ReplacementsFor(Twenty, 2, _ => true).Count);
            Assert.Empty(VreeElection.ReplacementsFor(Twenty, 0, _ => true));
        }

        [Fact]
        public void Scheme2_TheReplacedListMustBeOneSomeRungCouldGive()
        {
            Assert.Contains("rung 0", VreeElection.ReplacedRefusal(Twenty, 0, new[] { "a01" }));
            Assert.Contains("replaces nobody", VreeElection.ReplacedRefusal(Twenty, 1, Array.Empty<string>()));
            Assert.Contains("rank order", VreeElection.ReplacedRefusal(Twenty, 1, new[] { "a03", "a01" }));
            Assert.Contains("rank order", VreeElection.ReplacedRefusal(Twenty, 1, new[] { "a01", "a01" }));
            Assert.Contains("did not sit", VreeElection.ReplacedRefusal(Twenty, 1, new[] { "a09" }));
            // The sixth replaced while the first five all still sit: it never sat in the rung.
            Assert.Contains("did not sit", VreeElection.ReplacedRefusal(Twenty, 1, new[] { "a05" }));
            Assert.Null(VreeElection.ReplacedRefusal(Twenty, 1, new[] { "a00", "a05" }));
            Assert.Contains("did not sit", VreeElection.ReplacedRefusal(Twenty, 1, new[] { "a01", "a06" }));
            Assert.Null(VreeElection.ReplacedRefusal(Twenty, 1, new[] { "a01", "a05", "a06" }));
            Assert.Contains("not a candidate", VreeElection.ReplacedRefusal(Twenty, 1, new[] { "zz" }));
            Assert.Contains("more than", VreeElection.ReplacedRefusal(Twenty, 1, Twenty.Take(6).ToList()));
            Assert.Contains("too few", VreeElection.ReplacedRefusal(Twenty.Take(5).ToList(), 1, new[] { "a00" }));
        }

        /// <summary>
        /// The finding: electors that withhold their signatures on rung 0 waited for a later rung to seat them. From the
        /// height, with every member of rung 0 answering, an honest elector signs no later rung at all, with or without a
        /// member replaced: the only seats on offer stay rung 0's. Below the height a later rung was a fresh window.
        /// </summary>
        [Fact]
        public void Scheme2_ElectorsThatWithholdTheirSignatures_GetNoFreshDraw()
        {
            StallAt(H, VreeElection.ElectSeconds + 10 * VreeElection.RungSeconds);   // rung 10 is open by the tip's age
            var view = View();
            var rung0 = VreeElection.Composition(view.Epoch.Ranked, null);

            // Below the height: rung 1 is signed with everyone answering, and it is another five.
            Assert.Null(VreeElection.SignRefusal(view, 1, Allowed()));
            Assert.Empty(view.Build(1).Casters.Select(c => c.Address).Intersect(rung0));

            Globals.VreeRungReplaceHeight = 1;
            Assert.Null(VreeElection.SignRefusal(view, 0, Allowed()));
            for (var rung = 1; rung <= 10; rung++)
            {
                Assert.StartsWith("rule 9", VreeElection.SignRefusal(view, rung, Allowed()));
                foreach (var member in rung0)
                    Assert.StartsWith("rule 9", VreeElection.SignRefusal(view, rung, Allowed(), new[] { member }));
            }

            // A member this elector found down is replaced by the next one ranked, and nothing else changes.
            Assert.Null(VreeElection.SignRefusal(view, 1, AllowedWithDown(rung0[2]), new[] { rung0[2] }));
            var record = view.Build(1, new[] { rung0[2] });
            Assert.Equal(rung0.Where(a => a != rung0[2]).Append(view.Epoch.Ranked[5]).OrderBy(a => a, StringComparer.Ordinal),
                record.Casters.Select(c => c.Address));
        }

        [Fact]
        public void Scheme2_ARatifiedLaterRung_IsTakenOnlyAsTheRungItsReplacedMembersGive()
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
            var view = View();
            var rung0 = VreeElection.Composition(view.Epoch.Ranked, null);
            var replaced = new List<string> { rung0[1] };
            var ratifiers = Ratifiers(view);

            var record = Signed(view.Build(1, replaced), ratifiers);
            Assert.Equal(VreeElection.SchemeVersionV2, record.SchemeVersion);
            Assert.True(CasterMembershipStore.ValidateSuccessor(_head, record, out var why), why);

            // Other members than its replaced list gives, hashed and signed by the same two thirds.
            var chosen = view.Build(1, replaced);
            var outsider = Of(view.Epoch.Ranked[9]);
            chosen.Casters[0] = new CasterInfo { Address = outsider.Address, PeerIP = outsider.Ip, PublicKey = outsider.Pub };
            chosen.Casters = chosen.Casters.OrderBy(c => c.Address, StringComparer.Ordinal).ToList();
            chosen.RecordHash = CasterMembershipStore.ComputeRecordHash(chosen);
            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, Signed(chosen, ratifiers), out why));
            Assert.Contains("not the rung", why);

            // A later rung that replaces nobody, ratified anyway.
            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, Signed(view.Build(1, new List<string>()), ratifiers), out why));
            Assert.Contains("replaces nobody", why);

            // The replaced list is covered by the hash and the signatures.
            var altered = Signed(view.Build(1, replaced), ratifiers);
            altered.Replaced = new List<string> { rung0[3] };
            altered.RecordHash = CasterMembershipStore.ComputeRecordHash(altered);
            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, altered, out _));

            // A rung of the old scheme, from the height.
            Globals.VreeRungReplaceHeight = long.MaxValue;
            var old = Signed(view.Build(1), ratifiers);
            Globals.VreeRungReplaceHeight = 1;
            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, old, out why));
            Assert.Contains("scheme", why);
        }

        /// <summary>
        /// End to end: three of rung 0 are down. Rung 1's collector asks each elector to sign it with
        /// the three replaced (GetElectionSignature, as the route passes it on); each signs only what its own probe found down.
        /// </summary>
        [Fact]
        public async Task Scheme2_ElectorsSignALaterRung_ReplacingOnlyWhatTheirOwnProbeFoundDown()
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
            var view = View();
            var rung0 = VreeElection.Composition(view.Epoch.Ranked, null);
            var dead = rung0.Take(3).ToHashSet(StringComparer.Ordinal);

            // An elector whose probe found everyone answering refuses to replace anyone.
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true);
            _who.Value = Of(rung0[4]);
            Assert.Contains("rule 9", VreeService.AnswerSignature(H, 1, rung0[0]).Refusal);

            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true, down: dead);
            VreeService.HttpGet = (ip, path) =>
            {
                if (!_byIp.TryGetValue(ip, out var member) || dead.Contains(member.Address) || !path.StartsWith("GetElectionSignature/"))
                    return Task.FromResult<string?>(null);
                _who.Value = member;
                return Task.FromResult<string?>(JsonConvert.SerializeObject(AnswerTo(path)));
            };
            VreeService.HttpPost = (_, _, _) => Task.FromResult<string?>("Appended");

            var replaced = VreeElection.ReplacementsFor(view.Epoch.Ranked, 1, dead.Contains);
            Assert.Equal(rung0.Take(3), replaced);
            var collector = Of(view.CollectorOf(1)!);
            _who.Value = collector;
            Globals.ValidatorAddress = collector.Address;
            await VreeService.CollectRungAsync(view, 1, collector.Address, replaced);

            var head = CasterMembershipStore.GetCurrent()!;
            Assert.Equal(1, head.Rung);
            Assert.Equal(VreeElection.SchemeVersionV2, head.SchemeVersion);
            Assert.Equal(replaced, head.Replaced);
            Assert.Equal(new[] { rung0[3], rung0[4], view.Epoch.Ranked[5], view.Epoch.Ranked[6], view.Epoch.Ranked[7] }.OrderBy(a => a, StringComparer.Ordinal),
                head.Casters.Select(c => c.Address));
        }

        /// <summary>
        /// Twelve electors; eight sign. Two members are each found down by eight electors, but only four found both down: a list
        /// replacing both could get four signatures. The list proposed is backed whole by eight of the same electors.
        /// </summary>
        [Fact]
        public void Scheme2_TheProposedListIsBackedWholeByEnoughOfTheSameElectors()
        {
            var views = new List<HashSet<string>>();
            for (var i = 0; i < 4; i++) views.Add(new HashSet<string> { "a00", "a01" });
            for (var i = 0; i < 4; i++) views.Add(new HashSet<string> { "a00" });
            for (var i = 0; i < 4; i++) views.Add(new HashSet<string> { "a01" });

            Assert.Equal(new[] { "a00" }, VreeElection.AgreedReplacements(Twenty, 1, views, 8));
            Assert.Equal(new[] { "a00", "a01" }, VreeElection.AgreedReplacements(Twenty, 1, views, 4));
            Assert.Empty(VreeElection.AgreedReplacements(Twenty, 1, views, 9));
            Assert.Empty(VreeElection.AgreedReplacements(Twenty, 0, views, 1));
        }

        /// <summary>
        /// As above, and the first two rungs do not make the same choice of the two: with one order for all, whoever is left in would be so in every rung. Those that all found down are replaced
        /// whomever the rung begins with, and where more are down than others are left, those first in rank are.
        /// </summary>
        [Fact]
        public void Scheme2_EachRungBeginsWithAnotherOneOfTheFive()
        {
            var views = Enumerable.Range(0, 12).Select(i => new HashSet<string> { "a03", "a04", "a06" }).ToList();
            foreach (var view in views.Take(8)) view.Add("a00");
            foreach (var view in views.Skip(4)) view.Add("a01");

            Assert.Equal(new[] { "a00", "a03", "a04", "a06" }, VreeElection.AgreedReplacements(Twenty, 1, views, 8));
            Assert.Equal(new[] { "a01", "a03", "a04", "a06" }, VreeElection.AgreedReplacements(Twenty, 2, views, 8));
            foreach (var rung in new[] { 3, 4, 5, 6, 7, 1_000, int.MaxValue })
                Assert.Equal(new[] { "a03", "a04", "a06" }, VreeElection.AgreedReplacements(Twenty, rung, views, 8).Skip(1));

            var eight = Enumerable.Repeat(Twenty.Take(8).ToHashSet(), 12).ToList();
            foreach (var rung in Enumerable.Range(1, 10))
                Assert.Equal(Twenty.Take(5), VreeElection.AgreedReplacements(Twenty.Take(10).ToList(), rung, eight, 8));
            Assert.Empty(VreeElection.AgreedReplacements(Twenty.Take(3).ToList(), 5, eight, 8));
        }

        /// <summary>
        /// Three of the first five are down, and eight honest electors reported them. Two dishonest ones report the member the rung begins with, which is one of them and answers just enough of the
        /// others. The list begun with it replaces nobody else. The collector takes the one that leaves in none of those it found down itself; one that found nobody down goes by the rung's own.
        /// </summary>
        [Fact]
        public void Scheme2_TheListLeavesInTheFewestThatTheCollectorFoundDown()
        {
            var down = new HashSet<string> { "a00", "a01", "a02" };
            var views = Enumerable.Range(0, 10).Select(i => i < 2 ? new HashSet<string>(down) : new HashSet<string>(down) { "a03" }).Concat(Enumerable.Repeat(new HashSet<string> { "a03" }, 2)).ToList();

            Assert.Equal(new[] { "a03" }, VreeElection.AgreedReplacements(Twenty, 4, views, 10));
            foreach (var rung in new[] { 1, 2, 3, 4, 5, 1_000, int.MaxValue })
                Assert.Equal(down, VreeElection.BestReplacements(Twenty, rung, views, 10, down));
            foreach (var own in new[] { null, new HashSet<string>() }) Assert.Equal(new[] { "a03" }, VreeElection.BestReplacements(Twenty, 4, views, 10, own));
            Assert.Empty(VreeElection.BestReplacements(Twenty, 0, views, 10, down));
            Assert.Empty(VreeElection.BestReplacements(Twenty, 1, views, 13, down));
        }

        /// <summary>The signature by which a rung's collector asks for this.</summary>
        private string AskOf(VreeElection.ElectionView view, int rung, string of, string? by = null) =>
            Of(by ?? view.CollectorOf(rung)!) is var m ? SignatureService.CreateSignature(VreeService.AskMessage(view.TipHeight, of), m.Key, m.Pub) : "";

        /// <summary>What a rung's collector sends to an elector to have a mark or a report of it.</summary>
        private string AskFor(VreeElection.ElectionView view, int rung, string elector, string? by = null) => AskOf(view, rung, VreeService.ReportsFor(view, rung, elector), by);

        /// <summary>Reports of these electors for a round, each of the members named as down.</summary>
        private List<VreeDownReport> Reports(VreeElection.ElectionView view, int rung, string round, IEnumerable<string> electors, params string[] down) => electors.Select(Of)
            .Select(m => new VreeDownReport { Elector = m.Address, Down = down.ToList(), Signature = SignatureService.CreateSignature(VreeService.ReportMessage(view, rung, round, down), m.Key, m.Pub) }).ToList();

        /// <summary>This node is that elector now, and its probe finds these down.</summary>
        private void Is(string elector, params string[] down)
        {
            _who.Value = Of(elector);
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true, down: down.ToHashSet(StringComparer.Ordinal));
        }

        /// <summary>What an elector tells a rung's collector: a mark, or with a round its report.</summary>
        private VreeSignatureAnswer Tells(VreeElection.ElectionView view, int rung, string elector, string? round = null, params string[] down)
        {
            Is(elector, down);
            return VreeService.AnswerSignature(H, rung, null, AskFor(view, rung, elector), round);
        }

        /// <summary>What an elector that finds these down answers the rung's collector, which shows it reports for a list.</summary>
        private VreeSignatureAnswer Shown(VreeElection.ElectionView view, int rung, string elector, string[] list, List<string> marks, List<VreeDownReport> reports, params string[] down)
        {
            Is(elector, down);
            return VreeService.AnswerSignature(H, rung, string.Join(",", list), AskOf(view, rung, view.Build(rung, list).RecordHash), shown: new VreeSignatureRequest { Marks = marks, Reports = reports });
        }

        private static System.Collections.Concurrent.ConcurrentDictionary<string, (long At, string Mark)> MarksGiven =>
            (System.Collections.Concurrent.ConcurrentDictionary<string, (long At, string Mark)>)typeof(VreeService).GetField("_marks", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;

        /// <summary>
        /// An elector that did not find a member down signs a rung that replaces it when two thirds of the electors reported it down to the rung's collector, and only then: not on fewer
        /// reports, nor where one counts twice, is altered, is not signed by who it names, is for another rung or round or of no elector, nor for anyone but the collector.
        /// </summary>
        [Fact]
        public void Scheme2_AnElectorSignsWhatTwoThirdsReportedDown_AndNothingLess()
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
            var view = View();
            var need = view.Epoch.RatifyNeeded;
            var (gone, other) = (view.Epoch.Ranked[0], view.Epoch.Ranked[2]);
            var electors = view.Epoch.Electors.Keys.Where(a => a != gone).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var elector = electors.First(a => a != view.CollectorOf(1) && a != other);
            var marks = new List<string> { "another's", Tells(view, 1, elector).Mark! };
            var round = VreeService.RoundOf(marks);
            var asked = AskOf(view, 1, view.Build(1, new[] { gone }).RecordHash);
            Is(elector, other);
            VreeSignatureAnswer Ask(List<VreeDownReport>? reports, string? by = null, List<string>? named = null) =>
                VreeService.AnswerSignature(H, 1, gone, by ?? asked, shown: new VreeSignatureRequest { Marks = named ?? marks, Reports = reports! });

            var enough = Reports(view, 1, round, electors.Take(need), gone);
            var fewer = enough.Take(need - 1).ToList();
            List<VreeDownReport> And(VreeDownReport last) => fewer.Append(last).ToList();
            var one = new[] { electors[need - 1] };
            VreeDownReport Copy(Action<VreeDownReport> change) { var r = JsonConvert.DeserializeObject<VreeDownReport>(JsonConvert.SerializeObject(enough[^1]))!; change(r); return r; }
            var refused = new Dictionary<string, List<VreeDownReport>?>
            {
                ["none"] = null, ["no reports"] = new(), ["one short"] = fewer, ["one twice"] = And(fewer[0]), ["an empty one"] = And(new VreeDownReport()), ["null"] = And(null!),
                ["of another member"] = And(Reports(view, 1, round, one, other)[0]), ["altered"] = And(Reports(view, 1, round, one, other).Select(r => { r.Down = new() { gone }; return r; }).Single()),
                ["of another elector"] = And(Copy(r => r.Signature = enough[0].Signature)), ["for another rung"] = And(Reports(view, 2, round, one, gone)[0]),
                ["for another round"] = And(Reports(view, 1, VreeService.RoundOf(marks.Take(1)), one, gone)[0]),
                ["of no elector"] = And(Reports(view, 1, round, new[] { _head.Casters[0].Address }, gone)[0]),
                ["with a stranger's name"] = And(Reports(view, 1, round, one, gone, "nobody")[0]),
            };
            foreach (var (what, reports) in refused)
                Assert.True(Ask(reports).Refusal.StartsWith("rule 9") && Ask(reports).Signature == "", $"{what}: {Ask(reports).Refusal}");
            // Those of fewer hold, and were looked at. The same signatures under a report of one member more do not.
            var more = Reports(view, 1, round, one, gone, other).Concat(fewer.Select(r => new VreeDownReport { Elector = r.Elector, Down = new() { gone, other }, Signature = r.Signature })).ToList();
            Assert.StartsWith("rule 9", VreeService.AnswerSignature(H, 1, $"{gone},{other}", AskOf(view, 1, view.Build(1, new[] { gone, other }).RecordHash), shown: new VreeSignatureRequest { Marks = marks, Reports = more }).Refusal);
            foreach (var by in new[] { "", "x.y", AskOf(view, 1, view.Build(1, new[] { gone }).RecordHash, elector), AskOf(view, 1, view.Build(1, new[] { gone, other }).RecordHash), AskOf(view, 2, view.Build(1, new[] { gone }).RecordHash) })
                Assert.Equal("", Ask(enough, by).Signature);
            Assert.StartsWith("rule 9", Ask(Reports(view, 1, VreeService.RoundOf(marks.Take(1)), electors.Take(need), gone), named: marks.Take(1).ToList()).Refusal);        // a round without its mark
            Assert.StartsWith("rule 9", VreeService.AnswerSignature(H, 1, gone, asked, shown: new VreeSignatureRequest { Marks = null!, Reports = enough }).Refusal);

            // Nor does it look at a single report for anybody else: each costs a signature check.
            var looked = new List<string>();
            SignatureService.BeforeVerifyOfForTests = looked.Add;
            try { Ask(Reports(view, 1, round, electors.Take(need), gone, other), AskOf(view, 1, view.Build(1, new[] { gone }).RecordHash, elector)); }
            finally { SignatureService.BeforeVerifyOfForTests = null; }
            Assert.Empty(looked);

            var signed = Ask(enough);
            Assert.True(SignatureService.VerifySignature(elector, CasterMembershipStore.CanonicalPayload(view.Build(1, new[] { gone })), signed.Signature), signed.Refusal);
        }

        /// <summary>
        /// The network fell into three parts, and three dishonest electors reach everyone. They say all honest ones are down, one of them collects the rung, and each honest one is reported down by
        /// two thirds: by the other two parts and by the three. Nobody but the three found all of the list down, or all but one part's own. No list with members of two parts is signed.
        /// </summary>
        [Fact]
        public void Scheme2_MembersThatNoTwoThirdsFoundDownTogether_AreNotAllReplaced()
        {
            for (var i = 0; i < 3; i++) _electors.Add(NewMember());
            VreeElection.ClearCachesForTests();
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + 5 * VreeElection.RungSeconds + 5);
            var view = View();
            var (ranked, need) = (view.Epoch.Ranked, view.Epoch.RatifyNeeded);
            Assert.Equal((15, 10), (ranked.Count, need));
            const int rung = 4;
            var liars = ranked.Where(a => a != view.CollectorOf(rung)).Skip(8).Take(2).Append(view.CollectorOf(rung)!).ToList();
            var honest = ranked.Except(liars).ToList();
            string[] Finds(string elector) => honest.Where(a => honest.IndexOf(a) % 3 != honest.IndexOf(elector) % 3).ToArray();

            var marks = honest.Select(a => Tells(view, rung, a, null, Finds(a)).Mark!).ToList();
            var round = VreeService.RoundOf(marks);
            var reports = honest.Select(a => Tells(view, rung, a, round, Finds(a)).Report!).Concat(Reports(view, rung, round, liars, honest.ToArray())).ToList();
            var lists = new[] { new[] { 0, 1 }, new[] { 0, 1, 2 }, new[] { 0, 1, 2, 3 }, new[] { 0, 3, 4 } }.Select(l => l.Select(i => honest[i]).ToArray()).ToList();
            foreach (var list in lists)
            {
                Assert.All(list, a => Assert.InRange(reports.Count(r => r.Down.Contains(a)), need, 15));
                Assert.Empty(honest.Where(a => Shown(view, rung, a, list, marks, reports, Finds(a)) is var answer && answer.Signature != "" && list.Except(Finds(a)).Any()));
            }
            Assert.DoesNotContain(VreeElection.AgreedReplacements(ranked, rung, reports.Select(r => r.Down.ToHashSet()).ToList(), need), a => honest.IndexOf(a) % 3 != honest.IndexOf(
                VreeElection.AgreedReplacements(ranked, rung, reports.Select(r => r.Down.ToHashSet()).ToList(), need)[0]) % 3);
        }

        /// <summary>What a collector sends and gets in a network of a thousand electors keeps to the limits on what a node reads from others.</summary>
        [Fact]
        public void Scheme2_TheReportsOfAThousandElectors_AreRead()
        {
            var many = Enumerable.Range(0, 1_000).Select(i => $"R{i:000}{new string('a', 30)}").ToList();
            var report = new VreeDownReport { Elector = many[0], Down = many, Signature = new string('s', 230) };
            var request = new VreeSignatureRequest { Replaced = many.Take(5).ToList(), Asked = report.Signature, Marks = many, Reports = many.Select(a => new VreeDownReport { Elector = a, Down = many.Take(20).ToList(), Signature = report.Signature }).ToList() };
            Assert.Null(BoundedJson.Refusal(JsonConvert.SerializeObject(request), BoundedJson.ValidatorApi, typeof(VreeSignatureRequest)));
            Assert.Null(BoundedJson.Refusal(JsonConvert.SerializeObject(new VreeSignatureAnswer { Down = many, Report = report }), BoundedJson.ValidatorApi, typeof(VreeSignatureAnswer)));
        }

        /// <summary>
        /// An elector gives its mark and its report to the rung's collector only, for its own request: not for a rung that opens much later, not without a survey of the moment, nor in a hold. It
        /// does while it can't sign yet as it hears from the committee. While a ratified five has its time to begin it gives its report and no mark. The report says whom it finds down now.
        /// </summary>
        [Fact]
        public void Scheme2_AnElectorReportsToTheRungsCollector_ButNotInAHold()
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + 2 * VreeElection.RungSeconds + 5);
            var view = View();
            var (ranked, round) = (view.Epoch.Ranked, VreeService.RoundOf(new[] { "a mark" }));
            var elector = ranked[9];
            bool Gives(int rung, string? asked = null)
            {
                asked ??= AskFor(view, rung, elector);
                var (mark, report) = (VreeService.AnswerSignature(H, rung, null, asked), VreeService.AnswerSignature(H, rung, null, asked, round));
                Assert.Equal((mark.Mark != null, false, false), (report.Report != null, mark.Report != null, report.Mark != null));
                return mark.Mark != null;
            }

            Is(elector, ranked[1]);
            foreach (var asked in new[] { "", "x.y", AskFor(view, 1, elector, by: ranked[8]), AskFor(view, 2, elector), AskFor(view, 1, ranked[10]) }) Assert.False(Gives(1, asked));
            Assert.Equal(new[] { false, true, true, true, false }, Enumerable.Range(0, 5).Select(rung => Gives(rung, rung == 0 ? "" : null)));       // rung 3 as early as it signs that
            foreach (var bad in new[] { "x", round + "0", round[..63] + "|" }) Assert.Null(VreeService.AnswerSignature(H, 1, null, AskFor(view, 1, elector), bad).Report);
            Assert.Null(VreeService.AnswerSignature(H, 1, ranked[1], AskFor(view, 1, elector), round).Report);       // this asks for a signature

            foreach (var down in new[] { 1, 2 })
            {
                var report = Tells(view, 1, elector, round, ranked[down], ranked[10]).Report!;                      // rung 1 replaces nobody past the tenth
                Assert.Equal((elector, ranked[down]), (report.Elector, Assert.Single(report.Down)));
                Assert.True(SignatureService.VerifySignature(elector, VreeService.ReportMessage(view, 1, round, report.Down), report.Signature));
            }

            VreeService.NoteSurveyForTests("another tip", committeeUnreachable: true, down: new() { ranked[1] });
            Assert.False(Gives(1));
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: false, down: new() { ranked[1] });
            Assert.StartsWith("rule 3", VreeService.AnswerSignature(H, 1, ranked[1], AskOf(view, 1, view.Build(1, new[] { ranked[1] }).RecordHash)).Refusal);
            Assert.True(Gives(1));
            Is(elector, ranked[1]);
            var hold = Hold(_head.RecordSeq + 1, H + 1, 600);
            (hold.Casters, hold.PrevRecordHash) = (_head.Casters, _head.RecordHash);
            Store(hold);
            Assert.StartsWith("rule 4", VreeService.AnswerSignature(H, 1, ranked[1], AskOf(view, 1, view.Build(1, new[] { ranked[1] }).RecordHash)).Refusal);
            Assert.False(Gives(1));
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(hold.RecordSeq);
            CasterMembershipStore.InvalidateCache();
            Assert.True(Gives(1));
            Store(Ratified(0));
            Assert.StartsWith("rule 7", VreeService.AnswerSignature(H, 1, ranked[1], AskOf(view, 1, view.Build(1, new[] { ranked[1] }).RecordHash)).Refusal);
            Assert.Null(VreeService.AnswerSignature(H, 1, null, AskFor(view, 1, elector)).Mark);
            Assert.Equal(ranked[1], Assert.Single(VreeService.AnswerSignature(H, 1, null, AskFor(view, 1, elector), round).Report!.Down));
        }

        /// <summary>
        /// An elector's node was started again after the chain stopped, or took the last block late: no election is open by its own clock yet, so it signs none. The collector of a rung that is
        /// open by the last block's age gets its mark and its report all the same, and nobody else gets anything.
        /// </summary>
        [Fact]
        public void Scheme2_AnElectorThatStartedAgain_ReportsBeforeAnElectionIsOpenByItsOwnClock()
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + 2 * VreeElection.RungSeconds + 5);
            var view = View();
            var (ranked, round) = (view.Epoch.Ranked, VreeService.RoundOf(new[] { "a mark" }));
            var elector = ranked[9];
            Is(elector, ranked[1]);
            Globals.LastBlockAddedTimestamp = TimeUtil.GetTime() - VreeElection.ElectSeconds + 60;
            Assert.Null(VreeService.CurrentView());

            var (mark, report) = (VreeService.AnswerSignature(H, 1, null, AskFor(view, 1, elector)), VreeService.AnswerSignature(H, 1, null, AskFor(view, 1, elector), round));
            Assert.Equal((elector, 32, ""), (mark.SignerAddress, mark.Mark?.Length, mark.Signature));
            Assert.Equal((elector, ranked[1], ""), (report.SignerAddress, Assert.Single(report.Report!.Down), report.Signature));

            foreach (var answer in new[]
            {
                VreeService.AnswerSignature(H, 0), VreeService.AnswerSignature(H, 1), VreeService.AnswerSignature(H + 1, 1, null, AskFor(view, 1, elector)),
                VreeService.AnswerSignature(H, 1, null, AskFor(view, 1, elector, by: ranked[8])), VreeService.AnswerSignature(H, 1, null, AskFor(view, 1, ranked[10])),
                VreeService.AnswerSignature(H, 1, ranked[1], AskOf(view, 1, view.Build(1, new[] { ranked[1] }).RecordHash)),
            })
                Assert.Equal((true, true, "", 0), (answer.Mark == null, answer.Report == null, answer.Signature, answer.Down.Count));

            VreeService.ResetForTests();                                                                            // nobody was probed yet: the collector's request begins it
            Assert.Null(VreeService.AnswerSignature(H, 1, null, AskFor(view, 1, elector)).Mark);
            Assert.True(System.Threading.SpinWait.SpinUntil(() => VreeService.FoundDown() != null, 20_000), "no survey was made");
            Assert.NotNull(VreeService.AnswerSignature(H, 1, null, AskFor(view, 1, elector)).Mark);

            Globals.LastBlock.Timestamp = TimeUtil.GetTime() - VreeElection.ElectSeconds + 60;                      // the chain has not stopped for five minutes
            Assert.Null(VreeService.AnswerSignature(H, 1, null, AskFor(view, 1, elector)).Mark);
        }

        /// <summary>
        /// A dishonest elector collects the rung. All honest electors report one member down, which is back by the time another one is away for a moment: nobody ever found both down. The collector
        /// has the reports of both times and shows what it likes. Nobody signs a list of both, whatever it finds down itself, however long there was between, and also where the electors started
        /// again: a report counts for a minute after the mark, only with the others of its round, and not beside the elector's own probe.
        /// </summary>
        [Theory]
        [InlineData("at once")]
        [InlineData("later")]
        [InlineData("clock set back")]
        [InlineData("started again")]
        public void Scheme2_MembersDownAtDifferentTimes_AreNotAllReplaced(string when)
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
            var view = View();
            var ranked = view.Epoch.Ranked;
            var (both, collector) = (new[] { ranked[0], ranked[1] }, view.CollectorOf(1)!);
            var electors = ranked.Where(a => !both.Contains(a)).ToList();
            var honest = electors.Where(a => a != collector).ToList();
            (List<string> Marks, List<VreeDownReport> Reports) Round(string down)
            {
                var marks = honest.Select(a => Tells(view, 1, a).Mark!).ToList();
                var round = VreeService.RoundOf(marks);
                return (marks, honest.Select(a => Tells(view, 1, a, round, down).Report!).Concat(Reports(view, 1, round, new[] { collector }, both)).ToList());
            }

            var first = Round(both[0]);
            if (when == "later") Age(VreeService.MarkSeconds + 1);
            if (when == "clock set back") Age(-1);
            if (when == "started again") VreeService.ResetForTests();
            string Signed(List<string> marks, List<VreeDownReport> reports) => string.Join(" ", honest.SelectMany(a => new[] { both[1], both[0] }.Select(own => (a, own, Shown(view, 1, a, both, marks, reports, own).Signature)))
                .Where(s => s.Signature != "").Select(s => $"{ranked.IndexOf(s.a)} finds {ranked.IndexOf(s.own)}"));
            Assert.Equal("", Signed(first.Marks, first.Reports));
            if (when != "at once") Assert.Equal("rule 9", Shown(view, 1, honest[0], new[] { both[0] }, first.Marks, first.Reports).Refusal[..6]);

            var second = Round(both[1]);
            var halves = first.Reports.Take(4).Concat(second.Reports.Skip(4)).ToList();
            foreach (var marks in new[] { first.Marks, second.Marks, first.Marks.Concat(second.Marks).ToList() })
                foreach (var reports in new[] { first.Reports, second.Reports, halves, first.Reports.Concat(second.Reports).ToList(), second.Reports.Concat(first.Reports).ToList() })
                    Assert.Equal("", Signed(marks, reports));
            Assert.All(honest, a => Assert.NotEqual("", Shown(view, 1, a, new[] { both[1] }, second.Marks, second.Reports).Signature));      // what they are for

            void Age(long seconds) { foreach (var (rung, mark) in MarksGiven.ToArray()) MarksGiven[rung] = (mark.At - seconds, mark.Mark); }
        }

        /// <summary>
        /// One elector less than it takes signs at first, as one is slow. By the time that one answers a dishonest elector reports another member down, with which that would have enough
        /// reports as well. The collector asks for the list it asked for before, which the others signed, though it had no survey of its own then and did not sign.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Scheme2_TheCollectorKeepsTheListItProposed(bool withoutASurvey)
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
            var view = View();
            var (ranked, need) = (view.Epoch.Ranked, view.Epoch.RatifyNeeded);
            var (gone, disputed, collector) = (ranked[0], ranked[2], view.CollectorOf(1)!);
            var signers = ranked.Where(a => a != gone && a != disputed && a != collector).Take(need - 1).Append(collector).ToList();
            var (liar, slow) = (disputed, signers[0]);
            var (asks, slowAnswers, stale) = (0, false, withoutASurvey);
            string[] Found(string address) => address == signers[1] ? new[] { gone } : new[] { gone, disputed };       // the liar's word would make it enough
            VreeService.HttpGet = (ip, path) => Task.FromResult(!_byIp.TryGetValue(ip, out var member) ? null
                : member.Address == liar ? ReportsAs(view, liar, path, asks == 0 ? new[] { gone } : new[] { gone, disputed })
                : !signers.Contains(member.Address) || (path.Contains("replaced") && asks++ >= 0 && member.Address == slow && !slowAnswers) ? null
                : As(member.Address, () => AnswerTo(path)));
            VreeService.HttpPost = (ip, path, json) => Task.FromResult<string?>(!path.StartsWith("GetElectionSignature/") ? "Appended"
                : !_byIp.TryGetValue(ip, out var member) || !signers.Contains(member.Address) || (member.Address == slow && !slowAnswers) ? null
                : As(member.Address, () => AnswerTo(path, JsonConvert.DeserializeObject<VreeSignatureRequest>(json))));

            var turns = 0;
            for (; asks == 0 && turns < 5; turns++) await Collect();
            Assert.Equal((_head.RecordHash, 3), (CasterMembershipStore.GetCurrent()!.RecordHash, turns));      // it found the disputed one down itself, or cannot tell, and so asks three times
            (slowAnswers, stale) = (true, false);
            AskedLongAgo();                                                                              // time to ask again, and the liar says something else now
            await Collect();
            Assert.Equal((1, gone), (CasterMembershipStore.GetCurrent()!.Rung, Assert.Single(CasterMembershipStore.GetCurrent()!.Replaced)));

            string As(string address, Func<VreeSignatureAnswer> answer)
            {
                var caller = _who.Value!.Address;
                At(address);
                try { return JsonConvert.SerializeObject(answer()); }
                finally { At(caller); }
            }

            void At(string address)
            {
                Is(address, Found(address));
                if (stale && address == collector) VreeService.NoteSurveyForTests("another tip", committeeUnreachable: true);
            }

            async Task Collect()
            {
                At(collector);
                Globals.ValidatorAddress = collector;
                await VreeService.CollectLaterRungAsync(view, 1, collector);
            }
        }

        /// <summary>
        /// Every elector but one finds a member down, one less than it takes, and that member reports itself down as well. Its report also names somebody the rung can't replace, or is for
        /// another round. The collector leaves it out: what it proposes on a report has to hold for those it shows it to.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Scheme2_AReportThatDoesNotHoldForTheOthers_DoesNotCountForTheCollector(bool anotherRound)
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
            var view = View();
            var (ranked, need) = (view.Epoch.Ranked, view.Epoch.RatifyNeeded);
            var (gone, disputed, collector) = (ranked[0], ranked[2], view.CollectorOf(1)!);
            var signers = ranked.Where(a => a != gone && a != disputed && a != collector).Take(need - 1).Append(collector).ToList();
            HashSet<string> Found(string address) => address == signers[0] ? new() { gone } : new() { gone, disputed };
            VreeService.HttpGet = (ip, path) => Task.FromResult(!_byIp.TryGetValue(ip, out var member) ? null
                : member.Address == disputed ? ReportsAs(view, disputed, path, anotherRound ? new[] { gone, disputed } : new[] { gone, disputed, ranked[10] }, anotherRound ? VreeService.RoundOf(new[] { "x" }) : null)
                : signers.Contains(member.Address) ? AnswerOf(member.Address, Found, () => AnswerTo(path)) : null);
            VreeService.HttpPost = (_, _, _) => Task.FromResult<string?>(null);

            for (var turn = 0; turn < 3; turn++) await CollectAs(collector, view, Found);
            Assert.Equal((1, gone), (CasterMembershipStore.GetCurrent()!.Rung, Assert.Single(CasterMembershipStore.GetCurrent()!.Replaced)));
        }

        /// <summary>
        /// All electors but one find a member down. That one signs once the collector shows it the reports: here those of the second round, as it was slow in the first. A dishonest elector gave a
        /// mark of sixty thousand characters: it is not passed on, as many of those would make a request that nobody takes.
        /// </summary>
        [Fact]
        public async Task Scheme2_AnElectorThatFoundLess_IsShownTheReports()
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
            var view = View();
            var (gone, collector) = (view.Epoch.Ranked[0], view.CollectorOf(1)!);
            var there = view.Epoch.Ranked.Where(a => a != gone && a != collector).Take(view.Epoch.RatifyNeeded).ToList();
            var (liar, less, slow, shown) = (there[0], there[1], true, new List<string>());
            HashSet<string> Found(string address) => address == less ? new() : new() { gone };
            VreeService.HttpGet = (ip, path) => Task.FromResult(!_byIp.TryGetValue(ip, out var member) || !there.Contains(member.Address) ? null
                : member.Address == liar ? ReportsAs(view, liar, path, new[] { gone }).Replace("\"Mark\":\"", "\"Mark\":\"" + new string('x', 60_000)) : slow && member.Address == less && path.Contains("replaced") ? null : AnswerOf(member.Address, Found, () => AnswerTo(path)));
            VreeService.HttpPost = (ip, path, json) =>
            {
                if (!path.StartsWith("GetElectionSignature/")) return Task.FromResult<string?>("Appended");
                shown.Add($"{_byIp[ip].Address} {json}");
                return Task.FromResult(_byIp[ip].Address == liar ? null : AnswerOf(_byIp[ip].Address, Found, () => AnswerTo(path, JsonConvert.DeserializeObject<VreeSignatureRequest>(json))));
            };

            for (var turn = 0; turn < 3; turn++) await CollectAs(collector, view, Found);
            Assert.Equal(_head.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
            AskedLongAgo();
            slow = false;
            for (var turn = 0; turn < 3; turn++) await CollectAs(collector, view, Found);
            Assert.Equal((1, gone), (CasterMembershipStore.GetCurrent()!.Rung, Assert.Single(CasterMembershipStore.GetCurrent()!.Replaced)));
            Assert.Contains(shown, s => s.StartsWith(less));
            Assert.All(shown, s => Assert.InRange(s.Length, 1, 10_000));
        }

        /// <summary>
        /// Some of the electors run an earlier version: they say whom they found down, and give no mark and no report. The rung is elected as before, with those replaced that enough of the same
        /// electors found down: where the reports are too few, and also where there are enough and one of them leaves the member out.
        /// </summary>
        [Theory]
        [InlineData(0, false)]
        [InlineData(5, false)]
        [InlineData(8, true)]
        public async Task Scheme2_WithElectorsOfAnEarlierVersion_ARungIsElectedAsBefore(int updated, bool oneFoundItUp)
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
            var view = View();
            var (ranked, need, collector) = (view.Epoch.Ranked, view.Epoch.RatifyNeeded, view.CollectorOf(1)!);
            var gone = ranked[0];
            var electors = ranked.Where(a => a != gone && a != collector).Prepend(collector).ToList();
            Assert.Equal((8, 11), (need, electors.Count));
            HashSet<string> Found(string address) => oneFoundItUp && address == electors[1] ? new() : new() { gone };
            VreeService.HttpGet = (ip, path) =>
            {
                if (!_byIp.TryGetValue(ip, out var member) || member.Address == gone) return Task.FromResult<string?>(null);
                return Task.FromResult<string?>(AnswerOf(member.Address, Found, () =>
                {
                    var answer = AnswerTo(path);
                    if (electors.IndexOf(member.Address) >= updated) (answer.Mark, answer.Report) = (null, null);
                    return answer;
                }));
            };
            VreeService.HttpPost = (_, path, _) => Task.FromResult<string?>(path.StartsWith("GetElectionSignature/") ? null : "Appended");

            for (var turn = 0; turn < 3; turn++)
            {
                Assert.Equal(_head.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                await CollectAs(collector, view, Found);
            }
            Assert.Equal((1, gone), (CasterMembershipStore.GetCurrent()!.Rung, Assert.Single(CasterMembershipStore.GetCurrent()!.Replaced)));
        }

        /// <summary>While the electors agree on nobody, a collector asks them at three turns of the loop in a row, as one may only be slow, and then with each new round.</summary>
        [Fact]
        public async Task Scheme2_ACollectorAsksAtThreeTurnsInARow_ThenWithANewRound()
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
            var view = View();
            var (collector, elector, asked) = (view.CollectorOf(1)!, view.Epoch.Ranked[^1], new List<string>());
            VreeService.HttpGet = (ip, path) => { if (_byIp[ip].Address == elector) asked.Add(path.Contains("&round=") ? "report" : "mark"); return Task.FromResult<string?>(null); };
            for (var turn = 0; turn < 6; turn++) await CollectAs(collector, view, _ => new() { view.Epoch.Ranked[0] });
            Assert.Equal(new[] { "mark", "report", "report" }, asked);
            AskedLongAgo();
            for (var turn = 0; turn < 6; turn++) await CollectAs(collector, view, _ => new() { view.Epoch.Ranked[0] });
            Assert.Equal(new[] { "mark", "report", "report", "mark", "report", "report" }, asked);
        }

        /// <summary>The collector asked the electors for their reports longer ago than it waits to ask again.</summary>
        private static void AskedLongAgo()
        {
            var kept = (System.Collections.IDictionary)typeof(VreeService).GetField("_electorViews", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            foreach (var views in kept.Values) views!.GetType().GetField("At")!.SetValue(views, TimeUtil.GetTime() - 30);
        }

        /// <summary>What a dishonest elector answers: that these are down, whatever it finds, a mark, and for a round a report. It signs nothing.</summary>
        private string ReportsAs(VreeElection.ElectionView view, string elector, string path, string[] down, string? round = null)
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(path.Contains('?') ? path[path.IndexOf('?')..] : "");
            var answer = new VreeSignatureAnswer { SignerAddress = elector, Refusal = "no", Down = down.ToList(), Mark = Guid.NewGuid().ToString("N") };
            if (query.TryGetValue("round", out var asked)) answer.Report = Reports(view, 1, round ?? asked.ToString(), new[] { elector }, down)[0];
            return JsonConvert.SerializeObject(answer);
        }

        /// <summary>What an elector's node answers, by whom it found down.</summary>
        private string AnswerOf(string elector, Func<string, HashSet<string>> found, Func<VreeSignatureAnswer> answer)
        {
            var caller = _who.Value!.Address;
            Is(elector, found(elector).ToArray());
            try { return JsonConvert.SerializeObject(answer()); }
            finally { Is(caller, found(caller).ToArray()); }
        }

        /// <summary>What this node's route answers to a collector's request.</summary>
        private static VreeSignatureAnswer AnswerTo(string path, VreeSignatureRequest? body = null)
        {
            var parts = path.Split('?');
            var route = parts[0].Split('/');
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(parts.Length > 1 ? parts[1] : "");
            string? Of(string name) => query.TryGetValue(name, out var value) ? value.ToString() : null;
            return VreeService.AnswerSignature(long.Parse(route[1]), int.Parse(route[2]), body == null ? Of("replaced") : string.Join(",", body.Replaced), body?.Asked ?? Of("asked"), Of("round"), body);
        }

        /// <summary>
        /// Rung <paramref name="rung"/> is 5 s open. The first member of rung 0 is dead; every elector found it down, and fewer than two thirds also
        /// found the third member down, among them the rung's collector.
        /// </summary>
        private (VreeElection.ElectionView View, List<string> Rung0, string Dead, string Flaky, string Collector, Func<string, HashSet<string>> ViewOf) SplitViews(int rung = 1)
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + rung * VreeElection.RungSeconds + 5);
            var view = View();
            var rung0 = VreeElection.Composition(view.Epoch.Ranked, null);
            var (dead, collector, flaky) = (rung0[0], view.CollectorOf(rung)!, rung0[2]);
            var alive = view.Epoch.Electors.Keys.Where(a => a != dead).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var seesBoth = alive.Where(a => a != flaky && a != collector).Take(alive.Count / 2 - 1).Append(collector).ToHashSet(StringComparer.Ordinal);
            Assert.True(seesBoth.Count < view.Epoch.RatifyNeeded);
            HashSet<string> ViewOf(string address) => new(seesBoth.Contains(address) ? new[] { dead, flaky } : new[] { dead }, StringComparer.Ordinal);

            VreeService.HttpGet = (ip, path) =>
            {
                if (!_byIp.TryGetValue(ip, out var member) || member.Address == dead || !path.StartsWith("GetElectionSignature/"))
                    return Task.FromResult<string?>(null);
                var caller = _who.Value!;
                _who.Value = member;
                VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true, down: ViewOf(member.Address));
                var answer = AnswerTo(path);
                _who.Value = caller;
                VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true, down: ViewOf(caller.Address));
                return Task.FromResult<string?>(JsonConvert.SerializeObject(answer));
            };
            VreeService.HttpPost = (_, _, _) => Task.FromResult<string?>("Appended");
            return (view, rung0, dead, flaky, collector, ViewOf);
        }

        private Task CollectAs(string address, VreeElection.ElectionView view, Func<string, HashSet<string>> viewOf, int rung = 1)
        {
            var member = Of(address);
            _who.Value = member;
            Globals.ValidatorAddress = member.Address;
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true, down: viewOf(address));
            return VreeService.CollectLaterRungAsync(view, rung, member.Address);
        }

        /// <summary>
        /// Each elector signs one record a rung, so two that ask with different lists could split the signatures and seat
        /// nobody. The rung's collector proposes only what enough electors found down, so the rung is seated with the member everyone
        /// found down replaced, though the collector itself found the third member down too. Another member of the rung that asks before
        /// it gets no signature, and takes none from it.
        /// </summary>
        [Fact]
        public async Task Scheme2_TheCollectorProposesWhatTheElectorsAgreeOn_AndNobodyElseIsGivenASignature()
        {
            var (view, rung0, dead, flaky, collector, viewOf) = SplitViews();

            await CollectAs(rung0[3], view, viewOf);
            Assert.Equal(_head.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);

            await CollectAs(collector, view, viewOf);

            var head = CasterMembershipStore.GetCurrent()!;
            Assert.Equal(1, head.Rung);
            Assert.Equal(new[] { dead }, head.Replaced);
            Assert.Contains(head.Casters, c => c.Address == flaky);
        }

        /// <summary>
        /// Rung 1's collector collects nothing. The next rung, a minute later, has another one: it has no place in the rung it collects, keeps the record it holds
        /// unless it is the next one, and announces it to every elector.
        /// </summary>
        [Fact]
        public async Task Scheme2_ACollectorThatDoesNotCollect_CostsItsOwnRungOnly()
        {
            var (view, _, dead, _, collector, viewOf) = SplitViews(rung: 2);
            Assert.NotEqual(view.CollectorOf(1), collector);
            var told = new System.Collections.Concurrent.ConcurrentBag<string>();
            VreeService.HttpPost = (ip, path, _) => { told.Add($"{path} {ip}"); return Task.FromResult<string?>("Appended"); };

            await CollectAs(collector, view, viewOf, 2);

            var head = CasterMembershipStore.GetCurrent()!;
            Assert.Equal(2, head.Rung);
            Assert.Equal(new[] { dead }, head.Replaced);
            Assert.DoesNotContain(head.Casters, c => c.Address == collector);
            Assert.Superset(view.Epoch.Electors.Keys.Where(a => a != collector).Select(a => $"AnnounceMembershipRecord {Of(a).Ip}").ToHashSet(), told.ToHashSet());

            told.Clear();
            await CollectAs(collector, view, viewOf, 2);
            Assert.Empty(told);
        }

        /// <summary>Every candidate has its turns to collect, and never do more than one rung in a row fall to the first five, or to one of the others where there are two of them.</summary>
        [Theory]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        [InlineData(7)]
        [InlineData(15)]
        [InlineData(20)]
        [InlineData(1_000)]
        public void Scheme2_EveryCandidateCollectsInItsTurn(int candidates)
        {
            var ranked = Enumerable.Range(0, candidates).Select(i => $"a{i:0000}").ToList();
            Assert.Null(VreeElection.CollectorOf(ranked, 0));
            var turns = Enumerable.Range(1, 3 * candidates + 15).Select(r => ranked.IndexOf(VreeElection.CollectorOf(ranked, r)!)).ToList();
            Assert.Equal(Enumerable.Range(0, candidates), turns.Distinct().OrderBy(i => i));
            if (candidates >= VreeElection.RungSize + 3) Assert.DoesNotContain(turns.Zip(turns.Skip(1)), t => t.First < VreeElection.RungSize && t.Second < VreeElection.RungSize);
            else Assert.Equal(Enumerable.Range(VreeElection.RungSize, turns.Count).Select(i => i % candidates), turns);      // those few may be down as well
            if (candidates > VreeElection.RungSize) Assert.DoesNotContain(turns.Zip(turns.Skip(1)), t => t.First == t.Second);
            Assert.NotNull(VreeElection.CollectorOf(ranked, int.MaxValue));
        }

        [Fact]
        public void DownAmong_NoAnswerOrAnotherHeightIsDown_AndASeatedMemberMustBeCasting()
        {
            var candidates = new[] { ("a", "1.1.1.1", false), ("b", "1.1.1.2", false), ("c", "1.1.1.3", false), ("d", "1.1.1.4", true), ("e", "1.1.1.5", true), ("f", "1.1.1.6", false) };
            var replies = new[]
            {
                new NetworkStallSurvey.Reply { Ip = "1.1.1.1", Height = H },
                new NetworkStallSurvey.Reply { Ip = "1.1.1.2" },                      // no answer
                new NetworkStallSurvey.Reply { Ip = "1.1.1.3", Height = H - 4 },      // another height
                new NetworkStallSurvey.Reply { Ip = "1.1.1.4", Height = H, Casting = false },
                new NetworkStallSurvey.Reply { Ip = "1.1.1.5", Height = H, Casting = true },
            };                                                                         // f was not probed
            Assert.Equal(new[] { "b", "c", "d" }, VreeElection.DownAmong(candidates, replies, H).OrderBy(a => a));
        }
    }
}
