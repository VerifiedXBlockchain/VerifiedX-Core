using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Extensions;
using Xunit;
using Answer = VerifiedXCore.Services.HeldClaimResolver.Answer;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.SlashableMessageV2Height a caster signs a block only through AttestationGuard.SignFor, which writes the
    /// V2 text into the claim row before signing it and the signature after. The attach, the publisher and the "what did
    /// you sign" route all serve those stored bytes: one text and one signature per block, across restarts and across a
    /// stop between the claim and its signature. Each path is driven through its production entry point.
    /// </summary>
    public partial class HeldClaimResolverTests
    {
        /// <summary>The V2 text from the next height, on a tip whose hash is a hash the text can carry.</summary>
        private V2Gate AtTheV2Height()
        {
            _tip.Hash = new string('7', 64);
            return new V2Gate(H);
        }

        private static AttestationV2Fields Parsed(string? text)
        {
            Assert.True(AttestationV2.TryParse(text, out var fields));
            return fields!;
        }

        private static Answer AnsweredByTheRoute() => JsonConvert.DeserializeObject<Answer>(TextOfTheRoute())!;

        /// <summary>What a caller of GetSignedBlock is sent for the height not committed here.</summary>
        private static string TextOfTheRoute()
        {
            using var body = new System.IO.MemoryStream();
            var controller = new ValidatorController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            controller.HttpContext.Response.Body = body;
            controller.GetSignedBlock(H).Result!.ExecuteResultAsync(controller.ControllerContext).GetAwaiter().GetResult();
            Assert.Equal(body.Length, controller.Response.ContentLength);
            return System.Text.Encoding.UTF8.GetString(body.ToArray());
        }

        private bool SignedBySelf(string? text, string? signature) =>
            text != null && signature != null && SignatureService.VerifySignature(_casters[0].Address, text, signature);

        /// <summary>What was submitted for <paramref name="block"/> (a round left running by another test may post through the same client).</summary>
        private static IEnumerable<(string? Text, string? Signature)> TextsSent(SubmitCapture capture, Block block) =>
            capture.Submitted.Select(JObject.Parse).Where(b => (string?)b["BlockHash"] == block.Hash).Select(b => ((string?)b["Text"], (string?)b["Signature"]));

        [Fact]
        public async Task AtTheV2Height_TheV2TextIsSigned_AndEveryRouteServesTheStoredBytes_AcrossARestart()
        {
            using var state = new SigningRecordState();
            using var gate = AtTheV2Height();
            AttestationGuard.UseDatabaseStoreForTests();
            var capture = new SubmitCapture(_storedByIp);
            Globals.HttpClientFactory = capture;
            var a = NextBlock(3, 1_000);

            await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1);

            var (text, signature) = TextsSent(capture, a).Distinct().Single();
            Assert.Equal(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(H), H, a.Hash, a.Validator, a.PrevHash, a.Timestamp,
                AttestationV2.None, new List<GaveUpEntry>(), AttestationV2.None), Parsed(text));
            Assert.True(SignedBySelf(text, signature));
            Assert.All(capture.Submitted.Select(JObject.Parse).Where(b => (string?)b["BlockHash"] == a.Hash), b => Assert.Null(b["Proof"]));

            // The claim row on disk holds the text and the signature, and none of the fields it does not use.
            var row = DbContext.DB_Config!.GetCollection("rsrv_attestation_signed").FindById(H);
            var claim = row["Claims"].AsArray.Single().AsDocument;
            Assert.Equal(new[] { "Committee", "Hash", "PrevHash", "Released", "Signature", "Signer", "Text", "Time" }, claim.Keys.OrderBy(k => k, System.StringComparer.Ordinal));
            Assert.Equal((text, signature), (claim["Text"].AsString, claim["Signature"].AsString));

            // A restart: the publisher, the route and the attach serve the same bytes; nothing is signed again.
            AttestationGuard.ForgetMemoryForTests();
            capture.Submitted.Clear();
            await ConsensusAttestationPublisher.PublishLocalAsync(a);
            await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1);
            Assert.NotEmpty(TextsSent(capture, a));
            Assert.All(TextsSent(capture, a), sent => Assert.Equal((text, signature), sent));
            var answer = AnsweredByTheRoute();
            Assert.Equal((a.Hash, text, signature), (answer.Hash, answer.Text, answer.Signature));
            Assert.Null(answer.Proof);
        }

        [Fact]
        public async Task AtTheV2Height_AStopBetweenTheClaimAndItsSignature_SignsTheStoredTextLater()
        {
            using var state = new SigningRecordState();
            using var gate = AtTheV2Height();
            var store = AttestationGuard.ResetForTests();
            var capture = new SubmitCapture(_storedByIp);
            Globals.HttpClientFactory = capture;
            var a = NextBlock(3, 1_000);

            store.WritesLeft = 1;   // the claim is written; the node stops before its signature is
            Assert.False(await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1));
            Assert.Empty(TextsSent(capture, a));
            var claim = store.Load()!.Single().Claims!.Single();
            Assert.Null(claim.Signature);
            Assert.Equal(a.Hash, Parsed(claim.Text).Block);

            AttestationGuard.ForgetMemoryForTests();
            store.WritesLeft = null;
            var answer = AnsweredByTheRoute();
            Assert.Equal(claim.Text, answer.Text);                                      // the stored text, signed now
            Assert.True(SignedBySelf(answer.Text, answer.Signature));
            Assert.Equal(answer.Signature, store.Load()!.Single().Claims!.Single().Signature);

            await ConsensusAttestationPublisher.PublishLocalAsync(a);
            Assert.NotEmpty(TextsSent(capture, a));
            Assert.All(TextsSent(capture, a), sent => Assert.Equal((answer.Text, answer.Signature), sent));
        }

        [Fact]
        public async Task ABlockWhoseTimeIsNotBoundByItsHash_IsNotSignedAtTheV2Height_AndIsClaimedBelowIt()
        {
            using var state = new SigningRecordState();
            var a = NextBlock(3, 1_000);
            a.NumOfTx = 1;                                  // the count is not the block's transactions: its time is not bound
            a.Hash = a.GetBlockHash();
            Assert.False(AttestationGuard.TimeIsBound(a));

            using (AtTheV2Height())
            {
                a.PrevHash = _tip.Hash;
                a.Hash = a.GetBlockHash();
                Assert.False(await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1));
                Assert.Null(AttestationGuard.SignedAt(H));
                Assert.Null(AttestationGuard.SignFor(a, out var why));
                Assert.Contains("not bound", why);
            }
            Assert.True(AttestationGuard.TryClaim(a));     // below it, as before: claimed with no time
        }

        [Fact]
        public async Task AtTheV2Height_WithNoCommitteeOnTheChain_NoSecondBlockIsSigned_EvenOnceTheFirstIsReleased()
        {
            using var state = new SigningRecordState();
            using var gate = AtTheV2Height();
            var a = NextBlock(3, 1_000);
            await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1);
            Assert.Equal(AttestationV2.None, Parsed(AnsweredByTheRoute().Text).Committee);
            Assert.True(AttestationGuard.Release(H, a.Hash));

            var b = NextBlock(4, 2_000);
            Assert.False(await ConsensusCertificateHelper.TryAttachCertificateAsync(b, b.Validator, maxPollRounds: 1));
            Assert.Null(AttestationGuard.SignFor(b, out var why));
            Assert.Contains("committee", why);
            Assert.Equal(a.Hash, AttestationGuard.SignedAt(H));
        }

        [Fact]
        public async Task AtTheV2Height_StoredSignaturesAreServedWhileSilenced_ButNothingNewIsSigned()
        {
            using var state = new SigningRecordState();
            using var gate = AtTheV2Height();
            AttestationGuard.UseDatabaseStoreForTests();
            var capture = new SubmitCapture(_storedByIp);
            Globals.HttpClientFactory = capture;
            var a = NextBlock(3, 1_000);
            await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1);
            Assert.True(SignedBySelf(AnsweredByTheRoute().Text, AnsweredByTheRoute().Signature));

            var stored = AnsweredByTheRoute();

            // Silenced (as the operator's clear, or a restart floor, does): the signature already made is still served, byte
            // for byte, since serving it signs nothing; a block not yet signed here is not signed.
            Assert.Equal(H + 5, SigningRecord.Silence(H + 5, "a test"));
            capture.Submitted.Clear();
            await ConsensusAttestationPublisher.PublishLocalAsync(a);
            Assert.Contains((stored.Text, stored.Signature), TextsSent(capture, a));
            var answer = AnsweredByTheRoute();
            Assert.Equal((a.Hash, stored.Text, stored.Signature), (answer.Hash, answer.Text, answer.Signature));
            Assert.Null(AttestationGuard.SignFor(NextBlock(4, 2_000), out var why));
            Assert.Contains("silenced", why);

            // A node that starts with no record signs nothing until synced, the first block at a height included.
            Restart(withoutConfig: true);
            Globals.IsChainSynced = false;
            Globals.LastBlock = _tip;
            Assert.Null(AttestationGuard.SignFor(NextBlock(4, 2_000), out why));
            Assert.Contains("waiting to sync", why);
        }

        /// <summary>
        /// A stored signature belongs to the key that made it: after the operator switches this data folder to another
        /// validator key, the old key's signature is neither served under the new address nor built on.
        /// </summary>
        [Fact]
        public async Task AStoredSignature_IsNotServedUnderAnotherValidatorKey()
        {
            using var state = new SigningRecordState();
            using var gate = AtTheV2Height();
            AttestationGuard.UseDatabaseStoreForTests();
            Globals.HttpClientFactory = new SubmitCapture(_storedByIp);
            var a = NextBlock(3, 1_000);
            await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1);
            Assert.True(SignedBySelf(AnsweredByTheRoute().Text, AnsweredByTheRoute().Signature));

            var accounts = AccountData.GetAccounts();
            var oldAddress = _casters[0].Address;
            var old = accounts.FindOne(x => x.Address == oldAddress);
            old.IsValidating = false;
            accounts.UpdateSafe(old);
            var other = _casters[1];
            accounts.InsertSafe(new Account { Address = other.Address, PublicKey = other.Pub, PrivateKey = other.Key.secret.ToString("x"), IsValidating = true });
            Globals.ValidatorAddress = other.Address;

            Assert.Null(AttestationGuard.SignFor(a, out var why));
            Assert.Contains("another validator key", why);
            Assert.Null(AnsweredByTheRoute().Signature);
        }

        [Fact]
        public void TheV2SignerRefusesBelowTheV2Height_AndTheV1ClaimRefusesFromIt()
        {
            using var state = new SigningRecordState();
            using (new V2Gate(H + 1))
            {
                Assert.Null(AttestationGuard.SignFor(NextBlock(3, 1_000), out var why));
                Assert.Contains("V1", why);
            }
            using (AtTheV2Height())
            {
                var a = NextBlock(3, 1_000);
                Assert.False(AttestationGuard.TryClaim(a));
                Assert.False(AttestationGuard.TryClaim(H, a.Hash));
                Assert.Null(AttestationGuard.SignedAt(H));
            }
        }
    }
}
