using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.SlashableMessageV2Height every place that counts a caster's attestation reads the text the caster
    /// carried (ConsensusCertificateVerifier.CountV2) and none rebuilds one. The calls that count or verify an attestation,
    /// or build the text one is signed over, are listed below with the reason each is safe: a V2 dispatch, or a path that
    /// returns before it at a V2 height. A new call, or one more in a listed file, fails here until it is shown to be one of
    /// those and listed. What a collector counts against (ConsensusCertificateVerifier.AttestationTarget) is made only from
    /// the block, so no V1 target exists for a V2 height. The behavioural half drives a V2-height certificate whose
    /// signatures are good but whose entries do not carry their texts through each counting path, for committees of three
    /// to five under the membership chain (a real committee field): none counts it, and the same certificate with its texts
    /// counts on every one.
    /// </summary>
    [Collection("DbContextSequential")]
    [Trait("Category", "CodeRules")]
    public class AttestationCountSitesRatchetTests : MembershipChainTestBase
    {
        private static readonly (string File, string Call, int Count, string Why)[] Allowed =
        {
            ("Services/ConsensusCertificateVerifier.cs", "CountAttestations(", 4,
                "its definition; Count's V1 branch; CountAttestationsAsAt and VerifyOrNotRequired after their CountV2 returns"),
            ("Utilities/ForkChoiceUtility.cs", "CountAttestations(", 1, "CountValidCertWeight after its V2 return"),

            ("Services/ConsensusCertificateVerifier.cs", "CountV2(", 6, "its definition; Count's V2 branch; CountAttestationsAsAt and VerifyOrNotRequired at a V2 height; TallyDigests (twice: any digest but '-', then '-'), the slashing digest's tally and odd-one-out check, at a V2 height"),
            ("Services/HeldClaimResolver.cs", "CountV2(", 1, "SignedBy at a V2 height: a caster's answer judged as a certificate entry"),

            ("Services/ConsensusCertificateVerifier.cs", "CountAttestationsAsAt(", 1, "its definition: CountV2 under the block's judging at a V2 height"),
            ("Utilities/ForkChoiceUtility.cs", "CountAttestationsAsAt(", 1, "CountValidCertWeight at a V2 height"),
            ("Services/VreeService.cs", "CountAttestationsAsAt(", 1, "the probe's trim of a stored certificate"),

            ("Services/ConsensusCertificateHelper.cs", "ConsensusCertificateVerifier.Count(", 7,
                "the majority poll (the store); the attach (carried certificate, own entry); CountInHand (what the caller holds and the store, for the attach and LacksOnlyThisCaster); the top-up (carried, store); CountPolled, which every peer poll goes through (it shows the evidence watcher what it counted): each with TargetFor(block)"),

            ("Services/ConsensusMessageFormatter.cs", "FormatAttestation(", 1, "its definition: it throws at a V2 height"),
            ("Services/ConsensusCertificateVerifier.cs", "FormatAttestation(", 4,
                "AttestationTarget's V1 branch; CountAttestationsAsAt and VerifyOrNotRequired (twice) after their CountV2 returns"),
            ("Utilities/ForkChoiceUtility.cs", "FormatAttestation(", 1, "after the V2 return"),
            ("Services/ConsensusAttestationPublisher.cs", "FormatAttestation(", 1, "signs below the V2 height only; SignFor above it"),
            ("Services/HeldClaimResolver.cs", "FormatAttestation(", 1, "Message: Own and SignedBy use it below the V2 height only"),
            ("Controllers/ValidatorController.cs", "FormatAttestation(", 1, "SubmitAttestation below the V2 height only; the carried text above it"),

            ("Services/ConsensusMessageFormatter.cs", "FormatAttestationV1(", 2, "its definition and FormatAttestation's"),

            ("Services/ConsensusCertificateVerifier.cs", "VerifySignature(", 4, "CountAttestations, CountV2 (over the carried text), the pre-bound V1 loops"),
            ("Utilities/ForkChoiceUtility.cs", "VerifySignature(", 1, "the pre-bound V1 loop, after the V2 return"),
            ("Controllers/ValidatorController.cs", "VerifySignature(", 2, "SubmitAttestation over the carried text from the V2 height; RequestBlock's request"),
            ("Services/HeldClaimResolver.cs", "VerifySignature(", 1, "SignedBy below the V2 height; CountV2 above it"),
            ("Services/SlashingEvidence.cs", "VerifySignature(", 6, "evidence: each of its two messages against the signer it names (an attestation pair, an election pair, a finality vote pair), not a certificate count"),
            ("Services/EvidenceWatcher.cs", "VerifySignature(", 1, "the evidence watcher: a text against the signer it names before it or a pair is kept, not a certificate count"),
            ("Services/OwnKeyAlarm.cs", "VerifySignature(", 1, "the own-key alarm: a block certificate's entry by this node's own key, before it silences the node, not a certificate count"),
            ("Services/ReleaseProof.cs", "VerifySignature(", 1, "IsAgainst: a release proof's witness, another member's signed text at the height read against a given-up block; it counts no entry of a certificate"),
            ("Services/BlockStaging.cs", "VerifySignature(", 2, "the producer's block signature, before a pushed block is staged and where a copy of a staged one arrives"),
            ("Services/VreeService.cs", "VerifySignature(", 4, "electors' and validators' answers, their reports of who is down and a collector's request, not attestations"),
        };

        private static readonly string[] Calls =
        {
            "CountAttestations(", "CountV2(", "CountAttestationsAsAt(", "ConsensusCertificateVerifier.Count(",
            "FormatAttestation(", "FormatAttestationV1(", "FormatAttestationV2(",
        };

        [Fact]
        public void EveryCallThatCountsOrBuildsAnAttestation_IsAListedSite()
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !Directory.Exists(Path.Combine(root.FullName, "VerifiedXCore", "Services"))) root = root.Parent;
            Assert.NotNull(root);
            var source = Path.Combine(root!.FullName, "VerifiedXCore");
            var found = new List<(string File, string Call, int Count)>();
            foreach (var path in Directory.GetFiles(source, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
            {
                var text = File.ReadAllText(path);
                var file = Path.GetRelativePath(source, path).Replace(Path.DirectorySeparatorChar, '/');
                foreach (var call in Calls)
                    if (Occurrences(text, call) is > 0 and var n) found.Add((file, call, n));
                // A signature check in a file that handles attestations, or reads a carried V2 attestation text.
                if ((text.Contains("CasterAttestation") || text.Contains("FormatAttestation") || text.Contains("AttestationV2.TryParse")) && Occurrences(text, "VerifySignature(") is > 0 and var v)
                    found.Add((file, "VerifySignature(", v));
            }
            var allowed = Allowed.Select(a => (a.File, a.Call, a.Count)).ToList();
            var added = found.Except(allowed).ToList();
            var gone = allowed.Except(found).ToList();
            Assert.True(added.Count == 0 && gone.Count == 0,
                "Not listed: " + string.Join(", ", added.Select(a => $"{a.File} {a.Call} x{a.Count}"))
                + ". Listed but changed: " + string.Join(", ", gone.Select(a => $"{a.File} {a.Call} x{a.Count}"))
                + ". From SlashableMessageV2Height an attestation is counted by ConsensusCertificateVerifier.CountV2 over its carried text; list a call only for a path that returns before it at a V2 height.");
        }

        private static int Occurrences(string text, string call)
        {
            var n = 0;
            for (var i = text.IndexOf(call, StringComparison.Ordinal); i >= 0; i = text.IndexOf(call, i + call.Length, StringComparison.Ordinal))
                if (i == 0 || !char.IsLetterOrDigit(text[i - 1])) n++;
            return n;
        }

        /// <summary>A collector's target is made from the block only, in the form its height is counted in; the counter refuses any other.</summary>
        [Fact]
        public void AnAttestationTarget_IsMadeOnlyFromTheBlock_InTheFormOfItsHeight()
        {
            Assert.Empty(typeof(ConsensusCertificateVerifier.AttestationTarget).GetConstructors());
            var b = new Block { Height = 60, Hash = new string('7', 64), PrevHash = new string('6', 64), Validator = "xProducer", Timestamp = TimeUtil.GetTime() };
            Globals.SlashableMessageV2Height = 61;
            Assert.False(ConsensusCertificateVerifier.TargetFor(b).IsV2);
            Globals.SlashableMessageV2Height = 60;
            Assert.True(ConsensusCertificateVerifier.TargetFor(b).IsV2);
        }

        // ── Behaviour ───────────────────────────────────────────────────────────────────────────────

        private readonly long _priorGate = Globals.SlashableMessageV2Height;
        private CasterMembershipRecord _anchor = null!;
        private List<V> _members = new();

        public AttestationCountSitesRatchetTests()
        {
            ConsensusMessageFormatter.UseGenesisForTests(new string('9', 64));
            ConsensusAttestationStore.Prune(long.MaxValue);
        }

        public override void Dispose()
        {
            Globals.SlashableMessageV2Height = _priorGate;
            ConsensusMessageFormatter.ForgetGenesisForTests();
            base.Dispose();
        }

        /// <summary>The membership chain has started from a record of <paramref name="size"/> casters: the block's attestors, and its committee field.</summary>
        private async Task StartTheChain(int size)
        {
            await Start();
            _members = Casters.Take(size).ToList();
            _anchor = Record(3, 50, "prev", _members, "Promotion", _members.Last().Address);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { _anchor })), false));
            Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>(_members.Select(m => new Peers { ValidatorAddress = m.Address, PeerIP = "" }));
            Globals.CertEnforceHeight = Tip + 1;
            Globals.SlashableMessageV2Height = Tip + 1;
        }

        /// <summary>The next block, <paramref name="bump"/> seconds after any other at the height, so each has its own hash.</summary>
        private Block Fresh(int bump)
        {
            var block = NextBlock(null, null);
            block.Timestamp = Math.Max(block.Timestamp, Globals.LastBlock.Timestamp) + bump;
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producer.Key, Producer.Pub);
            Assert.True(AttestationGuard.TimeIsBound(block));
            return block;
        }

        private string Text(Block b)
        {
            var committee = _anchor.RecordHash.ToLowerInvariant();
            Assert.NotEqual(AttestationV2.None, committee);
            return AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(b.Height), b.Height, b.Hash,
                b.Validator, b.PrevHash, b.Timestamp, committee, new List<GaveUpEntry>(), AttestationV2.None));
        }

        /// <summary>Every member's entry: a signature over <paramref name="signed"/>, carrying <paramref name="carried"/> as its text.</summary>
        private void Certify(Block b, Func<Block, string> signed, Func<Block, string?> carried) =>
            b.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = b.Height, BlockHash = b.Hash, WinnerAddress = b.Validator, PrevHash = b.PrevHash,
                Attestations = _members.Select(m => new CasterAttestation
                {
                    CasterAddress = m.Address, Timestamp = TimeUtil.GetTime(), Signature = SignatureService.CreateSignature(signed(b), m.Key, m.Pub), Text = carried(b),
                }).ToList(),
            };

        /// <summary>The count of <paramref name="b"/>'s certificate on each counting path (a path that gives a verdict counts every member or none).</summary>
        private async Task<Dictionary<string, int>> Counts(Block b)
        {
            int Verdict(bool ok) => ok ? _members.Count : 0;
            var entries = b.ConsensusCertificate!.Attestations;
            var at = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            ConsensusCertificateVerifier.CountAttestationsAsAt(b, entries, int.MaxValue, at);
            var header = new Block { Height = b.Height, Hash = b.Hash, PrevHash = b.PrevHash, Validator = b.Validator, Version = b.Version, ConsensusCertificate = b.ConsensusCertificate };

            foreach (var a in entries)
                ConsensusAttestationStore.TryAdd(b.Height, a.CasterAddress, b.Hash, a, out _);
            var topped = Relayed(b);
            topped.ConsensusCertificate = null;
            await ConsensusCertificateHelper.TryCompleteCertificateAsync(topped);

            return new Dictionary<string, int>
            {
                ["VerifyOrNotRequired"] = Verdict(ConsensusCertificateVerifier.VerifyOrNotRequired(b)),
                ["HasValidCertificate"] = Verdict(ConsensusCertificateVerifier.HasValidCertificate(b)),
                ["election probe"] = Verdict(ConsensusCertificateVerifier.HasValidProbeCertificate(header)),
                ["CountAttestationsAsAt"] = at.Count,
                ["fork choice"] = ForkChoiceUtility.CountValidCertWeight(b),
                ["attach"] = Verdict(await ConsensusCertificateHelper.TryAttachCertificateAsync(Relayed(b), b.Validator, maxPollRounds: 0)),
                ["top-up"] = Verdict(topped.ConsensusCertificate != null),
                ["majority poll"] = Verdict(await ConsensusCertificateHelper.TryGetMajorityAttestationsAsync(b, maxPollRounds: 0)),
                ["Proven"] = entries.Count(a => HeldClaimResolver.Proven(a.CasterAddress,
                    new HeldClaimResolver.Answer { Height = b.Height, Hash = b.Hash, Block = b, Signature = a.Signature, Text = a.Text }, b.Height, Globals.LastBlock) == b.Hash),
            };
        }

        [Fact]
        public void FromTheV2Height_NoAttestationTextIsBuiltFromTheBlock()
        {
            var b = new Block { Height = 60, Hash = new string('7', 64), PrevHash = new string('6', 64), Validator = "xProducer" };
            Globals.SlashableMessageV2Height = b.Height + 1;
            Assert.Equal(ConsensusMessageFormatter.FormatAttestationV1(b.Height, b.Hash, b.Validator, b.PrevHash),
                ConsensusMessageFormatter.FormatAttestation(b.Height, b.Hash, b.Validator, b.PrevHash));
            Globals.SlashableMessageV2Height = b.Height;
            Assert.Throws<InvalidOperationException>(() => ConsensusMessageFormatter.FormatAttestation(b.Height, b.Hash, b.Validator, b.PrevHash));
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task FromTheV2Height_ACertificateWhoseEntriesDoNotCarryTheirTexts_CountsOnNoPath(int size)
        {
            await StartTheChain(size);
            string V1(Block x) => ConsensusMessageFormatter.FormatAttestationV1(x.Height, x.Hash, x.Validator, x.PrevHash);
            // The six-field form that named the chain before the ten-field text; nothing in the node builds it any more.
            string Six(Block x) => $"VFX_ATTEST_V2|{ConsensusMessageFormatter.ChainId}|{x.Height}|{x.Hash.ToLowerInvariant()}|{x.Validator}|{x.PrevHash.ToLowerInvariant()}";

            var cases = new (string Name, Func<Block, string> Signed, Func<Block, string?> Carried, int Expected)[]
            {
                ("the V2 text, not carried", Text, _ => null, 0),
                ("the V1 text", V1, _ => null, 0),
                ("the six-field form, carried", Six, Six, 0),
                ("the V2 text, carried", Text, Text, size),
            };
            for (var i = 0; i < cases.Length; i++)
            {
                var (name, signed, carried, expected) = cases[i];
                var b = Fresh(i + 1);   // a block of its own for each case
                Certify(b, signed, carried);
                var counts = await Counts(b);
                Assert.True(counts.Values.All(c => c == expected),
                    $"{name}, committee of {size}: expected {expected}, got " + string.Join("; ", counts.Select(kv => $"{kv.Key} {kv.Value}")));
            }
        }

        /// <summary>The route that takes a peer's attestation never rebuilds a text at the V2 height: an attestation without its text is refused.</summary>
        [Fact]
        public async Task FromTheV2Height_TheSubmitRoute_RefusesAnAttestationWithoutItsText()
        {
            await StartTheChain(3);
            var b = Fresh(1);
            var m = _members[0];
            var route = new ValidatorController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            SubmitAttestationRequest Body(string signed, string? text) => new()
            {
                BlockHeight = b.Height, BlockHash = b.Hash, WinnerAddress = b.Validator, PrevHash = b.PrevHash, CasterAddress = m.Address,
                Signature = SignatureService.CreateSignature(signed, m.Key, m.Pub), Text = text,
            };
            Assert.IsType<BadRequestObjectResult>(route.SubmitAttestation(Body(Text(b), null)).Result);
            Assert.IsType<BadRequestObjectResult>(route.SubmitAttestation(Body(ConsensusMessageFormatter.FormatAttestationV1(b.Height, b.Hash, b.Validator, b.PrevHash), null)).Result);
            Assert.IsType<OkResult>(route.SubmitAttestation(Body(Text(b), Text(b))).Result);
        }
    }
}
