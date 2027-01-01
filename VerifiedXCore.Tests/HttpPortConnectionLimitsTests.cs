using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Connections;
using VerifiedXCore.Arbiter;
using VerifiedXCore.Beacon;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The node's HTTP ports hold a bounded number of connections, on the hosts as the node builds them: one source has a small
    /// part, casters, bonded validators and the operator at the machine have room of their own on the validators' API port
    /// whatever others hold, and only a connection with no request on it is closed to make room.
    /// The connections are real ones from this machine, each given the address it is to come from before the port's limits see it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class HttpPortConnectionLimitsTests : IDisposable
    {
        private const string CasterIp = "198.51.100.1";
        private const string ValidatorIp = "198.51.100.7";
        private const string OutsiderIp = "203.0.113.9";
        private const string ApiQuestion = "/valapi/validator/HeartBeat";
        private const long IdleLongEnoughMs = FrostConnectionLimits.IdleSecondsBeforeMakingRoom * 1000L + 1;
        private static readonly FrostConnectionLimits.Room Api = FrostConnectionLimits.CasterApiRoom;

        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly ConcurrentDictionary<int, IPAddress> _comesFrom = new();
        private readonly ConcurrentBag<TcpClient> _clients = new();
        private long _clockMs = 1_000_000;

        public HttpPortConnectionLimitsTests()
        {
            Globals.ValidatorAddress = "xTestValidator";
            Globals.BlockCasters = new ConcurrentBag<Peers> { Caster(CasterIp) };
        }

        public void Dispose()
        {
            foreach (var client in _clients) client.Dispose();
            Globals.ValidatorAddress = _priorValidator;
            Globals.BlockCasters = _priorCasters;
        }

        private static Peers Caster(string ip) => new() { PeerIP = ip, ValidatorAddress = "xCasterAt" + ip };

        private void Wait(long ms) => Interlocked.Add(ref _clockMs, ms);
        private long Now() => Interlocked.Read(ref _clockMs);

        private FrostConnectionLimits ApiLimits(params string[] validators)
        {
            var limits = FrostConnectionLimits.ForCasterApi(() => validators, Now);
            limits.ReadValidators();
            return limits;
        }

        /// <summary>A host with the Kestrel settings and pipeline the node gives it, on a free port.</summary>
        private async Task<(IHost Host, int Port)> StartAsync<TStartup>(Action<KestrelServerOptions> configure) where TStartup : class
        {
            var host = new HostBuilder()
                .ConfigureWebHost(web => web
                    .UseKestrel(options =>
                    {
                        // Ahead of what the port itself puts on its listener.
                        options.ConfigureEndpointDefaults(listen => listen.Use(next => connection =>
                        {
                            var from = (IPEndPoint)connection.RemoteEndPoint!;
                            if (_comesFrom.TryGetValue(from.Port, out var ip)) connection.RemoteEndPoint = new IPEndPoint(ip, from.Port);
                            return next(connection);
                        }));
                        configure(options);
                    })
                    .UseStartup<TStartup>())
                .Build();
            await host.StartAsync();
            var port = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            return (host, port);
        }

        /// <summary>Its callers leave first: a server that stops waits for the connections it has.</summary>
        private async Task StopAsync(IHost host)
        {
            foreach (var client in _clients) client.Dispose();
            await host.StopAsync();
        }

        private Task<(IHost Host, int Port)> StartApiAsync(FrostConnectionLimits limits) =>
            StartAsync<StartupP2PCaster>(options => ValidatorService.CasterApiKestrel(options, 0, limits));

        private async Task<TcpClient> ConnectAsync(int port, string from)
        {
            var client = new TcpClient(new IPEndPoint(IPAddress.Loopback, 0));
            _clients.Add(client);
            _comesFrom[((IPEndPoint)client.Client.LocalEndPoint!).Port] = IPAddress.Parse(from);
            await client.ConnectAsync(IPAddress.Loopback, port);
            return client;
        }

        /// <summary>That many connections from each address, all opened, with <paramref name="sends"/> written on each.</summary>
        private async Task<List<TcpClient>> HoldAsync(int port, IEnumerable<string> from, int each, string sends = "")
        {
            var held = new List<TcpClient>();
            foreach (var ip in from)
                for (var i = 0; i < each; i++)
                {
                    var client = await ConnectAsync(port, ip);
                    held.Add(client);
                    if (sends != "")
                        try { await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(sends)); }
                        catch (IOException) { } // turned away already
                }
            return held;
        }

        private static async Task<string> AskAsync(TcpClient client, string path)
        {
            try
            {
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: node\r\n\r\n"));
                return await FrostConnectionLimitsTests.ReadAsync(client);
            }
            catch (IOException) { return ""; } // closed by the server while writing
        }

        private async Task<string> AskAsync(int port, string from, string path = ApiQuestion) => await AskAsync(await ConnectAsync(port, from), path);

        /// <summary>Whether the server has closed the connection: nothing more is to be read of it.</summary>
        private static bool Closed(TcpClient client)
        {
            try { return client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0; }
            catch (SocketException) { return true; }
        }

        private static void Eventually(Func<bool> so, string what) => Assert.True(SpinWait.SpinUntil(so, TimeSpan.FromSeconds(10)), what);

        /// <summary>Networks of their own: the first address of a /24 each.</summary>
        private static IEnumerable<string> Networks(int count, int first = 0) =>
            Enumerable.Range(first, count).Select(i => $"100.{64 + i / 250}.{i % 250}.1");

        private const string HalfAHead = "GET " + ApiQuestion + " HTTP/1.1\r\nHost: node\r\nX-Rest: ";

        // ── The validators' API port ─────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("")]            // nothing sent
        [InlineData(HalfAHead)]     // a head that is not finished
        public async Task One_source_holds_a_small_part_of_the_ports_connections(string sends)
        {
            var limits = ApiLimits();
            var (host, port) = await StartApiAsync(limits);
            using var _ = host;

            var held = await HoldAsync(port, new[] { OutsiderIp }, 3 * Api.PerOtherSource, sends);

            Eventually(() => held.Count(c => !Closed(c)) == Api.PerOtherSource, "One source holds its limit, and the rest of its connections are closed.");
            Assert.Equal(Api.PerOtherSource, limits.Counts().Held);
            Assert.StartsWith("HTTP/1.1 200", await AskAsync(port, "192.0.2.4")); // another's room is not touched
            await StopAsync(host);
        }

        [Fact]
        public async Task With_every_other_place_held_casters_validators_and_the_operator_are_answered()
        {
            var seed = SeedNodeService.GetBootstrapSeedPeers().First().PeerIP;
            var limits = ApiLimits(ValidatorIp);
            var (host, port) = await StartApiAsync(limits);
            using var _ = host;

            await HoldAsync(port, Networks(Api.OtherTotal / Api.PerOtherSource), Api.PerOtherSource, HalfAHead);
            Eventually(() => limits.Counts().Held == Api.OtherTotal, "Every place for other callers is held.");
            Assert.Equal("", await AskAsync(port, OutsiderIp));

            foreach (var from in new[] { CasterIp, seed, ValidatorIp, "127.0.0.1" })
                Assert.StartsWith("HTTP/1.1 200", await AskAsync(port, from));

            // What has not become a request in two seconds makes room for one more caller.
            Wait(IdleLongEnoughMs);
            Assert.StartsWith("HTTP/1.1 200", await AskAsync(port, OutsiderIp));
            Assert.Equal(Api.OtherTotal + 4, limits.Counts().Held);
            await StopAsync(host);
        }

        /// <summary>What honest nodes open at once on a chain of so many validators: none of it is turned away, also beside others who hold all they can.</summary>
        [Theory]
        [InlineData(200)]
        [InlineData(512)]
        public async Task No_caster_or_validator_is_turned_away_with(int validators)
        {
            // Many of them at one host's network, as nodes at one provider are.
            var ips = Enumerable.Range(0, validators).Select(i => $"198.18.{i / 200}.{1 + i % 200}").ToArray();
            var casters = Enumerable.Range(1, 5).Select(i => $"198.51.100.{i}").ToArray();
            Globals.BlockCasters = new ConcurrentBag<Peers>(casters.Select(Caster));
            var limits = ApiLimits(ips);
            var (host, port) = await StartApiAsync(limits);
            using var _ = host;
            await HoldAsync(port, Networks(Api.OtherTotal / Api.PerOtherSource), Api.PerOtherSource, HalfAHead);

            const int each = 4;
            var callers = ips.SelectMany(ip => Enumerable.Repeat(ip, each)).Concat(casters.SelectMany(ip => Enumerable.Repeat(ip, Api.PerCaster))).ToList();
            var answers = new ConcurrentBag<string>();
            // macOS lets about 128 connections wait to be accepted and resets the rest: fewer at once there, the same callers in all.
            var atOnce = OperatingSystem.IsMacOS() ? 100 : 256;
            await Parallel.ForEachAsync(callers, new ParallelOptions { MaxDegreeOfParallelism = atOnce }, async (from, _) => answers.Add(await AskAsync(port, from)));

            Assert.Equal(callers.Count, answers.Count(a => a.StartsWith("HTTP/1.1 200", StringComparison.Ordinal)));
            Assert.Equal(Api.OtherTotal + callers.Count, limits.Counts().Held); // each still open, none closed for another
            await StopAsync(host);
        }

        [Fact]
        public Task Only_a_connection_with_no_request_on_it_is_closed_to_make_room() =>
            OnlyAnIdleConnectionMakesRoom(StartApiAsync, ApiLimits(), Api, "/valapi/validator/BurnAlert", ApiQuestion);

        private async Task OnlyAnIdleConnectionMakesRoom(Func<FrostConnectionLimits, Task<(IHost, int)>> start, FrostConnectionLimits limits, FrostConnectionLimits.Room room,
            string posts, string question)
        {
            var (host, port) = await start(limits);
            using var _ = host;
            var held = await HoldAsync(port, new[] { OutsiderIp }, room.PerOtherSource);
            Eventually(() => limits.Counts().Held == room.PerOtherSource, "The source holds its limit.");

            // The oldest one begins a request, and its body is still coming in.
            await held[0].GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"POST {posts} HTTP/1.1\r\nHost: node\r\nContent-Type: application/json\r\nContent-Length: 64\r\n\r\n{{"));
            Eventually(() => limits.Counts().Serving == 1, "The request is being served.");
            Wait(IdleLongEnoughMs);
            Assert.StartsWith("HTTP/1.1 200", await AskAsync(port, OutsiderIp, question));

            Eventually(() => held.Count(Closed) == 1, "One connection made room.");
            Assert.False(Closed(held[0]));
            await held[0].GetStream().WriteAsync(Encoding.ASCII.GetBytes(new string(' ', 62) + "}"));
            Assert.StartsWith("HTTP/1.1 ", await FrostConnectionLimitsTests.ReadAsync(held[0]));
            await StopAsync(host);
        }

        [Fact]
        public async Task A_body_that_hardly_comes_in_gives_its_place_back()
        {
            var limits = ApiLimits();
            var (host, port) = await StartApiAsync(limits);
            using var _ = host;
            var client = await ConnectAsync(port, OutsiderIp);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                "POST /valapi/validator/BurnAlert HTTP/1.1\r\nHost: node\r\nContent-Type: application/json\r\nContent-Length: 60000\r\n\r\n{"));
            Eventually(() => limits.Counts().Serving == 1, "The request is being served.");

            // A kilobyte a second, in real time: above what Kestrel asks for by itself, far below what a node sends.
            for (var i = 0; i < 40 && limits.Counts().Held > 0; i++)
            {
                await Task.Delay(250);
                try { await client.GetStream().WriteAsync(new byte[250]); }
                catch (IOException) { } // the server has closed the connection
            }
            Assert.Equal(0, limits.Counts().Held);
            await StopAsync(host);
        }

        /// <summary>A caster is known from memory: it has its room before, or without, a read of the validators.</summary>
        [Fact]
        public async Task Casters_have_their_room_before_the_validators_are_read()
        {
            var limits = FrostConnectionLimits.ForCasterApi(() => null, Now);
            var (host, port) = await StartApiAsync(limits);
            using var _ = host;
            foreach (var from in new[] { CasterIp, SeedNodeService.GetBootstrapSeedPeers().Last().PeerIP })
            {
                var before = limits.Counts().Held;
                var held = await HoldAsync(port, new[] { from }, Api.PerCaster + 5);
                Eventually(() => held.Count(Closed) == 5, "A caster holds its own limit.");
                Assert.Equal(before + Api.PerCaster, limits.Counts().Held);
            }
            await StopAsync(host);
        }

        /// <summary>A connection is counted as what its address is now: a caster's that is none any more gives its place back, and another's that became one is placed again.</summary>
        [Fact]
        public async Task A_connection_does_not_keep_a_room_its_address_has_no_longer()
        {
            const string next = "198.51.100.2";
            var limits = ApiLimits(ValidatorIp);
            var (host, port) = await StartApiAsync(limits);
            using var _ = host;
            var caster = await HoldAsync(port, new[] { CasterIp }, 3);
            var other = await HoldAsync(port, new[] { next }, 3);
            var validator = await HoldAsync(port, new[] { ValidatorIp }, 3);
            Eventually(() => limits.Counts().Held == 9, "All are held.");

            limits.ReadValidators();
            Assert.Equal(9, limits.Counts().Held);
            Globals.BlockCasters = new ConcurrentBag<Peers> { Caster(next) };
            limits.ReadValidators();

            Assert.Equal(3, limits.Counts().Held);
            Eventually(() => caster.Concat(other).All(Closed), "Those of both addresses are closed.");
            Assert.DoesNotContain(validator, Closed);
            var held = await HoldAsync(port, new[] { next }, Api.PerCaster);
            Eventually(() => limits.Counts().Held == 3 + Api.PerCaster, "The new caster has a caster's room.");
            Assert.DoesNotContain(held, Closed);
            await StopAsync(host);
        }

        /// <summary>A validator that becomes a caster has a caster's room, not that and a validator's too.</summary>
        [Fact]
        public async Task A_validator_that_becomes_a_caster_has_one_room()
        {
            var limits = ApiLimits(ValidatorIp);
            var (host, port) = await StartApiAsync(limits);
            using var _ = host;
            var before = await HoldAsync(port, new[] { ValidatorIp }, Api.PerValidator);
            Eventually(() => limits.Counts().Held == Api.PerValidator, "A validator's room is held.");

            Globals.BlockCasters = new ConcurrentBag<Peers> { Caster(ValidatorIp) };
            limits.ReadValidators();
            Assert.Equal(0, limits.Counts().Held);
            Eventually(() => before.All(Closed), "Those placed as a validator's are closed.");

            var held = await HoldAsync(port, new[] { ValidatorIp }, Api.PerCaster + 5);
            Eventually(() => held.Count(Closed) == 5, "It has a caster's limit.");
            Assert.Equal(Api.PerCaster, limits.Counts().Held);
            limits.ReadValidators();
            Assert.Equal(Api.PerCaster, limits.Counts().Held);
            await StopAsync(host);
        }

        /// <summary>Two ports that ask at the same time have one read between them, and so has one that asks soon after; both running ports ask this way.</summary>
        [Fact]
        public async Task The_validators_are_read_once_for_every_port_that_asks()
        {
            var reads = 0;
            using var answer = new ManualResetEventSlim();
            var shared = new FrostConnectionLimits.SharedRead(() =>
            {
                var read = Interlocked.Increment(ref reads);
                answer.Wait(TimeSpan.FromSeconds(10));
                return new[] { ValidatorIp + read };
            }, Now);
            var first = Task.Run(shared.Get);
            Eventually(() => Volatile.Read(ref reads) == 1, "The first is reading.");
            var second = Task.Run(shared.Get);
            await Task.Delay(100);
            Assert.False(second.IsCompleted);
            answer.Set();
            Assert.Same(await first, await second);
            Assert.Same(await first, shared.Get());
            Assert.Equal(1, reads);

            Wait(15_000);
            Assert.Equal(new[] { ValidatorIp + 2 }, shared.Get());

            var asks = typeof(FrostConnectionLimits).GetField("_readValidators", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.Equal(asks.GetValue(FrostConnectionLimits.Server), asks.GetValue(FrostConnectionLimits.CasterApi));
        }

        /// <summary>A read that does not come back holds up the next only for a minute, and what it finds late replaces nothing; one that fails is made again.</summary>
        [Fact]
        public async Task A_read_of_the_validators_that_does_not_end_or_fails_is_made_again()
        {
            var reads = 0;
            using var late = new ManualResetEventSlim();
            var shared = new FrostConnectionLimits.SharedRead(() =>
            {
                switch (Interlocked.Increment(ref reads))
                {
                    case 1: late.Wait(TimeSpan.FromSeconds(10)); return new[] { "late" };
                    case 2: throw new InvalidOperationException("unread");
                    default: return new[] { "now" };
                }
            }, Now);
            var stuck = Task.Run(shared.Get);
            Eventually(() => Volatile.Read(ref reads) == 1, "The first is reading.");
            Wait(60_000);
            Assert.Throws<InvalidOperationException>(() => shared.Get());
            Assert.Equal(new[] { "now" }, shared.Get());
            late.Set();
            Assert.Equal(new[] { "late" }, await stuck);
            Assert.Equal(new[] { "now" }, shared.Get());
            Assert.Equal(3, reads);
        }

        /// <summary>A caster's or validator's connection that is turned away is logged, one line a minute at most; another caller's is not.</summary>
        [Fact]
        public void A_casters_connection_turned_away_is_logged_once_a_minute()
        {
            var limits = ApiLimits();
            List<string> Lines() => ((IEnumerable<(string Text, string FileName)>)typeof(LogUtility)
                    .GetField("FileQueue", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!)
                .Select(l => l.Text).Where(t => t.Contains("The validator API port had no room")).ToList();
            var before = Lines().Count;
            void Open(string from, int count) { for (var i = 0; i < count; i++) limits.TryAdmit(IPAddress.Parse(from)); }

            Open(OutsiderIp, Api.PerOtherSource + 20);
            Assert.Equal(before, Lines().Count);
            Open(CasterIp, Api.PerCaster + 20);
            Assert.Equal(before + 1, Lines().Count);
            Wait(60_000);
            limits.TryAdmit(IPAddress.Parse(CasterIp));
            // (All were idle a minute: it had a place. Those there now have just begun.)
            for (var i = 0; i < Api.PerCaster; i++) limits.TryAdmit(IPAddress.Parse(CasterIp));
            Assert.Equal(before + 2, Lines().Count);
            Assert.Contains("(20 such", Lines().Last());
        }

        /// <summary>
        /// One IPv6 site has a small part of the port as well, whichever of its networks its connections come from and however busy it
        /// keeps them: others are answered.
        /// </summary>
        [Fact]
        public async Task One_IPv6_site_holds_a_small_part_of_the_ports_connections()
        {
            var limits = ApiLimits();
            var (host, port) = await StartApiAsync(limits);
            using var _ = host;
            var networks = Enumerable.Range(0, Api.OtherTotal / Api.PerOtherSource).Select(i => $"2001:db8:5:{i:x}::1").ToList();

            var held = await HoldAsync(port, networks, Api.PerOtherSource);
            Eventually(() => held.Count(c => !Closed(c)) == Api.PerOtherIPv6Site, "One site holds its limit, and the rest of its connections are closed.");
            Assert.Equal(Api.PerOtherIPv6Site, limits.Counts().Held);
            foreach (var other in new[] { OutsiderIp, "2001:db8:6::1" })
                Assert.StartsWith("HTTP/1.1 200", await AskAsync(port, other));

            // Within the site too, a connection with no request on it makes room for the next, from whichever network.
            Assert.Equal("", await AskAsync(port, "2001:db8:5:ffff::1"));
            Wait(IdleLongEnoughMs);
            Assert.StartsWith("HTTP/1.1 200", await AskAsync(port, "2001:db8:5:ffff::1"));
            Assert.Equal(Api.PerOtherIPv6Site + 2, limits.Counts().Held);
            await StopAsync(host);
        }

        /// <summary>On every port: a site's places are given back, and a validator or caster in it has its own room beside them.</summary>
        [Fact]
        public void A_sites_connections_are_counted_on_every_port_and_given_back()
        {
            foreach (var (limits, room) in new[]
            {
                (new FrostConnectionLimits(() => Array.Empty<string>(), Now), new FrostConnectionLimits.Room()), // the FROST port's
                (ApiLimits(), Api), (FrostConnectionLimits.ForPublicPort(Beacon, Now), Beacon), (FrostConnectionLimits.ForPublicPort(Arbiter, Now), Arbiter),
            })
            {
                Assert.True(room.PerOtherSource < room.PerOtherIPv6Site && 4 * room.PerOtherIPv6Site <= room.OtherTotal);
                List<FrostConnectionLimits.Place> Open() => Enumerable.Range(0, room.OtherTotal)
                    .Select(i => limits.TryAdmit(IPAddress.Parse($"2001:db8:5:{i:x}::1"))).Where(p => p != null).ToList()!;
                var held = Open();
                Assert.Equal(room.PerOtherIPv6Site, held.Count);
                foreach (var place in held) place.Dispose();
                Assert.Equal(0, limits.Counts().Held);
                Assert.Equal(room.PerOtherIPv6Site, Open().Count);
            }

            const string validator = "2001:db8:5:1::7", caster = "2001:db8:5:1::8";
            Globals.BlockCasters = new ConcurrentBag<Peers> { Caster(caster) };
            var api = ApiLimits(validator);
            int Admitted(string ip, int count) => Enumerable.Range(0, count).Count(_ => api.TryAdmit(IPAddress.Parse(ip)) != null);
            for (var i = 0; i < 100; i++) api.TryAdmit(IPAddress.Parse($"2001:db8:5:{i:x}::1"));
            Assert.Equal(Api.PerValidator, Admitted(validator, Api.PerValidator + 5));
            Assert.Equal(Api.PerCaster, Admitted(caster, Api.PerCaster + 5));
        }

        // ── The beacon's file port ───────────────────────────────────────────────────────────────

        private static readonly FrostConnectionLimits.Room Beacon = FrostConnectionLimits.BeaconRoom;

        private Task<(IHost Host, int Port)> StartBeaconAsync(FrostConnectionLimits limits) =>
            StartAsync<BeaconStartup>(options => BeaconServerFast.ConfigureKestrel(options, 0, limits));

        /// <summary>One source has a small part of the port, and others are answered; once every place is held, one that has not become a request makes room.</summary>
        private async Task OneSourceHasAPart_AndAFullPortMakesRoom(Func<FrostConnectionLimits, Task<(IHost, int)>> start, FrostConnectionLimits.Room room, string question)
        {
            var limits = FrostConnectionLimits.ForPublicPort(room, Now);
            var (host, port) = await start(limits);
            using var _ = host;

            var held = await HoldAsync(port, new[] { OutsiderIp }, 2 * room.PerOtherSource);
            Eventually(() => held.Count(c => !Closed(c)) == room.PerOtherSource, "One source holds its limit, and the rest of its connections are closed.");
            Assert.StartsWith("HTTP/1.1 200", await AskAsync(port, ValidatorIp, question));

            await HoldAsync(port, Networks(room.OtherTotal / room.PerOtherSource), room.PerOtherSource, HalfAHead);
            Eventually(() => limits.Counts().Held == room.OtherTotal, "Every place is held.");
            Assert.Equal("", await AskAsync(port, "192.0.2.4", question));
            Assert.StartsWith("HTTP/1.1 200", await AskAsync(port, "127.0.0.1", question));
            Wait(IdleLongEnoughMs);
            Assert.StartsWith("HTTP/1.1 200", await AskAsync(port, "192.0.2.4", question));
            await StopAsync(host);
        }

        [Fact]
        public Task The_beacons_port_holds_a_bounded_number_of_connections() => OneSourceHasAPart_AndAFullPortMakesRoom(StartBeaconAsync, Beacon, "/data");

        /// <summary>A long upload and a long download, the oldest connections of a source that then opens more than it may hold, both arrive whole.</summary>
        [Fact]
        public async Task A_file_on_its_way_is_not_cut_off_by_a_full_port()
        {
            const string uid = "aa:1", up = "up.bin", down = "down.bin";
            var prior = (Globals.CustomPath, BeaconStartup.SaveArea);
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"beaconfiles_{Guid.NewGuid():N}")).FullName + Path.DirectorySeparatorChar;
            Globals.CustomPath = root;
            DbContext.Initialize();
            try
            {
                BeaconStartup.SaveArea = Directory.CreateDirectory(Path.Combine(root, "beacon")).FullName + Path.DirectorySeparatorChar;
                var file = new byte[24 * 1024 * 1024];
                new Random(1).NextBytes(file);
                Assert.True(BeaconPaths.TryResolve(BeaconStartup.SaveArea, uid, down, out var stored));
                Directory.CreateDirectory(Path.GetDirectoryName(stored)!);
                File.WriteAllBytes(stored, file);
                foreach (var name in new[] { up, down })
                    BeaconData.GetBeacon()!.InsertSafe(new BeaconData
                    {
                        SmartContractUID = uid, AssetName = name, IPAdress = OutsiderIp, DownloadIPAddress = OutsiderIp, AssetExpireDate = TimeUtil.GetTimeForBeaconRelease(),
                    });
                var limits = FrostConnectionLimits.ForPublicPort(Beacon, Now);
                var (host, port) = await StartBeaconAsync(limits);
                using var _ = host;

                // Half of the upload is sent, and nothing of the download is read yet.
                var form = Encoding.ASCII.GetBytes($"--b\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{up}\"\r\nContent-Type: application/octet-stream\r\n\r\n");
                var end = Encoding.ASCII.GetBytes("\r\n--b--\r\n");
                var upload = await ConnectAsync(port, OutsiderIp);
                await upload.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                    $"POST /upload/{uid} HTTP/1.1\r\nHost: beacon\r\nContent-Type: multipart/form-data; boundary=b\r\nContent-Length: {form.Length + file.Length + end.Length}\r\n\r\n"));
                await upload.GetStream().WriteAsync(form);
                await upload.GetStream().WriteAsync(file.AsMemory(0, file.Length / 2));
                var download = await ConnectAsync(port, OutsiderIp);
                await download.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET /download/{uid}/{down} HTTP/1.0\r\nHost: beacon\r\n\r\n")); // (1.0: the file as it is, not in chunks)
                Eventually(() => limits.Counts().Serving == 2, "Both are under way.");

                // The same source opens all it may, and then as many again: each takes the place of one of the idle ones.
                for (var round = 0; round < 2; round++)
                {
                    await HoldAsync(port, new[] { OutsiderIp }, Beacon.PerOtherSource);
                    Eventually(() => limits.Counts().Held == Beacon.PerOtherSource, "The source is at its limit.");
                    Wait(IdleLongEnoughMs);
                }
                Assert.Equal((Beacon.PerOtherSource, 2), limits.Counts());

                using var got = new MemoryStream();
                await download.GetStream().CopyToAsync(got);
                Assert.True(got.ToArray().AsSpan().IndexOf(file) > 0, "The download arrived whole.");
                await upload.GetStream().WriteAsync(file.AsMemory(file.Length / 2));
                await upload.GetStream().WriteAsync(end);
                Assert.StartsWith("HTTP/1.1 200", await FrostConnectionLimitsTests.ReadAsync(upload));
                Assert.True(BeaconPaths.TryResolve(BeaconStartup.SaveArea, uid, up, out var taken));
                Assert.Equal(file, File.ReadAllBytes(taken));
                await StopAsync(host);
            }
            finally
            {
                DbContext.CloseDB();
                (Globals.CustomPath, BeaconStartup.SaveArea) = prior;
                try { Directory.Delete(root, recursive: true); } catch (IOException) { } // a file still held by the OS is left for the temp cleaner
            }
        }

        // ── The arbiter's port ───────────────────────────────────────────────────────────────────

        private static readonly FrostConnectionLimits.Room Arbiter = FrostConnectionLimits.ArbiterRoom;

        private Task<(IHost Host, int Port)> StartArbiterAsync(FrostConnectionLimits limits) =>
            StartAsync<ArbiterStartup>(options => ArbiterServer.ConfigureKestrel(options, 0, limits));

        [Fact]
        public Task The_arbiters_port_holds_a_bounded_number_of_connections() => OneSourceHasAPart_AndAFullPortMakesRoom(StartArbiterAsync, Arbiter, "/");

        [Fact]
        public Task Only_a_connection_with_no_request_on_it_is_closed_to_make_room_at_the_arbiter() =>
            OnlyAnIdleConnectionMakesRoom(StartArbiterAsync, FrostConnectionLimits.ForPublicPort(Arbiter, Now), Arbiter, "/getsignedmultisig", "/");

        // ── Every port ───────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Every web host of the node has limits on its connections, and every listener is opened with them. A new host or
        /// listener without them fails here: give it limits (FrostConnectionLimits.Listen), do not list it. Listed is only the
        /// wallet API, which listens at the machine itself unless the operator opens it, and the beacon's old file
        /// server, which nothing starts any more (StartupService.StartBeacon).
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void Every_listener_of_the_node_has_connection_limits()
        {
            var root = AppContext.BaseDirectory;
            while (!Directory.Exists(Path.Combine(root, "VerifiedXCore", "Services"))) root = Path.GetDirectoryName(root)!;
            root = Path.Combine(root, "VerifiedXCore");
            var sources = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
                .Select(f => (Name: Path.GetRelativePath(root, f).Replace('\\', '/'), Text: File.ReadAllText(f)))
                .Where(f => !f.Name.StartsWith("obj/", StringComparison.Ordinal) && !f.Name.StartsWith("bin/", StringComparison.Ordinal)).ToList();

            // What is between the brackets that open where the match ends.
            static IEnumerable<string> Calls(string text, string call) => Regex.Matches(text, call).Select(m =>
            {
                var depth = 1;
                var at = m.Index + m.Length;
                while (at < text.Length && depth > 0) depth += text[at++] switch { '(' => 1, ')' => -1, _ => 0 };
                return text[(m.Index + m.Length)..at];
            });

            var open = sources.SelectMany(f => Calls(f.Text, @"\.Listen(AnyIP|Localhost|UnixSocket|Handle)\(|options\.Listen\(")
                .Where(c => !Regex.IsMatch(c, @"\.Use\((\w+\.)?Guard\)")).Select(_ => f.Name)).ToList();
            Assert.Equal(new[] { "Program.cs", "Program.cs", "Program.cs", "Program.cs" }, open);
            Assert.Equal(new[] { "Beacon/BeaconServer.cs" }, sources.Where(f => Regex.IsMatch(f.Text, @"new (TcpListener|HttpListener)\(")).Select(f => f.Name));

            var hosts = sources.SelectMany(f => Calls(f.Text, @"\.(ConfigureWebHostDefaults|ConfigureWebHost)\(")).ToList();
            static string StartupOf(string host) => Regex.Match(host, @"UseStartup<(\w+)>").Groups[1].Value;
            Assert.Equal(sources.Sum(f => Regex.Matches(f.Text, @"UseStartup<").Count), hosts.Count);
            Assert.Equal(new[] { "ArbiterStartup", "BeaconStartup", "FrostStartup", "Startup", "StartupP2P", "StartupP2PCaster", "StartupP2PValidator" },
                hosts.Select(StartupOf).OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal(new[] { "Startup" }, hosts.Where(h => !Regex.IsMatch(h, @", (Frost|P2P)ConnectionLimits\.\w+\)")).Select(StartupOf));

            // Where a connection without a request is closed to make room, the pipeline says which have one.
            foreach (var startup in hosts.Where(h => h.Contains("FrostConnectionLimits.")).Select(StartupOf))
            {
                var pipeline = sources.Single(f => f.Name.EndsWith("/" + startup + ".cs", StringComparison.Ordinal) || f.Name == startup + ".cs").Text;
                var tracked = pipeline.IndexOf("FrostConnectionLimits.TrackRequest", StringComparison.Ordinal);
                Assert.True(tracked > 0 && tracked < pipeline.IndexOf("app.UseRouting()", StringComparison.Ordinal), startup);
            }
        }

        [Fact]
        public void Kestrels_own_ceiling_is_above_every_limit()
        {
            var options = new KestrelServerOptions { ApplicationServices = new ServiceCollection().AddOptions().BuildServiceProvider() };
            ValidatorService.CasterApiKestrel(options, 0, ApiLimits());
            Assert.True(options.Limits.MaxConcurrentConnections > Api.CasterTotal + Api.ValidatorTotal + Api.OtherTotal + Api.Loopback);
            Assert.Equal(FrostConnectionLimits.ServerTotal, new FrostConnectionLimits.Room().ServerTotal);
        }
    }
}
