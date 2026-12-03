using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An NFT's property keys are its minter's choice. Whatever they are, the wallet's row for the NFT is stored and
    /// read back with the same properties, and typed reads of the wallet's NFT rows keep working. Driven through the
    /// wallet's own store (SmartContractMain.SmartContractData) on a database that is closed and opened again.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NftPropertyKeyStorageTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public NftPropertyKeyStorageTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"nftprops_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Reopen()
        {
            DbContext.CloseDB();
            DbContext.Initialize();
        }

        private static SmartContractMain Nft(string uid, Dictionary<string, string> properties) => new()
        {
            SmartContractUID = uid, Name = "nft " + uid, Description = "d", MinterAddress = "xMinter", MinterName = "m",
            Properties = properties,
        };

        [Fact]
        public void NftWhosePropertiesNameAType_IsStoredAndReadBack_AndTheOtherRowsStillRead()
        {
            var awkward = new Dictionary<string, string>
            {
                ["_type"] = "System.Text.StringBuilder",
                ["__type"] = "two",
                ["___type"] = "three",
                ["color"] = "red",
                ["type"] = "plain",
                ["_id"] = "an id",
                ["$type"] = "dollar",
                ["_types"] = "plural",
                ["_keysPrefixed"] = "a key named as the marker",
                ["=color"] = "a key that starts as the prefix",
            };
            SmartContractMain.SmartContractData.SaveSmartContract(Nft("ordinary:1", new Dictionary<string, string> { ["color"] = "blue" }), null);
            SmartContractMain.SmartContractData.SaveSmartContract(Nft("awkward:1", awkward), null);
            Reopen();

            var all = SmartContractMain.SmartContractData.GetSmartContractList()!;
            Assert.Equal(2, all.Count);
            Assert.Equal(awkward, SmartContractMain.SmartContractData.GetSmartContract("awkward:1")!.Properties);
            Assert.Equal("blue", SmartContractMain.SmartContractData.GetSmartContract("ordinary:1")!.Properties!["color"]);

            // And through an update of the row.
            var row = SmartContractMain.SmartContractData.GetSmartContract("awkward:1")!;
            row.IsPublished = true;
            SmartContractMain.SmartContractData.UpdateSmartContract(row);
            Reopen();
            Assert.Equal(awkward, SmartContractMain.SmartContractData.GetSmartContract("awkward:1")!.Properties);
        }

        [Fact]
        public void EvolvingStatesWhosePropertiesNameAType_AreStoredAndReadBack()
        {
            var nft = Nft("evolving:1", new Dictionary<string, string> { ["color"] = "red" });
            nft.Features = new List<SmartContractFeatures>
            {
                new SmartContractFeatures
                {
                    FeatureName = FeatureName.Evolving,
                    FeatureFeatures = new List<EvolvingFeature>
                    {
                        new EvolvingFeature { EvolutionState = 1, Name = "first", Properties = new Dictionary<string, string> { ["_type"] = "System.Text.StringBuilder", ["k"] = "v" } },
                    },
                },
            };
            SmartContractMain.SmartContractData.SaveSmartContract(nft, null);
            Reopen();

            var back = Assert.Single(SmartContractMain.SmartContractData.GetSmartContractList()!);
            var states = ((System.Collections.IEnumerable)back.Features![0].FeatureFeatures).Cast<object>().ToList();
            var state = Assert.IsType<EvolvingFeature>(Assert.Single(states));
            Assert.Equal("System.Text.StringBuilder", state.Properties!["_type"]);
            Assert.Equal("v", state.Properties!["k"]);
        }

        [Fact]
        public void RowWrittenWithATypeKeyBefore_IsReadableAgain()
        {
            // As such a row is on disk: the map's document carries a field named "_type".
            var raw = DbContext.DB_Assets.GetCollection(DbContext.RSRV_ASSETS);
            raw.Insert(new BsonDocument
            {
                ["_id"] = 1L, ["SmartContractUID"] = "old:1", ["Name"] = "old", ["Description"] = "d", ["MinterAddress"] = "xMinter", ["MinterName"] = "m",
                ["Properties"] = new BsonDocument
                {
                    ["_type"] = "System.Text.StringBuilder", ["__type"] = "two underscores", ["=color"] = "starts as the prefix",
                    ["_keysPrefixed"] = "true", ["color"] = "red",
                },
            });
            Reopen();

            // Every key the row has is read as that key: nothing in it marks it as one written with prefixed keys.
            var row = Assert.Single(SmartContractMain.SmartContractData.GetSmartContractList()!);
            Assert.Equal(new Dictionary<string, string>
            {
                ["_type"] = "System.Text.StringBuilder", ["__type"] = "two underscores", ["=color"] = "starts as the prefix",
                ["_keysPrefixed"] = "true", ["color"] = "red",
            }, row.Properties);

            // And it stays whole through an update of the row.
            row.IsPublished = true;
            SmartContractMain.SmartContractData.UpdateSmartContract(row);
            Reopen();
            Assert.Equal(5, SmartContractMain.SmartContractData.GetSmartContract("old:1")!.Properties!.Count);
            Assert.Equal("two underscores", SmartContractMain.SmartContractData.GetSmartContract("old:1")!.Properties!["__type"]);
        }

        [Fact]
        public void MapWithATypeKey_IsStoredWithNoFieldOfThatName()
        {
            SmartContractMain.SmartContractData.SaveSmartContract(Nft("marked:1", new Dictionary<string, string> { ["_type"] = "x", ["color"] = "red" }), null);

            var stored = DbContext.DB_Assets.GetCollection(DbContext.RSRV_ASSETS).FindAll().Single()["Properties"].AsDocument;

            Assert.DoesNotContain("_type", stored.Keys);
            Assert.True(stored["_keysPrefixed"].IsBoolean && stored["_keysPrefixed"].AsBoolean);
            Assert.Equal(new[] { "=_type", "=color", "_keysPrefixed" }, stored.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
        }

        [Fact]
        public void OrdinaryMap_IsStoredWithTheFieldsItAlwaysHad()
        {
            SmartContractMain.SmartContractData.SaveSmartContract(Nft("plain:1", new Dictionary<string, string> { ["color"] = "red", ["size"] = "L", ["note"] = null! }), null);

            var stored = DbContext.DB_Assets.GetCollection(DbContext.RSRV_ASSETS).FindAll().Single()["Properties"].AsDocument;

            Assert.Equal(new[] { "color", "size", "note" }, stored.Keys.ToArray());
            Assert.Equal("red", stored["color"].AsString);
            Assert.True(stored["note"].IsNull);
        }
    }
}
