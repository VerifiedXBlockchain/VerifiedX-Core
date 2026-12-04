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
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A key ceremony start is joined only when every participant is a validator the chain counts for a ceremony judged
    /// in the next block (FrostDkgAttestation.EligibleAtTip: active, holding the validator balance and, from the bond
    /// height, with a stake locked for the minimum age). A registered validator without the balance or the stake's age
    /// is not among them. Driven through POST /frost/dkg/start.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgStartEligibilityTests : BtcAttestTestBase
    {
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly long _priorBondHeight = Globals.ValidatorBondHeight;
        private readonly List<string> _opened = new();

        public FrostDkgStartEligibilityTests() : base(realMainnetRules: false)
        {
            FrostSessionStorage.ForgetDkgStarts();
        }

        public override void Dispose()
        {
            foreach (var id in _opened) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            FrostSessionStorage.ForgetDkgStarts();
            Globals.IsChainSynced = _priorSynced;
            Globals.ValidatorAddress = _priorValidator;
            Globals.ValidatorBondHeight = _priorBondHeight;
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            base.Dispose();
        }

        /// <summary>This node is Signers[1], at the tip.</summary>
        private async Task<HttpClient> Participant()
        {
            await Start();
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = Signers[1].Address;
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            return server.CreateClient();
        }

        private static string SignedBy(V signer, string message) => VerifiedXCore.Services.SignatureService.CreateSignature(message, signer.Key, signer.Pub);

        /// <summary>A start as the leader's own node sends it, for the participants given.</summary>
        private FrostDKGStartRequest LeadersStart(IEnumerable<V> participants)
        {
            var leader = Signers[0];
            var timestamp = TimeUtil.GetTime();
            var sessionId = FrostDkgLeaderAuth.NewSessionId(leader.Address);
            var start = new FrostDKGStartRequest
            {
                SessionId = sessionId, SmartContractUID = "vault-" + Guid.NewGuid().ToString("N"), LeaderAddress = leader.Address, Timestamp = timestamp,
                LeaderSignature = SignedBy(leader, $"{sessionId}.{leader.Address}.{timestamp}"),
                ParticipantAddresses = participants.Select(s => s.Address).ToList(), RequiredThreshold = 51,
            };
            start.BodySignature = SignedBy(leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            return start;
        }

        private async Task<(HttpStatusCode Status, string Body)> Post(HttpClient client, FrostDKGStartRequest start)
        {
            var response = await client.PostAsync("/frost/dkg/start", new StringContent(JsonConvert.SerializeObject(start), Encoding.UTF8, "application/json"));
            if (response.IsSuccessStatusCode) _opened.Add(start.SessionId);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task AStartNamingARegisteredValidatorWithoutTheBalance_IsNotJoined()
        {
            var client = await Participant();
            // Registered and active in the registry, but not one the chain counts for a ceremony.
            Assert.True(VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetValidator(Unfunded.Address)?.IsActive);
            Assert.DoesNotContain(FrostDkgAttestation.EligibleAtTip(), v => v.ValidatorAddress == Unfunded.Address);
            var start = LeadersStart(Signers.Append(Unfunded));

            var (status, body) = await Post(client, start);

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains(Unfunded.Address, body);
            Assert.Contains("counts for a key ceremony", body);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
        }

        [Fact]
        public async Task AStartWhoseParticipantsAllCount_IsJoined()
        {
            var client = await Participant();
            var eligible = FrostDkgAttestation.EligibleAtTip().Select(v => v.ValidatorAddress).ToList();
            Assert.All(Signers, s => Assert.Contains(s.Address, eligible));
            var start = LeadersStart(Signers);

            var (status, body) = await Post(client, start);

            Assert.True(status == HttpStatusCode.OK, body);
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
        }

        /// <summary>The bond's rules apply to the next block, and each validator's stake has been funded since the height given for it.</summary>
        private void BondsFundedSince(Func<V, long> fundedSince)
        {
            Globals.ValidatorBondHeight = (Globals.LastBlock?.Height ?? 0) + 1;
            var rows = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db.GetCollection<VerifiedXCore.Services.ValidatorBondRow>(VerifiedXCore.Services.ValidatorBond.Collection);
            foreach (var signer in Signers)
                rows.Upsert(new VerifiedXCore.Services.ValidatorBondRow { Address = signer.Address, BondedAtHeight = fundedSince(signer), FundedSinceHeight = fundedSince(signer) });
        }

        /// <summary>The latest height a stake may have been funded at to count in the next block.</summary>
        private static long AgedSince => (Globals.LastBlock?.Height ?? 0) + 1 - VerifiedXCore.Services.ValidatorBond.CeremonyAgeBlocks;

        [Fact]
        public async Task FromTheBondHeight_AStartWhoseParticipantsStakesHaveAllAged_IsJoined()
        {
            var client = await Participant();
            BondsFundedSince(_ => AgedSince);
            Assert.Equal(Signers.Select(s => s.Address).OrderBy(a => a), FrostDkgAttestation.EligibleAtTip().Select(v => v.ValidatorAddress).OrderBy(a => a));
            var start = LeadersStart(Signers);

            var (status, body) = await Post(client, start);

            Assert.True(status == HttpStatusCode.OK, body);
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
        }

        [Fact]
        public async Task FromTheBondHeight_AStartNamingAValidatorWhoseStakeIsABlockShortOfTheAge_IsNotJoined()
        {
            var client = await Participant();
            var young = Signers[3];
            BondsFundedSince(signer => signer == young ? AgedSince + 1 : AgedSince);
            Assert.DoesNotContain(FrostDkgAttestation.EligibleAtTip(), v => v.ValidatorAddress == young.Address);
            Assert.Equal(Signers.Count - 1, FrostDkgAttestation.EligibleAtTip().Count);
            var start = LeadersStart(Signers);

            var (status, body) = await Post(client, start);

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains(young.Address, body);
            Assert.Contains("counts for a key ceremony", body);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));

            // The same start without it is joined.
            var without = LeadersStart(Signers.Where(s => s != young));
            var (withoutStatus, withoutBody) = await Post(client, without);
            Assert.True(withoutStatus == HttpStatusCode.OK, withoutBody);
        }

        [Fact]
        public async Task FromTheBondHeight_AStartNamingAValidatorWithNoStakeOnRecord_IsNotJoined()
        {
            var client = await Participant();
            Globals.ValidatorBondHeight = (Globals.LastBlock?.Height ?? 0) + 1;
            Assert.Empty(FrostDkgAttestation.EligibleAtTip());
            var start = LeadersStart(Signers);

            var (status, body) = await Post(client, start);

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains("counts for a key ceremony", body);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
        }
    }
}
