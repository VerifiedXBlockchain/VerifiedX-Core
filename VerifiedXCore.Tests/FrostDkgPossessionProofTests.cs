using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The coordinator of a creation that must show its participants hold the key (an S3C vault's) checks each
    /// participant's possession proof when it collects the ceremony's results, as block validation will: a participant
    /// whose proof is missing, does not verify for this vault, or is for another constant term than its Round 1
    /// commitment's is named as failed, so the next attempt runs without it. Driven through
    /// FrostMPCService.AggregateDKGResult against the validators' result answers, with the library's own key.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgPossessionProofTests : IDisposable
    {
        private const string Uid = "vault-under-creation", Session = "session-1";

        private readonly HttpClient _priorHttp = FrostMPCService.SigningHttpForTests;
        private readonly bool _priorTestNet = Globals.IsTestNet;
        private readonly NBitcoin.Network _priorNetwork = Globals.BTCNetwork;
        private readonly long _priorRules = Globals.PathAuditRulesHeight;

        private sealed record Holder(PrivateKey Key, string Pub, string Address, string Ip);

        private readonly List<Holder> _holders;
        private readonly string _owner;
        private readonly Dictionary<string, string> _commitments = new();
        private readonly Dictionary<string, string> _secrets = new();
        private readonly string _groupKey;
        private readonly string _taproot;
        /// <summary>What each validator answers on GET /frost/dkg/result, by its address; a test changes one before collecting.</summary>
        private readonly Dictionary<string, JObject> _answers = new();

        public FrostDkgPossessionProofTests()
        {
            Globals.IsTestNet = false;
            Globals.BTCNetwork = NBitcoin.Network.Main;
            _holders = Enumerable.Range(1, 3).Select(i => NewHolder($"10.66.0.{i}")).OrderBy(h => h.Address, StringComparer.Ordinal).ToList();
            _owner = NewHolder("10.66.0.99").Address;

            // A real ceremony with the library: every holder's Round 1 package and secret, and the key they finish with.
            var addresses = _holders.Select(h => h.Address).ToList();
            var ids = FrostStartup.BuildAddressToIdentifierMap(addresses);
            foreach (var a in addresses)
            {
                var (commitment, secret, error) = FrostNative.DKGRound1Generate((ushort)Convert.ToInt32(ids[a], 16), 3, 2);
                Assert.Equal(FrostNative.SUCCESS, error);
                (_commitments[a], _secrets[a]) = (commitment, secret);
            }
            var round2 = new Dictionary<string, JObject>();
            var round2Secrets = new Dictionary<string, string>();
            foreach (var a in addresses)
            {
                var others = new JObject();
                foreach (var o in addresses.Where(o => o != a)) others[ids[o]] = JToken.Parse(_commitments[o]);
                var (shares, secret2, error) = FrostNative.DKGRound2GenerateShares(_secrets[a], others.ToString(Formatting.None));
                Assert.Equal(FrostNative.SUCCESS, error);
                (round2[a], round2Secrets[a]) = (JObject.Parse(shares), secret2);
            }
            var me = addresses[0];
            var r1 = new JObject(); var r2 = new JObject();
            foreach (var o in addresses.Where(o => o != me)) { r1[ids[o]] = JToken.Parse(_commitments[o]); r2[ids[o]] = round2[o][ids[me]]; }
            var (groupKey, _, _, finishError) = FrostNative.DKGRound3Finalize(round2Secrets[me], r1.ToString(Formatting.None), r2.ToString(Formatting.None));
            Assert.Equal(FrostNative.SUCCESS, finishError);
            _groupKey = groupKey;
            _taproot = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;

            // What an honest validator answers: the key, its attestation and its possession proof for this vault.
            var threshold = FrostDkgAttestation.CeremonyThreshold(addresses.Count, 51, null);
            foreach (var h in _holders)
                _answers[h.Address] = JObject.FromObject(new
                {
                    Success = true, IsCompleted = true, SessionId = Session, SmartContractUID = Uid, GroupPublicKey = _groupKey, TaprootAddress = _taproot,
                    Attestation = new FrostDkgAttestation.Attestation
                    {
                        ValidatorAddress = h.Address,
                        Signature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgAttestation.Message(Uid, _groupKey, _taproot, _owner, threshold, addresses), h.Key, h.Pub),
                    },
                    Possession = FrostDkgAttestation.SignPossession(_secrets[h.Address], Uid, _owner, _groupKey),
                });

            FrostMPCService.SigningHttpForTests = new HttpClient(new Answers(this)) { Timeout = TimeSpan.FromSeconds(10) };
        }

        public void Dispose()
        {
            FrostMPCService.SigningHttpForTests = _priorHttp;
            Globals.IsTestNet = _priorTestNet;
            Globals.BTCNetwork = _priorNetwork;
            Globals.PathAuditRulesHeight = _priorRules;
        }

        private static Holder NewHolder(string ip)
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new Holder(key, pub, AccountData.GetHumanAddress(pub), ip);
        }

        private sealed class Answers : HttpMessageHandler
        {
            private readonly FrostDkgPossessionProofTests _t;
            public Answers(FrostDkgPossessionProofTests t) => _t = t;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var holder = _t._holders.First(h => h.Ip == request.RequestUri!.Host);
                Assert.EndsWith($"/frost/dkg/result/{Session}", request.RequestUri!.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_t._answers[holder.Address].ToString(Formatting.None), Encoding.UTF8, "application/json"),
                });
            }
        }

        private List<VBTCValidator> Validators(bool s3c = true) =>
            _holders.Select(h => new VBTCValidator { ValidatorAddress = h.Address, IPAddress = h.Ip, IsActive = true, IsS3C = s3c }).ToList();

        private async Task<(FrostDKGResult? Result, Dictionary<string, string> Failed)> Collect(bool requirePossession = true, bool withCommitments = true)
        {
            var failed = new Dictionary<string, string>(StringComparer.Ordinal);
            var result = await FrostMPCService.AggregateDKGResult(Session, Uid, Validators(), 51, _owner, failed,
                requirePossession: requirePossession, round1Commitments: withCommitments ? _commitments : null);
            return (result, failed);
        }

        [Fact]
        public async Task EveryParticipantsProofHolds_TheResultCarriesThem_AndItsProofPassesTheChainsCheck()
        {
            var (result, failed) = await Collect();

            Assert.Empty(failed);
            Assert.NotNull(result);
            var proof = FrostDkgAttestation.ParseProof(result!.DKGProof)!;
            Assert.Equal(_holders.Count, proof.Round1Proofs!.Count);
            Assert.Null(FrostDkgAttestation.KeyPossessionRefusal(proof, FrostDkgAttestation.Canonical(_holders.Select(h => h.Address)), _groupKey, Uid, _owner));
            Assert.Null(FrostDkgAttestation.CreationTextRefusal(result.DKGProof, result.ParticipantAddresses, long.MaxValue)); // and its texts are the ones a creation carries
        }

        [Fact]
        public async Task AParticipantThatReturnsNoProof_IsNamed()
        {
            var silent = _holders[1].Address;
            _answers[silent].Remove("Possession");

            var (result, failed) = await Collect();

            Assert.Null(result);
            Assert.Equal(new[] { silent }, failed.Keys);
            Assert.Contains("no proof that it holds its part of the key", failed[silent]);
        }

        [Fact]
        public async Task AParticipantWhoseProofWasMadeForAnotherVault_IsNamed()
        {
            var copier = _holders[2].Address;
            _answers[copier]["Possession"] = JObject.FromObject(FrostDkgAttestation.SignPossession(_secrets[copier], "another-vault", _owner, _groupKey)!);

            var (result, failed) = await Collect();

            Assert.Null(result);
            Assert.Equal(new[] { copier }, failed.Keys);
            Assert.Contains("does not verify for this vault", failed[copier]);
        }

        [Fact]
        public async Task AParticipantWhoseProofDoesNotRead_IsNamed()
        {
            var broken = _holders[0].Address;
            _answers[broken]["Possession"] = JObject.FromObject(new FrostDkgAttestation.Round1Proof { ConstantTerm = "02zz", PossessionSignature = "00" });

            var (result, failed) = await Collect();

            Assert.Null(result);
            Assert.Equal(new[] { broken }, failed.Keys);
        }

        [Fact]
        public async Task AParticipantThatSignsWithAKeyThatIsNotItsRound1Term_IsNamed()
        {
            // A proof that verifies on its own, made with a key the participant holds but did not bring to the ceremony.
            var other = _holders[1].Address;
            var stranger = new NBitcoin.Key().ToBytes();
            var key = NBitcoin.Secp256k1.ECPrivKey.Create(stranger);
            var proof = new FrostDkgAttestation.Round1Proof
            {
                ConstantTerm = Convert.ToHexString(key.CreatePubKey().ToBytes(true)).ToLowerInvariant(),
                PossessionSignature = Convert.ToHexString(key.SignBIP340(FrostDkgAttestation.PossessionMessage(Uid, _owner, _groupKey)).ToBytes()).ToLowerInvariant(),
            };
            Assert.True(FrostDkgAttestation.PossessionProofHolds(proof, Uid, _owner, _groupKey));
            _answers[other]["Possession"] = JObject.FromObject(proof);

            var (result, failed) = await Collect();

            Assert.Null(result);
            Assert.Equal(new[] { other }, failed.Keys);
            Assert.Contains("not the one its Round 1 commitment names", failed[other]);

            // Without the commitments at hand nobody can be named, and no result is given that the chain would refuse.
            var (unnamed, nobody) = await Collect(withCommitments: false);
            Assert.Null(unnamed);
            Assert.Empty(nobody);
        }

        /// <summary>
        /// A participant's Round 1 commitment is its own text. One that is not a package of the shape a commitment has
        /// (far too many entries here) is not read, and the participant's proof is judged as one that does not match it.
        /// </summary>
        [Fact]
        public void ACommitmentThatIsNotAPackagesShape_IsNotRead_AndItsParticipantsProofDoesNotStand()
        {
            var holder = _holders[0].Address;
            var proof = FrostDkgAttestation.SignPossession(_secrets[holder], Uid, _owner, _groupKey)!;
            Assert.Null(FrostMPCService.PossessionProofRefusal(proof, Uid, _owner, _groupKey, _commitments[holder]));

            var real = JObject.Parse(_commitments[holder]);
            var term = (string)((JArray)real["commitment"]!)[0]!;
            var wide = new JObject(real) { ["commitment"] = new JArray(Enumerable.Repeat(term, 5_000).Cast<object>().ToArray()) }.ToString(Formatting.None);
            Assert.NotNull(VerifiedXCore.Utilities.BoundedJson.Refusal(wide, FrostRequestBodyLimits.PackageShape));

            Assert.Contains("not the one its Round 1 commitment names", FrostMPCService.PossessionProofRefusal(proof, Uid, _owner, _groupKey, wide));
            Assert.Contains("not the one its Round 1 commitment names", FrostMPCService.PossessionProofRefusal(proof, Uid, _owner, _groupKey, "not json"));
        }

        [Fact]
        public async Task ACreationThatNeedsNoProof_IsNotFailedByOne_AndCarriesProofsOnlyWhenAllHold()
        {
            var silent = _holders[1].Address;
            _answers[silent].Remove("Possession");
            var (result, failed) = await Collect(requirePossession: false);
            Assert.Empty(failed);
            Assert.Null(FrostDkgAttestation.ParseProof(result!.DKGProof)!.Round1Proofs);
            Assert.Null(FrostDkgAttestation.CreationTextRefusal(result.DKGProof, result.ParticipantAddresses, long.MaxValue));

            _answers[silent]["Possession"] = JObject.FromObject(FrostDkgAttestation.SignPossession(_secrets[silent], "another-vault", _owner, _groupKey)!);
            (result, failed) = await Collect(requirePossession: false);
            Assert.Empty(failed);
            Assert.Null(FrostDkgAttestation.ParseProof(result!.DKGProof)!.Round1Proofs); // a proof that does not hold is not passed on

            _answers[silent]["Possession"] = JObject.FromObject(FrostDkgAttestation.SignPossession(_secrets[silent], Uid, _owner, _groupKey)!);
            (result, failed) = await Collect(requirePossession: false);
            Assert.Empty(failed);
            Assert.Equal(_holders.Count, FrostDkgAttestation.ParseProof(result!.DKGProof)!.Round1Proofs!.Count);
            Assert.Null(FrostDkgAttestation.CreationTextRefusal(result.DKGProof, result.ParticipantAddresses, long.MaxValue));
        }

        [Fact]
        public void AProofIsNeeded_ForAnS3cCreationFromTheRulesHeight_AsTheChainAsksIt()
        {
            var next = (Globals.LastBlock?.Height ?? -1) + 1;
            Globals.PathAuditRulesHeight = next;
            Assert.True(FrostDkgAttestation.PossessionRequiredAtTip(isS3C: true, rekeyOf: null));
            Assert.False(FrostDkgAttestation.PossessionRequiredAtTip(isS3C: false, rekeyOf: null));
            Assert.False(FrostDkgAttestation.PossessionRequiredAtTip(isS3C: true, rekeyOf: "vault"));
            Globals.PathAuditRulesHeight = next + 1;
            Assert.False(FrostDkgAttestation.PossessionRequiredAtTip(isS3C: true, rekeyOf: null));
        }
    }
}
