using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using SignatureService = VerifiedXCore.Services.SignatureService;
using FeeCalcService = VerifiedXCore.Services.FeeCalcService;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Once nonces are enforced (Globals.TXHeightRule4) the mempool takes a sender's transaction only at its state's nonce,
    /// so a caster has one transaction waiting at a time. Its own bridge transactions, heartbeat and exit all take the state's
    /// nonce and wait while another of its transactions does: a bridge transaction built then is not sent and its burn is
    /// planned again (it was built one nonce ahead, refused by its own check, and its burn given up), and a heartbeat is not
    /// built beside a bridge transaction at the same nonce (block building kept one of the two and deleted the other).
    /// Before the rule both are as they were. And a block producer that replaces a selected bridge transaction with one
    /// paying more at the same nonce takes the transactions its claims kept out earlier in the pass.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>The handler's refund rounds, run through the caster's own entry point with this node as the handler.</summary>
        private async Task<T> AsTheHandler<T>(Func<Task<T>> work)
        {
            var prior = (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests, Globals.ReportedIP, Globals.ReportedIPManuallySet, Globals.PortsOpened, Globals.TXHeightRule4);
            AccountData.GetAccounts().InsertSafe(new Account { Address = Caster.Address, PublicKey = Caster.Pub, PrivateKey = "0" + Caster.Key.secret.ToString("x") });
            Globals.ValidatorAddress = Caster.Address;
            Globals.ReportedIP = "203.0.113.7";
            Globals.ReportedIPManuallySet = true;
            Globals.PortsOpened = true;
            BaseBridgeService.BurnEventsForTests = (_, vfx) => vfx
                ? (false, null, "No matching burn event emitted by the bridge contract")
                : (true, new BaseBridgeService.BurnEventInfo { AmountSats = BelowSmallestExit, Destination = BtcDest, Burner = Burner }, "");
            try { return await work(); }
            finally
            {
                (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests, Globals.ReportedIP, Globals.ReportedIPManuallySet, Globals.PortsOpened, Globals.TXHeightRule4) = prior;
            }
        }

        private BurnExitConsensusService.ProcessedBurnRecord RefundRound()
        {
            var record = BtcExitRecord(NewBurn(), BelowSmallestExit, BtcDest);
            HoldVotesForTheRoundNow(record);
            return record;
        }

        private static List<VfxTx> PooledFrom(string address) => TransactionData.GetPool().FindAll().Where(t => t.FromAddress == address).ToList();
        private static long StateNonce(string address) => StateData.GetSpecificAccountStateTrei(address)!.Nonce;

        /// <summary>The block that carries <paramref name="tx"/> is added: its transactions leave the pool.</summary>
        private async Task MinedFromThePool(VfxTx tx)
        {
            await Mine(tx);
            TransactionData.GetPool().DeleteManySafe(t => t.Hash == tx.Hash);
        }

        [Fact]
        public async Task UnderTheNonceRule_ACastersNextBridgeTransaction_WaitsForItsLast_AndItsBurnIsPlannedAgain_NotGivenUp()
        {
            await Start();
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;
            await AsTheHandler(async () =>
            {
                Globals.TXHeightRule4 = Tip - 1;

                // From an empty pool the refund is sent at the state's nonce.
                var first = RefundRound();
                await BurnExitConsensusService.ExecuteExitTransaction(first);
                Assert.Equal(BurnExitConsensusService.BurnExitStatus.Complete, first.Status);
                var firstTx = Assert.Single(PooledFrom(Caster.Address));
                Assert.Equal(StateNonce(Caster.Address), firstTx.Nonce);

                // The next, while that one waits: not sent, and its burn goes back to be planned again shortly.
                var second = RefundRound();
                var before = TimeUtil.GetTime();
                await BurnExitConsensusService.ExecuteExitTransaction(second);
                Assert.Equal(BurnExitConsensusService.BurnExitStatus.Pending, second.Status);
                Assert.True(second.NextAttemptAt > before);
                Assert.Equal(firstTx.Hash, Assert.Single(PooledFrom(Caster.Address)).Hash);

                // A Bitcoin exit built then is not sent either, and is planned again rather than failed.
                var (sent, why) = await VBTCService.CreateBridgeExitToBTCTx(Caster.Address, 0.004M, BtcDest, NewBurn(),
                    new List<PoolUnlockAllocation> { new() { LockId = "any", SmartContractUID = "any", UnlockAmount = 0.004M } });
                Assert.False(sent);
                Assert.True(TransactionData.IsMempoolRefusal(why), why);
                var exit = BtcExitRecord(NewBurn(), 400_000, BtcDest);
                exit.Status = BurnExitConsensusService.BurnExitStatus.VfxTxCreated;
                BurnExitConsensusService.NoteExitNotSent(exit, why);
                Assert.Equal(BurnExitConsensusService.BurnExitStatus.Pending, exit.Status);

                // Once the first is mined, the second goes at the nonce after it and is taken in a block.
                await MinedFromThePool(firstTx);
                HoldVotesForTheRoundNow(second);
                await BurnExitConsensusService.ExecuteExitTransaction(second);
                Assert.Equal(BurnExitConsensusService.BurnExitStatus.Complete, second.Status);
                var secondTx = Assert.Single(PooledFrom(Caster.Address));
                Assert.Equal(firstTx.Nonce + 1, secondTx.Nonce);
                Assert.Equal(StateNonce(Caster.Address), secondTx.Nonce);
                await MinedFromThePool(secondTx);
                return true;
            });
        }

        /// <summary>
        /// The wait is judged again as the transaction is put in the pool, under the pool's admission lock: one built while
        /// the pool held nothing of the caster, but beaten into the pool by another of its transactions (a heartbeat sent
        /// while the bridge transaction was being checked on Base, say), is not put beside it. Before the rule it is.
        /// </summary>
        [Fact]
        public async Task UnderTheNonceRule_ACastersTransaction_BeatenIntoThePoolByAnotherOfItsOwn_IsNotPutBesideIt()
        {
            await Start();
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;
            await AsTheHandler(async () =>
            {
                Globals.TXHeightRule4 = Tip - 1;
                var built = Refund(NewBurn(), BelowSmallestExit);   // both at the state's nonce, built while the pool was empty
                var beatIt = Refund(NewBurn(), BelowSmallestExit);
                Assert.Null(await TransactionData.SubmitOwnTransaction(beatIt, Caster.Address, 0M));

                var notSent = await TransactionData.SubmitOwnTransaction(built, Caster.Address, 0M);
                Assert.True(TransactionData.IsMempoolRefusal(notSent), notSent);
                Assert.Equal(beatIt.Hash, Assert.Single(PooledFrom(Caster.Address)).Hash);

                Globals.TXHeightRule4 = Tip;
                Assert.Null(await TransactionData.SubmitOwnTransaction(built, Caster.Address, 0M));
                return true;
            });
        }

        [Fact]
        public async Task BeforeTheNonceRule_ACastersBridgeTransactions_TakeTheNextNonceAfterThoseWaiting_AsBefore()
        {
            await Start();
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;
            await AsTheHandler(async () =>
            {
                Assert.True(Tip <= Globals.TXHeightRule4);
                var first = RefundRound();
                var second = RefundRound();
                await BurnExitConsensusService.ExecuteExitTransaction(first);
                await BurnExitConsensusService.ExecuteExitTransaction(second);
                Assert.Equal(BurnExitConsensusService.BurnExitStatus.Complete, first.Status);
                Assert.Equal(BurnExitConsensusService.BurnExitStatus.Complete, second.Status);
                var nonces = PooledFrom(Caster.Address).Select(t => t.Nonce).OrderBy(n => n).ToList();
                Assert.Equal(new[] { StateNonce(Caster.Address), StateNonce(Caster.Address) + 1 }, nonces);
                return true;
            });
        }

        [Fact]
        public async Task UnderTheNonceRule_AHeartbeatIsNotBuiltBesideAWaitingBridgeTransaction_AndIsOnceItIsMined()
        {
            await Start();
            SeatTheCommittee();
            Globals.BridgeBurnRefundHeight = Tip + 1;
            await AsTheHandler(async () =>
            {
                Globals.TXHeightRule4 = Tip - 1;
                var refund = RefundRound();
                await BurnExitConsensusService.ExecuteExitTransaction(refund);
                var refundTx = Assert.Single(PooledFrom(Caster.Address));

                // The heartbeat waits for a later check: the refund stays, alone, at its nonce.
                Assert.True(await VBTCValidatorHeartbeatService.SendHeartbeatTransaction());
                Assert.Equal(refundTx.Hash, Assert.Single(PooledFrom(Caster.Address)).Hash);

                // Once the refund is mined, the heartbeat is sent at the state's nonce.
                await MinedFromThePool(refundTx);
                Assert.True(await VBTCValidatorHeartbeatService.SendHeartbeatTransaction());
                var heartbeat = Assert.Single(PooledFrom(Caster.Address));
                Assert.Equal(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, heartbeat.TransactionType);
                Assert.Equal(StateNonce(Caster.Address), heartbeat.Nonce);

                // And a bridge transaction built while the heartbeat waits is not sent beside it.
                var next = RefundRound();
                await BurnExitConsensusService.ExecuteExitTransaction(next);
                Assert.Equal(BurnExitConsensusService.BurnExitStatus.Pending, next.Status);
                Assert.Equal(heartbeat.Hash, Assert.Single(PooledFrom(Caster.Address)).Hash);
                return true;
            });
        }

        // ── A replaced bridge transaction's claims ──────────────────────────────────────────────────────────

        /// <summary>A pool unlock the committee voted for, sent by <paramref name="sender"/> and stamped <paramref name="timestamp"/>.</summary>
        private VfxTx PoolUnlockBy(V sender, long timestamp, string burn, string lockId, string vault, decimal amount)
        {
            var sats = (long)(amount * 100_000_000M);
            var tx = new VfxTx
            {
                Timestamp = timestamp, FromAddress = sender.Address, ToAddress = sender.Address, Amount = 0.0M, Fee = 0.0M, Nonce = StateNonce(sender.Address),
                TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
                Data = Newtonsoft.Json.JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgePoolUnlock()", ExitBurnTxHash = burn, VfxDestinationAddress = Minter.Address,
                    TotalAmount = amount, TotalAmountSats = sats,
                    Allocations = new List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault, UnlockAmount = amount } },
                    CasterConsensusVotes = Signers.Select(v => new CasterConsensusVote
                    {
                        CasterAddress = v.Address, BaseBurnTxHash = burn, BurnType = "POOL_EXIT", Timestamp = timestamp,
                        Signature = SignatureService.CreateSignature(BridgeCasterConsensus.BuildBoundVoteMessage(burn, "POOL_EXIT", sats, Minter.Address, timestamp), v.Key, v.Pub),
                    }).ToList(),
                }),
                TransactionRating = TransactionRating.A,
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        /// <summary>A plain payment of <paramref name="sender"/> at its state's nonce, paying a fee.</summary>
        private VfxTx PaymentBy(V sender, long timestamp, decimal extraFee = 0M)
        {
            var tx = new VfxTx
            {
                Timestamp = timestamp, FromAddress = sender.Address, ToAddress = _holder.Address, Amount = 1M.ToNormalizeDecimal(), Fee = 0M, Nonce = StateNonce(sender.Address),
                TransactionType = TransactionType.TX, TransactionRating = TransactionRating.A,
            };
            tx.Fee = (FeeCalcService.CalculateTXFee(tx) + extraFee).ToNormalizeDecimal();
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        /// <summary>
        /// The handler of one burn sends its pool unlock on a lock, and a payment at the same nonce paying more; another
        /// caster's unlock draws on the same lock. In whichever order the producer meets them, the payment replaces the
        /// handler's unlock and the other caster's unlock is in the proposal: what the replaced unlock claimed keeps nothing
        /// out, also a transaction the producer met before the replacement. With no replacement, the guard still keeps a
        /// second draw on the lock out of the block.
        /// </summary>
        [Fact]
        public async Task AReplacedPoolUnlock_KeepsNoOtherDrawOnItsLocksOutOfTheProposal_InEitherOrder()
        {
            var prior = (BaseBridgeService.BurnEventsForTests, Globals.TXHeightRule4);
            try
            {
                await Start();
                SeatTheCommittee();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.003M);
                Globals.TXHeightRule4 = Tip - 1;
                BaseBridgeService.BurnEventsForTests = (_, vfx) => vfx
                    ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 100_000, Destination = Minter.Address }, "")
                    : (false, null, "No matching burn event emitted by the bridge contract");
                var handler = Caster;
                var other = Signers[1];
                var now = TimeUtil.GetTime();

                foreach (var paymentBeforeTheOther in new[] { false, true })
                {
                    var own = PoolUnlockBy(handler, now - 30, NewBurn(), lockId, vault.Uid, 0.001M);
                    var others = PoolUnlockBy(other, now - 20, NewBurn(), lockId, vault.Uid, 0.001M);
                    var payment = PaymentBy(handler, paymentBeforeTheOther ? now - 25 : now - 10);
                    foreach (var tx in new[] { own, others, payment }) { var (ok, why) = await TransactionValidatorService.VerifyTX(tx); Assert.True(ok, why); }
                    foreach (var tx in new[] { own, others, payment }) TransactionData.GetPool().InsertSafe(tx);

                    var proposed = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToHashSet();
                    Assert.Equal(new HashSet<string> { payment.Hash, others.Hash }, proposed);
                    Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == own.Hash)); // replaced: deleted from the pool
                    TransactionData.GetPool().DeleteAllSafe();
                }

                // No replacement: the first draw on the lock is proposed, the second stays in the pool for a later block.
                var first = PoolUnlockBy(handler, now - 30, NewBurn(), lockId, vault.Uid, 0.001M);
                var second = PoolUnlockBy(other, now - 20, NewBurn(), lockId, vault.Uid, 0.001M);
                TransactionData.GetPool().InsertSafe(first);
                TransactionData.GetPool().InsertSafe(second);
                Assert.Equal(first.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash);
                Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == second.Hash));
            }
            finally
            {
                (BaseBridgeService.BurnEventsForTests, Globals.TXHeightRule4) = prior;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }
    
        /// <summary>
        /// Two senders replace their transactions in turn while a draw on a lock waits for its claims. B's unlock claims the
        /// lock, so A's unlock waits; A's payment takes A's nonce; B's payment replaces B's unlock, and A's unlock still
        /// waits (A's nonce is taken); A's second payment, paying more, replaces A's first. A's unlock is not taken into the
        /// nonce kept for that replacement, so the proposal never holds two transactions of one sender at one nonce, and its
        /// transactions pass as block validation judges them: each nonce in turn, and the bridge claims of the block.
        /// </summary>
        [Fact]
        public async Task SuccessiveReplacements_NeverPutTwoTransactionsOfOneSenderAtOneNonce_InTheProposal()
        {
            var prior = (BaseBridgeService.BurnEventsForTests, Globals.TXHeightRule4);
            try
            {
                await Start();
                SeatTheCommittee();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.003M);
                Globals.TXHeightRule4 = Tip - 1;
                BaseBridgeService.BurnEventsForTests = (_, vfx) => vfx
                    ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 100_000, Destination = Minter.Address }, "")
                    : (false, null, "No matching burn event emitted by the bridge contract");
                var a = Signers[1];
                var b = Signers[2];
                var now = TimeUtil.GetTime();

                var bUnlock = PoolUnlockBy(b, now - 50, NewBurn(), lockId, vault.Uid, 0.001M);
                var aUnlock = PoolUnlockBy(a, now - 40, NewBurn(), lockId, vault.Uid, 0.001M);
                var aPayment = PaymentBy(a, now - 30);
                var bPayment = PaymentBy(b, now - 20);
                var aSecondPayment = PaymentBy(a, now - 10, extraFee: 0.001M);
                var all = new[] { bUnlock, aUnlock, aPayment, bPayment, aSecondPayment };
                foreach (var tx in all) { var (ok, why) = await TransactionValidatorService.VerifyTX(tx); Assert.True(ok, why); }
                Assert.True(aSecondPayment.Fee > aPayment.Fee);
                foreach (var tx in all) TransactionData.GetPool().InsertSafe(tx);

                var proposed = await TransactionData.ProcessTxPool();
                Assert.Equal(new HashSet<string> { bPayment.Hash, aSecondPayment.Hash }, proposed.Select(t => t.Hash).ToHashSet());
                Assert.Equal(proposed.Count, proposed.Select(t => (t.FromAddress, t.Nonce)).Distinct().Count());

                var nonces = new Dictionary<string, long>();
                var claims = new BridgeIntraBlockGuard.State();
                foreach (var tx in proposed)
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx, false, true, false, nonces, false, Tip + 1);
                    Assert.True(ok, why);
                    Assert.True(BridgeIntraBlockGuard.TryRegister(tx, claims, Tip + 1).Ok);
                }
                Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == aUnlock.Hash)); // waits for a later block
            }
            finally
            {
                (BaseBridgeService.BurnEventsForTests, Globals.TXHeightRule4) = prior;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }

        // ── A partly paid Bitcoin exit: its unpaid parts are given back before it completes ───────────────────

        private static System.Collections.Concurrent.ConcurrentDictionary<string, BurnExitConsensusService.ProcessedBurnRecord> BurnRecords =>
            (System.Collections.Concurrent.ConcurrentDictionary<string, BurnExitConsensusService.ProcessedBurnRecord>)typeof(BurnExitConsensusService)
                .GetField("_processedBurns", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;

        private static Task StuckExitCheck() =>
            (Task)typeof(BurnExitConsensusService).GetMethod("CheckForStuckExits", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, null)!;

        /// <summary>
        /// One vault of a Bitcoin exit paid and the other could not sign, while a heartbeat of the caster waited in the pool.
        /// The FAIL for the unpaid part could not be sent beside it, and the completion went anyway: once it was mined the
        /// unpaid lock could not be given back, and the stuck-exit check only sent the completion again. Now the unpaid
        /// part is kept on the burn's record: the check sends its FAIL once nothing of the caster waits, and the completion
        /// only once that FAIL is mined. The unpaid lock is given back; the Bitcoin payment is not made again.
        /// </summary>
        [Fact]
        public async Task APartlyPaidExit_GivesItsUnpaidPartBack_BeforeItCompletes_WhileAHeartbeatWaits()
        {
            var older = await CreateVault(H1 - 50);
            await Start();
            SeatTheCommittee();
            var paidLock = await Lock(older.Uid, 0.002M);
            var unpaidLock = await Lock(older.Uid, 0.002M);
            var burn = NewBurn();
            var exit = await Mine(Exit(burn, BtcDest, (paidLock, older.Uid, 0.001M), (unpaidLock, older.Uid, 0.001M)));
            Assert.Equal(0.001M, VBTCBridgeLockState.GetByLockId(unpaidLock)!.RemainingAmount);
            var unpaid = new List<PoolUnlockAllocation> { new() { LockId = unpaidLock, SmartContractUID = older.Uid, UnlockAmount = 0.001M } };
            var paidTxid = new string('c', 64);
            var record = new BurnExitConsensusService.ProcessedBurnRecord
            {
                BaseBurnTxHash = burn, ExitType = BurnExitConsensusService.BurnExitType.BtcExit, Status = BurnExitConsensusService.BurnExitStatus.FrostInProgress,
                Amount = 0.002M, BtcDestination = BtcDest, FieldsFromBase = true, CompletionVfxTxHash = exit.Hash,
                BtcTxHash = paidTxid, FailedParts = unpaid,
            };
            BurnRecords[burn] = record;
            try
            {
                await AsTheHandler(async () =>
                {
                    Globals.TXHeightRule4 = Tip - 1;
                    TransactionData.GetPool().InsertSafe(new VfxTx
                    {
                        Hash = "waiting-heartbeat", FromAddress = Caster.Address, ToAddress = Caster.Address, Nonce = StateNonce(Caster.Address),
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, Data = "{}",
                    });

                    // As ExecuteBtcExit does after the payments: the completion waits, nothing is sent beside the heartbeat.
                    Assert.False(await BurnExitConsensusService.FailedPartsClosed(record, Caster.Address, 0));
                    Assert.Equal("waiting-heartbeat", Assert.Single(PooledFrom(Caster.Address)).Hash);

                    // The heartbeat is mined; at the next check the FAIL is sent, and still no completion.
                    TransactionData.GetPool().DeleteManySafe(t => t.Hash == "waiting-heartbeat");
                    record.DetectedAtBlock = Tip - 100;
                    await StuckExitCheck();
                    var fail = Assert.Single(PooledFrom(Caster.Address));
                    Assert.Equal(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL, fail.TransactionType);
                    Assert.NotEqual(BurnExitConsensusService.BurnExitStatus.Complete, record.Status);

                    // While it waits, a check sends neither another FAIL nor the completion.
                    record.DetectedAtBlock = Tip - 100;
                    await StuckExitCheck();
                    Assert.Equal(fail.Hash, Assert.Single(PooledFrom(Caster.Address)).Hash);

                    // Mined: the unpaid lock is given back, and the next check sends the completion.
                    await MinedFromThePool(fail);
                    Assert.Equal(0.002M, VBTCBridgeLockState.GetByLockId(unpaidLock)!.RemainingAmount);
                    record.DetectedAtBlock = Tip - 100;
                    await StuckExitCheck();
                    var complete = Assert.Single(PooledFrom(Caster.Address));
                    Assert.Equal(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, complete.TransactionType);
                    Assert.Equal(BurnExitConsensusService.BurnExitStatus.Complete, record.Status);
                    Assert.Empty(record.FailedParts);
                    await MinedFromThePool(complete);
                    Assert.Equal(0.002M, VBTCBridgeLockState.GetByLockId(unpaidLock)!.RemainingAmount);
                    Assert.Equal(0.001M, VBTCBridgeLockState.GetByLockId(paidLock)!.RemainingAmount);
                    return true;
                });
            }
            finally { BurnRecords.TryRemove(burn, out _); }
        }
}
}
