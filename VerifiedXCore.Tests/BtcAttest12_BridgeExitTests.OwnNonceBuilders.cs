using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The one-waiting-transaction rule (Globals.TXHeightRule4, AccountStateTrei.NonceForOwnTransaction) through the
    /// builders the caster's loops call: each of its bridge builders answers alike while a transaction of the caster
    /// waits, and two builders running at once leave one transaction of the address in the pool.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private List<CasterConsensusVote> PoolExitVotes(string burn, long sats, long timestamp) =>
            Signers.Select(v => new CasterConsensusVote
            {
                CasterAddress = v.Address, BaseBurnTxHash = burn, BurnType = "POOL_EXIT", Timestamp = timestamp,
                Signature = SignatureService.CreateSignature(BridgeCasterConsensus.BuildBoundVoteMessage(burn, "POOL_EXIT", sats, Minter.Address, timestamp), v.Key, v.Pub),
            }).ToList();

        /// <summary>
        /// Every bridge transaction the caster builds answers the same way while one of its transactions waits: not sent,
        /// as this node's mempool not taking it, which the callers plan again. Nothing is put beside the waiting one.
        /// </summary>
        [Fact]
        public async Task UnderTheNonceRule_EveryBridgeBuilder_AnswersNotSent_WhileATransactionOfTheCasterWaits()
        {
            await Start();
            SeatTheCommittee();
            await AsTheHandler(async () =>
            {
                Globals.TXHeightRule4 = Tip - 1;
                var now = TimeUtil.GetTime();
                var waiting = PaymentBy(Caster, now);
                TransactionData.GetPool().InsertSafe(waiting);
                try
                {
                    var burn = NewBurn();
                    var parts = new List<PoolUnlockAllocation> { new() { LockId = "any", SmartContractUID = "any", UnlockAmount = 0.004M } };
                    var votes = PoolExitVotes(burn, 400_000, now);

                    var answers = new Dictionary<string, (bool Success, string TxHashOrError)>
                    {
                        ["pool unlock"] = await BridgePoolUnlockService.CreateBridgePoolUnlockTx(Caster.Address, Minter.Address, 0.004M, burn, parts, votes),
                        ["exit"] = await VBTCService.CreateBridgeExitToBTCTx(Caster.Address, 0.004M, BtcDest, burn, parts, null, votes),
                        ["refund"] = await VBTCService.CreateBridgeBurnRefundTx(Caster.Address, burn, Burner, BelowSmallestExit, "unpayable", votes),
                        ["complete"] = await VBTCService.CreateBridgeExitToBTCCompleteTx(Caster.Address, burn, new string('c', 64)),
                        ["fail"] = await VBTCService.CreateBridgeExitToBTCFailTx(Caster.Address, burn, new string('d', 64), parts, "signing failed"),
                    };

                    foreach (var (what, answer) in answers)
                    {
                        Assert.False(answer.Success, what);
                        Assert.True(TransactionData.IsMempoolRefusal(answer.TxHashOrError), $"{what}: {answer.TxHashOrError}");
                        Assert.True(BurnExitConsensusService.NotSentIsRetried(BtcExitRecord(burn, 400_000, BtcDest), answer.TxHashOrError, what), what);
                    }
                    Assert.Equal(waiting.Hash, Assert.Single(PooledFrom(Caster.Address)).Hash);
                }
                finally { TransactionData.GetPool().DeleteAllSafe(); }
                return true;
            });
        }

        /// <summary>
        /// Two of the address's builders running at once. A pool unlock is built while the pool holds nothing of the
        /// caster and is still being checked against Base when a heartbeat of the same address is built and sent. The
        /// unlock is then not put beside it: one transaction of the address waits, not two at one nonce, and the unlock
        /// answers as not sent so its burn is planned again.
        /// </summary>
        [Fact]
        public async Task UnderTheNonceRule_TwoBuildersAtOnce_LeaveOneTransactionOfTheAddressWaiting()
        {
            await Start();
            SeatTheCommittee();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.003M);
            using var atBase = new ManualResetEventSlim(false);
            using var goOn = new ManualResetEventSlim(false);
            var prior = (BaseBridgeService.ContractAddress, Globals.BridgeBurnBindingHeight, Globals.ValidatorBaseAddress);
            try
            {
                // With a bridge contract set and votes bound to their burn, admission asks Base about the burn before
                // the transaction reaches the pool.
                BaseBridgeService.ContractAddress = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
                Globals.BridgeBurnBindingHeight = 1;
                Globals.ValidatorBaseAddress = ""; // the heartbeat names the Base address this validator's own key derives
                await AsTheHandler(async () =>
                {
                    Globals.TXHeightRule4 = Tip - 1;
                    var held = 0;
                    BaseBridgeService.BurnEventsForTests = (_, vfx) =>
                    {
                        // The unlock's first question to Base is held until the heartbeat is in the pool.
                        if (Interlocked.Exchange(ref held, 1) == 0)
                        {
                            atBase.Set();
                            goOn.Wait(TimeSpan.FromSeconds(60));
                        }
                        return vfx
                            ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 100_000, Destination = Minter.Address }, "")
                            : (false, null, "No matching burn event emitted by the bridge contract");
                    };
                    var burn = NewBurn();
                    var now = TimeUtil.GetTime();
                    var parts = new List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault.Uid, UnlockAmount = 0.001M } };

                    var unlocking = Task.Run(() => BridgePoolUnlockService.CreateBridgePoolUnlockTx(Caster.Address, Minter.Address, 0.001M, burn, parts, PoolExitVotes(burn, 100_000, now)));
                    try
                    {
                        Assert.True(atBase.Wait(TimeSpan.FromSeconds(60)), "the unlock never asked Base about its burn" + (unlocking.IsCompleted ? ": " + unlocking.Result.TxHashOrError : ""));
                        Assert.Empty(PooledFrom(Caster.Address));

                        Assert.True(await VBTCValidatorHeartbeatService.SendHeartbeatTransaction());
                        var heartbeat = Assert.Single(PooledFrom(Caster.Address));
                        Assert.Equal(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, heartbeat.TransactionType);

                        goOn.Set();
                        var unlock = await unlocking;
                        Assert.False(unlock.Success, unlock.TxHashOrError);
                        Assert.True(TransactionData.IsMempoolRefusal(unlock.TxHashOrError), unlock.TxHashOrError);
                        Assert.Equal(heartbeat.Hash, Assert.Single(PooledFrom(Caster.Address)).Hash);
                    }
                    finally
                    {
                        // The builder is done before this node's settings and the pool are put back, whatever failed above.
                        goOn.Set();
                        try { await unlocking; } catch { }
                    }
                    return true;
                });
            }
            finally
            {
                goOn.Set();
                (BaseBridgeService.ContractAddress, Globals.BridgeBurnBindingHeight, Globals.ValidatorBaseAddress) = prior;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }
    }
}
