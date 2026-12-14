using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class HeldClaimResolverTests
    {
        /// <summary>
        /// Below Globals.SlashableMessageV2Height a block is signed exactly as it was before the V2 text existed: the same
        /// signed text, the same claim row on disk, the same bodies sent and served, and the same certificate. The values are
        /// pinned from the build before the V2 signer, for one fixed block, so any change to them fails here: with the V2
        /// height unset, and set to the next height (each with its own block: the route keeps its last signature per block).
        /// </summary>
        [Theory]
        [InlineData(long.MaxValue, "xGoLDenProducer7Q2mWw9sT4kZ8vN1cR6", "40103d966271e33eb25bfd9e8b0231b0c774932d2828f3a57f22ab122b513e64")]
        [InlineData(H + 1, "xGoLDenProducer8Q2mWw9sT4kZ8vN1cR7", "2b9013341b4bba4f1b594f977e4c6fc2cf88f15173b291de836f7f052a00ab33")]
        public async Task Golden_BelowTheV2Height_TheSignedText_TheClaimRow_TheBodies_AndTheCertificate_AreUnchanged(long v2Height, string producer, string hash)
        {
            using var state = new SigningRecordState();
            using var gate = new V2Gate(v2Height);
            AttestationGuard.UseDatabaseStoreForTests();
            var block = GoldenBlock(producer);
            HoldersSignAgain(block, 1, 2);
            var capture = new SubmitCapture(_storedByIp);
            Globals.HttpClientFactory = capture;

            Assert.True(await ConsensusCertificateHelper.TryAttachCertificateAsync(block, block.Validator, maxPollRounds: 1));
            await ConsensusAttestationPublisher.PublishLocalAsync(block);

            Assert.Equal(hash, block.Hash);
            var text = "VFX_ATTEST_V1|51144|" + hash + "|" + producer + "|tip-51143";
            Assert.Equal(text, ConsensusMessageFormatter.FormatAttestation(block.Height, block.Hash, block.Validator, block.PrevHash));

            // The claim row as stored: these four fields and nothing else.
            Assert.Equal("{\"_id\":{\"$numberLong\":\"51144\"},\"Hash\":\"" + hash + "\",\"Timestamp\":{\"$numberLong\":\"1700000000\"},\"Released\":false}",
                LiteDB.JsonSerializer.Serialize(DbContext.DB_Config!.GetCollection("rsrv_attestation_signed").FindById(H)));

            // The attach and the publisher each sent the same body, signed over the same text. (Only this block's bodies are
            // read: a round left running by another test may post through the same client.)
            var sent = capture.Submitted.Where(b => (string?)JObject.Parse(b)["BlockHash"] == hash).ToList();
            Assert.NotEmpty(sent);
            Assert.Equal(new[] { "{\"BlockHeight\":51144,\"BlockHash\":\"" + hash + "\",\"WinnerAddress\":\"" + producer + "\",\"PrevHash\":\"tip-51143\",\"CasterAddress\":\"<self>\",\"Signature\":\"<sig>\"}" },
                sent.Select(b => Masked(JObject.Parse(b))).Distinct());
            Assert.All(sent, b => Assert.True(SignatureService.VerifySignature(_casters[0].Address, text, (string)JObject.Parse(b)["Signature"]!)));

            // What this caster answers it signed: the same fields, the signature over the same text.
            var controller = new ValidatorController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            var answer = JObject.Parse((string)((OkObjectResult)controller.GetSignedBlock(H).Result!).Value!);
            Assert.Equal(new[] { "Height", "Hash", "Block", "Signature" }, answer.Properties().Select(p => p.Name));
            Assert.True(SignatureService.VerifySignature(_casters[0].Address, text, (string)answer["Signature"]!));

            // The certificate: three attestations (a quorum of five), each over the same text.
            var cert = block.ConsensusCertificate!;
            Assert.Equal(3, cert.Attestations.Count);
            Assert.All(cert.Attestations, a => Assert.True(SignatureService.VerifySignature(a.CasterAddress, text, a.Signature)));
            var counted = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            ConsensusCertificateVerifier.CountAttestations(cert.Attestations, ConsensusCertificateVerifier.AttestorSetFor(block), text, int.MaxValue, counted);
            Assert.Equal(3, counted.Count);
        }

        /// <summary>Sets Globals.SlashableMessageV2Height (and a genesis to name the chain by) for one test.</summary>
        private sealed class V2Gate : IDisposable
        {
            private readonly long _prior = Globals.SlashableMessageV2Height;
            public V2Gate(long height)
            {
                Globals.SlashableMessageV2Height = height;
                ConsensusMessageFormatter.UseGenesisForTests(new string('0', 64));
            }
            public void Dispose()
            {
                Globals.SlashableMessageV2Height = _prior;
                ConsensusMessageFormatter.ForgetGenesisForTests();
            }
        }

        /// <summary>One fixed block at the height, its hash its own: the same bytes on every run.</summary>
        private Block GoldenBlock(string producer)
        {
            var block = new Block
            {
                Height = H, Version = 4, PrevHash = _tip.Hash, Timestamp = 1_700_000_000, Validator = producer,
                ValidatorAnswer = "a", ChainRefId = "test-chain", Transactions = new List<Transaction>(),
            };
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            return block;
        }

        /// <summary>A submitted body with the signer's own values (a fresh key per run, a random nonce per signature) masked.</summary>
        private string Masked(JObject body)
        {
            if (body["CasterAddress"]?.ToString() == _casters[0].Address) body["CasterAddress"] = "<self>";
            if (body["Signature"] != null) body["Signature"] = "<sig>";
            return body.ToString(Formatting.None);
        }

        /// <summary>The casters' routes, recording every body submitted: GetAttestations serves what each signed.</summary>
        private sealed class SubmitCapture : IHttpClientFactory
        {
            private readonly Dictionary<string, List<CasterAttestation>> _byIp;
            public readonly List<string> Submitted = new();
            public SubmitCapture(Dictionary<string, List<CasterAttestation>> byIp) => _byIp = byIp;
            public HttpClient CreateClient(string name) => new(new Handler(this));

            private sealed class Handler : HttpMessageHandler
            {
                private readonly SubmitCapture _owner;
                public Handler(SubmitCapture owner) => _owner = owner;
                protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    var path = request.RequestUri!.AbsolutePath;
                    if (path.Contains("/SubmitAttestation") && request.Content != null)
                    {
                        var sent = await request.Content.ReadAsStringAsync(cancellationToken);
                        lock (_owner.Submitted) _owner.Submitted.Add(sent);
                    }
                    var body = path.Contains("/GetAttestations/") && _owner._byIp.TryGetValue(request.RequestUri.Host, out var list)
                        ? JsonConvert.SerializeObject(list) : "[]";
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
                }
            }
        }
    }
}
