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
        /// End to end: three of rung 0 are down. A member that answers collects rung 1, asking each elector to sign it with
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
                var parts = path.Split('?');
                var route = parts[0].Split('/');
                var replacedArg = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]["replaced=".Length..]) : null;
                _who.Value = member;
                return Task.FromResult<string?>(JsonConvert.SerializeObject(VreeService.AnswerSignature(long.Parse(route[1]), int.Parse(route[2]), replacedArg)));
            };
            VreeService.HttpPost = (_, _, _) => Task.FromResult<string?>("Appended");

            var replaced = VreeElection.ReplacementsFor(view.Epoch.Ranked, 1, dead.Contains);
            Assert.Equal(rung0.Take(3), replaced);
            var collector = Of(rung0[3]);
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
        /// Rung 1 is 5 s open. Its first member of rung 0 is dead; every elector found it down, and fewer than two thirds also
        /// found the third member down, among them the second member, which collects first once the dead one is passed over.
        /// </summary>
        private (VreeElection.ElectionView View, List<string> Rung0, string Dead, string Flaky, string First, Func<string, HashSet<string>> ViewOf) SplitViews()
        {
            Globals.VreeRungReplaceHeight = 1;
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 5);
            var view = View();
            var rung0 = VreeElection.Composition(view.Epoch.Ranked, null);
            var (dead, first, flaky) = (rung0[0], rung0[1], rung0[2]);
            var alive = view.Epoch.Electors.Keys.Where(a => a != dead).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var seesBoth = alive.Where(a => a != flaky && a != first).Take(alive.Count / 2 - 1).Append(first).ToHashSet(StringComparer.Ordinal);
            Assert.True(seesBoth.Count < view.Epoch.RatifyNeeded);
            HashSet<string> ViewOf(string address) => new(seesBoth.Contains(address) ? new[] { dead, flaky } : new[] { dead }, StringComparer.Ordinal);

            VreeService.HttpGet = (ip, path) =>
            {
                if (!_byIp.TryGetValue(ip, out var member) || member.Address == dead || !path.StartsWith("GetElectionSignature/"))
                    return Task.FromResult<string?>(null);
                var parts = path.Split('?');
                var route = parts[0].Split('/');
                var replacedArg = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]["replaced=".Length..]) : null;
                var caller = _who.Value!;
                _who.Value = member;
                VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true, down: ViewOf(member.Address));
                var answer = VreeService.AnswerSignature(long.Parse(route[1]), int.Parse(route[2]), replacedArg);
                _who.Value = caller;
                VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true, down: ViewOf(caller.Address));
                return Task.FromResult<string?>(JsonConvert.SerializeObject(answer));
            };
            VreeService.HttpPost = (_, _, _) => Task.FromResult<string?>("Appended");
            return (view, rung0, dead, flaky, first, ViewOf);
        }

        private Task CollectAs(string address, VreeElection.ElectionView view, Func<string, HashSet<string>> viewOf)
        {
            var member = Of(address);
            _who.Value = member;
            Globals.ValidatorAddress = member.Address;
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true, down: viewOf(address));
            return VreeService.CollectLaterRungAsync(view, 1, member.Address);
        }

        /// <summary>
        /// Each elector signs one record a rung, so collectors proposing different lists could split the signatures and seat
        /// nobody. The collector proposes only what enough electors found down, so the rung is seated with the member everyone
        /// found down replaced, though the collector itself found the third member down too. A later member of the rung waits
        /// its turn.
        /// </summary>
        [Fact]
        public async Task Scheme2_CollectorsAgreeOnTheReplacementsBeforeAnyoneSigns()
        {
            var (view, rung0, dead, flaky, first, viewOf) = SplitViews();

            await CollectAs(rung0[3], view, viewOf);                               // third in the agreed rung: not its turn 5 s in
            Assert.Equal(_head.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);

            await CollectAs(first, view, viewOf);

            var head = CasterMembershipStore.GetCurrent()!;
            Assert.Equal(1, head.Rung);
            Assert.Equal(new[] { dead }, head.Replaced);
            Assert.Contains(head.Casters, c => c.Address == flaky);
        }

        /// <summary>The first member answers but never collects: the next ones collect the same rung in their turn.</summary>
        [Fact]
        public async Task Scheme2_AMemberThatDoesNotCollect_HoldsNothingUp()
        {
            var (_, rung0, dead, _, _, viewOf) = SplitViews();
            StallAt(H, VreeElection.ElectSeconds + VreeElection.RungSeconds + 2 * VreeService.CollectorStaggerSeconds);
            var view = View();

            await CollectAs(rung0[3], view, viewOf);                               // third in the agreed rung, 20 s in

            var head = CasterMembershipStore.GetCurrent()!;
            Assert.Equal(1, head.Rung);
            Assert.Equal(new[] { dead }, head.Replaced);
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
