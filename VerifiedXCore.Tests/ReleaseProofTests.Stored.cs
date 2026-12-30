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
    /// stored block, the tip and what is made of them keep, for each block the vote names as given up, one proving witness of each other
    /// member. Whether a vote counts is the same with what is kept, on whatever way the block came and whatever members a node counts.
    /// </summary>
    public partial class ReleaseProofTests
    {
        public enum Way { Push, HeightSync, ToAValidator, ToACaster, OwnCertificate, Direct, CatchUp, ForkRepair }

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
                case Way.CatchUp:
                    // A caster pushes the block to this one, which is behind.
                    Globals.BlockCasters = new ConcurrentBag<Peers> { new() { PeerIP = "10.0.0.9", ValidatorAddress = _members[1].Address } };
                    var route = Route();
                    route.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.9");
                    await route.ReceiveCatchUpBlock(Relayed(sent));
                    return;
                case Way.ForkRepair:
                    // This node took another block at the height, and goes over to the branch of the one sent.
                    var other = At(1);
                    Certify(other, _members.Take(3).Select(m => Entry(m, Says(other))));
                    Assert.True(await Take(other));
                    NodeHttp.PeerHandlerForTests = new Serving(sent);
                    try { Assert.True(await ForkRecoveryUtility.ReorgToBranchAsync(sent.Height, sent.Hash, "10.0.0.1", "Stored")); }
                    finally
                    {
                        NodeHttp.PeerHandlerForTests = null;
                        Globals.CasterApprovedBlockHashDict.TryRemove(sent.Height, out _); // the repair approved it there
                    }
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
        [InlineData(Way.CatchUp, 3, 1, 'w')]
        [InlineData(Way.CatchUp, 5, 2, 'w')]
        [InlineData(Way.ForkRepair, 3, 1, 'w')]
        [InlineData(Way.ForkRepair, 5, 2, 'w')]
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
        /// came with, also on a node that counts other members than the one that kept them. No witness is kept twice, none beyond one of
        /// each member for each block, and keeping them again changes nothing.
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
                var kept = ReleaseProof.Proving(text, signer.Address, proof, judges, new());
                var which = $"case {i}: {gone.Count} of {size} gone, {need} needed for each of {text.GaveUp.Count}, {proof.Count} came, {kept?.Count} kept";
                Assert.True(counts == (kept != null), which);
                if (kept == null) { not++; continue; }
                proven++;
                List<(string, string, string)> Of(IEnumerable<AttestationWitness> list) => list.Select(w => (w.CasterAddress, w.Text, w.Signature)).ToList();
                Assert.True(ReleaseProof.Check(text, signer.Address, kept, judges), which);
                Assert.Equal(kept.Count, Of(kept).Distinct().Count());
                Assert.True(kept.Count <= text.GaveUp.Count * (size - 1), which);
                var verified = new Dictionary<(string, string, string), bool>();
                for (var counted = 0; counted < 1 << size; counted++)
                {
                    var there = all with { Countable = _members.Where((_, m) => (counted & 1 << m) != 0).Select(m => m.Address).ToHashSet(StringComparer.Ordinal) };
                    Assert.True(ReleaseProof.Check(text, signer.Address, proof, there, verified) == ReleaseProof.Check(text, signer.Address, kept, there, verified), $"{which}, members counted there {Convert.ToString(counted, 2)}");
                }
                Assert.Subset(Of(proof).ToHashSet(), Of(kept).ToHashSet());
                Assert.Equal(Of(kept), Of(ReleaseProof.Proving(text, signer.Address, kept, judges, new())!));
            }
            Assert.True(proven >= 20 && not >= 20, $"{proven} proven, {not} not");
        }

        /// <summary>
        /// A member that left, or was slashed, no longer counts here, so a block given up needs one witness less. A validator two blocks
        /// behind still counts that member and needs all three, the member's own among them: a probe of the tip gets the same answer from
        /// it with the certificate this node stored as with the one it received.
        /// </summary>
        [Theory]
        [InlineData(false, true, 1, 2, 3)]
        [InlineData(true, true, 1, 2, 3)]
        [InlineData(false, true, 1, 2, 4)]
        [InlineData(true, true, 1, 2, 4)]
        [InlineData(false, true, 1, 2, 3, 4)]
        [InlineData(true, true, 1, 2, 3, 4)]
        [InlineData(false, false, 1, 2)]
        [InlineData(true, false, 1, 2)]
        public async Task AValidatorBehind_AnswersAProbeTheSame_WithTheStoredCertificateAsWithTheOneReceived(bool slashed, bool taken, params int[] witnesses)
        {
            var prior = Globals.SlashBurnHeight;
            try
            {
                await StartTheChain(5);
                Globals.SlashBurnHeight = Tip + 1;
                Globals.FinalityVoteHeight = long.MaxValue;
                void Bond(V m, long left = 0) => ValidatorBondRows.Upsert(new ValidatorBondRow
                {
                    Address = m.Address, BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = slashed ? 0 : left, SlashedAtHeight = slashed && left > 0 ? left : null,
                });
                foreach (var m in _members) Bond(m);
                var behind = Tip;
                for (var i = 0; i < 2; i++)
                {
                    var block = At(1);
                    Certify(block, _members.Take(3).Select(m => Entry(m, Says(block))));
                    Assert.True(await Take(block));
                    if (i == 0) Bond(_members[4], Tip); // (what this block recorded)
                }
                var (x1, x2, z) = (At(1), At(3), At(6));
                Assert.Equal(1, Judges(z).Uncountable);
                Certify(z, _members.Take(3).Select(m => m != _members[0] ? Entry(m, Says(z)) : Entry(m, Says(z, null, (x1, x1.Timestamp), (x2, x2.Timestamp)),
                    Useless(3, 'w').Concat(witnesses.Select(i => Witness(_members[i], Says(z)))).ToList())));
                Assert.True(await Take(z));
                var stored = BlockchainData.GetBlockByHeight(z.Height)!;
                Assert.Equal(witnesses.Length, stored.ConsensusCertificate!.Attestations[0].Proof!.Count);

                Bond(_members[4]); // the validator behind has not applied the block that recorded it
                Assert.True(await BlockRollbackUtility.RollbackBlocksFast(3));
                Assert.Equal(behind, Tip);
                Assert.Equal(taken, ConsensusCertificateVerifier.HasValidProbeCertificate(Header(z)));
                Assert.Equal(taken, ConsensusCertificateVerifier.HasValidProbeCertificate(Header(stored)));
            }
            finally { Globals.SlashBurnHeight = prior; }
        }

        private static LiteDB.ILiteCollection<ValidatorBondRow> ValidatorBondRows => DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);

        public enum Others { SignedOnce, SignedFiveBlocks, SignedToFillIt }

        /// <summary>
        /// The most bytes one vote takes in the stored block, with useless witnesses in every place left: where the other four signed once at
        /// the height; where each signed five blocks in turn, and the vote names them so that each of a member's first four texts is the only
        /// one to prove one of them; and where all four signed the longest texts there are, only to fill it.
        /// </summary>
        [Theory]
        [InlineData(Others.SignedOnce, 'w', 3_500)]
        [InlineData(Others.SignedOnce, '語', 3_500)]
        [InlineData(Others.SignedFiveBlocks, 'w', 12_600)]
        [InlineData(Others.SignedFiveBlocks, '語', 12_600)]
        [InlineData(Others.SignedToFillIt, 'w', 17_800)]
        [InlineData(Others.SignedToFillIt, '語', 17_800)]
        public async Task TheLargestVote_TakesNoMoreThanItsWitnessesDo(Others others, char c, int most)
        {
            await StartTheChain(5);
            var blocks = Enumerable.Range(1, 5).Select(i => At(i)).ToList();
            var z = At(6);
            static string Hash(int i) => HashingService.GenerateHash("given up " + i).ToLowerInvariant();
            var named = others == Others.SignedFiveBlocks ? Enumerable.Range(1, 4).Select(i => (blocks[i].Hash, blocks[i - 1].Timestamp)).ToList()
                : Enumerable.Range(0, 4).Select(i => (Hash(i), blocks[0].Timestamp)).ToList();
            IEnumerable<string> TextsOf(V m) => others switch
            {
                Others.SignedOnce => new[] { Says(z) },
                Others.SignedFiveBlocks => Enumerable.Range(0, 4).Select(i => Says(blocks[i], null, blocks.Take(i).Select(b => (b, b.Timestamp)).ToArray())),
                _ => Enumerable.Range(0, 4).Select(i => AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(z.Height), z.Height, z.Hash, new string('W', 64), z.PrevHash,
                    long.MaxValue, Committee, Enumerable.Range(0, 4).Select(e => new GaveUpEntry(e == i ? Hash(9) : Hash(e), long.MaxValue - 1)).OrderBy(e => e.Hash, StringComparer.Ordinal).ToList(), Hash(8)))),
            };
            var proof = _members.Skip(1).SelectMany(m => TextsOf(m).Select(t => Witness(m, t))).ToList();
            var expected = others == Others.SignedOnce ? 4 : 16;
            Assert.Equal(expected, proof.Count);
            Certify(z, _members.Take(3).Select(m => Entry(m, m == _members[0] ? Says(z, null, named) : Says(z), m == _members[0] ? proof.Concat(Useless(20 - expected, c)).ToList() : null)));

            Assert.True(await Take(z));
            var stored = BlockchainData.GetBlockByHeight(z.Height)!.ConsensusCertificate!.Attestations[0];
            Assert.Equal(expected, stored.Proof!.Count);
            var bytes = Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(stored));
            Assert.True(bytes <= most, $"{others}: {bytes} bytes, longest text {stored.Proof.Max(w => w.Text.Length)}, longest signature {stored.Proof.Max(w => w.Signature.Length)}");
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
