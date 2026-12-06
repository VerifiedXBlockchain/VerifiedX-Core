using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A participant keeps every dealer's Round 1 commitment from Round 2 until the session is removed. A commitment the
    /// library reads the same way but written longer (padded with whitespace inside its JSON) was kept as sent, so a
    /// leader's padding sat in the participant's memory for the session's life. Round 2 takes a participant's commitment
    /// only in the library's own form.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgCommitmentFormTests : IDisposable
    {
        private readonly long _now = TimeUtil.GetTime();
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly List<string> _sessions = new();

        public FrostDkgCommitmentFormTests() { Globals.FrostFFIAvailable = true; }

        public void Dispose()
        {
            foreach (var id in _sessions) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.ValidatorAddress = _priorValidator;
            Globals.IsChainSynced = _priorSynced;
        }

        [Theory]
        [InlineData(3, 2)]
        [InlineData(5, 4)]
        [InlineData(10, 7)]
        public void TheLibrarysOwnCommitment_IsAlreadyInItsOwnForm(int participants, int threshold)
        {
            for (ushort id = 1; id <= participants; id++)
            {
                var (commitment, _, error) = FrostNative.DKGRound1Generate(id, (ushort)participants, (ushort)threshold);
                Assert.Equal(FrostNative.SUCCESS, error);
                Assert.Equal(commitment, FrostDkgBlame.CanonicalCommitment(commitment));
            }
        }

        [Fact]
        public void ACommitmentWrittenAnyOtherWay_IsNotInTheLibrarysForm()
        {
            var (commitment, _, _) = FrostNative.DKGRound1Generate(1, 3, 2);
            var package = JObject.Parse(commitment);

            var padded = commitment.Replace(",\"", "," + new string(' ', 10_000) + "\"");
            var indented = package.ToString(Formatting.Indented);
            var upper = commitment.Replace((string)package["proof_of_knowledge"]!, ((string)package["proof_of_knowledge"]!).ToUpperInvariant());
            var extended = (JObject)package.DeepClone();
            extended["extra"] = new string('x', 1000);
            var reordered = new JObject { ["commitment"] = package["commitment"], ["header"] = package["header"], ["proof_of_knowledge"] = package["proof_of_knowledge"] };

            foreach (var other in new[] { padded, indented, upper, extended.ToString(Formatting.None), reordered.ToString(Formatting.None) })
                Assert.NotEqual(other, FrostDkgBlame.CanonicalCommitment(other));
            Assert.Null(FrostDkgBlame.CanonicalCommitment("{}"));
            Assert.Null(FrostDkgBlame.CanonicalCommitment("not json"));
        }

        /// <summary>Three validators with keys, this node the first; a session waiting for its Round 2, and the three real commitments.</summary>
        private (DKGSession Session, List<string> Addresses, List<string> Commitments) Ceremony()
        {
            var keys = Enumerable.Range(0, 3).Select(_ =>
            {
                var k = new EllipticCurve.PrivateKey("secp256k1");
                var p = "04" + Convert.ToHexString(k.publicKey().toString()).ToLowerInvariant();
                return (Pub: p, Address: VerifiedXCore.Data.AccountData.GetHumanAddress(p));
            }).OrderBy(k => k.Address, StringComparer.Ordinal).ToList();
            var r1 = Enumerable.Range(1, 3).Select(i => FrostNative.DKGRound1Generate((ushort)i, 3, 2)).ToList();
            Assert.All(r1, r => Assert.Equal(FrostNative.SUCCESS, r.Item3));
            Globals.ValidatorAddress = keys[0].Address;
            Globals.IsChainSynced = false;
            var session = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc", LeaderAddress = "xLeader", StartTimestamp = _now, LastProgressTimestamp = _now,
                ParticipantAddresses = keys.Select(k => k.Address).ToList(), RequiredThreshold = 67, MyParticipantIndex = 1, Round1SecretPackage = r1[0].Item2,
                ParticipantKeys = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(keys.ToDictionary(k => k.Address, k => k.Pub)),
            };
            session.Round1Commitments.TryAdd(keys[0].Address, r1[0].Item1);
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            _sessions.Add(session.SessionId);
            return (session, keys.Select(k => k.Address).ToList(), r1.Select(r => r.Item1).ToList());
        }

        private static async Task<(HttpStatusCode Status, string Text)> PostRound2(DKGSession session, Dictionary<string, string> set)
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var response = await server.CreateClient().PostAsync($"/frost/dkg/round2/{session.SessionId}",
                new StringContent(JsonConvert.SerializeObject(set), Encoding.UTF8, "application/json"));
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task APaddedCommitment_IsRefusedAtRound2_AndNothingOfItIsKept()
        {
            var (session, addresses, commitments) = Ceremony();
            // Padded, and still within what a ceremony of three may send for its commitment set.
            var padded = commitments[1].Insert(1, new string(' ', 10_000));
            Assert.True(FrostDkgBlame.CommitmentHasCoefficients(padded, 2)); // the library would read it as the real one
            var set = new Dictionary<string, string> { [addresses[0]] = commitments[0], [addresses[1]] = padded, [addresses[2]] = commitments[2] };

            var (status, text) = await PostRound2(session, set);

            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Contains("not in the library's own form", text);
            Assert.Contains(addresses[1], text);
            Assert.Equal(new[] { addresses[0] }, session.Round1Commitments.Keys.ToArray()); // only its own, from Round 1
            Assert.True(string.IsNullOrEmpty(session.Round2Secret));
            Assert.Equal(0, FrostSessionStorage.DkgReservedCount); // and no room taken for it
        }

        /// <summary>Padded past what a ceremony of its size sends, the set is not read at all.</summary>
        [Fact]
        public async Task ACommitmentPaddedPastWhatItsCeremonySends_IsRefusedUnread_AndNothingOfItIsKept()
        {
            var (session, addresses, commitments) = Ceremony();
            var padded = commitments[1].Insert(1, new string(' ', 100_000));
            Assert.True(padded.Length > FrostRequestBodyLimits.MaxBytesFor("/frost/dkg/round2/" + session.SessionId));
            var set = new Dictionary<string, string> { [addresses[0]] = commitments[0], [addresses[1]] = padded, [addresses[2]] = commitments[2] };

            var (status, _) = await PostRound2(session, set);

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
            Assert.Equal(new[] { addresses[0] }, session.Round1Commitments.Keys.ToArray());
            Assert.True(string.IsNullOrEmpty(session.Round2Secret));
            Assert.Equal(0, FrostSessionStorage.DkgReservedCount);
        }

        [Fact]
        public async Task TheLibrarysOwnCommitments_StillMakeRound2_AndAreKeptAsSent()
        {
            var (session, addresses, commitments) = Ceremony();
            var set = Enumerable.Range(0, 3).ToDictionary(i => addresses[i], i => commitments[i]);

            var (status, text) = await PostRound2(session, set);

            Assert.True(status == HttpStatusCode.OK, text);
            Assert.False(string.IsNullOrEmpty(session.Round2Secret));
            for (var i = 0; i < 3; i++) Assert.Equal(commitments[i], session.Round1Commitments[addresses[i]]);
        }
    }
}
