using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using BtcBlock = NBitcoin.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// #655: a report signer's seat was kept by heartbeats alone, and nothing on chain showed who signed. A third of seats
    /// that never sign stalled Bitcoin attestation, and honest validators whose Bitcoin view had stopped used up the
    /// margin unseen. From SignerEndorsementHeight a signer endorses, in its heartbeat, the report it signed last; the
    /// endorsement is a report signature on chain, so withholding it does not keep a report from being mined; and a member
    /// that did not take part in an epoch sits out later ones until it endorses a mined or majority-endorsed report.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcAttest26_SignerAttendanceTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly long _priorHeight = Globals.SignerEndorsementHeight;
        private readonly string _priorValidator = Globals.ValidatorAddress;

        public BtcAttest26_SignerAttendanceTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.SignerEndorsementHeight = H1;
            BtcReportSignatures.Clear();
            BtcReportSignatureBudget.Clear();
            // Each validator's key is in its own wallet; here they share one process, so one wallet holds them all.
            foreach (var v in Signers.Append(Unfunded))
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
        }

        public override void Dispose()
        {
            Globals.SignerEndorsementHeight = _priorHeight;
            Globals.ValidatorAddress = _priorValidator;
            BtcReportService.SubmitWaitOverride = null;
            BtcReportService.ForgetEndorsementForTests();
            BtcReportSignatures.Clear();
            BtcReportSignatureBudget.Clear();
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;

        private sealed class View : VerifiedXCore.Bitcoin.Attestation.Net.IBtcChainView
        {
            private readonly Btc _chain;
            public View(Btc chain) { _chain = chain; }
            public long TipHeight => _chain.Tip;
            public BtcHeader? HeaderAt(long height) => height >= Checkpoint - 11 && height <= TipHeight ? _chain.Header(height) : null;
            public BtcBlock? BlockAt(long height) => height >= Checkpoint - 11 && height <= TipHeight ? _chain.Block(height) : null;
        }

        /// <summary>One validator's round of the report service, as its node runs it (the signature exchange is this process's store).</summary>
        private static Task StepAs(V validator, View view)
        {
            Globals.ValidatorAddress = validator.Address;
            return BtcReportService.StepAsync(view, (_, _, _, _) => Task.CompletedTask, CancellationToken.None);
        }
        private static long Epoch => BtcAttestRules.EpochOf(Tip + 1);
        private static long EpochStart(long epoch) => H1 + epoch * BtcAttestRules.EpochBlocks;

        /// <summary>A deposit to the vault, buried, reported under the current epoch's set by <paramref name="signers"/>, and applied. Returns the report's hash.</summary>
        private async Task<string> MinedReport(NBitcoin.Script vault, IEnumerable<V> signers)
        {
            var at = _btc.Mine(Pay(vault, 50_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var report = Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(at), at, _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, at + BtcAttestRules.Depth), Epoch));
            var tx = Signed(report, signers);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
            return report.Hash();
        }

        /// <summary>A heartbeat of <paramref name="from"/> endorsing <paramref name="reportHash"/> under <paramref name="epoch"/>, signed by <paramref name="signer"/>.</summary>
        private static VfxTx Heartbeat(V from, long epoch, string reportHash, V? signer = null)
        {
            var by = signer ?? from;
            var data = Newtonsoft.Json.Linq.JObject.FromObject(new { ValidatorAddress = from.Address, IPAddress = "10.0.0.1", FrostPublicKey = from.Pub, IsS3C = false });
            data[BtcSignerAttendance.HeartbeatField] = Newtonsoft.Json.Linq.JObject.FromObject(new BtcSignerAttendance.Endorsement
            {
                Epoch = epoch, ReportHash = reportHash, Signature = SignatureService.CreateSignature(BtcReport.SigningMessage(reportHash), by.Key, by.Pub),
            });
            return new VfxTx
            {
                TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, FromAddress = from.Address, ToAddress = from.Address,
                Hash = $"hb-{Guid.NewGuid():N}", Data = data.ToString(Formatting.None),
            };
        }

        /// <summary>
        /// From SeatRolesHeight nobody sits out: the report signers are all of P, so a report needs two thirds of P itself. A
        /// bench of up to a third, taken before the two thirds, would let 4/9 of P pass one.
        /// </summary>
        [Fact]
        public async Task FromSeatRolesHeight_NoSeatSitsOut_AndAReportNeedsTwoThirdsOfP()
        {
            var prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks);
            try
            {
                Globals.SeatPopulationHeight = H1;
                Globals.SeatChangePointBlocks = 100_000;                                       // one set for every height here
                Globals.SeatRolesHeight = EpochStart(2);
                await Start();
                VerifiedXCore.Data.DbContext.DB_BtcAttest.GetCollection<VerifiedXCore.Services.SeatSetRow>(VerifiedXCore.Services.ValidatorSeats.SetsCollection)
                    .Upsert(new VerifiedXCore.Services.SeatSetRow { ChangePointHeight = H1, Members = Signers.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 4 });
                var vault = await CreateVault(H1 + 1);
                var silent = Signers[3];
                await MinedReport(vault.Script, Signers.Take(3));                              // the fourth never signs

                await AdvanceTo(EpochStart(2));
                var row2 = BtcAttestStore.SignerSet(2)!;
                Assert.Contains(silent.Address, row2.Addresses);                               // not benched: still a signer
                Assert.Null(row2.Benched);
                Assert.Equal(4, row2.Addresses.Count);
                Assert.Equal(3, BtcAttestRules.RequiredSignatures(row2.Addresses.Count));     // two thirds of P
            }
            finally
            {
                (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks) = prior;
            }
        }

        [Fact]
        public async Task AMemberThatNeverSigns_SitsOut_AndTakesPartAgainByEndorsingAMinedReport()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var silent = Signers[3];

            // Epoch 0: reports are mined with the other three's signatures; the fourth never signs.
            var first = await MinedReport(vault.Script, Signers.Take(3));
            var row0 = BtcAttestStore.SignerSet(0)!;
            Assert.Contains(first, row0.MinedReports!);
            Assert.DoesNotContain(silent.Address, row0.SignedMined!);

            await AdvanceTo(EpochStart(1));
            Assert.Contains(silent.Address, BtcAttestStore.SignerSet(1)!.Addresses);         // epoch 0 is judged two epochs on
            await AdvanceTo(EpochStart(2));
            var row2 = BtcAttestStore.SignerSet(2)!;
            Assert.DoesNotContain(silent.Address, row2.Addresses);
            Assert.Equal(new[] { silent.Address }, row2.Benched);
            Assert.Equal(3, row2.Addresses.Count);

            // Benched, it endorses a report mined under epoch 2 in its heartbeat: it took part.
            var second = await MinedReport(vault.Script, Signers.Take(3));
            await Apply(Tip + 1, Heartbeat(silent, 2, second));
            Assert.Contains(second, BtcAttestStore.SignerSet(2)!.Endorsements![silent.Address].Select(e => e.ReportHash));

            await AdvanceTo(EpochStart(3));
            Assert.DoesNotContain(silent.Address, BtcAttestStore.SignerSet(3)!.Addresses);   // epoch 1 told nothing: it stays out
            await AdvanceTo(EpochStart(4));
            Assert.Contains(silent.Address, BtcAttestStore.SignerSet(4)!.Addresses);         // epoch 2 is judged: it is back
            Assert.Empty(BtcAttestStore.SignerSet(4)!.Benched!);
        }

        /// <summary>
        /// A signer that keeps its signature from the other signers but endorses in its heartbeat has published it: the
        /// report is assembled with it from the chain and mined.
        /// </summary>
        [Fact]
        public async Task AnEndorsementOnChain_IsASignatureTheReportCanBeAssembledWith()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = _btc.Mine(Pay(vault.Script, 50_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var report = Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(at), at, _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, at + BtcAttestRules.Depth), Epoch));
            var hash = report.Hash();
            BtcReportSignatures.NotePlanned(hash);
            foreach (var v in Signers.Take(2))
                Assert.True(BtcReportSignatures.Accept(hash, report.SignerEpoch, v.Address, Sign(v, report).Signature, Tip).Ok);
            Assert.Null(BtcReportService.Assemble(report, hash));                              // two of four: not enough

            await Apply(Tip + 1, Heartbeat(Signers[2], report.SignerEpoch, hash));            // the third only endorses on chain
            var tx = BtcReportService.Assemble(report, hash);
            Assert.NotNull(tx);
            var (ok, why) = await Verify(tx!, Tip + 1);
            Assert.True(ok, why);
        }

        /// <summary>
        /// The same through the node's own round: two members sign and send, the third only endorses on chain; the next round
        /// of any of them counts the endorsement and submits the report.
        /// </summary>
        [Fact]
        public async Task AnEndorsementOnChain_LetsTheNodesRoundSubmitTheReport()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = _btc.Mine(Pay(vault.Script, 50_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var view = new View(_btc);
            BtcReportService.SubmitWaitOverride = TimeSpan.Zero;
            await StepAs(Signers[0], view);
            await StepAs(Signers[1], view);
            Assert.Empty(TransactionData.GetPool().Find(x => x.TransactionType == TransactionType.VBTC_V2_BTC_REPORT));

            var report = Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(at), at, _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, at + BtcAttestRules.Depth), Epoch));
            await Apply(Tip + 1, Heartbeat(Signers[2], report.SignerEpoch, report.Hash()));
            await StepAs(Signers[0], view);
            var tx = Assert.Single(TransactionData.GetPool().Find(x => x.TransactionType == TransactionType.VBTC_V2_BTC_REPORT));
            Assert.True(BtcReport.TryParse(tx.Data, out var carried, out _));
            Assert.Contains(Signers[2].Address, carried!.Signatures!.Select(s => s.ValidatorAddress));
        }

        /// <summary>
        /// After the chain moves back, the endorsement this node keeps for its heartbeat may be of an epoch the chain no longer
        /// reaches: the next report it signs replaces it.
        /// </summary>
        [Fact]
        public async Task TheNextReportSigned_ReplacesAnEndorsementOfAnEpochTheChainNoLongerReaches()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            _btc.Mine(Pay(vault.Script, 50_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            typeof(BtcReportService).GetProperty(nameof(BtcReportService.LatestEndorsement))!
                .SetValue(null, new BtcSignerAttendance.Endorsement { Epoch = Epoch + 3, ReportHash = new string('f', 64), Signature = "x.y" });
            BtcReportService.SubmitWaitOverride = TimeSpan.FromHours(1);
            await StepAs(Signers[1], new View(_btc));
            Assert.Equal(Epoch, BtcReportService.LatestEndorsement!.Epoch);
            Assert.NotEqual(new string('f', 64), BtcReportService.LatestEndorsement.ReportHash);
        }

        /// <summary>Nobody can endorse for another: an endorsement not signed by its heartbeat's sender, or from outside the set, is not recorded.</summary>
        [Fact]
        public async Task AnEndorsementIsTakenOnlyFromItsSigner_AndOnlyFromTheSetOrTheBenched()
        {
            await Start();
            var hash = new string('a', 64);
            await Apply(Tip + 1, Heartbeat(Signers[0], 0, hash, signer: Signers[1]));          // signed by another
            await Apply(Tip + 1, Heartbeat(Unfunded, 0, hash));                                // not a signer
            await Apply(Tip + 1, Heartbeat(Signers[0], 5, hash));                              // not this epoch or the one before
            Assert.Null(BtcAttestStore.SignerSet(0)!.Endorsements);

            await Apply(Tip + 1, Heartbeat(Signers[0], 0, hash));
            Assert.Equal(hash, Assert.Single(BtcAttestStore.SignerSet(0)!.Endorsements![Signers[0].Address]).ReportHash);
        }

        /// <summary>
        /// Without anything to judge by (no mined report, no hash most of the set endorsed) nobody is benched; and the bench
        /// never takes more than a third of the eligible, nor leaves fewer than the minimum of signers.
        /// </summary>
        [Fact]
        public async Task AnEpochWithNothingToJudgeBy_BenchesNobody_AndTheBenchIsBounded()
        {
            await Start();
            await Apply(Tip + 1, Heartbeat(Signers[0], 0, new string('b', 64)));               // one endorsement, no majority
            await AdvanceTo(EpochStart(2));
            Assert.Equal(4, BtcAttestStore.SignerSet(2)!.Addresses.Count);
            Assert.Empty(BtcAttestStore.SignerSet(2)!.Benched!);

            // A judged epoch in which nobody took part: at most a third of six eligible (two), and with four eligible one.
            var eligible = Enumerable.Range(0, 6).Select(i => $"x{i}").ToList();
            BtcAttestStore.SaveSignerSet(new AttestationSignerSetRow { Epoch = 90, AtVfxHeight = H1, Addresses = eligible, MinedReports = new List<string> { new string('c', 64) } });
            Assert.Equal(2, BtcSignerAttendance.Bench(92, eligible).Count);
            Assert.Single(BtcSignerAttendance.Bench(92, eligible.Take(4).ToList()));
            Assert.Empty(BtcSignerAttendance.Bench(92, eligible.Take(3).ToList()));
        }
        /// <summary>
        /// From SeatRolesHeight endorsements decide nobody's place either: three of four seats endorse, in their heartbeats, a
        /// report hash the fourth never endorsed, a majority-endorsed hash the fourth did not take part in. Below the seats that
        /// benched it; with the seats it stays a signer, and a report still needs two thirds of P.
        /// </summary>
        [Fact]
        public async Task FromSeatRolesHeight_AMajoritysEndorsementsBenchNobody()
        {
            var prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks);
            try
            {
                Globals.SeatPopulationHeight = H1;
                Globals.SeatChangePointBlocks = 100_000;
                Globals.SeatRolesHeight = EpochStart(2);
                await Start();
                VerifiedXCore.Data.DbContext.DB_BtcAttest.GetCollection<VerifiedXCore.Services.SeatSetRow>(VerifiedXCore.Services.ValidatorSeats.SetsCollection)
                    .Upsert(new VerifiedXCore.Services.SeatSetRow { ChangePointHeight = H1, Members = Signers.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 4 });
                var vault = await CreateVault(H1 + 1);
                var outvoted = Signers[3];
                var majorityHash = await MinedReport(vault.Script, Signers.Take(3));
                foreach (var v in Signers.Take(3)) await Apply(Tip + 1, Heartbeat(v, 0, majorityHash));

                await AdvanceTo(EpochStart(2));
                var row2 = BtcAttestStore.SignerSet(2)!;
                Assert.Contains(outvoted.Address, row2.Addresses);
                Assert.Null(row2.Benched);
                Assert.Equal(3, BtcAttestRules.RequiredSignatures(row2.Addresses.Count));
            }
            finally
            {
                (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks) = prior;
            }
        }

    }
}
