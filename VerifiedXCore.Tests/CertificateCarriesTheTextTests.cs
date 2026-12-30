using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using VerifiedXCore.Controllers;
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
    /// From Globals.SlashableMessageV2Height a certificate's entries carry the exact text each caster signed, and every place
    /// that counts attestations reads that text: it parses it, compares it with what this node knows of the block (chain at
    /// the height, height, hash, producer, parent, time, committee field, no digest) and verifies the signature over the
    /// carried bytes. No text is rebuilt. An entry without its text never counts. A text naming blocks given up at the height
    /// counts below ReleaseProofHeight (the fallback) and not from it, and never under the committee field '-'.
    ///
    /// One certificate is driven through every path that counts one (block validation, fork choice weight, the election
    /// probe and its trim, the certificate attach, the top-up, a caster's admission of a gossiped block through the majority
    /// poll, the SubmitAttestation route and the held-claim answers) and gives the same count on each, for committees of
    /// three to five. Below the V2 height nothing changes.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CertificateCarriesTheTextTests : MembershipChainTestBase
    {
        private readonly long _priorV2 = Globals.SlashableMessageV2Height;
        private readonly long _priorProof = Globals.ReleaseProofHeight;
        private readonly string _genesis = new string('6', 64);
        private CasterMembershipRecord _anchor = null!;
        private List<V> _members = new();
        private int _bump;

        public CertificateCarriesTheTextTests()
        {
            ConsensusMessageFormatter.UseGenesisForTests(_genesis);
            ConsensusAttestationStore.Prune(long.MaxValue);   // attestations other tests left at these heights
        }

        public override void Dispose()
        {
            Globals.SlashableMessageV2Height = _priorV2;
            Globals.ReleaseProofHeight = _priorProof;
            ConsensusMessageFormatter.ForgetGenesisForTests();
            base.Dispose();
        }

        /// <summary>The membership chain has started from a record of <paramref name="size"/> casters; they are the block's attestors.</summary>
        private async Task StartTheChain(int size)
        {
            await Start();
            _members = Casters.Take(size).ToList();
            _anchor = Record(3, 50, "prev", _members, "Promotion", _members.Last().Address);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));
            Assert.True(MembershipChain.ActiveAt(Tip + 1));
            // The members are this node's casters (the submit route takes their attestations), reachable at no address.
            Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(_members.Select(m => new Peers { ValidatorAddress = m.Address, PeerIP = "" }));
            Globals.CertEnforceHeight = Tip + 1;
        }

        private static async Task<bool> Take(VfxBlock block) => await BlockValidatorService.ValidateBlock(Relayed(block), false);

        private int Quorum => ConsensusQuorum.Required(_members.Count);

        /// <summary>The next block, made one second apart from any other this test made at the height, so each has its own hash.</summary>
        private VfxBlock Fresh()
        {
            var block = NextBlock(null, null);
            block.Timestamp = Math.Max(block.Timestamp, Globals.LastBlock.Timestamp) + (++_bump);
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producer.Key, Producer.Pub);
            Assert.True(AttestationGuard.TimeIsBound(block));
            return block;
        }

        // ── Entries ─────────────────────────────────────────────────────────────────────────────────

        public enum Entry
        {
            Valid, NoText, OtherEpoch, OtherHeight, OtherHash, OtherWinner, OtherPrev, OtherTime, OtherCommittee, WithDigest,
            /// <summary>The text is right, the signature is over another (a rebuilt) text.</summary>
            SignedOverARebuiltText,
            /// <summary>Signed over the six-field V2 form, carried as the text.</summary>
            SixFieldForm,
            /// <summary>Names a block given up at the height, at a time before this one's: the fallback counts it below ReleaseProofHeight.</summary>
            NamedResign,
            /// <summary>The same, with ReleaseProofHeight at the block's height.</summary>
            NamedResignFromTheProofHeight,
        }

        private static readonly string Other = new('3', 64);

        private string Text(VfxBlock b, Entry kind)
        {
            var chain = ConsensusMessageFormatter.ChainIdAt(b.Height);
            var gaveUp = new List<GaveUpEntry>();
            if (kind is Entry.NamedResign or Entry.NamedResignFromTheProofHeight)
                gaveUp.Add(new GaveUpEntry(Other, b.Timestamp - 1));
            return AttestationV2.Build(new AttestationV2Fields(
                kind == Entry.OtherEpoch ? chain[..chain.LastIndexOf(':')] + ":1" : chain,
                kind == Entry.OtherHeight ? b.Height + 1 : b.Height,
                kind == Entry.OtherHash ? Other : b.Hash,
                kind == Entry.OtherWinner ? Casters[4].Address : b.Validator,
                kind == Entry.OtherPrev ? Other : b.PrevHash,
                kind == Entry.OtherTime ? b.Timestamp + 1 : b.Timestamp,
                kind == Entry.OtherCommittee ? Other : _anchor.RecordHash.ToLowerInvariant(),
                gaveUp,
                kind == Entry.WithDigest ? Other : AttestationV2.None));
        }

        /// <summary>The six-field form that named the chain before the ten-field text; nothing in the node builds it any more.</summary>
        private static string SixField(VfxBlock b) =>
            $"VFX_ATTEST_V2|{ConsensusMessageFormatter.ChainId}|{b.Height}|{b.Hash.ToLowerInvariant()}|{b.Validator}|{b.PrevHash.ToLowerInvariant()}";

        private CasterAttestation Attest(V m, VfxBlock b, Entry kind)
        {
            var text = kind == Entry.SixFieldForm ? SixField(b) : Text(b, kind);
            var signed = kind == Entry.SignedOverARebuiltText ? SixField(b) : text;
            return new CasterAttestation
            {
                CasterAddress = m.Address, Timestamp = TimeUtil.GetTime(), Signature = SignatureService.CreateSignature(signed, m.Key, m.Pub),
                Text = kind == Entry.NoText ? null : text,
            };
        }

        private static bool Counts(Entry kind) => kind is Entry.Valid or Entry.NamedResign;

        /// <summary>A quorum's worth of entries: all but the last member's are valid, the last is <paramref name="kind"/>.</summary>
        private void Certify(VfxBlock b, Entry kind)
        {
            var q = Quorum;
            b.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = b.Height, BlockHash = b.Hash, WinnerAddress = b.Validator, PrevHash = b.PrevHash,
                Attestations = _members.Take(q - 1).Select(m => Attest(m, b, Entry.Valid)).Append(Attest(_members[q - 1], b, kind)).ToList(),
            };
        }

        private static ValidatorController Route() => new() { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        private static SubmitAttestationRequest Submitted(VfxBlock b, CasterAttestation a) => new()
        {
            BlockHeight = b.Height, BlockHash = b.Hash, WinnerAddress = b.Validator, PrevHash = b.PrevHash,
            CasterAddress = a.CasterAddress, Signature = a.Signature, Text = a.Text, Proof = a.Proof,
        };

        private static VfxBlock Header(VfxBlock b) => new()
        {
            Height = b.Height, Hash = b.Hash, PrevHash = b.PrevHash, Validator = b.Validator, Version = b.Version, ConsensusCertificate = b.ConsensusCertificate,
        };

        private static VfxBlock WithoutCertificate(VfxBlock b)
        {
            var copy = Relayed(b);
            copy.ConsensusCertificate = null;
            return copy;
        }

        /// <summary>
        /// The count each path gives <paramref name="b"/>'s certificate: exact where the path counts every entry, else the
        /// path's verdict (a quorum or not) as the count it stopped at. Block validation goes last, as it commits the block.
        /// </summary>
        private async Task<Dictionary<string, int>> CountsOnEveryPath(VfxBlock b)
        {
            var q = Quorum;
            int Verdict(bool ok) => ok ? q : q - 1;
            var entries = b.ConsensusCertificate!.Attestations;
            var counts = new Dictionary<string, int>();

            counts["fork choice weight"] = ForkChoiceUtility.CountValidCertWeight(b);

            var trimmed = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            ConsensusCertificateVerifier.CountAttestationsAsAt(b, entries, int.MaxValue, trimmed);
            counts["election probe trim"] = trimmed.Count;
            counts["election probe"] = Verdict(ConsensusCertificateVerifier.HasValidProbeCertificate(Header(b)));
            counts["election adoption (VerifyOrNotRequired)"] = Verdict(ConsensusCertificateVerifier.VerifyOrNotRequired(b));
            counts["attach (carried certificate)"] = Verdict(await ConsensusCertificateHelper.TryAttachCertificateAsync(Relayed(b), b.Validator, maxPollRounds: 0));

            var proven = entries.Count(a => HeldClaimResolver.Proven(a.CasterAddress, new HeldClaimResolver.Answer
            {
                Height = b.Height, Hash = b.Hash, Block = b, Signature = a.Signature, Text = a.Text, Proof = a.Proof,
            }, b.Height, Globals.LastBlock) == b.Hash);
            counts["held-claim answers (Proven)"] = proven;

            // The route keeps what it can judge without the block; the collectors count what the store holds.
            foreach (var a in entries)
                Route().SubmitAttestation(Submitted(b, a));
            var stored = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            ConsensusCertificateVerifier.CountAttestationsAsAt(b, ConsensusAttestationStore.GetForHeight(b.Height, b.Hash), int.MaxValue, stored);
            counts["SubmitAttestation, then the store"] = stored.Count;
            counts["majority poll (blockcaster acceptance)"] = Verdict(await ConsensusCertificateHelper.TryGetMajorityAttestationsAsync(b, maxPollRounds: 0));
            var topped = WithoutCertificate(b);
            await ConsensusCertificateHelper.TryCompleteCertificateAsync(topped);
            counts["top-up from the store"] = topped.ConsensusCertificate?.Attestations.Count ?? q - 1;

            counts["block validation"] = Verdict(await Take(b));
            return counts;
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task AtTheV2Height_OneCertificate_GetsOneCountOnEveryPath(int size)
        {
            await StartTheChain(size);
            Globals.SlashableMessageV2Height = Tip + 1;
            foreach (var kind in Enum.GetValues<Entry>())
            {
                var b = Fresh();
                Certify(b, kind);
                var expected = Counts(kind) ? Quorum : Quorum - 1;
                if (kind == Entry.NamedResignFromTheProofHeight) Globals.ReleaseProofHeight = b.Height;
                try
                {
                    var counts = await CountsOnEveryPath(b);
                    // The probe carries the tip's header without its time, so it reads the time from the texts (rule D spec 3.5).
                    if (kind == Entry.OtherTime)
                        Assert.Equal(Quorum, counts.Remove("election probe", out var probe) ? probe : -1);
                    Assert.True(counts.Values.All(c => c == expected),
                        $"{kind}, committee of {size}: expected {expected} on every path, got " + string.Join("; ", counts.Select(kv => $"{kv.Key} {kv.Value}")));
                }
                finally { Globals.ReleaseProofHeight = _priorProof; }
                Assert.Equal(Counts(kind) ? b.Height : b.Height - 1, Tip);
            }
        }

        /// <summary>
        /// The ejected seats' removal (VerifiedXCore.Bitcoin.Services.BaseSignerSetPolicy.EjectedForRemovalAt) needs a block above the ejection that carries a
        /// valid V2 certificate, read back from the store when the ejection is 30 to 60 blocks under the tip. The real check
        /// (VerifiedXCore.Bitcoin.Services.BaseSignerSetPolicy.HasValidV2Certificate, no seam) gives a stored block at every one of those depths the answer
        /// block validation gave it, and a stored certificate one attestation short is refused.
        /// </summary>
        [Fact]
        public async Task AStoredBlock30To60Deep_KeepsTheV2CertificateAnswerBlockValidationGave()
        {
            await StartTheChain(3);
            Globals.SlashableMessageV2Height = Tip + 1;
            var certified = Fresh();
            Certify(certified, Entry.Valid);
            Assert.True(await Take(certified));
            for (var depth = 1; depth <= 2 * VerifiedXCore.Bitcoin.Services.BaseSignerSetPolicy.EjectionRemovalDepth; depth++)
            {
                // One second after the block before it (Fresh spaces blocks made at one height, and would run ahead of the clock here).
                var next = NextBlock(null, null);
                next.Timestamp = Math.Max(next.Timestamp, Globals.LastBlock.Timestamp + 1);
                next.Hash = next.GetBlockHash();
                next.ValidatorSignature = SignatureService.CreateSignature(next.Hash, Producer.Key, Producer.Pub);
                Certify(next, Entry.Valid);
                Assert.True(await Take(next), $"block {depth} above");
                Assert.Equal(certified.Height + depth, Tip);
                if (depth < VerifiedXCore.Bitcoin.Services.BaseSignerSetPolicy.EjectionRemovalDepth) continue;
                var stored = BlockchainData.GetBlockByHeight(certified.Height);
                Assert.True(stored != null && VerifiedXCore.Bitcoin.Services.BaseSignerSetPolicy.HasValidV2Certificate(stored), $"{depth} deep");
            }
            var short1 = BlockchainData.GetBlockByHeight(certified.Height)!;
            short1.ConsensusCertificate!.Attestations.RemoveAt(0);
            Assert.False(VerifiedXCore.Bitcoin.Services.BaseSignerSetPolicy.HasValidV2Certificate(short1));
        }

        /// <summary>The route refuses an entry whose text it can read as wrong without the block, and keeps the rest exactly as signed.</summary>
        [Fact]
        public async Task AtTheV2Height_TheSubmitRouteKeepsTheTextAsSigned_AndRefusesOneThatIsNotOfTheBlock()
        {
            await StartTheChain(4);
            Globals.SlashableMessageV2Height = Tip + 1;
            var b = Fresh();
            ActionResult<string> Submit(Entry kind) => Route().SubmitAttestation(Submitted(b, Attest(_members[(int)kind % 4], b, kind)));

            foreach (var kind in new[] { Entry.NoText, Entry.OtherEpoch, Entry.OtherHeight, Entry.OtherHash, Entry.OtherWinner, Entry.OtherPrev, Entry.SixFieldForm })
                Assert.IsType<BadRequestObjectResult>(Submit(kind).Result);
            Assert.IsType<UnauthorizedResult>(Submit(Entry.SignedOverARebuiltText).Result);
            Assert.Empty(ConsensusAttestationStore.GetForHeight(b.Height, b.Hash));

            // Witnesses beside a text that names no given-up block are not kept; beside one that does, at most MaxProofWitnesses.
            var valid = Attest(_members[0], b, Entry.Valid);
            valid.Proof = Witnesses(b, 1);
            Assert.IsType<OkResult>(Route().SubmitAttestation(Submitted(b, valid)).Result);
            var named = Attest(_members[1], b, Entry.NamedResign);
            named.Proof = Witnesses(b, AttestationV2.MaxProofWitnesses + 5);
            Assert.IsType<OkResult>(Route().SubmitAttestation(Submitted(b, named)).Result);
            var kept = ConsensusAttestationStore.GetForHeight(b.Height, b.Hash).ToDictionary(a => a.CasterAddress);
            Assert.Equal((valid.Text, valid.Signature), (kept[valid.CasterAddress].Text, kept[valid.CasterAddress].Signature));
            Assert.Null(kept[valid.CasterAddress].Proof);
            Assert.Equal(named.Proof.Take(AttestationV2.MaxProofWitnesses).Select(w => w.Signature), kept[named.CasterAddress].Proof!.Select(w => w.Signature));
            // The route serves them with their texts.
            var served = JsonConvert.DeserializeObject<List<CasterAttestation>>((string)((OkObjectResult)Route().GetAttestations(b.Height, b.Hash).Result!).Value!)!;
            Assert.Equal(new[] { valid.Text, named.Text }.OrderBy(t => t), served.Select(a => a.Text).OrderBy(t => t));
        }

        /// <summary><paramref name="n"/> witnesses of the block's text, each with its own signature string; none is checked.</summary>
        private List<AttestationWitness> Witnesses(VfxBlock b, int n) =>
            Enumerable.Range(0, n).Select(i => new AttestationWitness { CasterAddress = _members[i % _members.Count].Address, Text = Text(b, Entry.Valid), Signature = $"w{i}" }).ToList();

        /// <summary>
        /// From the V2 height an entry keeps a text no longer than MaxTextBytes, and witnesses only beside a text that names
        /// blocks given up at the height: at most MaxProofWitnesses, each no longer than an entry's fields may be. A relayed
        /// certificate is staged, judged and stored so; what is removed is counted by no rule. An entry beside the quorum that
        /// doesn't count is not stored at all.
        /// </summary>
        [Fact]
        public async Task AtTheV2Height_AnEntryKeepsABoundedText_AndWitnessesOnlyBesideAGivenUpBlock()
        {
            await StartTheChain(5);
            Globals.SlashableMessageV2Height = Tip + 1;
            var b = Fresh();
            Certify(b, Entry.Valid);
            var entries = b.ConsensusCertificate!.Attestations;
            entries[0].Proof = Witnesses(b, 3);                                            // names no given-up block
            entries[1] = Attest(_members[1], b, Entry.NamedResign);                        // names one: counts below ReleaseProofHeight
            entries[1].Proof = Witnesses(b, AttestationV2.MaxProofWitnesses + 30);
            entries[1].Proof![0].Text = new string('a', AttestationV2.MaxTextBytes + 1);   // a witness longer than a text may be
            entries.Add(new CasterAttestation { CasterAddress = _members[^1].Address, Signature = "s", Text = new string('a', AttestationV2.MaxTextBytes + 1) });

            var relayed = Relayed(b);
            Assert.True(BlockStaging.TryStageGossip(relayed, "10.0.0.9"));
            var staged = BlockDownloadService.BlockDict[b.Height].Single(x => x.block.Hash == b.Hash).block;
            Assert.Null(staged.ConsensusCertificate!.Attestations.Single(a => a.CasterAddress == _members[^1].Address).Text);
            Assert.True(await BlockValidatorService.ValidateBlock(staged, false));
            Assert.Equal(b.Height, Tip);

            var stored = BlockchainData.GetBlockByHeight(b.Height)!.ConsensusCertificate!.Attestations.ToDictionary(a => a.CasterAddress);
            Assert.Null(stored[_members[0].Address].Proof);
            Assert.Equal(entries[1].Text, stored[_members[1].Address].Text);
            Assert.Equal(entries[1].Proof!.Skip(1).Take(AttestationV2.MaxProofWitnesses - 1).Select(w => w.Signature),
                stored[_members[1].Address].Proof!.Select(w => w.Signature));
            Assert.Equal(entries[2].Text, stored[_members[2].Address].Text);
            Assert.DoesNotContain(_members[^1].Address, stored.Keys);
        }

        /// <summary>
        /// A record this node holds for the next block, which the block does not carry, is not the block's committee: a
        /// quorum of the chain's committee counts the same on every path, as the attestors, the quorum and the committee
        /// field its texts name are read as the block's validation reads them. Only the election probe, which judges a tip it
        /// may not hold by the committee this node holds, reads that record (rule D spec 3.5).
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task AtTheV2Height_ARecordThisNodeHoldsThatTheBlockDoesNotCarry_ChangesNoCount(int size)
        {
            await StartTheChain(size);
            // Held as adopted (its hash taken in the form it was stored with): what decides is that the block does not carry it.
            var held = Next(_anchor, new[] { Producer, NewKey() }, VreeElection.EmergencyElectionChangeType, "", Tip + 1);
            Hold(held);
            Globals.SlashableMessageV2Height = Tip + 1;
            Assert.Equal(held.RecordHash, CasterMembershipStore.GetForHeight(Tip + 1)?.RecordHash);   // what this node reads outside judging

            var b = Fresh();
            Certify(b, Entry.Valid);
            var counts = await CountsOnEveryPath(b);
            counts.Remove("election probe");
            Assert.True(counts.Values.All(c => c == Quorum),
                $"committee of {size}: expected {Quorum} on every path, got " + string.Join("; ", counts.Select(kv => $"{kv.Key} {kv.Value}")));
            Assert.Equal(b.Height, Tip);
        }

        /// <summary>A caster admits a gossiped block at its tip only on a majority of attestations whose carried texts name it.</summary>
        [Fact]
        public async Task AtTheV2Height_ACasterAdmitsAGossipedBlock_OnlyOnTextsThatNameIt()
        {
            await StartTheChain(3);
            Globals.SlashableMessageV2Height = Tip + 1;
            Globals.IsBlockCaster = true;
            var refused = Fresh();
            foreach (var m in _members)
                Route().SubmitAttestation(Submitted(refused, Attest(m, refused, Entry.OtherTime)));
            var admitted = Fresh();
            foreach (var m in _members.Take(Quorum))
                Route().SubmitAttestation(Submitted(admitted, Attest(m, admitted, Entry.Valid)));
            try
            {
                Assert.False(await BlockcasterNode.TryAdmitLiveBlockAsCasterAsync(refused, "test"));
                Assert.True(await BlockcasterNode.TryAdmitLiveBlockAsCasterAsync(admitted, "test"));
            }
            finally { Globals.CasterApprovedBlockHashDict.TryRemove(admitted.Height, out _); }
        }

        /// <summary>
        /// Where the membership chain does not judge the height the committee field is '-'. A text under it counts; one that
        /// also names a block given up there never does, whatever ReleaseProofHeight is.
        /// </summary>
        [Fact]
        public async Task AtTheV2Height_UnderTheCommitteeDash_ATextNamingAGivenUpBlockNeverCounts()
        {
            await Start();
            Assert.True(await Take(NextBlock(null, null)));          // a parent whose hash a text can carry
            _members = Casters.Take(3).ToList();
            Hold(Record(1, 0, "", _members, "Promotion"));
            Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(_members.Select(m => new Peers { ValidatorAddress = m.Address, PeerIP = "" }));
            Globals.CertEnforceHeight = Tip + 1;
            Globals.SlashableMessageV2Height = Tip + 1;
            Assert.False(MembershipChain.ActiveAt(Tip + 1));

            CasterAttestation Signed(V m, VfxBlock b, bool namesOne)
            {
                var text = AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(b.Height), b.Height, b.Hash, b.Validator, b.PrevHash, b.Timestamp,
                    AttestationV2.None, namesOne ? new List<GaveUpEntry> { new(Other, b.Timestamp - 1) } : new List<GaveUpEntry>(), AttestationV2.None));
                return new CasterAttestation { CasterAddress = m.Address, Signature = SignatureService.CreateSignature(text, m.Key, m.Pub), Text = text };
            }

            var named = Fresh();
            named.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = named.Height, BlockHash = named.Hash, WinnerAddress = named.Validator, PrevHash = named.PrevHash,
                Attestations = new List<CasterAttestation> { Signed(_members[0], named, false), Signed(_members[1], named, true) },
            };
            Assert.Equal(1, ForkChoiceUtility.CountValidCertWeight(named));
            Assert.False(await ConsensusCertificateHelper.TryAttachCertificateAsync(Relayed(named), named.Validator, maxPollRounds: 0));
            Assert.False(await Take(named));

            var plain = Fresh();
            plain.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = plain.Height, BlockHash = plain.Hash, WinnerAddress = plain.Validator, PrevHash = plain.PrevHash,
                Attestations = new List<CasterAttestation> { Signed(_members[0], plain, false), Signed(_members[1], plain, false) },
            };
            Assert.Equal(2, ForkChoiceUtility.CountValidCertWeight(plain));
            Assert.True(await Take(plain));
        }

        // ── Below the V2 height ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Below the V2 height the V1 certificate counts on every path as before, a text an entry carries is not read or kept,
        /// and an entry signed over the V2 text never counts. A certificate entry is written exactly as before.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(5)]
        public async Task BelowTheV2Height_TheV1CertificateCountsOnEveryPath_AndTextsAreNotRead(int size)
        {
            await StartTheChain(size);
            Globals.SlashableMessageV2Height = Tip + 2;
            var q = Quorum;

            var v1 = Fresh();
            Certify(v1, Entry.Valid);
            var v1Text = ConsensusMessageFormatter.FormatAttestationV1(v1.Height, v1.Hash, v1.Validator, v1.PrevHash);
            // Every entry signed over the V1 text, the last also carrying a V2 text that nothing reads.
            v1.ConsensusCertificate!.Attestations = _members.Take(q).Select((m, i) => new CasterAttestation
            {
                CasterAddress = m.Address, Signature = SignatureService.CreateSignature(v1Text, m.Key, m.Pub), Text = i == q - 1 ? Text(v1, Entry.Valid) : null,
            }).ToList();
            var counts = await CountsOnEveryPath(v1);
            Assert.True(counts.Values.All(c => c == q), string.Join("; ", counts.Select(kv => $"{kv.Key} {kv.Value}")));
            Assert.Equal(v1.Height, Tip);
            Assert.All(ConsensusAttestationStore.GetForHeight(v1.Height, v1.Hash), a => Assert.Null(a.Text));

            // At the height below the gate a certificate of V2 texts does not count anywhere.
            Globals.SlashableMessageV2Height = Tip + 2;
            var v2 = Fresh();
            Certify(v2, Entry.Valid);
            v2.ConsensusCertificate!.Attestations = _members.Take(q).Select(m => Attest(m, v2, Entry.Valid)).ToList();
            Assert.Equal(0, ForkChoiceUtility.CountValidCertWeight(v2));
            Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(v2));
            Assert.False(await ConsensusCertificateHelper.TryAttachCertificateAsync(Relayed(v2), v2.Validator, maxPollRounds: 0));
            Assert.False(await Take(v2));

            // An entry without a text is written exactly as before, by both serializers.
            var entry = new CasterAttestation { CasterAddress = "xA", Signature = "s", Timestamp = 7 };
            Assert.Equal("{\"CasterAddress\":\"xA\",\"Signature\":\"s\",\"Timestamp\":7}", JsonConvert.SerializeObject(entry));
            Assert.Equal("{\"CasterAddress\":\"xA\",\"Signature\":\"s\",\"Timestamp\":7}", System.Text.Json.JsonSerializer.Serialize(entry));
        }

        /// <summary>
        /// Below the V2 height no rule reads a text or witnesses, so none is kept: a certificate whose entries a relayer padded
        /// with both is staged, judged, stored and served byte for byte as the certificate its casters made.
        /// </summary>
        [Theory]
        [InlineData("gossip staging")]
        [InlineData("block validation")]
        public async Task BelowTheV2Height_PaddedEntries_AreStoredAndServedWithoutTextOrWitnesses(string path)
        {
            await StartTheChain(4);
            Globals.SlashableMessageV2Height = long.MaxValue;
            var b = Fresh();
            Certify(b, _members.Take(Quorum));
            var made = JsonConvert.SerializeObject(b.ConsensusCertificate);

            var relayed = Relayed(b);
            foreach (var a in relayed.ConsensusCertificate!.Attestations)
            {
                a.Text = new string('x', 100_000);
                a.Proof = Witnesses(b, 500);
            }
            Assert.True(BlockStaging.LocalSize(relayed) > 100 * BlockStaging.LocalSize(b));

            var taken = relayed;
            if (path == "gossip staging")
            {
                Assert.True(BlockStaging.TryStageGossip(relayed, "10.0.0.9"));
                taken = BlockDownloadService.BlockDict[b.Height].Single(x => x.block.Hash == b.Hash).block;
                Assert.Equal(made, JsonConvert.SerializeObject(taken.ConsensusCertificate));
                Assert.Equal(BlockStaging.LocalSize(b), BlockStaging.LocalSize(taken));
            }
            Assert.True(await BlockValidatorService.ValidateBlock(taken, false));
            Assert.Equal(b.Height, Tip);

            var stored = BlockchainData.GetBlockByHeight(b.Height)!;
            Assert.All(stored.ConsensusCertificate!.Attestations, a => Assert.True(a.Text == null && a.Proof == null));
            Assert.Equal(made, JsonConvert.SerializeObject(stored.ConsensusCertificate));
        }
    }
}
