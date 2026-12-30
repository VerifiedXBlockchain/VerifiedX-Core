using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A membership record is kept, and put on a block, as its signers made it: the signed texts, and the signatures of those
    /// who may sign it, once each. What somebody who passed it on added is left out, with the same record hash and, for a
    /// block, the same block hash. From MembershipRunFormHeight a block's run may hold nothing more.
    /// Through the validator API's announce, BlockValidatorService.ValidateBlock and MembershipChain.AttachPending.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MembershipRecordFormTests : MembershipChainTestBase
    {
        private const int HonestBytes = 4_000;
        private readonly long _priorForm = Globals.MembershipRunFormHeight;
        private readonly long _priorVree = Globals.VreeActivationHeight;
        private readonly List<string> _seeds = new();
        private CasterMembershipRecord _anchor = null!;

        private List<V> Four => Casters.Take(4).ToList();

        public override void Dispose()
        {
            Globals.MembershipRunFormHeight = _priorForm;
            Globals.VreeActivationHeight = _priorVree;
            foreach (var seed in _seeds) Globals.BootstrapCasterAddresses.Remove(seed);
            base.Dispose();
        }

        /// <summary>This node holds the four-caster record, and no chain has started. Maintenance holds are on.</summary>
        private async Task HoldsTheFour()
        {
            await Start();
            Globals.VreeActivationHeight = 1;
            _anchor = Record(3, 50, "prev", Four, "Promotion", Casters[3].Address);
            Hold(_anchor);
        }

        /// <summary>The same, with that record pinned as the one the chain starts from at the next block.</summary>
        private async Task StartAtTheHeight()
        {
            await HoldsTheFour();
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
        }

        private async Task StartTheChain()
        {
            await StartAtTheHeight();
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));
            Assert.True(MembershipChain.ActiveAt(Tip + 1));
        }

        private static async Task<bool> Take(VfxBlock block) => await BlockValidatorService.ValidateBlock(Relayed(block), false);

        private static CasterMembershipRecord Passed(CasterMembershipRecord r) => JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(r))!;
        private static int Bytes(object o) => Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(o));

        /// <summary>The same signature with more leading "1"s in its key, which its verifier reads past.</summary>
        internal static string Lengthened(string signature, int ones) => signature.Replace(".", "." + new string('1', ones));

        private static RecordSignature SignatureBy(V signer, CasterMembershipRecord r) => new()
        {
            SignerAddress = signer.Address, Signature = SignatureService.CreateSignature(CasterMembershipStore.CanonicalPayload(r), signer.Key, signer.Pub),
        };

        /// <summary>The record as somebody passes it on who added to it whatever its hash does not cover.</summary>
        private CasterMembershipRecord AddedTo(CasterMembershipRecord r)
        {
            var added = Passed(r);
            if (!VreeElection.IsHoldRecord(r)) added.EpochHash = new string('e', 60_000);
            added.Replaced = Enumerable.Range(0, 100).Select(i => new string('r', 1_000) + i).ToList();
            foreach (var s in added.Signatures) s.Signature = Lengthened(s.Signature, 20_000);
            added.Signatures.Add(SignatureBy(Casters[4], r));                                                       // a real signature, of nobody who signs it
            added.Signatures.Add(new RecordSignature { SignerAddress = new string('z', 5_000), Signature = new string('s', 40_000) });
            Assert.Equal(r.RecordHash, CasterMembershipStore.ComputeRecordHash(added));
            Assert.True(Bytes(added) > 200_000);
            return added;
        }

        private static void IsAsSigned(CasterMembershipRecord honest, CasterMembershipRecord? kept)
        {
            Assert.NotNull(kept);
            Assert.Equal(honest.RecordHash, kept!.RecordHash);
            Assert.Equal(honest.RecordHash, CasterMembershipStore.ComputeRecordHash(kept));
            Assert.Equal(honest.Signatures.Select(s => (s.SignerAddress, s.Signature)), kept.Signatures.Select(s => (s.SignerAddress, s.Signature)));
            Assert.Equal(honest.EpochHash ?? "", kept.EpochHash ?? "");
            Assert.True(kept.Replaced is not { Count: > 0 });
            Assert.True(Bytes(kept) < HonestBytes + (honest.EpochHash?.Length ?? 0));
        }

        private static CasterMembershipRecord? InTheStore(long seq) => DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").FindById(seq);

        private static string? Announce(CasterMembershipRecord record) =>
            new ValidatorController().AnnounceMembershipRecord(Passed(record)).Result is ConflictObjectResult refused ? refused.Value as string : null;

        private CasterMembershipRecord Demotion(long effective) => Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, effective);

        private CasterMembershipRecord HoldOver(CasterMembershipRecord prev, long effective)
        {
            var hold = Record(prev.RecordSeq + 1, effective, prev.RecordHash, Casters.Where(c => prev.Casters.Any(p => p.Address == c.Address)), VreeElection.MaintenanceHoldChangeType);
            hold.HoldSeconds = 600;
            hold.SchemeVersion = VreeElection.SchemeVersionV1;
            hold.RecordHash = CasterMembershipStore.ComputeRecordHash(hold);
            return Signed(hold, Casters.Take(3));
        }

        // ── Records passed on ────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("Demotion")]
        [InlineData("hold")]
        public async Task AnAnnouncedRecord_IsKeptAsItsSignersMadeIt(string change)
        {
            await HoldsTheFour();
            var honest = change == "hold" ? HoldOver(_anchor, Tip + 1) : Demotion(Tip + 1);
            Assert.Null(Announce(AddedTo(honest)));

            IsAsSigned(honest, InTheStore(honest.RecordSeq));
            IsAsSigned(honest, CasterMembershipStore.GetCurrent());
            IsAsSigned(honest, Assert.Single(CasterMembershipStore.GetSince(_anchor.RecordSeq)));               // what this node passes on
        }

        /// <summary>Two records for one place, both signed by a majority: the one with the lower hash is kept, as its signers made it.</summary>
        [Fact]
        public async Task ASiblingThatTakesARecordsPlace_IsKeptAsItsSignersMadeIt()
        {
            await HoldsTheFour();
            var pair = new[] { Demotion(Tip + 1), Demotion(Tip + 2) }.OrderByDescending(r => r.RecordHash, StringComparer.OrdinalIgnoreCase).ToList();
            Assert.Null(Announce(pair[0]));
            Assert.Null(Announce(AddedTo(pair[1])));
            IsAsSigned(pair[1], InTheStore(pair[1].RecordSeq));
        }

        /// <summary>
        /// A store an earlier build wrote may hold more. It is read without it, whichever way, and the next record that comes in
        /// has the stored copy put right; a store with nothing to put right is not written.
        /// </summary>
        [Fact]
        public async Task ARecordAnEarlierBuildStored_IsReadWithoutWhatWasAdded_AndGivesWay()
        {
            await HoldsTheFour();
            var honest = Demotion(Tip + 1);
            Hold(AddedTo(honest));
            Assert.True(Bytes(InTheStore(honest.RecordSeq)!) > 60_000);
            var outsider = Casters[4].Address;
            foreach (var read in new[] { CasterMembershipStore.GetCurrent()!, CasterMembershipStore.GetBySeq(honest.RecordSeq)!, CasterMembershipStore.GetSince(_anchor.RecordSeq).Single(), CasterMembershipStore.GetForHeight(Tip + 1)! })
            {
                Assert.Equal(honest.RecordHash, CasterMembershipStore.ComputeRecordHash(read));
                Assert.Equal(honest.Signatures.Select(s => s.Signature).Append(null), read.Signatures.Select(s => s.SignerAddress == outsider ? null : s.Signature));
                Assert.True(Bytes(read) < HonestBytes);
            }

            Assert.NotNull(Announce(honest)); // nothing new: refused as before
            IsAsSigned(honest, InTheStore(honest.RecordSeq));
            IsAsSigned(honest, CasterMembershipStore.GetCurrent());
        }

        /// <summary>An earlier build kept signatures of any number of others, each no longer than a signature. They go when the next record comes in, and the record stays as its members signed it.</summary>
        [Fact]
        public async Task ManyOthersSignatures_AnEarlierBuildStored_GoWithTheNextRecord()
        {
            await HoldsTheFour();
            var honest = Demotion(Tip + 1);
            var stored = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(honest))!;
            stored.Signatures.InsertRange(0, Enumerable.Range(0, 300).Select(i => new RecordSignature { SignerAddress = $"xOther{i}", Signature = honest.Signatures[0].Signature }));
            Hold(stored);
            Assert.True(CasterMembershipStore.GetCurrent()!.Signatures.Count > 300);

            Announce(honest); // nothing new to take

            IsAsSigned(honest, InTheStore(honest.RecordSeq));
            IsAsSigned(honest, CasterMembershipStore.GetBySeq(honest.RecordSeq));
            IsAsSigned(honest, CasterMembershipStore.GetCurrent());
        }

        private CasterMembershipRecord HoldWith(string epochHash, CasterMembershipRecord prev, long effective)
        {
            var hold = HoldOver(prev, effective);
            hold.EpochHash = epochHash; // a hold signs it, and nothing reads it
            hold.RecordHash = CasterMembershipStore.ComputeRecordHash(hold);
            return Signed(hold, Casters.Take(3));
        }

        private static string AnswerText(long since) => string.Concat(CasterMembershipStore.AnswerSince(since).Select(part => Encoding.UTF8.GetString(part.Span)));
        private static MembershipRecordResponse? Read(string answer) => CasterDiscoveryService.ParseMembershipReply(answer);

        private static void Forget(params CasterMembershipRecord[] records)
        {
            foreach (var r in records) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(r.RecordSeq);
            CasterMembershipStore.InvalidateCache();
        }

        /// <summary>A membership pull from two peers that answer with <paramref name="answer"/>, each read as a peer's answer is.</summary>
        private static async Task Pull(string answer)
        {
            var prior = CasterDiscoveryService.FetchMembershipResponse;
            CasterDiscoveryService.FetchMembershipResponse = (_, _) => Task.FromResult(Read(answer));
            try { await CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { "10.0.0.7", "10.0.0.8" }, reconcileWhenUnchanged: false); }
            finally { CasterDiscoveryService.FetchMembershipResponse = prior; }
        }

        /// <summary>
        /// The peers hold two records this node lacks, and the first or the second has a text longer than any proposer writes. The node
        /// takes both with one pull, passes them on, and takes the next block, which the committee of the later one certified.
        /// </summary>
        [Theory]
        [InlineData(300, true)]
        [InlineData(4_000, true)]
        [InlineData(4_096, true)]
        [InlineData(300, false)]
        [InlineData(4_000, false)]
        public async Task ARecordWithALongText_ThatThePeersHold_ComesWithAPull_AndTheNodeGoesOn(int chars, bool first)
        {
            await HoldsTheFour();
            var priorCert = Globals.CertEnforceHeight;
            try
            {
                Globals.CertEnforceHeight = Tip + 1;
                var text = new string('e', chars);
                var fourth = first ? HoldWith(text, _anchor, Tip) : Next(_anchor, Four.Take(3), "Demotion", Casters[3].Address, Tip);
                var fifth = first ? Next(fourth, Four.Take(3), "Demotion", Casters[3].Address, Tip + 1) : HoldWith(text, fourth, Tip + 1);
                Hold(fourth);
                Hold(fifth);
                var answer = AnswerText(_anchor.RecordSeq - 1);
                Assert.Equal(new[] { _anchor.RecordSeq, fourth.RecordSeq, fifth.RecordSeq }, Read(answer)!.Records.Select(r => r.RecordSeq));
                Forget(fourth, fifth);
                Assert.Equal(_anchor.RecordSeq, HeldSeq());

                await Pull(answer);

                Assert.Equal(fifth.RecordSeq, HeldSeq());
                foreach (var r in new[] { fourth, fifth }) IsAsSigned(r, InTheStore(r.RecordSeq));
                foreach (var r in Read(AnswerText(_anchor.RecordSeq))!.Records) IsAsSigned(r.RecordSeq == fourth.RecordSeq ? fourth : fifth, r);
                Assert.Equal(2, MembershipRecordForm.Fitting(CasterMembershipStore.GetSince(_anchor.RecordSeq), VreeService.MaxProbeRecordBytes).Count);
                Assert.True(await Take(NextBlock(Four.Take(2), null)));                                          // two of three; of the four it would be too few
            }
            finally { Globals.CertEnforceHeight = priorCert; }
        }

        /// <summary>
        /// A text longer than a peer reads, counted in bytes as they are written: the answer leaves its record out, one with it in is not
        /// read at all, and a record that comes another way (a probe's) is not taken. One that just fits is, and can be passed on.
        /// </summary>
        [Theory]
        [InlineData("e", 4_096, true)]
        [InlineData("e", 4_097, false)]
        [InlineData("\u00e9", 2_048, true)]
        [InlineData("\u00e9", 2_049, false)]
        [InlineData("\"", 2_048, true)]
        [InlineData("\"", 2_049, false)]
        [InlineData("\u0001", 682, true)]
        [InlineData("\u0001", 683, false)]
        public async Task ATextLongerThanAPeerReads_IsNotTaken_AndNotPassedOn(string character, int count, bool read)
        {
            await HoldsTheFour();
            var hold = HoldWith(string.Concat(Enumerable.Repeat(character, count)), _anchor, Tip + 1);
            var next = HoldWith("", hold, Tip + 2);
            var whole = JsonConvert.SerializeObject(new MembershipRecordResponse { HeadSeq = next.RecordSeq, Records = new List<CasterMembershipRecord> { _anchor, hold, next } });
            Assert.Equal(read, Read(whole) != null);

            Hold(hold);
            Hold(next);
            var answer = AnswerText(_anchor.RecordSeq - 1);
            Assert.Equal(new[] { _anchor, hold, next }.Where(r => read || r != hold).Select(r => r.RecordSeq), Read(answer)!.Records.Select(r => r.RecordSeq));
            Assert.Equal(next.RecordSeq, Read(answer)!.HeadSeq);
            Assert.Equal(read ? 2 : 1, MembershipRecordForm.Fitting(CasterMembershipStore.GetSince(_anchor.RecordSeq), VreeService.MaxProbeRecordBytes).Count);

            Forget(hold, next);
            await Pull(answer);
            Assert.Equal(read ? next.RecordSeq : _anchor.RecordSeq, HeldSeq());

            Forget(hold, next);
            var applied = CasterMembershipStore.TryAppendChain(new List<CasterMembershipRecord> { Passed(hold), Passed(next) }, out var refusal);
            Assert.Equal(read ? 2 : 0, applied);
            if (read) Assert.Null(refusal);
            else Assert.Contains("holds a text of more than", refusal);

            // A peer that has it from an earlier build, and not the one after it, still takes the later one.
            Forget(next);
            Hold(hold);
            await Pull(answer);
            Assert.Equal(next.RecordSeq, HeldSeq());
        }

        /// <summary>
        /// The longest text an honest record signs is a key of 130 characters. One past the limit is not taken as it is announced, whoever
        /// signed it. If the peers took it all the same, it comes from the one that announced it with the next pull.
        /// </summary>
        [Theory]
        [InlineData(MembershipRecordForm.MaxTextChars, true)]
        [InlineData(MembershipRecordForm.MaxTextChars + 1, false)]
        [InlineData(4_000, false)]
        public async Task AnAnnouncedRecordWithALongText_IsNotTakenLive_ButWithTheNextPull(int chars, bool taken)
        {
            await HoldsTheFour();
            var hold = HoldWith(new string('e', chars), _anchor, Tip + 1);
            Hold(hold);
            var answer = AnswerText(_anchor.RecordSeq - 1);
            Forget(hold);

            for (var i = 0; i < 3; i++)
            {
                var refusal = Announce(hold);
                if (taken) Assert.Equal(i == 0, refusal == null);
                else Assert.Contains("holds a text of more than", refusal);
            }
            Assert.Equal(taken ? hold.RecordSeq : _anchor.RecordSeq, HeldSeq());

            await Pull(answer);
            Assert.Equal(hold.RecordSeq, HeldSeq());
            IsAsSigned(hold, InTheStore(hold.RecordSeq));
        }

        /// <summary>
        /// A producer that took such a record puts it on its block below the height, as before. From it no block may carry one, so the
        /// producer leaves it out and its block is taken. The committee still changes: the record the next block carries in its place
        /// governs, and takes its place in this node's store.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AProducerThatHoldsARecordWithALongText_StillMakesABlockThatIsTaken(bool fromTheHeight)
        {
            await StartTheChain();
            var hold = HoldWith(new string('e', 300), _anchor, Tip + 1);
            Assert.Equal(1, CasterMembershipStore.TryAppendChain(new List<CasterMembershipRecord> { Passed(hold) }));
            Globals.MembershipRunFormHeight = fromTheHeight ? Tip + 1 : long.MaxValue;
            var block = NextBlock(Casters.Take(3), null);
            MembershipChain.AttachPending(block);
            Assert.Equal(fromTheHeight ? null : hold.RecordHash, block.MembershipRun?.Single().RecordHash);
            Assert.True(await Take(NextBlock(Casters.Take(3), block.MembershipRun)));
            if (!fromTheHeight) { Assert.Equal(hold.RecordHash, MembershipChain.RecordFor(Tip + 1)!.RecordHash); return; }

            var demotion = Demotion(Tip + 1);
            Assert.Equal(hold.RecordSeq, demotion.RecordSeq);
            Assert.True(await Take(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { demotion })));
            IsAsSigned(demotion, MembershipChain.RecordFor(Tip + 1));
            IsAsSigned(demotion, InTheStore(demotion.RecordSeq));
            Assert.True(await Take(NextBlock(Casters.Take(2), null)));                                           // two of the three that are left
        }

        // ── Records a block carries ──────────────────────────────────────────────────────────────

        /// <summary>A producer whose own store holds more puts on its block what the record needs, which every node takes at any height.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AProducer_PutsOnItsBlock_OnlyWhatARecordNeeds(bool fromTheHeight)
        {
            await StartAtTheHeight();
            Globals.MembershipRunFormHeight = fromTheHeight ? Tip + 1 : long.MaxValue;
            Hold(AddedTo(_anchor));
            var start = NextBlock(null, null);
            MembershipChain.AttachPending(start);
            var carried = Assert.Single(start.MembershipRun!);
            Assert.Equal(_anchor.RecordHash, CasterMembershipStore.ComputeRecordHash(carried));
            Assert.True(Bytes(carried) < HonestBytes);
            if (fromTheHeight) Assert.Empty(carried.Signatures);
            start = NextBlock(null, start.MembershipRun);
            Assert.True(await Take(start));

            var demotion = Demotion(Tip + 1);
            Hold(AddedTo(demotion));
            var next = NextBlock(Casters.Take(3), null);
            MembershipChain.AttachPending(next);
            IsAsSigned(demotion, Assert.Single(next.MembershipRun!));
            next = NextBlock(Casters.Take(3), next.MembershipRun);
            Assert.True(await Take(next));
            Assert.Equal(next.Hash, BlockchainData.GetBlockByHeight(next.Height)!.GetBlockHash());
            IsAsSigned(demotion, MembershipChain.RecordFor(Tip + 1));
            IsAsSigned(demotion, InTheStore(demotion.RecordSeq));                                                // the copy held gave way to the chain's
        }

        /// <summary>Below the height a run may hold more, as before. From it, a run that does is refused, and the same run without it is taken.</summary>
        [Theory]
        [InlineData("an outsider's signature", "does not sign this record")]
        [InlineData("a member's signature of something else", "an invalid signature")]
        [InlineData("a member twice", "two signatures by")]
        [InlineData("a signature with leading ones", "longer than a signature")]
        [InlineData("an entry without a signature", "is empty")]
        public async Task FromTheHeight_ARunHoldsOnlyTheSignaturesItsRecordNeeds(string added, string why)
        {
            await StartTheChain();
            var demotion = Demotion(Tip + 1);
            var more = Passed(demotion);
            switch (added)
            {
                case "an outsider's signature": more.Signatures.Add(SignatureBy(Casters[4], demotion)); break;
                case "a member's signature of something else": more.Signatures.Add(new RecordSignature { SignerAddress = Casters[3].Address, Signature = SignatureBy(Casters[3], _anchor).Signature }); break;
                case "a member twice": more.Signatures.Add(more.Signatures[0]); break;
                case "a signature with leading ones": more.Signatures[0].Signature = Lengthened(more.Signatures[0].Signature, BlockStaging.MaxAttestationSignatureChars); break;
                default: more.Signatures.Add(new RecordSignature { SignerAddress = Casters[3].Address, Signature = "" }); break;
            }
            var block = NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { more });
            Globals.MembershipRunFormHeight = block.Height + 1;
            Assert.Null(MembershipChain.RunRefusal(block));

            Globals.MembershipRunFormHeight = block.Height;
            Assert.Contains(why, MembershipChain.RunRefusal(block));
            var since = DateTime.UtcNow;
            Assert.False(await Take(block));
            Assert.Equal(new[] { RunStep }, StepsSince(since));

            Assert.True(await Take(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { demotion })));
            IsAsSigned(demotion, MembershipChain.RecordFor(Tip + 1));
        }

        /// <summary>The height's other two: the record a chain starts from, whose hash is pinned, carries no signatures, and no signed text is long.</summary>
        [Fact]
        public async Task FromTheHeight_TheAnchorHasNoSignatures_AndNoSignedTextIsLong()
        {
            await StartAtTheHeight();
            var signed = Signed(Passed(_anchor), Casters.Take(3));
            var start = NextBlock(null, new List<CasterMembershipRecord> { signed });
            Assert.Null(MembershipChain.RunRefusal(start));
            Globals.MembershipRunFormHeight = start.Height;
            Assert.Contains("the anchor carries signatures", MembershipChain.RunRefusal(start));
            Assert.False(await Take(start));
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));

            var hold = HoldOver(_anchor, Tip + 1);
            hold.EpochHash = new string('e', MembershipRecordForm.MaxTextChars + 1);
            hold.RecordHash = CasterMembershipStore.ComputeRecordHash(hold);
            Signed(hold, Casters.Take(3));
            var block = NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { hold });
            Assert.Contains("holds a text of more than", MembershipChain.RunRefusal(block));
            Globals.MembershipRunFormHeight = block.Height + 1;
            Assert.Null(MembershipChain.RunRefusal(block));
            Assert.True(await Take(block));                                                                      // below the height the chain's records are kept as they are
            Assert.Equal(hold.RecordHash, CasterMembershipStore.ComputeRecordHash(MembershipChain.RecordFor(Tip + 1)!));
        }

        /// <summary>A seed reset is carried outside the block's hash, signatures included: the stored block holds the seeds', once each and in one spelling.</summary>
        [Fact]
        public async Task ACarriedReset_IsStoredWithTheSeedsSignatures()
        {
            await StartTheChain();
            foreach (var stand in Casters.Take(2)) // whose keys a test has, for two seeds
                if (Globals.BootstrapCasterAddresses.Add(stand.Address)) _seeds.Add(stand.Address);
            var reset = new CasterMembershipRecord
            {
                RecordSeq = _anchor.RecordSeq + 1, EffectiveFromHeight = Tip + 1, PrevRecordHash = _anchor.RecordHash, ChangeType = CasterMembershipStore.BootstrapResetChangeType,
                Casters = SeedNodeService.GetBootstrapSeedPeers().Where(p => !string.IsNullOrEmpty(p.ValidatorAddress))
                    .Select(p => new CasterInfo { Address = p.ValidatorAddress!, PeerIP = (p.PeerIP ?? "").Replace("::ffff:", ""), PublicKey = p.ValidatorPublicKey ?? "" })
                    .OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
            };
            reset.RecordHash = CasterMembershipStore.ComputeRecordHash(reset);
            Signed(reset, Casters.Take(2));
            var block = NextBlock(null, null);
            block.MembershipRecord = AddedTo(reset);
            Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(block));

            var received = Relayed(block);
            await BlockchainData.AddBlock(received);
            foreach (var kept in new[] { received, BlockchainData.GetBlockByHeight(block.Height)! })
            {
                Assert.Equal(block.Hash, kept.GetBlockHash());
                IsAsSigned(reset, kept.MembershipRecord);
            }
        }

        /// <summary>A node with no membership record cannot judge a carried one. It keeps one as large as an election can be, and none larger.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANodeWithoutARecord_KeepsACarriedElection_NotOneLargerThanAnElection(bool larger)
        {
            await Start();
            Globals.VreeActivationHeight = 1;
            var election = Record(8, Tip + 1, "a record not held here", Four, VreeElection.EmergencyElectionChangeType);
            election.EpochHash = new string('a', 64);
            election.SchemeVersion = VreeElection.SchemeVersionV2;
            election.Replaced = new List<string> { larger ? new string('r', MembershipRecordForm.MaxTextChars + 1) : Casters[4].Address };
            election.RecordHash = CasterMembershipStore.ComputeRecordHash(election);
            Signed(election, Four);
            var block = NextBlock(null, null);
            block.MembershipRecord = election;
            Assert.Equal(VreeElection.CarriedVerdict.CannotJudge, VreeElection.JudgeCarried(block));

            Assert.True(await Take(block));
            var stored = BlockchainData.GetBlockByHeight(block.Height)!;
            Assert.Equal(block.Hash, stored.Hash);
            Assert.Equal(larger ? null : election.RecordHash, stored.MembershipRecord?.RecordHash);
        }
    }
}
