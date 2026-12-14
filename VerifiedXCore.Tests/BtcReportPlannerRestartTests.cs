using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Attestation.Net;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using BtcBlock = NBitcoin.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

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
            /// <summary>Blocks this node has not managed to fetch.</summary>
            public readonly HashSet<long> Withheld = new();
            public View(Btc chain) { _chain = chain; }
            public long TipHeight => _chain.Tip;
            public BtcHeader? HeaderAt(long height) => height >= Checkpoint - 11 && height <= TipHeight ? _chain.Header(height) : null;
            public BtcBlock? BlockAt(long height)
            {
                Read.Add(height);
                return height >= Checkpoint - 11 && height <= TipHeight && !Withheld.Contains(height) ? _chain.Block(height) : null;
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
            Assert.True(depositsAt < Meta.EventsThroughHeight - 288); // further back than a pruned peer serves
            Assert.Contains(firstRun.Plan(view, Tip).Reports, r => r.Kind == BtcPlannedReport.Backfill);

            // A process with no saved position (the first on a build that keeps one, a new data folder) finds it too: the
            // vault's key's window is read from chain state and swept.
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
            Assert.True(depositsAt < Meta.EventsThroughHeight - 288); // further back than a pruned peer serves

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
            File.WriteAllText(BtcReportService.SweepPositionFile(), $"3 {Meta.EventsThroughHeight + 1} {Tip + 1000} {Tip + 1000} {Tip + 1000} - -");

            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(NewProcess(), view));
            Assert.Equal(33_000, BtcAttestStore.Total(b.Uid).HeldSats);
        }

        [Theory]
        [InlineData("")]
        [InlineData("not a position")]
        [InlineData("1 -5 0 0 0 -")]
        [InlineData("2 99999999 0 0 0 -")]
        [InlineData("1 99999999999999999999999 0 0 0 -")]
        [InlineData("3 0 0 0 0 -")]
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
            Assert.StartsWith($"3 {Meta.EventsThroughHeight + 1} ", File.ReadAllText(file));
            Assert.EndsWith(" -", File.ReadAllText(file)); // nothing set aside
        }

        /// <summary>
        /// Two vaults, B and C, are created after payments to their addresses were reported in two blocks: each is owed
        /// a backfill. Returns them.
        /// </summary>
        private async Task<((string Uid, string Address, Script Script) B, (string Uid, string Address, Script Script) C)> TwoVaultsOwedBackfills(BtcReportPlanner planner, View view)
        {
            var a = await CreateVault(Tip + 1);
            var (bAddress, cAddress) = (NewTaprootAddress(), NewTaprootAddress());
            _btc.Mine(Pay(a.Script, 1_000), Pay(ScriptOf(bAddress), 11_000), Pay(ScriptOf(bAddress), 22_000));
            var cAt = _btc.Mine(Pay(a.Script, 1_000), Pay(ScriptOf(cAddress), 33_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            await Drive(planner, view);
            var b = await CreateVault(Tip + 1, bAddress);
            var c = await CreateVault(Tip + 1, cAddress);
            Assert.True(cAt <= Meta.EventsThroughHeight);
            return (b, c);
        }

        private BtcReport? Offered(BtcReportPlanner planner, View view) =>
            planner.Plan(view, Tip).Reports.FirstOrDefault(r => r.Kind == BtcPlannedReport.Backfill)?.Report;

        /// <summary>The chain moves to the first block of the next turn of owed backfills.</summary>
        private Task NextTurn() => AdvanceTo((Tip / BtcReportPlanner.TurnBlocks + 1) * BtcReportPlanner.TurnBlocks);

        [Fact]
        public async Task OwedBackfills_AreOfferedInTurnsOfVfxBlocks_SoOneThatGathersTooFewSignaturesHoldsUpNoOther()
        {
            await Start();
            var view = new View(_btc);
            var now = DateTime.UtcNow;
            var planner = NewProcess();
            planner.Now = () => now;
            var (b, c) = await TwoVaultsOwedBackfills(planner, view);

            // One of the two is offered for the whole turn, however long the turn takes by this node's clock.
            var first = Offered(planner, view)!.Scope;
            Assert.Contains(first, new[] { b.Uid, c.Uid });
            now += TimeSpan.FromHours(1);
            Assert.Equal(first, Offered(planner, view)!.Scope);

            // It is never mined (too few signers offer it): in a later turn of VFX blocks the other one is offered, and mined.
            var other = first == b.Uid ? c : b;
            BtcReport? forOther = null;
            for (var turn = 0; turn < 30 && forOther == null; turn++)
            {
                await NextTurn();
                var offered = Offered(planner, view)!;
                if (offered.Scope == other.Uid) forOther = offered;
            }
            Assert.NotNull(forOther);
            await Apply(Tip + 1, Signed(forOther!));
            Assert.Equal(33_000, BtcAttestStore.Total(other.Uid).HeldSats);

            // The first is offered again; a restart keeps it set aside.
            Assert.Equal(first, Offered(planner, view)!.Scope);
            var restarted = NewProcess();
            restarted.Now = () => now;
            var forFirst = Offered(restarted, view)!;
            Assert.Equal(first, forFirst.Scope);
            await Apply(Tip + 1, Signed(forFirst));
            Assert.Equal(33_000, BtcAttestStore.Total(first).HeldSats);
            Assert.Null(Offered(restarted, view));
        }

        [Fact]
        public async Task TwoSignersWithDifferentClocks_OfferTheSameBackfill_AtTheSameVfxHeight()
        {
            await Start();
            var view = new View(_btc);
            var (b, c) = await TwoVaultsOwedBackfills(new BtcReportPlanner(), view);

            // Signer 1 found the owed blocks a while ago by its clock; signer 2 starts now. Neither knows when the other did.
            var now = DateTime.UtcNow;
            var signer1 = new BtcReportPlanner { Now = () => now };
            var signer2 = new BtcReportPlanner { Now = () => now + BtcReportPlanner.StepOverAfter + TimeSpan.FromSeconds(1) };
            Offered(signer1, view);
            signer1.Now = () => now + BtcReportPlanner.StepOverAfter + TimeSpan.FromSeconds(1);

            var seen = new HashSet<string>();
            for (var turn = 0; turn < 12; turn++)
            {
                var one = Offered(signer1, view)!.Scope;
                Assert.Equal(one, Offered(signer2, view)!.Scope);
                seen.Add(one);
                await NextTurn();
            }
            // And the turns give each its share: neither waits behind the other for good.
            Assert.Equal(new[] { b.Uid, c.Uid }.OrderBy(u => u), seen.OrderBy(u => u));
        }

        /// <summary>
        /// The VFX chain moves on further than a run of the validator could cover by how recently a key was made, and
        /// quiet days move the events-through height far above the vault's watched blocks.
        /// </summary>
        private async Task LongAfter(BtcReportPlanner planner, View view)
        {
            await MineOnlyTheQuietReports(planner, view, days: 3);
            await AdvanceTo(Tip + 31_000);
        }

        [Fact]
        public async Task ABackfillOwedToAnOldKey_IsOfferedByASignerStartingWithNoSavedPosition()
        {
            await Start();
            var view = new View(_btc);
            var (b, depositsAt) = await AVaultOwedABackfill(new BtcReportPlanner(), view);
            // Past the last block a report signed before B could be mined in: the attested tip then ends B's key's window.
            await AdvanceTo(Tip + 3 * BtcAttestRules.EpochBlocks);
            var keyWindowEnds = Meta.TipHeight;
            await LongAfter(new BtcReportPlanner(), view);
            Assert.True(depositsAt < Meta.EventsThroughHeight - 288);

            // A new data folder: no saved position. The key's window is read from chain state and swept, and only the
            // windows are: none of the blocks between the key's window and the first look.
            view.Read.Clear();
            var process = NewProcess();
            Assert.Equal(b.Uid, Offered(process, view)?.Scope);
            Assert.DoesNotContain(view.Read, h => h > keyWindowEnds && h < Meta.EventsThroughHeight - BtcReportPlanner.SweepBack);

            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(process, view));
            Assert.Equal(33_000, BtcAttestStore.Total(b.Uid).HeldSats);
        }

        [Fact]
        public async Task ABackfillOwedToAnOldKey_IsOfferedAfterTheStateWentBack()
        {
            await Start();
            var view = new View(_btc);
            var (b, depositsAt) = await AVaultOwedABackfill(new BtcReportPlanner(), view);
            await LongAfter(new BtcReportPlanner(), view);

            // The saved position was reached against a state further on than this one (rebuilt from an earlier point since).
            File.WriteAllText(BtcReportService.SweepPositionFile(), $"3 {Meta.EventsThroughHeight + 1} {Tip + 1000} {Tip + 1000} {Tip + 1000} - -");

            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(NewProcess(), view));
            Assert.Equal(33_000, BtcAttestStore.Total(b.Uid).HeldSats);
        }

        /// <summary>
        /// Vault B is recorded after a payment to its address was reported. The payment is spent after B is recorded and
        /// after any report signed before B could still be mined, while B's backfill is still owed: the forward reports
        /// see no coin to spend, so the spend sits above B's key's window. Returns B and the spend's block.
        /// </summary>
        private async Task<((string Uid, string Address, Script Script) B, long SpentAt)> ADepositSpentAboveItsKeysWindow(View view)
        {
            var a = await CreateVault(Tip + 1);
            var bAddress = NewTaprootAddress();
            var deposit = Pay(ScriptOf(bAddress), 11_000);
            _btc.Mine(Pay(a.Script, 1_000), deposit);
            _btc.MineEmpty(BtcAttestRules.Depth);
            await Drive(new BtcReportPlanner(), view);
            var b = await CreateVault(Tip + 1, bAddress, keyHolders: Signers);
            await AdvanceTo(Tip + 3 * BtcAttestRules.EpochBlocks);

            var spentAt = _btc.Mine(Pay(new[] { new OutPoint(deposit, 0) }, (Elsewhere(), 10_000)));
            await MineOnlyTheQuietReports(new BtcReportPlanner(), view, days: 1);
            Assert.True(spentAt <= Meta.EventsThroughHeight);
            return (b, spentAt);
        }

        private async Task CreditTheDeposit((string Uid, string Address, Script Script) b, long spentAt, View view)
        {
            var forDeposit = Offered(new BtcReportPlanner(), view)!;
            Assert.Equal(b.Uid, forDeposit.Scope);
            Assert.True(forDeposit.BlockHeight < spentAt);
            await Apply(Tip + 1, Signed(forDeposit));
            Assert.Equal(11_000, BtcAttestStore.Total(b.Uid).HeldSats);
        }

        [Fact]
        public async Task ASpendOfABackfilledCoin_AboveItsKeysWindow_IsRecordedByASignerStartingWithNoSavedPosition()
        {
            await Start();
            var view = new View(_btc);
            var (b, spentAt) = await ADepositSpentAboveItsKeysWindow(view);
            // The deposit is credited, and the spend's backfill is never mined.
            await CreditTheDeposit(b, spentAt, view);
            await LongAfter(new BtcReportPlanner(), view);
            Assert.True(spentAt < Meta.EventsThroughHeight - 288);

            // A signer with no saved position reads the coin's window from chain state and records the spend.
            var forSpend = Offered(new BtcReportPlanner(), view);
            Assert.Equal(spentAt, forSpend?.BlockHeight);
            await Apply(Tip + 1, Signed(forSpend!));
            Assert.Equal(0, BtcAttestStore.Total(b.Uid).HeldSats);
        }

        [Fact]
        public async Task ACoinCreditedWhileASignersSweepIsStillBelowIt_IsLookedForFromItsBlock()
        {
            await Start();
            var view = new View(_btc);
            var (b, spentAt) = await ADepositSpentAboveItsKeysWindow(view);
            await LongAfter(new BtcReportPlanner(), view);

            // A signer starts with no saved position; its sweep waits on an old block it has not fetched yet.
            var signer = new BtcReportPlanner();
            view.Withheld.Add(Checkpoint + 1);
            Assert.Null(Offered(signer, view));

            // Meanwhile the others credit the deposit. When the signer's sweep goes on, it finds the spend after it.
            await CreditTheDeposit(b, spentAt, new View(_btc));
            Assert.Null(Offered(signer, view));
            view.Withheld.Clear();
            var forSpend = Offered(signer, view);
            Assert.Equal(spentAt, forSpend?.BlockHeight);
            await Apply(Tip + 1, Signed(forSpend!));
            Assert.Equal(0, BtcAttestStore.Total(b.Uid).HeldSats);
        }

        /// <summary>A withdrawal request by the vaults' owner, to an address outside them.</summary>
        private VfxTx WithdrawalRequest(string vault, decimal amount)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", Amount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        [Fact]
        public async Task ACoinCreditedAndHeldForAWithdrawal_BeforeASignersSweepReachesIt_IsLookedForFromItsBlock()
        {
            await Start();
            var view = new View(_btc);
            var (b, spentAt) = await ADepositSpentAboveItsKeysWindow(view);
            // Quiet days only (the vault's key holders stay validators, so the vault can still pay out).
            await MineOnlyTheQuietReports(new BtcReportPlanner(), view, days: 3);
            Assert.True(spentAt < Meta.EventsThroughHeight - BtcReportPlanner.SweepBack);

            var signer = new BtcReportPlanner();
            view.Withheld.Add(Checkpoint + 1);
            Assert.Null(Offered(signer, view));

            // The others credit the deposit, and a withdrawal holds the coin before this signer plans again.
            await CreditTheDeposit(b, spentAt, new View(_btc));
            var request = WithdrawalRequest(b.Uid, 0.00005M);
            var (ok, why) = await Verify(request, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, request);
            Assert.Equal(VaultCoinStatus.Pinned, BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().Single(x => x.SmartContractUID == b.Uid).Status);

            Assert.Null(Offered(signer, view));
            view.Withheld.Clear();
            var forSpend = Offered(signer, view);
            Assert.Equal(spentAt, forSpend?.BlockHeight);
            await Apply(Tip + 1, Signed(forSpend!));
            Assert.Equal(VaultCoinStatus.Spent, BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().Single(x => x.SmartContractUID == b.Uid).Status);
        }

        [Fact]
        public async Task ATurnsBlockThisSignerCannotFetch_IsPassedOver_AndTheNextOwedIsOffered()
        {
            await Start();
            var view = new View(_btc);
            var (b, c) = await TwoVaultsOwedBackfills(new BtcReportPlanner(), view);
            var signer = new BtcReportPlanner();
            var first = Offered(signer, view)!;

            // The turn's block is no longer held here: this signer offers the next owed one rather than nothing, and a
            // signer holding it still offers it.
            view.Withheld.Add(first.BlockHeight);
            var next = Offered(signer, view);
            Assert.NotNull(next);
            Assert.NotEqual(first.Scope, next!.Scope);
            Assert.Contains(next.Scope, new[] { b.Uid, c.Uid });
            Assert.Equal(first.Scope, Offered(new BtcReportPlanner(), new View(_btc))!.Scope);
        }

        [Fact]
        public async Task AReportSignedBeforeAKeyWasRecordedAndMinedAfter_LeavesABackfillThatASignerWithNoSavedPositionOffers()
        {
            await Start();
            var view = new View(_btc);
            // A payment to K's address is mined before K exists, and a quiet report over its block is signed then.
            var kAddress = NewTaprootAddress();
            var depositAt = _btc.Mine(Pay(ScriptOf(kAddress), 44_000));
            _btc.MineEmpty(BtcAttestRules.QuietBlocks + BtcAttestRules.Depth);
            var quiet = new BtcReportPlanner().Plan(view, Tip).Reports.First(r => r.Kind == BtcPlannedReport.Quiet).Report;

            // K is recorded; the quiet report is mined after it, so K's payment was reported without K being watched.
            var k = await CreateVault(Tip + 1, kAddress);
            Assert.True(depositAt > Meta.TipHeight);
            await Apply(Tip + 1, Signed(quiet));
            Assert.True(depositAt <= Meta.EventsThroughHeight);
            await LongAfter(new BtcReportPlanner(), view);

            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(new BtcReportPlanner(), view));
            Assert.Equal(44_000, BtcAttestStore.Total(k.Uid).HeldSats);
        }

        [Fact]
        public async Task ARecentBackfill_IsOfferedWhileOlderBlocksAreStillBeingFetched()
        {
            await Start();
            var view = new View(_btc);
            // An old vault, watched from the first block after the checkpoint; days later, a new one owed a backfill.
            await CreateVault(Tip + 1);
            await MineOnlyTheQuietReports(new BtcReportPlanner(), view, days: 3);
            var (b, depositsAt) = await AVaultOwedABackfill(new BtcReportPlanner(), view);
            Assert.True(depositsAt >= Meta.EventsThroughHeight - BtcReportPlanner.SweepBack);
            Assert.True(Checkpoint + 1 < Meta.EventsThroughHeight - BtcReportPlanner.SweepBack);

            // A signer with no saved position has not fetched the old vault's first watched block yet.
            view.Withheld.Add(Checkpoint + 1);
            var signer = new BtcReportPlanner();
            Assert.Equal(b.Uid, Offered(signer, view)?.Scope);
        }

        [Fact]
        public async Task WithAUsableSavedPosition_TheBlocksBelowItAreNotReadAgain()
        {
            await Start();
            var view = new View(_btc);
            var firstRun = NewProcess();
            var (b, _) = await AVaultOwedABackfill(firstRun, view);
            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(firstRun, view));
            Assert.Equal(33_000, BtcAttestStore.Total(b.Uid).HeldSats);

            Assert.StartsWith("3 ", File.ReadAllText(BtcReportService.SweepPositionFile()));

            view.Read.Clear();
            Assert.Empty(NewProcess().Plan(view, Tip).Reports);
            Assert.DoesNotContain(view.Read, h => h <= Meta.EventsThroughHeight);
        }

        private static long NewestStamp(string collection) =>
            BtcAttestStore.Db.GetCollection(collection).Query().OrderByDescending("LastModifiedHeight").Limit(1).FirstOrDefault()?["LastModifiedHeight"].AsInt64 ?? 0;

        /// <summary>
        /// A position as an earlier build saved it: swept through the events-through height, against the state as it is
        /// now (so nothing in it says the state went back), in that build's format.
        /// </summary>
        private static string SavedByAnEarlierBuild(string version)
        {
            var (scripts, coins) = (NewestStamp(BtcAttestStore.Scripts), NewestStamp(BtcAttestStore.Coins));
            var anchor = Math.Max(scripts, coins);
            var line = $"{version} {Meta.EventsThroughHeight + 1} {scripts} {coins} {anchor} {VerifiedXCore.Data.BlockchainData.GetBlockByHeight(anchor)?.Hash ?? "-"}";
            return version == "1" ? line : line + " -";
        }

        [Theory]
        [InlineData("1")]
        [InlineData("2")]
        public async Task APositionSavedByAnEarlierBuild_AboveAnOwedBackfill_IsNotUsed_AndTheBackfillIsOffered(string version)
        {
            await Start();
            var view = new View(_btc);
            var (b, depositsAt) = await AVaultOwedABackfill(new BtcReportPlanner(), view);
            await LongAfter(new BtcReportPlanner(), view);
            Assert.True(depositsAt < Meta.EventsThroughHeight - BtcReportPlanner.SweepBack);

            // An earlier build's first run started its sweep a fixed distance below the events-through height and saved
            // a position above the deposits' block, though that block was never swept.
            File.WriteAllText(BtcReportService.SweepPositionFile(), SavedByAnEarlierBuild(version));

            Assert.Equal(new[] { BtcPlannedReport.Backfill }, await Drive(NewProcess(), view));
            Assert.Equal(33_000, BtcAttestStore.Total(b.Uid).HeldSats);
            Assert.StartsWith("3 ", File.ReadAllText(BtcReportService.SweepPositionFile())); // saved again in this build's format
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
