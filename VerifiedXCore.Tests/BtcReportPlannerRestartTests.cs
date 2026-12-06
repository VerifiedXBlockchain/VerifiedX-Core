using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Attestation.Net;
using VerifiedXCore.Services;
using Xunit;
using BtcBlock = NBitcoin.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A backfill still owed to a vault survives a restart of the validator. The planner keeps its sweep's position in
    /// a file of the node's own and a new process takes it up from there, however far the events-through height has
    /// moved since the vault was created. A saved position that no longer fits the state, or does not read, is not
    /// used. Each planner here is one run of the process; every report planned is signed, judged by VerifyTX and
    /// applied by StateData.UpdateTreis.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcReportPlannerRestartTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private readonly Btc _btc = new(Checkpoint - 11);

        public BtcReportPlannerRestartTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
        }

        private sealed class View : IBtcChainView
        {
            private readonly Btc _chain;
            public readonly List<long> Read = new();
            public View(Btc chain) { _chain = chain; }
            public long TipHeight => _chain.Tip;
            public BtcHeader? HeaderAt(long height) => height >= Checkpoint - 11 && height <= TipHeight ? _chain.Header(height) : null;
            public BtcBlock? BlockAt(long height)
            {
                Read.Add(height);
                return height >= Checkpoint - 11 && height <= TipHeight ? _chain.Block(height) : null;
            }
        }

        private static AttestationMetaRow Meta => BtcAttestStore.GetMeta()!;
        private static long Tip => Globals.LastBlock.Height;

        /// <summary>A run of the validator's process: a planner as the report service makes it, with the node's position file.</summary>
        private static BtcReportPlanner NewProcess() => new(BtcReportService.SweepPositionFile);

        private async Task<List<string>> Drive(BtcReportPlanner planner, View view)
        {
            var kinds = new List<string>();
            for (var i = 0; i < 50; i++)
            {
                var plan = planner.Plan(view, Tip);
                if (plan.Reports.Count == 0) break;
                var tx = Signed(plan.Reports[0].Report);
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(ok, $"the planner built a {plan.Reports[0].Kind} report the chain refuses: {why}");
                await Apply(Tip + 1, tx);
                kinds.Add(plan.Reports[0].Kind);
            }
            return kinds;
        }

        /// <summary>
        /// Mines quiet reports only, as when the backfill a validator offers gathers too few signatures: the
        /// events-through height moves on while the backfill stays owed.
        /// </summary>
        private async Task MineOnlyTheQuietReports(BtcReportPlanner planner, View view, int days)
        {
            _btc.MineEmpty(days * BtcAttestRules.QuietBlocks + BtcAttestRules.Depth);
            for (var i = 0; i < days + 2; i++)
            {
                var quiet = planner.Plan(view, Tip).Reports.FirstOrDefault(r => r.Kind != BtcPlannedReport.Backfill);
                if (quiet == null) break;
                await Apply(Tip + 1, Signed(quiet.Report));
            }
        }

        /// <summary>
        /// Vault B is created after two payments to its address were mined in a block already reported, so only a
        /// backfill credits them. Returns B and the block they are in.
        /// </summary>
        private async Task<((string Uid, string Address, Script Script) B, long DepositsAt)> AVaultOwedABackfill(BtcReportPlanner planner, View view)
        {
            var a = await CreateVault(Tip + 1);
            var bAddress = NewTaprootAddress();
            var depositsAt = _btc.Mine(Pay(a.Script, 1_000), Pay(ScriptOf(bAddress), 11_000), Pay(ScriptOf(bAddress), 22_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            await Drive(planner, view);
            var b = await CreateVault(Tip + 1, bAddress);
            Assert.True(BtcAttestStore.ScriptRowForVault(b.Uid)!.WatchFromBitcoinHeight <= depositsAt);
            Assert.True(depositsAt <= Meta.EventsThroughHeight);
            return (b, depositsAt);
        }

        [Fact]
        public async Task ABackfillStillOwed_IsOfferedAgainAfterARestart_HoweverFarTheEventsThroughHeightHasMoved()
        {
            await Start();
            var view = new View(_btc);
            var firstRun = NewProcess();
            var (b, depositsAt) = await AVaultOwedABackfill(firstRun, view);

            // The backfill is not mined (too few signers offer it) while three quiet days are: the vault's watched
            // blocks are now further below the events-through height than a new process looks back on its own.
            await MineOnlyTheQuietReports(firstRun, view, days: 3);
            Assert.True(depositsAt < Meta.EventsThroughHeight - BtcReportPlanner.ServedBlocks);
            Assert.Contains(firstRun.Plan(view, Tip).Reports, r => r.Kind == BtcPlannedReport.Backfill);

            // A process with no saved position (the first on a build that keeps one, a new data folder) finds it too: the
            // vault's key is recent, so it is swept from its first watched block.
            Assert.Contains(new BtcReportPlanner().Plan(view, Tip).Reports, r => r.Kind == BtcPlannedReport.Backfill);

            // The validator restarts: it offers the backfill again, and the deposits are credited.
            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(NewProcess(), view));
            Assert.Equal(33_000, BtcAttestStore.Total(b.Uid).HeldSats);
        }

        [Fact]
        public async Task AVaultCreatedWhileTheValidatorWasDown_IsSweptWhenItComesBack()
        {
            await Start();
            var view = new View(_btc);
            var firstRun = NewProcess();
            var a = await CreateVault(H1 + 1);
            var bAddress = NewTaprootAddress();
            var depositsAt = _btc.Mine(Pay(a.Script, 1_000), Pay(ScriptOf(bAddress), 5_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            await Drive(firstRun, view);
            Assert.Empty(firstRun.Plan(view, Tip).Reports); // nothing owed: its sweep is done, and saved so

            // The process is down. A vault is created, owed a backfill, and three quiet days are mined by the others.
            var b = await CreateVault(Tip + 1, bAddress);
            await MineOnlyTheQuietReports(new BtcReportPlanner(), view, days: 3);
            Assert.True(depositsAt < Meta.EventsThroughHeight - BtcReportPlanner.ServedBlocks);

            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(NewProcess(), view));
            Assert.Equal(5_000, BtcAttestStore.Total(b.Uid).HeldSats);
        }

        [Fact]
        public async Task ASavedPositionAheadOfTheState_IsNotUsed_AndTheFirstRunRuleApplies()
        {
            await Start();
            var view = new View(_btc);
            var (b, _) = await AVaultOwedABackfill(new BtcReportPlanner(), view);

            // A position saved against a state further on than this one (the state was rebuilt from an earlier point
            // since): "everything through the events-through height is swept" is not true of this state.
            File.WriteAllText(BtcReportService.SweepPositionFile(), $"1 {Meta.EventsThroughHeight + 1} {Tip + 1000} {Tip + 1000} {Tip + 1000} -");

            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(NewProcess(), view));
            Assert.Equal(33_000, BtcAttestStore.Total(b.Uid).HeldSats);
        }

        [Theory]
        [InlineData("")]
        [InlineData("not a position")]
        [InlineData("1 -5 0 0 0 -")]
        [InlineData("2 99999999 0 0 0 -")]
        [InlineData("1 99999999999999999999999 0 0 0 -")]
        public async Task ASavedPositionThatDoesNotRead_IsNotUsed_AndTheFirstRunRuleApplies(string saved)
        {
            await Start();
            var view = new View(_btc);
            var (b, _) = await AVaultOwedABackfill(new BtcReportPlanner(), view);
            File.WriteAllText(BtcReportService.SweepPositionFile(), saved);

            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(NewProcess(), view));
            Assert.Equal(33_000, BtcAttestStore.Total(b.Uid).HeldSats);
        }

        [Fact]
        public async Task WhenThePositionCannotBeSaved_ThePlannerGoesOn_AndSaysSoOnce()
        {
            await Start();
            var view = new View(_btc);
            // The position's place is taken by a folder: every save fails.
            var blocked = Path.Combine(Globals.CustomPath!, "blocked-position");
            Directory.CreateDirectory(Path.Combine(blocked, "BtcReportSweep.txt"));
            var planner = new BtcReportPlanner(() => Path.Combine(blocked, "BtcReportSweep.txt"));
            var (b, _) = await AVaultOwedABackfill(planner, view);

            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(planner, view));
            Assert.Equal(33_000, BtcAttestStore.Total(b.Uid).HeldSats);
            for (var i = 0; i < 5; i++) planner.Plan(view, Tip);
            Assert.Equal(1, planner.PositionFailuresLogged); // logged, and not on every pass
            Assert.Contains("cannot be saved", planner.PositionProblem);  // and shown in the report service's status
        }

        [Fact]
        public async Task ThePositionIsKeptBesideTheNodesDatabases_AndAPlannerGivenNoFileWritesNone()
        {
            await Start();
            var view = new View(_btc);
            var file = BtcReportService.SweepPositionFile();
            Assert.StartsWith(Globals.CustomPath!, file);

            await CreateVault(H1 + 1);
            new BtcReportPlanner().Plan(view, Tip);
            Assert.False(File.Exists(file));

            NewProcess().Plan(view, Tip);
            Assert.StartsWith($"2 {Meta.EventsThroughHeight + 1} ", File.ReadAllText(file));
            Assert.EndsWith(" -", File.ReadAllText(file)); // nothing set aside
        }

        [Fact]
        public async Task ABackfillThatGathersTooFewSignatures_IsSetAside_SoLaterOnesAreOffered_AndComesBackAfter()
        {
            await Start();
            var view = new View(_btc);
            var now = DateTime.UtcNow;
            var planner = NewProcess();
            planner.Now = () => now;
            // Two vaults, B and C, are created after payments to their addresses were reported in two blocks.
            var a = await CreateVault(Tip + 1);
            var (bAddress, cAddress) = (NewTaprootAddress(), NewTaprootAddress());
            var bAt = _btc.Mine(Pay(a.Script, 1_000), Pay(ScriptOf(bAddress), 11_000), Pay(ScriptOf(bAddress), 22_000));
            var cAt = _btc.Mine(Pay(a.Script, 1_000), Pay(ScriptOf(cAddress), 33_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            await Drive(planner, view);
            var b = await CreateVault(Tip + 1, bAddress);
            var c = await CreateVault(Tip + 1, cAddress);
            Assert.True(cAt <= Meta.EventsThroughHeight);
            BtcReport? Offered(BtcReportPlanner p) => p.Plan(view, Tip).Reports.FirstOrDefault(r => r.Kind == BtcPlannedReport.Backfill)?.Report;

            // B's backfill is offered and never mined (too few signers offer it): C's waits behind it, for a while.
            Assert.Equal(b.Uid, Offered(planner)!.Scope);
            now += BtcReportPlanner.StepOverAfter - TimeSpan.FromSeconds(1);
            Assert.Equal(b.Uid, Offered(planner)!.Scope);

            // Then B's block is set aside and C's backfill is offered, and mined.
            now += TimeSpan.FromSeconds(2);
            var forC = Offered(planner)!;
            Assert.Equal(c.Uid, forC.Scope);
            await Apply(Tip + 1, Signed(forC));
            Assert.Equal(33_000, BtcAttestStore.Total(c.Uid).HeldSats);

            // Through the rest, B's is offered again; a restart keeps it set aside.
            Assert.Equal(b.Uid, Offered(planner)!.Scope);
            var restarted = NewProcess();
            restarted.Now = () => now;
            var forB = Offered(restarted)!;
            Assert.Equal(b.Uid, forB.Scope);
            await Apply(Tip + 1, Signed(forB));
            Assert.Equal(33_000, BtcAttestStore.Total(b.Uid).HeldSats);
            Assert.Null(Offered(restarted));
        }

        [Fact]
        public async Task ACoinCreditedInABlockSetAside_IsLookedForFromThatBlock_SoItsSpendBelowTheFloorIsRecorded()
        {
            await Start();
            var view = new View(_btc);
            var now = DateTime.UtcNow;
            var planner = NewProcess();
            planner.Now = () => now;
            // Vault B is created after a payment to its address and the spend of that payment were both reported.
            var a = await CreateVault(Tip + 1);
            var bAddress = NewTaprootAddress();
            var deposit = Pay(ScriptOf(bAddress), 11_000);
            _btc.Mine(Pay(a.Script, 1_000), deposit);
            var spentAt = _btc.Mine(Pay(new[] { new OutPoint(deposit, 0) }, (Elsewhere(), 10_000)));
            _btc.MineEmpty(BtcAttestRules.Depth);
            await Drive(planner, view);
            var b = await CreateVault(Tip + 1, bAddress);
            BtcReport? Offered() => planner.Plan(view, Tip).Reports.FirstOrDefault(r => r.Kind == BtcPlannedReport.Backfill)?.Report;

            // The deposit's backfill gathers too few signatures and its block is set aside: the sweep goes on past the
            // spend, which spends no coin recorded yet. Quiet days move the floor above both blocks.
            Assert.Equal(b.Uid, Offered()!.Scope);
            now += BtcReportPlanner.StepOverAfter + TimeSpan.FromSeconds(1);
            await MineOnlyTheQuietReports(planner, view, days: 3);
            Assert.True(spentAt < Meta.EventsThroughHeight - BtcReportPlanner.SweepBack);

            // The deposit is credited at last; the spend after it is then found and recorded too.
            var forDeposit = Offered()!;
            Assert.Equal(b.Uid, forDeposit.Scope);
            await Apply(Tip + 1, Signed(forDeposit));
            Assert.Equal(11_000, BtcAttestStore.Total(b.Uid).HeldSats);
            var forSpend = Offered();
            Assert.NotNull(forSpend);
            await Apply(Tip + 1, Signed(forSpend!));
            Assert.Equal(0, BtcAttestStore.Total(b.Uid).HeldSats);
            Assert.Null(Offered());
        }
    }
}
