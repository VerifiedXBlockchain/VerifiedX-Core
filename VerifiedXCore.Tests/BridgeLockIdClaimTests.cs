using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A bridge lock is stored under the id its sender chose. From Globals.BridgeLockIdClaimHeight the locks of one block
    /// name distinct ids, compared as the lock store compares them (BridgeIntraBlockGuard, in block validation and the
    /// producer's selection), so a second lock of an id is never applied as a success that stores and debits nothing. And
    /// the wallet takes a stored lock for its own only when its own address locked it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeLockIdClaimTests : IDisposable
    {
        private const long Height = 5_000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorClaim = Globals.BridgeLockIdClaimHeight;

        public BridgeLockIdClaimTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"lockidclaim_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Height };
            Globals.BridgeLockIdClaimHeight = Height + 1;
        }

        public void Dispose()
        {
            Globals.BridgeLockIdClaimHeight = _priorClaim;
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Transaction Lock(string lockId, string from = "xHolderOfTheLock000000000000000001", long sats = 30_000) => new()
        {
            Hash = Guid.NewGuid().ToString("N"), FromAddress = from, ToAddress = from, Timestamp = 1,
            TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
            Data = JsonConvert.SerializeObject(new
            {
                Function = "VBTCBridgeLock()", ContractUID = "vault:1", LockId = lockId, Amount = sats / 100_000_000M, AmountSats = sats,
                EvmDestination = "0x" + new string('1', 40),
            }),
        };

        /// <summary>The guard both block validation and the producer's selection offer each bridge lock (driven through them below).</summary>
        [Fact]
        public void FromTheHeight_TheGuardRefusesASecondLockOfOneIdInABlock_WhateverItsCase()
        {
            var block = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock("lock-a"), block, Height + 1).Ok);
            var copy = BridgeIntraBlockGuard.TryRegister(Lock("lock-a", from: "xSomeoneElse0000000000000000000002"), block, Height + 1);
            Assert.False(copy.Ok);
            Assert.StartsWith(BridgeIntraBlockGuard.LockIdClaimedPrefix, copy.Reason);
            // The store finds a lock whatever the case of its id, so the guard compares ids so too.
            Assert.False(BridgeIntraBlockGuard.TryRegister(Lock("LOCK-A"), block, Height + 1).Ok);
            Assert.False(BridgeIntraBlockGuard.TryRegister(Lock(" lock-a "), block, Height + 1).Ok);
            // Another id in the same block is taken.
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock("lock-b"), block, Height + 1).Ok);

            // The producer's pool passes no height: the block it builds is the next one.
            var pool = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock("lock-c"), pool).Ok);
            Assert.False(BridgeIntraBlockGuard.TryRegister(Lock("lock-c"), pool).Ok);
        }

        [Fact]
        public void BelowTheHeight_TwoLocksOfOneIdInABlock_PassTheGuardAsBefore()
        {
            var block = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock("lock-a"), block, Height).Ok);
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock("lock-a"), block, Height).Ok);
        }

        /// <summary>
        /// The refusal is the producer's fault, not a sign that this node's state is damaged: it does not send the node to a
        /// snapshot restore (BlockValidatorService.IsStateCorruptionSignal).
        /// </summary>
        [Fact]
        public void ASecondLockOfOneIdInABlock_IsNotTakenForDamageToThisNodesState()
        {
            var block = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock("lock-a"), block, Height + 1).Ok);
            var copy = BridgeIntraBlockGuard.TryRegister(Lock("lock-a"), block, Height + 1);
            Assert.StartsWith(BridgeIntraBlockGuard.LockIdClaimedPrefix, copy.Reason);
            Assert.False(BlockValidatorService.IsStateCorruptionSignal(copy.Reason));
            Assert.False(BlockValidatorService.IsStateCorruptionSignal(BridgeIntraBlockGuard.LockIdClaimedPrefix));
        }

        private const string Vault = "lockidclaim:1";

        /// <summary>A holder with VFX and vBTC on <see cref="Vault"/>, and a signed bridge lock of its vBTC under <paramref name="lockId"/>.</summary>
        private static VfxTx SignedLock(string lockId, out string holder)
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            holder = AccountData.GetHumanAddress(pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder, Balance = 100M, Nonce = 0 });
            var contract = SmartContractStateTrei.GetSmartContractState(Vault) ?? new SmartContractStateTrei
            {
                SmartContractUID = Vault, OwnerAddress = "xContractOwnerNotAHolder000000001", ContractData = VbtcTestContracts.VbtcV2ContractData,
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX>(),
            };
            contract.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = holder, Amount = 1.0M });
            if (SmartContractStateTrei.GetSmartContractState(Vault) == null) SmartContractStateTrei.SaveSmartContract(contract);
            else SmartContractStateTrei.UpdateSmartContract(contract);
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = holder, ToAddress = holder, Amount = 0.0M, Fee = 0.00001M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeLock()", ContractUID = Vault, LockId = lockId, Amount = 0.0003M, AmountSats = 30_000,
                    EvmDestination = "0x" + new string('1', 40),
                }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, key, pub);
            tx.TransactionRating = TransactionRating.A; // as the pool rates it on admission: the producer reads rated entries
            return tx;
        }

        /// <summary>
        /// Driven through ProcessTxPool: from the height the producer proposes one lock of an id, whatever the case of the
        /// other's, and leaves the other in the pool; below it, it proposes both as before.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_TheProducerProposesOneLockOfAnId_AndBelowItBoth()
        {
            var first = SignedLock("lock-a", out _);
            var second = SignedLock("LOCK-A", out _);
            Assert.True((await TransactionValidatorService.VerifyTX(first)).Item1);
            Assert.True((await TransactionValidatorService.VerifyTX(second)).Item1); // each alone is a valid lock
            TransactionData.GetPool().InsertSafe(first);
            TransactionData.GetPool().InsertSafe(second);

            var proposed = await TransactionData.ProcessTxPool();
            Assert.Single(proposed.Where(x => x.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK));
            var pooled = TransactionData.GetPool().FindAll().Select(x => x.Hash).ToHashSet();
            Assert.Contains(first.Hash, pooled);
            Assert.Contains(second.Hash, pooled);                              // left for a later block, not deleted

            Globals.BridgeLockIdClaimHeight = Height + 2;
            CandidateFacts.ForgetAllForTests(); CandidateFacts.ReadRuleHeights(); // a node's rule heights are set before it reads its pool: the facts read under the old height go
            var below = await TransactionData.ProcessTxPool();
            Assert.Equal(2, below.Count(x => x.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK));
        }

        /// <summary>A producer that replaces a selected lock gives back the id it claimed.</summary>
        [Fact]
        public void AReplacedLock_GivesBackItsId()
        {
            var pool = new BridgeIntraBlockGuard.State();
            var replaced = Lock("lock-a");
            Assert.True(BridgeIntraBlockGuard.TryRegister(replaced, pool, Height + 1).Ok);
            Assert.False(BridgeIntraBlockGuard.TryRegister(Lock("lock-a"), pool, Height + 1).Ok);
            BridgeIntraBlockGuard.Release(replaced, pool);
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock("lock-a"), pool, Height + 1).Ok);
        }

        [Fact]
        public async Task TheWallet_TakesAStoredLockForItsOwn_OnlyWhenItsOwnAddressLockedIt()
        {
            const string owner = "xHolderOfTheLock000000000000000001";
            var mine = Lock("lock-mine", owner);
            Assert.Equal(VBTCBridgeLockState.LockInsert.Inserted,
                VBTCBridgeLockState.InsertFromLockTx(mine, "vault:1", "lock-mine", 0.0003M, 30_000, "0x" + new string('1', 40), Height));
            Assert.True(await VBTCService.WaitForBridgeLockInStateAsync("lock-mine", owner, 2_000));

            // Another holder's transaction took the id first: not this wallet's lock, and it does not wait the timeout out.
            var theirs = Lock("lock-taken", "xSomeoneElse0000000000000000000002");
            Assert.Equal(VBTCBridgeLockState.LockInsert.Inserted,
                VBTCBridgeLockState.InsertFromLockTx(theirs, "vault:1", "lock-taken", 0.0003M, 30_000, "0x" + new string('2', 40), Height));
            var clock = Stopwatch.StartNew();
            Assert.False(await VBTCService.WaitForBridgeLockInStateAsync("lock-taken", owner, 30_000));
            Assert.True(clock.ElapsedMilliseconds < 10_000, $"waited {clock.ElapsedMilliseconds} ms");
        }
    }

    /// <summary>
    /// Driven through BlockValidatorService.ValidateBlock: from Globals.BridgeLockIdClaimHeight a block whose bridge locks
    /// name one id twice (in any case) is refused and nothing of it is applied; below the height such a block is taken as
    /// before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeLockIdClaimBlockTests : MembershipChainTestBase
    {
        private const string LockVault = "lockidclaimblock:1";
        private readonly long _priorClaim = Globals.BridgeLockIdClaimHeight;

        public BridgeLockIdClaimBlockTests()
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = LockVault, OwnerAddress = "xContractOwnerNotAHolder000000001", ContractData = VbtcTestContracts.VbtcV2ContractData,
                SCStateTreiTokenizationTXes = Casters.Select(c => new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = c.Address, Amount = 1.0M }).ToList(),
            });
        }

        public override void Dispose()
        {
            Globals.BridgeLockIdClaimHeight = _priorClaim;
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;

        private static VfxTx LockBy(V holder, string lockId)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = holder.Address, ToAddress = holder.Address, Amount = 0.0M, Fee = 0.00001M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeLock()", ContractUID = LockVault, LockId = lockId, Amount = 0.0003M, AmountSats = 30_000,
                    EvmDestination = "0x" + new string('1', 40),
                }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, holder.Key, holder.Pub);
            return tx;
        }

        [Fact]
        public async Task FromTheHeight_ABlockWithTwoLocksOfOneId_IsRefused_AndBelowItIsTakenAsBefore()
        {
            await Start();
            Globals.BridgeLockIdClaimHeight = Tip + 1;
            var tip = Globals.LastBlock;
            var since = DateTime.UtcNow;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, LockBy(Casters[0], "lock-a"), LockBy(Casters[1], "LOCK-A"))), false));
            Assert.Equal(new[] { TxStep }, StepsSince(since));                 // refused for its transactions
            Assert.Same(tip, Globals.LastBlock);
            Assert.Null(VBTCBridgeLockState.GetByLockId("lock-a"));

            // One lock of each id: taken.
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, LockBy(Casters[0], "lock-b"), LockBy(Casters[1], "lock-c"))), false));
            Assert.Equal(tip.Height + 1, Tip);
            Assert.NotNull(VBTCBridgeLockState.GetByLockId("lock-b"));
            Assert.NotNull(VBTCBridgeLockState.GetByLockId("lock-c"));

            // Below the height two locks of one id pass the block's checks as before.
            Globals.BridgeLockIdClaimHeight = Tip + 2;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, LockBy(Casters[2], "lock-d"), LockBy(Casters[3], "LOCK-D"))), false));
            Assert.Equal(tip.Height + 2, Tip);
        }
    }
}
