using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Slash corrections and held burns marked their block's apply incomplete on any throw. A throw caused by the rows they
    /// read is the same on every node, so it halted the chain. From CsReportV3RulesHeight each entry is read, planned and
    /// written in turn. A throw while planning its writes from the rows read (the plan reads and writes nothing) is a logged
    /// no-op on every node, and the block goes on. A throw while reading or writing is this node's own and still flags the
    /// block, so no node skips an entry its peers applied. Below the height every throw flags, as before.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private sealed class PlanFaultScope : IDisposable
        {
            private readonly long _gate = Globals.CsReportV3RulesHeight;
            private readonly long _failedAt = StateData.BlockStartFailedAtHeight;
            private readonly System.Collections.Generic.IReadOnlyList<SlashResume> _resumes = Globals.SlashResumes;

            public PlanFaultScope(long gate, string faultingKey)
            {
                Globals.CsReportV3RulesHeight = gate;
                SlashingEvidence.PlanFaultForTests = key =>
                {
                    if (key == faultingKey) throw new OverflowException("data the plan cannot work with");
                };
            }

            public void Dispose()
            {
                SlashingEvidence.PlanFaultForTests = null;
                Globals.CsReportV3RulesHeight = _gate;
                StateData.BlockStartFailedAtHeight = _failedAt;
                Globals.SlashResumes = _resumes;
            }
        }

        /// <summary>
        /// Through block validation and UpdateTreis: a correction whose plan throws flags its block below the height (the chain's
        /// halt, as it was). From the height it is a no-op: the block is taken, its start is not flagged, and nothing of the
        /// correction is written (rows, bond, digest and balance as before).
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACorrectionWhosePlanThrows_FlagsItsBlockBelowTheHeight_AndIsANoOpFromIt(bool fromTheHeight)
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            var (key, _) = await BurnAtTip(culprit, 7_500M, Signers[0]);
            var at = Tip + 1;
            Pin(new SlashCorrection(culprit.Address, key, at, 5_000M));
            using var scope = new PlanFaultScope(fromTheHeight ? at : long.MaxValue, key);
            StateData.BlockStartFailedAtHeight = -1;
            var before = (DigestImage(), BondImage(culprit), Balance(culprit));

            var taken = await Take(Next());

            if (fromTheHeight)
            {
                Assert.True(taken);
                Assert.Equal(at, Tip);
                Assert.Equal(-1, StateData.BlockStartFailedAtHeight);
                Assert.Equal(before, (DigestImage(), BondImage(culprit), Balance(culprit)));
                var row = SlashingEvidence.Row(key)!;
                Assert.Null(row.CorrectedAtHeight);
                Assert.Equal(at, row.PlanRefusedAtHeight);                                  // every node marks it alike
                // The node's own check at its next start takes it for the no-op it was, not for one crossed unapplied.
                Assert.Null(SlashDigest.MismatchWithEvidence());
                Assert.Equal(SlashingEvidence.PlanRefusedReason(at), SlashingEvidence.CorrectionNoOp(Globals.SlashCorrections[0], at, DbContext.DB_BtcAttest));
            }
            else
                Assert.Equal(at, StateData.BlockStartFailedAtHeight);
        }

        /// <summary>
        /// A real input whose plan throws: the credit would take the balance past what a decimal holds. Before, the throw came
        /// after the rows were written, which were then taken off, and the block was flagged on every node. Now it comes in the
        /// plan, before anything is written. From the height it is a no-op; below it, it still flags.
        /// </summary>
        [Fact]
        public async Task ACorrectionWhoseCreditOverflows_IsANoOpFromTheHeight_AndWritesNothing()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            var (key, _) = await BurnAtTip(culprit, 7_500M, Signers[0]);
            var at = Tip + 1;
            Pin(new SlashCorrection(culprit.Address, key, at, 5_000M));
            SetBalance(culprit, decimal.MaxValue - 1_000M);
            var before = (Image(), DigestImage(), BondImage(culprit), Balance(culprit));
            var beforeButTheMark = (DigestImage(), BondImage(culprit), Balance(culprit));
            var priorGate = Globals.CsReportV3RulesHeight;
            try
            {
                Globals.CsReportV3RulesHeight = long.MaxValue;
                Assert.Throws<OverflowException>(() => SlashingEvidence.ApplyCorrections(at, "root"));
                Assert.Equal(before, (Image(), DigestImage(), BondImage(culprit), Balance(culprit)));

                Globals.CsReportV3RulesHeight = at;
                Assert.Equal(0, SlashingEvidence.ApplyCorrections(at, "root"));
                Assert.Equal(beforeButTheMark, (DigestImage(), BondImage(culprit), Balance(culprit)));
                Assert.Equal(at, SlashingEvidence.Row(key)!.PlanRefusedAtHeight);
                Assert.Equal(0, SlashingEvidence.ApplyCorrections(at, "root"));                      // and again: nothing more
            }
            finally { Globals.CsReportV3RulesHeight = priorGate; }
        }

        /// <summary>
        /// From the height, a fault of this node still flags. A store that cannot be read throws, as does a credit that is not
        /// written, and the writes are taken off. So no node skips an entry its peers applied.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AReadOrWriteFaultOfThisNode_StillFlags()
        {
            await StartTheChain(3);
            await Advance(3);
            var culprit = _members[^1];
            var (key, _) = await BurnAtTip(culprit, 7_500M, Signers[0]);
            var at = Tip + 1;
            Pin(new SlashCorrection(culprit.Address, key, at, 5_000M));
            var priorGate = Globals.CsReportV3RulesHeight;
            try
            {
                Globals.CsReportV3RulesHeight = at;
                var dead = new LiteDatabase(new MemoryStream());
                dead.Dispose();
                Assert.ThrowsAny<Exception>(() => SlashingEvidence.ApplyCorrections(at, "root", dead));   // its rows cannot be read

                var before = (Image(), DigestImage(), BondImage(culprit), Balance(culprit));
                SlashingEvidence.CorrectionCreditForTests = _ => false;
                try { Assert.Throws<NodeStateFaultException>(() => SlashingEvidence.ApplyCorrections(at, "root")); }
                finally { SlashingEvidence.CorrectionCreditForTests = null; }
                Assert.Equal(before, (Image(), DigestImage(), BondImage(culprit), Balance(culprit)));

                // Applied as planned once nothing faults.
                Assert.Equal(1, SlashingEvidence.ApplyCorrections(at, "root"));
                Assert.Equal(at, SlashingEvidence.Row(key)!.CorrectedAtHeight);
            }
            finally { Globals.CsReportV3RulesHeight = priorGate; }
        }

        /// <summary>
        /// A held burn whose plan throws flags below the height and is a no-op from it, writing nothing. A debit that is not
        /// written still flags from the height, and its writes are taken off.
        /// </summary>
        [Fact]
        public async Task AHeldBurnWhosePlanThrows_FlagsBelowTheHeight_IsANoOpFromIt_AndAWriteFaultStillFlags()
        {
            var voters = await StartCap(5, 3);
            Assert.True(await Take(Next(DoubleVotes(Signers[0], voters, F + 2))));
            var heldKey = DoubleKey(voters[2], F + 2);
            AssertHeld(voters[2], heldKey, Tip, 8_000M);
            var at = Tip + 1;
            var effect = at + 1;
            Resume(ResumeAt(at, (voters[2], heldKey)));
            var before = (Image(), DigestImage(), BondImage(voters[2]), BalanceOf(voters[2]));

            using (new PlanFaultScope(long.MaxValue, heldKey))
                Assert.Throws<OverflowException>(() => SlashingEvidence.ApplyResumes(effect, "root"));
            Assert.Equal(before, (Image(), DigestImage(), BondImage(voters[2]), BalanceOf(voters[2])));

            // From the height a write fault of this node still flags, and its writes are taken off.
            var priorGate = Globals.CsReportV3RulesHeight;
            try
            {
                Globals.CsReportV3RulesHeight = effect;
                SlashingEvidence.BurnDebitForTests = _ => false;
                try { Assert.Throws<NodeStateFaultException>(() => SlashingEvidence.ApplyResumes(effect, "root")); }
                finally { SlashingEvidence.BurnDebitForTests = null; }
                Assert.Equal(before, (Image(), DigestImage(), BondImage(voters[2]), BalanceOf(voters[2])));
            }
            finally { Globals.CsReportV3RulesHeight = priorGate; }

            // From the height a plan fault is a no-op, marked alike on every node and read as one by every later look.
            using (new PlanFaultScope(effect, heldKey))
            {
                Resume(ResumeAt(at, (voters[2], heldKey)));
                Assert.Equal(0, SlashingEvidence.ApplyResumes(effect, "root"));
                Assert.Equal((before.Item2, before.Item3, before.Item4), (DigestImage(), BondImage(voters[2]), BalanceOf(voters[2])));
                Assert.Equal(effect, SlashingEvidence.Row(heldKey)!.PlanRefusedAtHeight);
                Assert.Equal(SlashingEvidence.PlanRefusedReason(effect),
                    SlashingEvidence.HeldBurnNoOp(new SlashHeldBurn(voters[2].Address, heldKey), effect, DbContext.DB_BtcAttest));
                Assert.Equal(0, SlashingEvidence.ApplyResumes(effect, "root"));
            }
        }
    }
}
