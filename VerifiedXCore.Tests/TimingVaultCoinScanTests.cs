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
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A measurement on one vault with 20,000 free coins, every one credited through Bitcoin reports as a node credits
    /// them, with the deposit-maturity rules in force (each coin's depth fixed at credit and checked when it is chosen):
    /// the apply of a block carrying seven withdrawal requests that are each paid by one coin (a successful pin makes the
    /// next request read the vault's free coins again), and the admission of one owner debit (it reads the vault's recent
    /// coins for what is not yet deep enough). Reports wall times and the coin rows read, through <see cref="CountedAttestStore"/>.
    ///
    /// A measurement, run only when asked: set VFX_TIMING=1 (VFX_TIMING_COINS changes the 20,000, VFX_TIMING_WITHDRAWALS
    /// the seven withdrawals of the block). Without it the test returns at once.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TimingVaultCoinScanTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private const int CoinsPerTx = 1_000;
        private const long CoinSats = 20_000;            // 1,000 coins a Bitcoin block: 0.2 BTC, the usual depth
        private readonly ITestOutputHelper _out;
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly V _holder = NewKey();
        private readonly Network? _priorNetwork = Globals.BTCNetwork;
        private readonly long _priorMaturity = Globals.DepositMaturityHeight;
        private readonly long _priorDepthAtCredit = Globals.DepthAtCreditHeight;

        public TimingVaultCoinScanTests(ITestOutputHelper output) : base(realMainnetRules: false)
        {
            _out = output;
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.BTCNetwork = Network.Main;
            Globals.DepositMaturityHeight = 1;
            Globals.DepthAtCreditHeight = 1;
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _holder.Address, Balance = 100M, Nonce = 0 });
            BtcWithdrawalSigner.ForgetAttempts();
        }

        public override void Dispose()
        {
            BtcWithdrawalSigner.ForgetAttempts();
            Globals.DepositMaturityHeight = _priorMaturity;
            Globals.DepthAtCreditHeight = _priorDepthAtCredit;
            Globals.BTCNetwork = _priorNetwork;
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;
        private static AttestationMetaRow Meta => BtcAttestStore.GetMeta()!;

        /// <summary>Bitcoin mines the transactions in one block and buries it; the validators report it, in as many parts as it takes.</summary>
        private async Task MineAndReport(params BtcTx[] txs)
        {
            var height = _btc.Mine(txs);
            _btc.MineEmpty(BtcAttestRules.Depth);
            var headers = _btc.HeaderHexes(Meta.TipHeight + 1, height + BtcAttestRules.Depth);
            foreach (var part in BtcBlockScanner.BuildForward(_btc.Block(height), height, headers, BtcAttestRules.EpochOf(Tip + 1)))
            {
                var report = Signed(part);
                var (ok, why) = await Verify(report, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, report);
            }
        }

        private static VfxTx SignedBy(V signer, string to, TransactionType type, object data)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = to, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = type, Data = JsonConvert.SerializeObject(data),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        private VfxTx Request(string vault, decimal amount, int feeRate = 10) =>
            SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = amount, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") });

        private VfxTx Transfer(string vault, decimal amount) =>
            SignedBy(Minter, _holder.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Minter.Address, ToAddress = _holder.Address, Amount = amount });

        private void Report(string what, Stopwatch clock, CountedAttestStore counts) =>
            _out.WriteLine($"{what}: {clock.Elapsed.TotalMilliseconds:N0} ms, {counts.Documents(BtcAttestStore.Coins):N0} coin rows read in {counts.Queries(BtcAttestStore.Coins):N0} coin queries");

        [Fact]
        public async Task SevenOneCoinWithdrawalsInABlock_AndAnOwnerDebitAdmission_OnAVaultOfTwentyThousandFreeCoins()
        {
            if (Environment.GetEnvironmentVariable("VFX_TIMING") != "1")
                return; // a measurement, run on request
            var coins = int.TryParse(Environment.GetEnvironmentVariable("VFX_TIMING_COINS"), out var asked) && asked > 0 ? asked : 20_000;
            var withdrawals = int.TryParse(Environment.GetEnvironmentVariable("VFX_TIMING_WITHDRAWALS"), out var askedWithdrawals) && askedWithdrawals > 0 ? askedWithdrawals : 7;
            var counts = CountedAttestStore.Install();
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);

            // ── The vault's coins: one Bitcoin block of 1,000 outputs at a time, each reported and buried ─────────
            var load = Stopwatch.StartNew();
            for (var made = 0; made < coins; made += CoinsPerTx)
                await MineAndReport(Pay(null, Enumerable.Range(0, Math.Min(CoinsPerTx, coins - made)).Select(_ => (vault.Script, CoinSats)).ToArray()));
            await MineAndReport();                                   // the last deposits deep enough to spend
            _out.WriteLine($"{coins:N0} coins credited through {Tip - H1 - 1:N0} blocks of reports: {load.Elapsed.TotalSeconds:N0} s");
            Assert.Equal(coins, BtcAttestStore.FreeCoinsOf(vault.Uid).Count);
            Assert.All(BtcAttestStore.FreeCoinsOf(vault.Uid).Take(3), c => Assert.True(c.RequiredDepthAtCredit > 0));

            // ── The requests (seven unless asked), each paid by one coin, in one block ────────────────────────
            var requests = Enumerable.Range(0, withdrawals).Select(_ => Request(vault.Uid, 0.0001M)).ToArray();
            var height = Tip + 1;
            counts.Reset();
            var judge = Stopwatch.StartNew();
            foreach (var tx in requests)
            {
                var (ok, why) = await Verify(tx, height);
                Assert.True(ok, why);
            }
            judge.Stop();
            Report($"block validation of the {withdrawals} requests", judge, counts);
            counts.Reset();
            var apply = Stopwatch.StartNew();
            await Apply(height, requests);
            apply.Stop();
            Report($"block apply of the {withdrawals} requests (each pinned on one coin)", apply, counts);
            foreach (var tx in requests)
            {
                var row = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(tx.Hash, vault.Uid))!;
                Assert.Equal(VaultWithdrawalState.Pinned, row.State);
                Assert.Single(Assert.Single(row.Pins).Inputs);
            }
            Assert.Equal(coins - withdrawals, BtcAttestStore.FreeCoinsOf(vault.Uid).Count);

            // ── One owner debit at admission: first after the block's writes, then again with nothing written ───
            var debit = Transfer(vault.Uid, 0.0001M);
            for (var pass = 1; pass <= 2; pass++)
            {
                counts.Reset();
                var admit = Stopwatch.StartNew();
                var (ok, why) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(debit);
                admit.Stop();
                Assert.True(ok, why);
                Report(pass == 1 ? "owner debit admission, first after a write" : "owner debit admission, again (nothing written)", admit, counts);
            }
            counts.Reset();
            var inBlock = Stopwatch.StartNew();
            var (blockOk, blockWhy) = await Verify(debit, Tip + 1);
            inBlock.Stop();
            Assert.True(blockOk, blockWhy);
            Report("owner debit judged in a block", inBlock, counts);
            _out.WriteLine($"machine: {Environment.ProcessorCount} cores, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, temp {Path.GetTempPath()}");
        }
    }
}
