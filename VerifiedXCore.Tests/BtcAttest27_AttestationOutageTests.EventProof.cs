using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BtcEventProofHeight an event of a Bitcoin report is proven at its transaction's own position only, and no seat is suspended
    /// for an attestation outage: stalled reports are not recorded, and only missing heartbeats suspend a seat.
    /// </summary>
    public partial class BtcAttest27_AttestationOutageTests
    {
        /// <summary>Runs <paramref name="body"/> with the evidence rule in force and BtcEventProofHeight at <paramref name="from"/>.</summary>
        private static Task WithEventProofRule(long from, Func<Task> body) => WithEvidenceRule(H1, async () =>
        {
            var prior = Globals.BtcEventProofHeight;
            Globals.BtcEventProofHeight = from;
            try { await body(); }
            finally { Globals.BtcEventProofHeight = prior; }
        });

        /// <summary>
        /// The last transaction of a block of three is paired with itself in the block's tree, so it also leads to the root at position
        /// 3. A report with its quorum is taken with the event at the transaction's own position only, whole or named by its id.
        /// </summary>
        [Fact]
        public async Task AReportWithItsQuorum_NamesItsEventsTransactionAtItsOwnPositionOnly() =>
            await WithEventProofRule(long.MaxValue, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var quorum = _seats.Take(5).ToList();
                var first = Deposited(vault.Script);
                await Mine(Signed(ReportOf(first), quorum));
                var coin = Outpoint(_btc.Block(first).Transactions[1], 0);
                var at = _btc.Mine(Pay(Elsewhere(), 10_000), Pay(vault.Script, 50_000));
                _btc.MineEmpty(BtcAttestRules.Depth);
                BtcReport At(long position, bool byId)
                {
                    var report = ReportOf(at);
                    var ev = Assert.Single(report.Events);
                    Assert.Equal(2, ev.Position);
                    report.Events[0] = new BtcReportEvent
                    {
                        Position = position, Branch = ev.Branch, TxHex = byId ? null : ev.TxHex,
                        Txid = byId ? _btc.Block(at).Transactions[2].GetHash().ToString() : null, Spends = byId ? new() { coin } : null,
                    };
                    return report;
                }

                foreach (var byId in new[] { false, true })
                    Assert.True((await Verify(Signed(At(3, byId), quorum), Tip + 1)).Ok);       // the block below the height
                Globals.BtcEventProofHeight = Tip + 1;                                       // the height's own block
                foreach (var byId in new[] { false, true })
                {
                    await Refused(Signed(At(3, byId), quorum), "the position is malformed");
                    Assert.True((await Verify(Signed(At(2, byId), quorum), Tip + 1)).Ok);
                }
                await Mine(Signed(ReportOf(at), quorum));
                Assert.Equal(at, BtcAttestStore.GetMeta()!.EventsThroughHeight);
            });

        /// <summary>
        /// From the height a stalled report is refused, at admission, in validation and when a block carrying it is applied. Seats that
        /// signed none and seats that did stay alike, and the report is mined once enough of them sign.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_NoStalledReportIsRecorded_NobodyIsSuspended_AndTheReportWaitsForItsQuorum() =>
            await WithEventProofRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = Deposited(vault.Script);
                var tx = Stalled(ReportOf(at), Withholders);
                Assert.False((await TransactionValidatorService.VerifyTX(tx)).Item1);              // into the mempool
                await Refused(tx, "no longer recorded");
                await Apply(Tip + 1, tx);
                Assert.Empty(BtcReportOutage.OnTheCurrentState());

                await AdvanceTo(First);
                await AdvanceTo(Second);
                foreach (var s in _seats) Assert.Equal(SeatState.Seat, StateOf(s));
                Assert.Equal(_seats.Count, BtcAttestStore.SignerSet(Epoch)!.Addresses.Count);
                await Refused(Signed(ReportOf(at), _seats.Take(4)), "5 of 7 are required");    // two thirds of seven is five
                await Mine(Signed(ReportOf(at), _seats.Take(5)));
                Assert.Equal(at, BtcAttestStore.GetMeta()!.EventsThroughHeight);
            });

        /// <summary>
        /// A record made before the height suspends nobody from it, also when the height is the change point itself. In the block
        /// before, it did.
        /// </summary>
        [Theory]
        [InlineData(H1 + 5, false)]
        [InlineData(First, false)]
        [InlineData(First + 1, true)]
        public async Task ARecordFromBeforeTheHeight_SuspendsNobody_FromIt(long height, bool suspended) =>
            await WithEventProofRule(height, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var report = ReportOf(Deposited(vault.Script));
                await Mine(Stalled(report, Withholders));
                Assert.True(Tip < height);
                if (height < First) await AdvanceTo(height);                                  // every node applies the height's own block
                await AdvanceTo(First);
                foreach (var h in Honest) Assert.Equal(suspended ? SeatState.Suspended : SeatState.Seat, StateOf(h));
                Assert.NotNull(Record(report.Hash()));                                        // kept, and read by nothing
                Assert.Equal(suspended, BtcReportOutage.At(First) != null);
            });

        /// <summary>
        /// A seat suspended for an outage before the height comes back on a heartbeat from it, whose endorsement names no report. One
        /// that sends none stays out, and on the Base signer list, until it leaves that suspension.
        /// </summary>
        [Fact]
        public async Task ASeatSuspendedBeforeTheHeight_ComesBackOnAHeartbeat() =>
            await WithEventProofRule(First + 1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Mine(Stalled(ReportOf(Deposited(vault.Script)), Honest));
                await AdvanceTo(First);
                var (back, silent) = (Withholders.First(), Withholders.Last());
                Assert.Equal(SeatState.Suspended, StateOf(back));
                await Apply(First + 1, Heartbeat(back, Epoch, new string('a', 64)));

                await AdvanceTo(Second);
                Assert.Equal(SeatState.Seat, StateOf(back));
                Assert.Contains(back.Address, ValidatorSeats.SetInForceAt(Second + 1)!.Members);
                Assert.False(BtcReportOutage.IsSuspended(back.Address));
                Assert.Equal(SeatState.Suspended, StateOf(silent));
                Assert.True(ValidatorSeats.KeptOnBaseListOutsideP(ValidatorSeats.Row(silent.Address)!, Second));
            });
    }
}
