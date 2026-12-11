using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The ejection cap (Globals.SlashEjectionCapHeight): in any window of Globals.SigningRecordBlocks blocks evidence ejects
    /// at most max(2, floor(N / 10)) addresses, N the seats in force at the block. The offence past it is recorded, burns
    /// nothing, ejects nobody and is held, with a Held digest entry after its own; burning then pauses on the whole chain,
    /// whatever the window, until a pinned resume (Globals.SlashResumes): its block writes only its digest entry, and from
    /// the next block, whose texts sign a digest covering it, the pause ends and the held offences it lists burn, once. Corrections and every kind (attestation, finality) count alike. Below the cap height nothing changes.
    /// Driven through VerifyTX at a height, ValidateBlock and UpdateTreis, the fast rollback, a snapshot restore and a
    /// rebuild, with seat sets of three to 512 and ValidatorSeats.MaxSeats.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private readonly (long Cap, IReadOnlyList<SlashResume> Resumes) _priorCap = (Globals.SlashEjectionCapHeight, Globals.SlashResumes);

        /// <summary>Called by Dispose: the cap's height and the resume list, put back.</summary>
        private void RestoreCapGlobals() => (Globals.SlashEjectionCapHeight, Globals.SlashResumes) = _priorCap;

        private static void Resume(params SlashResume[] resumes) => Globals.SlashResumes = resumes;

        private static SlashResume ResumeAt(long height, params (V Who, string Key)[] held) =>
            new(height, held.Select(h => new SlashHeldBurn(h.Who.Address, h.Key)).ToList());

        private static decimal BalanceOf(V v) => StateData.GetSpecificAccountStateTrei(v.Address)!.Balance;

        /// <summary>
        /// <see cref="StartFinality"/> with <paramref name="seats"/> seats, <paramref name="culprits"/> of them voters holding a
        /// bond from block 1 and 8,000 VFX (the first is the harness's voter), and the evidence window
        /// <paramref name="window"/> blocks. The chain is taken past checkpoint F + 3, and the cap and the burn heights are set
        /// at checkpoint F + 2. Returns the voters.
        /// </summary>
        private async Task<List<V>> StartCap(int seats, int culprits, long window = Globals.SigningRecordStandardBlocks)
        {
            await StartFinality(seats);
            Globals.SigningRecordBlocks = window;
            var voters = new List<V> { _voter };
            for (var i = 1; i < culprits; i++)
            {
                var v = NewKey();
                Bond(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 8_000M, Nonce = 0 });
                voters.Add(v);
            }
            var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
            var set = sets.FindById(Globals.SeatPopulationHeight)!;
            var members = set.Members.Where(m => m != _voter.Address).Take(seats - culprits).Concat(voters.Select(v => v.Address))
                .OrderBy(a => a, StringComparer.Ordinal).ToList();
            Assert.Equal(seats, members.Count);
            sets.Upsert(new SeatSetRow { ChangePointHeight = set.ChangePointHeight, Members = members });
            await AdvanceThrough(At(F + 3));
            (Globals.SlashEjectionCapHeight, Globals.SlashBurnHeight, Globals.FinalitySlashBurnHeight) = (At(F + 2), At(F + 2), At(F + 2));
            return voters;
        }

        /// <summary>The newest target epoch a block at <paramref name="height"/> takes a vote for (at or below its own epoch).</summary>
        private static long NewestTarget(long height) => FinalityVote.EpochOf(height) - 1;

        /// <summary>Double votes of each of <paramref name="culprits"/> for <paramref name="target"/>, all sent by <paramref name="from"/> for one block.</summary>
        private static Transaction[] DoubleVotes(V from, IEnumerable<V> culprits, long target)
        {
            var nonce = AccountStateTrei.GetNextNonce(from.Address);
            return culprits.Select((c, i) => SentAt(from, DoubleVote(c, F, target), nonce + i)).ToArray();
        }

        /// <summary>Asserts <paramref name="v"/>'s offence <paramref name="key"/> was held at <paramref name="at"/>: its row, its two entries, its bond and balance untouched.</summary>
        private static void AssertHeld(V v, string key, long at, decimal balance)
        {
            var row = SlashingEvidence.Row(key)!;
            Assert.Equal((true, 0M, at, (long?)null, false), (row.Held, row.Burned, row.RecordedAtHeight, row.HeldBurnedAtHeight, row.DebitPending));
            Assert.Null(ValidatorBond.Row(v.Address)!.SlashedAtHeight);
            Assert.Equal(balance, BalanceOf(v));
            var entries = SlashDigest.AllEntries().Where(e => e.Source == key || e.Source == SlashResumes.HeldSourceOf(key)).ToList();
            Assert.Equal(2, entries.Count);
            Assert.Equal((row.Kind, v.Address, at, 0M), (entries[0].Kind, entries[0].Address, entries[0].Height, entries[0].Amount));
            Assert.Equal((SlashDigest.HeldKind, v.Address, at, 0M), (entries[1].Kind, entries[1].Address, entries[1].Height, entries[1].Amount));
            Assert.Equal(entries[0].Id + 1, entries[1].Id);
        }

        // ── The cap ─────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The cap is two for a small set and a tenth of the seats (rounded down) for a large one. In one block, the first cap
        /// offences burn and eject; the next, valid at its height as any other, is held, and from it burning is paused.
        /// </summary>
        [Theory]
        [InlineData(3, 2)]
        [InlineData(5, 2)]
        [InlineData(19, 2)]
        [InlineData(20, 2)]
        [InlineData(30, 3)]
        [InlineData(64, 6)]
        [InlineData(512, 51)]
        [InlineData(-1, 51)]
        public async Task TheCapIsTwoOrATenthOfTheSeats_TheOffencePastItIsHeld_AndBurningPauses(int seats, int cap)
        {
            var n = seats < 0 ? ValidatorSeats.MaxSeats : seats;
            var voters = await StartCap(n, cap + 1);
            Assert.Equal(cap, SlashingEvidence.EjectionCap(n));
            Assert.Equal(n, SlashingEvidence.SeatsInForce(Tip + 1));

            var votes = DoubleVotes(Signers[0], voters, F + 2);
            var (valid, why) = await Verify(Sent(Signers[3], DoubleVote(voters[^1], F, F + 2)), Tip + 1);
            Assert.True(valid, why);
            var parent = SlashDigest.AsOf(Tip);
            Assert.True(await Take(Next(votes)));
            foreach (var v in voters.Take(cap))
            {
                Assert.Equal(5_000M, SlashingEvidence.Row(DoubleKey(v, F + 2))!.Burned);
                Assert.Equal(Tip, ValidatorBond.Row(v.Address)!.SlashedAtHeight);
                Assert.Equal(3_000M, BalanceOf(v));
            }
            var last = voters[^1];
            AssertHeld(last, DoubleKey(last, F + 2), Tip, 8_000M);
            Assert.Equal(cap, SlashingEvidence.EjectionsInWindow(Tip + 1, sameBlock: false));
            Assert.True(SlashingEvidence.BurnPaused(Tip + 1));
            Assert.False(SlashingEvidence.BurnPaused(Tip));                        // as the block's parent left it
            Assert.False(ValidatorBond.SlashedBefore(last.Address, Tip + 1));
            Assert.Null(SlashDigest.MismatchWithEvidence());

            // The digest runs through every entry in order: the burns', then the held row's own and its hold.
            var expected = parent;
            foreach (var e in SlashDigest.AllEntries().Where(e => e.Height == Tip))
                expected = SlashDigest.Next(expected, e.Kind, e.Address, e.Height, e.Amount);
            Assert.Equal(expected, SlashDigest.AsOf(Tip));
            Assert.Equal(SlashDigest.HeldKind, SlashDigest.AllEntries()[^1].Kind);
        }

        /// <summary>
        /// Offences in separate blocks: two burn, the third is held, and while burning is paused every later offence is held
        /// as well, even once the burns have left the window; with burning paused the per-signer cap of rows that burn nothing
        /// bounds a held signer's rows.
        /// </summary>
        [Fact]
        public async Task WhilePaused_EveryLaterOffenceIsHeld_EvenPastTheWindow_AndTheRowCapBoundsThem()
        {
            const long window = 40;
            var voters = await StartCap(5, 4, window);
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[0], F, F + 2)))));
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[1], F, F + 2)))));
            Assert.False(SlashingEvidence.BurnPaused(Tip + 1));
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[2], F, F + 2)))));
            AssertHeld(voters[2], DoubleKey(voters[2], F + 2), Tip, 8_000M);
            var pausedAt = Tip;

            // The window slides past both burns: none is counted, and burning is still paused.
            await Advance((int)window + 1);
            Assert.Equal(0, SlashingEvidence.EjectionsInWindow(Tip + 1));
            Assert.True(SlashingEvidence.BurnPaused(Tip + 1));
            var culprit = voters[3];
            var first = NewestTarget(Tip + 1) - (SlashingEvidence.MaxRowsPerSigner - 1);
            Assert.True(await Take(Next(Enumerable.Range(0, SlashingEvidence.MaxRowsPerSigner)
                .Select(i => SentAt(Signers[1], DoubleVote(culprit, F, first + i), AccountStateTrei.GetNextNonce(Signers[1].Address) + i)).ToArray())));
            for (var i = 0; i < SlashingEvidence.MaxRowsPerSigner; i++)
                AssertHeld(culprit, DoubleKey(culprit, first + i), Tip, 8_000M);
            Assert.Equal(pausedAt, SlashingEvidence.PausedSince(Tip + 1, null, sameBlock: false));

            // A seventeenth offence of the held signer would burn nothing, and is refused at its height and in a block.
            var more = Sent(Signers[2], SurroundVote(culprit, (F, first + 2), (F + 1, first + 1)));
            Assert.Contains($"{SlashingEvidence.MaxRowsPerSigner} offences", (await Verify(more, Tip + 1)).Why);
            Assert.False(await Take(Next(more)));
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// The window is the cap's: an ejection counts in the window of blocks ending at a block until it is more than the
        /// window below it. An offence one block before the first burn leaves the window is held; rolled back in place, the
        /// pause goes with its block, and the same offence one block later burns.
        /// </summary>
        [Fact]
        public async Task TheWindowSlides_AndARollbackAcrossThePauseTakesItBack()
        {
            const long window = 20;
            var voters = await StartCap(5, 3, window);
            if (Tip % 2 == 1) await Advance(1);                                 // the first burn at an odd block: the held block below at an even one
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[0], F, F + 2)))));
            var firstBurn = Tip;
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[1], F, F + 2)))));
            Assert.Equal(2, SlashingEvidence.EjectionsInWindow(firstBurn + window - 1));
            Assert.Equal(1, SlashingEvidence.EjectionsInWindow(firstBurn + window));

            // One block before the first burn leaves the window: held.
            await AdvanceThrough(firstBurn + window - 2);
            var below = Tip;
            var (rows, digest) = (Image(), DigestImage());
            var target = NewestTarget(Tip + 1);
            Assert.True(await Take(Next(Sent(Signers[1], DoubleVote(voters[2], F, target)))));
            AssertHeld(voters[2], DoubleKey(voters[2], target), Tip, 8_000M);
            Assert.True(SlashingEvidence.BurnPaused(Tip + 1));

            // A fast rollback across it takes the row, both its entries and the pause.
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(below, Tip);
            Assert.Equal((rows, digest), (Image(), DigestImage()));
            Assert.False(SlashingEvidence.BurnPaused(Tip + 1));

            // One block later the first burn has left the window: the same offence burns.
            Assert.True(await Take(Next()));
            Assert.Equal(firstBurn + window - 1, Tip);
            Assert.True(await Take(Next(Sent(Signers[1], DoubleVote(voters[2], F, target)))));
            var row = SlashingEvidence.Row(DoubleKey(voters[2], target))!;
            Assert.Equal(((bool?)null, 5_000M), (row.Held, row.Burned));
            Assert.Equal(Tip, ValidatorBond.Row(voters[2].Address)!.SlashedAtHeight);
            Assert.False(SlashingEvidence.BurnPaused(Tip + 1));
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        // ── The resume ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A resume's block writes its digest entry and nothing else: burning is still paused there. From the next block the
        /// pause is over, and the held offences it lists burn there, before the block's transactions, once: the stake, the
        /// bond slashed at that block, the row marked, a HeldBurn entry. A held offence it does not list stays held. Its burns
        /// are a release's, not counted against the cap.
        /// </summary>
        [Fact]
        public async Task AResume_EndsThePause_BurnsTheHeldOffencesItListsOnce_AndBurningResumesFromIt()
        {
            const long window = 30;
            var voters = await StartCap(6, 5, window);
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[0], F, F + 2)), Sent(Signers[1], DoubleVote(voters[1], F, F + 2)))));
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[2], F, F + 2)))));
            var heldKey = DoubleKey(voters[2], F + 2);
            AssertHeld(voters[2], heldKey, Tip, 8_000M);
            await Advance((int)window + 1);
            var otherTarget = NewestTarget(Tip + 1);
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[3], F, otherTarget)))));
            var otherKey = DoubleKey(voters[3], otherTarget);
            AssertHeld(voters[3], otherKey, Tip, 8_000M);

            var at = Tip + 2;
            Resume(ResumeAt(at, (voters[2], heldKey)));
            SlashResumes.Validate(Globals.SlashResumes, Globals.SlashBurnHeight);

            // Below its block nothing changes, and burning is still paused.
            var before = (Image(), DigestImage(), BondImage(voters[2]), BalanceOf(voters[2]));
            Assert.True(await Take(Next()));
            Assert.Equal(before, (Image(), DigestImage(), BondImage(voters[2]), BalanceOf(voters[2])));
            Assert.True(SlashingEvidence.BurnPaused(at, sameBlock: false));
            Assert.Contains("burning is paused", SlashingEvidence.HoldReason(at, DbContext.DB_BtcAttest));   // evidence in the resume's block is held

            // At its block: its entry, chained on the last, and nothing else; burning is still paused there.
            var parent = SlashDigest.AsOf(Tip);
            Assert.True(await Take(Next()));
            Assert.Equal(at, Tip);
            Assert.Equal(before.Item1, Image());
            Assert.Equal((before.Item3, before.Item4), (BondImage(voters[2]), BalanceOf(voters[2])));
            var resumeEntry = Assert.Single(SlashDigest.AllEntries(), e => e.Height == at);
            Assert.Equal((SlashDigest.ResumeKind, SlashDigest.ResumeAddress, 0M, SlashResumes.ResumeSourceOf(at)), (resumeEntry.Kind, resumeEntry.Address, resumeEntry.Amount, resumeEntry.Source));
            Assert.Equal(SlashDigest.Next(parent, SlashDigest.ResumeKind, SlashDigest.ResumeAddress, at, 0M), resumeEntry.Digest);
            Assert.True(SlashingEvidence.BurnPaused(at, sameBlock: true));
            Assert.False(SlashingEvidence.BurnPaused(at + 1));

            // From the next block: the listed offence burns, before the block's evidence, which burns too.
            var effect = at + 1;
            Assert.True(await Take(Next(Sent(Signers[1], DoubleVote(voters[4], F, NewestTarget(Tip + 1))))));
            Assert.Equal(effect, Tip);
            var row = SlashingEvidence.Row(heldKey)!;
            Assert.Equal((true, 5_000M, (long?)effect, false), (row.Held, row.Burned, row.HeldBurnedAtHeight, row.DebitPending));
            Assert.Equal(effect, ValidatorBond.Row(voters[2].Address)!.SlashedAtHeight);
            Assert.Equal(3_000M, BalanceOf(voters[2]));
            Assert.Equal(5_000M, SlashingEvidence.BurnedInBlock(voters[2].Address, effect));
            var entries = SlashDigest.AllEntries().Where(e => e.Height == effect).ToList();
            Assert.Equal((SlashDigest.HeldBurnKind, voters[2].Address, 5_000M, SlashResumes.HeldBurnSourceOf(heldKey)), (entries[0].Kind, entries[0].Address, entries[0].Amount, entries[0].Source));
            Assert.Equal(SlashDigest.Next(resumeEntry.Digest, SlashDigest.HeldBurnKind, voters[2].Address, effect, 5_000M), entries[0].Digest);
            Assert.Equal((SlashingEvidence.FinalityDoubleKind, voters[4].Address, 5_000M), (entries[1].Kind, entries[1].Address, entries[1].Amount));
            Assert.Equal(3_000M, BalanceOf(voters[4]));
            AssertHeld(voters[3], otherKey, at - 2, 8_000M);                          // not listed: still held
            Assert.False(SlashingEvidence.BurnPaused(Tip + 1));
            Assert.Equal(1, SlashingEvidence.EjectionsInWindow(Tip + 1));             // the resume's burn is not counted
            Assert.Null(SlashDigest.MismatchWithEvidence());

            // Once: a later block writes nothing more, and evidence against the burned address is refused.
            var burned = (Image(), DigestImage(), BondImage(voters[2]), BalanceOf(voters[2]));
            Assert.True(await Take(Next()));
            Assert.Equal(burned, (Image(), DigestImage(), BondImage(voters[2]), BalanceOf(voters[2])));
            Assert.Contains("already slashed", await Refusal(DoubleVote(voters[2], F, NewestTarget(Tip + 1))));
            Assert.Equal(0, SlashingEvidence.ApplyResumes(at, "root"));
            Assert.Equal(0, SlashingEvidence.ApplyResumes(effect, "root"));

            // A correction gives a resume's burn back as any other: the pinned amount, the bond's slash at the block it burned.
            Pin(new SlashCorrection(voters[2].Address, heldKey, Tip + 1, 5_000M));
            Assert.True(await Take(Next()));
            Assert.Equal(8_000M, BalanceOf(voters[2]));
            Assert.Equal(((long?)effect, (long?)Tip), (ValidatorBond.Row(voters[2].Address)!.SlashedAtHeight, ValidatorBond.Row(voters[2].Address)!.SlashCorrectedAtHeight));
            Assert.Equal(Tip, SlashingEvidence.Row(heldKey)!.CorrectedAtHeight);
            Assert.Null(SlashDigest.MismatchWithEvidence());

            // A list that names an offence twice does not start a node.
            Assert.Throws<FormatException>(() => SlashResumes.Validate(new[] { ResumeAt(at, (voters[2], heldKey)), ResumeAt(at + 5, (voters[2], heldKey)) }, Globals.SlashBurnHeight));
        }

        /// <summary>
        /// When the pause came from a bug the release corrects the burns and resumes with no held burns: the corrected burns
        /// leave the count, so the next offence after the resume's block burns, while the held one stays held and burns nothing.
        /// </summary>
        [Fact]
        public async Task ACorrectionAndAResumeWithNoHeldBurns_ResumeBurning_AndTheCorrectedBurnsLeaveTheCount()
        {
            var voters = await StartCap(5, 4);
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[0], F, F + 2)), Sent(Signers[1], DoubleVote(voters[1], F, F + 2)))));
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[2], F, F + 2)))));
            AssertHeld(voters[2], DoubleKey(voters[2], F + 2), Tip, 8_000M);
            var at = Tip + 1;
            Pin(new SlashCorrection(voters[0].Address, DoubleKey(voters[0], F + 2), at, 5_000M), new SlashCorrection(voters[1].Address, DoubleKey(voters[1], F + 2), at, 5_000M));
            Resume(ResumeAt(at));
            SlashResumes.Validate(Globals.SlashResumes, Globals.SlashBurnHeight);

            Assert.True(await Take(Next()));
            Assert.Equal(at, Tip);
            Assert.Equal((8_000M, 8_000M), (BalanceOf(voters[0]), BalanceOf(voters[1])));
            Assert.True(SlashingEvidence.BurnPaused(at, sameBlock: true));         // the resume takes effect at the next block
            Assert.True(await Take(Next(Sent(Signers[1], DoubleVote(voters[3], F, F + 3)))));
            Assert.Equal(1, SlashingEvidence.EjectionsInWindow(Tip + 1));             // the corrected burns are not counted
            Assert.Equal(5_000M, SlashingEvidence.Row(DoubleKey(voters[3], F + 3))!.Burned);
            Assert.Equal(3_000M, BalanceOf(voters[3]));
            AssertHeld(voters[2], DoubleKey(voters[2], F + 2), at - 1, 8_000M);
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// Attestation offences count with the rest: two burn, the third and fourth are held. A resume's burn (the block after
        /// its own) moves VFX and changes a row recorded below it, so the fast rollback restores the snapshot below it and the
        /// replay burns again;
        /// a snapshot restore and a rebuild from the chain give the same rows, entries, bonds and balances.
        /// </summary>
        [Fact]
        public async Task AttestationOffences_CountToo_AndAHeldBurnSurvivesARollbackARestoreAndARebuild()
        {
            await StartTheChain(5);
            await Advance(3);
            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).FindAll().ToList();
            var (c1, c2, c3, c4) = (_members[4], _members[3], _members[2], _members[1]);
            Globals.SlashEjectionCapHeight = Tip;
            Globals.SlashBurnHeight = Tip;
            Assert.Equal(0, SlashingEvidence.SeatsInForce(Tip + 1));             // no seats: the cap is two
            Assert.True(await Take(Next(Offence(Signers[0], c1, Tip), Offence(Signers[1], c2, Tip))));
            Assert.Equal((10M, 10M), (SlashingEvidence.Row(Key(c1, Tip - 1))!.Burned, SlashingEvidence.Row(Key(c2, Tip - 1))!.Burned));
            Assert.True(await Take(Next(Offence(Signers[0], c3, Tip))));
            var held3 = Key(c3, Tip - 1);
            AssertHeld(c3, held3, Tip, 10M);
            Assert.True(await Take(Next(Offence(Signers[0], c4, Tip))));
            AssertHeld(c4, Key(c4, Tip - 1), Tip, 10M);

            StateTreiStatusService.SetSynced(Tip);
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            Assert.Equal(slot, StateSnapshotService.PickVerifiedSlotForRestore(slot)?.Height);
            string State() => string.Join("\n", Image(), DigestImage(), BondImage(c3), BondImage(c4), BalanceOf(c3), BalanceOf(c4));
            var atSlot = State();

            Resume(ResumeAt(slot + 1, (c3, held3)));
            var resuming = Next();
            Assert.True(await Take(resuming));
            Assert.Equal((10M, (long?)null), (BalanceOf(c3), ValidatorBond.Row(c3.Address)!.SlashedAtHeight));   // its block burns nothing
            var carrying = Next();
            Assert.True(await Take(carrying));
            Assert.Equal((0M, (long?)(slot + 2)), (BalanceOf(c3), ValidatorBond.Row(c3.Address)!.SlashedAtHeight));
            var burned = State();
            Assert.Contains("was changed above block", SlashingEvidence.WhyNotUndoableAbove(slot));

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(2));
            Assert.Equal(slot, Tip);
            Assert.Equal(atSlot, State());
            Assert.True(SlashingEvidence.BurnPaused(slot + 1, sameBlock: false));    // the resume is pinned at the next block, in effect at the one after
            Assert.False(SlashingEvidence.BurnPaused(slot + 2, sameBlock: false));
            Assert.True(await Take(resuming));
            Assert.True(await Take(carrying));
            Assert.Equal(burned, State());
            Assert.Null(SlashDigest.MismatchWithEvidence());

            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(Tip));
            Assert.Equal(burned, State());
            Assert.Null(SlashDigest.MismatchWithEvidence());

            foreach (var b in AppliedBlocks)
                if (BlockchainData.GetBlockByHeight(b.Height) == null) BlockchainData.GetBlocks().InsertSafe(b);
            BlockRollbackUtility.StateWipedForTests = () =>
            {
                foreach (var row in bonds) Bond(row);
                SeedAccounts();
                foreach (var caster in Casters)
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = caster.Address, Balance = 10M, Nonce = 0 });
            };
            try { await BlockRollbackUtility.ResetTreis(); }
            finally { BlockRollbackUtility.StateWipedForTests = null; }
            Assert.Equal(burned, State());
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// A held burn that finds nothing to burn (an offence not held, one another address's, one already burned, an address
        /// already slashed) writes nothing where the resume takes effect; the resume's own block writes its entry, so the
        /// digest from that block is not the one a node without the resume signs; and the node's own check finds a resume or a
        /// held burn crossed unapplied.
        /// </summary>
        [Fact]
        public async Task AHeldBurnThatFindsNothingToBurn_ChangesNothing_ButTheResumesEntry_AndOneCrossedUnappliedIsFound()
        {
            var voters = await StartCap(5, 4);
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[0], F, F + 2)), Sent(Signers[1], DoubleVote(voters[1], F, F + 2)))));
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[2], F, F + 2)))));
            var heldKey = DoubleKey(voters[2], F + 2);
            Assert.True(await Take(Next()));
            string State() => string.Join("\n", Image(), string.Join(",", voters.Select(BondImage)), string.Join(",", voters.Select(BalanceOf)));
            var (before, entriesBefore) = (State(), SlashDigest.AllEntries().Count);

            // Crossed on a build without it: the held burn of a resume in effect at the tip, and a resume with none.
            Resume(ResumeAt(Tip - 1, (voters[2], heldKey)));
            Assert.Contains($"the held burn of {heldKey} at block {Tip}", SlashDigest.MismatchWithEvidence());
            Resume(ResumeAt(Tip));
            Assert.Contains($"the resume at block {Tip} has 0 resume entries", SlashDigest.MismatchWithEvidence());

            var at = Tip + 1;
            Resume(ResumeAt(at, (voters[0], DoubleKey(voters[0], F + 2)), (voters[3], heldKey), (voters[1], DoubleKey(voters[3], F + 2))));
            var withoutResume = SlashDigest.AsOf(Tip);                             // what a node without the resume holds at its block
            Assert.True(await Take(Next()));
            Assert.Equal(at, Tip);
            Assert.Equal(before, State());
            var entry = Assert.Single(SlashDigest.AllEntries().Skip(entriesBefore));
            Assert.Equal((SlashDigest.ResumeKind, SlashDigest.ResumeAddress, at, 0M, SlashResumes.ResumeSourceOf(at)), (entry.Kind, entry.Address, entry.Height, entry.Amount, entry.Source));
            Assert.Equal(SlashDigest.Next(withoutResume, SlashDigest.ResumeKind, SlashDigest.ResumeAddress, at, 0M), SlashDigest.AsOf(at));
            Assert.NotEqual(withoutResume, SlashDigest.AsOf(at));
            Assert.Null(SlashDigest.MismatchWithEvidence());

            // Where it takes effect: nothing to burn, nothing written.
            Assert.True(await Take(Next()));
            Assert.Equal(before, State());
            Assert.Equal(entriesBefore + 1, SlashDigest.AllEntries().Count);
            Assert.Null(SlashDigest.MismatchWithEvidence());
            Assert.Equal(0, SlashingEvidence.ApplyResumes(at, "root"));           // once: no second entry
            Assert.Equal(0, SlashingEvidence.ApplyResumes(at + 1, "root"));
            Assert.Equal(entriesBefore + 1, SlashDigest.AllEntries().Count);
            Assert.Equal("it was not held", SlashingEvidence.HeldBurnNoOp(new SlashHeldBurn(voters[0].Address, DoubleKey(voters[0], F + 2)), at + 1, DbContext.DB_BtcAttest));
            Assert.Equal($"the offence is {voters[2].Address}'s", SlashingEvidence.HeldBurnNoOp(new SlashHeldBurn(voters[3].Address, heldKey), at + 1, DbContext.DB_BtcAttest));
            Assert.Equal("no such offence is recorded", SlashingEvidence.HeldBurnNoOp(new SlashHeldBurn(voters[1].Address, DoubleKey(voters[3], F + 2)), at + 1, DbContext.DB_BtcAttest));
            Assert.False(SlashingEvidence.BurnPaused(Tip + 1));                   // the resume ended the pause, though it burned nothing
        }

        /// <summary>
        /// A held burn's debit is the one write outside the evidence database. One that fails takes the row's mark, the bond's
        /// slash and the entry off again and faults the node; one a stop cuts off after the rows is completed once at the next
        /// look, from the balance the burn read, and the state is held for repair; nothing is debited twice.
        /// </summary>
        [Fact]
        public async Task AHeldBurnsDebit_FailedLeavesNothing_AndCutOffIsCompletedOnce()
        {
            var voters = await StartCap(5, 3);
            Assert.True(await Take(Next(DoubleVotes(Signers[0], voters, F + 2))));
            var heldKey = DoubleKey(voters[2], F + 2);
            AssertHeld(voters[2], heldKey, Tip, 8_000M);
            var at = Tip + 1;
            var effect = at + 1;                                                  // the held burn is made where the resume takes effect
            Resume(ResumeAt(at, (voters[2], heldKey)));
            var before = (Image(), DigestImage(), BondImage(voters[2]), BalanceOf(voters[2]));

            SlashingEvidence.BurnDebitForTests = _ => false;
            try { Assert.Throws<NodeStateFaultException>(() => SlashingEvidence.ApplyResumes(effect, "root")); }
            finally { SlashingEvidence.BurnDebitForTests = null; }
            Assert.Equal(before, (Image(), DigestImage(), BondImage(voters[2]), BalanceOf(voters[2])));

            SlashingEvidence.StopAfterRowForTests = () => throw Stopped;
            try { Assert.Throws<InvalidOperationException>(() => SlashingEvidence.ApplyResumes(effect, "root")); }
            finally { SlashingEvidence.StopAfterRowForTests = null; }
            var row = SlashingEvidence.Row(heldKey)!;
            Assert.Equal((true, (long?)effect, 5_000M, 8_000M), (row.DebitPending, row.HeldBurnedAtHeight, row.Burned, row.BalanceBeforeDebit));
            Assert.Equal(8_000M, BalanceOf(voters[2]));
            Assert.Equal(0M, SlashingEvidence.BurnedInBlock(voters[2].Address, effect));   // not landed yet

            Assert.Equal(0, SlashingEvidence.CompletePendingBurns());
            Assert.Equal(3_000M, BalanceOf(voters[2]));
            Assert.False(SlashingEvidence.Row(heldKey)!.DebitPending);
            Assert.True(StateTreiStatusService.HeldForBurnRepair());
            Assert.Equal(0, SlashingEvidence.CompletePendingBurns());
            Assert.Equal(0, SlashingEvidence.ApplyResumes(effect, "root"));        // burned already
            Assert.Equal(3_000M, BalanceOf(voters[2]));
            StateTreiStatusService.SetSynced(Tip);
        }

        // ── The freeze ──────────────────────────────────────────────────────────────────────────────

        /// <summary>A plain send of <paramref name="amount"/> VFX from <paramref name="from"/>, at its account's nonce.</summary>
        private static Transaction Transfer(V from, V to, decimal amount)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = to.Address, Amount = amount, Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(from.Address), TransactionType = TransactionType.TX,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        /// <summary>
        /// A held offender's bond is frozen: it exits by a mined exit (UpdateTreis writes the exit height), and past its exit's
        /// hold its stake is still locked (VerifyTX at that height refuses the send and a registration, and says why). In the
        /// resume's own block every held offender is still frozen, with or without the resume, so a send of the stake there is
        /// refused on every node. Where it takes effect (the next block) an offender it lists stays frozen through that block
        /// and its whole stake burns there; one it does not list is free from that block and may send it.
        /// </summary>
        [Fact]
        public async Task AHeldOffendersBond_StaysFrozenPastItsExitsHold_AResumeListingItBurnsTheStake_AndAnUnlistedOneIsFreeFromIt()
        {
            var voters = await StartCap(6, 4, window: 40);
            var priorBondHeight = Globals.ValidatorBondHeight;
            try
            {
                // The bonds' rules run here (seeded already, so no block seeds them again): an exit is mined as the route sends it.
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                    .Upsert(new ValidatorBondRow { Address = "#seeded", BondedAtHeight = 1, FundedSinceHeight = 1 });
                Globals.ValidatorBondHeight = 1;
                Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[0], F, F + 2)), Sent(Signers[1], DoubleVote(voters[1], F, F + 2)))));
                Assert.True(await Take(Next(DoubleVotes(Signers[0], voters.Skip(2), F + 2))));
                var (listed, unlisted) = (voters[2], voters[3]);
                var (listedKey, unlistedKey) = (DoubleKey(listed, F + 2), DoubleKey(unlisted, F + 2));
                var heldAt = Tip;
                AssertHeld(listed, listedKey, heldAt, 8_000M);
                AssertHeld(unlisted, unlistedKey, heldAt, 8_000M);

                // Both exit, mined through a block.
                var exits = new[] { ExitTx(listed), ExitTx(unlisted) };
                foreach (var exit in exits) Assert.True((await Verify(exit, Tip + 1)).Ok);
                Assert.True(await Take(Next(exits)));
                var exitedAt = Tip;
                var unlock = ValidatorBond.UnlockHeight(ValidatorBond.Row(listed.Address)!);
                Assert.Equal((exitedAt, exitedAt + ValidatorBond.HoldBlocks), (ValidatorBond.Row(listed.Address)!.ExitHeight, unlock));
                Assert.Equal(exitedAt, ValidatorBond.Row(unlisted.Address)!.ExitHeight);

                // In the exit's wait a send of the stake is refused in a block, as any bonded stake's.
                var send = Transfer(listed, Signers[0], 6_000.0M);                       // spelled as a relayed block spells it
                var inWait = (await Verify(send, Tip + 1)).Why;
                var since = DateTime.UtcNow.AddSeconds(-1);
                Assert.False(await Take(Next(send)));
                Assert.Contains(RollbacksSince(since), r => r.Message.Contains(inWait));

                // Past the hold the stake is still held, frozen while burning is paused: a send is refused at that height (the
                // harness cannot mine 1,200 blocks inside the 60-second clock allowance, so it is judged by VerifyTX there).
                var past = unlock + 5;
                foreach (var v in new[] { listed, unlisted })
                {
                    var bond = ValidatorBond.Row(v.Address)!;
                    Assert.True(ValidatorBond.Holds(bond, past));
                    Assert.True(ValidatorBond.FrozenByHeldOffence(bond, past));
                    Assert.Equal(5_000M, ValidatorBond.LockedAmount(v.Address, past));
                    var (sent, why) = await Verify(Transfer(v, Signers[0], 6_000M), past);
                    Assert.False(sent);
                    Assert.Contains("frozen by a held offence", why);
                    Assert.True((await Verify(Transfer(v, Signers[0], 2_000M), past)).Ok);     // what is above the stake is free
                    Assert.Contains("frozen by a held offence", ValidatorBond.InExitWaitRefusal(v.Address, past));
                }

                // The resume lists one. In its own block both stay frozen, on a node with the resume as on one without it: the
                // send of the stake is refused there on every node, for the same reason.
                var at = past + 1;
                var effect = at + 1;
                var freedSend = Transfer(unlisted, Signers[0], 6_000M);
                var withoutResume = await Verify(freedSend, at);
                Resume(ResumeAt(at, (listed, listedKey)));
                SlashResumes.Validate(Globals.SlashResumes, Globals.SlashBurnHeight);
                foreach (var v in new[] { listed, unlisted })
                {
                    Assert.True(ValidatorBond.FrozenByHeldOffence(ValidatorBond.Row(v.Address), at));
                    Assert.Equal(5_000M, ValidatorBond.LockedAmount(v.Address, at));
                }
                var withResume = await Verify(freedSend, at);
                Assert.False(withResume.Ok);
                Assert.Contains("frozen by a held offence", withResume.Why);
                Assert.Equal(withoutResume, withResume);

                // Where it takes effect: the listed one stays frozen through that block, and the resume burns its whole stake
                // there; the other is free from that block, and the same send is taken.
                Assert.True(ValidatorBond.FrozenByHeldOffence(ValidatorBond.Row(listed.Address), effect));
                Assert.False((await Verify(Transfer(listed, Signers[0], 6_000M), effect)).Ok);
                Assert.False(ValidatorBond.Holds(ValidatorBond.Row(unlisted.Address), effect));
                Assert.Equal(0M, ValidatorBond.LockedAmount(unlisted.Address, effect));
                Assert.True((await Verify(freedSend, effect)).Ok);

                // The resume's block writes its entry only; the burn is made where it takes effect.
                var beforeResume = (Image(), BondImage(listed), BalanceOf(listed));
                Assert.Equal(0, SlashingEvidence.ApplyResumes(at, "root"));
                Assert.Equal(beforeResume, (Image(), BondImage(listed), BalanceOf(listed)));
                Assert.Equal(SlashDigest.ResumeKind, SlashDigest.AllEntries()[^1].Kind);
                Assert.Equal(1, SlashingEvidence.ApplyResumes(effect, "root"));
                var row = SlashingEvidence.Row(listedKey)!;
                Assert.Equal((true, 5_000M, (long?)effect), (row.Held, row.Burned, row.HeldBurnedAtHeight));
                Assert.Equal(3_000M, BalanceOf(listed));
                Assert.Equal(effect, ValidatorBond.Row(listed.Address)!.SlashedAtHeight);
                Assert.False(ValidatorBond.Holds(ValidatorBond.Row(listed.Address), effect + 1));
                AssertHeld(unlisted, unlistedKey, heldAt, 8_000M);                       // still held, and burned nothing
                Assert.Null(SlashDigest.MismatchWithEvidence());
            }
            finally { Globals.ValidatorBondHeight = priorBondHeight; }
        }

        /// <summary>
        /// While burning is paused a signer's first held row of the pause is always taken, even with sixteen rows recorded
        /// only (from below the burn height) already against it; the cap of rows that burn nothing bounds it from then on.
        /// The row keeps both message heights: a held surround reads its later target for a correction's forgiveness.
        /// </summary>
        [Fact]
        public async Task WhilePaused_ASignersFirstHeldRowIsTaken_PastSixteenRecordOnlyRows_ThenTheRowCapBoundsIt()
        {
            var voters = await StartCap(5, 4);
            var gate = At(F + 20);
            (Globals.SlashEjectionCapHeight, Globals.SlashBurnHeight, Globals.FinalitySlashBurnHeight) = (gate, gate, gate);
            var culprit = voters[3];
            await AdvanceThrough(At(F + 17));
            var nonce = AccountStateTrei.GetNextNonce(Signers[1].Address);
            var recordOnly = Enumerable.Range(1, SlashingEvidence.MaxRowsPerSigner - 1)
                .Select(i => SentAt(Signers[1], DoubleVote(culprit, F, F + i), nonce + i - 1))
                .Append(SentAt(Signers[1], SurroundVote(culprit, (F, F + 16), (F + 1, F + 15)), nonce + SlashingEvidence.MaxRowsPerSigner - 1)).ToArray();
            Assert.True(await Take(Next(recordOnly)));
            Assert.Equal(SlashingEvidence.MaxRowsPerSigner, SlashingEvidence.RowsFor(culprit.Address).Count(r => r.Burned == 0M && r.Held == null));
            var surround = SlashingEvidence.Row(SurroundKey(culprit, F + 16, F + 15))!;
            Assert.Equal((At(F + 15), At(F + 16)), (surround.MessageHeight, SlashingEvidence.LatestMessageHeight(surround)));
            Assert.Equal(At(F + 1), SlashingEvidence.LatestMessageHeight(SlashingEvidence.Row(DoubleKey(culprit, F + 1))!));

            // The pause: two burn, the third is held.
            await AdvanceThrough(At(F + 21));
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[0], F, F + 20)), Sent(Signers[2], DoubleVote(voters[1], F, F + 20)))));
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[2], F, F + 20)))));
            Assert.True(SlashingEvidence.BurnPaused(Tip + 1));

            // The culprit's offence while paused is held, past its sixteen rows.
            var first = Sent(Signers[2], DoubleVote(culprit, F, F + 20));
            Assert.True((await Verify(first, Tip + 1)).Ok);
            Assert.True(await Take(Next(first)));
            AssertHeld(culprit, DoubleKey(culprit, F + 20), Tip, 8_000M);

            // From then on the cap bounds it.
            var target = NewestTarget(Tip + 1);
            Assert.True(target > F + 20);
            var second = Sent(Signers[2], DoubleVote(culprit, F, target));
            Assert.Contains($"{SlashingEvidence.MaxRowsPerSigner} offences", (await Verify(second, Tip + 1)).Why);
            Assert.False(await Take(Next(second)));
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// A resume starts the cap's count again where it takes effect (the block after its own): an offence there burns
        /// although the burns before the pause are still in the window, and the cap applies from it, so the offence past it is
        /// held and pauses burning again.
        /// </summary>
        [Fact]
        public async Task AResumeStartsTheWindowsCountAgain_TheNextOffencesBurn_AndTheCapAppliesFromIt()
        {
            var voters = await StartCap(6, 6);
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[0], F, F + 2)), Sent(Signers[1], DoubleVote(voters[1], F, F + 2)))));
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[2], F, F + 2)))));
            var heldKey = DoubleKey(voters[2], F + 2);
            AssertHeld(voters[2], heldKey, Tip, 8_000M);
            var at = Tip + 1;
            Resume(ResumeAt(at, (voters[2], heldKey)));
            SlashResumes.Validate(Globals.SlashResumes, Globals.SlashBurnHeight);
            Assert.True(await Take(Next()));
            Assert.Equal(at, Tip);
            Assert.Equal(2, SlashingEvidence.EjectionsInWindow(at));                 // the pre-pause burns are still in the window, and counted at the resume's block
            Assert.True(SlashingEvidence.BurnPaused(at, sameBlock: true));
            Assert.Equal(0, SlashingEvidence.EjectionsInWindow(Tip + 1));            // but counted only from where it takes effect

            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[3], F, F + 3)))));
            Assert.Equal((5_000M, (bool?)null), (SlashingEvidence.Row(DoubleKey(voters[3], F + 3))!.Burned, SlashingEvidence.Row(DoubleKey(voters[3], F + 3))!.Held));
            Assert.False(SlashingEvidence.BurnPaused(Tip + 1));
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[4], F, F + 3)))));
            Assert.Equal(5_000M, SlashingEvidence.Row(DoubleKey(voters[4], F + 3))!.Burned);
            Assert.Equal(2, SlashingEvidence.EjectionsInWindow(Tip + 1));

            // The cap applies from the resume: the third is held, and burning pauses again.
            Assert.True(await Take(Next(Sent(Signers[0], DoubleVote(voters[5], F, F + 3)))));
            AssertHeld(voters[5], DoubleKey(voters[5], F + 3), Tip, 8_000M);
            Assert.True(SlashingEvidence.BurnPaused(Tip + 1));
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// A resume changes nothing a block's transactions are judged on until the digest that block is signed with covers it.
        /// In the resume's own block every reading (the pause, the hold reason, the window's count, a held signer's rows, the
        /// stake a held offender's bond holds) is the same with the resume as without it, and the block writes only the
        /// resume's entry. At the next block, where it takes effect, a node without the resume is outvoted on the digest before
        /// any transaction is judged, and nothing else of its state differs; a node with it burns the listed offence there.
        /// </summary>
        [Fact]
        public async Task AResumesOwnBlock_ChangesNoVerdict_AndANodeWithoutItIsOutvotedWhereItTakesEffect()
        {
            var voters = await StartCap(5, 4);
            Assert.True(await Take(Next(DoubleVotes(Signers[0], voters.Take(3), F + 2))));
            var heldKey = DoubleKey(voters[2], F + 2);
            AssertHeld(voters[2], heldKey, Tip, 8_000M);
            var at = Tip + 1;
            var resume = ResumeAt(at, (voters[2], heldKey));
            var culprit = voters[3];
            var evidence = Sent(Signers[1], DoubleVote(culprit, F, NewestTarget(at + 1)));

            // Every reading for the resume's block, with and without the resume pinned.
            async Task<string> Readings(long h)
            {
                var d = DbContext.DB_BtcAttest;
                var verdict = await Verify(evidence, h);
                return string.Join("|", SlashingEvidence.BurnPaused(h), SlashingEvidence.HoldReason(h, d), SlashingEvidence.EjectionsInWindow(h, sameBlock: false),
                    SlashingEvidence.HeldInPause(voters[2].Address, h, d, sameBlock: false), ValidatorBond.StakeHeldAt(voters[2].Address, h, d),
                    ValidatorBond.LockedAmount(voters[2].Address, h), verdict.Ok, verdict.Why);
            }
            var without = await Readings(at);
            Resume(resume);
            SlashResumes.Validate(Globals.SlashResumes, Globals.SlashBurnHeight);
            Assert.Equal(without, await Readings(at));
            Assert.NotEqual(without, await Readings(at + 1));                     // where it takes effect, the pause is over

            // Its block writes its entry and nothing else.
            string State() => string.Join("\n", Image(), string.Join(",", voters.Select(BondImage)), string.Join(",", voters.Select(BalanceOf)));
            var (before, entriesBefore, withoutDigest) = (State(), SlashDigest.AllEntries().Count, SlashDigest.AsOf(Tip));
            Assert.True(await Take(Next()));
            Assert.Equal(at, Tip);
            Assert.Equal(before, State());
            var entry = Assert.Single(SlashDigest.AllEntries().Skip(entriesBefore));
            Assert.Equal((SlashDigest.ResumeKind, at), (entry.Kind, entry.Height));
            var chains = SlashDigest.AsOf(at);
            Assert.NotEqual(withoutDigest, chains);

            // The next block, as the chain signs it: a node without the resume (its entry not in its table) is outvoted on it,
            // with both digests named, before its evidence is judged; nothing else of its state moved.
            var next = NextSigned(_ => chains, evidence);
            var entries = DbContext.DB_BtcAttest.GetCollection<SlashDigestEntry>(SlashDigest.Collection);
            Resume();
            Assert.True(entries.Delete(entry.Id));
            Assert.Equal(withoutDigest, SlashDigest.AsOf(at));
            var since = DateTime.UtcNow;
            Assert.False(await Take(next));
            var stop = Assert.Single(RollbacksSince(since), r => r.Location == DigestStep);
            Assert.Contains(chains, stop.Message);
            Assert.Contains(withoutDigest, stop.Message);
            Assert.Contains(chains, StateTreiStatusService.SlashDigestOutvoted());
            Assert.Equal(at, Tip);
            Assert.Equal(before, State());

            // With the resume (the entry back, the mark lifted as a restore lifts it) the same block is taken: the listed offence
            // burns at its start, before the block's evidence, which burns as burning has resumed.
            Resume(resume);
            Assert.Equal(entry.Digest, SlashDigest.Append(DbContext.DB_BtcAttest, SlashDigest.ResumeKind, SlashDigest.ResumeAddress, at, 0M, SlashResumes.ResumeSourceOf(at)).Digest);
            StateTreiStatusService.SetSynced(Tip);
            Assert.True(await Take(next));
            Assert.Equal(at + 1, Tip);
            Assert.Equal((5_000M, (long?)(at + 1)), (SlashingEvidence.Row(heldKey)!.Burned, SlashingEvidence.Row(heldKey)!.HeldBurnedAtHeight));
            Assert.Equal((3_000M, 3_000M), (BalanceOf(voters[2]), BalanceOf(culprit)));
            Assert.Equal(new[] { SlashDigest.HeldBurnKind, SlashingEvidence.FinalityDoubleKind }, SlashDigest.AllEntries().Where(e => e.Height == at + 1).Select(e => e.Kind));
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        // ── The gate ────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Below the cap height every offence burns as before, past any count, and its row and entry are written in the form
        /// they had (no Held field, no Held entry); from the cap height the ejections already in the window count, and the next
        /// offence is held.
        /// </summary>
        [Fact]
        public async Task BelowTheCapHeight_EveryOffenceBurnsAsBefore_ByteForByte_AndFromItTheWindowCounts()
        {
            var voters = await StartCap(5, 4);
            Globals.SlashEjectionCapHeight = long.MaxValue;
            Assert.True(await Take(Next(DoubleVotes(Signers[0], voters.Take(3), F + 2))));
            var rows = DbContext.DB_BtcAttest.GetCollection(SlashingEvidence.Collection);
            foreach (var v in voters.Take(3))
            {
                Assert.Equal(5_000M, SlashingEvidence.Row(DoubleKey(v, F + 2))!.Burned);
                Assert.Equal(Tip, ValidatorBond.Row(v.Address)!.SlashedAtHeight);
                var doc = rows.FindById(DoubleKey(v, F + 2));
                Assert.False(doc.ContainsKey(nameof(ValidatorEvidenceRow.Held)));
                Assert.False(doc.ContainsKey(nameof(ValidatorEvidenceRow.HeldBurnedAtHeight)));
            }
            Assert.Equal(3, SlashDigest.AllEntries().Count);
            Assert.DoesNotContain(SlashDigest.AllEntries(), e => SlashDigest.IsOwnEntryKind(e.Kind));
            Assert.Null(SlashingEvidence.HoldReason(Tip + 1, DbContext.DB_BtcAttest));
            Assert.Equal(0, SlashingEvidence.ApplyResumes(Tip + 1, "root"));

            // From the cap height the three ejections in the window are past the cap of two: the next offence is held.
            Globals.SlashEjectionCapHeight = Tip + 1;
            Assert.Contains("reach the cap of 2 for 5 seats", SlashingEvidence.HoldReason(Tip + 1, DbContext.DB_BtcAttest));
            Assert.True(await Take(Next(Sent(Signers[1], DoubleVote(voters[3], F, F + 3)))));
            AssertHeld(voters[3], DoubleKey(voters[3], F + 3), Tip, 8_000M);
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }
    }
}
