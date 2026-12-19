using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// RFC 9591 section 5.2: a signer signs over the commitment set the leader sent, or not at all. Every entry of a
    /// Round 2 set must map to an identifier of the key ceremony this validator's share came from, and the set must hold
    /// at least as many commitments as the key needs signers; otherwise the set is refused and the secret nonce is kept.
    /// Driven through POST /frost/sign/round2 with key packages from a real key ceremony over five holders, three to sign.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class FrostRound2CommitmentSetTests : IDisposable
    {
        private const string MessageHash = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        private static readonly List<string> Holders = FrostAggregateParticipantOrderTests.DkgParticipants; // xAlpha .. xEcho
        private const string Me = "xAlpha";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly Dictionary<string, string> _keyPackages;
        private readonly string _pubkeyPackage;
        private readonly Dictionary<string, string> _commitments = new();
        private readonly Dictionary<string, byte[]> _nonceSecrets = new();

        public FrostRound2CommitmentSetTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"r2set_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.LastBlock = new Block { Height = 500 };
            Globals.FrostFFIAvailable = true;   // a validator whose FROST library passed its check
            Globals.ValidatorAddress = Me;
            DbContext.Initialize();

            (_keyPackages, _pubkeyPackage) = FrostAggregateParticipantOrderTests.RealDkg();
            foreach (var holder in Holders)
            {
                var (commitment, secret, error) = FrostNative.SignRound1Nonces(_keyPackages[holder]);
                Assert.Equal(FrostNative.SUCCESS, error);
                (_commitments[holder], _nonceSecrets[holder]) = (commitment, secret);
            }
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.ValidatorAddress = _priorValidator;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private string SetOf(params string[] addresses) =>
            JsonConvert.SerializeObject(addresses.ToDictionary(a => a, a => _commitments.TryGetValue(a, out var c) ? c : FrostSigningMalformedCommitmentTests.Commitment()));

        /// <summary>
        /// Posts <paramref name="body"/> as Round 2 of a session this validator opened with its real share, signed by its
        /// leader. The session's signer list is <paramref name="signers"/>; its stored order is the key ceremony's holders.
        /// </summary>
        private async Task<(System.Net.HttpStatusCode Code, string Body, SigningSession Session)> Round2(List<string> signers, string body, bool withStoredOrder = true, bool asManifest = false)
        {
            var key = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var leader = AccountData.GetHumanAddress(pub);
            var session = new SigningSession
            {
                SessionId = Guid.NewGuid().ToString("N"), LeaderAddress = leader, LeaderStartTimestamp = TimeUtil.GetTime(), StartTimestamp = TimeUtil.GetTime(),
                SmartContractUID = "", MessageHash = MessageHash, MyKeyPackage = _keyPackages[Me], NonceSecret = _nonceSecrets[Me],
                SignerAddresses = signers, RequiredThreshold = 51, StoredParticipantOrder = withStoredOrder ? Holders.ToList() : null,
            };
            session.Round1Nonces.TryAdd(Me, _commitments[Me]);
            Assert.True(FrostSessionStorage.SigningSessions.TryAdd(session.SessionId, session));
            try
            {
                using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"/frost/sign/round2/{session.SessionId}")
                { Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json") };
                if (asManifest) req.Headers.TryAddWithoutValidation(FrostRound2Delivery.FormHeader, FrostRound2Delivery.ManifestForm);
                req.Headers.TryAddWithoutValidation("X-Frost-Leader", leader);
                req.Headers.TryAddWithoutValidation("X-Frost-Timestamp", session.LeaderStartTimestamp.ToString());
                req.Headers.TryAddWithoutValidation("X-Frost-Signature", VerifiedXCore.Services.SignatureService.CreateSignature($"{session.SessionId}.{leader}.{session.LeaderStartTimestamp}", key, pub));
                var response = await server.CreateClient().SendAsync(req);
                var text = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain("Leader auth failed", text);
                return (response.StatusCode, text, session);
            }
            finally { FrostSessionStorage.SigningSessions.TryRemove(session.SessionId, out _); }
        }

        /// <summary>
        /// An address on the session's signer list that is not in the key ceremony's participant order has no identifier
        /// under this validator's share, so no share can be made over a set naming it: the set is refused.
        /// </summary>
        [Fact]
        public async Task AnEntryWithNoIdentifierInTheStoredOrder_IsRefused_AndTheNonceStaysUnused()
        {
            var signers = new List<string> { "xAlpha", "xBravo", "xCharlie", "xStranger" };
            var (code, body, session) = await Round2(signers, SetOf("xAlpha", "xBravo", "xCharlie", "xStranger"));
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, code);
            Assert.Contains("not a signer", body);
            Assert.DoesNotContain("SignatureShare", body);
            Assert.False(session.NonceConsumed);
            Assert.Equal(_nonceSecrets[Me], session.NonceSecret);
        }

        /// <summary>A set with fewer commitments than the key needs signers is refused before the nonce is used.</summary>
        [Fact]
        public async Task ASetBelowTheKeysThreshold_IsRefusedBeforeTheNonce()
        {
            var (code, body, session) = await Round2(Holders.ToList(), SetOf("xAlpha", "xBravo"));
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, code);
            Assert.Contains("2 commitments for a key that needs 3 signers", body);
            Assert.False(session.NonceConsumed);
            Assert.Equal(_nonceSecrets[Me], session.NonceSecret);
        }

        /// <summary>A key package that does not say how many signers its key needs gives no share: the set cannot be judged.</summary>
        [Fact]
        public async Task AKeyPackageWithoutItsThreshold_GivesNoShare_AndTheNonceStaysUnused()
        {
            var key = JObject.Parse(_keyPackages[Me]);
            key.Remove("min_signers");
            var prior = _keyPackages[Me];
            _keyPackages[Me] = key.ToString(Formatting.None);
            try
            {
                var (code, body, session) = await Round2(Holders.ToList(), SetOf("xAlpha", "xBravo", "xCharlie"));
                Assert.Equal(System.Net.HttpStatusCode.BadRequest, code);
                Assert.Contains("does not say how many signers", body);
                Assert.False(session.NonceConsumed);
            }
            finally { _keyPackages[Me] = prior; }
        }

        /// <summary>
        /// The honest set (three of the five holders, every one in the stored order) is signed, and the share aggregates
        /// with the other two signers' shares into a signature under the group key.
        /// </summary>
        [Fact]
        public async Task TheHonestSet_IsSigned_AndItsShareAggregates()
        {
            var signers = new List<string> { "xAlpha", "xBravo", "xCharlie" };
            var myNonce = _nonceSecrets[Me];
            Assert.Contains(myNonce, b => b != 0);
            var (code, body, session) = await Round2(signers, SetOf(signers.ToArray()));
            Assert.Equal(System.Net.HttpStatusCode.OK, code);
            Assert.True(session.NonceConsumed);
            Assert.Null(session.NonceSecret);
            Assert.All(myNonce, b => Assert.Equal(0, b)); // signed with once, then zeroed
            var myShare = (string)JObject.Parse(body)["SignatureShare"]!;

            var ids = FrostMPCService.BuildAddressToFrostIdentifierMap(Holders);
            var nonces = new JObject();
            foreach (var s in signers) nonces[ids[s]] = JToken.Parse(_commitments[s]);
            var shares = new JObject { [ids[Me]] = JToken.Parse(myShare) };
            foreach (var s in signers.Where(s => s != Me))
            {
                var (share, e) = FrostNative.SignRound2Signature(_keyPackages[s], _nonceSecrets[s], nonces.ToString(Formatting.None), MessageHash);
                Assert.Equal(FrostNative.SUCCESS, e);
                shares[ids[s]] = JToken.Parse(share);
            }
            var (signature, error) = FrostNative.SignAggregate(shares.ToString(Formatting.None), nonces.ToString(Formatting.None), MessageHash, _pubkeyPackage);
            Assert.Equal(FrostNative.SUCCESS, error);
            Assert.False(string.IsNullOrEmpty(signature));
        }

        /// <summary>A validator whose share has no stored order maps by the session's signer list, and is judged by that same list.</summary>
        [Fact]
        public async Task WithNoStoredOrder_TheSignerListIsTheListEntriesAreJudgedBy()
        {
            var (code, body, session) = await Round2(new List<string> { "xAlpha", "xBravo" }, SetOf("xAlpha", "xBravo", "xCharlie"), withStoredOrder: false);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, code);
            Assert.Contains("3 entries for 2 signers", body);
            Assert.False(session.NonceConsumed);
        }
    }
}
