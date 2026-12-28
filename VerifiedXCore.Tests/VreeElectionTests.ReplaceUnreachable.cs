using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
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

        /// <summary>What this node's route answers to a collector's request.</summary>
        private static VreeSignatureAnswer AnswerTo(string path)
        {
            var parts = path.Split('?');
            var route = parts[0].Split('/');
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(parts.Length > 1 ? parts[1] : "");
            string? Of(string name) => query.TryGetValue(name, out var value) ? value.ToString() : null;
            return VreeService.AnswerSignature(long.Parse(route[1]), int.Parse(route[2]), Of("replaced"), Of("asked"));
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
