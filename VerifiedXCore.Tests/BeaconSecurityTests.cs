using System;
using System.IO;
using System.Threading.Tasks;
using VerifiedXCore.Beacon;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>What a beacon takes off its disk is a file in a contract's folder there, whatever the name it is given.</summary>
    [Collection("DbContextSequential")]
    public class BeaconSecurityTests : IDisposable
    {
        private readonly (string?, string) _prior = (Globals.CustomPath, BeaconStartup.SaveArea);
        private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"beaconsecurity_{Guid.NewGuid():N}")).FullName + Path.DirectorySeparatorChar;
        private readonly string _file, _outside, _flat;

        public BeaconSecurityTests()
        {
            Globals.CustomPath = _root;
            DbContext.Initialize();
            BeaconStartup.SaveArea = Path.Combine(_root, "beacon") + Path.DirectorySeparatorChar;
            _file = Path.Combine(Directory.CreateDirectory(Path.Combine(BeaconStartup.SaveArea, "aa1")).FullName, "art.txt");
            (_outside, _flat) = (Path.Combine(_root, "outside.txt"), Path.Combine(BeaconStartup.SaveArea, "flat.txt"));
            foreach (var path in new[] { _file, _outside, _flat }) File.WriteAllText(path, "content");
        }

        public void Dispose()
        {
            DbContext.CloseDB();
            (Globals.CustomPath, BeaconStartup.SaveArea) = _prior;
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } // a file still held by the OS is left for the temp cleaner
        }

        [Fact]
        public async Task A_contracts_file_is_deleted()
        {
            await BeaconFiles.DoneWithAsync("aa:1", "art.txt");
            Assert.False(File.Exists(_file));
        }

        [Theory]
        [InlineData("../../outside.txt")]
        [InlineData("../flat.txt")]
        [InlineData("..\\..\\outside.txt")]
        [InlineData("/etc/shadow")]
        [InlineData("C:\\Windows\\System32\\config\\SAM")]
        [InlineData("~/../../outside.txt")]
        [InlineData("..")]
        [InlineData("   ")]
        [InlineData("")]
        [InlineData(null)]
        public async Task A_name_that_leads_elsewhere_deletes_nothing(string? name)
        {
            await BeaconFiles.DoneWithAsync("aa:1", name!);
            await BeaconFiles.DoneWithAsync("aa:1", _outside); // by its full path
            await BeaconFiles.DoneWithAsync("..", "outside.txt");
            Assert.All(new[] { _file, _outside, _flat }, path => Assert.True(File.Exists(path), path));
        }
    }
}
