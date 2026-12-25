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
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A key ceremony start is joined only when its participants are all of one class, public or S3C: the chain counts
    /// a ceremony's participants only if each is of its vault's class, and judges a re-key's key as a public vault's.
    /// A start naming both, or a re-key's naming an S3C validator, would end in a key the chain refuses. Driven
    /// through POST /frost/dkg/start.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgStartParticipantClassTests : BtcAttestTestBase
    {
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly long _priorAttestationHeight = Globals.VbtcV2DkgAttestationHeight;
        private readonly List<string> _opened = new();

        public FrostDkgStartParticipantClassTests() : base(realMainnetRules: false)
        {
            FrostSessionStorage.ForgetDkgStarts();
            Globals.VbtcV2DkgAttestationHeight = 1; // a contract created now must carry its participants' attestations
        }

        public override void Dispose()
        {
            foreach (var id in _opened) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            FrostSessionStorage.ForgetDkgStarts();
            Globals.IsChainSynced = _priorSynced;
            Globals.ValidatorAddress = _priorValidator;
            Globals.VbtcV2DkgAttestationHeight = _priorAttestationHeight;
            VBTCValidatorRegistry.InvalidateCache();
            base.Dispose();
        }

        /// <summary>This node is Signers[1], at the tip; the validators given registered as S3C.</summary>
        private async Task<HttpClient> Participant(params V[] s3c)
        {
            long h = 20;
            foreach (var v in s3c)
            {
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = h, Hash = $"s3c{h}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx>
                    {
                        new VfxTx
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "s3c" + h,
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.1", FrostPublicKey = v.Pub, IsS3C = true }),
                        },
                    },
                });
                h++;
            }
            await Start();
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = Signers[1].Address;
            VBTCValidatorRegistry.InvalidateCache();
            var eligible = FrostDkgAttestation.EligibleAtTip();
            Assert.Equal(s3c.Select(v => v.Address).OrderBy(a => a), eligible.Where(v => v.IsS3C).Select(v => v.ValidatorAddress).OrderBy(a => a));
            Assert.All(Signers, s => Assert.Contains(eligible, v => v.ValidatorAddress == s.Address));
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
        public async Task AStartNamingPublicAndS3CValidators_IsNotJoined()
        {
            var client = await Participant(Signers[3]);
            var start = LeadersStart(Signers);

            var (status, body) = await Post(client, start);

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains("of both classes", body);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));

            // The same start of its public validators alone is joined.
            var publicOnly = LeadersStart(Signers.Take(3));
            var (publicStatus, publicBody) = await Post(client, publicOnly);
            Assert.True(publicStatus == HttpStatusCode.OK, publicBody);
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(publicOnly.SessionId));
        }

        [Fact]
        public async Task AStartWhoseParticipantsAreAllS3C_IsJoined()
        {
            var client = await Participant(Signers.ToArray());
            var start = LeadersStart(Signers);

            var (status, body) = await Post(client, start);

            Assert.True(status == HttpStatusCode.OK, body);
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
        }

        [Fact]
        public async Task BeforeAContractMustCarryAttestations_AStartOfBothClassesIsJoinedAsBefore()
        {
            var client = await Participant(Signers[3]);
            Globals.VbtcV2DkgAttestationHeight = long.MaxValue;
            var start = LeadersStart(Signers);

            var (status, body) = await Post(client, start);

            Assert.True(status == HttpStatusCode.OK, body);
        }

        [Fact]
        public void ARekeysCeremony_IsOfPublicValidatorsOnly_WhateverTheHeight()
        {
            Globals.VbtcV2DkgAttestationHeight = long.MaxValue;
            var eligible = new List<VBTCValidator>
            {
                new() { ValidatorAddress = "xPublic1", IsActive = true }, new() { ValidatorAddress = "xPublic2", IsActive = true },
                new() { ValidatorAddress = "xPool1", IsActive = true, IsS3C = true }, new() { ValidatorAddress = "xPool2", IsActive = true, IsS3C = true },
            };

            Assert.Null(FrostDkgAttestation.ParticipantClassRefusal(eligible, new[] { "xPublic1", "xPublic2" }, rekey: true));
            Assert.Contains("xPool1", FrostDkgAttestation.ParticipantClassRefusal(eligible, new[] { "xPublic1", "xPool1" }, rekey: true));
            // A pool of S3C validators alone makes a vault's key, and never a re-key's.
            Assert.Contains("public validators only", FrostDkgAttestation.ParticipantClassRefusal(eligible, new[] { "xPool1", "xPool2" }, rekey: true));
            Globals.VbtcV2DkgAttestationHeight = 1;
            Assert.Null(FrostDkgAttestation.ParticipantClassRefusal(eligible, new[] { "xPool1", "xPool2" }, rekey: false));
            Assert.Contains("of both classes", FrostDkgAttestation.ParticipantClassRefusal(eligible, new[] { "xPublic1", "xPool1", "xPool2" }, rekey: false));
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void TheStartRoute_JudgesTheParticipantsClass_ForARekeyToo()
        {
            var source = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "VerifiedXCore", "Bitcoin", "FROST", "FrostStartup.cs"));
            Assert.Contains("FrostDkgAttestation.ParticipantClassRefusal(eligibleAtTip, request.ParticipantAddresses, !string.IsNullOrEmpty(request.RekeyOf), movesS3CVault)", source);
        }

        private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(thisFile))!;
    }
}
