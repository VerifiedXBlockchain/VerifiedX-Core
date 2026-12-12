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
        private VfxTx PaymentBy(V sender, long timestamp)
        {
            var tx = new VfxTx
            {
                Timestamp = timestamp, FromAddress = sender.Address, ToAddress = _holder.Address, Amount = 1M.ToNormalizeDecimal(), Fee = 0M, Nonce = StateNonce(sender.Address),
                TransactionType = TransactionType.TX, TransactionRating = TransactionRating.A,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx).ToNormalizeDecimal();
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
    }
}
