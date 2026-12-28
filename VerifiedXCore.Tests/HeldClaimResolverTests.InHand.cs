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
        /// <summary>
        /// Certificates are required at the height, no signature was heard there yet (the store is the process's own), and a
        /// committed block is the tip.
        /// </summary>
        private IDisposable NothingHeardYet()
        {
            HeldClaimResolver.Commit = b => { _committed.Add(b); Globals.LastBlock = b; return Task.CompletedTask; };
            ConsensusAttestationStore.Prune(long.MaxValue);
            HeldClaimResolver.ForgetWhoWasAskedForTests();
            return CertificatesRequired();
        }

        /// <summary>The height once more: nothing committed, signed or heard there.</summary>
        private void Again()
        {
            _committed.Clear();
            Globals.LastBlock = _tip;
            AttestationGuard.ResetForTests();
            ConsensusAttestationStore.Prune(long.MaxValue);
            HeldClaimResolver.ForgetWhoWasAskedForTests();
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
            HeldClaimResolver.AskPeer = (peer, height, within) => { asked.Add(_casters.FindIndex(c => c.Address == peer.ValidatorAddress)); return answers(peer, height, within); };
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
            PeersAnswer(new() { [1] = Holding(1, a), [2] = Holding(2, a), [3] = Holding(3, a) });
            await HeldClaimResolver.FinishInHandAsync(H);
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

        /// <summary>
        /// One of the two pushes signatures over other blocks while this caster signs, until its own over this one has left the
        /// store: the two were in hand when this caster signed, and the block is finished on them.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]    // no push had arrived: the two came with the casters' answers
        public async Task ASignerThatTakesItsSignatureBackOnceThisCasterSigned_DoesNotLeaveTheBlockHalfSigned(bool pushesLost)
        {
            using var required = NothingHeardYet();
            var a = NextBlock(3, 1_000);
            if (!pushesLost) Pushed(a, 1, 2);
            PeersAnswer(new() { [1] = Holding(1, a), [2] = pushesLost ? Holding(2, a) : new Answer { Height = H } });
            var others = Enumerable.Range(0, 8).Select(n => NextBlock(4, 9_000 + n)).ToList();
            Globals.HttpClientFactory = new OnPush(_casters[2].Ip, () => others.ForEach(b => Pushed(b, 2)));

            if (pushesLost) await HeldClaimResolver.ResolveAsync(H);
            else await HeldClaimResolver.FinishInHandAsync(H);

            Assert.Empty(ConsensusAttestationStore.GetForHeight(H, a.Hash).Where(x => x.CasterAddress == _casters[2].Address));
            Finished(a);
        }

        /// <summary>The casters' routes, answering nothing; <c>then</c> happens when one is given a signature.</summary>
        private sealed class OnPush : HttpMessageHandler, IHttpClientFactory
        {
            private readonly string _caster;
            private readonly Action _then;
            public OnPush(string caster, Action then) => (_caster, _then) = (caster, then);
            public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.RequestUri!.Host == _caster && request.RequestUri.AbsolutePath.Contains("SubmitAttestation")) _then();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
            }
        }

        /// <summary>A signature that does not count makes nobody ask for the block this caster holds and is about to sign.</summary>
        [Fact]
        public async Task TheBlockAboutToBeSigned_IsAskedOfNobody_WhateverItsSignaturesCountFor()
        {
            using var required = NothingHeardYet();
            CommitteeRecord(0, 1, 3, 4);
            var round = NextBlock(3, 1_000);
            Pushed(round, 1, 2);                                                          // caster 2 is not of the committee
            var asked = Asked(new() { [1] = Holding(1, round), [2] = Holding(2, round) });
            await ConsensusCertificateHelper.TryAttachCertificateAsync(round, round.Validator, maxPollRounds: 0);
            Assert.Empty(asked);
            Assert.Equal(round.Hash, AttestationGuard.SignedAt(H));
        }

        /// <summary>
        /// One signer never answers: the other's copy is taken as it comes. When neither gives a copy that will do, in whatever way,
        /// neither is asked again before the round's own block is signed.
        /// </summary>
        [Fact]
        public async Task TheSignersAreAskedAtOnce_AndLeftAloneForAWhileWhenThatDidNotFinishTheBlock()
        {
            using var required = NothingHeardYet();
            foreach (var silent in new[] { 1, 2 })
            {
                Again();
                var a = NextBlock(3, 1_000 + silent);
                Pushed(a, 1, 2);
                HeldClaimResolver.AskPeer = (peer, _, _) => peer.ValidatorAddress == _casters[silent].Address
                    ? new TaskCompletionSource<Answer?>().Task : Task.FromResult<Answer?>(Holding(3 - silent, a));
                await HeldClaimResolver.FinishInHandAsync(H).WaitAsync(TimeSpan.FromSeconds(20));
                Finished(a);
            }

            Again();
            Pushed(NextBlock(3, 1_000), 1, 2);
            var asked = Asked(new() { [1] = null, [2] = new Answer { Height = H } });
            await HeldClaimResolver.FinishInHandAsync(H);
            Assert.Equal(new[] { 1, 2 }, asked.OrderBy(i => i));
            var round = NextBlock(4, 2_000);
            await ConsensusCertificateHelper.TryAttachCertificateAsync(round, round.Validator, maxPollRounds: 0);
            Assert.Equal(2, asked.Count);
            Assert.Equal(round.Hash, AttestationGuard.SignedAt(H));
        }

        /// <summary>The height is committed from elsewhere, or the tip replaced, while a signer is asked: the wait ends, and nothing is signed off the tip.</summary>
        [Fact]
        public async Task TheTipMovesWhileTheSignersAreAsked_NothingIsSigned()
        {
            using var required = NothingHeardYet();
            var (a, round) = (NextBlock(3, 1_000), NextBlock(4, 2_000));
            Pushed(a, 1, 2);
            HeldClaimResolver.AskPeer = (_, _, _) => { Globals.LastBlock = round; return new TaskCompletionSource<Answer?>().Task; };
            Assert.True(await HeldClaimResolver.FinishInHandAsync(H).WaitAsync(TimeSpan.FromSeconds(20)));

            Globals.LastBlock = _tip;
            HeldClaimResolver.ForgetWhoWasAskedForTests();
            HeldClaimResolver.AskPeer = (_, height, _) =>
            {
                Globals.LastBlock = new Block { Height = Tip, Hash = "another-51143", PrevHash = "tip-51142", Transactions = new List<Transaction>() };
                return Task.FromResult<Answer?>(new Answer { Height = height });
            };
            Assert.False(await ConsensusCertificateHelper.TryAttachCertificateAsync(round, round.Validator, maxPollRounds: 0));
            NothingSigned();
        }

        /// <summary>
        /// A block signed here can be read by the casters it is passed on to, whatever its producer put where the hash does not
        /// reach: a text as long as a reader takes can be three times as long when it is written again. Every text of a block
        /// and its certificate is tried.
        /// </summary>
        [Fact]
        public void ASignedBlock_IsPassedOnSoThatTheOthersCanReadIt()
        {
            const string mark = "@@long@@";
            var grows = "x" + new string('\u0085', 32_700) + "x";
            var tried = new List<string>();
            var time = 1_000;
            foreach (var (name, set) in Texts())
            {
                AttestationGuard.ResetForTests();
                var block = NextBlock(3, time++);
                block.ConsensusCertificate = new ConsensusCertificate { BlockHeight = H, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash };
                block.Transactions.Add(new Transaction { FromAddress = "Coinbase_BlkRwd", ToAddress = block.Validator, Hash = "00", Signature = "COINBASE_TX" });
                block.NumOfTx = 1;
                block.MerkleRoot = block.MerkleRootOf();
                block.Hash = block.GetBlockHash();
                set(block, mark);
                if (!Utilities.ProofUtility.IsWholeCopy(block, out _)) continue;          // the hash covers this text
                var served = Newtonsoft.Json.JsonConvert.SerializeObject(block).Replace(mark, grows);
                Assert.Null(Utilities.ProofUtility.ServedBlockRefusal(served));          // a caster takes it from the producer
                Assert.True(AttestationGuard.TryClaim(Newtonsoft.Json.JsonConvert.DeserializeObject<Block>(served)!), name);

                var answer = System.Text.Encoding.UTF8.GetString(HeldClaimResolver.OwnText(H));
                Assert.True(Utilities.BoundedJson.Refusal(answer, Utilities.BoundedJson.ValidatorApi, typeof(Answer)) is null, name);
                Assert.Equal(block.Hash, Newtonsoft.Json.JsonConvert.DeserializeObject<Answer>(answer)!.Block!.GetBlockHash());
                tried.Add(name);
            }
            foreach (var name in new[] { "StateRoot", "AdjudicatorSignature", "ConsensusCertificate.BlockHash", "ConsensusCertificate.WinnerAddress", "Transaction.Signature" })
                Assert.Contains(name, tried);

            static IEnumerable<(string Name, Action<Block, string> Set)> Texts()
            {
                static IEnumerable<System.Reflection.PropertyInfo> Of(Type type) => type.GetProperties().Where(p => p.PropertyType == typeof(string) && p.CanWrite);
                // Its producer's signature is outside the hash too, and checked: a copy with another one is no block of its producer's.
                foreach (var p in Of(typeof(Block)).Where(p => p.Name != nameof(Block.ValidatorSignature))) yield return (p.Name, (b, text) => p.SetValue(b, text));
                foreach (var p in Of(typeof(ConsensusCertificate))) yield return ("ConsensusCertificate." + p.Name, (b, text) => p.SetValue(b.ConsensusCertificate, text));
                yield return ("Transaction.Signature", (b, text) => b.Transactions[0].Signature = text);
            }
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
