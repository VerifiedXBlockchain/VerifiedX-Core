using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Services;
using VerifiedXCore.Extensions;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>The stalled-report outage rule from StalledReportEvidenceHeight.</summary>
    public partial class BtcAttest27_AttestationOutageTests
    {
        /// <summary>Runs <paramref name="body"/> with the rule in force from <paramref name="from"/>.</summary>
        private static async Task WithEvidenceRule(long from, Func<Task> body)
        {
            var prior = Globals.StalledReportEvidenceHeight;
            Globals.StalledReportEvidenceHeight = from;
            try { await body(); }
            finally { Globals.StalledReportEvidenceHeight = prior; }
        }

        /// <summary>
        /// From the rule a Merkle proof sibling has one spelling: a report whose sibling carries an uppercase letter is
        /// refused, stalled or with its quorum, and the same report as honest builders write it is taken. Below the rule the
        /// uppercase one is still taken (blocks already made replay as before).
        /// </summary>
        [Fact]
        public async Task FromTheRule_AProofSiblingSpelledInUppercase_IsRefused()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = Deposited(vault.Script);

            BtcReport Respelled()
            {
                var report = ReportOf(at);
                var ev = report.Events.First(e => e.Branch is { Count: > 0 });
                ev.Branch![0] = ev.Branch[0].ToUpperInvariant();
                return report;
            }

            await WithEvidenceRule(Tip + 1, async () =>
            {
                await Refused(Stalled(Respelled(), Honest), "lowercase hex");
                await Refused(Signed(Respelled(), _seats.Take(5)), "lowercase hex");
                var coinbase = ReportOf(at);
                coinbase.CoinbaseBranch![0] = coinbase.CoinbaseBranch[0].ToUpperInvariant();
                await Refused(Stalled(coinbase, Honest), "lowercase hex");
                Assert.True((await Verify(Stalled(ReportOf(at), Honest), Tip + 1)).Item1);
            });

            await WithEvidenceRule(long.MaxValue, async () => await Mine(Stalled(Respelled(), Honest)));
        }

        private static BtcReportOutage.StalledReportRow? Record(string hash) =>
            BtcAttestStore.Db.GetCollection<BtcReportOutage.StalledReportRow>(BtcReportOutage.StalledReports).FindById(hash);

        private static IEnumerable<string> Addresses(IEnumerable<V> seats) => seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal);

        /// <summary>A Bitcoin block paying the vault twice, buried; returns its height.</summary>
        private long DepositedTwice(NBitcoin.Script vault)
        {
            var at = _btc.Mine(Pay(vault, 40_000), Pay(vault, 50_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            return at;
        }

        /// <summary>
        /// Three signers record first a final report of a block that leaves out one of its two vault events. The honest report of
        /// the same block is recorded after it, shows the first one incomplete, and its signers take part: at the change point
        /// the three are suspended and no honest seat is. Under the old rule the honest report was refused as a second record
        /// of the block, and the honest seats were the ones suspended.
        /// </summary>
        [Fact]
        public async Task AFirstRecordThatLeavesOutAnEventOfItsOwnBlock_KeepsNoHonestRecordOut_AndEarnsItsSignersNothing() =>
            await WithEvidenceRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = DepositedTwice(vault.Script);
                var full = ReportOf(at);
                Assert.Equal(2, full.Events.Count);
                var squat = ReportOf(at);
                squat.Events.RemoveAt(1);

                await Mine(Stalled(squat, Withholders));
                await Mine(Stalled(full, Honest));

                Assert.True(Record(squat.Hash())!.Incomplete);
                Assert.False(Record(full.Hash())!.Incomplete);
                Assert.Equal(Addresses(Honest), BtcReportOutage.At(Tip + Globals.AttestationOutageBlocks)!.TookPart.OrderBy(a => a, StringComparer.Ordinal));

                await AdvanceTo(First);
                foreach (var w in Withholders) Assert.Equal(SeatState.Suspended, StateOf(w));
                foreach (var h in Honest) Assert.Equal(SeatState.Seat, StateOf(h));
            });

        /// <summary>A majority short of the quorum records first a report that leaves an event out: the honest record is still taken.</summary>
        [Fact]
        public async Task AMajorityThatRecordsFirst_CannotBenchTheHonestSigners() =>
            await WithEvidenceRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = DepositedTwice(vault.Script);
                var squat = ReportOf(at);
                squat.Events.RemoveAt(0);
                var majority = _seats.Skip(3).ToList();   // four of seven, one short of the five a report needs
                var honest = _seats.Take(3).ToList();

                await Mine(Stalled(squat, majority));
                await Mine(Stalled(ReportOf(at), honest));

                Assert.True(Record(squat.Hash())!.Incomplete);
                await AdvanceTo(First);
                foreach (var m in majority) Assert.Equal(SeatState.Suspended, StateOf(m));
                foreach (var h in honest) Assert.Equal(SeatState.Seat, StateOf(h));
            });

        /// <summary>
        /// A seat whose signature comes later takes part: on the same report it is added to the record; under a later epoch its
        /// report of the same block is recorded beside the first. Neither is refused as a second record of the block.
        /// </summary>
        [Fact]
        public async Task ASeatThatSignsLater_TakesPart_OnTheSameReportOrUnderALaterEpoch() =>
            await WithEvidenceRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = Deposited(vault.Script);
                var report = ReportOf(at);
                var first = _seats.Take(2).ToList();

                await Mine(Stalled(report, first));
                var again = ReportOf(at);
                Assert.Equal(report.Hash(), again.Hash());
                await Mine(Stalled(again, first.Append(_seats[2])));             // the same report with one more signer
                Assert.Equal(Addresses(_seats.Take(3)), Record(report.Hash())!.Signers);

                await AdvanceTo(H1 + BtcAttestRules.EpochBlocks);                // a new epoch: a seat signs the block's report under it
                var later = ReportOf(at);
                Assert.NotEqual(report.Hash(), later.Hash());
                await Mine(Stalled(later, new[] { _seats[3] }));
                Assert.NotNull(Record(later.Hash()));

                var outage = BtcReportOutage.At(Tip + Globals.AttestationOutageBlocks)!;
                Assert.Equal(Addresses(_seats.Take(4)), outage.TookPart.OrderBy(a => a, StringComparer.Ordinal));
            });

        /// <summary>
        /// A seat that took part already brings nothing a record needs: its next stalled report is refused before it is verified
        /// (a bad signature does not change the answer), and one that a record already shows leaving out an event is refused.
        /// </summary>
        [Fact]
        public async Task AReportFromSeatsThatTookPartAlready_OrOneShownIncomplete_IsRefusedBeforeItIsVerified() =>
            await WithEvidenceRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = DepositedTwice(vault.Script);
                await Mine(Stalled(ReportOf(at), Honest));

                var again = ReportOf(at);
                again.Events.RemoveAt(1);
                var tx = Stalled(again, Honest);
                await Refused(tx, "taken part already");
                var broken = ReportOf(at);
                broken.Events.RemoveAt(0);
                broken.Signatures = Honest.Select(h => new BtcReportSignature { ValidatorAddress = h.Address, Signature = "not a signature" }).ToList();
                await Refused(BtcAttestTxValidator.Create(Models.TransactionType.VBTC_V2_BTC_STALLED_REPORT, broken.ToCanonicalJson()), "taken part already");

                var omitting = ReportOf(at);
                omitting.Events.RemoveAt(0);
                await Refused(Stalled(omitting, Withholders), "leaves out a vault event");
            });

        /// <summary>
        /// A vault created after an honest record, whose deposit sits in a block the record said held nothing, does not make the
        /// record incomplete: when it was recorded no node watched that vault. Its signers keep their credit.
        /// </summary>
        [Fact]
        public async Task AVaultRegisteredAfterARecord_DoesNotMakeItIncomplete() =>
            await WithEvidenceRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var laterAddress = NewTaprootAddress();
                var early = _btc.Mine(Pay(ScriptOf(laterAddress), 60_000));        // paid before its vault exists on VFX
                var at = Deposited(vault.Script);
                Assert.True(early < at);
                var honest = ReportOf(at);
                await Mine(Stalled(honest, Honest));

                await CreateVault(Tip + 1, laterAddress);                          // watched from a block below the record's
                var backdated = ReportOf(early);
                Assert.NotEmpty(backdated.Events);
                await Mine(Stalled(backdated, new[] { _seats[4] }));

                Assert.False(Record(honest.Hash())!.Incomplete);
                Assert.Contains(Honest.First().Address, BtcReportOutage.At(Tip + Globals.AttestationOutageBlocks)!.TookPart);
            });

        /// <summary>Runs <paramref name="body"/> with the evidence rule, and with a marked record counting on from H1 or not at all.</summary>
        private static async Task WithMarkedCountingOn(bool rule, Func<Task> body)
        {
            var prior = Globals.MarkedReportCountsOnHeight;
            Globals.MarkedReportCountsOnHeight = rule ? H1 : long.MaxValue;
            try { await WithEvidenceRule(H1, body); }
            finally { Globals.MarkedReportCountsOnHeight = prior; }
        }

        /// <summary>
        /// The honest seats sign a report; a vault paid in the same Bitcoin block is registered before that report is recorded, and
        /// the block before the change point another report shows the payment. Their report was true when they signed it: it
        /// counts at that change point, their corrected one is taken at once, and one that files none is out at the change point after.
        /// Without the rule every one of them is suspended.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AVaultRegisteredBetweenTheSignaturesAndTheRecord_SuspendsNobody_WhoFilesTheCorrectedReport(bool rule) =>
            await WithMarkedCountingOn(rule, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var laterAddress = NewTaprootAddress();
                var at = _btc.Mine(Pay(vault.Script, 50_000), Pay(ScriptOf(laterAddress), 60_000));
                _btc.MineEmpty(BtcAttestRules.Depth);
                var report = ReportOf(at);
                Assert.Single(report.Events);
                var signed = Stalled(report, Honest);
                await CreateVault(Tip + 1, laterAddress);
                await Mine(signed);

                await AdvanceTo(First - 2);
                Assert.False(Record(report.Hash())!.Incomplete);
                var shows = ReportOf(at);
                Assert.Equal(2, shows.Events.Count);
                await Mine(Stalled(shows, Withholders));
                Assert.True(Record(report.Hash())!.Incomplete);
                Assert.Equal(rule ? First - 1 : null, Record(report.Hash())!.IncompleteAt);

                await AdvanceTo(First);
                foreach (var h in Honest) Assert.Equal(rule ? SeatState.Seat : SeatState.Suspended, StateOf(h));
                if (!rule) return;

                await Mine(Stalled(ReportOf(at), Honest.Skip(1)));
                var endsAt = First - 1 + BtcReportOutage.MarkedCountsOnBlocks;
                Assert.Contains(Honest.First().Address, BtcReportOutage.At(endsAt - 1)!.TookPart);
                Assert.DoesNotContain(Honest.First().Address, BtcReportOutage.At(endsAt)!.TookPart);
                await AdvanceTo(Second);
                foreach (var h in Honest.Skip(1)) Assert.Equal(SeatState.Seat, StateOf(h));
                Assert.Equal(SeatState.Suspended, StateOf(Honest.First()));
            });

        /// <summary>
        /// A suspended seat adds its signature to a recorded report, which another one marks incomplete the block before the change
        /// point, for a vault registered as above: its signature still earns its return there. Without the rule it stays out.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASuspendedSeatsSignature_OnARecordMarkedJustBeforeTheChangePoint_StillEarnsItsReturn(bool rule) =>
            await WithMarkedCountingOn(rule, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var laterAddress = NewTaprootAddress();
                var at = _btc.Mine(Pay(vault.Script, 50_000), Pay(ScriptOf(laterAddress), 60_000));
                _btc.MineEmpty(BtcAttestRules.Depth);
                var report = ReportOf(at);
                var (signed, again) = (Stalled(report, Honest.Take(3)), ReportOf(at));
                await CreateVault(Tip + 1, laterAddress);
                await Mine(signed);
                var last = Honest.Last();                                             // takes part by its heartbeat: no record is signed by it yet
                await Apply(Tip + 1, Heartbeat(last, report.SignerEpoch, report.Hash()));

                await AdvanceTo(First);
                var back = Withholders.First();
                Assert.Equal(SeatState.Suspended, StateOf(back));
                Assert.Equal(SeatState.Seat, StateOf(last));
                await Mine(Stalled(again, new[] { back }));
                Assert.Contains(back.Address, Record(report.Hash())!.Signers);

                await AdvanceTo(Second - 3);
                await Apply(Tip + 1, Heartbeat(back, report.SignerEpoch, report.Hash()));  // a sign of life
                await Mine(Stalled(ReportOf(at), new[] { last }));
                Assert.True(Record(report.Hash())!.Incomplete);
                await AdvanceTo(Second);
                Assert.Equal(rule ? SeatState.Seat : SeatState.Suspended, StateOf(back));
            });

        /// <summary>
        /// An endorsement counts only under the record's own epoch, where it is a signature the report could carry: one filed
        /// under a later epoch's set earns its seat nothing, though the old rule credited it.
        /// </summary>
        [Fact]
        public async Task AnEndorsementUnderAnotherEpoch_EarnsNoCredit() =>
            await WithEvidenceRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var report = ReportOf(Deposited(vault.Script));
                var epoch = report.SignerEpoch;
                await Mine(Stalled(report, _seats.Take(3)));
                await Apply(Tip + 1, Heartbeat(_seats[3], epoch, report.Hash()));          // under the report's epoch
                await AdvanceTo(H1 + BtcAttestRules.EpochBlocks);
                Assert.True(Epoch > epoch);
                await Apply(Tip + 1, Heartbeat(_seats[4], Epoch, report.Hash()));          // under the next epoch's set
                Assert.Contains(_seats[4].Address, BtcAttestStore.SignerSet(Epoch)!.Endorsements!.Keys);

                var tookPart = BtcReportOutage.At(Tip + Globals.AttestationOutageBlocks)!.TookPart;
                Assert.Contains(_seats[3].Address, tookPart);
                Assert.DoesNotContain(_seats[4].Address, tookPart);
            });

        /// <summary>
        /// The mempool holds one stalled report of a block: a variant that brings no more signers with no credit yet is refused
        /// before it is verified (broken signatures get the mempool's answer), one that brings more is taken and the held one
        /// goes, and a report of another block waits beside it.
        /// </summary>
        [Fact]
        public async Task TheMempool_HoldsOneStalledReportOfABlock_ReplacedOnlyByOneBringingMoreSigners() =>
            await WithEvidenceRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = DepositedTwice(vault.Script);
                var later = Deposited(vault.Script);
                var pool = VerifiedXCore.Data.TransactionData.GetPool();

                var squat = ReportOf(at);
                squat.Events.RemoveAt(1);
                var held = Stalled(squat, _seats.Skip(5));                                   // two signers
                Assert.True((await TransactionValidatorService.VerifyTX(held)).Item1);
                pool.InsertSafe(held);

                var variant = ReportOf(at);
                variant.Events.RemoveAt(0);
                variant.Signatures = _seats.Skip(3).Take(2).Select(v => new BtcReportSignature { ValidatorAddress = v.Address, Signature = "not a signature" }).ToList();
                var (taken, why) = await TransactionValidatorService.VerifyTX(BtcAttestTxValidator.Create(Models.TransactionType.VBTC_V2_BTC_STALLED_REPORT, variant.ToCanonicalJson()));
                Assert.False(taken);
                Assert.Contains("already in the mempool", why);

                var honest = Stalled(ReportOf(at), Honest);                                  // four signers
                Assert.True((await TransactionValidatorService.VerifyTX(honest)).Item1);
                Assert.Null(BtcAttestTxValidator.FirstCopyRefusal(honest));
                pool.InsertSafe(honest);
                BtcAttestTxValidator.DropCopiesReplacedBy(honest);
                Assert.Null(pool.FindOne(x => x.Hash == held.Hash));

                var otherBlock = Stalled(ReportOf(later), Honest);                           // says the first block was empty: another covering
                Assert.Null(BtcAttestTxValidator.FirstCopyRefusal(otherBlock));
            });

        /// <summary>
        /// A held stalled report is parsed once at a tip, however many of its block arrive, and judged anew when a block has moved
        /// the state: once its signers have their credit it brings nothing, and holds out no report that brings one more.
        /// </summary>
        [Fact]
        public async Task AHeldStalledReport_IsReadOnceATip_AndBringsNothingOnceItsSignersAreCredited() =>
            await WithEvidenceRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = Deposited(vault.Script);
                var held = Stalled(ReportOf(at), _seats.Skip(5));                                         // two signers
                Assert.True(VerifiedXCore.Utilities.MempoolEvictionUtility.TryAdmitAndInsert(held, VerifiedXCore.Data.TransactionData.GetPool(), out var why), why);
                var one = Stalled(ReportOf(at), _seats.Take(1));
                var two = Stalled(ReportOf(at), _seats.Take(2));

                var before = BtcAttestTxValidator.HeldStalledReadsForTests;
                foreach (var arriving in new[] { one, two, one, two })
                    Assert.Equal("This stalled Bitcoin report is already in the mempool.", BtcAttestTxValidator.FirstCopyRefusal(arriving));
                Assert.Null(BtcAttestTxValidator.FirstCopyRefusal(Stalled(ReportOf(at), Honest)));
                Assert.Equal(1, BtcAttestTxValidator.HeldStalledReadsForTests - before);

                await Mine(BtcAttestTxValidator.Create(Models.TransactionType.VBTC_V2_BTC_STALLED_REPORT, held.Data, held.Timestamp + 1));
                Assert.Null(BtcAttestTxValidator.FirstCopyRefusal(one));
                Assert.Equal(2, BtcAttestTxValidator.HeldStalledReadsForTests - before);
            });

        private static List<Models.Transaction> BlockLane(params Models.Transaction[] pool)
        {
            foreach (var tx in pool) tx.TransactionRating = Models.TransactionRating.A;
            return BtcAttestBlockRules.KeepOnePerBlock(VerifiedXCore.Utilities.MempoolSizeUtility.SizeMempoolDown(pool.ToList()))
                .Where(t => BtcAttestTx.IsAttestationType(t.TransactionType)).ToList();
        }

        /// <summary>
        /// A block takes a waiting report or rewind ahead of any stalled report, however the stalled one is timed; between two
        /// stalled reports it takes the one bringing more signers with no credit yet; a lone stalled report is still taken.
        /// </summary>
        [Fact]
        public async Task ABlockTakesTheQuorumReportFirst_AndAmongStalledOnesTheOneBringingMoreSigners() =>
            await WithEvidenceRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = DepositedTwice(vault.Script);

                var quorum = Signed(ReportOf(at), _seats.Take(5));
                var squat = ReportOf(at);
                squat.Events.RemoveAt(1);
                squat.Signatures = _seats.Skip(5).Select(v => Sign(v, squat)).ToList();
                var backdated = BtcAttestTxValidator.Create(Models.TransactionType.VBTC_V2_BTC_STALLED_REPORT, squat.ToCanonicalJson(), quorum.Timestamp - 120);
                Assert.Equal(quorum.Hash, Assert.Single(BlockLane(backdated, quorum)).Hash);

                var honest = ReportOf(at);
                honest.Signatures = Honest.Select(v => Sign(v, honest)).ToList();
                var later = BtcAttestTxValidator.Create(Models.TransactionType.VBTC_V2_BTC_STALLED_REPORT, honest.ToCanonicalJson(), backdated.Timestamp + 60);
                Assert.Equal(later.Hash, Assert.Single(BlockLane(backdated, later)).Hash);
                Assert.Equal(backdated.Hash, Assert.Single(BlockLane(backdated)).Hash);
            });

        /// <summary>
        /// A seat suspended after a record was made adds its signature to that record: the signature is on chain since the
        /// suspension, so the seat is no longer held back, though the record itself is older than the suspension.
        /// </summary>
        [Fact]
        public async Task ASignatureAddedToAnOlderRecordAfterTheSuspension_EarnsTheSeatsReturn() =>
            await WithEvidenceRule(H1, async () =>
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var at = Deposited(vault.Script);
                var report = ReportOf(at);
                await Mine(Stalled(report, Honest));
                await AdvanceTo(First);
                var back = Withholders.First();
                Assert.Equal(SeatState.Suspended, StateOf(back));
                Assert.True(Epoch - report.SignerEpoch <= 1);                       // the report can still take signatures
                Assert.True(BtcReportOutage.HeldBack(back.Address, First, Tip));

                var again = ReportOf(at);
                again.SignerEpoch = report.SignerEpoch;
                Assert.Equal(report.Hash(), again.Hash());
                await Mine(Stalled(again, new[] { back }));                          // the same report, its signature added
                Assert.Contains(back.Address, Record(report.Hash())!.Signers);
                Assert.False(BtcReportOutage.HeldBack(back.Address, First, Tip));
            });

        /// <summary>
        /// A node waits ten minutes once on an attested state, not once for each report it plans there: a group has seven
        /// addresses paid in the Bitcoin blocks before the one reported, and after its record marks the honest one it registers a
        /// vault for one of them every eight and a half minutes, each earlier than the last, so each plan names another block.
        /// The honest nodes' own service still files the corrected report in time, and every honest seat stays.
        /// </summary>
        [Fact]
        public async Task VaultsPaidInEverEarlierBlocks_DoNotStartTheWaitForTheCorrectedReportAnew() =>
            await WithMarkedCountingOn(true, async () =>
            {
                var priorOutage = Globals.AttestationOutageBlocks;
                Globals.AttestationOutageBlocks = 1_200;
                var waits = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)typeof(BtcReportService)
                    .GetField("ShortSince", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
                void Pass(TimeSpan time) { foreach (var k in waits.Keys.ToList()) waits[k] -= time; }
                List<VerifiedXCore.Models.Transaction> Filed() => VerifiedXCore.Data.TransactionData.GetPool().Find(t => t.TransactionType == VerifiedXCore.Models.TransactionType.VBTC_V2_BTC_STALLED_REPORT).ToList();
                async Task HonestNodesStep()
                {
                    var prior = Globals.ValidatorAddress;
                    try
                    {
                        for (var round = 0; round < 2; round++)                       // the first round's signatures reach the others
                            foreach (var h in Honest)
                            {
                                Globals.ValidatorAddress = h.Address;
                                await BtcReportService.StepAsync(new View(_btc), (_, _, _, _) => Task.CompletedTask, System.Threading.CancellationToken.None);
                            }
                    }
                    finally { Globals.ValidatorAddress = prior; }
                }
                async Task HonestNodesStepAndMine()
                {
                    await HonestNodesStep();
                    if (Filed() is { Count: > 0 } filed) await Mine(filed.OrderByDescending(t => t.Data!.Length).First());
                    VerifiedXCore.Data.TransactionData.GetPool().DeleteAllSafe();
                }
                try
                {
                    BtcReportSignatures.Clear();
                    BtcReportSignatureBudget.Clear();
                    BtcReportService.SubmitWaitOverride = TimeSpan.Zero;
                    waits.Clear();
                    foreach (var v in _seats)
                        VerifiedXCore.Data.AccountData.GetAccounts().InsertSafe(new VerifiedXCore.Models.Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });

                    await Start();
                    var vault = await CreateVault(H1 + 1);
                    var earlier = Enumerable.Range(0, 7).Select(_ => NewTaprootAddress()).ToList();
                    foreach (var address in earlier) _btc.Mine(Pay(ScriptOf(address), 60_000));
                    var sameBlock = NewTaprootAddress();
                    var at = _btc.Mine(Pay(vault.Script, 50_000), Pay(ScriptOf(sameBlock), 60_000));
                    _btc.MineEmpty(BtcAttestRules.Depth);
                    await HonestNodesStep();
                    Assert.Empty(Filed());                                            // ten minutes first
                    var report = ReportOf(at);
                    var signed = Stalled(report, Honest);
                    await CreateVault(Tip + 1, sameBlock);
                    await Mine(signed);
                    _btc.MineEmpty(1);

                    var mark = Second - 301;                                         // a block too early for the marked record to count at the change point
                    await AdvanceTo(First);
                    await AdvanceTo(mark - 2);
                    waits.Clear();                                                    // the longest wait: the nodes' first step on this state
                    await HonestNodesStep();
                    Assert.Empty(Filed());
                    await CreateVault(mark - 1, earlier[^1]);
                    await HonestNodesStep();
                    await Mine(Stalled(ReportOf(at), Withholders));
                    Assert.Equal(mark, Record(report.Hash())!.IncompleteAt);
                    for (var k = earlier.Count - 2; k >= 0 && Tip + 44 < Second; k--)
                    {
                        await HonestNodesStepAndMine();
                        await AdvanceTo(Tip + 42);
                        Pass(TimeSpan.FromSeconds(43 * 12));
                        await HonestNodesStepAndMine();
                        await CreateVault(Tip + 1, earlier[k]);
                    }
                    await AdvanceTo(Second);
                    foreach (var h in Honest) Assert.Equal(SeatState.Seat, StateOf(h));
                }
                finally
                {
                    Globals.AttestationOutageBlocks = priorOutage;
                    BtcReportService.SubmitWaitOverride = null;
                    BtcReportSignatures.Clear();
                    waits.Clear();
                    VerifiedXCore.Data.TransactionData.GetPool().DeleteAllSafe();
                }
            });

        /// <summary>
        /// A signer slashed since it signed counts for nothing in a report. Its signature beside those of the four honest seats, one
        /// short of the quorum of five, does not keep the nodes from filing the stalled report: it goes out after the ten
        /// minutes, with the four signatures that count.
        /// </summary>
        [Fact]
        public async Task ASlashedSignersSignature_DoesNotHoldTheStalledReportBack() =>
            await WithMarkedCountingOn(true, async () =>
            {
                var priorBurn = Globals.SlashBurnHeight;
                var waits = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)typeof(BtcReportService)
                    .GetField("ShortSince", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
                async Task<List<VerifiedXCore.Models.Transaction>> FiledByTheHonestNodes()
                {
                    var prior = Globals.ValidatorAddress;
                    try
                    {
                        for (var round = 0; round < 2; round++)
                            foreach (var h in Honest)
                            {
                                Globals.ValidatorAddress = h.Address;
                                await BtcReportService.StepAsync(new View(_btc), (_, _, _, _) => Task.CompletedTask, System.Threading.CancellationToken.None);
                            }
                    }
                    finally { Globals.ValidatorAddress = prior; }
                    return VerifiedXCore.Data.TransactionData.GetPool().FindAll().ToList();
                }
                try
                {
                    BtcReportSignatures.Clear();
                    BtcReportSignatureBudget.Clear();
                    BtcReportService.SubmitWaitOverride = TimeSpan.Zero;
                    waits.Clear();
                    foreach (var v in _seats)
                        VerifiedXCore.Data.AccountData.GetAccounts().InsertSafe(new VerifiedXCore.Models.Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
                    await Start();
                    var vault = await CreateVault(H1 + 1);
                    var report = ReportOf(Deposited(vault.Script));
                    Assert.Empty(await FiledByTheHonestNodes());                      // ten minutes first

                    var slashed = Withholders.First();
                    var (taken, why) = BtcReportSignatures.Accept(report.Hash(), report.SignerEpoch, slashed.Address, Sign(slashed, report).Signature, Tip);
                    Assert.True(taken, why);
                    Globals.SlashBurnHeight = H1;
                    ValidatorBond.MarkSlashed(slashed.Address, Tip, null);
                    Assert.Single(ValidatorBond.SlashedAmong(_seats.Select(s => s.Address), Tip + 1));
                    foreach (var k in waits.Keys.ToList()) waits[k] -= TimeSpan.FromMinutes(11);

                    var filed = await FiledByTheHonestNodes();
                    Assert.NotEmpty(filed);
                    Assert.All(filed, t => Assert.Equal(VerifiedXCore.Models.TransactionType.VBTC_V2_BTC_STALLED_REPORT, t.TransactionType));
                    await Mine(filed.OrderByDescending(t => t.Data!.Length).First());   // each node files what it holds; here they share one pool
                    Assert.Equal(Addresses(Honest), Record(report.Hash())!.Signers.OrderBy(a => a, StringComparer.Ordinal));
                }
                finally
                {
                    Globals.SlashBurnHeight = priorBurn;
                    BtcReportService.SubmitWaitOverride = null;
                    BtcReportSignatures.Clear();
                    waits.Clear();
                    VerifiedXCore.Data.TransactionData.GetPool().DeleteAllSafe();
                }
            });
    }
}
