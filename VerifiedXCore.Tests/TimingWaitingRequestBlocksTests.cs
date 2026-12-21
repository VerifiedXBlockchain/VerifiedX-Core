using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A measurement of the blocks a vault's waiting withdrawal requests make every node apply, on one vault whose coins are
    /// all held by pinned withdrawals of one coin each, so no request can be paid or take coins. Everything goes through the
    /// node's own path: the coins are credited by Bitcoin reports, the pinned withdrawals are requests pinned in blocks, and
    /// the waiting ones are requests in one block, applied with UpdateTreis: each of <see cref="BtcWithdrawals.MinRequestSats"/>,
    /// or more where its fee rate needs it, and every one accepted by block validation first.
    /// Measured, each on the same state:
    /// <list type="bullet">
    /// <item>the block that holds the waiting requests (each is tried on coins as the block's transactions are applied), and
    /// that pass alone, run again on the same state;</item>
    /// <item>an ordinary block while they wait, and a block of the 30-block retry (every waiting request is tried again);</item>
    /// <item>a Bitcoin report that touches the vault (a deposit too small to pay any request: the vault's waiting requests
    /// are tried again);</item>
    /// </list>
    /// with all requests at one fee rate or each at its own, and the same blocks without waiting requests; with vault ledgers
    /// moved to their own entries as on testnet, and one case of each size on the pre-move ledger. Reports wall times
    /// and how often the vault's pinned withdrawals were read (BtcWithdrawals.PinnedSetReads) and the withdrawal rows the store
    /// handed back (<see cref="CountedAttestStore"/>), and asserts the pinned-set reads and that every request still waits.
    ///
    /// The small cases run in the normal suite. The large ones (300 and 3,000 requests against 1,000 pinned withdrawals) are a
    /// measurement and run only when asked: set VFX_TIMING=1. Without it they return at once.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TimingWaitingRequestBlocksTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private const long CoinSats = 100_000;
        private const int PinnedFeeRate = 2;
        private const int WaitingFeeRate = 10;            // the shared rate; each its own: 10, 11, 12, ...
        private const int PinsPerBlock = 100;
        private readonly ITestOutputHelper _out;
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly Network? _priorNetwork = Globals.BTCNetwork;
        private readonly long _priorMinimum = Globals.WithdrawalMinimumHeight;
        private readonly long _priorLedger = Globals.VaultLedgerHeight;

        public TimingWaitingRequestBlocksTests(ITestOutputHelper output) : base(realMainnetRules: false)
        {
            _out = output;
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.BTCNetwork = Network.Main;
            Globals.WithdrawalMinimumHeight = 1;          // every request takes at least the minimum a vault takes
            BtcWithdrawalSigner.ForgetAttempts();
        }

        public override void Dispose()
        {
            BtcWithdrawalSigner.ForgetAttempts();
            Globals.WithdrawalMinimumHeight = _priorMinimum;
            Globals.VaultLedgerHeight = _priorLedger;
            Globals.BTCNetwork = _priorNetwork;
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;
        private static AttestationMetaRow Meta => BtcAttestStore.GetMeta()!;
        /// <summary>
        /// What a request at <paramref name="feeRate"/> takes: the least a vault takes, or more where the least fee of its
        /// Bitcoin transaction (154 vB at the rate) would leave its destination less than the 546-sat dust floor.
        /// </summary>
        private static long RequestSatsAt(int feeRate) => Math.Max(BtcWithdrawals.MinRequestSats, 154L * feeRate + 546);

        /// <summary>Bitcoin mines the transactions in one block and buries it; the validators report it. Returns the report transactions.</summary>
        private async Task<List<VfxTx>> MineAndReport(params BtcTx[] txs)
        {
            var height = _btc.Mine(txs);
            _btc.MineEmpty(BtcAttestRules.Depth);
            var headers = _btc.HeaderHexes(Meta.TipHeight + 1, height + BtcAttestRules.Depth);
            var reports = new List<VfxTx>();
            foreach (var part in BtcBlockScanner.BuildForward(_btc.Block(height), height, headers, BtcAttestRules.EpochOf(Tip + 1)))
            {
                var report = Signed(part);
                var (ok, why) = await Verify(report, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, report);
                reports.Add(report);
            }
            return reports;
        }

        private VfxTx Request(string vault, int feeRate)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = RequestSatsAt(feeRate) / 100_000_000M, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        /// <summary>The next block height that is (or is not) one of the 30-block retry.</summary>
        private static long Next(bool retry)
        {
            var h = Tip + 1;
            while ((h % BtcAttestRules.TakeRetryBlocks == 0) != retry) h++;
            return h;
        }

        /// <summary>
        /// Every transaction is accepted by block validation at <paramref name="height"/>, judged one after the other within
        /// the scopes the block validator opens for a block (BlockValidatorService: a vault's figures read once for the block,
        /// and the block's contract read work).
        /// </summary>
        private static async Task AllValid(long height, VfxTx[] txs)
        {
            using var vaultFigures = VaultFigureReads.Open();
            using var blockReadWork = VerifiedXCore.Trillium.ContractReadWork.BeginBlock();
            foreach (var tx in txs)
            {
                var (ok, why) = await Verify(tx, height);
                Assert.True(ok, why);
            }
        }

        private static async Task AllValidThenApply(long height, VfxTx[] txs)
        {
            await AllValid(height, txs);
            await Apply(height, txs);
        }

        private sealed record Measured(double Ms, long PinnedSetReads, long WithdrawalQueries, long WithdrawalRows);

        private async Task<Measured> Timed(CountedAttestStore counts, Func<Task> block)
        {
            counts.Reset();
            var reads = BtcWithdrawals.PinnedSetReads;
            var clock = Stopwatch.StartNew();
            await block();
            clock.Stop();
            return new Measured(clock.Elapsed.TotalMilliseconds, BtcWithdrawals.PinnedSetReads - reads, counts.Queries(BtcAttestStore.Withdrawals), counts.Documents(BtcAttestStore.Withdrawals));
        }

        private void Note(string what, Measured m) =>
            _out.WriteLine($"{what}: {m.Ms:N0} ms; pinned set read {m.PinnedSetReads:N0} times; withdrawal table {m.WithdrawalQueries:N0} queries / {m.WithdrawalRows:N0} rows");

        /// <param name="ledgerMoved">
        /// True: vault ledgers are kept in their own entries (from Globals.VaultLedgerHeight, here the recording height), as on
        /// testnet and the custom testnet. False: the pre-move ledger, kept on the contract's state record, which every escrow
        /// debit reads and writes back whole.
        /// </param>
        [Theory]
        [InlineData(30, 20, false, true)]
        [InlineData(30, 20, true, true)]
        [InlineData(0, 20, false, true)]
        [InlineData(30, 20, false, false)]
        [InlineData(3_000, 1_000, false, true)]
        [InlineData(0, 1_000, false, true)]
        [InlineData(300, 1_000, false, true)]
        [InlineData(300, 1_000, true, true)]
        [InlineData(3_000, 1_000, false, false)]
        public async Task TheBlocksOfWaitingRequests_OnAVaultWhoseCoinsAreAllHeld(int waiting, int pinned, bool eachItsOwnRate, bool ledgerMoved)
        {
            if (pinned > 100 && Environment.GetEnvironmentVariable("VFX_TIMING") != "1")
                return; // a measurement, run on request
            Globals.VaultLedgerHeight = ledgerMoved ? H1 : long.MaxValue;
            var counts = CountedAttestStore.Install();
            await Start();
            Assert.Equal(ledgerMoved, VaultLedgerStore.MovedInThisState());
            _out.WriteLine(ledgerMoved ? "vault ledgers moved to their own entries (as on testnet)" : "pre-move ledger: kept on the contract's state record");
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);

            // ── The vault's coins, every one held by a pinned withdrawal of its own ─────────────────────────────
            var setup = Stopwatch.StartNew();
            await MineAndReport(Pay(null, Enumerable.Range(0, pinned).Select(_ => (vault.Script, CoinSats)).ToArray()));
            await MineAndReport();
            for (var done = 0; done < pinned; done += PinsPerBlock)
                await AllValidThenApply(Tip + 1, Enumerable.Range(0, Math.Min(PinsPerBlock, pinned - done)).Select(_ => Request(vault.Uid, PinnedFeeRate)).ToArray());
            Assert.Equal(pinned, BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Count);
            Assert.Empty(BtcAttestStore.FreeCoinsOf(vault.Uid));
            _out.WriteLine($"setup: {pinned:N0} coins credited and each held by a pinned withdrawal, in {setup.Elapsed.TotalSeconds:N0} s");

            // ── The block that holds the waiting requests ───────────────────────────────────────────────────────
            var requests = Enumerable.Range(0, waiting).Select(i => Request(vault.Uid, eachItsOwnRate ? WaitingFeeRate + i : WaitingFeeRate)).ToArray();
            var rates = eachItsOwnRate ? "each at its own fee rate" : "at one fee rate";
            var holdingHeight = Next(retry: false);
            var judged = Stopwatch.StartNew();
            await AllValid(holdingHeight, requests);
            _out.WriteLine($"block validation of the {waiting:N0} requests, within the block validator's scopes (every one accepted): {judged.Elapsed.TotalMilliseconds:N0} ms");
            var holding = await Timed(counts, () => Apply(holdingHeight, requests));
            Note($"{waiting:N0} requests {rates} against {pinned:N0} pinned withdrawals, the block that holds them", holding);
            Assert.Equal(waiting, BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Waiting).Count);
            // Of that block, the pass that tries its requests on coins (BtcWithdrawals.OnBlockTransactionsApplied), run again
            // alone on the same state: the rest of the block's time is applying its transactions.
            var ownPass = await Timed(counts, () => { BtcWithdrawals.OnBlockTransactionsApplied(holdingHeight); return Task.CompletedTask; });
            Note("  of it, the pass that tries the block's requests on coins, run again alone", ownPass);

            // ── While they wait ─────────────────────────────────────────────────────────────────────────────────
            var plain = await Timed(counts, () => Apply(Next(retry: false)));
            Note("an ordinary block while they wait", plain);
            var retry = await Timed(counts, () => Apply(Next(retry: true)));
            Note("a block of the 30-block retry", retry);
            var report = await Timed(counts, () => MineAndReport(Pay(vault.Script, BtcWithdrawals.MinRequestSats - 1_000)));
            Note("a Bitcoin report touching the vault (a deposit no request can be paid from)", report);
            _out.WriteLine($"machine: {Environment.ProcessorCount} cores, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, temp {Path.GetTempPath()}");

            // Nothing was paid or taken: every request still waits, every pinned withdrawal still holds its coin.
            Assert.Equal(waiting, BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Waiting).Count);
            Assert.Equal(pinned, BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Count);
            // The vault's pinned withdrawals are read once for each pass that tries its waiting requests, whatever their fee
            // rates: the block that holds them, the 30-block retry and the report. None for an ordinary block, nor without requests.
            var once = waiting > 0 ? 1 : 0;
            Assert.Equal(once, holding.PinnedSetReads);
            Assert.Equal(once, ownPass.PinnedSetReads);
            Assert.Equal(0, plain.PinnedSetReads);
            Assert.Equal(once, retry.PinnedSetReads);
            Assert.Equal(once, report.PinnedSetReads);
        }
    }
}
