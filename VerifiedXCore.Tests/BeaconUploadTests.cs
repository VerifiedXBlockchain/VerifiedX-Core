using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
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
    /// What a file sent to a beacon costs the node: the file goes to disk as it comes, nothing else of the request is kept.
    /// Over real sockets, on the host as the node builds it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BeaconUploadTests : IDisposable
    {
        private const string Uid = "8b8b8b8b8b8b8b8b8b8b8b8b8b8b8b8b:1790500090";
        private const string Here = "127.0.0.1";
        private const int MiB = 1024 * 1024;

        private readonly (string?, string, Beacons?, IHttpClientFactory, Func<string, long>, string?) _prior =
            (Globals.CustomPath, BeaconStartup.SaveArea, Globals.SelfBeacon, Globals.HttpClientFactory, AssetStorage.FreeDiskBytes, Globals.ValidatorAddress);
        private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"beaconupload_{Guid.NewGuid():N}")).FullName + Path.DirectorySeparatorChar;
        private readonly ConcurrentDictionary<int, IPAddress> _comesFrom = new();
        private readonly ConcurrentBag<TcpClient> _clients = new();
        private readonly List<IHost> _hosts = new();

        public BeaconUploadTests()
        {
            Globals.CustomPath = _root;
            DbContext.Initialize();
            BeaconStartup.SaveArea = Directory.CreateDirectory(Path.Combine(_root, "beacon")).FullName + Path.DirectorySeparatorChar;
            Globals.SelfBeacon = new Beacons { SelfBeacon = true, SelfBeaconActive = true, FileCachePeriodDays = 2 };
            Globals.HttpClientFactory = Mock.Of<IHttpClientFactory>(f => f.CreateClient(It.IsAny<string>()) == new HttpClient());
        }

        public void Dispose()
        {
            foreach (var client in _clients) client.Dispose();
            foreach (var host in _hosts) { host.StopAsync().Wait(TimeSpan.FromSeconds(10)); host.Dispose(); }
            DbContext.CloseDB();
            (Globals.CustomPath, BeaconStartup.SaveArea, Globals.SelfBeacon, Globals.HttpClientFactory, AssetStorage.FreeDiskBytes, Globals.ValidatorAddress) = _prior;
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } // a file still held by the OS is left for the temp cleaner
        }

        // ── The hosts, and what is sent to them ──────────────────────────────────────────────────

        private async Task<int> StartAsync<TStartup>(Action<KestrelServerOptions> configure) where TStartup : class
        {
            var host = new HostBuilder().ConfigureWebHost(web => web.UseKestrel(options =>
            {
                options.ConfigureEndpointDefaults(listen => listen.Use(next => connection =>
                {
                    var from = (IPEndPoint)connection.RemoteEndPoint!;
                    if (_comesFrom.TryGetValue(from.Port, out var ip)) connection.RemoteEndPoint = new IPEndPoint(ip, from.Port);
                    return next(connection);
                }));
                configure(options);
            }).UseStartup<TStartup>()).Build();
            _hosts.Add(host);
            await host.StartAsync();
            return new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        }

        private Task<int> StartBeaconAsync() =>
            StartAsync<BeaconStartup>(options => BeaconServerFast.ConfigureKestrel(options, 0, FrostConnectionLimits.ForPublicPort(FrostConnectionLimits.BeaconRoom)));

        private TcpClient Connect(int port, string from = Here)
        {
            var client = new TcpClient(new IPEndPoint(IPAddress.Loopback, 0)) { ReceiveTimeout = 30_000 };
            _clients.Add(client);
            _comesFrom[((IPEndPoint)client.Client.LocalEndPoint!).Port] = IPAddress.Parse(from);
            client.Connect(IPAddress.Loopback, port);
            return client;
        }

        private static byte[] Text(string text) => Encoding.ASCII.GetBytes(text);
        private static byte[] Head(string path, long length, string type = "multipart/form-data; boundary=b", string method = "POST") =>
            Text($"{method} {path} HTTP/1.1\r\nHost: beacon\r\nContent-Type: {type}\r\nContent-Length: {length}\r\n\r\n");
        private static byte[] FilePart(string name) => Text($"--b\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{name}\"\r\n\r\n");
        private static readonly byte[] TextPart = Text("--b\r\nContent-Disposition: form-data; name=\"note\"\r\n\r\n");
        private static readonly byte[] End = Text("\r\n--b--\r\n");

        /// <summary>A request with one file, all of it up to its content.</summary>
        private static byte[] UploadOf(string name, long length, string uid = Uid) =>
            Head($"/upload/{uid}", FilePart(name).Length + length + End.Length).Concat(FilePart(name)).ToArray();

        /// <summary>Sends that many letters, or as many as the host takes before it turns the caller away.</summary>
        private static void SendLetters(TcpClient client, long count)
        {
            var some = Encoding.ASCII.GetBytes(new string('a', MiB));
            try { for (; count > 0; count -= some.Length) client.GetStream().Write(some, 0, (int)Math.Min(count, some.Length)); }
            catch (IOException) { }
        }

        /// <summary>The first line of the answer.</summary>
        private static string AnswerOn(TcpClient client)
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII, false, 256, leaveOpen: true);
            return reader.ReadLine() ?? "";
        }

        private static void Announce(string name, string from = Here, string to = "", string uid = Uid, long? expires = null) =>
            BeaconData.GetBeacon()!.InsertSafe(new BeaconData { SmartContractUID = uid, AssetName = name, IPAdress = from, NextAssetOwnerAddress = to, AssetExpireDate = expires ?? TimeUtil.GetTimeForBeaconRelease() });

        private static string PathOf(string name, string uid = Uid) => BeaconPaths.TryResolve(BeaconStartup.SaveArea, uid, name, out var path) ? path : throw new ArgumentException(name);
        private static string[] Files() => Directory.GetFiles(BeaconStartup.SaveArea, "*", SearchOption.AllDirectories);

        private static async Task Eventually(Func<bool> holds, string what, int seconds = 20)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!holds())
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(seconds), what);
                await Task.Delay(20);
            }
        }

        // ── Memory and threads ───────────────────────────────────────────────────────────────────

        /// <summary>Uploads that hold all but their last bytes: what they sent beside the file is not in memory, as a part of a form or as an ordinary form's value.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task What_is_not_the_file_is_not_kept_in_memory(bool inParts)
        {
            Announce("art.bin");
            var port = await StartBeaconAsync();
            var start = GC.GetTotalMemory(true);
            var before = inParts ? TextPart : Text("note=");
            for (var i = 0; i < 3; i++)
            {
                var client = Connect(port);
                client.GetStream().Write(Head($"/upload/{Uid}", before.Length + 150L * MiB + End.Length, inParts ? "multipart/form-data; boundary=b" : "application/x-www-form-urlencoded"));
                client.GetStream().Write(before);
                SendLetters(client, 150L * MiB);
            }
            await Task.Delay(1_000);
            var held = (GC.GetTotalMemory(true) - start) / MiB;
            Assert.True(held < 20, $"{held} MB are held for three uploads.");
            Assert.Empty(Files());
        }

        /// <summary>Uploads that come slowly hold no thread: other work in the process goes on.</summary>
        [Fact]
        public async Task Slow_uploads_hold_no_thread()
        {
            var port = await StartBeaconAsync();
            for (var network = 0; network < 4; network++)
            {
                Announce("art.bin", $"198.51.{network}.1");
                for (var i = 0; i < 100; i++)
                {
                    var client = Connect(port, $"198.51.{network}.1");
                    client.GetStream().Write(UploadOf("art.bin", MiB));
                    SendLetters(client, 100);
                }
            }
            Thread.Sleep(1_000);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var ran = new CountdownEvent(100); // not disposed: work that waits longer than the test still reports to it
            for (var i = 0; i < 100; i++) ThreadPool.QueueUserWorkItem(_ => ran.Signal());
            ran.Wait(TimeSpan.FromSeconds(10));
            Assert.True(clock.ElapsedMilliseconds < 2_000, $"Other work waited {clock.ElapsedMilliseconds} ms.");
        }

        /// <summary>A name, an extension or a contract that is not taken is refused at once: none of the file has been sent yet.</summary>
        [Theory]
        [InlineData("..%2Fart.bin", Uid, "400")]
        [InlineData("art.exe", Uid, "403")]
        [InlineData("other.bin", Uid, "403")]
        [InlineData("art.bin", "aa:1", "403")]
        public async Task What_is_not_taken_is_refused_before_it_is_read(string name, string uid, string status)
        {
            Globals.RejectAssetExtensionTypes.Add(".exe");
            Announce("art.bin");
            var client = Connect(await StartBeaconAsync());
            client.ReceiveTimeout = 5_000;
            client.GetStream().Write(UploadOf(name.Replace("%2F", "/"), MiB, uid));
            Assert.StartsWith("HTTP/1.1 " + status, AnswerOn(client));
            Assert.Empty(Files());
        }

        /// <summary>One upload, whole; the first line of the answer.</summary>
        private string Send(int port, string name, long length, string from = Here)
        {
            var client = Connect(port, from);
            client.GetStream().Write(UploadOf(name, length));
            SendLetters(client, length);
            client.GetStream().Write(End);
            return AnswerOn(client);
        }

        /// <summary>The wallet's own upload of the longest file, byte for byte.</summary>
        [Fact]
        public async Task The_wallets_upload_arrives_as_it_was_sent()
        {
            var sent = Path.Combine(_root, "\u00e4rt 1.bin"); // a name that a form writes in two ways
            using (var file = File.Create(sent))
            {
                var (rnd, some) = (new Random(1), new byte[MiB]);
                for (var i = 0; i < 150; i++) { rnd.NextBytes(some); file.Write(some); }
            }
            var name = Path.GetFileName(sent);
            Announce(name);
            var before = TimeUtil.GetTime();
            Assert.Equal(1, (await BeaconClient.Send_New(sent, Here, await StartBeaconAsync(), Uid)).Status);
            using (var hash = System.Security.Cryptography.SHA256.Create())
            using (FileStream one = File.OpenRead(sent), other = File.OpenRead(PathOf(name)))
                Assert.Equal(hash.ComputeHash(one), hash.ComputeHash(other));
            Assert.Single(Files());
            Assert.InRange(Assert.Single(BeaconData.GetBeaconData()!).AssetReceiveDate, before, TimeUtil.GetTime());
        }

        /// <summary>An upload that breaks off, in the file or just after it, leaves nothing, and the next try brings the file.</summary>
        [Theory]
        [InlineData(500_000, "")]
        [InlineData(1_000_000, "")]
        [InlineData(1_000_000, "\r\n--b\r\n")]
        public async Task An_upload_that_breaks_off_leaves_nothing(int comes, string then)
        {
            Announce("art.bin");
            var port = await StartBeaconAsync();
            using (var client = Connect(port))
            {
                client.GetStream().Write(UploadOf("art.bin", 1_000_000));
                SendLetters(client, comes);
                client.GetStream().Write(Text(then));
                await Eventually(() => Files().Length == 1 && new FileInfo(Files()[0]).Length >= comes - 100, "The file is coming in.");
                Assert.False(File.Exists(PathOf("art.bin")));
            }
            await Eventually(() => Directory.GetFileSystemEntries(BeaconStartup.SaveArea).Length == 0, "What came is taken off, and its folder.");
            Assert.StartsWith("HTTP/1.1 200", Send(port, "art.bin", 1_000_000));
            Assert.Equal(1_000_000, new FileInfo(PathOf("art.bin")).Length);
        }

        /// <summary>A file the beacon has is answered as taken also to a sender on a slow line, who sends all of it before it reads the answer.</summary>
        [Fact]
        public async Task A_file_that_is_here_is_answered_as_taken_on_a_slow_line()
        {
            Announce("art.bin");
            var port = await StartBeaconAsync();
            Assert.StartsWith("HTTP/1.1 200", Send(port, "art.bin", MiB));
            var client = Connect(port);
            client.GetStream().Write(UploadOf("art.bin", MiB));
            var some = Encoding.ASCII.GetBytes(new string('a', MiB / 8));
            for (var i = 0; i < 8; i++) { client.GetStream().Write(some); await Task.Delay(1_000); }
            client.GetStream().Write(End);
            Assert.StartsWith("HTTP/1.1 202", AnswerOn(client));
            Assert.Single(Files());
        }

        /// <summary>Two uploads of one file at once: the first that is whole stays, and what its receiver asked for meanwhile is still in the row.</summary>
        [Fact]
        public async Task Two_uploads_of_a_file_at_once_leave_one()
        {
            Announce("art.bin");
            var port = await StartBeaconAsync();
            var both = new[] { Connect(port), Connect(port) };
            foreach (var client in both)
            {
                client.GetStream().Write(UploadOf("art.bin", MiB));
                SendLetters(client, MiB);
            }
            await Eventually(() => Files().Length == 2, "Both are coming in.");
            BeaconData.GetBeacon()!.UpdateManySafe(x => new BeaconData { DownloadIPAddress = "10.0.0.9", NextOwnerReference = "r", IsReady = true }, x => true);
            both[1].GetStream().Write(End);
            Assert.StartsWith("HTTP/1.1 200", AnswerOn(both[1]));
            both[0].GetStream().Write(End);
            Assert.StartsWith("HTTP/1.1 202", AnswerOn(both[0]));
            Assert.Equal(PathOf("art.bin"), Assert.Single(Files()));
            Assert.Equal(MiB, new FileInfo(PathOf("art.bin")).Length);
            var row = Assert.Single(BeaconData.GetBeaconData()!);
            Assert.Equal(("10.0.0.9", "r", true), (row.DownloadIPAddress, row.NextOwnerReference, row.IsReady));
        }

        /// <summary>A few short parts before the file are passed over; more than that, no file, or no form in parts, is no upload.</summary>
        [Theory]
        [InlineData(3, 100, "200")]
        [InlineData(1, 17_000, "400")]
        [InlineData(100, 0, "400")]
        public async Task Little_beside_the_file_is_passed_over(int parts, int length, string status)
        {
            Announce("art.bin");
            var client = Connect(await StartBeaconAsync());
            var beside = Enumerable.Repeat(Encoding.ASCII.GetString(TextPart) + new string('t', length) + "\r\n", parts);
            var body = Text(string.Concat(beside) + Encoding.ASCII.GetString(FilePart("art.bin")) + "file" + Encoding.ASCII.GetString(End));
            client.GetStream().Write(Head($"/upload/{Uid}", body.Length).Concat(body).ToArray());
            Assert.StartsWith("HTTP/1.1 " + status, AnswerOn(client));
            Assert.Equal(status == "200" ? new[] { "file" } : Array.Empty<string>(), Files().Select(File.ReadAllText));
        }
    }
}
