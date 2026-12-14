using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Rule D spec 7.2 test 5, an election at the height: block X carries a valid emergency election E at h, block Z beside
    /// it carries nothing and is judged by G, the record before h. One node has stored X (the chain it holds carries E at
    /// h), another has not. Each block's committee, judges and certificate count are the same on both nodes; before, the
    /// node that stored X read E as Z's attestors and quorum and counted none of G's texts on Z. Below
    /// SlashableMessageV2Height that read is as it was.
    /// </summary>
    public partial class VreeElectionTests
    {
        [Fact]
        public void AnElectionAtTheHeight_ACompetingBlockThere_IsCountedTheSameOnANodeThatStoredTheElectionsBlock()
        {
            var priorV2 = Globals.SlashableMessageV2Height;
            var priorProof = Globals.ReleaseProofHeight;
            ConsensusMessageFormatter.UseGenesisForTests(new string('5', 64));
            try
            {
                _hashes[H] = new string('7', 64);   // a parent a V2 text can name
                StallAt(H, 400);
                Globals.SlashableMessageV2Height = H + 1;
                Globals.ReleaseProofHeight = H + 1;
                var election = Ratified(0);           // signed as at a V2 height (its payload names the chain)
                TheChainStartedAt(H);
                var h = H + 1;
                var x = ProducedBlock(_electors[10], Array.Empty<Member>(), election);
                var y = Beside(x, -2);
                var z = Beside(x, 1);
                Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(x));
                var g = _head.RecordHash.ToLowerInvariant();
                var e = election.RecordHash.ToLowerInvariant();
                var (a, b, s, d) = (_committee[0], _committee[1], _committee[2], _committee[3]);

                string Text(Block blk, string committee, params Block[] gaveUp) => AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(h), h,
                    blk.Hash, blk.Validator, blk.PrevHash, blk.Timestamp, committee, gaveUp.Select(o => new GaveUpEntry(o.Hash, o.Timestamp)).ToList(), AttestationV2.None));
                CasterAttestation Entry(Member m, string text, List<AttestationWitness>? proof = null) =>
                    new() { CasterAddress = m.Address, Signature = SignatureService.CreateSignature(text, m.Key, m.Pub), Timestamp = TimeUtil.GetTime(), Text = text, Proof = proof };
                AttestationWitness Witness(Member m, string text) => new() { CasterAddress = m.Address, Text = text, Signature = SignatureService.CreateSignature(text, m.Key, m.Pub) };

                x.ConsensusCertificate!.Attestations = Members(election).Take(3).Select(m => Entry(m, Text(x, e))).ToList();
                // s gave Y up on a's, b's and d's texts for Z, made after Y, and re-signed Z naming it.
                var proof = new[] { a, b, d }.Select(m => Witness(m, Text(z, g))).ToList();
                z.ConsensusCertificate = new ConsensusCertificate
                {
                    BlockHeight = h, BlockHash = z.Hash, WinnerAddress = z.Validator, PrevHash = z.PrevHash,
                    Attestations = new List<CasterAttestation> { Entry(a, Text(z, g)), Entry(b, Text(z, g)), Entry(s, Text(z, g, y), proof) },
                };

                (string, string, string, int, int, bool, int, bool) Read()
                {
                    ReleaseProof.Judges? judges;
                    using (ConsensusCertificateVerifier.JudgingFromV2(z))
                        judges = ReleaseProof.JudgesFor(z, AttestationV2.ExpectedFor(z)!.Committee);
                    return (AttestationV2.ExpectedFor(x)!.Committee, AttestationV2.ExpectedFor(z)!.Committee,
                        string.Join(",", judges?.Record.OrderBy(m => m, StringComparer.Ordinal) ?? Enumerable.Empty<string>()), judges?.Required ?? 0,
                        ForkChoiceUtility.CountValidCertWeight(z), ConsensusCertificateVerifier.VerifyOrNotRequired(z),
                        ForkChoiceUtility.CountValidCertWeight(x), ConsensusCertificateVerifier.VerifyOrNotRequired(x));
                }

                var without = Read();
                Assert.Equal((e, g), (without.Item1, without.Item2));
                Assert.Equal(string.Join(",", _committee.Select(m => m.Address).OrderBy(m => m, StringComparer.Ordinal)), without.Item3);
                Assert.Equal((3, 3, true, 3, true), (without.Item4, without.Item5, without.Item6, without.Item7, without.Item8));

                // This node stores X: its chain now carries E at h.
                x.Transactions ??= new List<Transaction>();
                BlockchainData.GetBlocks().Insert(x);
                DbContext.DB!.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain").Upsert(
                    new MembershipChain.ChainRow { Id = h, BlockHash = x.Hash, IsRun = false, Records = new List<CasterMembershipRecord> { election } });
                _blocks[h] = x;
                Globals.LastBlock = x;
                MembershipChain.ResetForTests();
                Assert.Equal(election.RecordHash, MembershipChain.RecordFor(h)!.RecordHash);

                Assert.Equal(without, Read());

                // The record a block judged at its own height is read against: from the V2 height the one before it, below
                // it as it was (the record the stored block carried).
                using (MembershipChain.Judging(z))
                    Assert.Equal(_head.RecordHash, CasterMembershipStore.GetForHeight(h)!.RecordHash);
                Globals.SlashableMessageV2Height = h + 1;
                using (MembershipChain.Judging(z))
                    Assert.Equal(election.RecordHash, CasterMembershipStore.GetForHeight(h)!.RecordHash);
            }
            finally
            {
                Globals.SlashableMessageV2Height = priorV2;
                Globals.ReleaseProofHeight = priorProof;
                ConsensusMessageFormatter.ForgetGenesisForTests();
            }
        }

        /// <summary>A block at <paramref name="block"/>'s height on its parent, carrying nothing, made <paramref name="seconds"/> from it.</summary>
        private Block Beside(Block block, long seconds)
        {
            var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<Block>(Newtonsoft.Json.JsonConvert.SerializeObject(block))!;
            copy.MembershipRecord = null;
            copy.ConsensusCertificate = null;
            copy.Timestamp += seconds;
            copy.Hash = copy.GetBlockHash();
            copy.ValidatorSignature = SignatureService.CreateSignature(copy.Hash, _electors[10].Key, _electors[10].Pub);
            return copy;
        }
    }
}
