using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From AttestationOutageSuspendHeight seats that heartbeat but withhold report signatures no longer keep Bitcoin
    /// attestation stopped. A valid report short of its quorum is mined as a stalled report; once one has stood on an unmoved
    /// attested state for AttestationOutageBlocks, the next seats change point suspends every seat with no signature on a
    /// stalled report of the outage, and the seats that sign make two thirds of the smaller P. A made-up report records
    /// nothing; a stalled report that leaves out a block another one proves earns nothing; nobody is suspended when fewer than
    /// the least signer set took part; and a seat suspended so returns only with a report signature on chain, not a heartbeat.
    /// Driven through VerifyTX and UpdateTreis (the seats' step runs in the change point's block).
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class BtcAttest27_AttestationOutageTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const long ChangePoints = 1_200;
        /// <summary>The seats start at block 1, so their first set is in force from the first block here; change points follow every 1,200.</summary>
        private const long First = 1 + ChangePoints, Second = 1 + 2 * ChangePoints, Third = 1 + 3 * ChangePoints;
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly List<V> _seats;
        private readonly (long, long, long, long, long, long, long) _prior =
            (Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.SeatRolesHeight, Globals.SeatSuspendBlocks, Globals.AttestationOutageSuspendHeight, Globals.AttestationOutageBlocks, Globals.SignerEndorsementHeight);

        public BtcAttest27_AttestationOutageTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            _seats = Signers.Concat(Enumerable.Range(0, 3).Select(_ => NewKey())).ToList();
            Globals.SeatPopulationHeight = 1;
            Globals.SeatChangePointBlocks = ChangePoints;
            Globals.SeatRolesHeight = H1;
            Globals.SeatSuspendBlocks = 1_000_000;            // no seat is suspended for missing heartbeats here
            Globals.AttestationOutageSuspendHeight = H1;
            Globals.AttestationOutageBlocks = 600;
            Globals.SignerEndorsementHeight = H1;              // heartbeats carry endorsements
            var attest = DbContext.DB_BtcAttest;
            attest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(new ValidatorSeatRow { Address = ValidatorSeats.SeededMarkerForTests, EnteredAtHeight = 1 });
            foreach (var s in _seats)
            {
                attest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = s.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
                attest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(new ValidatorSeatRow
                    { Address = s.Address, State = SeatState.Seat, EnteredAtHeight = 1, AgedAtHeight = 1, BondFundedSinceHeight = 1, LastSignOfLifeHeight = H1 });
            }
            attest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
                { ChangePointHeight = 1, Members = _seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = _seats.Count });
        }

        public override void Dispose()
        {
            (Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.SeatRolesHeight, Globals.SeatSuspendBlocks, Globals.AttestationOutageSuspendHeight, Globals.AttestationOutageBlocks, Globals.SignerEndorsementHeight) = _prior;
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;
        private static long Epoch => BtcAttestRules.EpochOf(Tip + 1);
        private IEnumerable<V> Honest => _seats.Take(4);
        private IEnumerable<V> Withholders => _seats.Skip(4);

        /// <summary>A deposit to the vault, buried; returns the Bitcoin block it is in.</summary>
        private long Deposited(NBitcoin.Script vault)
        {
            var at = _btc.Mine(Pay(vault, 50_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            return at;
        }

        /// <summary>The forward report of Bitcoin block <paramref name="at"/> under the current epoch.</summary>
        private BtcReport ReportOf(long at) =>
            Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(at), at, _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, _btc.Tip), Epoch));

        private static VfxTx Stalled(BtcReport report, IEnumerable<V> signers)
        {
            report.Signatures = signers.Select(v => Sign(v, report)).ToList();
            return BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_STALLED_REPORT, report.ToCanonicalJson());
        }

        private async Task Mine(VfxTx tx)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
        }

        private async Task Refused(VfxTx tx, string because)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.False(ok, "accepted");
            Assert.Contains(because, why);
        }

        private static SeatState StateOf(V seat) => ValidatorSeats.Row(seat.Address)!.State;

        private static VfxTx Heartbeat(V from, long epoch, string reportHash)
        {
            var data = Newtonsoft.Json.Linq.JObject.FromObject(new { ValidatorAddress = from.Address, IPAddress = "10.0.0.1", FrostPublicKey = from.Pub, IsS3C = false });
            data[BtcSignerAttendance.HeartbeatField] = Newtonsoft.Json.Linq.JObject.FromObject(new BtcSignerAttendance.Endorsement
            {
                Epoch = epoch, ReportHash = reportHash, Signature = SignatureService.CreateSignature(BtcReport.SigningMessage(reportHash), from.Key, from.Pub),
            });
            return new VfxTx
            {
                TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, FromAddress = from.Address, ToAddress = from.Address,
                Hash = $"hb-{Guid.NewGuid():N}", Data = data.ToString(Formatting.None),
            };
        }

        [Fact]
        public async Task SeatsThatWithholdReportSignatures_AreSuspendedAfterTheOutage_AndTheRestMineTheReport()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var report = ReportOf(Deposited(vault.Script));
            Assert.Equal(5, BtcAttestRules.RequiredSignatures(BtcAttestStore.SignerSet(Epoch)!.Addresses.Count)); // seven seats: five sign a report

            await Refused(Signed(ReportOf(_btc.Tip - BtcAttestRules.Depth), Honest), "5 of 7 are required"); // the four alone mine no report
            await Mine(Stalled(report, Honest));                                           // four sign; three withhold
            Assert.True(BtcReportOutage.IsRecorded(report.Hash()));
            Assert.Null(BtcReportOutage.At(Tip + 1));                                      // not yet an outage

            await AdvanceTo(First);                                                        // the change point: an outage now
            foreach (var w in Withholders) Assert.Equal(SeatState.Suspended, StateOf(w));
            foreach (var h in Honest) Assert.Equal(SeatState.Seat, StateOf(h));
            Assert.Equal(4, ValidatorSeats.SetInForceAt(Tip + 1)!.Members.Count);

            await AdvanceTo(H1 + 2 * BtcAttestRules.EpochBlocks);                          // the next epoch is drawn from the four
            Assert.Equal(4, BtcAttestStore.SignerSet(Epoch)!.Addresses.Count);
            var before = BtcAttestStore.GetMeta()!.EventsThroughHeight;
            await Mine(Signed(ReportOf(_btc.Tip - BtcAttestRules.Depth), Honest));        // two thirds of four: the report is mined
            Assert.True(BtcAttestStore.GetMeta()!.EventsThroughHeight > before);
        }

        [Fact]
        public async Task AStalledReport_IsAValidReportShortOfItsQuorum_AndNothingElse()
        {
            var prior = Globals.AttestationOutageSuspendHeight;
            await Start();
            var vault = await CreateVault(H1 + 1);
            var report = ReportOf(Deposited(vault.Script));

            Globals.AttestationOutageSuspendHeight = long.MaxValue;
            await Refused(Stalled(report, Honest), "not recorded before their height");
            Globals.AttestationOutageSuspendHeight = prior;

            await Refused(Stalled(report, _seats.Take(5)), "it carries the quorum");
            await Refused(Stalled(report, Array.Empty<V>()), "at least one signature");
            var forged = ReportOf(_btc.Tip - BtcAttestRules.Depth);
            forged.Headers[^1] = forged.Headers[0];                                        // not a chain of Bitcoin headers
            await Refused(Stalled(forged, Honest), "Stalled Bitcoin report refused");
            var outsider = NewKey();
            await Refused(Stalled(ReportOf(_btc.Tip - BtcAttestRules.Depth), Honest.Take(2).Append(outsider)), "is not a signer");

            await Mine(Stalled(report, Honest));
            await Refused(Stalled(ReportOf(_btc.Tip - BtcAttestRules.Depth), Honest), "recorded already on this state");
        }

        [Fact]
        public async Task AStalledReportThatLeavesOutABlockAnotherProves_EarnsNothing()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var first = Deposited(vault.Script);
            var later = Deposited(vault.Script);
            var honest = ReportOf(first);
            var skipping = ReportOf(later);                                                // says the first block held nothing

            await Mine(Stalled(skipping, Withholders));
            await Mine(Stalled(honest, Honest));

            var recorded = BtcAttestStore.Db.GetCollection<BtcReportOutage.StalledReportRow>(BtcReportOutage.StalledReports);
            Assert.True(recorded.FindById(skipping.Hash())!.Incomplete);
            Assert.False(recorded.FindById(honest.Hash())!.Incomplete);
            var outage = BtcReportOutage.At(Tip + Globals.AttestationOutageBlocks)!;
            Assert.Equal(Honest.Select(h => h.Address).OrderBy(a => a, StringComparer.Ordinal), outage.TookPart.OrderBy(a => a, StringComparer.Ordinal));

            await AdvanceTo(First);
            foreach (var w in Withholders) Assert.Equal(SeatState.Suspended, StateOf(w));
        }

        /// <summary>
        /// Two records on the same state can lie on different Bitcoin branches above the attested tip. One with an event in a block
        /// of its own branch says nothing about the block at that height of the other, so the honest record stays complete and its
        /// signers take part; one on the same branch still makes it incomplete (the test above).
        /// </summary>
        [Fact]
        public async Task ARecordOnAnotherBranch_LeavesAnHonestRecordComplete_AndItsSignersInP()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var fork = _btc.ForkAfter(_btc.Tip);
            _btc.MineEmpty(1);                                                             // the honest branch: no vault event here
            var later = Deposited(vault.Script);                                           // its first one, a block on
            var elsewhere = fork.Mine(Pay(vault.Script, 70_000));                          // another branch: an event at that height
            fork.MineEmpty(BtcAttestRules.Depth);
            Assert.Equal(later - 1, elsewhere);
            var honest = ReportOf(later);
            var other = Assert.Single(BtcBlockScanner.BuildForward(fork.Block(elsewhere), elsewhere, fork.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, fork.Tip), Epoch));

            await Mine(Stalled(other, Withholders));
            await Mine(Stalled(honest, Honest));

            var recorded = BtcAttestStore.Db.GetCollection<BtcReportOutage.StalledReportRow>(BtcReportOutage.StalledReports);
            Assert.False(recorded.FindById(honest.Hash())!.Incomplete);
            Assert.False(recorded.FindById(other.Hash())!.Incomplete);
            var outage = BtcReportOutage.At(Tip + Globals.AttestationOutageBlocks)!;
            Assert.Equal(_seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), outage.TookPart.OrderBy(a => a, StringComparer.Ordinal));

            await AdvanceTo(First);
            foreach (var h in Honest) Assert.Equal(SeatState.Seat, StateOf(h));
        }

        private sealed class View : VerifiedXCore.Bitcoin.Attestation.Net.IBtcChainView
        {
            private readonly Btc _chain;
            public View(Btc chain) { _chain = chain; }
            public long TipHeight => _chain.Tip;
            public BtcHeader? HeaderAt(long height) => height >= Checkpoint - 11 && height <= TipHeight ? _chain.Header(height) : null;
            public NBitcoin.Block? BlockAt(long height) => height >= Checkpoint - 11 && height <= TipHeight ? _chain.Block(height) : null;
        }

        /// <summary>
        /// A recorded stalled report that this node's own view confirms in full (the block and part of its own plan, every event
        /// one of its plan's, its headers this node's own, fewer of them) is signed too, so a true report the others chose
        /// reaches its quorum; one that skips a block this node's plan reports is not.
        /// </summary>
        /// <summary>Mines a stalled report and keeps its block in the block store, as a node does (the fixture's blocks are not stored).</summary>
        private async Task MineAndStore(VfxTx tx)
        {
            await Mine(tx);
            VerifiedXCore.Data.BlockchainData.GetBlocks().InsertSafe(new VerifiedXCore.Models.Block { Height = Tip, Hash = Globals.LastBlock.Hash, Transactions = new List<VfxTx> { tx } });
        }

        [Fact]
        public async Task ARecordedStalledReportTheNodesOwnViewConfirms_IsSigned_AndOneThatSkipsABlockIsNot()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var first = Deposited(vault.Script);
            var shorter = ReportOf(first);
            await MineAndStore(Stalled(shorter, Withholders));
            var later = Deposited(vault.Script);
            var own = ReportOf(first);                                                     // more headers since: another hash, same block
            Assert.NotEqual(shorter.Hash(), own.Hash());
            var plan = new BtcPlan().With(BtcPlannedReport.Forward, own);

            var signed = BtcReportService.CoSignable(new View(_btc), plan, BtcAttestStore.GetMeta()!, Tip);
            Assert.Equal(shorter.Hash(), Assert.Single(signed).Hash());

            var skipping = ReportOf(later);
            await MineAndStore(Stalled(skipping, Withholders));
            signed = BtcReportService.CoSignable(new View(_btc), plan, BtcAttestStore.GetMeta()!, Tip);
            Assert.DoesNotContain(signed, r => r.Hash() == skipping.Hash());
        }

        /// <summary>
        /// A recorded final report that leaves out one of the block's vault events is not co-signed: mined, it would move the
        /// events-through height past the event. Nor is one signed under an epoch that can no longer be mined or endorsed.
        /// </summary>
        [Fact]
        public async Task ARecordedReportThatOmitsAnEvent_OrWhoseEpochHasPassed_IsNotCoSigned()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = _btc.Mine(Pay(vault.Script, 50_000), Pay(vault.Script, 60_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var own = ReportOf(at);
            Assert.Equal(2, own.Events.Count);
            Assert.True(BtcReport.TryParse(own.ToCanonicalJson(), out var omitting, out _));
            omitting!.Events.RemoveAt(1);                                                  // still the block's last part
            Assert.True(omitting.Final);
            await MineAndStore(Stalled(omitting, Withholders));
            var plan = new BtcPlan().With(BtcPlannedReport.Forward, own);
            Assert.Empty(BtcReportService.CoSignable(new View(_btc), plan, BtcAttestStore.GetMeta()!, Tip));

            // A true one, recorded under epoch 0 (the omitting one covers the same block; drop it to record this one).
            BtcAttestStore.Db.GetCollection<BtcReportOutage.StalledReportRow>(BtcReportOutage.StalledReports).DeleteAll();
            var shorter = ReportOf(at);
            await MineAndStore(Stalled(shorter, Withholders));
            _btc.MineEmpty(1);                                                             // this node's own plan has a header more
            plan = new BtcPlan().With(BtcPlannedReport.Forward, ReportOf(at));
            Assert.Equal(shorter.Hash(), Assert.Single(BtcReportService.CoSignable(new View(_btc), plan, BtcAttestStore.GetMeta()!, Tip)).Hash());
            await AdvanceTo(H1 + 2 * BtcAttestRules.EpochBlocks);                          // two epochs on: it can no longer be mined
            var later = new BtcPlan().With(BtcPlannedReport.Forward, ReportOf(at));
            Assert.Empty(BtcReportService.CoSignable(new View(_btc), later, BtcAttestStore.GetMeta()!, Tip));
        }

        /// <summary>
        /// A report reaching its quorum drops every stalled report recorded before it, so no later state (one a rewind returns
        /// to included) counts their age or signers again.
        /// </summary>
        [Fact]
        public async Task AMinedReport_DropsTheStalledReportsRecordedBeforeIt()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = Deposited(vault.Script);
            var stalled = ReportOf(at);
            await Mine(Stalled(stalled, Honest));
            Assert.True(BtcReportOutage.IsRecorded(stalled.Hash()));
            await Mine(Signed(ReportOf(at), _seats.Take(5)));                              // the quorum signs after all
            Assert.False(BtcReportOutage.IsRecorded(stalled.Hash()));
            Assert.Null(BtcReportOutage.At(Tip + Globals.AttestationOutageBlocks));
        }

        /// <summary>
        /// A suspended seat that endorsed a recorded stalled report keeps the return it earned when another report reaches its
        /// quorum before the next change point and the stalled records are dropped.
        /// </summary>
        [Fact]
        public async Task AReturnEarned_IsKept_WhenAReportIsMinedBeforeTheNextChangePoint()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = Deposited(vault.Script);
            var stalled = ReportOf(at);
            await Mine(Stalled(stalled, Honest));
            await AdvanceTo(First);
            var back = Withholders.First();
            Assert.Equal(SeatState.Suspended, StateOf(back));

            await Apply(Tip + 1, Heartbeat(back, Epoch, stalled.Hash()));                // a report signature on chain: its return is earned
            await AdvanceTo(H1 + 2 * BtcAttestRules.EpochBlocks);                          // the set of four
            await Mine(Signed(ReportOf(at), Honest));                                      // a report reaches its quorum: the records go
            Assert.False(BtcReportOutage.IsRecorded(stalled.Hash()));

            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
            var row = rows.FindById(back.Address)!;
            row.LastSignOfLifeHeight = Tip;
            rows.Update(row);
            await AdvanceTo(Second);
            Assert.Equal(SeatState.Seat, StateOf(back));
        }

        /// <summary>
        /// A suspended seat that endorses an incomplete stalled report (one another record proves left a block out) earns no
        /// return: such a record earns nothing, for coming back as for taking part.
        /// </summary>
        [Fact]
        public async Task EndorsingAnIncompleteStalledReport_EarnsNoReturn()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var first = Deposited(vault.Script);
            var later = Deposited(vault.Script);
            var skipping = ReportOf(later);
            await Mine(Stalled(skipping, Withholders));
            await Mine(Stalled(ReportOf(first), Honest));                                  // proves the skipping one incomplete
            await AdvanceTo(First);
            var back = Withholders.First();
            Assert.Equal(SeatState.Suspended, StateOf(back));

            await Apply(Tip + 1, Heartbeat(back, Epoch, skipping.Hash()));               // its own incomplete report
            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
            var row = rows.FindById(back.Address)!;
            row.LastSignOfLifeHeight = Tip;
            rows.Update(row);
            await AdvanceTo(Second);
            Assert.Equal(SeatState.Suspended, StateOf(back));
        }

        /// <summary>One copy of a stalled report waits in the mempool: another copy of it, timed otherwise, is refused.</summary>
        [Fact]
        public async Task ASecondCopyOfAStalledReport_IsRefusedWhileOneIsHeld()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var first = Stalled(ReportOf(Deposited(vault.Script)), Honest);
            VerifiedXCore.Data.TransactionData.GetPool().InsertSafe(first);
            var copy = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_STALLED_REPORT, first.Data, first.Timestamp - 1);
            Assert.NotEqual(first.Hash, copy.Hash);
            Assert.Equal("This stalled Bitcoin report is already in the mempool.", BtcAttestTxValidator.FirstCopyRefusal(copy));
        }

        [Fact]
        public async Task FewerThanTheLeastSignerSetTookPart_NobodyIsSuspended()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Mine(Stalled(ReportOf(Deposited(vault.Script)), Honest.Take(BtcAttestRules.MinSigners - 1)));
            Assert.NotNull(BtcReportOutage.At(First));

            await AdvanceTo(First);
            foreach (var s in _seats) Assert.Equal(SeatState.Seat, StateOf(s));
        }

        [Fact]
        public async Task ASeatSuspendedForAnOutage_ReturnsOnAReportSignature_NotOnAHeartbeatAlone()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var stalled = ReportOf(Deposited(vault.Script));
            await Mine(Stalled(stalled, Honest));
            await AdvanceTo(First);
            var back = Withholders.First();
            Assert.Equal(SeatState.Suspended, StateOf(back));

            // A sign of life without a report signature: still out at the next change point.
            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
            var row = rows.FindById(back.Address)!;
            row.LastSignOfLifeHeight = Tip;
            rows.Update(row);
            await AdvanceTo(Second - 1);
            await Apply(Tip + 1, Heartbeat(back, Epoch, new string('a', 64)));           // not a report's hash: no credit
            Assert.Equal(Second, Tip);                                                     // the change point has passed
            Assert.Equal(SeatState.Suspended, StateOf(back));

            // Its heartbeat endorses the recorded stalled report: a report signature on chain, so it comes back at the next one.
            await Apply(Tip + 1, Heartbeat(back, Epoch, stalled.Hash()));
            row = rows.FindById(back.Address)!;
            row.LastSignOfLifeHeight = Tip;
            rows.Update(row);
            await AdvanceTo(Third);
            Assert.Equal(SeatState.Seat, StateOf(back));                                   // back through the queue, entered at once
            Assert.Contains(back.Address, ValidatorSeats.SetInForceAt(Tip + 1)!.Members);
            Assert.False(BtcReportOutage.IsSuspended(back.Address));
        }

        /// <summary>
        /// A seat suspended for an outage that then leaves (here its bond ends) took its record with it only from the height.
        /// Below it the record stayed for good, so every report block walked the epochs since the suspension for it, and the
        /// address still counted as suspended for the outage. A record left from before the height goes with the next report
        /// mined from it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASeatThatLeavesWhileSuspendedForAnOutage_TakesItsRecordWithIt_FromTheHeight(bool rule)
        {
            var prior = Globals.OutageRowsBoundHeight;
            try
            {
                Globals.OutageRowsBoundHeight = rule ? H1 : long.MaxValue;
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = Deposited(vault.Script);
                await Mine(Stalled(ReportOf(at), Honest));
                await AdvanceTo(First);
                var gone = Withholders.First();
                Assert.Equal(SeatState.Suspended, StateOf(gone));
                Assert.True(BtcReportOutage.IsSuspended(gone.Address, Tip + 1));

                var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                var bond = bonds.FindById(gone.Address)!;
                bond.FundedSinceHeight = 2;                                                // its bond ended and was funded anew: it left
                bonds.Update(bond);
                await AdvanceTo(Second);
                Assert.Equal(SeatState.Out, StateOf(gone));
                Assert.Equal(!rule, BtcReportOutage.IsSuspended(gone.Address));            // the record stayed only below the height
                Assert.Equal(!rule, BtcReportOutage.IsSuspended(gone.Address, Tip + 1));
                if (rule) return;

                // The height comes after it left: the next report mined takes the record left before it away.
                Globals.OutageRowsBoundHeight = Tip + 1;
                Assert.False(BtcReportOutage.IsSuspended(gone.Address, Tip + 1));
                await Mine(Signed(ReportOf(at), Honest));
                Assert.False(BtcReportOutage.IsSuspended(gone.Address));
                foreach (var w in Withholders.Skip(1))
                    Assert.True(BtcReportOutage.IsSuspended(w.Address, Tip + 1));          // the seats still suspended keep theirs
            }
            finally { Globals.OutageRowsBoundHeight = prior; }
        }

        /// <summary>
        /// A seat that was suspended once, came back and served since is suspended by an outage. Of its exit time it has used the
        /// 400 blocks it was away, not the 800 it served too: it is still a suspended seat at the next change point, not out.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASeatAnOutageSuspendsAgain_HasTheRestOfItsExitTime_FromTheHeight(bool rule)
        {
            var prior = (Globals.CeremonyLivenessHeight, Globals.ExitClockTimeAwayHeight, Globals.SeatSuspendedExitBlocks);
            try
            {
                Globals.CeremonyLivenessHeight = H1;
                Globals.ExitClockTimeAwayHeight = rule ? H1 : long.MaxValue;
                Globals.SeatSuspendedExitBlocks = 2_000;
                await Start();
                var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
                var (again, firstTime) = (Withholders.First(), Withholders.Last());
                var row = ValidatorSeats.Row(again.Address)!;
                (row.ExitClockFromHeight, row.QueuedAtHeight, row.EnteredAtHeight) = (First - 1_200, First - 800, First - 800);
                if (rule) row.AwayClockFromHeight = First - 1_200;
                rows.Update(row);
                var vault = await CreateVault(H1 + 1);
                await Mine(Stalled(ReportOf(Deposited(vault.Script)), Honest));
                await AdvanceTo(First);
                Assert.Equal(SeatState.Suspended, StateOf(again));
                Assert.Equal(rule ? First - 400 : null, ValidatorSeats.Row(again.Address)!.AwayClockFromHeight);
                Assert.Equal((First, rule ? First : null), (ValidatorSeats.Row(firstTime.Address)!.ExitClockFromHeight, ValidatorSeats.Row(firstTime.Address)!.AwayClockFromHeight));

                await AdvanceTo(Second);
                Assert.Equal(rule ? SeatState.Suspended : SeatState.Out, StateOf(again));
                Assert.Equal(SeatState.Suspended, StateOf(firstTime));
            }
            finally { (Globals.CeremonyLivenessHeight, Globals.ExitClockTimeAwayHeight, Globals.SeatSuspendedExitBlocks) = prior; }
        }
    }
}
