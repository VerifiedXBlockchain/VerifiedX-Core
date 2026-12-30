using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A confirmed block another node sends keeps only the certificate entries that could count, as a staged or fetched
    /// block does: an entry that names no caster, or carries no signature, is dropped before the block is validated, so
    /// the tip this node keeps (and probes its electors with) holds none. The block is taken as before. A probe never
    /// carries such an entry either, whatever its certificate holds. Driven through both receive paths and
    /// VreeService.ProbeCertificate.
    /// </summary>
    [Collection("DbContextSequential")]
    public class RelayedCertificateTrimTests : MembershipChainTestBase
    {
        private List<V> Committee => Casters.Take(4).ToList();

        // The caster path takes each height once per process; every test here starts a chain at the same heights.
        private static readonly System.Reflection.FieldInfo AcceptedHeight =
            typeof(BlockcasterNode).GetField("_acceptedHeight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        public RelayedCertificateTrimTests()
        {
            AcceptedHeight.SetValue(null, -1L);
            ConsensusMessageFormatter.UseGenesisForTests(new string('9', 64));
        }

        public override void Dispose()
        {
            ConsensusMessageFormatter.ForgetGenesisForTests();
            AcceptedHeight.SetValue(null, -1L);
            base.Dispose();
        }

        private async Task StartTheChain(List<V>? members = null)
        {
            await Start();
            members ??= Committee;
            var anchor = Record(3, 50, "prev", members, "Promotion", members.Last().Address);
            Hold(anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { anchor })), false));
            Assert.True(MembershipChain.ActiveAt(Tip + 1));
        }

        /// <summary>The next block, certified by three of the four, with an entry that names nobody and one that is null in front.</summary>
        private Block WithBlankEntries()
        {
            var block = NextBlock(Committee.Take(3), null);
            block.ConsensusCertificate!.Attestations.InsertRange(0, new[]
            {
                new CasterAttestation { CasterAddress = null!, Signature = "sig" },
                null!,
                new CasterAttestation { CasterAddress = Committee[3].Address, Signature = "" },
            });
            return block;
        }

        private static List<string> Named(Block block) => block.ConsensusCertificate!.Attestations.Select(a => a.CasterAddress).ToList();

        private async Task TakesItTrimmed(System.Func<string, Task> receive, bool asCaster = false)
        {
            await StartTheChain();
            var block = WithBlankEntries();
            var tip = Tip;
            if (asCaster)
            {
                // A caster that took part in the round: the block is the one its casters agreed on.
                Globals.IsBlockCaster = true;
                Globals.CasterApprovedBlockHashDict[block.Height] = block.Hash;
            }

            try { await receive(JsonConvert.SerializeObject(block)); }
            finally { Globals.CasterApprovedBlockHashDict.TryRemove(block.Height, out _); }

            Assert.Equal(tip + 1, Tip);
            Assert.Equal(block.Hash, Globals.LastBlock.Hash);
            var counted = Committee.Take(3).Select(m => m.Address).ToList();
            Assert.Equal(counted, Named(Globals.LastBlock));
            Assert.Equal(counted, Named(BlockchainData.GetBlockByHeight(block.Height)!));

            // The probe goes with the certificate as kept: every entry names a caster and carries a signature.
            var probe = VreeService.ProbeCertificate(Globals.LastBlock)!;
            Assert.Same(Globals.LastBlock.ConsensusCertificate, probe);
            Assert.All(probe.Attestations, a => Assert.False(string.IsNullOrEmpty(a?.CasterAddress) || string.IsNullOrEmpty(a.Signature)));
        }

        [Fact]
        public Task AConfirmedBlockSentToACaster_IsTakenWithoutTheEntriesThatNameNobody() =>
            TakesItTrimmed(text => BlockcasterNode.ReceiveConfirmedBlock(text, "10.0.0.7"));

        [Fact]
        public Task AConfirmedBlockSentToACasterInTheRound_IsTakenWithoutTheEntriesThatNameNobody() =>
            TakesItTrimmed(text => BlockcasterNode.ReceiveConfirmedBlock(text, "10.0.0.7"), asCaster: true);

        [Fact]
        public Task AConfirmedBlockSentToAValidator_IsTakenWithoutTheEntriesThatNameNobody() =>
            TakesItTrimmed(text => ValidatorNode.ReceiveConfirmedBlock(text, "10.0.0.7"));

        [Fact]
        public async Task DirectValidation_StoresOnlyTheNamedSignedEntries()
        {
            await StartTheChain();
            var block = NextBlock(Committee.Take(3), null);
            var sent = Named(block);
            block.ConsensusCertificate!.Attestations.Add(new CasterAttestation { CasterAddress = Committee[3].Address, Signature = "" });

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            var stored = BlockchainData.GetBlockByHeight(block.Height)!;
            Assert.Equal(block.Hash, stored.Hash);
            Assert.Equal(sent, Named(stored));
            Assert.Equal(sent, Named(Globals.LastBlock));
            Assert.True(ConsensusCertificateVerifier.HasValidCertificate(stored));
        }

        /// <summary>A certificate with no entry too many or too long to store, but more than the committee has members: the committee's votes are kept.</summary>
        [Fact]
        public async Task DirectValidation_KeepsNoMoreEntriesThanTheCommitteeHasMembers()
        {
            await StartTheChain();
            var block = NextBlock(Committee.Take(3), null);
            var sent = Named(block);
            var other = NextBlock(Enumerable.Range(0, 40).Select(_ => NewKey()), null).ConsensusCertificate!.Attestations;
            block.ConsensusCertificate!.Attestations.InsertRange(0, other.Take(20));
            block.ConsensusCertificate.Attestations.AddRange(other.Skip(20));

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            foreach (var kept in new[] { Globals.LastBlock, BlockchainData.GetBlockByHeight(block.Height)! })
            {
                Assert.Equal(block.Hash, kept.Hash);
                Assert.Equal(sent, Named(kept));
                Assert.True(ConsensusCertificateVerifier.HasValidCertificate(kept));
            }
        }

        /// <summary>A vote for <paramref name="block"/> in the form of its height, by a member or anyone else; from the V2 height it may name a block given up.</summary>
        private static CasterAttestation Vote(V signer, Block block, bool namesAGivenUpBlock = false)
        {
            if (!ConsensusMessageFormatter.NamesTheChainAt(block.Height))
                return new CasterAttestation { CasterAddress = signer.Address, Signature = SignatureService.CreateSignature(
                    ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash), signer.Key, signer.Pub) };
            Assert.True(MembershipChain.TryCommitteeField(block, out var committee));
            var gaveUp = new List<GaveUpEntry>();
            if (namesAGivenUpBlock) gaveUp.Add(new GaveUpEntry(new string('3', 64), block.Timestamp - 1));
            var text = AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(block.Height), block.Height, block.Hash, block.Validator,
                block.PrevHash, block.Timestamp, committee, gaveUp, AttestationV2.None));
            return new CasterAttestation { CasterAddress = signer.Address, Signature = SignatureService.CreateSignature(text, signer.Key, signer.Pub), Text = text };
        }

        /// <summary>The next block of a chain of five casters, with these votes on it.</summary>
        private Block Voted(System.Func<Block, IEnumerable<CasterAttestation>> votes)
        {
            var block = NextBlock(System.Array.Empty<V>(), null);
            block.ConsensusCertificate!.Attestations = votes(block).ToList();
            return block;
        }

        /// <summary>
        /// Three of five casters voted, and whoever passed the block on added two entries more, so there are no more than the committee has
        /// members: names nobody knows, or the other two members with signatures that aren't theirs, with as many witnesses as an entry
        /// keeps. The three votes are stored, and nothing beside them.
        /// </summary>
        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        [InlineData(true, true, true)]
        public async Task EntriesAddedBesideAQuorum_AreNotStored(bool ofTheNewerForm, bool inAMembersName, bool first)
        {
            var prior = Globals.SlashableMessageV2Height;
            try
            {
                Globals.SlashableMessageV2Height = long.MaxValue;
                await StartTheChain(Casters);
                if (ofTheNewerForm) Globals.SlashableMessageV2Height = Tip + 1;
                var block = Voted(b => Casters.Take(3).Select(m => Vote(m, b)));
                var honest = JsonConvert.SerializeObject(block.ConsensusCertificate);
                var added = Enumerable.Range(0, 2).Select(i =>
                {
                    var entry = Vote(NewKey(), block, namesAGivenUpBlock: true);
                    entry.CasterAddress = inAMembersName ? Casters[3 + i].Address : new string((char)('a' + i), BlockStaging.MaxAttestationAddressChars);
                    entry.Proof = Enumerable.Range(0, AttestationV2.MaxProofWitnesses).Select(_ => new AttestationWitness
                    {
                        CasterAddress = new string('w', BlockStaging.MaxAttestationAddressChars), Text = new string('t', AttestationV2.MaxTextBytes),
                        Signature = new string('s', BlockStaging.MaxAttestationSignatureChars),
                    }).ToList();
                    return entry;
                }).ToList();
                var received = Relayed(block);
                received.ConsensusCertificate!.Attestations.InsertRange(first ? 0 : 3, added);
                Assert.Equal(5, received.ConsensusCertificate.Attestations.Count);

                Assert.True(await BlockValidatorService.ValidateBlock(received, false));

                foreach (var kept in new[] { Globals.LastBlock, BlockchainData.GetBlockByHeight(block.Height)! })
                {
                    Assert.Equal(block.Hash, kept.Hash);
                    Assert.Equal(honest, JsonConvert.SerializeObject(kept.ConsensusCertificate));
                    Assert.True(ConsensusCertificateVerifier.HasValidCertificate(kept));
                }
            }
            finally { Globals.SlashableMessageV2Height = prior; }
        }

        /// <summary>More of the committee voted than the block needs: all of their votes are stored, for one check of each beside what validation makes.</summary>
        [Theory]
        [InlineData(false, 3)]
        [InlineData(false, 4)]
        [InlineData(false, 5)]
        [InlineData(true, 3)]
        [InlineData(true, 4)]
        [InlineData(true, 5)]
        public async Task EveryVoteOfAnHonestCertificate_IsStored_ForOneCheckOfEachMember(bool ofTheNewerForm, int voted)
        {
            var prior = Globals.SlashableMessageV2Height;
            try
            {
                Globals.SlashableMessageV2Height = long.MaxValue;
                await StartTheChain(Casters);
                if (ofTheNewerForm) Globals.SlashableMessageV2Height = Tip + 1;
                var block = Voted(b => Casters.Take(voted).Select(m => Vote(m, b)));
                var honest = JsonConvert.SerializeObject(block.ConsensusCertificate);
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
                Assert.Equal(honest, JsonConvert.SerializeObject(Globals.LastBlock.ConsensusCertificate));
                var stored = BlockchainData.GetBlockByHeight(block.Height)!;
                Assert.Equal(honest, JsonConvert.SerializeObject(stored.ConsensusCertificate));
                Assert.True(ConsensusCertificateVerifier.HasValidCertificate(stored));

                var checks = new List<string>();
                SignatureService.BeforeVerifyOfForTests = address => { lock (checks) checks.Add(address); };
                using (MembershipChain.Judging(block)) BlockStaging.TrimStoredCertificate(block);
                Assert.Equal(voted == 3 ? new List<string>() : Casters.Take(voted).Select(m => m.Address), checks);
            }
            finally { SignatureService.BeforeVerifyOfForTests = null; Globals.SlashableMessageV2Height = prior; }
        }

        /// <summary>
        /// Votes this node can't count to a quorum, no more of them than the committee has members: they are stored as they came, since a
        /// certificate cut to fewer than the block needs would hold for nobody this node serves it to.
        /// </summary>
        [Fact]
        public async Task ACertificateThatDoesNotCountHere_IsLeftAsItIs()
        {
            await StartTheChain(Casters);
            var block = Voted(b => Casters.Take(2).Concat(new[] { NewKey(), NewKey() }).Select(m => Vote(m, b)));
            var sent = Named(block);
            using (MembershipChain.Judging(block)) BlockStaging.TrimStoredCertificate(block);
            Assert.Equal(sent, Named(block));
        }

        /// <summary>
        /// A node that is catching up takes older blocks without judging their certificates, and its own records may be older than the
        /// committee that signed one: a certificate of more members than it knows is stored as it came.
        /// </summary>
        [Fact]
        public async Task ANodeThatIsCatchingUp_KeepsTheCertificateOfALargerCommitteeThanItKnows()
        {
            var prior = Globals.CertEnforceHeight;
            try
            {
                await Start();
                Hold(Record(3, 50, "prev", Committee.Take(3), "Promotion", Committee[2].Address));
                Globals.CertEnforceHeight = 1;
                var block = NextBlock(Committee.Concat(new[] { NewKey(), NewKey() }), null);
                Assert.True(ConsensusCertificateVerifier.Required(block));
                Assert.Equal(3, ConsensusCertificateVerifier.AttestorSetFor(block).Count);
                Globals.IsChainSynced = false;

                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false, blockDownloads: true));
                Assert.Equal(6, Named(block).Count);
                Assert.Equal(Named(block), Named(BlockchainData.GetBlockByHeight(block.Height)!));
            }
            finally { Globals.CertEnforceHeight = prior; }
        }

        /// <summary>The key of a vote's signature may have more leading "1"s, which the verifier reads past: the vote is kept, in its short form.</summary>
        [Fact]
        public async Task DirectValidation_KeepsAVoteWithALongerSpellingOfItsKey_InItsShortForm()
        {
            var prior = (Globals.CanonicalSignatureHeight, Globals.SlashableMessageV2Height);
            try
            {
                Globals.CanonicalSignatureHeight = Globals.SlashableMessageV2Height = long.MaxValue;
                await StartTheChain();
                var block = NextBlock(Committee.Take(3), null);
                var votes = block.ConsensusCertificate!.Attestations;
                var (sent, short_) = (Named(block), votes.Select(a => a.Signature).ToList());
                votes[1].Signature = MembershipRecordFormTests.Lengthened(votes[1].Signature, 5_000);
                Assert.True(ConsensusCertificateVerifier.HasValidCertificate(block));

                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
                var stored = BlockchainData.GetBlockByHeight(block.Height)!;
                Assert.Equal(sent, Named(stored));
                Assert.Equal(short_, stored.ConsensusCertificate!.Attestations.Select(a => a.Signature));
                Assert.True(ConsensusCertificateVerifier.HasValidCertificate(stored));
            }
            finally { (Globals.CanonicalSignatureHeight, Globals.SlashableMessageV2Height) = prior; }
        }

        /// <summary>
        /// On a node that is catching up, below the height a download is asked for its certificate, nothing compares the block the certificate
        /// names, or how the producer's signature is spelled. Both are stored as a producer writes them.
        /// </summary>
        [Fact]
        public async Task TheStoredBlock_HasItsCertificateNameIt_AndItsProducersSignatureInItsShortForm()
        {
            var prior = (Globals.CanonicalSignatureHeight, Globals.DownloadCertificateHeight);
            try
            {
                Globals.CanonicalSignatureHeight = Globals.DownloadCertificateHeight = long.MaxValue;
                await StartTheChain();
                var block = NextBlock(Committee.Take(3), null);
                var sent = Relayed(block);
                Globals.IsChainSynced = false;
                var certificate = sent.ConsensusCertificate!;
                certificate.BlockHash = certificate.WinnerAddress = certificate.PrevHash = new string('t', 50_000);
                sent.ValidatorSignature = MembershipRecordFormTests.Lengthened(block.ValidatorSignature, 50_000);

                Assert.True(await BlockValidatorService.ValidateBlock(sent, false, blockDownloads: true));
                foreach (var kept in new[] { Globals.LastBlock, BlockchainData.GetBlockByHeight(block.Height)! })
                {
                    Assert.Equal(block.Hash, kept.GetBlockHash());
                    Assert.Equal(block.ValidatorSignature, kept.ValidatorSignature);
                    var own = kept.ConsensusCertificate!;
                    Assert.Equal((block.Hash, block.Validator, block.PrevHash), (own.BlockHash, own.WinnerAddress, own.PrevHash));
                    Assert.True(ConsensusCertificateVerifier.HasValidCertificate(kept));
                }
            }
            finally { (Globals.CanonicalSignatureHeight, Globals.DownloadCertificateHeight) = prior; }
        }

        [Fact]
        public async Task DirectValidation_KeepsTheEntryThatCountedBeforeTheFirstEntryRule()
        {
            var prior = (Globals.CertificateCheckBoundHeight, Globals.SlashableMessageV2Height);
            try
            {
                Globals.CertificateCheckBoundHeight = Globals.SlashableMessageV2Height = long.MaxValue;
                await StartTheChain();
                var block = NextBlock(Committee.Take(3), null);
                var signed = block.ConsensusCertificate!.Attestations.First();
                block.ConsensusCertificate.Attestations.Insert(0, new CasterAttestation
                    { CasterAddress = signed.CasterAddress, Signature = block.ConsensusCertificate.Attestations.Last().Signature });
                Assert.True(ConsensusCertificateVerifier.HasValidCertificate(block));
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
                var stored = BlockchainData.GetBlockByHeight(block.Height)!;
                Assert.True(ConsensusCertificateVerifier.HasValidCertificate(stored));
                Assert.Equal(signed.Signature, Assert.Single(stored.ConsensusCertificate!.Attestations.Where(a => a.CasterAddress == signed.CasterAddress)).Signature);
            }
            finally { (Globals.CertificateCheckBoundHeight, Globals.SlashableMessageV2Height) = prior; }
        }

        [Fact]
        public async Task DirectValidation_StoresTheSameQuorumInNodeFormForAnOlderBlock()
        {
            var prior = (Globals.CanonicalSignatureHeight, Globals.SlashableMessageV2Height);
            try
            {
                Globals.CanonicalSignatureHeight = Globals.SlashableMessageV2Height = long.MaxValue;
                await StartTheChain();
                var block = NextBlock(Committee.Take(3), null);
                var entries = block.ConsensusCertificate!.Attestations;
                var original = entries.Select(a => a.Signature).ToList();
                var addresses = Named(block);
                // Earlier blocks can have whitespace in the Base64 field. Only the stored copy needs the short form.
                entries[0].Signature = original[0].PadLeft(BlockStaging.MaxAttestationSignatureChars + 1);
                Assert.True(ConsensusCertificateVerifier.HasValidCertificate(block));
                var received = Relayed(block);
                var votes = received.ConsensusCertificate!.Attestations;
                Assert.True(await BlockValidatorService.ValidateBlock(received, false));
                Assert.Equal(entries[0].Signature, votes[0].Signature); // the watcher sees the signature as received
                foreach (var kept in new[] { Globals.LastBlock, BlockchainData.GetBlockByHeight(block.Height)! })
                {
                    Assert.Equal(block.Hash, kept.Hash);
                    Assert.Equal(addresses, Named(kept));
                    Assert.Equal(original, kept.ConsensusCertificate!.Attestations.Select(a => a.Signature));
                    Assert.True(ConsensusCertificateVerifier.HasValidCertificate(kept));
                }
            }
            finally { (Globals.CanonicalSignatureHeight, Globals.SlashableMessageV2Height) = prior; }
        }

        [Fact]
        public async Task AnHonestCertificate_IsTakenAsItWasSent()
        {
            await StartTheChain();
            var block = NextBlock(Committee, null);
            var sent = block.ConsensusCertificate!.Attestations.Select(a => (a.CasterAddress, a.Signature)).ToList();

            await BlockcasterNode.ReceiveConfirmedBlock(JsonConvert.SerializeObject(block), "10.0.0.7");

            Assert.Equal(block.Hash, Globals.LastBlock.Hash);
            Assert.Equal(sent, Globals.LastBlock.ConsensusCertificate!.Attestations.Select(a => (a.CasterAddress, a.Signature)).ToList());
        }

        [Fact]
        public void AProbe_LeavesOutEntriesWithNoAddressOrNoSignature_AndCarriesAnHonestCertificateAsItIs()
        {
            var block = new Block { Height = 10, Hash = "h", PrevHash = "p", Validator = "xV" };
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = 10, BlockHash = "h", WinnerAddress = "xV", PrevHash = "p",
                Attestations = new List<CasterAttestation>
                {
                    new() { CasterAddress = "xA", Signature = "sa" },
                    null!,
                    new() { CasterAddress = null!, Signature = "sn" },
                    new() { CasterAddress = "", Signature = "se" },
                    new() { CasterAddress = "xB", Signature = null! },
                    new() { CasterAddress = "xC", Signature = "sc" },
                },
            };

            var probe = VreeService.ProbeCertificate(block)!;
            Assert.Equal(new[] { "xA", "xC" }, probe.Attestations.Select(a => a.CasterAddress));
            Assert.Equal(("h", "xV", "p", 10L), (probe.BlockHash, probe.WinnerAddress, probe.PrevHash, probe.BlockHeight));
            Assert.Equal(6, block.ConsensusCertificate.Attestations.Count); // the stored certificate is not changed

            block.ConsensusCertificate.Attestations = new List<CasterAttestation> { null!, new() { CasterAddress = null!, Signature = "s" } };
            Assert.Null(VreeService.ProbeCertificate(block));

            var honest = new List<CasterAttestation> { new() { CasterAddress = "xA", Signature = "sa" }, new() { CasterAddress = "xC", Signature = "sc" } };
            block.ConsensusCertificate.Attestations = honest;
            Assert.Same(block.ConsensusCertificate, VreeService.ProbeCertificate(block));
        }

        [Fact]
        public void AProbe_LeavesOutWitnessesWithAMissingField_AndFillsTheCertificatesOwnFieldsFromTheBlock()
        {
            var good = new AttestationWitness { CasterAddress = "xW", Text = "t", Signature = "sw" };
            var block = new Block { Height = 10, Hash = "h", PrevHash = "p", Validator = "xV" };
            var entry = new CasterAttestation
            {
                CasterAddress = "xA", Signature = "sa", Text = "text",
                Proof = new List<AttestationWitness> { new() { CasterAddress = null!, Text = "t", Signature = "s" }, null!, good, new() { CasterAddress = "xW", Text = "", Signature = "s" } },
            };
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = 10, BlockHash = null!, WinnerAddress = "", PrevHash = null!,
                Attestations = new List<CasterAttestation> { entry, new() { CasterAddress = "xC", Signature = "sc" } },
            };

            var probe = VreeService.ProbeCertificate(block)!;
            Assert.Equal(("h", "xV", "p"), (probe.BlockHash, probe.WinnerAddress, probe.PrevHash));
            Assert.Equal(new[] { "xA", "xC" }, probe.Attestations.Select(a => a.CasterAddress));
            var sent = probe.Attestations[0];
            Assert.Equal(("xA", "sa", "text"), (sent.CasterAddress, sent.Signature, sent.Text));
            Assert.Equal(new[] { good }, sent.Proof);
            Assert.Equal(4, entry.Proof.Count); // the stored entry is not changed
        }
    }
}
