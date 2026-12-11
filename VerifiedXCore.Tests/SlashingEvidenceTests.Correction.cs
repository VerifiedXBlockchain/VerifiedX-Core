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

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A correction (Globals.SlashCorrections, slashing design v1 §7.3), at its pinned block, after the block-start steps and
    /// before the block's transactions: the burn its evidence row stored is credited back, the row and the bond are marked
    /// corrected and a digest entry of kind Correction is appended, all as one write with the credit after it. The bond the
    /// slash ended stays ended (exited at its slash, released): no seat, role or age comes back, the slash reads up to its lift
    /// and the address then registers for a new bond that ages from the start, while nothing it signed below the correction is
    /// evidence again. A correction that finds no slash is a no-op; below its block nothing changes. Driven through
    /// ValidateBlock and UpdateTreis, the fast rollback and its restore, a rebuild and a snapshot restore.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private static string BondImage(V v) => JsonConvert.SerializeObject(ValidatorBond.Row(v.Address));

        private static void Pin(params SlashCorrection[] corrections) => Globals.SlashCorrections = corrections;

        /// <summary>A registration as the validator's registration route sends it.</summary>
        private static Transaction Register(V v)
        {
            var register = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = v.Address, ToAddress = v.Address, Amount = 0M, Fee = 0M,
                Nonce = StateData.GetSpecificAccountStateTrei(v.Address)!.Nonce, TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER,
                Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "8.8.8.8", FrostPublicKey = v.Pub, IsS3C = false }),
            };
            register.Build();
            register.Signature = SignatureService.CreateSignature(register.Hash, v.Key, v.Pub);
            return register;
        }

        /// <summary>The bond a registration mined at <paramref name="height"/> starts for <paramref name="v"/>, written as its application writes it.</summary>
        private static void Rebond(V v, long height)
        {
            var prior = Globals.ValidatorBondHeight;
            try
            {
                Globals.ValidatorBondHeight = height;
                ValidatorBond.OnTransactionApplied(Register(v), height);
            }
            finally { Globals.ValidatorBondHeight = prior; }
        }

        /// <summary>Burns <paramref name="culprit"/> (its balance set to <paramref name="balance"/> first) for an offence at the tip; returns the offence's key and the slash block.</summary>
        private async Task<(string Key, long SlashedAt)> BurnAtTip(V culprit, decimal balance, V by)
        {
            SetBalance(culprit, balance);
            if (Globals.SlashBurnHeight > Tip) Globals.SlashBurnHeight = Tip;
            var offenceAt = Tip;
            Assert.True(await Take(Next(Offence(by, culprit, offenceAt))));
            Assert.Equal(Tip, ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
            return (Key(culprit, offenceAt), Tip);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(5)]
        public async Task ACorrection_CreditsBackTheStoredBurnAtItsBlock_WithADigestEntry_AndGivesBackNoSeatRoleOrAge(int size)
        {
            await StartTheChain(size);
            await Advance(3);
            var culprit = _members[^1];
            Bond(new ValidatorBondRow { Address = culprit.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
            var (key, slashedAt) = await BurnAtTip(culprit, 7_500M, Signers[0]);
            Assert.Equal(2_500M, Balance(culprit));
            var correctAt = Tip + 2;
            Pin(new SlashCorrection(culprit.Address, key, correctAt, 5_000M));

            // Below its block nothing is read or written.
            var below = (Image(), DigestImage(), BondImage(culprit));
            Assert.True(await Take(Next()));
            Assert.Equal(below, (Image(), DigestImage(), BondImage(culprit)));
            Assert.Equal(2_500M, Balance(culprit));

            // At its block: exactly the stored amount back, the row and the bond marked, and one entry chained on the last.
            var parentDigest = SlashDigest.AsOf(Tip);
            Assert.True(await Take(Next()));
            Assert.Equal(correctAt, Tip);
            Assert.Equal(7_500M, Balance(culprit));
            var row = SlashingEvidence.Row(key)!;
            Assert.Equal((5_000M, (long?)correctAt, false, 2_500M), (row.Burned, row.CorrectedAtHeight, row.CreditPending, row.BalanceBeforeCredit));
            var bond = ValidatorBond.Row(culprit.Address)!;
            Assert.Equal(((long?)slashedAt, (long?)correctAt, true, slashedAt), (bond.SlashedAtHeight, bond.SlashCorrectedAtHeight, bond.Released, bond.ExitHeight));
            var span = Assert.Single(bond.ClosedSpans);
            Assert.Equal((1L, 1L, slashedAt), (span.BondedAtHeight, span.FundedSinceHeight, span.ExitHeight));
            var entry = SlashDigest.AllEntries()[^1];
            Assert.Equal((SlashDigest.CorrectionKind, culprit.Address, correctAt, 5_000M, SlashCorrections.SourceOf(key)), (entry.Kind, entry.Address, entry.Height, entry.Amount, entry.Source));
            Assert.Equal(SlashDigest.Next(parentDigest, SlashDigest.CorrectionKind, culprit.Address, correctAt, 5_000M), entry.Digest);
            Assert.True(SlashDigest.Chains());
            Assert.Null(SlashDigest.MismatchWithEvidence());
            Assert.True(await Take(Next()));
            Assert.All(SignedDigests(Tip), d => Assert.Equal(entry.Digest, d));

            // The slash reads up to the correction's block (history), and no more from the next one.
            Assert.True(ValidatorBond.SlashedBefore(culprit.Address, correctAt));
            Assert.False(ValidatorBond.SlashedBefore(culprit.Address, correctAt + 1));
            // Past the lift its registration waits only for a record that leaves it out (it is still on this one).
            Assert.Contains("still names it", ValidatorBond.SlashedRefusal(culprit.Address, Tip + 1));

            // No seat, role or age back: the bond it had holds and locks nothing, is not aged, and its roles ended at its slash.
            Assert.False(ValidatorBond.Holds(bond, Tip + 1));
            Assert.False(ValidatorBond.IsAged(culprit.Address, Tip + 1));
            Assert.Equal(0M, ValidatorBond.LockedAmount(culprit.Address, Tip + 1));
            Assert.Equal(slashedAt, ValidatorBond.ExitAsOf(bond, Tip + 1));
            Assert.Single(ValidatorBond.DepartedAmong(new[] { culprit.Address }, Tip + 1));
            Assert.Null(ValidatorBond.InExitWaitRefusal(culprit.Address, Tip + 1));

            // Applied once: a later block writes nothing more.
            var corrected = (Image(), DigestImage(), BondImage(culprit), Balance(culprit));
            Assert.True(await Take(Next()));
            Assert.Equal(corrected, (Image(), DigestImage(), BondImage(culprit), Balance(culprit)));

            // What it signed below the correction is not evidence again: the correction answered for it.
            var older = Offence(Signers[1], culprit, slashedAt - 2);
            Assert.Contains("corrected", (await TransactionValidatorService.VerifyTX(older)).Item2);
            Assert.False(await Take(Next(older)));

            // It registers again (validation takes it once a record leaves it out: ACorrectedAddressTheRecordStillNames_…): a new
            // bond from that block, aged from the start, the slash and the correction carried as history.
            var register = Register(culprit);
            var rebondAt = Tip + 1;
            var priorBondHeight = Globals.ValidatorBondHeight;
            try
            {
                Globals.ValidatorBondHeight = rebondAt;           // the bonds' rules run from this block (the seeding changes no row here)
                await Apply(rebondAt, register);
            }
            finally { Globals.ValidatorBondHeight = priorBondHeight; }
            var fresh = ValidatorBond.Row(culprit.Address)!;
            Assert.Equal((rebondAt, 0L, 0L, false), (fresh.BondedAtHeight, fresh.ExitHeight, fresh.FundedSinceHeight, fresh.Released));
            Assert.Equal(((long?)slashedAt, (long?)correctAt), (fresh.SlashedAtHeight, fresh.SlashCorrectedAtHeight));
            Assert.Equal(slashedAt, Assert.Single(fresh.ClosedSpans).ExitHeight);
            Assert.True(ValidatorBond.Holds(fresh, rebondAt + 1));
            Assert.False(ValidatorBond.IsAged(culprit.Address, rebondAt + 1));
            Assert.True(ValidatorBond.SlashedBefore(fresh, slashedAt + 1));     // as the blocks between were judged
            Assert.False(ValidatorBond.SlashedBefore(fresh, rebondAt + 1));
            Assert.True(ValidatorBond.ForgivenByCorrection(fresh, slashedAt - 2, rebondAt + 1, sameBlock: false));
        }

        /// <summary>
        /// A correction is applied at its block's start, before the block's transactions: evidence in the same block is
        /// recorded after it, and its digest entry follows the correction's. Evidence against the corrected address in that
        /// block is refused (the block is judged on the slash as its parent left it).
        /// </summary>
        [Fact]
        public async Task ACorrectionAndEvidenceInOneBlock_TheCorrectionComesFirst()
        {
            await StartTheChain(5);
            await Advance(3);
            var (culprit, other) = (_members[^1], _members[0]);
            var (key, slashedAt) = await BurnAtTip(culprit, 6_000M, Signers[0]);
            var correctAt = Tip + 1;
            Pin(new SlashCorrection(culprit.Address, key, correctAt, 5_000M));

            Assert.False(await Take(Next(Offence(Signers[2], culprit, slashedAt - 1))));
            Assert.Equal(correctAt - 1, Tip);
            Assert.Null(SlashingEvidence.Row(key)!.CorrectedAtHeight);

            SetBalance(other, 5_000M);
            var parentDigest = SlashDigest.AsOf(Tip);
            Assert.True(await Take(Next(Offence(Signers[1], other, Tip))));
            Assert.Equal(correctAt, Tip);
            var entries = SlashDigest.AllEntries();
            var (first, second) = (entries[^2], entries[^1]);
            Assert.Equal((SlashDigest.CorrectionKind, culprit.Address, correctAt, 5_000M), (first.Kind, first.Address, first.Height, first.Amount));
            Assert.Equal((SlashingEvidence.AttestationKind, other.Address, correctAt, 5_000M), (second.Kind, second.Address, second.Height, second.Amount));
            Assert.Equal(first.Id + 1, second.Id);
            Assert.Equal(SlashDigest.Next(SlashDigest.Next(parentDigest, SlashDigest.CorrectionKind, culprit.Address, correctAt, 5_000M),
                SlashingEvidence.AttestationKind, other.Address, correctAt, 5_000M), second.Digest);
            Assert.Equal(6_000M, Balance(culprit));
            Assert.Equal(0M, Balance(other));
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// A correction's credit at its block is not spendable there, on a node with the correction as on one without: the
        /// block's transactions are judged on the balance its parent left, so a send of the credit is refused at the
        /// correction's block on every node, for the same reason, and taken at the next, whose texts sign a digest that covers
        /// the correction's entry.
        /// </summary>
        [Fact]
        public async Task ACorrectionsCredit_IsNotSpendableInItsOwnBlock_OnAnyNode_AndIsFromTheNext()
        {
            await StartTheChain(5);
            await Advance(3);
            var culprit = _members[^1];
            Bond(new ValidatorBondRow { Address = culprit.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
            var (key, _) = await BurnAtTip(culprit, 7_500M, Signers[0]);
            Assert.Equal(2_500M, Balance(culprit));
            var correctAt = Tip + 1;
            var correction = new SlashCorrection(culprit.Address, key, correctAt, 5_000M);
            var send = Transfer(culprit, Signers[0], 5_000.0M);                    // spelled as a relayed block spells it, so its hash survives the trip

            var without = await Verify(send, correctAt);
            Pin(correction);
            var with = await Verify(send, correctAt);
            Assert.False(with.Ok);
            Assert.Equal(without, with);
            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.False(await Take(Next(send)));
            Assert.Contains(RollbacksSince(since), r => r.Message.Contains(with.Why));
            Assert.Equal(correctAt - 1, Tip);

            Assert.True(await Take(Next()));
            Assert.Equal(correctAt, Tip);
            Assert.Equal(7_500M, Balance(culprit));
            var again = Transfer(culprit, Signers[0], 5_000.0M);                   // the same send, built afresh
            var taken = await Verify(again, Tip + 1);
            Assert.True(taken.Ok, taken.Why);
            Assert.True(await Take(Next(again)));
            Assert.Equal(2_500M - again.Fee, Balance(culprit));
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// A correction that finds no slash to correct (an offence only recorded, none recorded, another address's, one
        /// corrected already) writes nothing at its block; neither does a list with nothing at the block, nor any list below
        /// the burn height. Every table and balance is as it was, byte for byte.
        /// </summary>
        [Fact]
        public async Task ACorrectionThatFindsNoSlash_AndAnEmptyList_ChangeNothing()
        {
            await StartTheChain(5);
            await Advance(3);
            var (recorded, burned, bystander) = (_members[0], _members[^1], _members[1]);
            Globals.SlashBurnHeight = Tip;
            var recordedKey = Key(recorded, Tip - 2);
            Assert.True(await Take(Next(Offence(Signers[0], recorded, Tip - 2))));          // below the gate: recorded only
            var (burnKey, _) = await BurnAtTip(burned, 5_500M, Signers[1]);
            string State() => string.Join("\n", Image(), DigestImage(), BondImage(recorded), BondImage(burned), BondImage(bystander),
                Balance(recorded), Balance(burned), Balance(bystander));

            // An empty list, then a list with nothing at the block.
            Pin();
            var before = State();
            Assert.True(await Take(Next()));
            Assert.Equal(before, State());
            Pin(new SlashCorrection(burned.Address, burnKey, Tip + 50, 5_000M));
            Assert.True(await Take(Next()));
            Assert.Equal(before, State());

            // Corrections at the block that find no slash.
            Pin(new SlashCorrection(recorded.Address, recordedKey, Tip + 1, 5_000M),
                new SlashCorrection(bystander.Address, Key(bystander, Tip - 1), Tip + 1, 5_000M),
                new SlashCorrection(bystander.Address, burnKey, Tip + 1, 5_000M),
                new SlashCorrection(burned.Address, burnKey, Tip + 1, 4_999M));             // the right slash, not the amount it burned
            Assert.True(await Take(Next()));
            Assert.Equal(before, State());
            Assert.Null(SlashDigest.MismatchWithEvidence());

            // Below the burn height a correction is never applied, whatever it names.
            Globals.SlashBurnHeight = long.MaxValue;
            Pin(new SlashCorrection(burned.Address, burnKey, Tip + 1, 5_000M));
            Assert.Equal(0, SlashingEvidence.ApplyCorrections(Tip + 1, "root"));
            Assert.Equal(before, State());
        }

        /// <summary>
        /// A correction moves VFX and changes a row recorded below it: the fast rollback does not undo it in place but restores
        /// the snapshot below it, with the burn as it was, and the same block taken again corrects again, entry for entry. A
        /// slot taken after the correction restores it as it is.
        /// </summary>
        [Fact]
        public async Task ARollbackAcrossACorrection_RestoresTheSlotBelowIt_AndTheReplayCorrectsAgain()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            var (key, _) = await BurnAtTip(culprit, 8_000M, Signers[0]);
            StateTreiStatusService.SetSynced(Tip);
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            Assert.Equal(slot, StateSnapshotService.PickVerifiedSlotForRestore(slot)?.Height);
            var atSlot = (Image(), DigestImage(), BondImage(culprit), Balance(culprit));

            Pin(new SlashCorrection(culprit.Address, key, slot + 1, 5_000M));
            var carrying = Next();
            Assert.True(await Take(carrying));
            var corrected = (Image(), DigestImage(), BondImage(culprit), Balance(culprit));
            Assert.Equal(8_000M, Balance(culprit));
            Assert.NotNull(SlashingEvidence.WhyNotUndoableAbove(slot));
            Assert.Contains("moved 5000 VFX", SlashDigest.WhyNotUndoableAbove(slot, DbContext.DB_BtcAttest));

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(slot, Tip);
            Assert.Equal(atSlot, (Image(), DigestImage(), BondImage(culprit), Balance(culprit)));
            Assert.Null(SlashDigest.MismatchWithEvidence());

            Assert.True(await Take(carrying));
            Assert.Equal(corrected, (Image(), DigestImage(), BondImage(culprit), Balance(culprit)));
            Assert.Null(SlashDigest.MismatchWithEvidence());

            // A slot taken after the correction carries it.
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(Tip));
            Assert.Equal(corrected, (Image(), DigestImage(), BondImage(culprit), Balance(culprit)));
            Assert.Null(SlashDigest.MismatchWithEvidence());
            Assert.False(StateTreiStatusService.NeedsRepair());
        }

        /// <summary>A rebuild of the state from the chain applies the correction again at its block: the same rows, entries, bond and balance.</summary>
        [Fact]
        public async Task ARebuild_AppliesTheCorrectionAgain_EntryForEntry()
        {
            await StartTheChain(3);
            await Advance(3);
            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).FindAll().ToList();
            var culprit = _members[^1];
            Globals.SlashBurnHeight = Tip;
            Assert.True(await Take(Next(Offence(Signers[0], culprit, Tip))));
            var key = Key(culprit, Tip - 1);
            Assert.Equal(10M, SlashingEvidence.Row(key)!.Burned);                 // a caster's whole balance here
            Pin(new SlashCorrection(culprit.Address, key, Tip + 1, 10M));
            Assert.True(await Take(Next()));
            Assert.True(await Take(Next()));
            var image = (Image(), DigestImage(), BondImage(culprit), Balance(culprit));
            Assert.Equal(10M, Balance(culprit));
            foreach (var b in AppliedBlocks)
                if (BlockchainData.GetBlockByHeight(b.Height) == null) BlockchainData.GetBlocks().InsertSafe(b);
            BlockRollbackUtility.StateWipedForTests = () =>
            {
                // The rows and balances this harness wrote by hand, as the chain started from them.
                foreach (var row in bonds) Bond(row);
                SeedAccounts();
                foreach (var caster in Casters)
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = caster.Address, Balance = 10M, Nonce = 0 });
            };
            try { await BlockRollbackUtility.ResetTreis(); }
            finally { BlockRollbackUtility.StateWipedForTests = null; }
            Assert.Equal(image, (Image(), DigestImage(), BondImage(culprit), Balance(culprit)));
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// The credit is the one write outside the evidence database. One that fails takes the row's mark, the bond's and the
        /// entry off again and faults the node; a node that stops after the rows and before the credit completes it once at
        /// its next look (as a burn's debit), and flags the state; nothing is credited twice.
        /// </summary>
        [Fact]
        public async Task ACorrectionsCredit_FailedLeavesNothing_AndCutOffIsCompletedOnce()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            var (key, _) = await BurnAtTip(culprit, 5_000M, Signers[0]);
            var at = Tip + 1;
            Pin(new SlashCorrection(culprit.Address, key, at, 5_000M));
            var before = (Image(), DigestImage(), BondImage(culprit), Balance(culprit));

            SlashingEvidence.CorrectionCreditForTests = _ => false;
            try { Assert.Throws<NodeStateFaultException>(() => SlashingEvidence.ApplyCorrections(at, "root")); }
            finally { SlashingEvidence.CorrectionCreditForTests = null; }
            Assert.Equal(before, (Image(), DigestImage(), BondImage(culprit), Balance(culprit)));

            SlashingEvidence.StopAfterCorrectionWriteForTests = () => throw new IOException("stopped");
            try { Assert.Throws<IOException>(() => SlashingEvidence.ApplyCorrections(at, "root")); }
            finally { SlashingEvidence.StopAfterCorrectionWriteForTests = null; }
            Assert.True(SlashingEvidence.Row(key)!.CreditPending);
            Assert.Equal(0M, Balance(culprit));
            Assert.True(SlashingEvidence.AnyDebitPending());

            Assert.Equal(0, SlashingEvidence.CompletePendingBurns());
            Assert.Equal(5_000M, Balance(culprit));
            Assert.False(SlashingEvidence.Row(key)!.CreditPending);
            Assert.True(StateTreiStatusService.NeedsRepair());
            Assert.True(StateTreiStatusService.HeldForBurnRepair());
            Assert.True(SlashingEvidence.HoldsBlocks());
            Assert.False(SlashingEvidence.AnyDebitPending());
            Assert.Equal(0, SlashingEvidence.ApplyCorrections(at, "root"));     // corrected already
            Assert.Equal(5_000M, Balance(culprit));
        }

        /// <summary>
        /// Completing a correction a stop cut off writes the state's repair hold first, and reads it back, before the credit
        /// and before the row's mark comes off: a node that stops again anywhere in that completion restarts with the row
        /// still marked and the hold in place, so it judges no block, credits exactly once in all, and stays held until a
        /// restore or a rebuild repairs the rest of the block the first stop cut off.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACorrectionCutOff_IsHeldForRepairBeforeItsCreditIsCompleted_AndCreditedOnce(bool stopAfterTheCredit)
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            var (key, _) = await BurnAtTip(culprit, 5_000M, Signers[0]);
            var at = Tip + 1;
            Pin(new SlashCorrection(culprit.Address, key, at, 5_000M));
            SlashingEvidence.StopAfterCorrectionWriteForTests = () => throw Stopped;
            try { Assert.Throws<InvalidOperationException>(() => SlashingEvidence.ApplyCorrections(at, "root")); }
            finally { SlashingEvidence.StopAfterCorrectionWriteForTests = null; }
            Assert.True(SlashingEvidence.Row(key)!.CreditPending);
            Assert.Equal(0M, Balance(culprit));
            Assert.False(StateTreiStatusService.HeldForBurnRepair());
            var next = Next(); // the network's next block, made while this node's digest is still read
            var tip = Tip;

            // The completion stops again: before its credit is written, or after it and before the row's mark comes off.
            bool? heldAtTheCredit = null;
            SlashingEvidence.CorrectionCreditForTests = account =>
            {
                heldAtTheCredit = StateTreiStatusService.HeldForBurnRepair();
                if (stopAfterTheCredit) Assert.True(StateData.GetAccountStateTrei().UpdateSafe(account));
                throw Stopped;
            };
            try { Assert.Equal(1, SlashingEvidence.CompletePendingBurns()); }
            finally { SlashingEvidence.CorrectionCreditForTests = null; }
            Assert.True(heldAtTheCredit);                                       // the hold was durable before the credit
            Assert.True(SlashingEvidence.Row(key)!.CreditPending);
            Assert.Equal(stopAfterTheCredit ? 5_000M : 0M, Balance(culprit));
            Assert.True(StateTreiStatusService.HeldForBurnRepair());

            // The restart completes it from the balance: credited once in all, the mark off, and blocks still held.
            Assert.Equal(0, SlashingEvidence.CompletePendingBurns());
            Assert.Equal(5_000M, Balance(culprit));
            Assert.False(SlashingEvidence.Row(key)!.CreditPending);
            Assert.True(StateTreiStatusService.HeldForBurnRepair());
            Assert.True(SlashingEvidence.HoldsBlocks());
            Assert.False(await Take(next));
            Assert.Equal(tip, Tip);
            Assert.Equal(0, SlashingEvidence.CompletePendingBurns());
            Assert.Equal(5_000M, Balance(culprit));

            // A restore or a completed rebuild marks the state synced: blocks are judged again.
            StateTreiStatusService.SetSynced(Tip);
            Assert.False(SlashingEvidence.HoldsBlocks());
        }

        /// <summary>
        /// Past its lift a corrected address the membership record in force still names does not start a new bond: its
        /// registration and heartbeat are refused at the block's height and in a block, and its attestations count for nothing (its
        /// bond is the one the slash ended). Once a Demotion leaves it out, its registration is taken.
        /// </summary>
        [Fact]
        public async Task ACorrectedAddressTheRecordStillNames_RegistersOnlyOnceARecordLeavesItOut()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            var others = _members.Take(2).ToList();
            Bond(new ValidatorBondRow { Address = culprit.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
            var (key, _) = await BurnAtTip(culprit, 7_500M, Signers[0]);
            Pin(new SlashCorrection(culprit.Address, key, Tip + 1, 5_000M));
            Assert.True(await Take(Next()));
            Assert.Equal(Tip + 1, ValidatorBond.SlashLiftHeight(ValidatorBond.Row(culprit.Address)!));

            // Past the lift, the record still names it: refused, and its attestations count for nothing meanwhile.
            Assert.Contains("still names it", ValidatorBond.SlashedRefusal(culprit.Address, Tip + 1));
            Assert.Contains("still names it", (await Verify(Register(culprit), Tip + 1)).Why);
            Assert.Contains("still names it", (await Verify(Heartbeat(culprit), Tip + 1)).Why);
            Assert.False(await Take(Next(Register(culprit))));
            Assert.Single(ValidatorBond.DepartedAmong(new[] { culprit.Address }, Tip + 1));
            var since = DateTime.UtcNow.AddSeconds(-1);
            Assert.False(await Take(NextBy(new[] { culprit, others[0] }, null)));
            Assert.Contains(CertStep, StepsSince(since));
            Assert.True(ValidatorBond.Row(culprit.Address)!.Released);             // still the bond the slash ended

            // A Demotion leaves it out: from the next block its registration is taken.
            var demotion = Record(_anchor.RecordSeq + 1, Tip + 1, _anchor.RecordHash, others, "Demotion", culprit.Address);
            Signed(demotion, others);
            Assert.True(await Take(NextBy(others, new List<CasterMembershipRecord> { demotion })));
            Assert.Null(ValidatorBond.SlashedRefusal(culprit.Address, Tip + 1));
            var (ok, why) = await Verify(Register(culprit), Tip + 1);
            Assert.True(ok, why);
            Assert.DoesNotContain(culprit.Address, CasterMembershipStore.GetCommitteeForHeight(Tip + 1)!);
        }

        /// <summary>
        /// The block a corrected slash last reads in is read slashed by its own apply too: as of its parent, or by the block
        /// itself so far. A burn there is refused as one of a bond already slashed; from the lift it is a new slash, and the
        /// corrected one moves to the row's history.
        /// </summary>
        [Fact]
        public async Task TheLastBlockACorrectedSlashReadsIn_ReadsSlashedForItsOwnApply()
        {
            await StartTheChain(3);
            var v = Signers[0];
            Bond(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1, SlashedAtHeight = 100, SlashCorrectedAtHeight = 110 });
            var row = ValidatorBond.Row(v.Address)!;
            var lift = ValidatorBond.SlashLiftHeight(row);
            Assert.Equal(111, lift);
            Assert.True(ValidatorBond.SlashedBefore(row, lift - 1));
            Assert.True(ValidatorBond.SlashedAsOfThisBlock(row, lift - 1));          // SlashedBefore(row, lift) read "not slashed" here
            Assert.False(ValidatorBond.SlashedBefore(row, lift));
            Assert.False(ValidatorBond.SlashedAsOfThisBlock(row, lift));
            Assert.True(ValidatorBond.SlashedAsOfThisBlock(new ValidatorBondRow { SlashedAtHeight = 200 }, 200));   // by the block itself
            Assert.False(ValidatorBond.SlashedBefore(new ValidatorBondRow { SlashedAtHeight = 200 }, 200));

            Assert.Throws<NodeStateFaultException>(() => ValidatorBond.MarkSlashed(v.Address, lift - 1, null));
            Assert.Equal(BondImage(v), JsonConvert.SerializeObject(row));
            ValidatorBond.MarkSlashed(v.Address, lift, null);
            var marked = ValidatorBond.Row(v.Address)!;
            Assert.Equal(((long?)lift, (long?)null), (marked.SlashedAtHeight, marked.SlashCorrectedAtHeight));
            var earlier = Assert.Single(marked.CorrectedSlashes!);
            Assert.Equal((100L, 110L), (earlier.SlashedAtHeight, earlier.CorrectedAtHeight));
        }

        /// <summary>
        /// A second burn after a correction keeps the first: the corrected slash moves to the row's history and still reads
        /// from its block to its lift (as those blocks were judged), the heights between its lift and the second burn read
        /// unslashed, and a second correction (the first still pinned) credits the second burn back and lifts it in turn.
        /// </summary>
        [Fact]
        public async Task ASecondBurnAfterACorrection_KeepsTheFirstInTheRowsHistory_AndASecondCorrectionLiftsIt()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            Bond(new ValidatorBondRow { Address = culprit.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
            var (key1, s1) = await BurnAtTip(culprit, 7_500M, Signers[0]);
            var first = new SlashCorrection(culprit.Address, key1, Tip + 1, 5_000M);
            Pin(first);
            Assert.True(await Take(Next()));
            var lift1 = ValidatorBond.SlashLiftHeight(ValidatorBond.Row(culprit.Address)!);
            Assert.Equal(7_500M, Balance(culprit));

            // A new bond (a registration, once a record left it out and the seats took it again), then a second offence.
            Rebond(culprit, Tip);
            await Advance(2);
            var (key2, s2) = await BurnAtTip(culprit, 6_000M, Signers[1]);
            Assert.Equal(1_000M, Balance(culprit));
            var bond = ValidatorBond.Row(culprit.Address)!;
            Assert.Equal(((long?)s2, (long?)null), (bond.SlashedAtHeight, bond.SlashCorrectedAtHeight));
            var history = Assert.Single(bond.CorrectedSlashes!);
            Assert.Equal((s1, first.Height), (history.SlashedAtHeight, history.CorrectedAtHeight));
            Assert.True(ValidatorBond.SlashedBefore(bond, s1 + 1));               // the first slash, as its blocks were judged
            Assert.True(ValidatorBond.SlashedBefore(bond, lift1 - 1));
            Assert.False(ValidatorBond.SlashedBefore(bond, lift1));
            Assert.False(ValidatorBond.SlashedBefore(bond, s2));
            Assert.True(ValidatorBond.SlashedBefore(bond, s2 + 1));
            Assert.True(ValidatorBond.SlashedBefore(bond, long.MaxValue - 1));    // the second for good, until corrected
            Assert.Null(SlashDigest.MismatchWithEvidence());

            // The second correction, the first still pinned.
            var second = new SlashCorrection(culprit.Address, key2, Tip + 1, 5_000M);
            Pin(first, second);
            Assert.True(await Take(Next()));
            Assert.Equal(6_000M, Balance(culprit));
            bond = ValidatorBond.Row(culprit.Address)!;
            Assert.Equal(((long?)s2, (long?)second.Height, true), (bond.SlashedAtHeight, bond.SlashCorrectedAtHeight, bond.Released));
            Assert.Single(bond.CorrectedSlashes!);
            Assert.True(ValidatorBond.SlashedBefore(bond, s1 + 1));
            Assert.False(ValidatorBond.SlashedBefore(bond, lift1));
            Assert.True(ValidatorBond.SlashedBefore(bond, s2 + 1));
            Assert.False(ValidatorBond.SlashedBefore(bond, second.Height + 1));
            Assert.Equal(2, SlashDigest.AllEntries().Count(e => e.Kind == SlashDigest.CorrectionKind));
            Assert.Null(SlashDigest.MismatchWithEvidence());
            // Another offence below the second correction (not the second burn's own height, whose row the mempool finds first).
            Assert.Contains("corrected", (await TransactionValidatorService.VerifyTX(Offence(Signers[2], culprit, s2 - 2))).Item2);
        }

        /// <summary>The pinned amount must be the row's burn: another amount is a logged no-op on every node; the same corrects.</summary>
        [Fact]
        public async Task ACorrectionsPinnedAmount_MustBeTheRowsBurn()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            var (key, _) = await BurnAtTip(culprit, 5_200M, Signers[0]);
            var before = (Image(), DigestImage(), BondImage(culprit), Balance(culprit));
            Pin(new SlashCorrection(culprit.Address, key, Tip + 1, 5_200M));
            Assert.Equal("the row burned 5000 VFX, not the 5200 VFX pinned", SlashingEvidence.CorrectionNoOp(Globals.SlashCorrections[0], Tip + 1, DbContext.DB_BtcAttest));
            Assert.True(await Take(Next()));
            Assert.Equal(before, (Image(), DigestImage(), BondImage(culprit), Balance(culprit)));
            Assert.Null(SlashDigest.MismatchWithEvidence());                    // a mismatch never applies, so it is never owed

            Pin(new SlashCorrection(culprit.Address, key, Tip + 1, 5_000M));
            Assert.True(await Take(Next()));
            Assert.Equal(5_200M, Balance(culprit));
            Assert.Equal(Tip, SlashingEvidence.Row(key)!.CorrectedAtHeight);
        }

        /// <summary>Two corrections in one block: each credits its own burn back, and their entries follow in list order.</summary>
        [Fact]
        public async Task TwoCorrectionsInOneBlock_EachCreditsItsOwn_InListOrder()
        {
            await StartTheChain(5);
            await Advance(3);
            var (a, b) = (_members[^1], _members[^2]);
            var (keyA, _) = await BurnAtTip(a, 5_500M, Signers[0]);
            var (keyB, _) = await BurnAtTip(b, 9_000M, Signers[1]);
            var at = Tip + 1;
            Pin(new SlashCorrection(b.Address, keyB, at, 5_000M), new SlashCorrection(a.Address, keyA, at, 5_000M));
            var parent = SlashDigest.AsOf(Tip);
            Assert.True(await Take(Next()));
            Assert.Equal((5_500M, 9_000M), (Balance(a), Balance(b)));
            var entries = SlashDigest.AllEntries();
            Assert.Equal((b.Address, a.Address), (entries[^2].Address, entries[^1].Address));
            Assert.Equal(SlashDigest.Next(SlashDigest.Next(parent, SlashDigest.CorrectionKind, b.Address, at, 5_000M), SlashDigest.CorrectionKind, a.Address, at, 5_000M), entries[^1].Digest);
            Assert.Equal(((long?)at, (long?)at), (ValidatorBond.Row(a.Address)!.SlashCorrectedAtHeight, ValidatorBond.Row(b.Address)!.SlashCorrectedAtHeight));
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// The node's own check finds a state that crossed a pinned correction without applying it, a corrected row no
        /// correction pins (or pins at another amount), and a correction entry no corrected row gives.
        /// </summary>
        [Fact]
        public async Task TheNodesCheck_FindsACorrectionCrossedUnapplied_AnUnpinnedCorrectedRow_AndAStrayEntry()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            var (key, slashedAt) = await BurnAtTip(culprit, 5_000M, Signers[0]);
            await Advance(2);

            // Crossed on a build without it.
            Pin(new SlashCorrection(culprit.Address, key, slashedAt + 1, 5_000M));
            Assert.Contains("was not applied to this state", SlashDigest.MismatchWithEvidence());

            // Applied, then held by a node whose list does not pin it, or pins another amount.
            var correction = new SlashCorrection(culprit.Address, key, Tip + 1, 5_000M);
            Pin(correction);
            Assert.True(await Take(Next()));
            Assert.Null(SlashDigest.MismatchWithEvidence());
            Pin();
            Assert.Contains("which no correction this node holds pins", SlashDigest.MismatchWithEvidence());
            Pin(correction with { Amount = 4_000M });
            Assert.Contains("which no correction this node holds pins", SlashDigest.MismatchWithEvidence());

            // A correction entry no corrected row gives.
            Pin(correction);
            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorEvidenceRow>(SlashingEvidence.Collection);
            var row = rows.FindById(key);
            row.CorrectedAtHeight = null;
            rows.Update(row);
            Assert.Contains("which no corrected evidence row gives", SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// A bond slashed in its exit hold: the correction credits the burn back and keeps the exit it had (below the slash),
        /// the span closed there, the bond released.
        /// </summary>
        [Fact]
        public async Task ACorrectionOfABondSlashedInItsExitHold_KeepsItsExit()
        {
            await StartTheChain(3);
            await Advance(4);
            var culprit = _members[^1];
            SetBalance(culprit, 6_000M);
            var exitAt = Tip - 2;
            ExitedAt(culprit, exitAt);
            Globals.SlashBurnHeight = exitAt;
            Assert.True(await Take(Next(Sent(Signers[0], Pair(culprit, Text(exitAt, 1, 1_000), Text(exitAt, 2, 1_001))))));
            var key = Key(culprit, exitAt);
            var slashedAt = Tip;
            Assert.Equal(1_000M, Balance(culprit));
            Assert.Equal(slashedAt, ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);

            Pin(new SlashCorrection(culprit.Address, key, Tip + 1, 5_000M));
            Assert.True(await Take(Next()));
            Assert.Equal(6_000M, Balance(culprit));
            var bond = ValidatorBond.Row(culprit.Address)!;
            Assert.Equal((exitAt, true, (long?)Tip), (bond.ExitHeight, bond.Released, bond.SlashCorrectedAtHeight));
            Assert.Equal(exitAt, Assert.Single(bond.ClosedSpans).ExitHeight);
            Assert.Equal(exitAt, ValidatorBond.ExitAsOf(bond, Tip + 1));
            Assert.Equal(0M, ValidatorBond.LockedAmount(culprit.Address, Tip + 1));
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        /// <summary>
        /// A burn for a finality offence is corrected as any other: the pin names its FinalityDouble key, the stored amount is
        /// credited back with a digest entry, and the address reads slashed up to the lift. From the lift a finality offence
        /// whose votes target checkpoints below the correction (a double or a surround) is no evidence: the correction answered
        /// for it.
        /// </summary>
        [Fact]
        public async Task AFinalityBurn_IsCorrectedAsAnyOther_AndFinalityVotesBelowTheCorrectionAreNoEvidenceFromTheLift()
        {
            await StartFinality(3);
            await AdvanceThrough(At(F + 3));
            Globals.SlashBurnHeight = At(F + 2);
            Globals.FinalitySlashBurnHeight = At(F + 2);
            Assert.True(await Take(Next(Sent(Signers[2], DoubleVote(_voter, F, F + 2)))));
            var key = DoubleKey(_voter, F + 2);
            var slashedAt = Tip;
            Assert.Equal((slashedAt, 5_000M), (SlashingEvidence.Row(key)!.RecordedAtHeight, SlashingEvidence.Row(key)!.Burned));
            Assert.Equal(3_000M, StateData.GetSpecificAccountStateTrei(_voter.Address)!.Balance);

            var correctAt = Tip + 1;
            Pin(new SlashCorrection(_voter.Address, key, correctAt, 5_000M));
            SlashCorrections.Validate(Globals.SlashCorrections, Globals.SlashBurnHeight);
            Assert.True(await Take(Next()));
            Assert.Equal(correctAt, Tip);
            Assert.Equal(8_000M, StateData.GetSpecificAccountStateTrei(_voter.Address)!.Balance);
            Assert.Equal((long?)correctAt, SlashingEvidence.Row(key)!.CorrectedAtHeight);
            var bond = ValidatorBond.Row(_voter.Address)!;
            Assert.Equal(((long?)slashedAt, (long?)correctAt), (bond.SlashedAtHeight, bond.SlashCorrectedAtHeight));
            var entry = SlashDigest.AllEntries()[^1];
            Assert.Equal((SlashDigest.CorrectionKind, _voter.Address, correctAt, 5_000M, SlashCorrections.SourceOf(key)), (entry.Kind, entry.Address, entry.Height, entry.Amount, entry.Source));
            Assert.Null(SlashDigest.MismatchWithEvidence());

            // Up to the lift (the block after the change point above the slash, the seats running here) it still reads slashed.
            var surround = SurroundVote(_voter, (F, F + 3), (F + 1, F + 2));
            Assert.Contains("already slashed", await Refusal(surround));

            // With no change point to wait for, the lift is the block after the correction: from there the votes are forgiven.
            var priorEvery = Globals.SeatChangePointBlocks;
            try
            {
                Globals.SeatChangePointBlocks = 0;
                Assert.Equal(correctAt + 1, ValidatorBond.SlashLiftHeight(bond));
                Assert.Contains("corrected", await Refusal(surround));
                Assert.Contains("corrected", await Refusal(DoubleVote(_voter, F, F + 3)));
            }
            finally { Globals.SeatChangePointBlocks = priorEvery; }
        }

        /// <summary>
        /// The voter's double vote for epoch F + 2 burned at the block after checkpoint F + 3 and corrected at the next one,
        /// which is checkpoint F + <paramref name="epochsAfterF"/>'s: the setup of the test above. Returns the correction's block.
        /// </summary>
        private async Task<long> AFinalityBurnCorrectedAtCheckpoint(long epochsAfterF)
        {
            await StartFinality(3);
            await AdvanceThrough(At(F + 3));
            Globals.SlashBurnHeight = At(F + 2);
            Globals.FinalitySlashBurnHeight = At(F + 2);
            Assert.True(await Take(Next(Sent(Signers[2], DoubleVote(_voter, F, F + 2)))));
            var key = DoubleKey(_voter, F + 2);
            var correctAt = Tip + 1;
            Assert.Equal(At(F + epochsAfterF), correctAt);
            Pin(new SlashCorrection(_voter.Address, key, correctAt, 5_000M));
            Assert.True(await Take(Next()));
            Assert.Equal(8_000M, StateData.GetSpecificAccountStateTrei(_voter.Address)!.Balance);
            return correctAt;
        }

        /// <summary>
        /// A correction forgives only an offence both of whose votes were signed below it. From the lift a surround whose
        /// inner vote targets a checkpoint below the correction and whose outer vote targets the correction's own checkpoint
        /// is evidence: recorded, and slashing the address again (the bond the first slash ended holds no stake, so nothing
        /// burns). One with both targets below the correction is refused as corrected.
        /// </summary>
        [Fact]
        public async Task AfterAFinalityCorrection_ASurroundWhoseOuterVoteIsAtOrAboveIt_IsEvidence_OneWhollyBelowIsNot()
        {
            var correctAt = await AFinalityBurnCorrectedAtCheckpoint(4);
            var priorEvery = Globals.SeatChangePointBlocks;
            try
            {
                // The first change point above the slash is the correction's block, which ejected the voter: the lift is the
                // next block, and the seats the votes' links read (below it) still hold the voter.
                Globals.SeatChangePointBlocks = correctAt - Globals.SeatPopulationHeight;
                var seats = ValidatorSeats.SetInForceAt(correctAt)!;
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
                {
                    ChangePointHeight = correctAt, Members = seats.Members.Where(m => m != _voter.Address).ToList(),
                });
                Assert.Equal(Tip + 1, ValidatorBond.SlashLiftHeight(ValidatorBond.Row(_voter.Address)!));

                var whollyBelow = SurroundVote(_voter, (F, F + 3), (F + 1, F + 2));
                Assert.Contains("corrected", await Refusal(whollyBelow));
                var straddling = SurroundVote(_voter, (F, F + 4), (F + 1, F + 2));
                Assert.Null(await Refusal(straddling));

                Assert.True(await Take(Next(Sent(Signers[2], straddling))));
                var row = SlashingEvidence.Row(SurroundKey(_voter, F + 4, F + 2))!;
                // The bond the first slash ended holds no stake: the offence is recorded and slashes the address, burning nothing.
                Assert.Equal((Tip, 0M, (long?)null), (row.RecordedAtHeight, row.Burned, row.CorrectedAtHeight));
                Assert.Equal(8_000M, StateData.GetSpecificAccountStateTrei(_voter.Address)!.Balance);
                var bond = ValidatorBond.Row(_voter.Address)!;
                Assert.Equal(((long?)Tip, (long?)correctAt), (bond.SlashedAtHeight, bond.CorrectedSlashes?.Single().CorrectedAtHeight));
                Assert.Null(SlashDigest.MismatchWithEvidence());
            }
            finally { Globals.SeatChangePointBlocks = priorEvery; }
        }

        /// <summary>
        /// The same for two election records for one epoch and rung: from the lift of a correction at c, a pair whose effective
        /// heights straddle c is evidence and a pair wholly below c is refused as corrected.
        /// </summary>
        [Fact]
        public async Task AfterACorrection_ElectionRecordsStraddlingIt_AreEvidence_RecordsWhollyBelowAreNot()
        {
            await StartTheChain(3);
            await Advance(12);
            var stall = Tip - 3;
            ElectionsFrom(stall);
            var culprit = Signers[1];
            var correctAt = Tip - 1;
            Bond(new ValidatorBondRow { Address = culprit.Address, BondedAtHeight = 1, FundedSinceHeight = 1, SlashedAtHeight = correctAt - 1, SlashCorrectedAtHeight = correctAt });
            var priorEvery = Globals.SeatChangePointBlocks;
            try
            {
                Globals.SeatChangePointBlocks = 0;
                Assert.True(ValidatorBond.SlashLiftHeight(ValidatorBond.Row(culprit.Address)!) <= Tip + 1);
                var a = Election(stall + 1, Epoch1, 0, "xC1", "xC2", "xC3");
                Assert.Contains("corrected", await Refusal(TwoRecords(culprit, a, Election(correctAt - 1, Epoch1, 0, "xC1", "xC2", "xC4"))));
                Assert.Null(await Refusal(TwoRecords(culprit, a, Election(correctAt, Epoch1, 0, "xC1", "xC2", "xC4"))));
            }
            finally { Globals.SeatChangePointBlocks = priorEvery; }
        }
    }
}
