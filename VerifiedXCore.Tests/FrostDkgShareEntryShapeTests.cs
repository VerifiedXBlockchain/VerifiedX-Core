using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator reads a dealer's entry in a share batch, and the share it opens from it, only within the shape a
    /// dealer's shares and a share package can have: the check of whom a batch is for, made before the session's lock,
    /// reads an entry the way the entry is opened under the lock.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgShareEntryShapeTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly SecureString _priorPassword = Globals.EncryptPassword;
        private readonly long _now = TimeUtil.GetTime();
        private readonly Account _me;
        private readonly EllipticCurve.PrivateKey _leader = new("secp256k1");
        private readonly string _leaderPub;
        private readonly string _leaderAddress;

        public FrostDkgShareEntryShapeTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"dkgentryshape_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new SecureString();
            Globals.FrostFFIAvailable = true;
            // A validator, as production runs one: its key is in its wallet.
            _me = AccountData.CreateNewAccount(skipSave: true);
            _me.IsValidating = true;
            AccountData.GetAccounts().Insert(_me);
            Globals.ValidatorAddress = _me.Address;
            _leaderPub = "04" + Convert.ToHexString(_leader.publicKey().toString()).ToLowerInvariant();
            _leaderAddress = AccountData.GetHumanAddress(_leaderPub);
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.ValidatorAddress = _priorValidator;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.IsWalletEncrypted = _priorEncrypted;
            Globals.EncryptPassword = _priorPassword;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private DKGSession NewSession() => new()
        {
            SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc", LeaderAddress = _leaderAddress, StartTimestamp = _now, LastProgressTimestamp = _now,
            ParticipantAddresses = new List<string> { _me.Address, "xV2", "xV3" }, RequiredThreshold = 67, MyParticipantIndex = 1, Round2Secret = "secret",
        };

        private Task<HttpResponseMessage> Post(TestServer server, DKGSession session, JObject shares) =>
            server.CreateClient().PostAsync($"/frost/dkg/shares/{session.SessionId}", new StringContent(JsonConvert.SerializeObject(new
            {
                LeaderAddress = _leaderAddress, Timestamp = _now,
                LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{session.SessionId}.{_leaderAddress}.{_now}", _leader, _leaderPub),
                AllGeneratedShares = shares,
            }), Encoding.UTF8, "application/json"));

        /// <summary>A dealer's map for this validator, widened past the entries a dealer's shares can have.</summary>
        private static string WideEntry(string myId)
        {
            var wide = new JObject { [myId] = FrostShareCrypto.Prefix + "AAAA" };
            for (var i = 0; i <= FrostSessionStorage.MAX_PARTICIPANTS + 16; i++) wide["k" + i] = 0;
            var text = wide.ToString(Formatting.None);
            Assert.True(text.Length <= FrostDkgBlame.MaxDealerEntryLength);
            return text;
        }

        [Fact]
        public async Task AnEntryWiderThanADealersShares_DoesNotAddressTheBatchToThisValidator()
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var session = NewSession();
            var myId = FrostStartup.BuildAddressToIdentifierMap(session.ParticipantAddresses)[_me.Address];
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            try
            {
                // The only entry naming this validator is wider than a dealer's shares can be: it is not read before the lock.
                var response = await Post(server, session, new JObject { ["xV2"] = WideEntry(myId) });
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains("not addressed to this validator", await response.Content.ReadAsStringAsync());
                Assert.False(session.Reported);
            }
            finally { FrostSessionStorage.DKGSessions.TryRemove(session.SessionId, out _); }
        }

        [Fact]
        public async Task AnEntryInADealersShape_StillAddressesTheBatch_AndAWideOneBesideItIsReported()
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var session = NewSession();
            var myId = FrostStartup.BuildAddressToIdentifierMap(session.ParticipantAddresses)[_me.Address];
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            try
            {
                var response = await Post(server, session, new JObject
                {
                    ["xV2"] = WideEntry(myId),
                    ["xV3"] = new JObject { [myId] = FrostShareCrypto.Prefix + "AAAA" }.ToString(Formatting.None),
                });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var accusations = (JObject)JObject.Parse(await response.Content.ReadAsStringAsync())["Accusations"]!;
                Assert.Equal(FrostDkgBlame.AccusationUnopenable, (string?)accusations["xV2"]);
                Assert.Equal(FrostDkgBlame.AccusationUnopenable, (string?)accusations["xV3"]);
            }
            finally { FrostSessionStorage.DKGSessions.TryRemove(session.SessionId, out _); }
        }

        /// <summary>
        /// A validator whose account an older wallet's import stored (its key as a negative number) opens a share sealed to
        /// its public key: it is taken and checked against its commitment, not reported as unopenable.
        /// </summary>
        [Fact]
        public async Task AValidatorOnALegacyStoredKey_OpensAShareSealedToIt()
        {
            LegacyStoredKey.Store(_me.Address);
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var session = NewSession();
            var myId = FrostStartup.BuildAddressToIdentifierMap(session.ParticipantAddresses)[_me.Address];
            var share = new JObject
            {
                ["header"] = new JObject { ["version"] = 0, ["ciphersuite"] = "FROST-secp256k1-SHA256-TR-v1" },
                ["signing_share"] = new string('1', 64),
            };
            var entry = new JObject { [myId] = FrostShareCrypto.Seal(share.ToString(Formatting.None), _me.PublicKey, session.SessionId, myId) };
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            try
            {
                var response = await Post(server, session, new JObject { ["xV2"] = entry.ToString(Formatting.None) });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var accusations = (JObject)JObject.Parse(await response.Content.ReadAsStringAsync())["Accusations"]!;
                Assert.Equal(FrostDkgBlame.AccusationInvalidShare, (string?)accusations["xV2"]);
            }
            finally { FrostSessionStorage.DKGSessions.TryRemove(session.SessionId, out _); }
        }

        [Fact]
        public async Task AnOpenedShareWiderThanAPackage_IsNotTaken()
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var session = NewSession();
            var myId = FrostStartup.BuildAddressToIdentifierMap(session.ParticipantAddresses)[_me.Address];
            var share = new JObject
            {
                ["header"] = new JObject { ["version"] = 0, ["ciphersuite"] = "FROST-secp256k1-SHA256-TR-v1" },
                ["signing_share"] = new string('1', 64),
            };
            var wide = (JObject)share.DeepClone();
            wide["padding"] = new JArray(Enumerable.Repeat(0, FrostSessionStorage.MAX_PARTICIPANTS + 17));
            JObject Entry(JObject package) => new() { [myId] = FrostShareCrypto.Seal(package.ToString(Formatting.None), _me.PublicKey, session.SessionId, myId) };
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            try
            {
                // xV2's share opens and is in a package's shape: it is taken and checked against its commitment (none here).
                // xV3's opens but is wider than a package can be: it is not taken, and its dealer is reported as unopenable.
                var response = await Post(server, session, new JObject
                {
                    ["xV2"] = Entry(share).ToString(Formatting.None),
                    ["xV3"] = Entry(wide).ToString(Formatting.None),
                });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var accusations = (JObject)JObject.Parse(await response.Content.ReadAsStringAsync())["Accusations"]!;
                Assert.Equal(FrostDkgBlame.AccusationInvalidShare, (string?)accusations["xV2"]);
                Assert.Equal(FrostDkgBlame.AccusationUnopenable, (string?)accusations["xV3"]);
            }
            finally { FrostSessionStorage.DKGSessions.TryRemove(session.SessionId, out _); }
        }
    }
}
