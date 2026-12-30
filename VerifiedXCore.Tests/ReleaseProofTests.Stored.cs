using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a stored certificate keeps of a vote's witnesses. The verifier reads some and passes over the ones that prove nothing; the
    /// stored block, the tip and what is made of them keep, for each block the vote names as given up, only the witnesses that prove it.
    /// Whether a vote counts is the same with what is kept, on whatever way the block came.
    /// </summary>
    public partial class ReleaseProofTests
    {
        public enum Way { Push, HeightSync, ToAValidator, ToACaster, OwnCertificate, Direct }

        /// <summary>Witnesses that prove nothing, each as long as an entry keeps.</summary>
        private static IEnumerable<AttestationWitness> Useless(int count, char c) => Enumerable.Range(0, count).Select(_ => new AttestationWitness
        {
            CasterAddress = new string(c, BlockStaging.MaxAttestationAddressChars), Text = new string(c, AttestationV2.MaxTextBytes),
            Signature = new string(c, BlockStaging.MaxAttestationSignatureChars),
        });

        /// <summary>
        /// A block with <paramref name="votes"/> votes of the five casters. The first <paramref name="naming"/> name a block their signers
        /// gave up, and carry the texts of the last three, which prove it: none before or after them, or as many useless ones as are kept.
        /// </summary>
        private (VfxBlock Honest, VfxBlock Sent) Voted(int votes, int naming, char c)
        {
            var (x, z) = (At(2), At(6));
            var provers = _members.TakeLast(3).Select(m => Witness(m, Says(z))).OrderBy(w => w.CasterAddress, StringComparer.Ordinal).ToList();
            Certify(z, _members.Take(naming).Select(m => Entry(m, Says(z, null, (x, x.Timestamp)), provers.ToList()))
                .Concat(_members.TakeLast(votes - naming).Select(m => Entry(m, Says(z)))));
            var sent = Relayed(z);
            foreach (var vote in sent.ConsensusCertificate!.Attestations.Take(naming))
                vote.Proof = Useless(13, c).Concat(vote.Proof!).Concat(Useless(4, c)).ToList();
            return (z, sent);
        }

        /// <summary>Every caster but this node's own answers with the block it serves.</summary>
        private sealed class Serving : HttpMessageHandler
        {
            private readonly VfxBlock _block;
            public Serving(VfxBlock block) => _block = block;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var path = request.RequestUri!.AbsolutePath;
                var body = path.EndsWith("/GetBlockHeight") ? _block.Height.ToString()
                    : path.EndsWith($"/GetBlock/{_block.Height}") ? JsonConvert.SerializeObject(_block)
                    : path.EndsWith($"/GetBlockHash/{_block.Height}") ? JsonConvert.SerializeObject(new { _block.Hash, _block.Validator, _block.Height }) : "0";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/plain") });
            }
        }

        private async Task Arrives(VfxBlock sent, Way way)
        {
            Globals.BlockCasters = new ConcurrentBag<Peers>();
            typeof(BlockcasterNode).GetField("_acceptedHeight", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, -1L);
            switch (way)
            {
                case Way.Push:
                    var pushed = Relayed(sent);
                    Assert.True(BlockStaging.TryStageGossip(pushed, "10.0.0.9"));
                    await BlockValidatorService.ValidateBlocks();
                    return;
                case Way.HeightSync:
                    Globals.BlockCasters = new ConcurrentBag<Peers>(Enumerable.Range(1, 3).Select(i => new Peers { PeerIP = $"10.0.0.{i}", ValidatorAddress = _members[i].Address }));
                    NodeHttp.PeerHandlerForTests = new Serving(sent);
                    try { await BlockcasterNode.SyncHeightWithPeersAsync(); }
                    finally { NodeHttp.PeerHandlerForTests = null; }
                    return;
                case Way.ToAValidator:
                    await ValidatorNode.ReceiveConfirmedBlock(JsonConvert.SerializeObject(sent), "10.0.0.7");
                    return;
                case Way.ToACaster:
                    await BlockcasterNode.ReceiveConfirmedBlock(JsonConvert.SerializeObject(sent), "10.0.0.7");
                    return;
                case Way.OwnCertificate:
                    // This node's own block: its certificate is made of the votes the members sent it.
                    ConsensusAttestationStore.Prune(long.MaxValue);
                    foreach (var a in sent.ConsensusCertificate!.Attestations)
                        Route().SubmitAttestation(new SubmitAttestationRequest
                        {
                            BlockHeight = sent.Height, BlockHash = sent.Hash, WinnerAddress = sent.Validator, PrevHash = sent.PrevHash,
                            CasterAddress = a.CasterAddress, Signature = a.Signature, Text = a.Text, Proof = a.Proof,
                        });
                    var own = Relayed(sent);
                    own.ConsensusCertificate = null;
                    await ConsensusCertificateHelper.TryCompleteCertificateAsync(own);
                    Assert.Contains(own.ConsensusCertificate!.Attestations, a => a.Proof?.Count > 3);
                    Assert.True(await BlockValidatorService.ValidateBlock(own, false));
                    return;
                default:
                    Assert.True(await Take(sent));
                    return;
            }
        }

        private static string Json(VfxBlock block) => JsonConvert.SerializeObject(block.ConsensusCertificate);

        [Theory]
        [InlineData(Way.Push, 3, 1, 'w')]
        [InlineData(Way.Push, 5, 2, 'w')]
        [InlineData(Way.Push, 5, 2, '語')]
        [InlineData(Way.HeightSync, 3, 1, '語')]
        [InlineData(Way.HeightSync, 5, 2, '語')]
        [InlineData(Way.ToAValidator, 3, 1, '語')]
        [InlineData(Way.ToAValidator, 5, 2, '語')]
        [InlineData(Way.ToACaster, 3, 1, '語')]
        [InlineData(Way.ToACaster, 5, 2, '語')]
        [InlineData(Way.OwnCertificate, 3, 1, 'w')]
        [InlineData(Way.OwnCertificate, 5, 2, 'w')]
        [InlineData(Way.Direct, 3, 1, '語')]
        [InlineData(Way.Direct, 4, 1, 'w')]
        public async Task AStoredVote_KeepsOnlyTheWitnessesThatProveIt_HoweverTheBlockCame(Way way, int votes, int naming, char c)
        {
            await StartTheChain(5);
            var (honest, sent) = Voted(votes, naming, c);
            Assert.True(Encoding.UTF8.GetByteCount(Json(sent)) > Encoding.UTF8.GetByteCount(Json(honest)) + naming * 17 * 1_600);

            await Arrives(sent, way);

            var stored = BlockchainData.GetBlockByHeight(sent.Height)!;
            foreach (var kept in new[] { Globals.LastBlock, stored })
            {
                Assert.Equal(sent.Hash, kept.Hash);
                var of = honest.ConsensusCertificate!.Attestations.ToDictionary(a => a.CasterAddress);
                foreach (var vote in kept.ConsensusCertificate!.Attestations)
                    Assert.Equal(of[vote.CasterAddress].Proof?.Select(w => (w.CasterAddress, w.Text, w.Signature)), vote.Proof?.Select(w => (w.CasterAddress, w.Text, w.Signature)));
                if (way != Way.OwnCertificate) Assert.Equal(Json(honest).Length, Json(kept).Length); // (it stops at the quorum, and has times of its own)
                Assert.True(ConsensusCertificateVerifier.HasValidCertificate(kept));
                Assert.Equal(kept.ConsensusCertificate.Attestations.Count, ForkChoiceUtility.CountValidCertWeight(kept));
            }
            Assert.Contains(stored.ConsensusCertificate!.Attestations, a => a.Proof?.Count == 3);
        }

        /// <summary>The watcher of double votes is given the entries as they came, and an honest certificate is stored as it is.</summary>
        [Theory]
        [InlineData(3, 1)]
        [InlineData(5, 2)]
        public async Task TheEntriesReceived_AreLeftAsTheyCame_AndAnHonestCertificateIsStoredWhole(int votes, int naming)
        {
            await StartTheChain(5);
            var (_, sent) = Voted(votes, naming, 'w');
            var received = sent.ConsensusCertificate!.Attestations;
            var (list, asSent) = (received.ToList(), JsonConvert.SerializeObject(received));
            Assert.True(await BlockValidatorService.ValidateBlock(sent, false));
            Assert.Equal(list, received);
            Assert.Equal(asSent, JsonConvert.SerializeObject(received));
            Assert.NotEqual(asSent, JsonConvert.SerializeObject(Globals.LastBlock.ConsensusCertificate!.Attestations));

            var (honest, _) = Voted(votes, naming, 'w');
            var before = Json(honest);
            Assert.True(await BlockValidatorService.ValidateBlock(honest, false));
            Assert.Equal(before, Json(Globals.LastBlock));
            Assert.Equal(before, Json(BlockchainData.GetBlockByHeight(honest.Height)!));
        }

        /// <summary>A vote whose judges cannot be read, or whose witnesses do not prove what it names, is left as it is.</summary>
        [Fact]
        public async Task AVoteThatCannotBeJudged_OrIsNotProven_IsLeftAsItIs()
        {
            await StartTheChain(5);
            var (_, unread) = Voted(3, 1, 'w');
            var before = Json(unread);
            var from = Globals.ReleaseProofHeight;
            Globals.ReleaseProofHeight = long.MaxValue;
            BlockStaging.TrimStoredCertificate(unread);
            Globals.ReleaseProofHeight = from;
            Assert.Equal(before, Json(unread));

            var (_, unproven) = Voted(3, 1, 'w');
            var vote = unproven.ConsensusCertificate!.Attestations[0];
            vote.Proof!.RemoveAt(15); // one of the three that prove it
            before = Json(unproven);
            BlockStaging.TrimStoredCertificate(unproven);
            Assert.Equal(before, Json(unproven));
        }

        /// <summary>
        /// Any witnesses in any order, for one to four blocks given up: a vote counts with what is kept exactly when it counts with what it
        /// came with, no witness is kept twice or beyond what the proof takes, and keeping them again changes nothing.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task WhatIsKept_ProvesExactlyWhatTheWitnessesProved(int size)
        {
            await StartTheChain(size);
            var random = new Random(1011 + size);
            var blocks = Enumerable.Range(1, 6).Select(i => At(i)).ToList();
            var z = blocks[^1];
            var all = Judges(z);
            var pool = new List<AttestationWitness>();
            foreach (var m in _members.Append(NewKey()))
                foreach (var b in blocks.Skip(2))
                {
                    pool.Add(Witness(m, Says(b)));
                    pool.Add(Witness(m, Says(b, null, (blocks[0], blocks[0].Timestamp))));
                    pool.Add(Witness(m, Says(b), signedBy: _members[random.Next(size)])); // (its own, for one of them)
                }
            pool.AddRange(Useless(4, 'w'));
            var (proven, not) = (0, 0);
            for (var i = 0; i < 250; i++)
            {
                var signer = _members[random.Next(size)];
                var gone = _members.OrderBy(_ => random.Next()).Take(random.Next(4) == 0 ? 1 + random.Next(size) : 0).Select(m => m.Address).ToList();
                var judges = all with { Countable = all.Countable.Except(gone).ToHashSet(StringComparer.Ordinal) };
                var need = Math.Max(0, judges.Required - judges.Uncountable); // of witnesses for each block; none where the members gone are enough
                var gaveUp = blocks.Take(5).OrderBy(_ => random.Next()).Take(1 + random.Next(4)).Select(b => (b, b.Timestamp)).ToArray();
                var text = Parsed(Says(z, null, gaveUp));
                var proof = Enumerable.Range(0, random.Next(26)).Select(_ => pool[random.Next(pool.Count)]).ToList();

                var counts = ReleaseProof.Check(text, signer.Address, proof, judges);
                var kept = ReleaseProof.Needed(text, signer.Address, proof, judges, new());
                var which = $"case {i}: {gone.Count} of {size} gone, {need} needed for each of {text.GaveUp.Count}, {proof.Count} came, {kept?.Count} kept";
                Assert.True(counts == (kept != null), which);
                if (kept == null) { not++; continue; }
                proven++;
                List<(string, string, string)> Of(IEnumerable<AttestationWitness> list) => list.Select(w => (w.CasterAddress, w.Text, w.Signature)).ToList();
                Assert.True(ReleaseProof.Check(text, signer.Address, kept, judges), which);
                Assert.Equal(kept.Count, Of(kept).Distinct().Count());
                Assert.True(kept.Count <= text.GaveUp.Count * need, which);
                Assert.Subset(Of(proof).ToHashSet(), Of(kept).ToHashSet());
                Assert.Equal(Of(kept), Of(ReleaseProof.Needed(text, signer.Address, kept, judges, new())!));
            }
            Assert.True(proven >= 20 && not >= 20, $"{proven} proven, {not} not");
        }

        /// <summary>
        /// A caster probes with its tip. A validator refuses a whole probe over one text too long for its request, which three-byte
        /// characters are where this node counts characters: the tip is probed with what was stored, and that is taken. So is the block
        /// itself, served to a node that is catching up.
        /// </summary>
        [Fact]
        public async Task TheTip_IsTakenInAProbe_AndByANodeThatCatchesUp_WhateverWitnessesItCameWith()
        {
            await StartTheChain(5);
            var (_, sent) = Voted(5, 2, '語');
            await Arrives(sent, Way.HeightSync);
            var tip = Globals.LastBlock;
            Assert.Equal(sent.Hash, tip.Hash);

            using var server = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            async Task<HttpStatusCode> Probe(ConsensusCertificate certificate) => (await server.CreateClient().PostAsync("/valapi/validator/ProbeTip",
                new StringContent(JsonConvert.SerializeObject(new VreeProbe
                {
                    Height = tip.Height, Hash = tip.Hash, PrevHash = tip.PrevHash, Validator = tip.Validator, Version = tip.Version, Prober = _members[0].Address,
                    Certificate = certificate,
                }), Encoding.UTF8, "application/json"))).StatusCode;
            Assert.Equal(HttpStatusCode.BadRequest, await Probe(sent.ConsensusCertificate!));
            var probe = VreeService.ProbeCertificate(tip)!;
            Assert.Same(tip.ConsensusCertificate, probe);
            Assert.Equal(HttpStatusCode.OK, await Probe(probe));
            var header = Header(tip);
            header.ConsensusCertificate = probe;
            Assert.True(ConsensusCertificateVerifier.HasValidProbeCertificate(header));

            async Task<VfxBlock?> Served(VfxBlock block)
            {
                NodeHttp.PeerHandlerForTests = new Serving(block);
                try { return await ForkRecoveryUtility.FetchCommittedBlockAsync("10.0.0.1", block.Height); }
                finally { NodeHttp.PeerHandlerForTests = null; }
            }
            Assert.Null(await Served(sent));
            var served = await Served(BlockchainData.GetBlockByHeight(tip.Height)!);
            Assert.Equal(tip.Hash, served!.Hash);
            Assert.True(ConsensusCertificateVerifier.HasValidCertificate(served));
        }

        /// <summary>The most the stored copy costs: every vote of the committee names a block, with witnesses each of which has to be checked.</summary>
        [Theory]
        [InlineData(3, 48)]
        [InlineData(5, 85)]
        public async Task KeepingTheWitnesses_ChecksEachSignatureOnce(int votes, int most)
        {
            await StartTheChain(5);
            var (x, z) = (At(2), At(6));
            Certify(z, _members.Take(votes).Select(m =>
            {
                var others = _members.Where(o => o != m).ToList();
                var forged = Enumerable.Range(0, 13).Select(i => Witness(others[i % 3], Says(z), signedBy: NewKey())); // read first
                return Entry(m, Says(z, null, (x, x.Timestamp)), forged.Concat(others.Take(3).Select(o => Witness(o, Says(z)))).ToList());
            }));
            var honest = z.ConsensusCertificate!.Attestations.Select(a => a.CasterAddress).ToList();
            Assert.True(ConsensusCertificateVerifier.HasValidCertificate(z));
            var checks = 0;
            SignatureService.BeforeVerifyOfForTests = _ => Interlocked.Increment(ref checks);
            try { BlockStaging.TrimStoredCertificate(z); }
            finally { SignatureService.BeforeVerifyOfForTests = null; }
            Assert.Equal(honest, z.ConsensusCertificate.Attestations.Select(a => a.CasterAddress));
            Assert.All(z.ConsensusCertificate.Attestations, a => Assert.Equal(3, a.Proof!.Count));
            Assert.InRange(checks, votes, most);
            Assert.True(ConsensusCertificateVerifier.HasValidCertificate(z));
        }
    }
}
