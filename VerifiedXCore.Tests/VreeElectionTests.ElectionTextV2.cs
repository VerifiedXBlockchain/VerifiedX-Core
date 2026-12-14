using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.SlashableMessageV2Height an election or rotation record is signed and hashed as the V2 election text
    /// (ElectionTextV2): its casters by address, never their IPs or keys, which are the chain registry's. Each case runs
    /// with the height at the record's effective height and one block above it, through the production entry points:
    /// the elector's signing route, the append, and the judgement of a block that carries the record.
    /// </summary>
    public partial class VreeElectionTests
    {
        private const string V2Genesis = "4f3e2d1c0b0a99887766554433221100ffeeddccbbaa00112233445566778899";

        private sealed class Restore : IDisposable
        {
            private readonly Action _undo;
            public Restore(Action undo) => _undo = undo;
            public void Dispose() => _undo();
        }

        private static string Sha(string text)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        /// <summary>
        /// The chain named, block hashes in the form a chain has them (the harness's are short words), and the V2 height at
        /// <paramref name="gate"/>. The stall is at H, so rung 0 takes effect at H + 1.
        /// </summary>
        private IDisposable V2From(long gate)
        {
            var prior = Globals.SlashableMessageV2Height;
            Globals.SlashableMessageV2Height = gate;
            ConsensusMessageFormatter.UseGenesisForTests(V2Genesis);
            for (var h = H - 2; h <= H; h++) _hashes[h] = Sha($"block-{h}");
            StallAt(H, 400);
            VreeElection.ClearCachesForTests();
            return new Restore(() => { Globals.SlashableMessageV2Height = prior; ConsensusMessageFormatter.ForgetGenesisForTests(); });
        }

        private static CasterMembershipRecord Copy(CasterMembershipRecord r) =>
            JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(r))!;

        /// <summary>The payload the record's other form would sign: the V2 text below the height, the suffix form from it.</summary>
        private static string OtherForm(CasterMembershipRecord r, bool v2) => v2
            ? ConsensusMessageFormatter.FormatCasterMembershipV1(r.RecordSeq, r.EffectiveFromHeight, r.PrevRecordHash, r.ChangeType, r.ChangedAddress,
                r.Casters.OrderBy(c => c.Address, StringComparer.Ordinal).Select(c => (c.Address, c.PeerIP, c.PublicKey))) + VreeElection.PayloadSuffix(r)
            : ElectionTextV2.Build(r);

        /// <summary>
        /// A committee of 3, 4 or 5 is replaced by a rung two thirds of the electorate signed: from the height they sign the V2
        /// text, its hash is the record hash, and a signature over the other form does not count. Below it, as before.
        /// </summary>
        [Theory]
        [InlineData(3, true)]
        [InlineData(4, true)]
        [InlineData(5, true)]
        [InlineData(3, false)]
        [InlineData(5, false)]
        public void ARungIsRatifiedOverTheV2TextFromTheHeight_AndOverTheOldPayloadBelowIt(int committeeSize, bool v2)
        {
            _head = Ordinary(HeadSeq, 500, "prev", _committee.Take(committeeSize));
            Store(_head);
            using var gate = V2From(v2 ? H + 1 : H + 2);

            var view = View();
            var need = view.Epoch.RatifyNeeded;
            Assert.Equal(VreeElection.RatifyNeed(_electors.Count + _committee.Count - committeeSize), need);
            var record = view.Build(0);
            var payload = CasterMembershipStore.CanonicalPayload(record);
            if (v2)
            {
                Assert.Equal(
                    $"VFX_ELECT_V2|{ConsensusMessageFormatter.ChainIdAt(H + 1)}|{HeadSeq + 1}|{H + 1}|{_head.RecordHash}|EmergencyElection|{Globals.LastBlock.Hash}|0|{record.SchemeVersion}|{H + 1 + VreeElection.TermBlocks}|0||"
                    + string.Join(",", record.Casters.Select(c => c.Address).OrderBy(a => a, StringComparer.Ordinal)),
                    payload);
                Assert.Equal(Sha(payload), record.RecordHash);
                Assert.All(record.Casters, c => { Assert.DoesNotContain(c.PeerIP, payload); Assert.DoesNotContain(c.PublicKey, payload); });
            }
            else
            {
                Assert.StartsWith("VFX_MEMBERSHIP_V1|", payload);
                Assert.Contains("|VREE-V1|", payload);
            }

            var electors = view.Epoch.Electors.Keys.OrderBy(a => a, StringComparer.Ordinal).Select(Of).ToList();
            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, Signed(view.Build(0), electors.Take(need - 1)), out var tooFew));
            Assert.Contains("signatures", tooFew);

            var otherForm = view.Build(0);
            var other = OtherForm(otherForm, v2);
            otherForm.Signatures = electors.Take(need).Select(m => new RecordSignature { SignerAddress = m.Address, Signature = SignatureService.CreateSignature(other, m.Key, m.Pub) }).ToList();
            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, otherForm, out var wrongForm));
            Assert.Contains("invalid signature", wrongForm);

            Assert.True(CasterMembershipStore.TryAppend(Signed(record, electors.Take(need)), out var why), why);
            Assert.Equal(record.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }

        /// <summary>
        /// From the height a copy at other caster IPs or keys is the same record hash under the same signatures, and it is not
        /// taken: the IPs and keys are the registry's, as the epoch reads them, never a copy's. Not by the append, not by the
        /// judgement of a block carrying it (after the real copy's verdict is cached), not by a node already past the record.
        /// </summary>
        [Fact]
        public void AV2RecordAtOtherCasterIpsOrKeys_IsTheSameRecordHash_AndOnlyTheRegistrysEntriesAreTaken()
        {
            using var gate = V2From(H + 1);
            var record = Ratified(0);
            var moved = Copy(record);
            moved.Casters[0].PeerIP = "6.6.6.6";
            moved.Casters[1].PublicKey = "04ff";
            Assert.Equal(record.RecordHash, CasterMembershipStore.ComputeRecordHash(moved));
            Assert.Equal(CasterMembershipStore.CanonicalPayload(record), CasterMembershipStore.CanonicalPayload(moved));

            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, moved, out var why));
            Assert.Contains("not the rung this chain gives", why);

            var block = BlockAt(H + 1, Globals.LastBlock.Hash, 0, Members(record).Take(3), record);
            Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(block));
            var replay = BlockAt(H + 1, block.PrevHash, 0, Members(record).Take(3), moved, block.Hash);
            replay.Timestamp = block.Timestamp;
            Assert.Equal(VreeElection.CarriedVerdict.Invalid, VreeElection.JudgeCarried(replay));
            Assert.Null(VreeElection.CarriedCommittee(replay));

            // A node past the record takes it only as its own chain carries it: the block's entries, not a copy's.
            _blocks[H + 1] = block;
            Globals.LastBlock = block;
            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, Copy(moved), out _));
            Assert.True(CasterMembershipStore.ValidateSuccessor(_head, Copy(record), out var carried), carried);

            // Below the height the IPs and keys are signed: the copy is another record hash.
            Globals.SlashableMessageV2Height = H + 2;
            Assert.NotEqual(CasterMembershipStore.ComputeRecordHash(record), CasterMembershipStore.ComputeRecordHash(moved));
        }

        /// <summary>
        /// Peers first serve a copy at another caster IP, then the record as its electors signed it. From the height the two
        /// share a record hash and signatures; the copy does not take the record's place, so the block that arrives without its
        /// record is still known to be incomplete.
        /// </summary>
        [Fact]
        public async Task ACopyAtAnotherCasterIp_DoesNotKeepOutTheRecordItsElectorsSigned()
        {
            using var gate = V2From(H + 1);
            var record = Ratified(0);
            var moved = Copy(record);
            moved.Casters[0].PeerIP = "6.6.6.6";
            Assert.Equal(record.RecordHash, CasterMembershipStore.ComputeRecordHash(moved));
            await PeersAnswerWhileBehind(_ => new List<CasterMembershipRecord> { Copy(moved) });
            await PeersHoldWhileBehind(record);

            var withoutItsRecord = BlockAt(H + 1, Globals.LastBlock.Hash, 0, Members(record).Take(3));
            Assert.True(CarriedRecordCompletion.RefuseIncomplete(withoutItsRecord, CarriedRecordCompletion.DownloadSource("10.0.0.201")));
        }

        /// <summary>
        /// The elector's route: the record hash it answers with and marks is the V2 text's. When the registry moves a member of
        /// the rung to another IP, the rung is the same record from the height, so the mark lets the elector sign it again;
        /// below the height it is another record, and rule 7 refuses it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TheSigningMarkHoldsTheV2Hash_AndARegistryIpMoveIsTheSameRecordOnlyFromTheHeight(bool v2)
        {
            using var gate = V2From(v2 ? H + 1 : H + 2);
            _who.Value = _electors[0];
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true);

            var first = VreeService.AnswerSignature(H, 0);
            Assert.True(string.IsNullOrEmpty(first.Refusal), first.Refusal);
            var expected = View().Build(0);
            Assert.Equal(expected.RecordHash, first.RecordHash);
            if (v2) Assert.Equal(Sha(ElectionTextV2.Build(expected)), first.RecordHash);
            Assert.True(SignatureService.VerifySignature(_electors[0].Address, CasterMembershipStore.CanonicalPayload(expected), first.Signature));
            var mark = DbContext.DB_Config!.GetCollection<CasterMembershipStore.ElectionSignMark>("rsrv_vree_signed").FindById($"{Globals.LastBlock.Hash}|0");
            Assert.Equal(first.RecordHash, mark.RecordHash);

            var movedMember = expected.Casters[0].Address;
            VrfSeed.ActiveAt = _ => Validators().Select(v => { if (v.ValidatorAddress == movedMember) v.IPAddress = "10.9.9.9"; return v; }).ToList();
            VreeElection.ClearCachesForTests();
            VreeService.ResetForTests();
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true);
            var rebuilt = View().Build(0);
            Assert.Equal("10.9.9.9", rebuilt.Casters.First(c => c.Address == movedMember).PeerIP);

            var second = VreeService.AnswerSignature(H, 0);
            if (v2)
            {
                Assert.Equal(first.RecordHash, rebuilt.RecordHash);
                Assert.True(string.IsNullOrEmpty(second.Refusal), second.Refusal);
                Assert.Equal(first.RecordHash, second.RecordHash);
            }
            else
            {
                Assert.NotEqual(first.RecordHash, rebuilt.RecordHash);
                Assert.Contains("rule 7", second.Refusal);
            }
        }

        /// <summary>
        /// An electorate large enough to elect, none of whose seats has a dialable registry entry, ranks nobody: the rung it
        /// gives has no casters and so no V2 text. From the height that rung gets no hash and is refused everywhere it is read
        /// (the append, a block carrying a record for it, the signing route), never thrown on; below it, as before.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ARungWithNoRankedCandidate_IsRefused_NotThrown(bool v2)
        {
            using var gate = V2From(v2 ? H + 1 : long.MaxValue);
            var priorActive = VrfSeed.ActiveAt;
            try
            {
                VrfSeed.ActiveAt = _ => priorActive(0).Select(v => { v.IPAddress = ""; return v; }).ToList();
                VreeElection.ClearCachesForTests();
                var epoch = VreeElection.EpochForStall(H, VrfSeed.BlockHashAt(H), _committee.Select(m => m.Address).ToHashSet(StringComparer.Ordinal));
                Assert.NotNull(epoch);
                Assert.Empty(epoch!.Ranked);

                var built = epoch.Build(_head, 0, H + 1, null);
                Assert.Empty(built.Casters);
                if (v2) Assert.Equal("", built.RecordHash);

                // A record for the rung that does name casters (as a forger would send): refused, not thrown on.
                var forged = Copy(built);
                forged.Casters = _electors.Take(3).Select(m => new CasterInfo { Address = m.Address, PeerIP = m.Ip, PublicKey = m.Pub }).OrderBy(c => c.Address, StringComparer.Ordinal).ToList();
                forged.RecordHash = CasterMembershipStore.ComputeRecordHash(forged);
                forged = Signed(forged, _electors.Take(epoch.RatifyNeeded));
                Assert.False(CasterMembershipStore.ValidateSuccessor(_head, forged, out _));
                Assert.Equal(VreeElection.CarriedVerdict.Invalid, VreeElection.JudgeCarried(BlockAt(H + 1, Globals.LastBlock.Hash, 0, _committee.Take(3), forged)));
            }
            finally
            {
                VrfSeed.ActiveAt = priorActive;
                VreeElection.ClearCachesForTests();
            }
        }

        /// <summary>
        /// A V2 record outside the text's grammar (here an epoch hash in capitals, which the old payload lower-cased) is refused
        /// as a record, on every path, and never throws: the append, a block carrying it, and the membership sign route.
        /// </summary>
        [Fact]
        public void AV2RecordOutsideTheTextsGrammar_IsRefused_NotThrown()
        {
            using var gate = V2From(H + 1);
            var record = Ratified(0);
            var recased = Copy(record);
            recased.EpochHash = record.EpochHash.ToUpperInvariant();
            Assert.NotEqual(record.EpochHash, recased.EpochHash);

            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, recased, out var why));
            Assert.Contains("outside the V2 election text", why);
            Assert.Equal(VreeElection.CarriedVerdict.Invalid, VreeElection.JudgeCarried(BlockAt(H + 1, Globals.LastBlock.Hash, 0, Members(record).Take(3), recased)));
            Assert.Null(CasterMembershipService.HandleSignRequest(new MembershipSignRequest { Candidate = recased, ProposerAddress = _electors[0].Address }));
        }
    }
}
