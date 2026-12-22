using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node that stops between a burn's writes (the row and slash, the debit in the account database, the row's mark that
    /// the debit landed) leaves a row still marked as owing its debit. Before it judges any block, and at startup, the debit
    /// is completed exactly once when the signer's balance proves it never landed, only the mark is taken off when the
    /// balance proves it did, and the state is flagged as missing the rest of that block; either way, and when any other
    /// balance proves neither, the node judges and commits no block until a restore or rebuild repairs the state. Evidence is judged against the table as
    /// of the height it is judged at: a later row or a later slash never changes an earlier block's verdict.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private static readonly InvalidOperationException Stopped = new("the process stopped here");

        private static ValidatorEvidenceRow OnlyRow() => Assert.Single(SlashingEvidence.AllRows());

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABurnCutOffBetweenItsWrites_IsCompletedExactlyOnce_BeforeTheNextBlockIsJudged(bool afterTheDebit)
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 7_500M);
            Globals.SlashBurnHeight = Tip;
            var evidence = Offence(Signers[0], culprit, Tip);
            try
            {
                if (afterTheDebit) SlashingEvidence.StopAfterDebitForTests = () => throw Stopped;
                else SlashingEvidence.StopAfterRowForTests = () => throw Stopped;
                SlashingEvidence.OnTransactionApplied(evidence, Tip + 1);
            }
            finally
            {
                SlashingEvidence.StopAfterRowForTests = null;
                SlashingEvidence.StopAfterDebitForTests = null;
            }

            // What the stop left: the row and the slash, marked as owing the debit, with the balance it is taken from.
            var row = OnlyRow();
            Assert.True(row.DebitPending);
            Assert.Equal(7_500M, row.BalanceBeforeDebit);
            Assert.Equal(5_000M, row.Burned);
            Assert.Equal(Tip + 1, ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);
            Assert.Equal(afterTheDebit ? 2_500M : 7_500M, Balance(culprit));
            Assert.True(SlashingEvidence.AnyDebitPending());
            Assert.False(StateTreiStatusService.NeedsRepair());
            // The row's slashing digest entry was written with it: the amount burned, at the block that recorded it.
            var entry = Assert.Single(SlashDigest.AllEntries());
            Assert.Equal((row.Key, row.RecordedAtHeight, 5_000M), (entry.Source, entry.Height, entry.Amount));
            Assert.Null(SlashDigest.MismatchWithEvidence());

            // The next block judged first completes it: debited once in all, the mark off, and the state flagged as missing
            // the rest of the block the stop cut off. That block is not judged, nor committed: the state is missing writes.
            // The network's next block, made while this node's digest is still read (held below the tip once flagged).
            var next = Next();
            var tip = Tip;
            Assert.False(await Take(next));
            Assert.Equal(tip, Tip);
            Assert.Equal(2_500M, Balance(culprit));
            Assert.False(OnlyRow().DebitPending);
            Assert.False(SlashingEvidence.AnyDebitPending());
            Assert.True(StateTreiStatusService.NeedsRepair());
            Assert.True(StateTreiStatusService.HeldForBurnRepair());

            // Again, and at a restart: nothing is owed, nothing debited, and blocks stay held.
            Assert.Equal(0, SlashingEvidence.CompletePendingBurns());
            Assert.True(SlashingEvidence.HoldsBlocks());
            Assert.False(await Take(next));
            Assert.Equal(tip, Tip);
            Assert.Equal(2_500M, Balance(culprit));

            // A failure recorded later keeps the hold; a rebuild's start (a new record) lifts it.
            StateTreiStatusService.SetFailed("a later failure");
            Assert.True(StateTreiStatusService.HeldForBurnRepair());
            StateTreiStatusService.SetRebuildStarted();
            Assert.False(StateTreiStatusService.HeldForBurnRepair());
            StateTreiStatusService.SetIncompleteApply("put back for the restore below");
            Assert.False(StateTreiStatusService.HeldForBurnRepair());          // another incomplete apply does not hold blocks
            StateTreiStatusService.SetBurnCutOff("as the stop left it");

            // A restore or a completed rebuild marks the state synced: blocks are judged again.
            StateTreiStatusService.SetSynced(Tip);
            Assert.False(SlashingEvidence.HoldsBlocks());
            Assert.True(await Take(Next()));
            Assert.Equal(tip + 1, Tip);
            Assert.Equal(2_500M, Balance(culprit));

            // Completing it left the one entry as it was: the table still matches the rows and chains from D_0.
            Assert.Equal(entry.Digest, Assert.Single(SlashDigest.AllEntries()).Digest);
            Assert.Null(SlashDigest.MismatchWithEvidence());
        }

        [Fact]
        public async Task ABurnCutOffBetweenItsWrites_WhoseBalanceProvesNeither_HoldsEveryBlockUntilTheStateIsReplaced()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 7_500M);
            Globals.SlashBurnHeight = Tip;
            try
            {
                SlashingEvidence.StopAfterRowForTests = () => throw Stopped;
                SlashingEvidence.OnTransactionApplied(Offence(Signers[0], culprit, Tip), Tip + 1);
            }
            finally { SlashingEvidence.StopAfterRowForTests = null; }

            // The balance is neither the one the burn read nor that less the burn: whether the debit landed is not known.
            SetBalance(culprit, 6_000M);
            var next = Next(); // the network's next block, made while this node's digest is still read
            Assert.False(await Take(next));
            Assert.Equal(6_000M, Balance(culprit));
            Assert.True(OnlyRow().DebitPending);
            Assert.True(StateTreiStatusService.NeedsRepair());
            Assert.Equal(1, SlashingEvidence.CompletePendingBurns());
            Assert.False(await Take(next));

            // A restore or rebuild replaces the evidence table with the rest of the state and marks it synced; then blocks are
            // judged again. The table alone is not enough.
            DbContext.DB_BtcAttest.GetCollection<ValidatorEvidenceRow>(SlashingEvidence.Collection).DeleteAll();
            Assert.False(await Take(next));
            StateTreiStatusService.SetSynced(Tip);
            Assert.True(await Take(Next()));
        }

        /// <summary>
        /// The debit sets the block's state root on the signer's account, as every other account write of the block does.
        /// </summary>
        [Fact]
        public async Task TheBurnsDebit_SetsTheBlocksStateRoot()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            SetBalance(culprit, 7_500M);
            Globals.SlashBurnHeight = Tip;
            var carrying = Next(Offence(Signers[0], culprit, Tip));
            Assert.True(await Take(carrying));
            var account = StateData.GetSpecificAccountStateTrei(culprit.Address)!;
            Assert.Equal(2_500M, account.Balance);
            Assert.Equal(carrying.GetStateRoot(), account.StateRoot);
            Assert.False(OnlyRow().DebitPending);
        }

        /// <summary>
        /// A burn's debit and a correction's credit completed after a stop set the block's own state root on the account, read
        /// from the stored block's hashed fields, whatever text the stored copy holds in that field.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWriteCompletedAfterAStop_SetsTheBlocksOwnStateRoot(bool correction)
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            string? key = null;
            if (correction) (key, _) = await BurnAtTip(culprit, 5_000M, Signers[0]);
            else
            {
                SetBalance(culprit, 7_500M);
                Globals.SlashBurnHeight = Tip;
            }
            var at = Tip + 1;
            var stored = Next();
            stored.StateRoot = new string('a', 65_536);
            BlockchainData.GetBlocks().Insert(stored);
            if (correction)
            {
                Pin(new SlashCorrection(culprit.Address, key!, at, 5_000M));
                SlashingEvidence.StopAfterCorrectionWriteForTests = () => throw Stopped;
                try { Assert.Throws<InvalidOperationException>(() => SlashingEvidence.ApplyCorrections(at, stored.GetStateRoot())); }
                finally { SlashingEvidence.StopAfterCorrectionWriteForTests = null; }
            }
            else
            {
                SlashingEvidence.StopAfterRowForTests = () => throw Stopped;
                try { SlashingEvidence.OnTransactionApplied(Offence(Signers[0], culprit, Tip), at, stateRoot: stored.GetStateRoot()); }
                finally { SlashingEvidence.StopAfterRowForTests = null; }
            }
            Assert.True(SlashingEvidence.AnyDebitPending());

            SlashingEvidence.CompletePendingBurns();

            Assert.False(SlashingEvidence.AnyDebitPending());
            var account = StateData.GetSpecificAccountStateTrei(culprit.Address)!;
            Assert.Equal(correction ? 5_000M : 2_500M, account.Balance);
            Assert.Equal(stored.GetStateRoot(), account.StateRoot);
        }

        /// <summary>
        /// Evidence is judged as of the height it is judged at (a rescan of an older block on a later table): a slash or a
        /// row from that block or later is not read, and neither is a slash below the burn height. The apply alone also reads
        /// what its own block's earlier evidence wrote.
        /// </summary>
        [Fact]
        public async Task EvidenceIsJudged_AsOfItsHeight_NeverOnALaterRowOrSlash()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            var h = Tip;
            var evidence = Offence(Signers[0], culprit, h);
            var at = Tip + 1;
            Assert.NotNull(SlashingEvidence.Check(evidence, at).Finding);

            // Recorded by a later block (the burn is off: recorded only).
            Assert.Equal(SlashingEvidence.ApplyOutcome.Recorded, SlashingEvidence.OnTransactionApplied(evidence, at + 3));
            Assert.NotNull(SlashingEvidence.Check(evidence, at).Finding);
            Assert.Contains("already recorded", SlashingEvidence.Check(evidence, at + 4).Refusal);
            DbContext.DB_BtcAttest.GetCollection<ValidatorEvidenceRow>(SlashingEvidence.Collection).DeleteAll();

            // Slashed by a later block: the earlier verdict stands; a later block refuses it.
            Globals.SlashBurnHeight = at - 1;
            Bond(new ValidatorBondRow { Address = culprit.Address, BondedAtHeight = 1, SlashedAtHeight = at + 5 });
            Assert.NotNull(SlashingEvidence.Check(evidence, at).Finding);
            Assert.NotNull(SlashingEvidence.Check(evidence, at + 5).Finding);
            Assert.Contains("already slashed", SlashingEvidence.Check(evidence, at + 6).Refusal);
            Assert.False(SlashingEvidence.AlreadySlashed(culprit.Address, at + 5));
            Assert.True(SlashingEvidence.AlreadySlashed(culprit.Address, at + 6));

            // A slash height below the burn gate is not read at all.
            Globals.SlashBurnHeight = at + 10;
            Assert.NotNull(SlashingEvidence.Check(evidence, at + 6).Finding);
            Assert.False(SlashingEvidence.AlreadySlashed(culprit.Address, at + 6));
        }
    }
}
