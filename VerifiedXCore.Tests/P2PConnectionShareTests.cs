using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VerifiedXCore.Data;
using VerifiedXCore.P2P;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// How the P2P port shares its places when the sources that are not known validators or casters together hold all of
    /// theirs: first by provider (an IPv4 /16, an IPv6 /32), then by network inside it (an IPv4 /24, an IPv6 /48). With the
    /// total full, a newcomer whose provider holds fewer places than the provider holding the most always gets in, by a place
    /// of a provider holding the most. One whose own provider holds the most can only take a place inside it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class P2PConnectionShareTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, VerifiedXCore.Models.Peers>? _priorBanned = Globals.BannedIPs;
        private readonly int _priorPort = Globals.Port;

        public P2PConnectionShareTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"p2p_conn_share_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.BannedIPs = new();
            Globals.P2PPeerDict.Clear();
        }

        public void Dispose()
        {
            Globals.P2PPeerDict.Clear();
            Globals.BannedIPs = _priorBanned!;
            Globals.Port = _priorPort;
            DbContext.CloseDB();
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private const string KnownValidator = "192.0.2.44";

        private static P2PConnectionLimits ProductionLimits() =>
            new(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, P2PConnectionLimits.Total, P2PConnectionLimits.KnownTotal,
                isKnown: a => a == KnownValidator);

        /// <summary>The provider of a network as <see cref="P2PConnectionLimits.OthersByNetwork"/> names it.</summary>
        private static string ProviderOf(string network) => P2PConnectionLimits.ProviderOf(IPAddress.Parse(network[..network.IndexOf('/')]))!;

        /// <summary>
        /// The rule, stated apart from the code: the networks a newcomer may take a place from with the total full. Those
        /// holding the most in the providers that hold the most; if its own is one of them, in its own alone and only if they
        /// hold more than its own network. Empty: it has only its neighbours left (<see cref="NeighbourGives"/>).
        /// </summary>
        private static HashSet<string> MayTakeFrom(Dictionary<string, int> byNetwork, string address)
        {
            var remote = IPAddress.Parse(address);
            var byProvider = byNetwork.GroupBy(n => ProviderOf(n.Key)).ToDictionary(g => g.Key, g => g.Sum(n => n.Value));
            var largest = byProvider.Where(p => p.Value == byProvider.Values.Max()).Select(p => p.Key).ToHashSet();
            var own = P2PConnectionLimits.ProviderOf(remote)!;
            var from = byNetwork.Where(n => largest.Contains(own) ? ProviderOf(n.Key) == own : largest.Contains(ProviderOf(n.Key))).ToList();
            var most = from.Max(n => n.Value);
            if (largest.Contains(own) && byNetwork.GetValueOrDefault(P2PConnectionLimits.NetworkOf(remote)!) >= most) return new();
            return from.Where(n => n.Value == most).Select(n => n.Key).ToHashSet();
        }

        /// <summary>Whether a source of the newcomer's own network holds at least two places more than the newcomer's source.</summary>
        private static bool NeighbourGives(P2PConnectionLimits limits, IPAddress remote)
        {
            var network = P2PConnectionLimits.NetworkOf(remote);
            return limits.OthersBySource().Any(s => limits.NetworkOfSource(s.Key) == network && s.Value >= limits.HeldCount(remote) + 2);
        }

        /// <summary>
        /// Admits a newcomer into a full total and checks the rule (<see cref="MayTakeFrom"/>): it gets in, and exactly one
        /// place was given up, by a network it may take one from. Returns that network.
        /// </summary>
        private static string AdmittedByTakingFromTheLargest(P2PConnectionLimits limits, string address)
        {
            var before = limits.OthersByNetwork();
            var from = MayTakeFrom(before, address);
            Assert.NotEmpty(from);
            var network = P2PConnectionLimits.NetworkOf(IPAddress.Parse(address))!;
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse(address)));
            var after = limits.OthersByNetwork();
            var lost = Assert.Single(before.Where(e => after.GetValueOrDefault(e.Key) < e.Value));
            Assert.Contains(lost.Key, from);
            Assert.Equal(lost.Value - 1, after.GetValueOrDefault(lost.Key));
            Assert.Equal(before.GetValueOrDefault(network) + 1, after[network]);
            Assert.Equal(before.Values.Sum(), after.Values.Sum());
            return lost.Key;
        }

        [Fact]
        public void Sixteen_IPv6_sites_holding_every_place_give_way_to_wallets_and_to_a_validator_at_an_address_this_node_does_not_hold()
        {
            var limits = ProductionLimits();
            for (var site = 0; site < 16; site++)
                for (var net = 0; net < 4; net++)
                    for (var i = 0; i < P2PConnectionLimits.PerSource; i++)
                        Assert.NotNull(limits.TryAdmit(IPAddress.Parse($"2001:db8:{site:x}:{net:x}::{i + 1:x}")));
            Assert.Equal(P2PConnectionLimits.Total, limits.OthersByNetwork().Values.Sum());

            AdmittedByTakingFromTheLargest(limits, "198.51.100.7");      // an IPv4 wallet
            AdmittedByTakingFromTheLargest(limits, "2a00:1450:4001::1"); // an IPv6 wallet
            AdmittedByTakingFromTheLargest(limits, "203.0.113.200");     // a validator at an address this node does not hold
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse(KnownValidator)));
            Assert.Equal(P2PConnectionLimits.Total, limits.OthersByNetwork().Values.Sum());
        }

        [Fact]
        public void Sixty_four_IPv4_hosts_holding_every_place_give_way_whether_in_one_network_or_in_sixty_four()
        {
            // 64 hosts of one /24.
            var oneNetwork = ProductionLimits();
            for (var host = 1; host <= 64; host++)
                for (var i = 0; i < P2PConnectionLimits.PerSource; i++)
                    Assert.NotNull(oneNetwork.TryAdmit(IPAddress.Parse($"198.18.{host / 256}.{host % 256}")));
            TakesAPlaceOfItsNeighbours(oneNetwork, "198.18.0.200", 8);   // the full network's own newcomer, whose neighbours hold eight each
            AdmittedByTakingFromTheLargest(oneNetwork, "198.51.100.7");
            AdmittedByTakingFromTheLargest(oneNetwork, "203.0.113.200");

            // 64 hosts, each in a /24 of its own.
            var spread = ProductionLimits();
            for (var host = 1; host <= 64; host++)
                for (var i = 0; i < P2PConnectionLimits.PerSource; i++)
                    Assert.NotNull(spread.TryAdmit(IPAddress.Parse($"198.18.{host}.1")));
            AdmittedByTakingFromTheLargest(spread, "198.51.100.7");
            AdmittedByTakingFromTheLargest(spread, "203.0.113.200");
            Assert.NotNull(spread.TryAdmit(IPAddress.Parse(KnownValidator)));
        }

        /// <summary>
        /// The rule, over many random admissions and departures from IPv4 and IPv6 networks of several providers: with the
        /// total full, a newcomer with room under its own source's and IPv6 site's limits gets in whenever there is a network
        /// it may take a place from (<see cref="MayTakeFrom"/>), and takes it from there. Otherwise, or with its site at the
        /// limit, it gets in only by a neighbour's place (<see cref="NeighbourGives"/>), or is refused and nothing is given up.
        /// </summary>
        [Fact]
        public void With_the_total_full_a_newcomer_takes_a_place_of_the_largest_provider_and_from_the_largest_one_only_inside_it()
        {
            const int perSource = 3, perSite = 6, total = 24;
            var limits = new P2PConnectionLimits(perSource, perSite, total, knownTotal: 4);
            var random = new Random(4242);
            var addresses = new List<string>();
            foreach (var provider in new[] { "198.51", "203.0", "100.64" })
                for (var n = 0; n < 4; n++)
                    for (var h = 1; h <= 3; h++) addresses.Add($"{provider}.{n}.{h}");
            foreach (var provider in new[] { "2001:db8", "2a00:1450" })
                for (var site = 0; site < 3; site++)
                    for (var net = 0; net < 3; net++) addresses.Add($"{provider}:{site:x}:{net:x}::1");
            var held = new List<P2PConnectionLimits.Held>();
            int inside = 0, elsewhere = 0, neighbours = 0, refused = 0;
            for (var step = 0; step < 6000; step++)
            {
                if (held.Count > 0 && random.Next(4) == 0)
                {
                    var leaving = held[random.Next(held.Count)];
                    held.Remove(leaving);
                    limits.Release(leaving);
                    continue;
                }
                // Now and then one provider's sources all come at once, so that it holds the most.
                var address = step / 200 % 3 == 0 ? addresses[random.Next(12)] : addresses[random.Next(addresses.Count)];
                var remote = IPAddress.Parse(address);
                var before = limits.OthersByNetwork();
                var network = P2PConnectionLimits.NetworkOf(remote)!;
                var room = limits.HeldCount(remote) < perSource
                           && (remote.AddressFamily == AddressFamily.InterNetwork || before.GetValueOrDefault(network) < perSite); // an IPv6 network is its /48 site
                if (room && before.Values.Sum() >= total && MayTakeFrom(before, address).Count > 0)
                {
                    var from = AdmittedByTakingFromTheLargest(limits, address);
                    if (ProviderOf(from) == P2PConnectionLimits.ProviderOf(remote)) inside++; else elsewhere++;
                    held.RemoveAll(h => !limits.IsHeld(h));     // given up: no longer the test's to release
                    held.Add(limits.PlacesOf(remote).Last());
                    continue;
                }
                var free = room && before.Values.Sum() < total;
                var neighbour = !free && limits.HeldCount(remote) < perSource && NeighbourGives(limits, remote);
                var place = limits.TryAdmit(remote);
                Assert.Equal(free || neighbour, place != null);
                if (neighbour)
                {
                    Assert.Equal(before, limits.OthersByNetwork());
                    held.RemoveAll(h => !limits.IsHeld(h));
                    neighbours++;
                }
                if (place != null) held.Add(place);
                else { Assert.Equal(before, limits.OthersByNetwork()); refused++; }
            }
            Assert.True(inside > 100 && elsewhere > 100 && neighbours > 20 && refused > 100, $"{inside} inside their provider, {elsewhere} elsewhere, {neighbours} by a neighbour, {refused} refused");
        }

        /// <summary>
        /// One IPv6 provider hands out more /48s than the port has places: a /39 holds 512. With them it takes every place
        /// that is free and, from then on, only its own: a client from elsewhere keeps its place however many of them come,
        /// and others still get in. The same for the /24s of one IPv4 /16.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void One_providers_many_networks_take_places_only_from_each_other(bool ipv6)
        {
            var limits = ProductionLimits();
            // 2a0e:b107::/39: the low nine bits of the third group.
            string Many(int i) => ipv6 ? $"2a0e:b107:{i % 512:x}::1" : $"100.64.{i % 256}.{1 + i / 256 % 2}";
            var client = IPAddress.Parse("198.51.100.7");
            var clients = limits.TryAdmit(client)!;                // the oldest place on the port
            for (var i = 0; i < P2PConnectionLimits.Total - 1; i++) Assert.NotNull(limits.TryAdmit(IPAddress.Parse(Many(i))));
            Assert.Equal(P2PConnectionLimits.Total, limits.HeldCount());

            for (var i = 0; i < 2_000; i++) limits.TryAdmit(IPAddress.Parse(Many(P2PConnectionLimits.Total - 1 + i)));
            Assert.True(limits.IsHeld(clients));
            Assert.Equal(P2PConnectionLimits.Total, limits.HeldCount());

            // Others get in as before, each by a place of that provider's.
            foreach (var other in new[] { "203.0.113.200", "2a00:1450:4001::1", "198.51.100.8" })
                Assert.Equal(P2PConnectionLimits.ProviderOf(IPAddress.Parse(Many(0))), ProviderOf(AdmittedByTakingFromTheLargest(limits, other)));
            Assert.True(limits.IsHeld(clients));
        }

        /// <summary>
        /// Admits a newcomer whose own network has to give the place up, and checks that it came from a source there that held
        /// <paramref name="most"/>.
        /// </summary>
        private static void TakesAPlaceOfItsNeighbours(P2PConnectionLimits limits, string address, int most)
        {
            var remote = IPAddress.Parse(address);
            var networks = limits.OthersByNetwork();
            var before = limits.OthersBySource();
            var place = limits.TryAdmit(remote);
            Assert.NotNull(place);
            var after = limits.OthersBySource();
            var lost = Assert.Single(before.Where(e => after.GetValueOrDefault(e.Key) < e.Value));
            Assert.Equal(most, lost.Value);
            Assert.Equal(before.Where(e => limits.NetworkOfSource(e.Key) == place!.Network).Max(e => e.Value), most);
            Assert.Equal(networks, limits.OthersByNetwork());
        }

        /// <summary>
        /// One host does not keep its neighbours out: where a newcomer's own network holds as many places as any, it takes one
        /// of a source there that holds at least two more than it does. The same where an IPv6 site is at its limit with room
        /// left on the port. With one more they would only take turns, and it is refused.
        /// </summary>
        [Fact]
        public void A_newcomer_takes_a_place_of_a_neighbour_that_holds_two_more_than_it_does()
        {
            // The validator port's 32 places held by four hosts, one of them the newcomer's neighbour.
            var limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 32, knownTotal: 8);
            foreach (var host in new[] { "198.51.100.1", "100.64.0.1", "100.65.0.1", "100.66.0.1" })
                for (var i = 0; i < 8; i++) Assert.NotNull(limits.TryAdmit(IPAddress.Parse(host)));
            TakesAPlaceOfItsNeighbours(limits, "198.51.100.7", 8);
            Assert.Null(limits.TryAdmit(IPAddress.Parse("198.51.100.1")));                       // the neighbour gets nothing back
            Assert.Equal(1, limits.HeldCount(IPAddress.Parse("198.51.100.7")));

            // Four /64s hold all an IPv6 site may; the port has room.
            var site = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 512, knownTotal: 8);
            for (var net = 1; net <= 4; net++)
                for (var i = 0; i < 8; i++) Assert.NotNull(site.TryAdmit(IPAddress.Parse($"2001:db8:5:{net}::1")));
            TakesAPlaceOfItsNeighbours(site, "2001:db8:5:5::1", 8);
            Assert.Equal(32, site.HeldCount());

            // One more is not two: neighbours with a place each keep them.
            var even = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 2, knownTotal: 8);
            Assert.NotNull(even.TryAdmit(IPAddress.Parse("198.51.100.1")));
            Assert.NotNull(even.TryAdmit(IPAddress.Parse("198.51.100.2")));
            Assert.Null(even.TryAdmit(IPAddress.Parse("198.51.100.3")));
        }

        /// <summary>A validator that connected before this node knew it keeps its place, though it was admitted with the outsiders.</summary>
        [Fact]
        public void A_place_whose_address_has_become_a_known_validators_is_passed_over()
        {
            var known = new HashSet<string>();
            var limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 2, knownTotal: 8, isKnown: known.Contains);
            var validator = limits.TryAdmit(IPAddress.Parse(KnownValidator))!;   // the oldest, so the first to go
            var other = limits.TryAdmit(IPAddress.Parse("100.64.0.1"))!;
            known.Add(KnownValidator);
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse("100.65.0.1")));
            Assert.True(limits.IsHeld(validator));
            Assert.False(limits.IsHeld(other));
        }

        /// <summary>
        /// A connection that gave its place up is still held by the server until it has ended, and is counted until then: with
        /// as many closing as may be, no further place is given up. Known validators are not affected.
        /// </summary>
        [Fact]
        public async Task Connections_that_gave_their_place_up_are_counted_until_they_have_ended()
        {
            var limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 4, knownTotal: 8, isKnown: a => a == KnownValidator, closing: 2);
            var ended = new Dictionary<string, TaskCompletionSource>();
            Task Open(string address) // held by the port's guard until the test ends it, as a hub that is slow to close
            {
                ended[address] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var connection = new Microsoft.AspNetCore.Connections.DefaultConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Parse(address), 40_000) };
                return limits.Guard(_ => ended[address].Task)(connection);
            }
            var first = Enumerable.Range(0, 4).Select(i => Open($"100.{64 + i}.0.1")).ToArray();
            Assert.Equal(4, limits.HeldCount());

            var next = new[] { Open("101.0.0.1"), Open("101.1.0.1") };          // each takes the place of one that does not end
            Assert.Equal(2, limits.ClosingCount());
            Assert.Equal(4, limits.HeldCount());
            await Open("101.2.0.1").WaitAsync(TimeSpan.FromSeconds(5));          // refused: its guard is done at once
            Assert.Equal(2, limits.ClosingCount());
            Assert.NotNull(limits.TryAdmit(IPAddress.Parse(KnownValidator)));

            ended["100.64.0.1"].SetResult();                                     // one has ended: the next gets in
            await first[0];
            Assert.Equal(1, limits.ClosingCount());
            Assert.Equal(5, limits.HeldCount());
            var last = Open("101.3.0.1");
            Assert.False(last.IsCompleted);
            Assert.Equal(2, limits.ClosingCount());

            foreach (var one in ended.Values) one.TrySetResult();
            await Task.WhenAll(first.Concat(next).Append(last));
            Assert.Equal(0, limits.ClosingCount());
            Assert.Equal(1, limits.HeldCount());                                 // the known validator's
        }

        /// <summary>Inside the provider holding the most, a second network still gets its share of the provider's places.</summary>
        [Fact]
        public void A_second_network_of_the_largest_provider_gets_its_share_of_that_providers_places()
        {
            var limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 12, knownTotal: 8);
            for (var i = 0; i < 8; i++) Assert.NotNull(limits.TryAdmit(IPAddress.Parse("100.64.0.1")));
            for (var i = 0; i < 4; i++) Assert.NotNull(limits.TryAdmit(IPAddress.Parse("198.51.100.7")));
            var second = IPAddress.Parse("100.64.1.1");
            for (var i = 0; i < 4; i++) Assert.Equal("100.64.0.0/24", AdmittedByTakingFromTheLargest(limits, "100.64.1.1"));
            Assert.Null(limits.TryAdmit(second));                       // the two networks hold four each
            Assert.Equal(4, limits.HeldCount(second));
            Assert.Equal(4, limits.HeldCount(IPAddress.Parse("198.51.100.7")));
        }

        /// <summary>
        /// What the rule leaves open: sources at as many providers as the total has places, one place each, then reconnecting
        /// from one that lost its place, take the oldest place each time. An honest newcomer still gets in, and keeps
        /// its place for as many such reconnects as there are other places (511), then gives it up and must connect again.
        /// </summary>
        [Fact]
        public void Sources_at_as_many_providers_as_there_are_places_can_only_rotate_an_honest_place_out_after_every_other()
        {
            var limits = ProductionLimits();
            string Attacker(int i) => $"{10 + i / 256}.{i % 256}.0.1";
            for (var i = 0; i < P2PConnectionLimits.Total; i++)
                Assert.NotNull(limits.TryAdmit(IPAddress.Parse(Attacker(i))));

            var honest = IPAddress.Parse("198.51.100.7");
            AdmittedByTakingFromTheLargest(limits, honest.ToString());   // takes the oldest place, provider 0's
            Assert.Equal(1, limits.HeldCount(honest));

            for (var i = 0; i < P2PConnectionLimits.Total - 1; i++)
            {
                AdmittedByTakingFromTheLargest(limits, Attacker(i));      // provider i's reconnects and takes provider i+1's place
                Assert.Equal(1, limits.HeldCount(honest));
            }
            // The next reconnect takes the honest place, now the oldest; the honest node connects again the same way.
            AdmittedByTakingFromTheLargest(limits, Attacker(P2PConnectionLimits.Total - 1));
            Assert.Equal(0, limits.HeldCount(honest));
            AdmittedByTakingFromTheLargest(limits, honest.ToString());
            Assert.Equal(1, limits.HeldCount(honest));
        }

        [Fact]
        public void Two_nodes_behind_one_address_both_connect_while_the_total_has_room_and_nobody_gives_a_place_up()
        {
            var limits = ProductionLimits();
            for (var i = 0; i < P2PConnectionLimits.Total - 2; i++)
                Assert.NotNull(limits.TryAdmit(IPAddress.Parse($"10.{i / 256}.{i % 256}.1")));
            var before = limits.OthersByNetwork();
            var shared = IPAddress.Parse("198.51.100.7");
            Assert.NotNull(limits.TryAdmit(shared));
            Assert.NotNull(limits.TryAdmit(shared));
            var after = limits.OthersByNetwork();
            Assert.All(before, e => Assert.Equal(e.Value, after[e.Key]));
            Assert.Equal(2, limits.HeldCount(shared));
        }

        [Fact]
        public void A_large_honest_cluster_in_one_network_is_trimmed_only_while_the_total_is_full_and_only_to_its_fair_share()
        {
            var limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 20, knownTotal: 8);
            var cluster = P2PConnectionLimits.NetworkOf(IPAddress.Parse("198.51.100.1"))!;
            for (var i = 0; i < 8; i++)
            {
                Assert.NotNull(limits.TryAdmit(IPAddress.Parse("198.51.100.1")));
                Assert.NotNull(limits.TryAdmit(IPAddress.Parse("198.51.100.2")));
            }
            var others = new[] { "203.0.113.1", "100.64.0.1", "100.65.0.1", "100.66.0.1" };

            // With room left, newcomers take it and the cluster keeps every place.
            foreach (var other in others) Assert.NotNull(limits.TryAdmit(IPAddress.Parse(other)));
            Assert.Equal(16, limits.OthersByNetwork()[cluster]);
            Assert.Equal(20, limits.OthersByNetwork().Values.Sum());

            // Full: the other networks keep connecting until each is refused; the cluster ends at an equal share, no lower.
            var refused = new HashSet<string>();
            while (refused.Count < others.Length)
                foreach (var other in others)
                    if (!refused.Contains(other) && limits.TryAdmit(IPAddress.Parse(other)) == null) refused.Add(other);
            var shares = limits.OthersByNetwork();
            Assert.Equal(4, shares[cluster]);
            Assert.All(shares.Values, v => Assert.Equal(4, v));

            // Inside the cluster's share its nodes even out too: a third one gets a place of one that holds two, and once none
            // holds two more than a newcomer, the next is refused.
            Assert.Equal(4, limits.HeldCount(IPAddress.Parse("198.51.100.1")) + limits.HeldCount(IPAddress.Parse("198.51.100.2")));
            TakesAPlaceOfItsNeighbours(limits, "198.51.100.3", Math.Max(limits.HeldCount(IPAddress.Parse("198.51.100.1")), limits.HeldCount(IPAddress.Parse("198.51.100.2"))));
            while (new[] { 1, 2, 3 }.Any(n => limits.HeldCount(IPAddress.Parse($"198.51.100.{n}")) > 1))
                Assert.NotNull(limits.TryAdmit(IPAddress.Parse($"198.51.100.{4 + limits.HeldCount(IPAddress.Parse("198.51.100.4"))}")));
            Assert.Null(limits.TryAdmit(IPAddress.Parse("198.51.100.9")));
            Assert.Equal(4, limits.OthersByNetwork()[cluster]);
        }

        [Fact]
        public void A_known_validators_or_casters_places_are_never_given_up_to_outsiders()
        {
            var limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 4, knownTotal: 8, isKnown: a => a == KnownValidator);
            var known = IPAddress.Parse(KnownValidator);
            for (var i = 0; i < 8; i++) Assert.NotNull(limits.TryAdmit(known));
            for (var i = 1; i <= 4; i++) Assert.NotNull(limits.TryAdmit(IPAddress.Parse($"198.51.100.{i}")));

            // An outsider in the known validator's own /24: its network holds no outsider place, so it takes one, never the validator's.
            AdmittedByTakingFromTheLargest(limits, "192.0.2.99");
            Assert.Equal(8, limits.HeldCount(known));
            for (var n = 0; n < 50; n++)
            {
                limits.TryAdmit(IPAddress.Parse($"198.18.{n}.1"));
                Assert.Equal(8, limits.HeldCount(known));
            }
            Assert.Equal(4, limits.OthersByNetwork().Values.Sum());
            // The known pool full: a known newcomer is refused, and takes no outsider's place either.
            var before = limits.OthersByNetwork();
            Assert.Null(limits.TryAdmit(known));
            Assert.Equal(before, limits.OthersByNetwork());
        }

        /// <summary>
        /// A client opens its socket on a second connection while its first, whose negotiate was answered, may still be
        /// closing. With no other room the second takes the first one's place: only from its own source, only after the
        /// answer, and under each of the limits that would refuse it.
        /// </summary>
        [Fact]
        public void A_clients_second_connection_takes_the_place_of_its_own_whose_negotiate_was_answered_and_of_no_other()
        {
            var client = IPAddress.Parse("198.51.100.7");
            var neighbour = IPAddress.Parse("198.51.100.8"); // same network, another source

            // The total full with one place a provider, the client's own first connection among them.
            var limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 4, knownTotal: 8, isKnown: a => a == KnownValidator);
            for (var n = 0; n < 3; n++) Assert.NotNull(limits.TryAdmit(IPAddress.Parse($"100.{64 + n}.0.1")));
            var first = limits.TryAdmit(client)!;
            Assert.Null(limits.TryAdmit(client));            // nothing answered yet: no place to take
            limits.NegotiatedOn(first);
            Assert.Null(limits.TryAdmit(neighbour));         // not its connection
            Assert.True(limits.IsHeld(first));
            var second = limits.TryAdmit(client);
            Assert.NotNull(second);
            Assert.False(limits.IsHeld(first));
            Assert.Equal(1, limits.HeldCount(client));
            Assert.Equal(4, limits.HeldCount());
            Assert.Null(limits.TryAdmit(client));            // taken once
            limits.Release(first);                           // the first one's connection ends: nothing more is given back
            Assert.Equal(4, limits.HeldCount());

            // The source at its own limit, and the IPv6 site at its.
            var full = new P2PConnectionLimits(perSource: 2, perIPv6Site: 3, total: 100, knownTotal: 100);
            var held = new[] { full.TryAdmit(client)!, full.TryAdmit(client)! };
            Assert.Null(full.TryAdmit(client));
            full.NegotiatedOn(held[1]);
            Assert.NotNull(full.TryAdmit(client));
            Assert.True(full.IsHeld(held[0]));
            Assert.False(full.IsHeld(held[1]));
            var atSite = Enumerable.Range(1, 3).Select(n => full.TryAdmit(IPAddress.Parse($"2001:db8:5:{n}::1"))!).ToList();
            full.NegotiatedOn(atSite[0]);
            Assert.Null(full.TryAdmit(IPAddress.Parse("2001:db8:5:2::1")));
            Assert.NotNull(full.TryAdmit(IPAddress.Parse("2001:db8:5:1::1")));

            // A known validator's place is no outsider's, though they share an IPv6 network; with its own total full it takes its own.
            var known = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 1, knownTotal: 1, isKnown: a => a == "2001:db8:7:1::1");
            var validators = known.TryAdmit(IPAddress.Parse("2001:db8:7:1::1"))!;
            known.NegotiatedOn(validators);
            Assert.NotNull(known.TryAdmit(IPAddress.Parse("203.0.113.1")));
            Assert.True(known.IsHeld(validators));
            Assert.NotNull(known.TryAdmit(IPAddress.Parse("2001:db8:7:1::2"))); // takes 203.0.113.1's, whose network holds more
            Assert.True(known.IsHeld(validators));
            Assert.NotNull(known.TryAdmit(IPAddress.Parse("2001:db8:7:1::1")));
            Assert.False(known.IsHeld(validators));
            Assert.Equal(2, known.HeldCount());
        }

        /// <summary>
        /// A client that is still connecting has opened no hub yet. A source that lost its place to it and reconnects at once
        /// takes the oldest place, not the client's; only a connection that has had its ten seconds and opened no hub goes
        /// ahead of older ones.
        /// </summary>
        [Fact]
        public void A_connection_has_ten_seconds_to_open_its_hub_before_its_place_goes_ahead_of_older_ones()
        {
            const int total = 32;
            long now = 1_000;
            var limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total, knownTotal: 8) { NowMs = () => now };
            IPAddress Other(int i) => IPAddress.Parse($"10.{i}.0.1");
            var others = Enumerable.Range(0, total).Select(i => limits.TryAdmit(Other(i))!).ToList();
            foreach (var place in others) limits.HubOpenedOn(place);
            now += 60_000;

            var client = IPAddress.Parse("198.51.100.7");
            var connecting = limits.TryAdmit(client)!;      // takes the oldest place, 10.0.0.1's
            Assert.False(limits.IsHeld(others[0]));
            for (var i = 0; i < total - 1; i++)             // whoever lost a place is back at once, and so on through all of them
            {
                now += 100;
                Assert.NotNull(limits.TryAdmit(Other(i)));
                Assert.False(limits.IsHeld(others[i + 1]));
                Assert.True(limits.IsHeld(connecting));
            }

            // A hub that opened in that time holds its place like any other. One that opened none in its ten seconds goes first.
            foreach (var (seconds, opened, keepsItsPlace) in new[] { (9.9, false, true), (10.0, true, true), (10.0, false, false) })
            {
                now = 1_000;
                limits = new P2PConnectionLimits(perSource: 8, perIPv6Site: 32, total: 3, knownTotal: 8) { NowMs = () => now };
                var older = limits.TryAdmit(Other(1))!;
                limits.HubOpenedOn(older);
                var place = limits.TryAdmit(client)!;
                if (opened) limits.HubOpenedOn(place);
                now += (long)(seconds * 1000);
                limits.HubOpenedOn(limits.TryAdmit(Other(2))!);
                Assert.NotNull(limits.TryAdmit(Other(3)));
                Assert.Equal(keepsItsPlace, limits.IsHeld(place));
                Assert.Equal(!keepsItsPlace, limits.IsHeld(older));
            }
        }

        // ---- Over sockets, on the hosts as the node builds them ----

        /// <summary>
        /// The validator port full, one place a network, and every source that loses its place back at once: a client that
        /// negotiates still opens its socket and keeps it past the time it had to.
        /// </summary>
        [Fact]
        public async Task A_client_that_negotiates_connects_while_those_that_lose_their_place_reconnect_at_once()
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site,
                P2PConnectionLimits.ValidatorPortTotal, P2PConnectionLimits.ValidatorPortKnownTotal);
            long ahead = 0;
            limits.NowMs = () => Environment.TickCount64 + Interlocked.Read(ref ahead);
            // One more network than there are places, so there is always one that has just lost its place.
            var others = Enumerable.Range(0, P2PConnectionLimits.ValidatorPortTotal + 1).Select(i => IPAddress.Parse($"10.{i}.0.1")).ToArray();
            var places = others.Select(a => limits.TryAdmit(a)!).ToArray();
            foreach (var place in places) limits.HubOpenedOn(place);
            void OneIsBack()
            {
                var i = Array.FindIndex(places, p => !limits.IsHeld(p));
                Assert.InRange(i, 0, others.Length - 1);
                places[i] = limits.TryAdmit(others[i])!;
                Assert.NotNull(places[i]);
                limits.HubOpenedOn(places[i]);
            }

            var (host, port) = await P2PConnectionLimitsTests.StartValidatorPortAsync(limits: limits);
            try
            {
                using var http = new HttpClient();
                var (token, _) = await P2PConnectionLimitsTests.NegotiateAsync(http, port, "/consensus");
                for (var i = 0; i < 10; i++) OneIsBack();
                using var socket = await P2PConnectionLimitsTests.OpenSocketAsync("127.0.0.1", port, $"/consensus?id={token}");
                Assert.NotNull(socket);
                Interlocked.Add(ref ahead, 11_000);
                for (var i = 0; i < 10; i++) OneIsBack();
                await Task.Delay(200);
                Assert.Equal(System.Net.WebSockets.WebSocketState.Open, socket!.State);
                Assert.Equal(1, limits.HeldCount(IPAddress.Loopback));
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// With the port full and every provider holding one place, a client that negotiates first, as every node and wallet
        /// does, connects and stays connected.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task With_the_port_full_and_one_place_a_provider_a_client_that_negotiates_connects_and_stays(bool ipv6)
        {
            var limits = ProductionLimits();
            for (var i = 0; i < P2PConnectionLimits.Total; i++)
                Assert.NotNull(limits.TryAdmit(IPAddress.Parse($"{10 + i / 256}.{i % 256}.0.1")));
            var (host, port) = await StartAsync(limits);
            try
            {
                for (var i = 0; i < 5; i++) // each time: whether the first connection is closed before the second arrives varies
                {
                    limits.TryAdmit(IPAddress.Parse($"12.{i}.0.1")); // the port full again after the last round
                    Assert.Equal(P2PConnectionLimits.Total, limits.HeldCount());
                    await using var client = Hub(port, ipv6, skipNegotiation: false);
                    await StartHubAsync(client);
                    Assert.Equal(HubConnectionState.Connected, client.State);
                    Assert.InRange(limits.OthersByNetwork().Values.Sum(), 1, P2PConnectionLimits.Total);
                    await client.StopAsync();
                    Assert.True(await GoneFromAsync(limits, ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback));
                }
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>The same on the validator port, whose outsiders share 32 places: 16 providers holding two each, and 32 holding one each.</summary>
        [Theory]
        [InlineData(16, 2)]
        [InlineData(32, 1)]
        public async Task With_the_validator_port_full_a_client_that_negotiates_opens_its_socket_and_keeps_it(int providers, int each)
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site,
                P2PConnectionLimits.ValidatorPortTotal, P2PConnectionLimits.ValidatorPortKnownTotal);
            for (var i = 0; i < providers * each; i++)
                Assert.NotNull(limits.TryAdmit(IPAddress.Parse($"10.{i % providers}.0.1")));
            Assert.Equal(P2PConnectionLimits.ValidatorPortTotal, limits.HeldCount());
            var (host, port) = await P2PConnectionLimitsTests.StartValidatorPortAsync(limits: limits);
            try
            {
                for (var i = 0; i < 5; i++)
                {
                    using var http = new HttpClient();
                    var (token, _) = await P2PConnectionLimitsTests.NegotiateAsync(http, port, "/consensus");
                    using var socket = await P2PConnectionLimitsTests.OpenSocketAsync("127.0.0.1", port, $"/consensus?id={token}");
                    Assert.NotNull(socket);
                    await Task.Delay(100);
                    Assert.Equal(System.Net.WebSockets.WebSocketState.Open, socket!.State);
                    Assert.InRange(limits.HeldCount(IPAddress.Loopback), 1, 2);
                    socket.Dispose();
                    Assert.True(await GoneFromAsync(limits, IPAddress.Loopback));
                    limits.TryAdmit(IPAddress.Parse($"10.{200 + i}.0.1")); // the port full again
                }
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// Two nodes behind one address reconnect together with the port full. The second connection arrives while the first
        /// one's negotiate is being answered, and takes its place: the first node still gets its whole answer, and its
        /// connection, counted as closing until then, ends by itself.
        /// </summary>
        [Fact]
        public async Task A_negotiate_whose_place_is_taken_while_it_is_answered_still_gets_its_answer()
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, total: 1, knownTotal: 8);
            var answers = new HeldAnswers();
            var (host, port) = await StartAsync(limits, services => services.AddSingleton<IStartupFilter>(answers));
            try
            {
                using var first = await IdleSocketAsync(port, IPAddress.Loopback);
                await first.Client.SendAsync(Request("POST /blockchain/negotiate?negotiateVersion=1", "Content-Length: 0"), SocketFlags.None);
                await answers.Begun.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var place = Assert.Single(limits.PlacesOf(IPAddress.Loopback));

                using var second = await IdleSocketAsync(port, IPAddress.Loopback);
                await second.Client.SendAsync(Request("GET /nothing-here", "Content-Length: 0"), SocketFlags.None);
                Assert.StartsWith("HTTP/1.1 404", await ReadAnswerAsync(second)); // served: whatever it closed is closed by now
                Assert.False(limits.IsHeld(place));
                Assert.Equal((1, 1), (limits.HeldCount(), limits.ClosingCount()));

                answers.GoOn.SetResult();
                var answer = await ReadToEndAsync(first);
                Assert.StartsWith("HTTP/1.1 200", answer);
                var body = System.Text.Encoding.ASCII.GetBytes(answer[(answer.IndexOf("\r\n\r\n") + 4)..]);
                Assert.NotNull(NegotiateProtocol.ParseResponse(body).ConnectionToken);
                Assert.True(SpinWait.SpinUntil(() => limits.ClosingCount() == 0, TimeSpan.FromSeconds(5)));
                Assert.Equal(1, limits.HeldCount()); // the second connection's
            }
            finally
            {
                answers.GoOn.TrySetResult();
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// Only a connection that ends with its answer, whatever its client does, gives its place to its source's next one.
        /// One that its client can keep open after the answer keeps its place until it has closed, so no source fills the
        /// room for closing connections with them.
        /// </summary>
        [Theory]
        [InlineData("nothing", true)]
        [InlineData("a request before it", false)]
        [InlineData("a body that does not come", false)]
        [InlineData("chunks that do not come", false)]
        public async Task Only_a_connection_that_ends_with_its_answer_gives_its_place_to_its_sources_next_one(string keptOpenBy, bool gives)
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, total: 1, knownTotal: 8);
            var (host, port) = await StartAsync(limits);
            try
            {
                using var first = await IdleSocketAsync(port, IPAddress.Loopback);
                Assert.True(SpinWait.SpinUntil(() => limits.HeldCount() == 1, TimeSpan.FromSeconds(5)));
                var place = Assert.Single(limits.PlacesOf(IPAddress.Loopback));
                if (keptOpenBy == "a request before it")
                {
                    await first.Client.SendAsync(Request("GET /nothing-here", "Content-Length: 0"), SocketFlags.None);
                    Assert.StartsWith("HTTP/1.1 404", await ReadAnswerAsync(first));
                }
                await first.Client.SendAsync(Request("POST /blockchain/negotiate?negotiateVersion=1", keptOpenBy switch
                {
                    "a body that does not come" => "Content-Length: 1000",
                    "chunks that do not come" => "Transfer-Encoding: chunked",
                    _ => "Content-Length: 0",
                }), SocketFlags.None);
                Assert.StartsWith("HTTP/1.1 200", await ReadAnswerAsync(first));
                Assert.Equal(gives, place.Negotiated);

                // Still open: the source's next connection finds no room, and nothing is closing.
                if (keptOpenBy is "nothing" or "a request before it") return;
                Assert.True(limits.IsHeld(place));
                using var next = await IdleSocketAsync(port, IPAddress.Loopback);
                Assert.True(await ClosedByServerAsync(next));
                Assert.True(limits.IsHeld(place));
                Assert.Equal((1, 0), (limits.HeldCount(), limits.ClosingCount()));
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        private static byte[] Request(string line, string header) =>
            System.Text.Encoding.ASCII.GetBytes($"{line} HTTP/1.1\r\nHost: node\r\n{header}\r\n\r\n");

        /// <summary>What the server sends until it ends the connection.</summary>
        private static async Task<string> ReadToEndAsync(TcpClient socket)
        {
            using var reader = new StreamReader(socket.GetStream(), System.Text.Encoding.ASCII, false, 1024, leaveOpen: true);
            return await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        /// <summary>The start of the server's next answer.</summary>
        private static async Task<string> ReadAnswerAsync(TcpClient socket)
        {
            var buffer = new byte[4096];
            var read = await socket.GetStream().ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            return System.Text.Encoding.ASCII.GetString(buffer, 0, read);
        }

        /// <summary>Holds each answer's first bytes back until it may go on.</summary>
        private sealed class HeldAnswers : IStartupFilter
        {
            public readonly TaskCompletionSource Begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource GoOn = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
            {
                Microsoft.AspNetCore.Builder.UseExtensions.Use(app, async (context, go) =>
                {
                    context.Response.Body = new Body(this, context.Response.Body);
                    await go(context);
                });
                next(app);
            };

            private sealed class Body : MemoryStream
            {
                private readonly HeldAnswers _answers;
                private readonly Stream _inner;
                public Body(HeldAnswers answers, Stream inner) { _answers = answers; _inner = inner; }

                public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancel = default)
                {
                    _answers.Begun.TrySetResult();
                    await _answers.GoOn.Task;
                    await _inner.WriteAsync(buffer, cancel);
                }

                public override Task FlushAsync(CancellationToken cancel) => _inner.FlushAsync(cancel);
            }
        }

        private static IHost Host(int port, P2PConnectionLimits limits, Action<IServiceCollection>? addServices = null) =>
            new HostBuilder()
                .ConfigureWebHost(web => web
                    .UseKestrel(options => P2PConnectionLimits.ConfigureKestrel(options, port, limits))
                    .UseStartup<StartupP2P>()
                    .ConfigureTestServices(services =>
                    {
                        foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)).ToList())
                            services.Remove(hosted);
                        addServices?.Invoke(services);
                    }))
                .Build();

        private async Task<(IHost Host, int Port)> StartAsync(P2PConnectionLimits limits, Action<IServiceCollection>? addServices = null)
        {
            for (var attempt = 1; ; attempt++)
            {
                var port = FrostConnectionLimitsTests.FreePortPair();
                var host = Host(port, limits, addServices);
                try { await host.StartAsync(); Globals.Port = port; return (host, port); }
                catch (IOException) when (attempt < 5) { host.Dispose(); }
            }
        }

        /// <summary>A /blockchain hub connection from 127.0.0.1 or from ::1, which the limits count in different networks.</summary>
        private static HubConnection Hub(int port, bool ipv6, bool skipNegotiation) => new HubConnectionBuilder()
            .WithUrl($"http://{(ipv6 ? "[::1]" : "127.0.0.1")}:{port}/blockchain", o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = skipNegotiation;
            })
            .Build();

        /// <summary>Whether every connection from <paramref name="source"/> has ended, waiting for the last to close.</summary>
        private static async Task<bool> GoneFromAsync(P2PConnectionLimits limits, IPAddress source)
        {
            for (var i = 0; i < 200 && limits.HeldCount(source) > 0; i++) await Task.Delay(25);
            return limits.HeldCount(source) == 0;
        }

        /// <summary>
        /// Connects, and waits until the hub is done with the new peer: it first looks whether the peer's port is open, over
        /// a connection of its own from the same address. The hub answers a call only after that.
        /// </summary>
        private static async Task StartHubAsync(HubConnection hub)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await hub.StartAsync(cts.Token);
            Assert.Equal("HelloBackPeer", await hub.InvokeAsync<string>("PingBackPeer", cts.Token));
        }

        private static async Task<TcpClient> IdleSocketAsync(int port, IPAddress to)
        {
            var socket = new TcpClient(to.AddressFamily);
            await socket.ConnectAsync(to, port);
            return socket;
        }

        /// <summary>Whether the server has closed <paramref name="socket"/>: a read returns nothing, or fails.</summary>
        private static async Task<bool> ClosedByServerAsync(TcpClient socket)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                return await socket.GetStream().ReadAsync(new byte[1], cts.Token) == 0;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { return true; }
        }

        /// <summary>
        /// Sockets that connect and send nothing are closed by the port once they have waited
        /// <see cref="P2PConnectionLimits.WaitingConnectionTimeout"/>, and an honest peer's hub then connects. An open hub
        /// connection that keeps pinging outlives that timeout.
        /// </summary>
        [Fact]
        public async Task Sockets_that_send_nothing_are_closed_after_the_waiting_timeout_while_an_open_hub_stays_and_an_honest_hub_then_connects()
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, total: 4, knownTotal: 8);
            var (host, port) = await StartAsync(limits);
            var idle = new List<TcpClient>();
            await using var open = Hub(port, ipv6: false, skipNegotiation: true);
            try
            {
                await StartHubAsync(open);
                Assert.True(SpinWait.SpinUntil(() => limits.HeldCount() == 1, TimeSpan.FromSeconds(5)));
                for (var i = 0; i < 3; i++) idle.Add(await IdleSocketAsync(port, IPAddress.Loopback));
                Assert.True(SpinWait.SpinUntil(() => limits.HeldCount() == 4, TimeSpan.FromSeconds(5)));

                await using (var early = Hub(port, ipv6: false, skipNegotiation: false))
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await Assert.ThrowsAnyAsync<Exception>(() => early.StartAsync(cts.Token));
                }

                var waited = P2PConnectionLimits.WaitingConnectionTimeout + TimeSpan.FromSeconds(5);
                Assert.True(SpinWait.SpinUntil(() => limits.HeldCount() == 1, waited));
                foreach (var socket in idle) Assert.True(await ClosedByServerAsync(socket));
                Assert.Equal(HubConnectionState.Connected, open.State);

                await using var honest = Hub(port, ipv6: true, skipNegotiation: false); // another address: the hub keeps one connection for each
                await StartHubAsync(honest);
                Assert.Equal(HubConnectionState.Connected, honest.State);
                Assert.Equal(HubConnectionState.Connected, open.State);
            }
            finally
            {
                foreach (var socket in idle) socket.Dispose();
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// An open hub connection that keeps pinging holds the only place, from 127.0.0.1's network; a newcomer from ::1's
        /// network, holding none, gets in and the open hub is closed.
        /// </summary>
        [Fact]
        public async Task An_open_hub_that_keeps_pinging_gives_its_place_to_a_newcomer_from_a_network_holding_fewer()
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, total: 1, knownTotal: 8);
            var (host, port) = await StartAsync(limits);
            await using var holder = Hub(port, ipv6: false, skipNegotiation: true);
            var closed = new TaskCompletionSource();
            holder.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
            try
            {
                await StartHubAsync(holder);
                await Task.Delay(1_000);
                Assert.Equal(HubConnectionState.Connected, holder.State);

                await using var newcomer = Hub(port, ipv6: true, skipNegotiation: true);
                await StartHubAsync(newcomer);
                Assert.Equal(HubConnectionState.Connected, newcomer.State);
                Assert.Same(closed.Task, await Task.WhenAny(closed.Task, Task.Delay(5_000)));
                Assert.Equal(1, limits.HeldCount());
                Assert.Equal(1, limits.HeldCount(IPAddress.IPv6Loopback));
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// A hub connection that gives its place up with thousands of calls waiting ends at once: the calls are not run any
        /// more, and the server holds nothing beyond what the limits count for long.
        /// </summary>
        [Fact]
        public async Task An_open_hub_with_thousands_of_calls_waiting_ends_soon_after_giving_its_place_up()
        {
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, total: 1, knownTotal: 8);
            var (host, port) = await StartAsync(limits);
            try
            {
                using var busy = (await P2PConnectionLimitsTests.OpenSocketAsync("127.0.0.1", port, "/blockchain"))!;
                var calls = "{\"protocol\":\"json\",\"version\":1}\u001e" + string.Concat(Enumerable.Repeat(
                    "{\"type\":1,\"invocationId\":\"1\",\"target\":\"GetWalletVersion\",\"arguments\":[]}\u001e", 3_000));
                await busy.SendAsync(System.Text.Encoding.UTF8.GetBytes(calls), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                await busy.ReceiveAsync(new byte[256], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); // the hub is at work

                await using var newcomer = Hub(port, ipv6: true, skipNegotiation: true);
                await newcomer.StartAsync();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (limits.ClosingCount() > 0 && clock.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20);
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the hub ended after {clock.Elapsed.TotalSeconds:0.0} s");
                Assert.Equal(1, limits.HeldCount(IPAddress.IPv6Loopback));
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// The network holding the most gives up a connection that has had its ten seconds and opened no hub before one that
        /// opened one: a newcomer from ::1 takes the idle socket's place, the open hub stays, and a second newcomer from ::1
        /// (its network now holding as many as any) is refused.
        /// </summary>
        [Fact]
        public async Task A_connection_that_opened_no_hub_in_its_time_gives_its_place_up_before_an_open_hub()
        {
            long ahead = 0; // the limits' clock only: the port's own timeout has not closed the idle socket yet
            var limits = new P2PConnectionLimits(P2PConnectionLimits.PerSource, P2PConnectionLimits.PerIPv6Site, total: 2, knownTotal: 8)
                { NowMs = () => Environment.TickCount64 + Interlocked.Read(ref ahead) };
            var (host, port) = await StartAsync(limits);
            await using var open = Hub(port, ipv6: false, skipNegotiation: true);
            TcpClient? idle = null;
            try
            {
                await StartHubAsync(open);                       // older
                Assert.True(SpinWait.SpinUntil(() => limits.HeldCount() == 1, TimeSpan.FromSeconds(5)));
                idle = await IdleSocketAsync(port, IPAddress.Loopback); // newer, but no hub
                Assert.True(SpinWait.SpinUntil(() => limits.HeldCount() == 2, TimeSpan.FromSeconds(5)));
                Interlocked.Add(ref ahead, (long)P2PConnectionLimits.WaitingConnectionTimeout.TotalMilliseconds);

                await using var newcomer = Hub(port, ipv6: true, skipNegotiation: true);
                await StartHubAsync(newcomer);
                Assert.True(await ClosedByServerAsync(idle));
                Assert.Equal(HubConnectionState.Connected, open.State);
                Assert.Equal(HubConnectionState.Connected, newcomer.State);

                using var second = await IdleSocketAsync(port, IPAddress.IPv6Loopback);
                Assert.True(await ClosedByServerAsync(second));
                Assert.Equal(HubConnectionState.Connected, open.State);
            }
            finally
            {
                idle?.Dispose();
                await host.StopAsync(TimeSpan.FromSeconds(2));
            }
        }
    }
}
