using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A download request tries at most <see cref="P2PClient.MaxBeaconsPerRequest"/> of the beacon addresses a transfer's
    /// locators name; the rest are left alone. Driven through P2PClient.BeaconDownloadRequest with a contract and a beacon
    /// reference in a database of its own.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftBeaconRequestTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly FakeBeacon _beacon;
        private readonly string _contract = Guid.NewGuid().ToString("N") + ":1790000000";

        public NftBeaconRequestTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"beaconreq_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            BeaconReference.SaveBeaconReference(new BeaconReference { Reference = "test-beacon-reference", CreateDate = DateTime.UtcNow });
            SmartContractStateTrei.GetSCST().Insert(new SmartContractStateTrei { SmartContractUID = _contract, OwnerAddress = "xOwner" });
            _beacon = new FakeBeacon();
            P2PClient.BeaconConnectTimeout = TimeSpan.FromSeconds(0.5);
        }

        public void Dispose()
        {
            _beacon.Dispose();
            for (var i = 1; i <= 8; i++)
                Globals.Beacons.TryRemove($"203.0.113.{i}", out _);
            Globals.Beacons.TryRemove("127.0.0.1", out _);
            DbContext.CloseDB();
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        [Fact]
        public async Task ADownloadRequest_TriesNoMoreThanThreeBeaconAddresses()
        {
            // Eight addresses where nothing answers, each costing the connect limit when tried.
            var locators = Enumerable.Range(1, 8).Select(i => FakeBeacon.LocatorOf($"203.0.113.{i}")).ToList();
            var clock = Stopwatch.StartNew();

            var sent = await P2PClient.BeaconDownloadRequest(locators, new List<string> { "art.png" }, _contract, "sig");

            Assert.False(sent);
            // Three tried at the 0.5 s connect limit each, not eight (which take at least 4 s).
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3.5), $"took {clock.Elapsed}");
        }

        [Fact]
        public async Task ADownloadRequest_NamingItsBeaconFirst_IsSent()
        {
            var locators = new List<string> { FakeBeacon.LocatorOf("127.0.0.1") };
            locators.AddRange(Enumerable.Range(1, 8).Select(i => FakeBeacon.LocatorOf($"203.0.113.{i}")));

            var sent = await P2PClient.BeaconDownloadRequest(locators, new List<string> { "art.png" }, _contract, "sig");

            Assert.True(sent);
            Assert.Equal(1, _beacon.CallsOf("ReceiveDownloadRequest"));
        }
    }
}
