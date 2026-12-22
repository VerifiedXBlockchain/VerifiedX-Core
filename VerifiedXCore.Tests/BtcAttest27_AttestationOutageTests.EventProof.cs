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
    /// From BtcEventProofHeight an event of a Bitcoin report is proven at its transaction's own position only. The last
    /// transaction of a block of three is paired with itself in the block's tree, so it also leads to the root at position 3.
    /// </summary>
    public partial class BtcAttest27_AttestationOutageTests
    {
        private const long Own = 2, Copy = 3;

        /// <summary>Runs <paramref name="body"/> with the evidence rule in force and the rule for what an event proves from <paramref name="from"/>.</summary>
        private static Task WithEventProofRule(long from, Func<Task> body) => WithEvidenceRule(H1, async () =>
        {
            var prior = Globals.BtcEventProofHeight;
            Globals.BtcEventProofHeight = from;
            try { await body(); }
            finally { Globals.BtcEventProofHeight = prior; }
        });

        /// <summary>A buried Bitcoin block of three transactions, the last paying the vault; returns its height.</summary>
        private long DepositedLast(NBitcoin.Script vault)
        {
            var at = _btc.Mine(Pay(Elsewhere(), 10_000), Pay(vault, 50_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            return at;
        }

        /// <summary>The report of that block with its deposit named at the copy's position.</summary>
        private BtcReport AtTheCopy(long at)
        {
            var report = ReportOf(at);
            var ev = Assert.Single(report.Events);
            Assert.Equal(Own, ev.Position);
            ev.Position = Copy;
            return report;
        }

        /// <summary>A vault with one recorded coin; returns its deposit script and the coin's outpoint.</summary>
        private async Task<(NBitcoin.Script Script, string Coin)> VaultHoldingACoin()
        {
            var vault = await CreateVault(H1 + 1);
            var at = Deposited(vault.Script);
            await Mine(Signed(ReportOf(at), _seats.Take(5)));
            var coin = Outpoint(_btc.Block(at).Transactions[1], 0);
            Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin(coin)!.Status);
            return (vault.Script, coin);
        }

        /// <summary>
        /// The report with its deposit at the copy's position is refused, at admission, in validation and when a block carrying it is applied;
        /// the honest report is recorded and at the change point its signers keep their seats. Below the height the first one is
        /// taken, the honest report counts as leaving its event out, and its signers are the ones suspended.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AReportNamingAnEventAtTheCopysPosition_IsRefused_AndTheHonestOneRecorded(bool rule) =>
            await WithEventProofRule(rule ? H1 : long.MaxValue, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = DepositedLast(vault.Script);
                var copied = AtTheCopy(at);
                var tx = Stalled(copied, Withholders);
                Assert.Equal(!rule, (await TransactionValidatorService.VerifyTX(tx)).Item1);      // into the mempool
                if (rule)
                {
                    await Refused(tx, "the position is malformed");
                    await Apply(Tip + 1, tx);
                    Assert.Null(Record(copied.Hash()));
                    await Mine(Stalled(ReportOf(at), Honest));
                }
                else
                {
                    await Mine(tx);
                    await Refused(Stalled(ReportOf(at), Honest), "leaves out a vault event");
                }

                await AdvanceTo(First);
                foreach (var h in Honest) Assert.Equal(rule ? SeatState.Seat : SeatState.Suspended, StateOf(h));
                foreach (var w in Withholders) Assert.Equal(rule ? SeatState.Suspended : SeatState.Seat, StateOf(w));
            });

        /// <summary>
        /// An honest record stays complete: a report made after it that names the same transaction twice, by its id at its own
        /// position and whole at the copy's, is refused. Below the height it is taken and the honest record counts as incomplete.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARecordedHonestReport_StaysComplete_WhenALaterOneNamesItsEventAtTheCopysPositionToo(bool rule) =>
            await WithEventProofRule(rule ? H1 : long.MaxValue, async () =>
            {
                await Start();
                var (script, coin) = await VaultHoldingACoin();
                var at = DepositedLast(script);
                var honest = ReportOf(at);
                await Mine(Stalled(honest, Honest));

                var twice = AtTheCopy(at);
                twice.Events.Insert(0, new BtcReportEvent
                {
                    Position = Own, Txid = _btc.Block(at).Transactions[(int)Own].GetHash().ToString(), Spends = new() { coin }, Branch = twice.Events[0].Branch,
                });
                var tx = Stalled(twice, Withholders);
                if (rule) await Refused(tx, "the position is malformed");
                else await Mine(tx);

                Assert.Equal(!rule, Record(honest.Hash())!.Incomplete);
                await AdvanceTo(First);
                foreach (var h in Honest) Assert.Equal(rule ? SeatState.Seat : SeatState.Suspended, StateOf(h));
            });

        /// <summary>
        /// The rule holds for every form of event: one that names its transaction by id, and one of a report with its quorum. At
        /// the transaction's own position each is taken. Below the height the copy's position is taken as before.
        /// </summary>
        [Fact]
        public async Task ASpendOnlyEvent_AndAReportWithItsQuorum_NameTheirTransactionAtItsOwnPositionOnly() =>
            await WithEventProofRule(long.MaxValue, async () =>
            {
                await Start();
                var (script, coin) = await VaultHoldingACoin();
                var at = DepositedLast(script);
                BtcReport SpendOnlyAt(long position)
                {
                    var report = ReportOf(at);
                    report.Events[0] = new BtcReportEvent
                    {
                        Position = position, Txid = _btc.Block(at).Transactions[(int)Own].GetHash().ToString(), Spends = new() { coin }, Branch = report.Events[0].Branch,
                    };
                    return report;
                }
                var quorum = _seats.Take(5).ToList();

                Assert.True((await Verify(Stalled(SpendOnlyAt(Copy), Honest), Tip + 1)).Ok);   // the block below the height
                Assert.True((await Verify(Signed(AtTheCopy(at), quorum), Tip + 1)).Ok);
                Globals.BtcEventProofHeight = Tip + 1;                                      // the height's own block
                await Refused(Stalled(SpendOnlyAt(Copy), Honest), "the position is malformed");
                await Refused(Signed(SpendOnlyAt(Copy), quorum), "the position is malformed");
                await Refused(Signed(AtTheCopy(at), quorum), "the position is malformed");
                Assert.True((await Verify(Stalled(SpendOnlyAt(Own), Honest), Tip + 1)).Ok);
                await Mine(Signed(ReportOf(at), quorum));
                Assert.Equal(at, BtcAttestStore.GetMeta()!.EventsThroughHeight);
            });

        /// <summary>
        /// A record made before the height with an event at the copy's position counts for nothing from it: as the height's block
        /// starts the records are dropped, and the honest report is taken in the next one. When the height is a seats change
        /// point the records are gone before the seats are judged, so nobody is suspended by them.
        /// </summary>
        [Theory]
        [InlineData(H1 + 5)]
        [InlineData(First)]
        public async Task ARecordFromBeforeTheHeight_SuspendsNoHonestSeat_FromIt(long height) =>
            await WithEventProofRule(height, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = DepositedLast(vault.Script);
                var copied = AtTheCopy(at);
                await Mine(Stalled(copied, Withholders));
                await Refused(Stalled(ReportOf(at), Honest), "leaves out a vault event");
                Assert.True(Tip + 1 < height);

                await AdvanceTo(height);
                Assert.Null(Record(copied.Hash()));
                foreach (var s in _seats) Assert.Equal(SeatState.Seat, StateOf(s));
                await Refused(Stalled(AtTheCopy(at), Withholders), "the position is malformed");
                await Mine(Stalled(ReportOf(at), Honest));

                await AdvanceTo(height == First ? Second : First);
                foreach (var h in Honest) Assert.Equal(SeatState.Seat, StateOf(h));
                foreach (var w in Withholders) Assert.Equal(SeatState.Suspended, StateOf(w));
            });

        /// <summary>
        /// A transaction of the block pays a vault every record knows and, with a second output, an address no vault has yet; the
        /// next one spends that output. The honest record carries the first only. The vault is registered after it, and a report
        /// made then carries both: the record could not have known the second, so it stays complete and its signers keep their
        /// seats. Below the height the second counted as known since the first one's vault was.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACoinOfAVaultRegisteredAfterARecord_MadeByAnEventTheRecordHas_DoesNotMakeItIncomplete(bool rule) =>
            await WithEventProofRule(rule ? H1 : long.MaxValue, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var laterAddress = NewTaprootAddress();
                var at = DepositedAndSpentOn(vault.Script, ScriptOf(laterAddress));
                var honest = ReportOf(at);
                Assert.Single(honest.Events);
                await Mine(Stalled(honest, Honest));

                await CreateVault(Tip + 1, laterAddress);
                await AdvanceTo(First - 2);
                await Refused(Stalled(ReportOf(at), Honest), "taken part already");
                var both = ReportOf(at);
                Assert.Equal(2, both.Events.Count);
                await Mine(Stalled(both, Withholders));                                        // the block before the change point

                Assert.Equal(!rule, Record(honest.Hash())!.Incomplete);
                await AdvanceTo(First);
                foreach (var h in Honest) Assert.Equal(rule ? SeatState.Seat : SeatState.Suspended, StateOf(h));
            });

        /// <summary>
        /// The same two transactions with both vaults registered before the records: one that leaves out the second is still shown
        /// incomplete, and its signers are the ones suspended.
        /// </summary>
        [Fact]
        public async Task ACoinMadeAndSpentInTheBlock_StillShowsARecordLeavingItsSpendOut_WhenItsVaultWasKnown() =>
            await WithEventProofRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var second = await CreateVault(H1 + 2);
                var at = DepositedAndSpentOn(vault.Script, second.Script);
                var full = ReportOf(at);
                Assert.Equal(2, full.Events.Count);
                var omitting = ReportOf(at);
                omitting.Events.RemoveAt(1);

                await Mine(Stalled(omitting, Withholders));
                await Mine(Stalled(full, Honest));
                Assert.True(Record(omitting.Hash())!.Incomplete);
                await AdvanceTo(First);
                foreach (var h in Honest) Assert.Equal(SeatState.Seat, StateOf(h));
                foreach (var w in Withholders) Assert.Equal(SeatState.Suspended, StateOf(w));
            });

        /// <summary>A buried block with a transaction paying both scripts, and one spending the second output to nobody watched; returns its height.</summary>
        private long DepositedAndSpentOn(NBitcoin.Script first, NBitcoin.Script second)
        {
            var deposit = Pay(null, (first, 50_000), (second, 60_000));
            var at = _btc.Mine(deposit, Pay(new[] { new NBitcoin.OutPoint(deposit.GetHash(), 1) }, (Elsewhere(), 59_000)));
            _btc.MineEmpty(BtcAttestRules.Depth);
            return at;
        }

        /// <summary>A suspended seat whose signature was on chain before the height keeps the return it earned when the records are dropped.</summary>
        [Fact]
        public async Task AReturnEarnedBeforeTheHeight_IsKeptWhenTheRecordsAreDropped() =>
            await WithEventProofRule(long.MaxValue, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = Deposited(vault.Script);
                var report = ReportOf(at);
                await Mine(Stalled(report, Honest));
                await AdvanceTo(First);
                var back = Withholders.First();
                var silent = Withholders.Last();
                var again = ReportOf(at);
                again.SignerEpoch = report.SignerEpoch;
                await Mine(Stalled(again, new[] { back }));

                Globals.BtcEventProofHeight = Tip + 1;
                await Apply(Tip + 1);
                Assert.Null(Record(report.Hash()));
                Assert.False(BtcReportOutage.HeldBack(back.Address, First, Tip));
                Assert.True(BtcReportOutage.HeldBack(silent.Address, First, Tip));
            });
    }
}
