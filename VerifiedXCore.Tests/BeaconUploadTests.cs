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
    /// What a file sent to a beacon costs the node: the file goes to disk as it comes, nothing else of the request is kept, and the
    /// beacon's own round takes off the disk what nobody can ask for any more. Over real sockets, on the hosts as the node builds them.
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

        private static SemaphoreSlim BeaconRound => (SemaphoreSlim)typeof(BeaconService).GetField("BeaconServiceLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;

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

        /// <summary>Many uploads on a disk that takes its time hold a few threads only.</summary>
        [Fact]
        public async Task Uploads_on_a_slow_disk_leave_the_node_its_threads()
        {
            var port = await StartBeaconAsync();
            var uploads = new List<TcpClient>();
            foreach (var network in Enumerable.Range(0, 2))
            {
                Announce("art.bin", $"198.51.{network}.1");
                for (var i = 0; i < 100; i++)
                {
                    uploads.Add(Connect(port, $"198.51.{network}.1"));
                    uploads[^1].GetStream().Write(UploadOf("art.bin", MiB));
                }
            }
            await Eventually(() => Files().Length == uploads.Count, "All have begun.");
            AssetStorage.FreeDiskBytes = _ => { Thread.Sleep(30); return long.MaxValue / 2; }; // asked before each piece is written
            var some = Encoding.ASCII.GetBytes(new string('a', 64 * 1024));
            foreach (var client in uploads) client.GetStream().Write(some);
            Thread.Sleep(500);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var ran = new CountdownEvent(100); // not disposed: work that waits longer than the test still reports to it
            for (var i = 0; i < 100; i++) ThreadPool.QueueUserWorkItem(_ => ran.Signal());
            ran.Wait(TimeSpan.FromSeconds(10));
            Assert.True(clock.ElapsedMilliseconds < 1_000, $"Other work waited {clock.ElapsedMilliseconds} ms.");
            AssetStorage.FreeDiskBytes = _ => long.MaxValue / 2; // they end soon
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
        private string Send(int port, string name, long length, string from = Here, string uid = Uid)
        {
            var client = Connect(port, from);
            client.GetStream().Write(UploadOf(name, length, uid));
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

        /// <summary>A form sent to a route of the validators' API that takes no body is not read into memory: it is in no count of what callers hold there.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task The_validators_api_keeps_no_form_in_memory(bool inParts)
        {
            Globals.ValidatorAddress = "xTestValidator";
            var port = await StartAsync<StartupP2PCaster>(options => ValidatorService.CasterApiKestrel(options, 0, FrostConnectionLimits.ForCasterApi(() => Array.Empty<string>())));
            Assert.StartsWith("HTTP/1.1 202", Ask(port)); // what the host makes at its first request is not counted
            var start = GC.GetTotalMemory(true);
            const int callers = 30;
            for (var i = 0; i < callers; i++)
            {
                var client = Connect(port, $"198.51.{i / 10}.1");
                var body = inParts ? TextPart.Concat(new byte[5 * MiB - 200].Select(_ => (byte)'a')).Concat(Text("\r\n")).Concat(TextPart).ToArray()
                    : Text("a=" + new string('a', 4 * MiB - 100) + "&b=" + new string('b', MiB - 200));
                try
                {
                    client.GetStream().Write(Head("/valapi/validator/HeartBeat/x", 5 * MiB, inParts ? "multipart/form-data; boundary=b" : "application/x-www-form-urlencoded", "GET"));
                    client.GetStream().Write(body);
                }
                catch (IOException) { }
            }
            await Task.Delay(1_000);
            var held = (GC.GetTotalMemory(true) - start) / MiB;
            Assert.True(held < 40, $"{held} MB are held for {callers} requests of 5 MB.");

            string Ask(int at)
            {
                var client = Connect(at);
                client.GetStream().Write(Text("GET /valapi/validator/HeartBeat/x HTTP/1.1\r\nHost: api\r\n\r\n"));
                return AnswerOn(client);
            }
        }

        /// <summary>The beacon's own round takes an expired file off the disk.</summary>
        [Fact]
        public async Task An_expired_file_is_deleted()
        {
            Announce("art.bin");
            var port = await StartBeaconAsync();
            var client = Connect(port);
            client.GetStream().Write(UploadOf("art.bin", 1_000));
            SendLetters(client, 1_000);
            client.GetStream().Write(End);
            Assert.StartsWith("HTTP/1.1 200", AnswerOn(client));
            Assert.Equal(1_000, new FileInfo(PathOf("art.bin")).Length);

            Age("art.bin");
            BeaconData.GetBeacon()!.UpdateManySafe(x => new BeaconData { AssetExpireDate = 1 }, x => true);
            await ARoundAsync();
            Assert.Null(BeaconData.GetBeaconData());
            Assert.Empty(Files());
            Assert.Empty(Directory.GetDirectories(BeaconStartup.SaveArea));
        }

        private static void Age(string name, double days = 2) => File.SetLastWriteTimeUtc(PathOf(name), DateTime.UtcNow.AddDays(-days));

        /// <summary>One round of the beacon's own (<see cref="BeaconService.BeaconRunService"/>), to its end.</summary>
        private static async Task ARoundAsync()
        {
            using var stop = new CancellationTokenSource();
            Announce("its first act", uid: "ee:1", expires: 1);
            var running = BeaconService.BeaconRunService(stop.Token);
            await Eventually(() => !BeaconData.GetBeacon()!.Exists(x => x.SmartContractUID == "ee:1") && BeaconRound.CurrentCount == 1, "The round ends.");
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }

        /// <summary>
        /// A round leaves what somebody may still ask for: a file another row names, one sent again since, one still coming in, and what is not a
        /// contract's file. It takes off what an upload left that ended with the node, and what is left of a file whose rows are gone.
        /// </summary>
        [Fact]
        public async Task A_round_takes_off_only_what_no_row_names()
        {
            void Store(string name, string uid = Uid)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PathOf(name, uid))!);
                File.WriteAllText(PathOf(name, uid), "x");
                File.SetLastWriteTimeUtc(PathOf(name, uid), DateTime.UtcNow.AddDays(-2));
            }
            File.WriteAllText(Path.Combine(BeaconStartup.SaveArea, "beacon_ref.bak"), "a-reference");
            File.SetLastWriteTimeUtc(Path.Combine(BeaconStartup.SaveArea, "beacon_ref.bak"), DateTime.UtcNow.AddDays(-9));
            Announce("both.bin", expires: 1);
            Announce("both.bin", "10.0.0.2");
            Announce("gone.bin", expires: 1);
            Announce("only.bin", uid: "aa:1");
            foreach (var name in new[] { "both.bin", "gone.bin", "left.bin", "new.bin", Guid.NewGuid().ToString("N") + ".part" }) Store(name);
            Store("only.bin", "aa:1");
            Store("only.bin", "bb:1"); // of another contract
            File.SetLastWriteTimeUtc(PathOf("new.bin"), DateTime.UtcNow.AddMinutes(-50));

            await ARoundAsync();
            Assert.Equal(new[] { "both.bin", "new.bin", "only.bin", "beacon_ref.bak" }.OrderBy(x => x), Files().Select(Path.GetFileName).OrderBy(x => x));
            Assert.True(File.Exists(PathOf("only.bin", "aa:1")));
        }

        /// <summary>A file that was here before is found by a new upload, and is then as new: a round just after leaves it for its receiver.</summary>
        [Fact]
        public async Task A_file_sent_again_is_kept_as_a_new_one()
        {
            var port = await StartBeaconAsync();
            Announce("art.bin");
            Assert.StartsWith("HTTP/1.1 200", Send(port, "art.bin", 1_000));
            Age("art.bin");
            Assert.StartsWith("HTTP/1.1 202", Send(port, "art.bin", 1_000));
            BeaconData.GetBeacon()!.DeleteAll(); // as a round sees it that read the rows before they were announced
            await ARoundAsync();
            Assert.Equal(1_000, new FileInfo(PathOf("art.bin")).Length);

            // Not by an address that has announced another file only: nobody waits for this one.
            Age("art.bin");
            Announce("other.bin");
            Assert.StartsWith("HTTP/1.1 202", Send(port, "art.bin", 1_000));
            await ARoundAsync();
            Assert.Empty(Files());
        }

        /// <summary>A folder that cannot be read does not keep a round from the others.</summary>
        [Fact]
        public async Task A_round_goes_on_after_a_folder_it_cannot_read()
        {
            if (OperatingSystem.IsWindows()) return; // no such folder can be made simply there
            var folders = Enumerable.Range(0, 9).Select(i => Directory.CreateDirectory(Path.Combine(BeaconStartup.SaveArea, "aa" + i)).FullName).ToList();
            foreach (var folder in folders)
            {
                File.WriteAllText(Path.Combine(folder, "art.bin"), "x");
                File.SetLastWriteTimeUtc(Path.Combine(folder, "art.bin"), DateTime.UtcNow.AddDays(-2));
            }
            Mode(folders[4], "000");
            try { await ARoundAsync(); }
            finally { Mode(folders[4], "755"); }
            Assert.Equal(new[] { folders[4] }, Directory.GetDirectories(BeaconStartup.SaveArea));
        }

        private static void Mode(string folder, string mode) => System.Diagnostics.Process.Start("chmod", new[] { mode, folder })!.WaitForExit();

        /// <summary>The files of a folder that cannot be read stay in the number they were in before. Where there was none, at the node's start, the other folders' files are counted all the same.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_folder_that_cannot_be_read_takes_nothing_off_the_count(bool countedBefore)
        {
            if (OperatingSystem.IsWindows()) return; // no such folder can be made simply there
            var prior = BeaconFiles.MostFiles;
            await ARoundAsync(); // nothing is here
            var folders = Enumerable.Range(0, 9).Select(i => Directory.CreateDirectory(Path.Combine(BeaconStartup.SaveArea, "aa" + i)).FullName).ToList();
            foreach (var folder in folders) File.WriteAllText(Path.Combine(folder, "art.bin"), "x");
            if (countedBefore) await ARoundAsync();
            Mode(folders[4], "000");
            try
            {
                await ARoundAsync();
                BeaconFiles.MostFiles = (countedBefore ? 9 : 8) + 1;
                var port = await StartBeaconAsync();
                Announce("last.bin");
                Announce("too many.bin");
                Assert.StartsWith("HTTP/1.1 200", Send(port, "last.bin", 0));
                Assert.StartsWith("HTTP/1.1 507", Send(port, "too many.bin", 0));
            }
            finally
            {
                Mode(folders[4], "755");
                BeaconFiles.MostFiles = prior;
            }
        }

        /// <summary>A downloaded file goes at once where the beacon is set so, but not while another receiver waits for it.</summary>
        [Fact]
        public async Task A_downloaded_file_goes_once_nobody_else_waits_for_it()
        {
            Announce("art.bin", to: "xA");
            Announce("art.bin", "10.0.0.2", to: "xB");
            BeaconData.GetBeacon()!.UpdateManySafe(x => new BeaconData { DeleteAfterDownload = true }, x => true);
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf("art.bin"))!);
            File.WriteAllText(PathOf("art.bin"), "x");
            foreach (var (receiver, left) in new[] { ("198.51.100.1", 1), ("198.51.100.2", 0) })
            {
                var row = BeaconData.GetBeaconData()![0].Id;
                BeaconData.GetBeacon()!.UpdateManySafe(x => new BeaconData { DownloadIPAddress = receiver }, x => x.Id == row);
                await new P2P.P2PBeaconServer { Context = new NEW03_PrivateBeaconTests.FakeContext(receiver) }.BeaconFileIsDownloaded($"[\"{Uid}\",\"art.bin\"]");
                Assert.Equal(left, Files().Length);
            }
        }

        /// <summary>Uploads at once, on a disk with little room: they leave the node what it needs itself.</summary>
        [Fact]
        public async Task A_beacon_leaves_the_node_room_on_the_disk()
        {
            const long floor = 5L * 1024 * MiB, room = 10 * MiB;
            AssetStorage.FreeDiskBytes = _ => floor + room - Files().Sum(f => { try { return new FileInfo(f).Length; } catch (FileNotFoundException) { return 0; } });
            var port = await StartBeaconAsync();
            var uploads = Enumerable.Range(0, 20).Select(i =>
            {
                Announce($"art{i}.bin");
                return Task.Factory.StartNew(() =>
                {
                    var client = Connect(port);
                    try
                    {
                        client.GetStream().Write(UploadOf($"art{i}.bin", 2 * MiB));
                        SendLetters(client, 2 * MiB);
                        client.GetStream().Write(End);
                        return AnswerOn(client);
                    }
                    catch (IOException) { return "turned away"; }
                }, TaskCreationOptions.LongRunning);
            }).ToArray();
            var answers = await Task.WhenAll(uploads);
            Assert.InRange(Files().Sum(f => new FileInfo(f).Length), 0, room);
            Assert.InRange(answers.Count(a => a.StartsWith("HTTP/1.1 200")), 0, 5);
        }

        /// <summary>Files without content take no room, but each takes an entry of the file system: a beacon keeps no more than a disk has room for.</summary>
        [Fact]
        public async Task A_beacon_keeps_a_limited_number_of_files()
        {
            var prior = BeaconFiles.MostFiles;
            try
            {
                await ARoundAsync(); // counts what is here: nothing
                BeaconFiles.MostFiles = 3;
                var port = await StartBeaconAsync();
                var answers = new List<string>();
                for (var i = 0; i < 5; i++) { Announce($"art{i}.bin"); answers.Add(Send(port, $"art{i}.bin", 0).Substring(0, 12)); }
                Assert.Equal(new[] { "HTTP/1.1 200", "HTTP/1.1 200", "HTTP/1.1 200", "HTTP/1.1 507", "HTTP/1.1 507" }, answers);
                Age("art0.bin");
                BeaconData.GetBeacon()!.DeleteManySafe(x => x.AssetName == "art0.bin");
                await ARoundAsync();
                Assert.StartsWith("HTTP/1.1 200", Send(port, "art4.bin", 0));
            }
            finally { BeaconFiles.MostFiles = prior; }
        }

        /// <summary>A round goes from folder to folder while files come and go in those it has counted already, and in new ones: the number it ends with is what is on the disk.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_round_counts_what_comes_and_goes_meanwhile(bool come)
        {
            var prior = BeaconFiles.MostFiles;
            try
            {
                var port = await StartBeaconAsync();
                var uids = Enumerable.Range(0, 600).ToDictionary(i => $"c{i}1", i => $"c{i}:1");
                foreach (var uid in uids.Values)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(PathOf("art.bin", uid))!);
                    File.WriteAllText(PathOf("art.bin", uid), "x");
                    BeaconData.GetBeacon()!.InsertSafe(new BeaconData { SmartContractUID = uid, AssetName = "art.bin", IPAdress = Here, DownloadIPAddress = Here, DeleteAfterDownload = true, AssetExpireDate = TimeUtil.GetTimeForBeaconRelease() });
                }
                // In the round's own order, so that it is ahead of them.
                var folders = new DirectoryInfo(BeaconStartup.SaveArea).EnumerateDirectories().Select(d => uids[d.Name]).ToList();
                var round = Task.Run(ARoundAsync);
                var acts = 0;
                for (; !round.IsCompleted && acts < folders.Count; acts++)
                {
                    if (!come)
                    {
                        await new P2P.P2PBeaconServer { Context = new NEW03_PrivateBeaconTests.FakeContext(Here) }.BeaconFileIsDownloaded($"[\"{folders[acts]}\",\"art.bin\"]");
                        continue;
                    }
                    var uid = acts % 2 == 0 ? folders[acts] : $"new{acts}:1";
                    Announce("more.bin", uid: uid);
                    Assert.StartsWith("HTTP/1.1 200", Send(port, "more.bin", 0, uid: uid));
                    if (_clients.TryTake(out var sent)) sent.Dispose();
                }
                await round;
                Assert.Equal(folders.Count + (come ? acts : -acts), Files().Length);

                BeaconFiles.MostFiles = Files().Length + 1;
                Announce("last.bin");
                Announce("too many.bin");
                Assert.StartsWith("HTTP/1.1 200", Send(port, "last.bin", 0));
                Assert.StartsWith("HTTP/1.1 507", Send(port, "too many.bin", 0));
            }
            finally { BeaconFiles.MostFiles = prior; }
        }

        // ── Every host ───────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// No code of the node reads a form: the framework reads all of one before anything can be said about it, and keeps what is not a file in
        /// memory. Read an upload part by part, as BeaconFiles does. And a host with controllers that others reach does not let the framework read
        /// one for them; a new one belongs here. (The wallet's API listens at the machine itself unless the operator opens it.)
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public async Task No_host_that_others_reach_reads_a_form()
        {
            var source = PreAuthenticationDoSTests.NodeSource();
            Assert.Empty(source.Where(f => System.Text.RegularExpressions.Regex.IsMatch(f.Value, @"\.Form\b(?!\w)|\bReadForm(Async)?\(|\bIForm(File|Collection|Feature)\b|\[FromForm\b")).Select(f => f.Key));
            Assert.Equal(new[] { "Startup.cs", "StartupP2PCaster.cs" },
                source.Where(f => System.Text.RegularExpressions.Regex.IsMatch(f.Value, @"^(?!\s*//).*\.(AddControllers|MapControllers|MapControllerRoute)\w*\(", System.Text.RegularExpressions.RegexOptions.Multiline))
                    .Select(f => f.Key).OrderBy(f => f, StringComparer.Ordinal));

            await StartAsync<StartupP2PCaster>(options => options.Listen(IPAddress.Loopback, 0));
            var read = _hosts[^1].Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Mvc.MvcOptions>>().Value.ValueProviderFactories.Select(f => f.GetType().Name);
            Assert.Equal(new[] { "QueryStringValueProviderFactory", "RouteValueProviderFactory" }, read.OrderBy(f => f, StringComparer.Ordinal));
        }
    }
}
