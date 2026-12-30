using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using FeeCalcService = VerifiedXCore.Services.FeeCalcService;
using SignatureService = VerifiedXCore.Services.SignatureService;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// S3C auto-bridge, after the withdrawal request is sent: it waits for the request to be mined for as long as the
    /// request can still be mined, and it takes as the withdrawal's arrival only the coin that the withdrawal's own Bitcoin
    /// transaction paid to the companion, not any other payment to the companion's public deposit address.
    /// </summary>
    [Collection("DbContextSequential")]
    public class S3C_AutoBridgeArrivalTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private readonly Btc _btc = new(Checkpoint - 11);

        public S3C_AutoBridgeArrivalTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
        }

        private static long Tip => Globals.LastBlock.Height;

        private async Task Report(long bitcoinHeight)
        {
            _btc.MineEmpty(BtcAttestRules.Depth);
            var meta = BtcAttestStore.GetMeta()!;
            var headers = _btc.HeaderHexes(meta.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            var tx = Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, 0)));
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
        }

        private Task Deposit(NBitcoin.Script vault, long sats) => Report(_btc.Mine(Pay(vault, sats)));

        private Task Confirm(string txHex) => Report(_btc.Mine(BtcTx.Parse(txHex, Network.Main)));

        private VfxTx WithdrawalRequest(string vault, string btcAddress, decimal amount)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = btcAddress, Amount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        private async Task Mine(VfxTx tx)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
        }

        private static VaultWithdrawalRow Row(VfxTx request, string vault) => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault))!;

        private async Task<decimal> Balance(string vault)
        {
            var bal = await VBTCService.TryGetAvailableTransparentVbtcBalance(vault, Minter.Address);
            Assert.True(bal.success, bal.error);
            return bal.availableBalance;
        }

        // ── The arrival is the withdrawal's own coin ────────────────────────────────────────────────────────

        [Fact]
        public async Task APaymentToTheCompanionFromSomeoneElse_IsNotTakenAsTheArrival_TheWithdrawalsOwnCoinIs()
        {
            await Start();
            var s3c = await CreateVault(H1 + 1, isS3C: true);
            var companion = await CreateVault(H1 + 2);
            await Deposit(s3c.Script, 150_000);
            var before = await Balance(companion.Uid);
            Assert.Equal(0M, before);

            var request = WithdrawalRequest(s3c.Uid, companion.Address, 0.001M);
            await Mine(request);
            var pin = Assert.Single(Row(request, s3c.Uid).Pins);

            // Someone pays the companion's public deposit address before the withdrawal's transaction confirms.
            await Deposit(companion.Script, 30_000);
            Assert.True(await Balance(companion.Uid) > before);                  // the companion's balance did rise
            Assert.Equal(0M, (await S3CAutoBridgeService.WaitForBtcArrival(companion.Uid, Minter.Address, before, s3c.Uid, request.Hash, 0, 1)).Arrived);

            // The withdrawal's own transaction confirms: its coin is the arrival, and only its coin.
            await Confirm(pin.TxHex);
            Assert.Equal(VaultWithdrawalState.Settled, Row(request, s3c.Uid).State);
            var arrived = (await S3CAutoBridgeService.WaitForBtcArrival(companion.Uid, Minter.Address, before, s3c.Uid, request.Hash, 0, 1)).Arrived;
            Assert.Equal(pin.DestinationSats / BtcAttestBalance.SatsPerBtc, arrived);
            Assert.True(await Balance(companion.Uid) - before > arrived);         // the other payment stays out of the run
        }

        [Fact]
        public async Task AReusedCompanion_GetsTheWithdrawalsCoin_AsTheArrival()
        {
            await Start();
            var s3c = await CreateVault(H1 + 1, isS3C: true);
            var companion = await CreateVault(H1 + 2);
            await Deposit(s3c.Script, 150_000);
            await Deposit(companion.Script, 40_000);                               // vBTC the companion already held
            var before = await Balance(companion.Uid);
            Assert.True(before > 0M);

            var request = WithdrawalRequest(s3c.Uid, companion.Address, 0.001M);
            await Mine(request);
            var pin = Assert.Single(Row(request, s3c.Uid).Pins);
            Assert.Equal(0M, (await S3CAutoBridgeService.WaitForBtcArrival(companion.Uid, Minter.Address, before, s3c.Uid, request.Hash, 0, 1)).Arrived);

            await Confirm(pin.TxHex);
            Assert.Equal(pin.DestinationSats / BtcAttestBalance.SatsPerBtc,
                (await S3CAutoBridgeService.WaitForBtcArrival(companion.Uid, Minter.Address, before, s3c.Uid, request.Hash, 0, 1)).Arrived);
        }

        [Fact]
        public async Task TheArrivalWait_EndsWhenTheWithdrawalsCoinIsCredited()
        {
            await Start();
            var s3c = await CreateVault(H1 + 1, isS3C: true);
            var companion = await CreateVault(H1 + 2);
            await Deposit(s3c.Script, 150_000);
            var request = WithdrawalRequest(s3c.Uid, companion.Address, 0.001M);
            await Mine(request);
            var pin = Assert.Single(Row(request, s3c.Uid).Pins);

            var wait = S3CAutoBridgeService.WaitForBtcArrival(companion.Uid, Minter.Address, 0M, s3c.Uid, request.Hash, 30, 1);
            await Task.Delay(1500);
            Assert.False(wait.IsCompleted);
            await Confirm(pin.TxHex);
            Assert.Equal((pin.DestinationSats / BtcAttestBalance.SatsPerBtc, (string?)null), await wait);
        }

        [Fact]
        public async Task AWithdrawalClosedWithoutPayingTheCompanion_EndsTheArrivalWaitAtOnce_AndSaysHowItClosed()
        {
            await Start();
            var s3c = await CreateVault(H1 + 1, isS3C: true);
            var companion = await CreateVault(H1 + 2);
            await Deposit(s3c.Script, 150_000);
            var paying = WithdrawalRequest(s3c.Uid, NewTaprootAddress(), 0.001M);
            await Mine(paying);                                                    // holds the vault's only coin
            var request = WithdrawalRequest(s3c.Uid, companion.Address, 0.0002M);
            await Mine(request);
            var requestedAt = Tip;
            Assert.Equal(VaultWithdrawalState.Waiting, Row(request, s3c.Uid).State);
            Assert.Null(S3CAutoBridgeService.ClosedUnpaid(s3c.Uid, request.Hash));

            var wait = S3CAutoBridgeService.WaitForBtcArrival(companion.Uid, Minter.Address, 0M, s3c.Uid, request.Hash, 3600, 1);
            await Task.Delay(1500);
            Assert.False(wait.IsCompleted);
            await Apply(requestedAt + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);   // never paid in time: closed and refunded
            Assert.Equal(VaultWithdrawalState.Expired, Row(request, s3c.Uid).State);
            var finished = await Task.WhenAny(wait, Task.Delay(10_000));
            Assert.Same(wait, finished);                                           // not the hour-long window
            Assert.Equal((0M, "Expired"), await wait);
        }

        // ── A request still in the pool is pending, not failed ──────────────────────────────────────────────

        [Fact]
        public async Task ARequestMinedLaterThanAFewBlocks_IsStillWaitedFor_AndThenInTheChainsHands()
        {
            await Start();
            var s3c = await CreateVault(H1 + 1, isS3C: true);
            var companion = await CreateVault(H1 + 2);
            await Deposit(s3c.Script, 150_000);
            var request = WithdrawalRequest(s3c.Uid, companion.Address, 0.001M);

            // Polled far more often than the twenty answers the wait used to stop after, while the request is in the pool.
            var wait = S3CAutoBridgeService.WaitUntilMined(s3c.Uid, request.Hash, TimeUtil.GetTime() + 60, TimeSpan.FromMilliseconds(20));
            await Task.Delay(1500);
            Assert.False(wait.IsCompleted);
            await Mine(request);
            var answer = await wait;
            Assert.False(answer.Success);
            Assert.True(BtcVaultView.IsInTheChainsHands(answer.ErrorMessage), answer.ErrorMessage);
        }

        [Fact]
        public async Task ARequestThatCanNoLongerBeMined_IsReportedNotMined()
        {
            await Start();
            var s3c = await CreateVault(H1 + 1, isS3C: true);
            var request = WithdrawalRequest(s3c.Uid, NewTaprootAddress(), 0.001M);

            var answer = await S3CAutoBridgeService.WaitUntilMined(s3c.Uid, request.Hash, TimeUtil.GetTime() - 1, TimeSpan.FromMilliseconds(20));
            Assert.False(answer.Success);
            Assert.True(BtcVaultView.IsNotMinedYet(answer.ErrorMessage), answer.ErrorMessage);
        }

        // ── The whole run (RunOrchestration): the request's deadline and the failures after the request ─────────────

        /// <summary>
        /// The S3C vault (with 150,000 sats deposited) and a companion linked to it, both this wallet's, and the run that
        /// would bridge <paramref name="amount"/> through them. The run's waits are shortened and its clock is
        /// <paramref name="clock"/>'s value.
        /// </summary>
        private async Task<(string S3C, string Companion, S3CAutoBridgeState State)> ARun(decimal amount, Func<long> clock, Func<string, Task>? beforeRun = null)
        {
            await Start();
            var s3c = await CreateVault(H1 + 1, isS3C: true);
            var companion = await CreateVault(H1 + 2);
            await Deposit(s3c.Script, 150_000);
            AccountData.GetAccounts().InsertSafe(new Account { Address = Minter.Address, PublicKey = Minter.Pub, PrivateKey = Minter.Key.secret.ToString("x") });
            var local = VBTCContractV2.GetContract(companion.Uid);
            if (local == null)
                VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = companion.Uid, OwnerAddress = Minter.Address, DepositAddress = companion.Address, FrostGroupPublicKey = "02" + new string('a', 64), LinkedContractUID = s3c.Uid });
            else
            {
                local.OwnerAddress = Minter.Address;
                local.LinkedContractUID = s3c.Uid;
                local.FrostGroupPublicKey = "02" + new string('a', 64);
                Assert.True(VBTCContractV2.GetDb().Update(local));
            }
            if (beforeRun != null) await beforeRun(s3c.Uid);
            S3CAutoBridgeService.RequestClock = clock;
            S3CAutoBridgeService.RequestPoll = TimeSpan.FromMilliseconds(20);
            S3CAutoBridgeService.BtcArrivalPoll = 1;
            var now = TimeUtil.GetTime();
            var state = new S3CAutoBridgeState
            {
                OrchestrationId = Guid.NewGuid().ToString(), S3CContractUID = s3c.Uid, RequesterAddress = Minter.Address, RequestedAmount = amount,
                EvmDestination = "0x" + new string('1', 40), StartedTimestamp = now, UpdatedTimestamp = now,
            };
            return (s3c.Uid, companion.Uid, state);
        }

        private static void RestoreRunSeams()
        {
            S3CAutoBridgeService.RequestClock = () => TimeUtil.GetTime();
            S3CAutoBridgeService.RequestPoll = TimeSpan.FromSeconds(5);
            S3CAutoBridgeService.BtcArrivalPoll = 45;
        }

        private static async Task Until(Func<bool> condition, string what)
        {
            for (var i = 0; i < 500 && !condition(); i++)
                await Task.Delay(20);
            Assert.True(condition(), what);
        }

        private static VfxTx? RequestInPool(string s3c) =>
            TransactionData.GetPool().FindAll().FirstOrDefault(t => t.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST && t.Data.Contains(s3c));

        [Fact]
        public void TheRequestsDeadline_IsTheLatestABlockMayCarryIt_SeenByThisNodesClock()
        {
            // A block carries a transaction up to the age limit plus the margin in a block past its timestamp, and may be
            // stamped up to the future-block allowance ahead of this node's clock; the clock skew covers its way here.
            Assert.Equal(Globals.MaxTxAgeSeconds + VerifiedXCore.Services.LedgerIntegrityRules.BlockTimeMarginSeconds
                + VerifiedXCore.Services.BlockValidatorService.FutureBlockAllowanceSeconds + Globals.MaxFutureSkewSeconds, S3CAutoBridgeService.MinedWithinSeconds);
            var request = new VfxTx { Timestamp = 1_000_000 };
            Assert.False(VerifiedXCore.Services.LedgerIntegrityRules.TimestampOutsideItsBlock(request,
                request.Timestamp + S3CAutoBridgeService.MinedWithinSeconds - VerifiedXCore.Services.BlockValidatorService.FutureBlockAllowanceSeconds - Globals.MaxFutureSkewSeconds));
            Assert.True(VerifiedXCore.Services.LedgerIntegrityRules.TimestampOutsideItsBlock(request, request.Timestamp + S3CAutoBridgeService.MinedWithinSeconds));
        }

        [Fact]
        public async Task TheRun_WaitsForTheRequestAsLongAsABlockMayCarryIt_ThenEnds_SayingAKeyHolderMayStillMineIt()
        {
            var at = TimeUtil.GetTime();
            var clock = at;
            try
            {
                var (s3c, _, state) = await ARun(0.001M, () => System.Threading.Interlocked.Read(ref clock));
                var run = S3CAutoBridgeService.RunOrchestration(state);
                await Until(() => RequestInPool(s3c) != null, "the request is sent");
                Assert.Equal(S3CAutoBridgeStatus.WithdrawingFromS3C, state.Status);

                // As old as a block stamped now may carry it: the run still waits.
                System.Threading.Interlocked.Exchange(ref clock, at + Globals.MaxTxAgeSeconds + VerifiedXCore.Services.LedgerIntegrityRules.BlockTimeMarginSeconds);
                await Task.Delay(300);
                Assert.False(run.IsCompleted);
                Assert.Equal(S3CAutoBridgeStatus.WithdrawingFromS3C, state.Status);

                // Past the last moment an ordinary producer's block can carry it: the run ends, and does not say the funds
                // stayed, since a holder of the vault's key may still mine the request for up to four days.
                System.Threading.Interlocked.Exchange(ref clock, at + S3CAutoBridgeService.MinedWithinSeconds + 1);
                Assert.Same(run, await Task.WhenAny(run, Task.Delay(10_000)));
                Assert.Equal(S3CAutoBridgeStatus.Failed, state.Status);
                Assert.Contains("was not mined in time", state.Error);
                Assert.Contains("may still mine it for up to four days", state.Error);
                Assert.DoesNotContain("Funds still in the S3C contract", state.Error);
                Assert.Equal(0.0015M, await Balance(s3c));
            }
            finally { RestoreRunSeams(); }
        }

        [Fact]
        public async Task ARequestMinedJustBeforeItsDeadline_IsFollowed_AndAWithdrawalClosedUnpaid_FailsTheRun()
        {
            var at = TimeUtil.GetTime();
            var clock = at;
            try
            {
                // Another withdrawal holds the vault's only coin, so the run's request waits unpaid until it expires.
                var (s3c, _, state) = await ARun(0.0002M, () => System.Threading.Interlocked.Read(ref clock),
                    s3cUid => Mine(WithdrawalRequest(s3cUid, NewTaprootAddress(), 0.001M)));
                var run = S3CAutoBridgeService.RunOrchestration(state);
                await Until(() => RequestInPool(s3c) != null, "the request is sent");
                var request = RequestInPool(s3c)!;

                System.Threading.Interlocked.Exchange(ref clock, at + S3CAutoBridgeService.MinedWithinSeconds - 1);
                await Mine(request);
                var requestedAt = Tip;
                await Until(() => state.Status == S3CAutoBridgeStatus.AwaitingBTCArrival, "the run follows the mined request");
                Assert.Equal(VaultWithdrawalState.Waiting, Row(request, s3c).State);

                await Apply(requestedAt + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);   // never paid in time: closed and refunded
                Assert.Equal(VaultWithdrawalState.Expired, Row(request, s3c).State);
                Assert.Same(run, await Task.WhenAny(run, Task.Delay(10_000)));
                Assert.Equal(S3CAutoBridgeStatus.Failed, state.Status);
                Assert.Contains("closed without paying the companion (Expired)", state.Error);
            }
            finally { RestoreRunSeams(); }
        }

        [Fact]
        public async Task ARequestTheNodeRefuses_FailsTheRun_BeforeAnythingMoves()
        {
            try
            {
                var (s3c, _, state) = await ARun(1M, () => TimeUtil.GetTime());
                await S3CAutoBridgeService.RunOrchestration(state);
                Assert.Equal(S3CAutoBridgeStatus.Failed, state.Status);
                Assert.Contains("Withdrawal request failed", state.Error);
                Assert.Contains("Insufficient balance", state.Error);
                Assert.Null(RequestInPool(s3c));
            }
            finally { RestoreRunSeams(); }
        }
    }
}
