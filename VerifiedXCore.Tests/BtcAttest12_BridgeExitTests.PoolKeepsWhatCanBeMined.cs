using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the block builder keeps and drops of the bridge transactions in its pool: the exit made again for a burn whose
    /// first exit the chain failed is proposed (the chain accepts it), and a bridge transaction whose own Allocations array
    /// no block can take is refused at admission and dropped from the pool, not checked again for every block.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>The same exit sent again: same body, one second later, so another transaction.</summary>
        private VfxTx Resent(VfxTx tx)
        {
            var again = JsonConvert.DeserializeObject<VfxTx>(JsonConvert.SerializeObject(tx))!;
            again.Timestamp = tx.Timestamp + 1;
            again.Build();
            again.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(again.Hash, Caster.Key, Caster.Pub);
            again.TransactionRating = TransactionRating.A; // rated, as admission does
            return again;
        }

        [Fact]
        public async Task ASlowPoolUnlock_WaitsWithoutHoldingUpARecoveryOrAPayment()
        {
            var prior = (Globals.BridgeBurnBindingHeight, Globals.ReserveRecoverRulesHeight, BaseBridgeService.ContractAddress, BaseBridgeService.BurnEventsForTests);
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<BaseBridgeService.BurnRead>? cold = null;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = Globals.ReserveRecoverRulesHeight = 1;
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                var unlock = VotedPoolUnlock(Minter, (lockId, vault.Uid, 0.004M));
                var burn = JObject.Parse(unlock.Data!).Value<string>("ExitBurnTxHash")!;
                var (recovery, payment) = ReserveRecoverBlockRoomTests.RecoveryAndPayment();
                foreach (var tx in new[] { unlock, recovery, payment })
                {
                    tx.TransactionRating = TransactionRating.A;
                    TransactionData.GetPool().InsertSafe(tx);
                }

                BaseBridgeService.ContractAddress = "0x" + new string('d', 40);
                var receipt = new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = Minter.Address, Burner = Burner };
                BaseBridgeService.BurnEventsForTests = (hash, vfx) =>
                {
                    started.TrySetResult(true);
                    return answer.Task.Wait(TimeSpan.FromSeconds(9)) ? (true, receipt, "") : (false, null, BaseBridgeService.NotYetOnBase);
                };
                // The first and only read of this burn is still in flight when the builder asks for it.
                cold = Task.Run(() => BaseBridgeService.ReadBurnAsync(burn, true));
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var proposed = await TransactionData.ProcessTxPool();
                Assert.Contains(proposed, t => t.Hash == recovery.Hash);
                Assert.Contains(proposed, t => t.Hash == payment.Hash);
                Assert.DoesNotContain(proposed, t => t.Hash == unlock.Hash);
                Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == unlock.Hash));
                Assert.False(cold.IsCompleted);

                answer.SetResult(true);
                Assert.True((await cold).Ok);
                Assert.Contains(await TransactionData.ProcessTxPool(), t => t.Hash == unlock.Hash);
            }
            finally
            {
                answer.TrySetResult(true);
                if (cold != null) await cold;
                (Globals.BridgeBurnBindingHeight, Globals.ReserveRecoverRulesHeight, BaseBridgeService.ContractAddress, BaseBridgeService.BurnEventsForTests) = prior;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }

        [Fact]
        public async Task TheExitMadeAgainForAFailedExit_IsProposed_AnExitForAnOpenOneIsStillDropped()
        {
            var priorEvents = BaseBridgeService.BurnEventsForTests;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                await Mine(Request(vault.Uid, 0.001M));   // holds the vault's only coin: the exit cannot be pinned
                var burn = NewBurn();
                BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => !vfxExit
                    ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = Burner }, "")
                    : (false, null, "No matching burn event emitted by the bridge contract");
                var exit = await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
                var mined = Tip;

                // While the exit is open, an exit for its burn is stale: dropped from the pool.
                var stale = Resent(exit);
                TransactionData.GetPool().InsertSafe(stale);
                Assert.DoesNotContain(await TransactionData.ProcessTxPool(), t => t.Hash == stale.Hash);
                Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == stale.Hash));

                // The chain fails it by rule; its burn may be exited again, and the builder proposes the exit made again.
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.True(Record(burn).IsFailedRecord);
                var again = Resent(stale);
                var (ok, why) = await TransactionValidatorService.VerifyTX(again);
                Assert.True(ok, why);
                TransactionData.GetPool().InsertSafe(again);
                Assert.Contains(await TransactionData.ProcessTxPool(), t => t.Hash == again.Hash);
                Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == again.Hash));
                Assert.True((await Verify(again, Tip + 1)).Ok); // and a block takes it
            }
            finally
            {
                BaseBridgeService.BurnEventsForTests = priorEvents;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }

        [Fact]
        public async Task ARefundWithAnUnreadableAllocationsArray_IsRefusedAtAdmission_AndDroppedFromThePool_APlainOneIsProposed()
        {
            var priorDrawn = Globals.BridgeAllocationsDrawnHeight;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorEvents = BaseBridgeService.BurnEventsForTests;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeAllocationsDrawnHeight = Tip + 1;
                var burn = NewBurn();
                BaseBridgeService.ContractAddress = "0x" + new string('d', 40);
                var onBase = new BaseBridgeService.BurnEventInfo { AmountSats = BelowSmallestExit, Destination = BtcDest, Burner = Burner };
                BaseBridgeService.BurnEventsForTests = (id, vfx) => id == burn && !vfx ? (true, onBase, "") : (false, null, "No matching burn event emitted by the bridge contract");

                var plain = Refund(burn, BelowSmallestExit);
                var data = JObject.Parse(plain.Data!);
                data["Allocations"] = new JArray(1);
                var padded = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, data, free: true);
                padded.TransactionRating = plain.TransactionRating = TransactionRating.A;

                // Its own rules pass it, and no block takes it.
                var (ok, why) = await TransactionValidatorService.VerifyTX(padded);
                Assert.True(ok, why);
                Assert.StartsWith(BridgeIntraBlockGuard.UnreadableAllocationsPrefix, BridgeIntraBlockGuard.TryRegister(padded, new BridgeIntraBlockGuard.State()).Reason);

                // Admission refuses it on every path that inserts.
                Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(padded, TransactionData.GetPool(), out var refused));
                Assert.StartsWith(BridgeIntraBlockGuard.UnreadableAllocationsPrefix, refused);
                Assert.False(await TransactionData.AddToPool(padded));
                Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == padded.Hash));

                // One already in the pool (taken before this rule) is dropped at once; the plain refund is proposed.
                TransactionData.GetPool().InsertSafe(padded);
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(plain, TransactionData.GetPool(), out var admitted), admitted);
                var proposed = await TransactionData.ProcessTxPool();
                Assert.Equal(plain.Hash, Assert.Single(proposed).Hash);
                Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == padded.Hash));

                // Below the height no block refuses it for this, and neither does the pool.
                Globals.BridgeAllocationsDrawnHeight = Tip + 2;
                Assert.Null(BridgeIntraBlockGuard.UnreadableAllocationsRefusal(padded));
            }
            finally
            {
                Globals.BridgeAllocationsDrawnHeight = priorDrawn;
                BaseBridgeService.ContractAddress = priorContract;
                BaseBridgeService.BurnEventsForTests = priorEvents;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }

        /// <summary>
        /// A refund draws on no lock, but the block's guard claims the locks its Allocations or LockId name, so a refund naming
        /// other holders' locks kept the exits that draw on them out of its block. The mempool refuses such a refund on every
        /// path that inserts, and the builder drops one already pooled; a block that carries one is judged as before.
        /// </summary>
        [Fact]
        public async Task ARefundNamingLocks_IsRefusedAtAdmission_AndDroppedFromThePool_ABlockJudgesItAsBefore()
        {
            var priorDrawn = Globals.BridgeAllocationsDrawnHeight;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorEvents = BaseBridgeService.BurnEventsForTests;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeAllocationsDrawnHeight = Tip + 1;
                var burn = NewBurn();
                BaseBridgeService.ContractAddress = "0x" + new string('d', 40);
                var onBase = new BaseBridgeService.BurnEventInfo { AmountSats = BelowSmallestExit, Destination = BtcDest, Burner = Burner };
                BaseBridgeService.BurnEventsForTests = (id, vfx) => id == burn && !vfx ? (true, onBase, "") : (false, null, "No matching burn event emitted by the bridge contract");

                var plain = Refund(burn, BelowSmallestExit);
                VfxTx Naming(string field, JToken value)
                {
                    var data = JObject.Parse(plain.Data!);
                    data[field] = value;
                    var tx = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, data, free: true);
                    tx.TransactionRating = TransactionRating.A;
                    return tx;
                }
                plain.TransactionRating = TransactionRating.A;
                var byAllocation = Naming("Allocations", JArray.FromObject(new[] { new PoolUnlockAllocation { LockId = "someone-elses-lock", SmartContractUID = "vault:1", UnlockAmount = 0.004M } }));
                var byLockId = Naming("LockId", "someone-elses-lock");
                var byEmptyField = Naming("Allocations", new JArray());

                foreach (var namesLocks in new[] { byAllocation, byLockId, byEmptyField })
                {
                    // Its own rules pass it, in a block too, and the block's guard still claims what it names: unchanged.
                    var (ok, why) = await TransactionValidatorService.VerifyTX(namesLocks);
                    Assert.True(ok, why);
                    Assert.True((await Verify(namesLocks, Tip + 1)).Ok);
                    Assert.True(BridgeIntraBlockGuard.TryRegister(namesLocks, new BridgeIntraBlockGuard.State()).Ok);

                    // Admission refuses it on every path that inserts.
                    Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(namesLocks, TransactionData.GetPool(), out var refused));
                    Assert.StartsWith(BridgeIntraBlockGuard.RefundNamesLocksPrefix, refused);
                    Assert.False(await TransactionData.AddToPool(namesLocks));
                    Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == namesLocks.Hash));
                }

                // The claim it would make: an exit drawing on the lock it names is kept out of the same block.
                var block = new BridgeIntraBlockGuard.State();
                Assert.True(BridgeIntraBlockGuard.TryRegister(byLockId, block).Ok);
                Assert.Contains("someone-elses-lock", block.LockIds);

                // One already in the pool (taken before this rule) is dropped by the builder; the plain refund is proposed.
                TransactionData.GetPool().InsertSafe(byLockId);
                Assert.Null(BridgeIntraBlockGuard.NamesLockItDoesNotDrawRefusal(plain));
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(plain, TransactionData.GetPool(), out var admitted), admitted);
                var proposed = await TransactionData.ProcessTxPool();
                Assert.Equal(plain.Hash, Assert.Single(proposed).Hash);
                Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == byLockId.Hash));
            }
            finally
            {
                Globals.BridgeAllocationsDrawnHeight = priorDrawn;
                BaseBridgeService.ContractAddress = priorContract;
                BaseBridgeService.BurnEventsForTests = priorEvents;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }

        /// <summary>
        /// A pool unlock draws on its allocations and its rules do not read an outer LockId, but the block's guard claims the
        /// lock one names; an exit to Bitcoin draws on its allocations too, and the guard claims its outer LockId as well. One
        /// that names a lock it does not draw on is refused by the mempool on every insert path and dropped by the builder;
        /// a block that carries one is judged as before.
        /// </summary>
        [Fact]
        public async Task APoolUnlockOrExitNamingALockItDoesNotDraw_IsRefusedAtAdmission_AndDroppedFromThePool()
        {
            var priorBinding = Globals.BridgeBurnBindingHeight;
            var priorArray = Globals.BridgeAllocationsArrayHeight;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnBindingHeight = 1;
                Globals.BridgeAllocationsArrayHeight = 1; // the guard claims the outer LockId too, as on testnet and Marigold
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                var othersLock = await Lock(vault.Uid, 0.004M);           // the lock an honest exit would draw on

                var plain = VotedPoolUnlock(Minter, (lockId, vault.Uid, 0.002M));
                var data = JObject.Parse(plain.Data!);
                data["LockId"] = othersLock;
                var naming = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, data, free: true);
                plain.TransactionRating = naming.TransactionRating = TransactionRating.A;

                // Its own rules pass it, in a block too, and the block's guard claims the lock it names: unchanged.
                var (ok, why) = await TransactionValidatorService.VerifyTX(naming);
                Assert.True(ok, why);
                Assert.True((await Verify(naming, Tip + 1)).Ok);
                var block = new BridgeIntraBlockGuard.State();
                Assert.True(BridgeIntraBlockGuard.TryRegister(naming, block).Ok);
                var exit = VotedExit((othersLock, vault.Uid, 0.002M));
                Assert.StartsWith("Bridge lock", BridgeIntraBlockGuard.TryRegister(exit, block).Reason); // the honest exit is kept out

                // Admission refuses it on every path that inserts.
                Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(naming, TransactionData.GetPool(), out var refused));
                Assert.StartsWith(BridgeIntraBlockGuard.NamesLockItDoesNotDrawPrefix, refused);
                Assert.False(await TransactionData.AddToPool(naming));
                Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == naming.Hash));

                // One already in the pool is dropped by the builder; the plain unlock is proposed.
                TransactionData.GetPool().InsertSafe(naming);
                Assert.Null(BridgeIntraBlockGuard.NamesLockItDoesNotDrawRefusal(plain));
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(plain, TransactionData.GetPool(), out var admitted), admitted);
                var proposed = await TransactionData.ProcessTxPool();
                Assert.Contains(proposed, t => t.Hash == plain.Hash);
                Assert.DoesNotContain(proposed, t => t.Hash == naming.Hash);
                Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == naming.Hash));

                // An exit whose outer LockId is one of its allocations' (its builder writes the first) is not refused for
                // it; one whose outer LockId names another lock is.
                Assert.Null(BridgeIntraBlockGuard.NamesLockItDoesNotDrawRefusal(exit));
                var exitData = JObject.Parse(exit.Data!);
                exitData["LockId"] = lockId;
                var exitNaming = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, exitData, free: true);
                Assert.True((await Verify(exitNaming, Tip + 1)).Ok);                     // a block takes it, as before
                Assert.StartsWith(BridgeIntraBlockGuard.NamesLockItDoesNotDrawPrefix, MempoolEvictionUtility.SenderLimitRefusal(exitNaming));
                Assert.Null(MempoolEvictionUtility.SenderLimitRefusal(exit));

                // An exit as the caster's own builder makes it is sent and taken into the pool.
                var built = await AsTheHandler(async () =>
                {
                    var burn = NewBurn();
                    var now = TimeUtil.GetTime();
                    BaseBridgeService.BurnEventsForTests = (_, vfx) => vfx
                        ? (false, null, "No matching burn event emitted by the bridge contract")
                        : (true, new BaseBridgeService.BurnEventInfo { AmountSats = 200_000, Destination = BtcDest, Burner = Burner }, "");
                    var votes = Signers.Select(v => new CasterConsensusVote
                    {
                        CasterAddress = v.Address, BaseBurnTxHash = burn, BurnType = "BTC_EXIT", Timestamp = now,
                        Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BridgeCasterConsensus.BuildBoundVoteMessage(burn, "BTC_EXIT", 200_000, BtcDest, now), v.Key, v.Pub),
                    }).ToList();
                    return await VBTCService.CreateBridgeExitToBTCTx(Caster.Address, 0.002M, BtcDest, burn,
                        new List<PoolUnlockAllocation> { new() { LockId = othersLock, SmartContractUID = vault.Uid, UnlockAmount = 0.002M } }, null, votes);
                });
                Assert.True(built.Success, built.TxHashOrError);
                var builtExit = TransactionData.GetPool().FindOne(t => t.Hash == built.TxHashOrError);
                Assert.NotNull(builtExit);
                Assert.Null(BridgeIntraBlockGuard.NamesLockItDoesNotDrawRefusal(builtExit));

                // A bridge unlock draws on its LockId: one carrying Allocations is refused by the pool, one without is not.
                var unlockData = new JObject { ["Function"] = "VBTCBridgeUnlock()", ["ContractUID"] = vault.Uid, ["LockId"] = lockId, ["Amount"] = 0.001M, ["AmountSats"] = 100_000L };
                Assert.Null(BridgeIntraBlockGuard.NamesLockItDoesNotDrawRefusal(SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_UNLOCK, unlockData, free: true)));
                unlockData["Allocations"] = JArray.FromObject(new[] { new PoolUnlockAllocation { LockId = othersLock, SmartContractUID = vault.Uid, UnlockAmount = 0.001M } });
                Assert.StartsWith(BridgeIntraBlockGuard.NamesLockItDoesNotDrawPrefix,
                    MempoolEvictionUtility.SenderLimitRefusal(SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_UNLOCK, unlockData, free: true)));
            }
            finally
            {
                Globals.BridgeBurnBindingHeight = priorBinding;
                Globals.BridgeAllocationsArrayHeight = priorArray;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }

        /// <summary>
        /// A node that is out of memory as it reads the allocations does not take a pool unlock for one it cannot read: it stays in the pool, whether
        /// or not what the producer reads of it was read before, and is proposed for the next block.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task APoolUnlockReadWhileThisNodeIsOutOfMemory_StaysInThePool_AndIsProposedAfter(bool readBefore)
        {
            var prior = (Globals.BridgeBurnBindingHeight, Globals.BridgeAllocationsArrayHeight, Globals.BridgeAllocationsDrawnHeight);
            try
            {
                await Start();
                SeatTheCommittee();
                (Globals.BridgeBurnBindingHeight, Globals.BridgeAllocationsArrayHeight, Globals.BridgeAllocationsDrawnHeight) = (1, 1, 1);
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var unlock = VotedPoolUnlock(Minter, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.002M));
                unlock.TransactionRating = TransactionRating.A;
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(unlock, TransactionData.GetPool(), out var refused), refused);
                if (!readBefore) CandidateFacts.ForgetAllForTests();
                Assert.Equal(readBefore, CandidateFacts.Holds(unlock.Hash));

                var proposed = new List<VfxTx>();
                var failed = await RawSendWaitingOverspendTests.OutOfMemoryIn("UnreadableAllocations", async () => proposed = await TransactionData.ProcessTxPool());
                Assert.True(failed > 0);
                Assert.Empty(proposed);
                Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == unlock.Hash));

                Assert.Equal(unlock.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash);
            }
            finally
            {
                (Globals.BridgeBurnBindingHeight, Globals.BridgeAllocationsArrayHeight, Globals.BridgeAllocationsDrawnHeight) = prior;
                TransactionData.GetPool().DeleteAllSafe();
                CandidateFacts.ForgetAllForTests();
            }
        }
    }
}
