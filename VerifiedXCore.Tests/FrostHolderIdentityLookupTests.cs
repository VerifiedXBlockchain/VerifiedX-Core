using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using LiteDB;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Finding the address this node holds a key's share under reads only the records of that key (by the contract id it
    /// is filed under, or by its group key), never every record held, so a signing start or a pubkey request costs the
    /// same however many records the store keeps.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostHolderIdentityLookupTests : IDisposable
    {
        private const string Holder = "xHolderAddressForLookupTests0000001";
        private const string OtherHolder = "xHolderAddressForLookupTests0000002";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly string _priorValidator;

        public FrostHolderIdentityLookupTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"frost_holder_lookup_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            _priorValidator = Globals.ValidatorAddress;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ValidatorAddress = "";
            FrostHolderIdentity.ForgetForTests(onDisk: true);
        }

        public void Dispose()
        {
            FrostHolderIdentity.ForgetForTests(onDisk: true);
            Globals.ValidatorAddress = _priorValidator;
            DbContext.CloseDB();
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Save(string uid, string holder, string groupKey) =>
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
            {
                SmartContractUID = uid, ValidatorAddress = holder, KeyPackage = $"kp|{uid}|{holder}", PubkeyPackage = "pkp|" + uid,
                GroupPublicKey = groupKey, CreatedTimestamp = TimeUtil.GetTime(),
            }));

        /// <summary>A record of another key that cannot be read back as a key record: reading it fails.</summary>
        private static void PutUnreadableRecordOfAnotherKey() =>
            DbContext.DB_vBTC.GetCollection("rsrv_frost_validator_keys").Insert(new BsonDocument
            {
                ["SmartContractUID"] = "another-contract:1",
                ["ValidatorAddress"] = OtherHolder,
                ["KeyPackage"] = "kp|another",
                ["GroupPublicKey"] = "03" + new string('b', 64),
                ["CreatedTimestamp"] = "not a number",
            });

        [Fact]
        public async Task PubkeyRequest_FindsTheHolderAddress_WithoutReadingOtherKeysRecords()
        {
            const string vault = "lookup-vault:1";
            Save(vault, Holder, "02" + new string('a', 64));
            PutUnreadableRecordOfAnotherKey();

            Assert.Equal(Holder, FrostHolderIdentity.For(vault, null));

            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var answer = await server.CreateClient().GetAsync($"/frost/key/pubkey/{vault}");
            var body = await answer.Content.ReadAsStringAsync();
            Assert.True(answer.StatusCode == HttpStatusCode.OK, body);
            Assert.Equal("pkp|" + vault, JObject.Parse(body)["PubkeyPackage"]!.ToString());
        }

        [Fact]
        public void HolderAddress_IsFoundByContractOrGroupKey_AndAmongTheNamedSigners()
        {
            var groupKey = "02" + new string('c', 64);
            Save("ceremony-session-1", Holder, groupKey);            // filed under its ceremony id, found by its group key
            Save("lookup-vault:2", OtherHolder, "02" + new string('d', 64));
            for (var i = 0; i < 20; i++) Save($"unrelated:{i}", Holder, "02" + i.ToString("x").PadLeft(64, 'e'));

            Assert.Equal(Holder, FrostHolderIdentity.For("lookup-vault:3", groupKey));
            Assert.Equal(Holder, FrostHolderIdentity.For("lookup-vault:3", " " + groupKey.ToUpperInvariant() + " "));
            Assert.Equal(OtherHolder, FrostHolderIdentity.For("lookup-vault:2", null));
            Assert.Null(FrostHolderIdentity.For("lookup-vault:3", null));
            Assert.Null(FrostHolderIdentity.For("LOOKUP-VAULT:2", null));                    // the contract id matches exactly

            // A group key kept with spaces around it, in other case, matches as before.
            var paddedKey = "02" + new string('f', 64);
            Save("ceremony-session-padded", Holder, "  " + paddedKey.ToUpperInvariant() + " ");
            Assert.Equal(Holder, FrostHolderIdentity.For("lookup-vault:4", paddedKey));
            var plan = DbContext.DB_vBTC.GetCollection("rsrv_frost_validator_keys").Query()
                .Where("TRIM($.GroupPublicKey) = @0", new BsonValue(paddedKey)).GetPlan();
            Assert.True(plan["index"]["name"].AsString == "GroupKeyTrimmed", plan.ToString());       // found through its index

            // Two addresses of this node hold shares of the key: the leader's named signers pick one.
            Save("lookup-vault:2", Holder, "02" + new string('d', 64));
            Assert.Null(FrostHolderIdentity.For("lookup-vault:2", null));
            Assert.Equal(Holder, FrostHolderIdentity.For("lookup-vault:2", null, new List<string> { Holder }));

            // A validator that holds the share there answers as itself.
            Globals.ValidatorAddress = OtherHolder;
            Assert.Equal(OtherHolder, FrostHolderIdentity.For("lookup-vault:2", null));
        }
    }
}
