using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The slashing digest (slashing design v1 §8) as the chain applies and checks it, from EvidenceRecordHeight: every
    /// evidence row adds an entry in the write that records it (amount 0, or the amount burned), and field 10 of a block's
    /// V2 texts is the digest as of its parent. A text whose digest is not this node's counts for nothing, so one caster
    /// with a wrong digest costs only its own count; a node outvoted by a quorum of otherwise valid texts agreeing on another
    /// digest stops at that block, naming both, and bans and rolls back nothing. Rollback and replay, the undo's failure,
    /// a snapshot restore and a failed burn all leave the digest the chain's. Below the height every text signs '-'. Driven
    /// through ValidateBlock, UpdateTreis, BlockRollbackUtility, the snapshot cycle and AttestationGuard.SignFor, for
    /// committees of three to five.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private static readonly string WrongDigest = new('d', 64);
        private static readonly string OtherWrongDigest = new('e', 64);
        private const string DigestStep = "BlockValidatorService.ValidateBlock()-slashDigest";

        /// <summary>The next block with <paramref name="txs"/>, its member <c>i</c> signing the V2 text with digest <paramref name="digestOf"/>(i) (null: no text).</summary>
        private VfxBlock NextSigned(Func<int, string?> digestOf, params Transaction[] txs)
        {
            var block = NextBlock(null, null, txs);
            if (block.Timestamp <= Globals.LastBlock.Timestamp)
            {
                block.Timestamp = Globals.LastBlock.Timestamp + 1;
                block.Hash = block.GetBlockHash();
                block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producer.Key, Producer.Pub);
            }
            string TextWith(string digest) => AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(block.Height), block.Height, block.Hash,
                block.Validator, block.PrevHash, block.Timestamp, Committee, new List<GaveUpEntry>(), digest));
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                Attestations = _members.Select((m, i) => (m, digest: digestOf(i))).Where(x => x.digest != null).Select(x =>
                {
                    var text = TextWith(x.digest!);
                    return new CasterAttestation { CasterAddress = x.m.Address, Timestamp = TimeUtil.GetTime(), Text = text, Signature = SignatureService.CreateSignature(text, x.m.Key, x.m.Pub) };
                }).ToList(),
            };
            return block;
        }

        /// <summary>Field 10 of every text the stored block at <paramref name="height"/> carries.</summary>
        private static List<string> SignedDigests(long height) =>
            BlockchainData.GetBlockByHeight(height)!.ConsensusCertificate!.Attestations.Select(a => AttestationV2.TryParse(a.Text, out var t) ? t!.Digest : "?").ToList();

        private static string DigestImage() => JsonConvert.SerializeObject(SlashDigest.AllEntries());

        private static List<(string Location, string Message)> RollbacksSince(DateTime since) =>
            BlockDiagnostics.RollbackSnapshot().Where(r => r.TimeUtc >= since).Select(r => (r.Location, r.Message)).ToList();

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task TheDigest_StartsAtTheEvidenceHeight_AndTakesAnEntryForEveryRow_WithAndWithoutABurn(int size)
        {
            await StartTheChain(size);
            await Advance(2);
            var d0 = SlashDigest.Initial();
            Assert.All(SignedDigests(Tip), d => Assert.Equal(d0, d));
            Assert.Empty(SlashDigest.AllEntries());

            // A record that burns nothing: an entry of amount 0, in the block that recorded it, read from the next block on.
            var culprit = _members[^1];
            var h = Tip - 1;
            Assert.True(await Take(Next(Offence(Signers[0], culprit, h))));
            var recordedAt = Tip;
            Assert.All(SignedDigests(recordedAt), d => Assert.Equal(d0, d));
            var e1 = Assert.Single(SlashDigest.AllEntries());
            var d1 = SlashDigest.Next(d0, SlashingEvidence.AttestationKind, culprit.Address, recordedAt, 0M);
            Assert.Equal((1L, recordedAt, SlashingEvidence.AttestationKind, culprit.Address, 0M, Key(culprit, h), d1),
                (e1.Id, e1.Height, e1.Kind, e1.Address, e1.Amount, e1.Source, e1.Digest));
            Assert.Equal(d0, SlashDigest.AsOf(recordedAt - 1));
            Assert.Equal(d1, SlashDigest.AsOf(recordedAt));
            Assert.True(await Take(Next()));
            Assert.All(SignedDigests(Tip), d => Assert.Equal(d1, d));

            // A burn: an entry of the amount burned. The slashed member's text no longer counts, and the chain goes on.
            var victim = _members[0];
            SetBalance(victim, 8_000M);
            Globals.SlashBurnHeight = Tip;
            Assert.True(await Take(Next(Offence(Signers[1], victim, Tip))));
            var burnedAt = Tip;
            var e2 = SlashDigest.AllEntries()[1];
            var d2 = SlashDigest.Next(d1, SlashingEvidence.AttestationKind, victim.Address, burnedAt, 5_000M);
            Assert.Equal((2L, burnedAt, 5_000M, d2), (e2.Id, e2.Height, e2.Amount, e2.Digest));
            Assert.Equal(5_000M, SlashingEvidence.RowsFor(victim.Address).Single().Burned);
            Assert.True(SlashDigest.Chains());
            Assert.True(await Take(Next()));
            Assert.All(SignedDigests(Tip), d => Assert.Equal(d2, d));
        }

        /// <summary>
        /// One caster whose digest is wrong costs only its own count: the block is taken on the others. Where that count was
        /// needed and the wrong digests do not agree, the certificate is refused as any short one is, and the node goes on.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task OneCastersWrongDigest_CostsOnlyItsOwnCount_AndTheChainGoesOn(int size)
        {
            await StartTheChain(size);
            await Advance(2);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            var local = SlashDigest.AsOf(Tip);
            Assert.NotEqual(SlashDigest.Initial(), local);
            var need = ConsensusQuorum.Required(size);

            // Member 0 signs a wrong digest; the rest sign the chain's.
            var tip = Tip;
            Assert.True(await Take(NextSigned(i => i == 0 ? WrongDigest : local)));
            Assert.Equal(tip + 1, Tip);

            // Only need − 1 sign the chain's digest, and the others split over two wrong ones: short, refused, no stop.
            var since = DateTime.UtcNow;
            var split = NextSigned(i => i < need - 1 ? local : (i % 2 == 0 ? WrongDigest : OtherWrongDigest));
            Assert.False(await Take(split));
            var steps = StepsSince(since);
            Assert.Contains(CertStep, steps);
            Assert.DoesNotContain(DigestStep, steps);
            Assert.Equal(tip + 1, Tip);
            Assert.Null(StateTreiStatusService.SlashDigestOutvoted());

            // The refusal's tally names every digest the otherwise valid texts signed, so the split is visible.
            var tally = ConsensusCertificateVerifier.TallyDigests(Relayed(split))!;
            Assert.Equal(local, tally.Local);
            Assert.Null(tally.Outvoting);
            var byDigest = tally.Counts.ToDictionary(c => c.Digest, c => c.Count);
            Assert.Equal(need - 1, byDigest[local]);
            Assert.Equal(size - (need - 1), byDigest.Where(kv => kv.Key != local).Sum(kv => kv.Value));
            Assert.Contains($"{local}: {need - 1} (this node's)", tally.Describe());

            // A block with every member's text is taken afterwards: nothing was stopped, and nothing was marked.
            Assert.True(await Take(Next()));
            Assert.Equal(tip + 2, Tip);
            Assert.Null(StateTreiStatusService.SlashDigestOutvoted());
        }

        /// <summary>
        /// A node whose slashing state is not the chain's (here it recorded an entry no other node did) counts none of the
        /// casters' texts: when a quorum of otherwise valid texts agree on another digest, it stops at the block, naming both
        /// digests, with its tip, rows and entries as they were. A quorum of '-', a quorum split over digests, or a block
        /// that is not on its tip never stops it. Once its state is the chain's again the same block is taken.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task ANodeWhoseDigestIsNotTheChains_StopsWithBothValues_AndNothingElse(int size)
        {
            await StartTheChain(size);
            await Advance(2);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            var chains = SlashDigest.AsOf(Tip);
            var block = NextSigned(_ => chains);

            // This node's table gains an entry the chain never applied.
            var bogus = SlashDigest.Append(DbContext.DB_BtcAttest, SlashingEvidence.AttestationKind, Signers[3].Address, Tip, 0M, "not-the-chains");
            var local = SlashDigest.AsOf(Tip);
            Assert.NotEqual(chains, local);
            var (tip, rows, entries) = (Tip, Image(), DigestImage());

            var since = DateTime.UtcNow; // not a second earlier: the diagnostics ring is shared, and a previous case may have stopped within it
            Assert.False(await Take(block));
            var stop = Assert.Single(RollbacksSince(since), r => r.Location == DigestStep);
            Assert.Contains(chains, stop.Message);
            Assert.Contains(local, stop.Message);
            Assert.Equal((tip, rows, entries), (Tip, Image(), DigestImage()));
            var fault = Assert.Throws<NodeStateFaultException>(() => ConsensusCertificateVerifier.ThrowIfDigestOutvoted(Relayed(block)));
            Assert.Contains(chains, fault.Message);
            Assert.Contains(local, fault.Message);

            Assert.Contains(chains, StateTreiStatusService.SlashDigestOutvoted());
            StateTreiStatusService.SetSynced(Tip); // the mark lifted (as a restore does), to see what else stops the node

            // Not a stop: the block above the tip (a node catching up), a block on another parent, a quorum of '-', a quorum split.
            var ahead = Relayed(block);
            ahead.Height += 1;
            ConsensusCertificateVerifier.ThrowIfDigestOutvoted(ahead);
            var otherParent = Relayed(block);
            otherParent.PrevHash = new string('7', 64);
            ConsensusCertificateVerifier.ThrowIfDigestOutvoted(otherParent);
            int Stops() => RollbacksSince(since).Count(r => r.Location == DigestStep);
            Assert.False(await Take(NextSigned(_ => AttestationV2.None)));
            Assert.False(await Take(NextSigned(i => i == 0 ? chains : new string((char)('0' + i), 64))));
            Assert.Equal(1, Stops());
            Assert.Equal(tip, Tip);
            Assert.Null(StateTreiStatusService.SlashDigestOutvoted());

            // Repaired (the entry the chain never applied is gone) and its mark cleared as a rebuild or restore clears it,
            // the node takes the same block.
            DbContext.DB_BtcAttest.GetCollection<SlashDigestEntry>(SlashDigest.Collection).Delete(bogus.Id);
            Assert.Equal(chains, SlashDigest.AsOf(Tip));
            StateTreiStatusService.SetSynced(Tip);
            Assert.True(await Take(block));
        }

        /// <summary>
        /// The fast rollback across a block that recorded evidence removes its digest entries with its rows; the same block
        /// taken again gives the same entries. A rollback that fails after the undo puts them back with the rows.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(5)]
        public async Task ARollbackAndItsReplay_GiveTheSameDigest_AndAFailedOnePutsItBack(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var below = Tip;
            var carrying = Next(Offence(Signers[0], _members[^1], Tip - 1), Offence(Signers[2], _members[0], Tip - 2));
            Assert.True(await Take(carrying));
            var (rows, entries) = (Image(), DigestImage());
            Assert.Equal(2, SlashDigest.AllEntries().Count);

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(below, Tip);
            Assert.Equal(below, StateData.StateAppliedThrough);
            Assert.Empty(SlashDigest.AllEntries());
            Assert.Equal(SlashDigest.Initial(), SlashDigest.AsOf(Tip));

            Assert.True(await Take(carrying));
            Assert.Equal((rows, entries), (Image(), DigestImage()));
            Assert.True(SlashDigest.Chains());

            StateTreiStatusService.SetSynced(Tip);
            BlockRollbackUtility.ReverseTxForTests = _ => throw new IOException("injected balance step");
            try { Assert.False(await BlockRollbackUtility.RollbackBlocksFast(1)); }
            finally { BlockRollbackUtility.ReverseTxForTests = null; }
            Assert.Equal(below + 1, Tip);
            Assert.Equal(below + 1, StateData.StateAppliedThrough); // put back with the rows: the next block is counted
            Assert.Equal((rows, entries), (Image(), DigestImage()));
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.True(await Take(Next()));
        }

        /// <summary>
        /// A burn is not undone in place: the rollback restores the snapshot below it, whose digest entries come back with
        /// it (an entry recorded before the slot is kept, the burn's is gone), and the same block taken again burns and
        /// records the same entry.
        /// </summary>
        [Fact]
        public async Task ASnapshotRestore_BringsBackItsSlotsDigest_AndTheReplayGivesTheSame()
        {
            await StartTheChain(3);
            await Advance(3);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            var atSlot = DigestImage();
            Assert.Single(SlashDigest.AllEntries());
            var victim = _members[0];
            SetBalance(victim, 8_000M);
            StateTreiStatusService.SetSynced(Tip);
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            Assert.Equal(slot, StateSnapshotService.PickVerifiedSlotForRestore(slot)?.Height);

            Globals.SlashBurnHeight = Tip;
            var carrying = Next(Offence(Signers[1], victim, Tip));
            Assert.True(await Take(carrying));
            var burned = DigestImage();
            Assert.Equal(2, SlashDigest.AllEntries().Count);
            Assert.Contains("moved 5000 VFX", SlashDigest.WhyNotUndoableAbove(slot, DbContext.DB_BtcAttest));

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(slot, Tip);
            Assert.Equal(atSlot, DigestImage());
            Assert.Equal(8_000M, Balance(victim));
            Assert.Equal(slot, StateData.StateAppliedThrough); // the slot's state, replayed to nothing above it
            Assert.Null(SlashDigest.MismatchWithEvidence());

            Assert.True(await Take(carrying));
            Assert.Equal(burned, DigestImage());
            Assert.True(SlashDigest.Chains());
        }

        /// <summary>
        /// The digest entry is one of the burn's writes: a debit that fails, or a failure at the entry's own write, leaves no
        /// row, no slash and no entry. The evidence applied again records one entry of the amount burned.
        /// </summary>
        [Fact]
        public async Task AFailedBurn_LeavesNoDigestEntry()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 5_000M);
            Globals.SlashBurnHeight = Tip;
            var evidence = Offence(Signers[0], culprit, Tip);
            try
            {
                SlashingEvidence.BurnDebitForTests = _ => false;
                Assert.Throws<NodeStateFaultException>(() => SlashingEvidence.OnTransactionApplied(evidence, Tip + 1));
                Assert.Empty(SlashDigest.AllEntries());
                Assert.Empty(SlashingEvidence.AllRows());

                SlashingEvidence.BurnDebitForTests = null;
                SlashingEvidence.AfterEachWriteForTests = i => { if (i == 2) throw new IOException("injected digest write"); };
                Assert.Throws<NodeStateFaultException>(() => SlashingEvidence.OnTransactionApplied(evidence, Tip + 1));
                Assert.Empty(SlashDigest.AllEntries());
                Assert.Empty(SlashingEvidence.AllRows());
                Assert.Null(ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
                Assert.Equal(5_000M, Balance(culprit));
            }
            finally
            {
                SlashingEvidence.BurnDebitForTests = null;
                SlashingEvidence.AfterEachWriteForTests = null;
            }
            Assert.Equal(SlashingEvidence.ApplyOutcome.Recorded, SlashingEvidence.OnTransactionApplied(evidence, Tip + 1));
            var entry = Assert.Single(SlashDigest.AllEntries());
            Assert.Equal((5_000M, Tip + 1), (entry.Amount, entry.Height));
        }

        /// <summary>
        /// AttestationGuard.SignFor fills field 10 with this node's digest as of the block's parent, and refuses a block whose
        /// parent this node does not hold. Below the evidence height it signs '-', and a text with a digest there counts for nothing.
        /// </summary>
        [Fact]
        public async Task TheOnlySigner_SignsTheParentsDigest_FromTheEvidenceHeight_AndDashBelowIt()
        {
            Globals.EvidenceRecordHeight = long.MaxValue;
            await StartTheChain(3);
            await Advance(2);
            var self = _members[0];
            AccountData.GetAccounts().InsertSafe(new Account { Address = self.Address, PublicKey = self.Pub, PrivateKey = self.Key.secret.ToString("x"), IsValidating = true });
            AttestationGuard.ResetForTests();
            try
            {
                // Below the evidence height: '-' signed and required, nothing written.
                var below = NextSigned(_ => AttestationV2.None);
                Assert.Equal(AttestationV2.None, SlashDigest.ForBlock(below));
                var signedBelow = AttestationGuard.SignFor(below, out var whyBelow);
                Assert.True(signedBelow != null, whyBelow);
                Assert.True(AttestationV2.TryParse(signedBelow!.Text, out var fieldsBelow));
                Assert.Equal(AttestationV2.None, fieldsBelow!.Digest);
                Assert.False(await Take(NextSigned(_ => SlashDigest.Initial())));
                Assert.True(await Take(below));
                Assert.All(SignedDigests(Tip), d => Assert.Equal(AttestationV2.None, d));
                Assert.Empty(SlashDigest.AllEntries());

                // From it: nothing for a block whose parent this node does not hold.
                Globals.EvidenceRecordHeight = Tip + 1;
                var onAnotherParent = NextSigned(_ => SlashDigest.Initial());
                onAnotherParent.PrevHash = new string('7', 64);
                onAnotherParent.Hash = onAnotherParent.GetBlockHash();
                Assert.Null(SlashDigest.ForBlock(onAnotherParent));
                Assert.Null(AttestationGuard.SignFor(onAnotherParent, out _));

                // The parent's digest.
                var at = NextSigned(_ => SlashDigest.Initial());
                var signed = AttestationGuard.SignFor(at, out var why);
                Assert.True(signed != null, why);
                Assert.True(AttestationV2.TryParse(signed!.Text, out var fields));
                Assert.Equal(SlashDigest.Initial(), fields!.Digest);
                Assert.Equal(SlashDigest.AsOf(Tip), fields.Digest);
                Assert.True(SignatureService.VerifySignature(self.Address, signed.Text, signed.Signature));
                var ahead = Relayed(at);
                ahead.Height += 1;
                Assert.Null(SlashDigest.ForBlock(ahead));
            }
            finally { AttestationGuard.ResetForTests(); }
        }

        /// <summary>This node's validator account is <paramref name="self"/>, so AttestationGuard.SignFor signs with its key.</summary>
        private static void SignAs(V self) =>
            AccountData.GetAccounts().InsertSafe(new Account { Address = self.Address, PublicKey = self.Pub, PrivateKey = self.Key.secret.ToString("x"), IsValidating = true });

        /// <summary>
        /// Outvoted, a node records it durably ("outvoted at block h", both digests): from then on it judges no block (the
        /// same block delivered again, even with the table repaired, stops it no second time), signs nothing, and no
        /// self-heal rolls it back. The mark holds through a later failure and a restart; only a state marked synced (what a
        /// completed rebuild or restore does) lifts it, and the block is then taken.
        /// </summary>
        [Fact]
        public async Task AnOutvotedNode_IsMarkedDurably_SignsNothing_RollsNothingBack_AndStaysSoAcrossARestart()
        {
            await StartTheChain(3);
            await Advance(2);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            var chains = SlashDigest.AsOf(Tip);
            var block = NextSigned(_ => chains);
            var bogus = SlashDigest.Append(DbContext.DB_BtcAttest, SlashingEvidence.AttestationKind, Signers[3].Address, Tip, 0M, "not-the-chains");
            var local = SlashDigest.AsOf(Tip);
            SignAs(_members[0]);
            AttestationGuard.ResetForTests();
            try
            {
                var tip = Tip;
                var since = DateTime.UtcNow;
                Assert.False(await Take(block));
                var mark = StateTreiStatusService.SlashDigestOutvoted();
                Assert.NotNull(mark);
                Assert.Contains($"outvoted at block {block.Height}", mark);
                Assert.Contains(chains, mark);
                Assert.Contains(local, mark);
                var status = StateTreiStatusService.GetStatus()!;
                Assert.Equal(block.Height, status.SlashDigestOutvotedAt);
                Assert.False(status.IsSynced);

                // Delivered again, and again with the table repaired: refused, no second stop, the mark as it was.
                Assert.False(await Take(block));
                DbContext.DB_BtcAttest.GetCollection<SlashDigestEntry>(SlashDigest.Collection).Delete(bogus.Id);
                Assert.False(await Take(block));
                Assert.Single(RollbacksSince(since), r => r.Location == DigestStep);
                Assert.Equal(mark, StateTreiStatusService.SlashDigestOutvoted());

                // It signs nothing: no attestation, nothing through the signing record (an election record included).
                Assert.Null(AttestationGuard.SignFor(block, out var why));
                Assert.Contains("outvoted", why);
                Assert.Contains("outvoted", SigningRecord.Refusal(Tip + 1));
                Assert.Contains("outvoted", SigningRecord.ElectionRefusal(Tip, Tip + 1, Tip + 1));

                // No self-heal rolls it back, however long it stays stuck with peers ahead.
                Assert.False(await ForkRecoveryUtility.RecoverAsync(Tip, "test"));
                for (var i = 0; i <= ForkRecoveryUtility.VALIDATOR_STUCK_THRESHOLD + 1; i++)
                    Assert.False(await ForkRecoveryUtility.CheckAndRecoverAsync(Tip, Tip + 5, "test"));
                Assert.Equal(tip, Tip);

                // A failure noted later keeps it, and so does a restart.
                StateTreiStatusService.SetFailed("a later failure");
                AttestationGuard.ForgetMemoryForTests();
                StateData.NoteStateAppliedThrough(-1);
                StateData.SeedStateAppliedThroughAtStart();
                Assert.Equal(Tip - 1, StateData.StateAppliedThrough); // held below the tip: its digest is not read
                Assert.Equal(mark, StateTreiStatusService.SlashDigestOutvoted());
                Assert.False(await Take(block));
                Assert.Null(AttestationGuard.SignFor(block, out _));
                Assert.Equal(tip, Tip);

                // A completed rebuild or restore marks the state synced: the mark is gone and the block is taken.
                StateTreiStatusService.SetSynced(Tip);
                Assert.Null(StateTreiStatusService.SlashDigestOutvoted());
                Assert.True(await Take(block));
            }
            finally
            {
                AttestationGuard.ResetForTests();
                ForkRecoveryUtility.ResetTracking();
            }
        }

        /// <summary>
        /// The outvoted mark is written in one write with the failure it brings (IsSynced=false, the reason, the mark and
        /// its height): no stop can leave the failure without the mark, which a restart would restore on its own. A write
        /// that fails changes nothing on disk, yet this process holds the mark, and the failure with it: it judges no block, signs
        /// nothing and rolls nothing back. Written later, the mark holds across a restart, and the state stays held below the tip.
        /// </summary>
        [Fact]
        public async Task AnOutvotedMark_IsOneWrite_AndOneThatCannotBeWritten_StillStopsThisProcess()
        {
            await StartTheChain(3);
            await Advance(2);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            var chains = SlashDigest.AsOf(Tip);
            var block = NextSigned(_ => chains);
            SlashDigest.Append(DbContext.DB_BtcAttest, SlashingEvidence.AttestationKind, Signers[3].Address, Tip, 0M, "not-the-chains");
            StateTreiStatusService.SetSynced(Tip);
            SignAs(_members[0]);
            AttestationGuard.ResetForTests();
            var writes = new List<StateTreiStatus>();
            try
            {
                // The write fails: nothing on disk changed (no failure written apart from the mark), and the process holds it.
                StateTreiStatusService.BeforeMarkWriteForTests = s => { writes.Add(s); throw new IOException("disk gone"); };
                var tip = Tip;
                Assert.False(await Take(block));
                var written = Assert.Single(writes);
                var mark = StateTreiStatusService.SlashDigestOutvoted();
                Assert.NotNull(mark);
                Assert.Contains($"outvoted at block {block.Height}", mark);
                var stored = DbContext.DB_AccountStateTrei.GetCollection<StateTreiStatus>("state_trei_status").FindOne(x => true);
                Assert.Equal((true, (string?)null), (stored.IsSynced, stored.SlashDigestOutvoted));
                Assert.Equal((false, mark), (StateTreiStatusService.GetStatus()!.IsSynced, StateTreiStatusService.GetStatus()!.SlashDigestOutvoted));
                StateData.NoteStateAppliedThrough(Tip + 1);
                Assert.Equal(Tip, StateData.StateAppliedThrough); // held: nothing raises it

                // It judges no block, signs nothing and rolls nothing back in this process.
                Assert.False(await Take(block));
                Assert.Single(writes);
                Assert.Null(AttestationGuard.SignFor(block, out var why));
                Assert.Contains("outvoted", why);
                Assert.Contains("outvoted", SigningRecord.Refusal(Tip + 1));
                Assert.False(await ForkRecoveryUtility.RecoverAsync(Tip, "test"));
                Assert.Equal(tip, Tip);

                // The one write carries the failure, the mark and its height together.
                Assert.False(written.IsSynced);
                Assert.Equal(mark, written.LastFailureReason);
                Assert.Equal(mark, written.SlashDigestOutvoted);
                Assert.Equal(block.Height, written.SlashDigestOutvotedAt);

                // Written once the storage is back: the record holds the mark, and a restart keeps it, takes no restore
                // (startup's first check is the mark) and holds the state below the tip.
                writes.Clear();
                StateTreiStatusService.BeforeMarkWriteForTests = s => writes.Add(s);
                Assert.True(StateTreiStatusService.SetSlashDigestOutvoted(block.Height, mark!));
                Assert.Single(writes);
                var status = StateTreiStatusService.GetStatus()!;
                Assert.False(status.IsSynced);
                Assert.Equal((mark, block.Height), (status.SlashDigestOutvoted, status.SlashDigestOutvotedAt));
                StateData.NoteStateAppliedThrough(-1);
                StateData.SeedStateAppliedThroughAtStart();
                Assert.Equal(Tip - 1, StateData.StateAppliedThrough);
                Assert.Equal(mark, StateTreiStatusService.SlashDigestOutvoted());
                Assert.False(await Take(block));
                Assert.False(await ForkRecoveryUtility.RecoverAsync(Tip, "test"));
                Assert.Equal(tip, Tip);
            }
            finally
            {
                StateTreiStatusService.BeforeMarkWriteForTests = null;
                StateTreiStatusService.SetSynced(Tip);
                AttestationGuard.ResetForTests();
                ForkRecoveryUtility.ResetTracking();
            }
        }

        /// <summary>
        /// A state missing writes (an apply that did not complete, or a burn a stop cut off) is applied through no block
        /// from the one below the tip on: at once when it is marked, and at a restart, whatever blocks are applied on it
        /// after. The next block's digest is then not settled: this node signs nothing for it and counts nothing of it.
        /// A completed rebuild or restore (the state marked synced) settles it, and the same block is signed and taken.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AStateMissingWrites_SettlesNoDigest_AtOnceOrAfterARestart_UntilARepair(bool burnCutOff)
        {
            await StartTheChain(3);
            await Advance(2);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            SignAs(_members[0]);
            AttestationGuard.ResetForTests();
            var priorEnforce = Globals.CertEnforceHeight;
            Globals.CertEnforceHeight = Tip + 1;
            ConsensusAttestationStore.Prune(long.MaxValue);
            try
            {
                var block = Next();
                var chains = SlashDigest.AsOf(Tip);
                Assert.Equal(Tip, StateData.StateAppliedThrough);
                if (burnCutOff) Assert.True(StateTreiStatusService.SetBurnCutOff("a burn cut off by a stop"));
                else StateTreiStatusService.SetIncompleteApply($"Incomplete state application at block {Tip}.");
                Assert.Equal(Tip - 1, StateData.StateAppliedThrough);

                void AssertUnsettled()
                {
                    Assert.Equal(SlashDigest.Unsettled, SlashDigest.ForBlock(block));
                    Assert.Null(AttestationGuard.SignFor(block, out var why));
                    Assert.Contains("not settled", why);
                    Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(Relayed(block)));
                    ConsensusCertificateVerifier.ThrowIfDigestOutvoted(Relayed(block)); // counts nothing: never a stop
                }
                AssertUnsettled();

                // A block applied in full on it does not lift it, nor does a restart.
                StateData.NoteStateAppliedThrough(Tip);
                Assert.Equal(Tip - 1, StateData.StateAppliedThrough);
                StateData.NoteStateAppliedThrough(-1);
                StateData.SeedStateAppliedThroughAtStart();
                Assert.Equal(Tip - 1, StateData.StateAppliedThrough);
                AssertUnsettled();
                var tip = Tip;
                Assert.False(await Take(block));
                Assert.Equal(tip, Tip);
                Assert.Null(StateTreiStatusService.SlashDigestOutvoted());

                // Repaired: the state is marked synced at the tip, as a completed rebuild or restore marks it.
                StateTreiStatusService.SetSynced(Tip);
                Assert.Equal(Tip, StateData.StateAppliedThrough);
                Assert.Equal(chains, SlashDigest.ForBlock(block));
                var signed = AttestationGuard.SignFor(block, out var signWhy);
                Assert.True(signed != null, signWhy);
                Assert.True(AttestationV2.TryParse(signed!.Text, out var fields));
                Assert.Equal(chains, fields!.Digest);
                Assert.True(await Take(block));
                Assert.Equal(Tip, StateData.StateAppliedThrough);
            }
            finally
            {
                Globals.CertEnforceHeight = priorEnforce;
                ConsensusAttestationStore.Prune(long.MaxValue);
                AttestationGuard.ResetForTests();
            }
        }

        /// <summary>
        /// A start that cannot read the record of the state leaves open what the state is applied through: it settles no digest, and no block
        /// is signed or taken. Once the record reads, at the start's check or later, it is as after a start that read it. A record that says
        /// a restore did not end stops the node then.
        /// </summary>
        [Theory]
        [InlineData(true, "synced")]
        [InlineData(false, "synced")]
        [InlineData(false, "missing writes")]
        [InlineData(false, "destroyed by a restore")]
        public async Task AStartThatCannotReadTheRecordOfTheState_SettlesTheDigest_OnceItReads(bool byTheStartsCheck, string says)
        {
            await StartTheChain(3);
            await Advance(2);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            SignAs(_members[0]);
            AttestationGuard.ResetForTests();
            var (priorEnforce, readAgain, resyncing) = (Globals.CertEnforceHeight, StateTreiStatusService.ReadAgainMs, Globals.IsResyncing);
            Globals.CertEnforceHeight = Tip + 1;
            try
            {
                StateTreiStatusService.ReadAgainMs = 5;
                var block = Next();
                StateTreiStatusService.SetSynced(Tip);
                if (says == "missing writes") StateTreiStatusService.SetIncompleteApply("missing writes");
                else if (says != "synced") { StateTreiStatusService.SetFailed("a restore"); StateTreiStatusService.SetRestoreDestroyed(true); }
                var repair = ProbationWhileRunningTests.DamageTheRecord();
                ProbationWhileRunningTests.StartAgain();
                StateData.NoteStateAppliedThrough(-1);
                StartupService.SetLastBlock();
                Assert.Equal(-1, StateData.StateAppliedThrough);
                Assert.Equal(SlashDigest.Unsettled, SlashDigest.ForBlock(block));
                if (byTheStartsCheck) repair();
                Globals.IsResyncing = true;                                                 // the catch-up with peers is left out
                await StartupService.DownloadBlocksOnStart();
                Globals.IsResyncing = resyncing;
                var tip = Tip;
                if (!byTheStartsCheck)
                {
                    Assert.Null(AttestationGuard.SignFor(block, out var why));
                    Assert.Contains("not settled", why);
                    Assert.False(await Take(block));
                    Assert.Equal((-1, tip), (StateData.StateAppliedThrough, Tip));
                    repair();
                    if (says == "synced") Assert.True(await ConsensusCertificateHelper.TakesAtTip(Relayed(block))); // asked before this node signs
                }
                if (says == "synced") Assert.Equal(Tip, StateData.StateAppliedThrough);
                Assert.Equal(says == "synced", await Take(block));
                Assert.Equal(says == "synced" ? tip + 1 : tip, Tip);
                Assert.Equal(says switch { "synced" => tip + 1, "missing writes" => tip - 1, _ => -1 }, StateData.StateAppliedThrough);
                Assert.Equal(says == "destroyed by a restore", SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            }
            finally
            {
                (Globals.CertEnforceHeight, StateTreiStatusService.ReadAgainMs, Globals.IsResyncing) = (priorEnforce, readAgain, resyncing);
                SnapshotRestoreUtility.ClearStateDestroyed();
                StateTreiStatusService.SetSynced(Tip);
                AttestationGuard.ResetForTests();
            }
        }

        /// <summary>
        /// The digest is read only from a state applied through the block's parent: while the tip's state is not yet applied
        /// (the tip moved before its apply, or a rollback, rebuild or restore has the table below it) this node signs nothing
        /// for the next block, and every count of it, validation and the top-up alike, waits (counts nothing, never a stop).
        /// At start the stored tip seeds it, and the same block is signed, completed and taken.
        /// </summary>
        [Fact]
        public async Task TheDigest_IsReadOnlyFromAStateAppliedThroughTheParent_ForSigningAndCounting()
        {
            await StartTheChain(3);
            await Advance(2);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            SignAs(_members[0]);
            AttestationGuard.ResetForTests();
            var priorEnforce = Globals.CertEnforceHeight;
            Globals.CertEnforceHeight = Tip + 1;
            ConsensusAttestationStore.Prune(long.MaxValue);
            try
            {
                var block = Next();
                foreach (var a in block.ConsensusCertificate!.Attestations)
                    ConsensusAttestationStore.TryAdd(block.Height, a.CasterAddress, block.Hash, a, out _);
                Block ToppedUp()
                {
                    var topped = Relayed(block);
                    topped.ConsensusCertificate = null;
                    ConsensusCertificateHelper.TryCompleteCertificateAsync(topped).GetAwaiter().GetResult();
                    return topped;
                }

                StateData.NoteStateAppliedThrough(Tip - 1);
                Assert.Equal(SlashDigest.Unsettled, SlashDigest.ForBlock(block));
                Assert.Null(AttestationGuard.SignFor(block, out var why));
                Assert.Contains("not settled", why);
                Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(Relayed(block)));
                ConsensusCertificateVerifier.ThrowIfDigestOutvoted(Relayed(block));
                Assert.Null(ToppedUp().ConsensusCertificate);
                var tip = Tip;
                Assert.False(await Take(block));
                Assert.Equal(tip, Tip);
                Assert.Null(StateTreiStatusService.SlashDigestOutvoted());

                StateData.NoteStateAppliedThrough(-1);
                StateData.SeedStateAppliedThroughAtStart();
                Assert.Equal(Tip, StateData.StateAppliedThrough);
                Assert.Equal(SlashDigest.AsOf(Tip), SlashDigest.ForBlock(block));
                var signed = AttestationGuard.SignFor(block, out var signWhy);
                Assert.True(signed != null, signWhy);
                Assert.True(AttestationV2.TryParse(signed!.Text, out var fields));
                Assert.Equal(SlashDigest.AsOf(Tip), fields!.Digest);
                Assert.NotNull(ToppedUp().ConsensusCertificate);
                Assert.True(await Take(block));
                Assert.Equal(Tip, StateData.StateAppliedThrough);
            }
            finally
            {
                Globals.CertEnforceHeight = priorEnforce;
                ConsensusAttestationStore.Prune(long.MaxValue);
                AttestationGuard.ResetForTests();
            }
        }

        /// <summary>
        /// The attach and the top-up count a text with a wrong digest for nothing, as validation does: one caster's costs only
        /// its own entry (the top-up's certificate leaves it out), and a certificate all of whose texts sign another digest
        /// is neither attached nor completed.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(5)]
        public async Task TheAttachAndTheTopUp_CountNoTextWithAWrongDigest(int size)
        {
            await StartTheChain(size);
            await Advance(2);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            var local = SlashDigest.AsOf(Tip);
            var need = ConsensusQuorum.Required(size);
            var (priorEnforce, priorCaster) = (Globals.CertEnforceHeight, Globals.IsBlockCaster);
            Globals.CertEnforceHeight = Tip + 1;
            Globals.IsBlockCaster = false;
            try
            {
                async Task<ConsensusCertificate?> TopUp(VfxBlock b)
                {
                    ConsensusAttestationStore.Prune(long.MaxValue);
                    foreach (var a in b.ConsensusCertificate!.Attestations)
                        ConsensusAttestationStore.TryAdd(b.Height, a.CasterAddress, b.Hash, a, out _);
                    var topped = Relayed(b);
                    topped.ConsensusCertificate = null;
                    await ConsensusCertificateHelper.TryCompleteCertificateAsync(topped);
                    return topped.ConsensusCertificate;
                }

                var oneWrong = NextSigned(i => i == 0 ? WrongDigest : local);
                Assert.True(await ConsensusCertificateHelper.TryAttachCertificateAsync(Relayed(oneWrong), oneWrong.Validator, maxPollRounds: 0));
                var completed = await TopUp(oneWrong);
                Assert.NotNull(completed);
                Assert.Equal(need, completed!.Attestations.Count);
                Assert.DoesNotContain(completed.Attestations, a => a.CasterAddress == _members[0].Address);

                var allWrong = NextSigned(_ => WrongDigest);
                Assert.False(await ConsensusCertificateHelper.TryAttachCertificateAsync(Relayed(allWrong), allWrong.Validator, maxPollRounds: 0));
                Assert.Null(await TopUp(allWrong));

                // The completed certificate is the one validation takes.
                var taken = Relayed(oneWrong);
                taken.ConsensusCertificate = completed;
                Assert.True(await BlockValidatorService.ValidateBlock(taken, false));
            }
            finally
            {
                (Globals.CertEnforceHeight, Globals.IsBlockCaster) = (priorEnforce, priorCaster);
                ConsensusAttestationStore.Prune(long.MaxValue);
            }
        }

        /// <summary>
        /// The node's own check of its table against its evidence rows (S3): a table that matches passes; at start one that
        /// lost an entry, or holds an entry no row gives, flags the state for a restore or rebuild. A restore from a slot that
        /// holds the evidence rows without their entries (as one an older build took) is not marked good: it flags the
        /// state instead of signing from an empty table.
        /// </summary>
        [Fact]
        public async Task ATableThatIsNotTheEvidenceRows_IsFlagged_AtStartAndAfterARestoreFromASlotWithoutIt()
        {
            await StartTheChain(3);
            await Advance(3);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            Assert.True(await Take(Next(Offence(Signers[2], _members[0], Tip - 1))));
            Assert.Null(SlashDigest.MismatchWithEvidence());
            Assert.Null(SlashDigest.CheckAgainstEvidence("at startup"));
            Assert.False(StateTreiStatusService.NeedsRepair());

            // A restore from a slot whose digest entries are missing.
            StateTreiStatusService.SetSynced(Tip);
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            var manifest = StateSnapshotService.PickVerifiedSlotForRestore(slot);
            Assert.Equal(slot, manifest?.Height);
            DbContext.DB_Snapshot.GetCollection($"s{manifest!.SlotId}_slashdig").DeleteAll();
            manifest.RowDigests = null; // as an older build marked it: no digests of its tables, so the restore uses it
            SnapshotManifest.GetManifest()!.Upsert(manifest);
            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(slot));
            Assert.Equal(2, SlashingEvidence.AllRows().Count);
            Assert.Empty(SlashDigest.AllEntries());
            Assert.Contains("has 0 slashing digest entries", SlashDigest.MismatchWithEvidence());
            Assert.True(StateTreiStatusService.NeedsRepair());
            Assert.False(StateTreiStatusService.IsSynced());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);

            // At start: an entry lost, then one no row gives, each flags the state.
            foreach (var row in SlashingEvidence.AllRows().OrderBy(r => r.RecordedAtHeight))
                SlashDigest.Append(DbContext.DB_BtcAttest, row.Kind, row.Address, row.RecordedAtHeight, row.Burned, row.Key);
            Assert.Null(SlashDigest.MismatchWithEvidence());
            StateTreiStatusService.SetSynced(Tip);
            var last = SlashDigest.AllEntries()[^1];
            DbContext.DB_BtcAttest.GetCollection<SlashDigestEntry>(SlashDigest.Collection).Delete(last.Id);
            Assert.NotNull(SlashDigest.CheckAgainstEvidence("at startup"));
            Assert.True(StateTreiStatusService.NeedsRepair());

            DbContext.DB_BtcAttest.GetCollection<SlashDigestEntry>(SlashDigest.Collection).Insert(last);
            Assert.Null(SlashDigest.MismatchWithEvidence());
            SlashDigest.Append(DbContext.DB_BtcAttest, SlashingEvidence.AttestationKind, Signers[3].Address, Tip, 0M, "not-the-chains");
            Assert.Contains("not-the-chains", SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// A slot marked with the digests of its tables, whose digest entries are then missing, is not restored: the restore finds it does
        /// not hold the rows it was marked with before anything is wiped, and the state stays as it was.
        /// </summary>
        [Fact]
        public async Task ASlotThatLostItsDigestEntries_IsNotRestored_AndTheStateIsLeftAsItWas()
        {
            await StartTheChain(3);
            await Advance(3);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            Assert.True(await Take(Next(Offence(Signers[2], _members[0], Tip - 1))));
            StateTreiStatusService.SetSynced(Tip);
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            var manifest = StateSnapshotService.PickVerifiedSlotForRestore(slot);
            Assert.Equal(slot, manifest?.Height);
            Assert.NotNull(manifest!.RowDigests);
            var entries = SlashDigest.AllEntries().Count;
            Assert.True(entries > 0);
            DbContext.DB_Snapshot.GetCollection($"s{manifest.SlotId}_slashdig").DeleteAll();

            Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(slot));
            Assert.Null(StateSnapshotService.PickVerifiedSlotForRestore(slot)); // passed over and marked invalid
            Assert.Equal(2, SlashingEvidence.AllRows().Count);
            Assert.Equal(entries, SlashDigest.AllEntries().Count);           // nothing was wiped
            Assert.Null(SlashDigest.MismatchWithEvidence());
            Assert.False(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
            Assert.True(StateTreiStatusService.IsSynced());
        }

        /// <summary>
        /// A rebuild of the state from the chain gives the same evidence rows and the same digest table, entry for entry. While
        /// it replays, the digest of the block on the tip is not settled: nothing is signed or counted against a part-built table.
        /// </summary>
        [Fact]
        public async Task ARebuild_GivesTheSameTable_AndItsReplayIsNeverSignedFrom()
        {
            await StartTheChain(3);
            await Advance(3);
            Assert.True(await Take(Next(Offence(Signers[0], _members[^1], Tip - 1))));
            Assert.True(await Take(Next()));
            Assert.True(await Take(Next(Offence(Signers[2], _members[0], Tip - 1), Offence(Signers[1], _members[1], Tip - 2))));
            Assert.True(await Take(Next()));
            var (rows, entries) = (Image(), DigestImage());
            Assert.Equal(3, SlashDigest.AllEntries().Count);
            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).FindAll().ToList();
            foreach (var b in AppliedBlocks)
                if (BlockchainData.GetBlockByHeight(b.Height) == null) BlockchainData.GetBlocks().InsertSafe(b);
            var next = Next();
            string? duringReplay = null;
            BlockRollbackUtility.StateWipedForTests = () =>
            {
                // The bonds this harness wrote by hand, as the chain would give them back.
                foreach (var row in bonds) Bond(row);
                duringReplay = SlashDigest.ForBlock(next);
            };
            try { await BlockRollbackUtility.ResetTreis(); }
            finally { BlockRollbackUtility.StateWipedForTests = null; }
            Assert.Equal(SlashDigest.Unsettled, duringReplay);
            Assert.Equal((rows, entries), (Image(), DigestImage()));
            Assert.Null(SlashDigest.MismatchWithEvidence());
            Assert.Equal(Tip, StateData.StateAppliedThrough);
        }
    }
}
