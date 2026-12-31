using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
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
    /// <summary>What one call of a beacon's client may name, and what the beacon reads for it.</summary>
    public partial class BeaconHubTests
    {
        private static readonly string Checksum = new('a', 32);

        /// <summary>The files of the largest contract whose checksums fit in its mint: more files than any real one can have.</summary>
        private static List<string> TheMostFilesOfAContract()
        {
            var files = new List<string>();
            for (var (i, length) = (0, 0); ; i++)
            {
                var name = "";
                for (var n = i; ; n = n / 36 - 1) { name = "0123456789abcdefghijklmnopqrstuvwxyz"[n % 36] + name; if (n < 36) break; }
                length += name.Length + "::<>".Length + Checksum.Length;
                if (length > LedgerIntegrityRules.DefaultMaxTxSizeBytes) return files;
                files.Add(name);
            }
        }

        private async Task<(IWebHost Host, int Port, string Uid, (string Address, VerifiedXCore.EllipticCurve.PrivateKey Key, string Pub) Owner, string Signature)> ABeaconAndAContract(long n)
        {
            var uid = Guid.NewGuid().ToString("N") + ":" + n;
            var owner = (Signers[0].Address, Signers[0].Key, Signers[0].Pub);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = owner.Address, MinterAddress = owner.Address, NextOwner = Signers[1].Address, ContractData = VbtcTestContracts.PlainNftContractData });
            Globals.SelfBeacon = new Beacons { SelfBeacon = true, SelfBeaconActive = true, FileCachePeriodDays = 2 };
            var port = FrostConnectionLimitsTests.FreePortPair();
            return (await P2PHost(port), port, uid, owner, SignatureService.CreateSignature(uid, owner.Key, owner.Pub));
        }

        /// <summary>The most files a contract can have are announced in one call and asked for in one call, with its whole list of checksums.</summary>
        [Fact]
        public async Task TheLargestContractsFiles_AreAnnouncedInOneCall_AndAskedForInOne()
        {
            var files = TheMostFilesOfAContract();
            Assert.InRange(files.Count, 700, BeaconData.MostNamesInACall);
            var checksums = string.Join("<>", files.Select(f => f + "::" + Checksum));
            Assert.InRange(checksums.Length, 1, LedgerIntegrityRules.DefaultMaxTxSizeBytes);
            var (host, port, uid, owner, signature) = await ABeaconAndAContract(1790500080);
            BeaconReference.SaveBeaconReference(new BeaconReference { Reference = "a-reference", CreateDate = DateTime.UtcNow });
            Globals.BeaconReference.Reference = "a-reference";
            P2PClient.BeaconHostRule = options => options.StayAtItsHost();
            Globals.Port = port;
            var locator = Newtonsoft.Json.JsonConvert.SerializeObject(new BeaconInfo.BeaconInfoJson { IPAddress = Here, Port = port, Name = "b", BeaconUID = "b" }).ToBase64();
            var beacon = Globals.Beacons[Here] = new Beacons { IPAddress = Here, Port = port, Name = "b", BeaconUID = "b", BeaconLocator = locator };
            Assert.True(await P2PClient.ConnectBeacon_New($"http://{Here}:{port}/beacon", beacon, "y"));
            // The wallet's own calls.
            Assert.True(await P2PClient.BeaconUploadRequest(Globals.Beacon[Here], files, uid, Signers[1].Address, checksums, signature));
            var rows = BeaconData.GetBeaconData()!;
            Assert.Equal(files.OrderBy(f => f, StringComparer.Ordinal), rows.Select(r => r.AssetName).OrderBy(f => f, StringComparer.Ordinal));
            Assert.All(rows, r => Assert.Equal((uid, owner.Address, Signers[1].Address, "a-reference", false), (r.SmartContractUID, r.CurrentAssetOwnerAddress, r.NextAssetOwnerAddress, r.Reference, r.IsReady)));
            Assert.All(rows, r => Assert.Null(r.MD5List)); // the receiver has them from the chain

            // The receiver's wallet asks for them all, once the sender's has left.
            Assert.True(Globals.Beacon.TryRemove(Here, out var senders));
            await senders!.Connection!.DisposeAsync();
            BeaconReference.GetBeaconReference()!.DeleteAll();
            BeaconReference.SaveBeaconReference(new BeaconReference { Reference = "another-reference", CreateDate = DateTime.UtcNow });
            Globals.BeaconReference.Reference = "another-reference";
            Assert.True(await P2PClient.BeaconDownloadRequest(new List<string> { locator }, files, uid, signature));
            Assert.All(BeaconData.GetBeaconData()!, r => Assert.Equal((Here, "another-reference"), (r.DownloadIPAddress, r.NextOwnerReference)));
            await host.StopAsync();
            host.Dispose();
        }

        /// <summary>A call that names more files than any contract has, or carries a longer text than a row keeps, is refused before anything is read or kept for it.</summary>
        [Fact]
        public async Task ACallOfTooManyNames_OrTooLongATextToKeep_IsRefusedBeforeAnythingIsRead()
        {
            var (host, port, uid, owner, signature) = await ABeaconAndAContract(1790500081);
            await using var client = To(port, "/beacon");
            await client.StartAsync();
            BeaconData.BeaconSendData Upload(Action<BeaconData.BeaconSendData>? change = null)
            {
                var call = new BeaconData.BeaconSendData { SmartContractUID = uid, CurrentOwnerAddress = owner.Address, NextAssetOwnerAddress = Signers[1].Address, Assets = new() { "a.png" }, Signature = signature, Reference = "a-reference", MD5List = "a.png::" + Checksum };
                change?.Invoke(call);
                return call;
            }
            var (names, wide) = (Enumerable.Range(0, BeaconData.MostNamesInACall + 1).Select(i => "n" + i).ToList(), new string('w', BeaconData.LongestText + 1));
            using (var judged = new RefusedTransactionPlacesTests.Judgements(owner.Address))
            {
                foreach (var change in new Action<BeaconData.BeaconSendData>[]
                {
                    c => c.Assets = names, c => c.Assets = new() { "a.png", wide }, c => c.Assets = null!, c => c.NextAssetOwnerAddress = wide, c => c.Reference = wide,
                    c => c.SmartContractUID = uid + new string('​', BeaconData.LongestText), c => c.MD5List = new string('m', BeaconData.LongestChecksums + 1),
                })
                    Assert.False(await client.InvokeAsync<bool>("ReceiveUploadRequest", Upload(change)));
                foreach (var ask in new[] { names, new List<string> { wide }, null })
                    Assert.False(await client.InvokeAsync<bool>("ReceiveDownloadRequest", new BeaconData.BeaconDownloadData { SmartContractUID = uid, Assets = ask!, Signature = signature, Reference = "a-reference" }));
                Assert.False(await client.InvokeAsync<bool>("ReceiveDownloadRequest", new BeaconData.BeaconDownloadData { SmartContractUID = uid, Assets = new() { "a.png" }, Signature = signature, Reference = wide }));
                Assert.Equal(0, judged.Begun); // no signature was looked at
            }
            Assert.Null(BeaconData.GetBeaconData());
            Assert.True(await client.InvokeAsync<bool>("ReceiveUploadRequest", Upload(c => c.Assets = names.Take(BeaconData.MostNamesInACall).ToList())));
            Assert.Equal(BeaconData.MostNamesInACall, BeaconData.GetBeacon()!.Count());
            await host.StopAsync();
            host.Dispose();
        }

        /// <summary>A contract has a limited number of files open here, whoever announced them; another contract's are not touched by it.</summary>
        [Fact]
        public async Task AContractsOpenFiles_AreLimited_AndAnotherContractsAreNot()
        {
            var (host, port, uid, owner, signature) = await ABeaconAndAContract(1790500082);
            BeaconData.GetBeacon()!.InsertBulk(Enumerable.Range(0, BeaconData.MostRowsOfAContract - 1).Select(i => new BeaconData { SmartContractUID = uid, AssetName = "x" + i, IPAdress = "198.51.100.7", NextAssetOwnerAddress = Signers[1].Address, AssetExpireDate = TimeUtil.GetTime(600) }));
            await using var client = To(port, "/beacon");
            await client.StartAsync();
            Task<bool> Announce(params string[] files) => client.InvokeAsync<bool>("ReceiveUploadRequest",
                new BeaconData.BeaconSendData { SmartContractUID = uid, CurrentOwnerAddress = owner.Address, NextAssetOwnerAddress = Signers[1].Address, Assets = files.ToList(), Signature = signature, Reference = "a-reference", MD5List = "m" });
            Assert.False(await Announce("one", "two"));
            Assert.True(await Announce("one"));
            Assert.False(await Announce("two"));
            Assert.Equal(BeaconData.MostRowsOfAContract, BeaconData.GetBeacon()!.Count());

            var other = Guid.NewGuid().ToString("N") + ":1790500083";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = other, OwnerAddress = owner.Address, MinterAddress = owner.Address, ContractData = VbtcTestContracts.PlainNftContractData });
            (uid, signature) = (other, SignatureService.CreateSignature(other, owner.Key, owner.Pub));
            Assert.True(await Announce("one", "two"));
            await host.StopAsync();
            host.Dispose();
        }

        /// <summary>The limit holds where several addresses announce files of one contract at the same moment: of eight calls of which one has room, one is taken.</summary>
        [Fact]
        public async Task FilesAnnouncedAtTheSameMoment_KeepToTheContractsLimit()
        {
            var (host, _, uid, owner, signature) = await ABeaconAndAContract(1790500084);
            const int each = BeaconData.MostNamesInACall;
            BeaconData.GetBeacon()!.InsertBulk(Enumerable.Range(0, BeaconData.MostRowsOfAContract - each).Select(i => new BeaconData { SmartContractUID = uid, AssetName = "x" + i, IPAdress = "198.51.100.7", NextAssetOwnerAddress = "z" }));
            using var together = new System.Threading.Barrier(8);
            var calls = Enumerable.Range(1, 8).Select(k => Task.Factory.StartNew(() =>
            {
                var hub = new P2PBeaconServer { Context = new NEW03_PrivateBeaconTests.FakeContext("198.51.100." + (10 + k)) };
                var call = new BeaconData.BeaconSendData { SmartContractUID = uid, CurrentOwnerAddress = owner.Address, NextAssetOwnerAddress = Signers[1].Address, Assets = Enumerable.Range(0, each).Select(i => $"n{k}-{i}").ToList(), Signature = signature, Reference = "a-reference" };
                together.SignalAndWait();
                return hub.ReceiveUploadRequest(call).GetAwaiter().GetResult();
            }, TaskCreationOptions.LongRunning)).ToArray();
            Assert.Single(await Task.WhenAll(calls), taken => taken);
            Assert.Equal(BeaconData.MostRowsOfAContract, BeaconData.GetBeacon()!.Count());
            await host.StopAsync();
            host.Dispose();
        }

        /// <summary>What was announced already: the same file for the same receiver is refused, and what came before it in the call is kept; a name twice in a call, or for another receiver, adds no second row.</summary>
        [Fact]
        public async Task AFileAnnouncedAgain_AddsNoSecondRow()
        {
            var (host, port, uid, owner, signature) = await ABeaconAndAContract(1790500084);
            await using var client = To(port, "/beacon");
            await client.StartAsync();
            Task<bool> Announce(string receiver, params string[] files) => client.InvokeAsync<bool>("ReceiveUploadRequest",
                new BeaconData.BeaconSendData { SmartContractUID = uid, CurrentOwnerAddress = owner.Address, NextAssetOwnerAddress = receiver, Assets = files.ToList(), Signature = signature, Reference = "a-reference", MD5List = "m" });
            string Rows() => string.Join(",", BeaconData.GetBeacon()!.FindAll().Select(r => r.AssetName + ">" + Signers.FindIndex(s => s.Address == r.NextAssetOwnerAddress)).OrderBy(x => x, StringComparer.Ordinal));
            Assert.True(await Announce(Signers[1].Address, "a", "b", "b"));
            Assert.Equal("a>1,b>1", Rows());
            Assert.False(await Announce(Signers[1].Address, "c", "a", "d"));
            Assert.Equal("a>1,b>1,c>1", Rows());
            Assert.True(await Announce(Signers[2].Address, "a", "e"));
            Assert.Equal("a>1,b>1,c>1,e>2", Rows());
            Assert.False(await client.InvokeAsync<bool>("ReceiveDownloadRequest", new BeaconData.BeaconDownloadData { SmartContractUID = uid, Assets = new() { "a", "nothing", "b" }, Signature = signature, Reference = "r2" }));
            Assert.Equal("a", Assert.Single(BeaconData.GetBeaconData()!, r => r.NextOwnerReference == "r2").AssetName);
            Assert.True(await client.InvokeAsync<bool>("ReceiveDownloadRequest", new BeaconData.BeaconDownloadData { SmartContractUID = uid, Assets = new() { "a", "b", "a" }, Signature = signature, Reference = "r2" }));

            // One downloaded: its row alone goes.
            Assert.True(await client.InvokeAsync<bool>("BeaconDataIsReady", $"[\"{uid}\",\"a\"]"));
            Assert.True(await client.InvokeAsync<bool>("BeaconIsFileReady", $"[\"{uid}\",\"a\"]"));
            await client.InvokeAsync<bool>("BeaconFileIsDownloaded", $"[\"{uid}\",\"a\"]");
            Assert.Equal("b>1,c>1,e>2", Rows());
            await host.StopAsync();
            host.Dispose();
        }

        /// <summary>Rows written with a list of checksums lose it when the store is opened, and nothing else of them.</summary>
        [Fact]
        public void AnOlderStoresRows_KeepAllButTheirChecksums()
        {
            string Rows() => string.Join(",", BeaconData.GetBeacon()!.FindAll().OrderBy(r => r.Id).Select(r => $"{r.Id} {r.SmartContractUID} {r.AssetName} {r.IPAdress} {r.Reference} {r.AssetExpireDate} {r.IsReady}"));
            DbContext.DB_Beacon.GetCollection<BeaconData>(DbContext.RSRV_BEACON_DATA).InsertBulk(Enumerable.Range(0, 300).Select(i => new BeaconData
            {
                SmartContractUID = "c" + i % 3, AssetName = "f" + i, IPAdress = "a" + i % 5, Reference = "r" + i, AssetExpireDate = 1_000 + i, IsReady = i % 2 == 0,
                MD5List = i % 4 == 0 ? null! : new string('m', 30_000),
            }));
            var before = Rows();
            BeaconData.OpenedAnew();
            Assert.Equal(before, Rows());
            Assert.All(BeaconData.GetBeaconData()!, r => Assert.Null(r.MD5List));
            Assert.Equal(300, BeaconData.GetBeaconData()!.Count);
        }

        /// <summary>A file announced from several addresses is asked for at the first of them, however many there are.</summary>
        [Fact]
        public async Task AFileOfSeveralAddresses_IsAskedForAtTheFirst()
        {
            var (host, port, uid, owner, signature) = await ABeaconAndAContract(1790500085);
            BeaconData.GetBeacon()!.InsertBulkSafe(Enumerable.Range(0, 50).Select(i => new BeaconData
            {
                SmartContractUID = uid, AssetName = "a", IPAdress = "10.0.0." + i, Reference = "r" + i, CurrentAssetOwnerAddress = owner.Address, NextAssetOwnerAddress = Signers[1].Address,
                AssetExpireDate = TimeUtil.GetTimeForBeaconRelease(), AssetReceiveDate = TimeUtil.GetTime(),
            }).ToList());
            await using var client = To(port, "/beacon");
            await client.StartAsync();
            Assert.True(await client.InvokeAsync<bool>("ReceiveDownloadRequest", new BeaconData.BeaconDownloadData { SmartContractUID = uid, Assets = new() { "a" }, Signature = signature, Reference = "r2" }));
            Assert.Equal("10.0.0.0", Assert.Single(BeaconData.GetBeaconData()!, r => r.NextOwnerReference == "r2").IPAdress);
            await host.StopAsync();
            host.Dispose();
        }

        /// <summary>The file server reads the rows of the contract a file is sent for, not every contract's: here another's row cannot be read at all.</summary>
        [Fact]
        public async Task AFileIsTaken_ByTheRowsOfItsOwnContract()
        {
            BeaconStartup.SaveArea = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(Globals.CustomPath, "beacon", "assets")).FullName + System.IO.Path.DirectorySeparatorChar;
            using var files = new WebHostBuilder().UseKestrel(o => o.Listen(System.Net.IPAddress.Loopback, 0)).UseStartup<BeaconStartup>().Build();
            await files.StartAsync();
            var at = files.ServerFeatures.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First();
            foreach (var (uid, name) in new[] { ("aa:1", "f.bin"), ("aa:2", "g.bin") })
                BeaconData.GetBeacon()!.InsertSafe(new BeaconData { SmartContractUID = uid, AssetName = name, IPAdress = Here, AssetExpireDate = TimeUtil.GetTimeForBeaconRelease() });
            DbContext.DB_Beacon.GetCollection(DbContext.RSRV_BEACON_DATA).Insert(new LiteDB.BsonDocument { ["SmartContractUID"] = "bb:1", ["IPAdress"] = Here, ["AssetExpireDate"] = "no number" });

            using var http = new System.Net.Http.HttpClient();
            async Task<System.Net.HttpStatusCode> Send(string uid, string name)
            {
                using var form = new System.Net.Http.MultipartFormDataContent { { new System.Net.Http.ByteArrayContent(new byte[] { 1, 2, 3 }), "file", name } };
                using var answer = await http.PostAsync($"{at}/upload/{uid}", form);
                return answer.StatusCode;
            }
            Assert.Equal(System.Net.HttpStatusCode.OK, await Send("aa:1", "f.bin"));
            Assert.Equal(3, new System.IO.FileInfo(System.IO.Directory.GetFiles(BeaconStartup.SaveArea, "f.bin", System.IO.SearchOption.AllDirectories).Single()).Length);
            // Announced for another contract, in other letters, or by nobody.
            foreach (var (uid, name) in new[] { ("aa:1", "g.bin"), ("AA:2", "g.bin"), ("cc:1", "f.bin") })
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, await Send(uid, name));
            // Rows that cannot be read are not a file that was taken.
            Assert.Equal(System.Net.HttpStatusCode.InternalServerError, await Send("bb:1", "f.bin"));
            Assert.Single(System.IO.Directory.GetFiles(BeaconStartup.SaveArea, "*", System.IO.SearchOption.AllDirectories));
            await files.StopAsync();
        }

        /// <summary>What a beacon's calls look up, they find by index, also in a store that was filled before it had one: other contracts' files cost them nothing.</summary>
        [Fact]
        public void ABeaconsRows_AreFoundByIndex()
        {
            var rows = BeaconData.GetBeacon()!;
            string Plan(System.Linq.Expressions.Expression<Func<BeaconData, bool>> asked) => (string)rows.Query().Where(asked).GetPlan()["index"]["name"];
            Assert.Equal("SmartContractUID", Plan(x => x.SmartContractUID == "a"));
            Assert.Equal("SmartContractUID", Plan(x => x.SmartContractUID == "a" && x.AssetName == "b" && x.IPAdress == "c" && x.IsReady == false));
            Assert.Equal("Reference", Plan(x => x.Reference == "a" && x.AssetExpireDate > 5));
            Assert.Equal("NextOwnerReference", Plan(x => x.NextOwnerReference == "a" && x.AssetExpireDate > 5));
        }
    }
}
