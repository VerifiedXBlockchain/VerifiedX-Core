using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Newtonsoft.Json;
using VerifiedXCore.Beacon;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The hub that a beacon's clients call (/beacon, <see cref="P2PBeaconServer"/>) is served where a beacon runs and nowhere else, and a file goes from its sender through it to
    /// its receiver. Over real sockets, with the P2P host as the node builds it, the beacon's own file server and the node's own client.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class BeaconHubTests : BtcAttestTestBase
    {
        private const string Here = "127.0.0.1";
        private readonly (Beacons?, int, string?, string) _prior = (Globals.SelfBeacon, Globals.Port, Globals.BeaconReference.Reference, BeaconStartup.SaveArea);
        private readonly Action<Microsoft.AspNetCore.Http.Connections.Client.HttpConnectionOptions> _priorRule = P2PClient.BeaconHostRule;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly HttpClient _priorClient = BeaconClient.AssetDownloadClient;

        private readonly string _priorVersion = Globals.CLIVersion;

        public BeaconHubTests() : base(realMainnetRules: false)
        {
            Globals.BannedIPs ??= new(); // (as start-up leaves them)
            Globals.CLIVersion = $"{Globals.MajorVer}.{Globals.MinorVer}";
        }

        public override void Dispose()
        {
            if (Globals.Beacon.TryRemove(Here, out var held)) held.Connection?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            Globals.Beacons.TryRemove(Here, out _);
            (Globals.SelfBeacon, Globals.Port, Globals.BeaconReference.Reference, BeaconStartup.SaveArea) = _prior;
            (P2PClient.BeaconHostRule, Globals.HttpClientFactory, BeaconClient.AssetDownloadClient) = (_priorRule, _priorFactory, _priorClient);
            Globals.CLIVersion = _priorVersion;
            base.Dispose();
        }

        /// <summary>The P2P host as the node builds it, without its background work.</summary>
        private static async Task<IWebHost> P2PHost(int port)
        {
            var host = new WebHostBuilder().UseKestrel(o => o.ListenLocalhost(port)).UseStartup<StartupP2P>().ConfigureTestServices(s =>
            {
                foreach (var background in s.Where(d => d.ServiceType == typeof(IHostedService)).ToList()) s.Remove(background);
            }).Build();
            await host.StartAsync();
            return host;
        }

        private static HubConnection To(int port, string hub) => new HubConnectionBuilder().WithUrl($"http://{Here}:{port}{hub}", o =>
        {
            (o.Transports, o.SkipNegotiation) = (HttpTransportType.WebSockets, true);
            foreach (var (name, value) in new[] { ("beaconRef", "a-reference"), ("walver", Globals.CLIVersion), ("uplReq", "y"), ("dwnlReq", "y") }) o.Headers.Add(name, value);
        }).Build();

        [Theory]
        [InlineData(null)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheHubIsServed_WhereABeaconRuns(bool? active)
        {
            Globals.SelfBeacon = active == null ? null : new Beacons { SelfBeacon = true, SelfBeaconActive = active.Value };
            var port = FrostConnectionLimitsTests.FreePortPair();
            using var host = await P2PHost(port);
            await using (var peer = To(port, "/blockchain"))
            {
                await peer.StartAsync();
                Assert.Equal(Globals.LastBlock.Height, await peer.InvokeAsync<long>("SendBlockHeight"));
            }

            await using (var client = To(port, "/beacon"))
            {
                if (active == true)
                {
                    await client.StartAsync();
                    Assert.False(await client.InvokeAsync<bool>("BeaconIsFileReady", "[\"no contract\",\"no file\"]"));
                }
                else Assert.Contains("404", (await Assert.ThrowsAnyAsync<Exception>(() => client.StartAsync())).ToString());
            }
            await host.StopAsync();
        }

        /// <summary>Everything a transfer asks of a beacon, by the client's own methods: announced, uploaded, told ready, asked for, found ready, downloaded, told as downloaded.</summary>
        [Fact]
        public async Task AFileGoesThroughABeacon_FromItsSenderToItsReceiver()
        {
            var (owner, file) = (Signers[0], new byte[70_000]);
            new Random(1).NextBytes(file);
            var uid = Guid.NewGuid().ToString("N") + ":1790500070";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = owner.Address, MinterAddress = owner.Address, ContractData = VbtcTestContracts.PlainNftContractData });
            BeaconReference.SaveBeaconReference(new BeaconReference { Reference = "a-reference", CreateDate = DateTime.UtcNow });
            var signature = SignatureService.CreateSignature(uid, owner.Key, owner.Pub);
            var outbox = Directory.CreateDirectory(Path.Combine(Globals.CustomPath, "outbox")).FullName;
            File.WriteAllBytes(Path.Combine(outbox, "art.bin"), file);

            // The beacon: its hub on the node's port, and its file server.
            Globals.SelfBeacon = new Beacons { SelfBeacon = true, SelfBeaconActive = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2 };
            BeaconStartup.SaveArea = Directory.CreateDirectory(Path.Combine(Globals.CustomPath, "beacon", "assets")).FullName + Path.DirectorySeparatorChar;
            Globals.Port = FrostConnectionLimitsTests.FreePortPair();
            using var hub = await P2PHost(Globals.Port);
            using var files = new WebHostBuilder().UseKestrel(o => o.Listen(System.Net.IPAddress.Loopback, 0)).UseStartup<BeaconStartup>().Build();
            await files.StartAsync();
            var filePort = new Uri(files.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First()).Port;

            // Its client, which otherwise never connects to its own machine.
            Globals.BeaconReference.Reference = "a-reference";
            P2PClient.BeaconHostRule = options => options.StayAtItsHost();
            Globals.HttpClientFactory = Mock.Of<IHttpClientFactory>(f => f.CreateClient(It.IsAny<string>()) == new HttpClient());
            BeaconClient.AssetDownloadClient = new HttpClient();
            var locator = JsonConvert.SerializeObject(new BeaconInfo.BeaconInfoJson { IPAddress = Here, Port = filePort, Name = "b", BeaconUID = "b" }).ToBase64();
            var beacon = Globals.Beacons[Here] = new Beacons { IPAddress = Here, Port = filePort, Name = "b", BeaconUID = "b", BeaconLocator = locator };

            Assert.True(await P2PClient.ConnectBeacon_New($"http://{Here}:{Globals.Port}/beacon", beacon, "y"));
            Assert.True(await P2PClient.BeaconUploadRequest(Globals.Beacon[Here], new List<string> { "art.bin" }, uid, Signers[1].Address, "md5", signature));
            Assert.Single(BeaconData.GetBeaconData()!, d => d.SmartContractUID == uid && d.AssetName == "art.bin" && !d.IsReady);
            Assert.Equal(1, (await BeaconClient.Send_New(Path.Combine(outbox, "art.bin"), Here, filePort, uid)).Status);
            await P2PClient.BeaconFileIsReady(uid, "art.bin", locator);

            // The contract is the receiver's now.
            var state = SmartContractStateTrei.GetSmartContractState(uid)!;
            state.OwnerAddress = Signers[1].Address;
            SmartContractStateTrei.UpdateSmartContract(state);
            var theirs = SignatureService.CreateSignature(uid, Signers[1].Key, Signers[1].Pub);
            Assert.False(await P2PClient.BeaconDownloadRequest(new List<string> { locator }, new List<string> { "art.bin" }, uid, signature)); // no longer the first one's
            Assert.True(await P2PClient.BeaconDownloadRequest(new List<string> { locator }, new List<string> { "art.bin" }, uid, theirs));
            Assert.True(await P2PClient.BeaconFileReadyCheck(uid, "art.bin", locator));
            Assert.Equal(1, (await BeaconClient.Receive_New("art.bin", Here, filePort, uid)).Status);
            Assert.Equal(file, File.ReadAllBytes(NFTAssetFileUtility.NFTAssetPath("art.bin", uid)));
            Assert.True(await P2PClient.BeaconFileIsDownloaded(uid, "art.bin", locator));
            Assert.Null(BeaconData.GetBeaconData()); // done: the beacon keeps no record of it
            await Task.WhenAll(hub.StopAsync(), files.StopAsync());
        }
    }
}
