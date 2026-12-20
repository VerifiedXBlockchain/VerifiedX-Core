using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A bond row keeps at most ValidatorBond.MaxClosedSpans closed spans from Globals.CsReportV3RulesHeight: a heartbeat or
    /// registration that would close one more is refused at admission and in a block (VerifyTX at a height), and applied
    /// anyway (UpdateTreis) changes nothing, the exit standing. Up to the cap, and below the gate, a heartbeat in the exit
    /// wait resumes the bond and closes its span as before.
    /// </summary>
    public partial class ValidatorBondTests
    {
        [Fact]
        public async Task FromTheReportV3Rules_ABondKeepsAtMostTheCapOfClosedSpans_AndAReturnPastItIsRefused()
        {
            await StartTheRule();
            var prior = Globals.CsReportV3RulesHeight;
            using var gates = new HoldGates(long.MaxValue);                    // exits are not final: a heartbeat in the wait resumes
            try
            {
                Globals.PathAuditRulesHeight = 250;
                Globals.CsReportV3RulesHeight = 250;
                var v = _old[1];

                // A row one short of the cap, as many returns would leave it.
                var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                var row = ValidatorBond.Row(v.Address)!;
                row.ClosedSpans = Enumerable.Range(0, ValidatorBond.MaxClosedSpans - 1)
                    .Select(i => new BondSpan { BondedAtHeight = Rule, FundedSinceHeight = 0, ExitHeight = Rule }).ToList();
                bonds.Upsert(row);

                // The last return the row has room for: admitted, and it closes the span.
                await Apply(300, ExitOf(v));
                var (ok, why) = await Verify(LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), 310);
                Assert.True(ok, why);
                await Apply(310, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
                row = ValidatorBond.Row(v.Address)!;
                Assert.Equal(0, row.ExitHeight);
                Assert.Equal(ValidatorBond.MaxClosedSpans, row.ClosedSpans.Count);
                Assert.Equal(300, row.ClosedSpans.Last().ExitHeight);

                // One more: refused for a heartbeat and a registration alike, at admission and in a block. Judged 100 blocks
                // after the heartbeat at 310, so the one-per-100-blocks limit on validator transactions does not answer first.
                await Apply(320, ExitOf(v));
                await Apply(419);
                foreach (var type in new[] { TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.VBTC_V2_VALIDATOR_REGISTER })
                {
                    (ok, why) = await Verify(LifecycleTx(v, type), 420);
                    Assert.False(ok);
                    Assert.Contains($"exited and come back {ValidatorBond.MaxClosedSpans} times", why);
                    // Mempool admission, with no block height: judged at the block after the tip (420).
                    Assert.Equal(419, Globals.LastBlock.Height);
                    (ok, why) = await TransactionValidatorService.VerifyTX(LifecycleTx(v, type));
                    Assert.False(ok);
                    Assert.Contains($"exited and come back {ValidatorBond.MaxClosedSpans} times", why);
                }

                // Applied anyway: the exit stands and the row keeps no more spans.
                await Apply(420, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
                row = ValidatorBond.Row(v.Address)!;
                Assert.Equal(320, row.ExitHeight);
                Assert.Equal(ValidatorBond.MaxClosedSpans, row.ClosedSpans.Count);

                // Below the gate the heartbeat is admitted and resumes the bond, as before.
                Globals.CsReportV3RulesHeight = long.MaxValue;
                (ok, why) = await Verify(LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), 440);
                Assert.True(ok, why);
                // Admission below the gate: the heartbeat is admitted, and a registration is not refused by the cap (whatever
                // the registry says of the heartbeat block 420 holds).
                (ok, why) = await TransactionValidatorService.VerifyTX(LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
                Assert.True(ok, why);
                (_, why) = await TransactionValidatorService.VerifyTX(LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
                Assert.DoesNotContain("exited and come back", why ?? "");
                await Apply(440, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
                row = ValidatorBond.Row(v.Address)!;
                Assert.Equal(0, row.ExitHeight);
                Assert.Equal(ValidatorBond.MaxClosedSpans + 1, row.ClosedSpans.Count);
            }
            finally { Globals.CsReportV3RulesHeight = prior; }
        }

        /// <summary>
        /// A row at the cap whose spans all ended beyond any rule's reach (the evidence window and the stake's hold below the
        /// block) is not refused: those spans go, the return is admitted and closes its own. Refused, an address that came back
        /// that often was locked out of validating for good, though nothing could read the spans that filled its row.
        /// </summary>
        [Fact]
        public async Task AtTheCap_SpansBeyondEveryRulesReach_GiveWay_AndTheReturnIsAdmitted()
        {
            await StartTheRule();
            var prior = Globals.CsReportV3RulesHeight;
            using var gates = new HoldGates(long.MaxValue, record: 50);         // a short evidence window: the reach is 50 + the hold
            try
            {
                Globals.PathAuditRulesHeight = 250;
                Globals.CsReportV3RulesHeight = 250;
                var v = _old[2];
                var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                var row = ValidatorBond.Row(v.Address)!;
                row.ClosedSpans = Enumerable.Range(0, ValidatorBond.MaxClosedSpans)
                    .Select(_ => new BondSpan { BondedAtHeight = Rule, FundedSinceHeight = 0, ExitHeight = Rule }).ToList();
                bonds.Upsert(row);

                var exitAt = Rule + ValidatorBond.ClosedSpanReachBlocks + 100;
                await Apply(exitAt, ExitOf(v));
                var back = exitAt + 10;                                           // every old span ended beyond the reach
                Assert.True(Rule < back - ValidatorBond.ClosedSpanReachBlocks);
                var (ok, why) = await Verify(LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), back);
                Assert.True(ok, why);
                await Apply(back, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
                row = ValidatorBond.Row(v.Address)!;
                Assert.Equal(0, row.ExitHeight);                                  // the bond resumed
                Assert.Equal(exitAt, Assert.Single(row.ClosedSpans).ExitHeight);  // the old spans let go, its own kept
            }
            finally { Globals.CsReportV3RulesHeight = prior; }
        }
    }
}
