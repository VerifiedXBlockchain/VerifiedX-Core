using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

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

        [Fact]
        public void FromTheHeight_ASecondLockOfOneIdInABlock_IsRefused_InBlockValidationAndTheProducersSelection()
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
}
