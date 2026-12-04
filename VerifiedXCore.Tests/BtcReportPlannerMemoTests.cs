using System;
using System.Collections.Generic;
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
    /// The report planner remembers which buried Bitcoin blocks it found to hold no vault event, and reads them again
    /// only when something happened that can give one of them an event: a key row was made (a new vault, a new key) or
    /// a Bitcoin report was applied (a coin recorded, a spend taken back). A coin held for a withdrawal, or let go of
    /// again, sends it back to no block. Run the way a validator runs the planner: every report it plans is signed,
    /// judged by VerifyTX and applied by StateData.UpdateTreis.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcReportPlannerMemoTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private const int QuietStretch = 100; // buried blocks with nothing for a vault: fewer than a quiet report covers
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly BtcReportPlanner _planner = new();

        public BtcReportPlannerMemoTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
        }

        /// <summary>A validator's view of Bitcoin that notes every block the planner reads.</summary>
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

        /// <summary>Plans, signs and mines until the planner offers nothing; the kinds of report mined, in order.</summary>
        private async Task<List<string>> Drive(View view)
        {
            var kinds = new List<string>();
            for (var i = 0; i < 50; i++)
            {
                var plan = _planner.Plan(view, Tip);
                if (plan.Reports.Count == 0) break;
                var tx = Signed(plan.Reports[0].Report);
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(ok, $"the planner built a {plan.Reports[0].Kind} report the chain refuses: {why}");
                await Apply(Tip + 1, tx);
                kinds.Add(plan.Reports[0].Kind);
            }
            return kinds;
        }

        private VfxTx WithdrawalRequest(string vault, decimal amount)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        /// <summary>
        /// A vault with one recorded coin, then a stretch of buried blocks with nothing for any vault, read once by the
        /// planner and found empty. Returns the vault, its coin's outpoint and the view, its reads forgotten.
        /// </summary>
        private async Task<((string Uid, string Address, Script Script) Vault, string Coin, View View)> AQuietStretchAlreadyRead(params NBitcoin.Transaction[] alsoMinedInIt)
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = Pay(vault.Script, 150_000);
            _btc.Mine(deposit);
            _btc.MineEmpty(BtcAttestRules.Depth);
            var view = new View(_btc);
            Assert.Equal(new[] { BtcPlannedReport.Forward }, await Drive(view));

            _btc.MineEmpty(QuietStretch / 2);
            if (alsoMinedInIt.Length > 0) _btc.Mine(alsoMinedInIt);
            _btc.MineEmpty(QuietStretch / 2 + BtcAttestRules.Depth);
            view.Read.Clear();
            Assert.Empty(_planner.Plan(view, Tip).Reports);
            Assert.True(view.Read.Count(h => h > Meta.EventsThroughHeight) >= QuietStretch);

            // Asked again with nothing changed, it reads none of them: this is the memo.
            view.Read.Clear();
            Assert.Empty(_planner.Plan(view, Tip).Reports);
            Assert.Empty(view.Read);
            return (vault, Outpoint(deposit, 0), view);
        }

        [Fact]
        public async Task ACoinHeldForAWithdrawal_SendsThePlannerBackToNoBlock()
        {
            var (vault, coin, view) = await AQuietStretchAlreadyRead();

            // A withdrawal request holds the vault's coin for its payment: a write to the coins, by a user's transaction.
            var request = WithdrawalRequest(vault.Uid, 0.001M);
            var (ok, why) = await Verify(request, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, request);
            Assert.Equal(VaultCoinStatus.Pinned, BtcAttestStore.Coin(coin)!.Status);
            Assert.Equal(Tip, BtcAttestStore.Coin(coin)!.LastModifiedHeight);

            Assert.Empty(_planner.Plan(view, Tip).Reports);
            Assert.Empty(view.Read);
        }

        [Fact]
        public async Task ACoinLetGoOfAgain_SendsThePlannerBackToNoBlock()
        {
            var (_, coin, view) = await AQuietStretchAlreadyRead();

            // The coin as a closed withdrawal leaves it: unspent, written in a later block, no report applied.
            await Apply(Tip + 1);
            var row = BtcAttestStore.Coin(coin)!;
            Assert.Equal(VaultCoinStatus.Unspent, row.Status);
            Assert.True(row.CreatedInHeight < Meta.EventsThroughHeight + 1);
            row.LastModifiedHeight = Tip;
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Update(row);

            Assert.Empty(_planner.Plan(view, Tip).Reports);
            Assert.Empty(view.Read);
        }

        [Fact]
        public async Task ANewVault_HasTheBlocksFoundEmptyReadAgain_AndItsDepositThereIsReported()
        {
            // A payment to an address no vault has yet, in the stretch: the block is found empty.
            var address = NewTaprootAddress();
            var (_, _, view) = await AQuietStretchAlreadyRead(Pay(ScriptOf(address), 40_000));

            var late = await CreateVault(Tip + 1, address);

            Assert.Equal(new[] { BtcPlannedReport.Forward }, await Drive(view));
            Assert.Equal(40_000, BtcAttestStore.Total(late.Uid).HeldSats);
        }

        [Fact]
        public async Task ACoinRecordedByAReport_HasTheBlocksFoundEmptyReadAgain_AndItsSpendThereIsReported()
        {
            // Vault B's first deposit is mined beside vault A's, in a block reported before B exists; its spend is
            // mined in the stretch, where the block is found empty (the coin is not recorded yet).
            await Start();
            var a = await CreateVault(H1 + 1);
            var bAddress = NewTaprootAddress();
            var early = Pay(ScriptOf(bAddress), 50_000);
            _btc.Mine(Pay(a.Script, 150_000), early);
            _btc.MineEmpty(BtcAttestRules.Depth);
            var view = new View(_btc);
            Assert.Equal(new[] { BtcPlannedReport.Forward }, await Drive(view));
            var spend = Pay(new[] { new OutPoint(early, 0) }, (Elsewhere(), 49_000));
            _btc.MineEmpty(QuietStretch / 2);
            var spentAt = _btc.Mine(spend);
            _btc.MineEmpty(QuietStretch / 2 + BtcAttestRules.Depth);
            Assert.Empty(_planner.Plan(view, Tip).Reports);
            view.Read.Clear();
            Assert.Empty(_planner.Plan(view, Tip).Reports);
            Assert.Empty(view.Read);

            // B is created: the key row sends the planner over the stretch once (nothing: the coin is not recorded),
            // and the backfill then records the coin. The block that spends it is read again and reported.
            var b = await CreateVault(Tip + 1, bAddress);
            var kinds = await Drive(view);

            Assert.Equal(new[] { BtcPlannedReport.Backfill, BtcPlannedReport.Forward }, kinds);
            Assert.Equal(spentAt, Meta.EventsThroughHeight);
            Assert.Equal(VaultCoinStatus.Spent, BtcAttestStore.Coin(Outpoint(early, 0))!.Status);
            Assert.Equal(0, BtcAttestStore.Total(b.Uid).HeldSats);
        }
    }
}
