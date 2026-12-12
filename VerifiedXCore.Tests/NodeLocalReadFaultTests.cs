using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A read this node cannot make (its store faulted, closed or holding a row that no longer reads; its contract
    /// decompiler failing for a moment) is a fault of this node, not an answer to a rule. The bridge's stores throw such a
    /// fault instead of answering "nothing recorded" or "the seed committee", the bridge writers flag a block whose write
    /// failed, and a decompile failure taken as "not a vault" is held for a while and then asked again, never kept for the
    /// life of the process. What a transaction or a contract's own code makes fail is still a refusal or "not a vault".
    /// </summary>
    [Collection("DbContextSequential")]
    public class NodeLocalReadFaultTests : IDisposable
    {
        private const string Burn = "0x3333333333333333333333333333333333333333333333333333333333333333";
        private const string Sc = "sc-read-fault";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly long _priorFailedAt = StateData.BlockStartFailedAtHeight;
        private readonly long _priorGate = Globals.BridgeIntraBlockGuardHeight;
        private readonly Func<long> _priorClock = VBTCService.DecompileClockMs;
        private long _nowMs = 1_000_000;

        public NodeLocalReadFaultTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"nlrf_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            CasterMembershipStore.InvalidateCache();
            StateData.BlockStartFailedAtHeight = -1;
            VBTCService.DecompileClockMs = () => _nowMs;
        }

        public void Dispose()
        {
            SmartContractMain.DecompileForTests = null;
            VBTCService.DecompileClockMs = _priorClock;
            Globals.BridgeIntraBlockGuardHeight = _priorGate;
            StateData.BlockStartFailedAtHeight = _priorFailedAt;
            StateWriteContext.Clear();
            CasterMembershipStore.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static LiteDB.LiteDatabase Broken()
        {
            var broken = new LiteDB.LiteDatabase(new MemoryStream());
            broken.Dispose();
            return broken;
        }

        private static string NewVaultBody(string uid) => VbtcTestContracts.VaultContractData(uid, "xMinter",
            FrostDkgAttestation.DeriveTaprootAddress(Convert.ToHexString(new NBitcoin.Key().PubKey.ToBytes()[1..]).ToLowerInvariant(), NBitcoin.Network.Main)!);

        // ── Decompile faults ────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void AVaultWhoseDecompileFailsBriefly_IsAVaultAgain_OnceTheHoldLapses()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = NewVaultBody(uid);
            var vault = new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, OwnerAddress = "xMinter", MinterAddress = "xMinter" };

            // A fault of a few milliseconds, of a kind code could also cause (running out of memory): three calls fail.
            SmartContractMain.DecompileForTests = text => { if (text == body) throw new OutOfMemoryException(); };
            for (var i = 0; i < 3; i++)
            {
                Assert.False(VBTCService.IsVbtcV2Contract(vault));
                Assert.Null(VBTCChainView.FromState(vault));
            }
            SmartContractMain.DecompileForTests = null;

            // The failure is held a while (code that always fails is not decompiled on every call) ...
            _nowMs += VBTCService.DecompileFailureHoldMs / 2;
            Assert.False(VBTCService.IsVbtcV2Contract(vault));

            // ... and then asked again: the vault is a vault, as on every other node, without a restart.
            _nowMs += VBTCService.DecompileFailureHoldMs + 1;
            Assert.True(VBTCService.IsVbtcV2Contract(vault));
            Assert.NotNull(VBTCChainView.FromState(vault));
            Assert.True(VBTCService.IsVbtcV2Contract(vault));
        }

        [Fact]
        public void CodeThatNeverDecompiles_IsNoVault_AndIsDecompiledAtMostThreeTimesAHold()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = NewVaultBody(uid);
            var contract = new SmartContractStateTrei { SmartContractUID = uid, ContractData = body };
            var runs = 0;
            SmartContractMain.DecompileForTests = text => { if (text == body) { runs++; throw new FormatException("not base64"); } };

            for (var i = 0; i < 10; i++)
                Assert.False(VBTCService.IsVbtcV2Contract(contract));
            Assert.Equal(3, runs);

            _nowMs += VBTCService.DecompileFailureHoldMs + 1;
            for (var i = 0; i < 10; i++)
                Assert.False(VBTCService.IsVbtcV2Contract(contract));
            Assert.Equal(6, runs);
        }

        [Fact]
        public void AFailureSpreadOverMoreThanAHold_IsNeverSettled()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = NewVaultBody(uid);
            var contract = new SmartContractStateTrei { SmartContractUID = uid, ContractData = body };
            var runs = 0;
            SmartContractMain.DecompileForTests = text => { if (text == body) { runs++; throw new FormatException("not base64"); } };

            // Failures further apart than a hold do not add up: each is asked again at once.
            for (var i = 0; i < 5; i++)
            {
                Assert.False(VBTCService.IsVbtcV2Contract(contract));
                _nowMs += VBTCService.DecompileFailureHoldMs + 1;
            }
            Assert.Equal(5, runs);
        }

        // ── Bridge store reads ──────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void AMembershipStoreThatCannotBeRead_IsAFaultOfThisNode_NotTheSeedCommittee()
        {
            // Healthy and holding no record: the seeds govern, as before.
            Assert.True(BridgeCasterConsensus.SeedCommitteeForNetwork(Globals.IsTestNet).SetEquals(BridgeCasterConsensus.GetCommitteeForHeight(100)));

            var config = DbContext.DB_Config;
            try
            {
                DbContext.DB_Config = Broken();
                CasterMembershipStore.InvalidateCache();
                Assert.Throws<NodeStateFaultException>(() => BridgeCasterConsensus.GetCommitteeForHeight(100));
                Assert.Throws<NodeStateFaultException>(() => BridgeCasterConsensus.CountingCommitteeForHeight(100));
            }
            finally
            {
                DbContext.DB_Config = config;
                CasterMembershipStore.InvalidateCache();
            }
        }

        [Fact]
        public void RedemptionAndRefundStoresThatCannotBeRead_AreAFaultOfThisNode_NeverUnused()
        {
            Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(Burn, "POOL_UNLOCK", "vfx-tx", 10));
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(Burn));
            Assert.True(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(Burn));
            const string other = "0x4444444444444444444444444444444444444444444444444444444444444444";
            Assert.False(VBTCBridgeConsumedBurn.IsConsumed(other));
            Assert.False(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(other));
            Assert.False(VBTCBridgeRefundState.IsBurnRefunded(other));
            Assert.Null(VBTCBridgeRefundState.Get(other));
            Assert.Null(VBTCBridgeBtcExitState.GetByBurnHash(other));

            var store = DbContext.DB_VBTCWithdrawalRequests;
            try
            {
                DbContext.DB_VBTCWithdrawalRequests = Broken();
                Assert.Throws<NodeStateFaultException>(() => VBTCBridgeConsumedBurn.IsConsumed(Burn));
                Assert.Throws<NodeStateFaultException>(() => VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(Burn));
                Assert.Throws<NodeStateFaultException>(() => VBTCBridgeRefundState.IsBurnRefunded(Burn));
                Assert.Throws<NodeStateFaultException>(() => VBTCBridgeRefundState.Get(Burn));
                Assert.Throws<NodeStateFaultException>(() => VBTCBridgeBtcExitState.GetByBurnHash(Burn));
                Assert.Throws<NodeStateFaultException>(() => VBTCBridgeBtcExitState.DeleteFailedRecord(Burn));
            }
            finally { DbContext.DB_VBTCWithdrawalRequests = store; }
        }

        /// <summary>
        /// What a transaction names is looked up in these stores, and a lookup a transaction's own data could make fail would
        /// be a "fault" on every node: a block carrying it would never be judged. Any id, however long or odd, is answered.
        /// </summary>
        [Fact]
        public void AnyIdATransactionNames_IsAnswered_NeverAFault()
        {
            foreach (var id in new[] { new string('a', 5000), "0x" + new string('f', 2000) + ":7", "\u0000\"'%;", " L1 " })
            {
                Assert.False(VBTCBridgeConsumedBurn.IsConsumed(id));
                Assert.False(VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(id));
                Assert.False(VBTCBridgeRefundState.IsBurnRefunded(id));
                Assert.Null(VBTCBridgeRefundState.Get(id));
                Assert.Null(VBTCBridgeBtcExitState.GetByBurnHash(id));
                Assert.Null(VBTCBridgeLockState.GetByLockId(id));
            }
        }

        private static Transaction PoolUnlockTx(long height)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = "xCaster", ToAddress = "xCaster", Amount = 0M, Fee = 0M, Nonce = 0, Height = height,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgePoolUnlock()", TotalAmount = 0.3M, TotalAmountSats = 30_000_000L, VfxDestinationAddress = "xDestination",
                    ExitBurnTxHash = Burn, Allocations = new[] { new { LockId = "L1", SmartContractUID = Sc, UnlockAmount = 0.3M } },
                }),
            };
            tx.Build();
            return tx;
        }

        private static void ApplyPrivate(string method, Transaction tx)
        {
            var m = typeof(StateData).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(m);
            m!.Invoke(null, new object[] { tx });
        }

        [Fact]
        public void APoolUnlockWhoseBurnCannotBeMarkedRedeemed_FlagsTheBlock_AndCreditsNothing()
        {
            Globals.BridgeIntraBlockGuardHeight = 1;
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Sc, OwnerAddress = "xOwner",
                SCStateTreiTokenizationTXes = new() { new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xOwner", Amount = 1.0M } },
            });
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState
            {
                LockId = "L1", SmartContractUID = Sc, OwnerAddress = "xLocker", Amount = 0.5M, AmountSats = 50_000_000, EvmDestination = "0xabc", LockTxHash = "lock-tx", LockTimestamp = 1,
            });

            var store = DbContext.DB_VBTCWithdrawalRequests;
            try
            {
                DbContext.DB_VBTCWithdrawalRequests = Broken();
                ApplyPrivate("ApplyVBTCBridgePoolUnlock", PoolUnlockTx(40));
            }
            finally { DbContext.DB_VBTCWithdrawalRequests = store; }
            Assert.Equal(40, StateData.BlockStartFailedAtHeight);
            Assert.False(VBTCBridgeConsumedBurn.IsConsumed(Burn));
            Assert.Equal(0.5M, VBTCBridgeLockState.GetByLockId("L1")!.RemainingAmount);

            // With the store healthy the same unlock credits and redeems the burn, and nothing is flagged.
            StateData.BlockStartFailedAtHeight = -1;
            ApplyPrivate("ApplyVBTCBridgePoolUnlock", PoolUnlockTx(41));
            Assert.Equal(-1, StateData.BlockStartFailedAtHeight);
            Assert.True(VBTCBridgeConsumedBurn.IsConsumed(Burn));
            Assert.Equal(0.2M, VBTCBridgeLockState.GetByLockId("L1")!.RemainingAmount);
        }

        private static Transaction CompletionTx(string data, long height)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = "xCaster", ToAddress = "xCaster", Amount = 0M, Fee = 0M, Nonce = 0, Height = height,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, Data = data,
            };
            tx.Build();
            return tx;
        }

        [Fact]
        public void AnExitWhoseRecordedPlanDoesNotRead_IsAFaultOfThisNode_NotAnUnwatchedExit()
        {
            var completion = CompletionTx(JsonConvert.SerializeObject(new { BaseBurnTxHash = Burn, BtcTxHash = "btc-tx" }), 50);
            VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState
            {
                BaseBurnTxHash = Burn, LockId = "L1", SmartContractUID = Sc, Amount = 0.3M, AmountSats = 30_000_000,
                AllocationsJson = "[{\"LockId\":\"L1\",", // a row damaged on this node
            });

            // Validation: not "not refused here".
            Assert.Throws<NodeStateFaultException>(() => VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitRefusal(completion));

            // Apply: the step fails and the block is flagged; the exit is not marked complete.
            ApplyPrivate("ApplyVBTCBridgeExitToBTCComplete", completion);
            Assert.Equal(50, StateData.BlockStartFailedAtHeight);
            Assert.False(VBTCBridgeBtcExitState.GetByBurnHash(Burn)!.IsComplete);

            // A plan that reads, on a vault nobody watches: not refused here, and completed by its transaction.
            var exit = VBTCBridgeBtcExitState.GetByBurnHash(Burn)!;
            exit.AllocationsJson = JsonConvert.SerializeObject(new List<PoolUnlockAllocation> { new() { LockId = "L1", SmartContractUID = Sc, UnlockAmount = 0.3M } });
            Assert.True(VBTCBridgeBtcExitState.GetCollection().Update(exit));
            StateData.BlockStartFailedAtHeight = -1;
            Assert.Null(VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitRefusal(completion));
            ApplyPrivate("ApplyVBTCBridgeExitToBTCComplete", completion);
            Assert.Equal(-1, StateData.BlockStartFailedAtHeight);
            Assert.True(VBTCBridgeBtcExitState.GetByBurnHash(Burn)!.IsComplete);

            // What the transaction itself says that cannot be read is still refused.
            Assert.NotNull(VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitRefusal(CompletionTx("{\"BaseBurnTxHash\":", 51)));
        }
    }
}
