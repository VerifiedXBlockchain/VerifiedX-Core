using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.Controllers;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using Answer = VerifiedXCore.Services.HeldClaimResolver.Answer;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block that two other casters signed and that lacks only this caster's signature is finished at once: their
    /// signatures were pushed here, the block is taken from one of them, checked itself, signed and committed. Five casters,
    /// three signatures needed; this node is caster 0.
    /// </summary>
    public partial class HeldClaimResolverTests
    {
        /// <summary>Certificates are required at the height, and no signature was heard there yet (the store is the process's own).</summary>
        private static IDisposable NothingHeardYet() { ConsensusAttestationStore.Prune(long.MaxValue); return CertificatesRequired(); }

        /// <summary>The height once more: nothing committed, signed or heard there.</summary>
        private void Again()
        {
            _committed.Clear();
            Globals.LastBlock = _tip;
            AttestationGuard.ResetForTests();
            ConsensusAttestationStore.Prune(long.MaxValue);
        }

        /// <summary>These casters' signatures over <paramref name="block"/> arrive at this node's own route.</summary>
        private void Pushed(Block block, params int[] by)
        {
            var controller = new ValidatorController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            foreach (var i in by)
                Assert.IsType<OkResult>(controller.SubmitAttestation(new SubmitAttestationRequest
                {
                    BlockHeight = H, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash, CasterAddress = _casters[i].Address, Signature = SignedBy(i, block),
                }).Result);
        }

        /// <summary>The casters answer as given, and who was asked is noted.</summary>
        private List<int> Asked(Dictionary<int, Answer?> byCaster)
        {
            var asked = new List<int>();
            PeersAnswer(byCaster);
            var answers = HeldClaimResolver.AskPeer;
            HeldClaimResolver.AskPeer = (peer, height) => { asked.Add(_casters.FindIndex(c => c.Address == peer.ValidatorAddress)); return answers(peer, height); };
            return asked;
        }

        /// <summary>A copy of the block that this node's validation refuses: the same hash, a fault where the hash does not reach.</summary>
        private static Block Spoiled(Block block)
        {
            var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<Block>(Newtonsoft.Json.JsonConvert.SerializeObject(block))!;
            copy.ValidatorSignature = "spoiled";
            Assert.Equal(block.Hash, copy.GetBlockHash());
            return copy;
        }

        private static void ValidationRefusesSpoiledCopies() => ConsensusCertificateHelper.TakesAtTip = b => Task.FromResult(b.ValidatorSignature != "spoiled");

        private void Finished(Block block)
        {
            var committed = Assert.Single(_committed);
            Assert.Equal(block.Hash, committed.Hash);
            Assert.NotEqual("spoiled", committed.ValidatorSignature);
            Assert.Equal(3, committed.ConsensusCertificate!.Attestations.Count(x => SignatureService.VerifySignature(x.CasterAddress, Message(block), x.Signature)));
            Assert.Equal(block.Hash, AttestationGuard.SignedAt(H));
        }

        private void NothingSigned()
        {
            Assert.Empty(_committed);
            Assert.Null(AttestationGuard.SignedAt(H));
        }

        [Fact]
        public async Task TwoSignaturesInHand_AFreeCasterFinishesTheBlock_ThoughTheCastersServeNoSignatureAnyMore()
        {
            using var required = NothingHeardYet();
            var a = NextBlock(3, 1_000);
            Pushed(a, 1, 2);
            // One of the two now says it signed nothing, and no caster's route serves a signature: both are in hand.
            PeersAnswer(new() { [1] = new Answer { Height = H }, [2] = Holding(2, a) });

            await HeldClaimResolver.FinishInHandAsync(H);

            Finished(a);
        }

        [Fact]
        public async Task OneSignatureInHand_IsLeftToTheRound_InACommitteeOfThreeToo()
        {
            using var required = NothingHeardYet();
            var a = NextBlock(3, 1_000);
            Pushed(a, 1);
            var asked = Asked(new() { [1] = Holding(1, a) });
            await HeldClaimResolver.FinishInHandAsync(H);

            // Two of three are needed: one caster's signature and this one's would do, and that caster would choose the block.
            CommitteeRecord(0, 1, 2);
            await HeldClaimResolver.FinishInHandAsync(H);
            Assert.Empty(asked);
            await HeldClaimResolver.ResolveAsync(H);

            NothingSigned();
        }

        [Theory]
        [InlineData(false)]   // the signatures were pushed here
        [InlineData(true)]    // no push arrived: they come with the casters' answers, from the third round
        public async Task EverySignersCopyIsTried_AndEachIsJudgedItself(bool pushesLost)
        {
            using var required = NothingHeardYet();
            ValidationRefusesSpoiledCopies();
            foreach (var spoiledBy in new[] { 1, 2 })
            {
                Again();
                var a = NextBlock(3, 1_000 + spoiledBy);
                Assert.Null(await ConsensusCertificateHelper.WhyNotSign(a));    // a sound copy passed here before: it says nothing of another
                if (!pushesLost) Pushed(a, 1, 2);
                PeersAnswer(new() { [spoiledBy] = Holding(spoiledBy, Spoiled(a)), [3 - spoiledBy] = Holding(3 - spoiledBy, a) });

                if (pushesLost) await HeldClaimResolver.ResolveAsync(H);
                else await HeldClaimResolver.FinishInHandAsync(H);

                Finished(a);
            }

            // Both copies refused: nothing is signed.
            Again();
            var b = NextBlock(3, 5_000);
            if (!pushesLost) Pushed(b, 1, 2);
            PeersAnswer(new() { [1] = Holding(1, Spoiled(b)), [2] = Holding(2, Spoiled(b)) });
            if (pushesLost) await HeldClaimResolver.ResolveAsync(H);
            else await HeldClaimResolver.FinishInHandAsync(H);
            NothingSigned();
        }

        [Fact]
        public async Task BeforeItSignsTheRoundsBlock_ACasterFinishesTheOneTwoOthersSigned()
        {
            using var required = NothingHeardYet();
            var (a, b) = (NextBlock(3, 1_000), NextBlock(4, 2_000));
            PeersAnswer(new() { [1] = Holding(1, a), [2] = Holding(2, a) });
            // The two signatures arrive while this caster checks the round's own block.
            ConsensusCertificateHelper.TakesAtTip = x => { if (x.Hash == b.Hash) Pushed(a, 1, 2); return Task.FromResult(true); };

            await ConsensusCertificateHelper.TryAttachCertificateAsync(b, b.Validator, maxPollRounds: 1);

            Finished(a);
        }

        [Fact]
        public async Task TwoBlocksWithTwoSignaturesEach_TheRoundsOwnIsSigned()
        {
            using var required = NothingHeardYet();
            var (a, b) = (NextBlock(3, 1_000), NextBlock(4, 2_000));
            Pushed(a, 1, 2);
            Pushed(b, 3, 4);
            var asked = Asked(new() { [1] = Holding(1, a), [2] = Holding(2, a), [3] = Holding(3, b), [4] = Holding(4, b) });

            Assert.True(await ConsensusCertificateHelper.TryAttachCertificateAsync(b, b.Validator, maxPollRounds: 1));   // complete from what is in hand

            Assert.Empty(asked);
            Assert.Equal(b.Hash, AttestationGuard.SignedAt(H));
            Assert.Equal(3, b.ConsensusCertificate!.Attestations.Count);
        }

        /// <summary>A caster that shows its own signature on a block of its choice gets no help; once an honest one signed it too, it is finished.</summary>
        [Fact]
        public async Task ALoneSignature_DoesNotHoldTheRoundsBlock_ASecondOneDoes()
        {
            using var required = NothingHeardYet();
            var (x, round) = (NextBlock(3, 1_000), NextBlock(4, 2_000));
            Pushed(x, 1);
            PeersAnswer(new() { [1] = Holding(1, x), [2] = Holding(2, x) });
            await ConsensusCertificateHelper.TryAttachCertificateAsync(round, round.Validator, maxPollRounds: 1);
            Assert.Equal(round.Hash, AttestationGuard.SignedAt(H));
            Assert.Empty(_committed);

            AttestationGuard.ResetForTests();
            Pushed(x, 2);
            await ConsensusCertificateHelper.TryAttachCertificateAsync(NextBlock(4, 2_000), round.Validator, maxPollRounds: 1);
            Finished(x);
        }

        [Fact]
        public async Task ASignatureTheBlocksCommitteeDoesNotCount_IsNotOneOfTheTwo()
        {
            using var required = NothingHeardYet();
            CommitteeRecord(0, 1, 3, 4);                                                  // caster 2 left; three of four are needed
            var a = NextBlock(3, 1_000);
            Pushed(a, 1, 2);
            PeersAnswer(new() { [1] = Holding(1, a), [2] = Holding(2, a) });
            await HeldClaimResolver.FinishInHandAsync(H);
            await HeldClaimResolver.ResolveAsync(H);
            NothingSigned();

            Pushed(a, 3);                                                                 // a member's: now two count
            await HeldClaimResolver.FinishInHandAsync(H);
            Finished(a);
        }

        [Fact]
        public async Task ACasterThatMayNotSignYetAfterARestart_AsksNobody_AndItsEarlierSignatureStillCounts()
        {
            using var required = NothingHeardYet();
            using var state = new SigningRecordState();
            var a = NextBlock(3, 1_000);
            Pushed(a, 1, 2);
            var asked = Asked(new() { [1] = Holding(1, a), [2] = Holding(2, a) });
            SigningRecord.Silence(H + 12, "restarted");
            await HeldClaimResolver.FinishInHandAsync(H);
            Assert.Empty(asked);
            await HeldClaimResolver.ResolveAsync(H);
            NothingSigned();

            // It signed the block before the restart: that signature completes it, and makes no new one.
            SigningRecord.ResetForTests();
            SignedThenRestarted(a);
            SigningRecord.Silence(H + 12, "restarted");
            await HeldClaimResolver.FinishInHandAsync(H);
            Finished(a);
        }

        [Fact]
        public async Task ACasterThatSignedAnotherBlock_OrAHeightWithoutCertificates_AsksNobody()
        {
            using var required = NothingHeardYet();
            var (a, b) = (NextBlock(3, 1_000), NextBlock(4, 2_000));
            Pushed(a, 1, 2);
            var asked = Asked(new() { [1] = Holding(1, a), [2] = Holding(2, a) });
            Globals.CertEnforceHeight = H + 1;
            await HeldClaimResolver.FinishInHandAsync(H);
            NothingSigned();

            Globals.CertEnforceHeight = H;
            Assert.True(AttestationGuard.TryClaim(b));
            await HeldClaimResolver.FinishInHandAsync(H);
            Assert.Empty(asked);
            Assert.Empty(_committed);
            Assert.Equal(b.Hash, AttestationGuard.SignedAt(H));
        }

        /// <summary>A caster that does not answer until the others have the signature keeps it from none of them.</summary>
        [Fact]
        public async Task ASignatureIsPushedToAllCastersAtOnce()
        {
            foreach (var silent in new[] { 1, 4 })   // wherever it stands in the list
            {
                AttestationGuard.ResetForTests();
                var routes = new OneWaits(_casters[silent].Ip, others: 3, own: _casters[0].Ip);
                Globals.HttpClientFactory = routes;
                await ConsensusCertificateHelper.TryAttachCertificateAsync(NextBlock(3, 1_000), maxPollRounds: 0);
                Assert.True(routes.AllHadItFirst, $"caster {silent} kept the signature from the others");
            }
        }

        /// <summary>The casters' SubmitAttestation routes: one gives its answer only once the others have the signature.</summary>
        private sealed class OneWaits : HttpMessageHandler, IHttpClientFactory
        {
            private readonly string _waiting, _own;
            private readonly CountdownEvent _others;
            public bool AllHadItFirst { get; private set; }
            public OneWaits(string waiting, int others, string own) => (_waiting, _others, _own) = (waiting, new CountdownEvent(others), own);
            public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.RequestUri!.Host == _waiting) AllHadItFirst = await Task.Run(() => _others.Wait(TimeSpan.FromSeconds(2)));
                else if (request.RequestUri.Host != _own) _others.Signal();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
            }
        }
    }
}
