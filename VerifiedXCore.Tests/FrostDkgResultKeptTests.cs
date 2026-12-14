using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security;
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
    /// GET /frost/dkg/result/{sessionId} for a finished session: the answer carries this validator's attestation and, for
    /// a creation, its possession proof, both signed with its keys. Nothing in it changes once the session has finished,
    /// so it is made once and given again. It is made again when the attestation has to name the key package's hash, and
    /// an answer without the attestation is never the one kept. Requests go through the node's real route.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgResultKeptTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly SecureString _priorPassword = Globals.EncryptPassword;
        private readonly long _priorPathAudit = Globals.PathAuditRulesHeight;
        private readonly Block? _priorLastBlock = Globals.LastBlock;
        private readonly long _now = TimeUtil.GetTime();
        private readonly Account _me;
        private readonly string _groupKey;
        private readonly string _address;
        private readonly List<string> _sessions = new();
        private const string Owner = "xOwnerOfTheVault0000000000000000";

        public FrostDkgResultKeptTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"dkgresultkept_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new SecureString();
            Globals.FrostFFIAvailable = true;
            Globals.LastBlock = new Block { Height = 10, Hash = "h10-" + Guid.NewGuid().ToString("N") };
            Globals.PathAuditRulesHeight = 999_999_999_999; // a creation's attestation does not name the key package yet
            _me = AccountData.CreateNewAccount(skipSave: true);
            _me.IsValidating = true;
            AccountData.GetAccounts().Insert(_me);
            Globals.ValidatorAddress = _me.Address;
            _groupKey = Convert.ToHexString(new NBitcoin.Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
            _address = FrostDkgAttestation.DeriveTaprootAddress(_groupKey, FrostDkgAttestation.ConsensusNetwork)!;
        }

        public void Dispose()
        {
            foreach (var id in _sessions) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock!;
            Globals.PathAuditRulesHeight = _priorPathAudit;
            Globals.ValidatorAddress = _priorValidator;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.IsWalletEncrypted = _priorEncrypted;
            Globals.EncryptPassword = _priorPassword;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private List<string> Participants => new() { _me.Address, "xV2", "xV3" };

        /// <summary>A creation's session this validator has finished, as the ceremony leaves it.</summary>
        private DKGSession Finished(bool keyStored = true)
        {
            var session = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = "vault-" + Guid.NewGuid().ToString("N"), LeaderAddress = Owner,
                StartTimestamp = _now, LastProgressTimestamp = _now, ParticipantAddresses = Participants, RequiredThreshold = 67, MyParticipantIndex = 1,
                GroupPublicKey = _groupKey, TaprootAddress = _address, DKGProof = "proof", FinalKeyPackage = "{}", FinalPubkeyPackage = "{\"package\":1}",
                // The native library's Round 1 secret: its first coefficient is this validator's constant term.
                Round1SecretPackage = new JObject { ["coefficients"] = new JArray(Convert.ToHexString(new NBitcoin.Key().ToBytes()).ToLowerInvariant()) }.ToString(Formatting.None),
                IsCompleted = true,
            };
            if (keyStored) StoreKey(session);
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            _sessions.Add(session.SessionId);
            return session;
        }

        private void StoreKey(DKGSession session) => Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
        {
            SmartContractUID = session.SmartContractUID, ValidatorAddress = _me.Address, KeyPackage = "{}", PubkeyPackage = session.FinalPubkeyPackage, GroupPublicKey = _groupKey,
            ParticipantOrderJson = JsonConvert.SerializeObject(FrostDkgAttestation.Canonical(Participants)), CreatedTimestamp = _now,
        }));

        private static async Task<(HttpStatusCode Status, string Body)> Ask(TestServer server, DKGSession session)
        {
            var answer = await server.CreateClient().GetAsync($"/frost/dkg/result/{session.SessionId}");
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        private bool AttestationHolds(DKGSession session, JObject answer, string? keyPackageHash = null) =>
            FrostDkgAttestation.Verify(answer["Attestation"]?.ToObject<FrostDkgAttestation.Attestation>(), session.SmartContractUID, _groupKey, _address, Owner,
                FrostDkgAttestation.CeremonyThreshold(3, session.RequiredThreshold, null), Participants, null, keyPackageHash);

        [Fact]
        public async Task A_finished_sessions_result_is_made_once_and_given_again()
        {
            var session = Finished();
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());

            var first = await Ask(server, session);
            Assert.Equal(HttpStatusCode.OK, first.Status);
            var answer = JObject.Parse(first.Body);
            Assert.True(AttestationHolds(session, answer));
            Assert.False(string.IsNullOrEmpty((string?)answer["Possession"]?["PossessionSignature"]));
            Assert.Equal(_groupKey, (string?)answer["GroupPublicKey"]);

            // Asked again, by the route and by any number of callers: the answer already made, not one signed anew.
            var again = await Ask(server, session);
            Assert.Equal(HttpStatusCode.OK, again.Status);
            Assert.Equal(first.Body, again.Body);
            await session.Gate.WaitAsync();
            try
            {
                var one = FrostStartup.DkgResultAnswer(session, session.SessionId);
                var other = FrostStartup.DkgResultAnswer(session, session.SessionId);
                Assert.Equal(first.Body, one.Answer);
                Assert.Same(one.Answer, other.Answer);
            }
            finally { session.Gate.Release(); }
        }

        [Fact]
        public async Task The_result_is_made_again_when_the_attestation_has_to_name_the_key_package()
        {
            var session = Finished();
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());

            var before = JObject.Parse((await Ask(server, session)).Body);
            Assert.True(string.IsNullOrEmpty((string?)before["PublicKeyPackageHash"]));
            Assert.True(AttestationHolds(session, before));

            // The next block is one whose rules ask for the key package's hash: the answer kept does not name it.
            Globals.PathAuditRulesHeight = Globals.LastBlock.Height + 1;
            var after = JObject.Parse((await Ask(server, session)).Body);
            var hash = (string?)after["PublicKeyPackageHash"];
            Assert.Equal(FrostDkgAttestation.KeyPackageHash(session.FinalPubkeyPackage), hash);
            Assert.False(string.IsNullOrEmpty(hash));
            Assert.True(AttestationHolds(session, after, hash));
            Assert.False(AttestationHolds(session, after));
        }

        [Fact]
        public async Task An_answer_without_the_attestation_is_not_the_one_kept()
        {
            // Finished, with the key not in the store: this validator attests nothing yet.
            var session = Finished(keyStored: false);
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());

            var without = await Ask(server, session);
            Assert.Equal(HttpStatusCode.OK, without.Status);
            Assert.Equal(JTokenType.Null, JObject.Parse(without.Body)["Attestation"]!.Type);

            // Once the key is stored the next answer carries the attestation.
            StoreKey(session);
            var with = JObject.Parse((await Ask(server, session)).Body);
            Assert.True(AttestationHolds(session, with));
        }

        [Fact]
        public async Task A_session_that_reports_a_share_after_its_result_was_given_attests_nothing_more()
        {
            var session = Finished();
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            Assert.Equal(HttpStatusCode.OK, (await Ask(server, session)).Status);

            session.Reported = true;
            var after = await Ask(server, session);
            Assert.Equal(HttpStatusCode.Conflict, after.Status);
            Assert.DoesNotContain("Attestation", after.Body);
        }
    }
}
