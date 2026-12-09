using System;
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

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SeatRolesHeight a bridge lock is refused when it would take the Bitcoin locked for vBTC.b past one bitcoin for
    /// each seat in P (trust model of 3 December 2026, section 7). Nothing already locked is forced out, and a block's locks
    /// count together. Driven through VerifyTX (the local lock route, the raw route, peers and block validation) and through
    /// BridgeIntraBlockGuard (block validation and the producer's selection).
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeLockCeilingTests : IDisposable
    {
        private const long Height = 5_000;
        private const string Contract = "lockceiling:1";
        private const long Btc = 100_000_000L;

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorSeats = Globals.SeatPopulationHeight;
        private readonly long _priorRoles = Globals.SeatRolesHeight;
        private readonly long _priorPoint = Globals.SeatChangePointBlocks;
        private readonly PrivateKey _key;
        private readonly string _pub;
        private readonly string _holder;

        public BridgeLockCeilingTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"lockceiling_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();

            _key = new PrivateKey("secp256k1");
            _pub = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            _holder = AccountData.GetHumanAddress(_pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _holder, Balance = 100M, Nonce = 0 });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Contract,
                OwnerAddress = "xContractOwnerNotTheHolder00000001",
                ContractData = VbtcTestContracts.VbtcV2ContractData,
                SCStateTreiTokenizationTXes = new() { new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = _holder, Amount = 5.0M } },
            });
            Globals.LastBlock = new Block { Height = Height };
            Globals.SeatPopulationHeight = 100;
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatRolesHeight = Height;
            Seats(2);                    // the set taken at 5,000 is in force from 5,001: a ceiling of 2 BTC
            Locked("old-1", 150_000_000);
        }

        public void Dispose()
        {
            Globals.SeatPopulationHeight = _priorSeats;
            Globals.SeatRolesHeight = _priorRoles;
            Globals.SeatChangePointBlocks = _priorPoint;
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Seats(int n, long changePoint = Height) =>
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
            {
                ChangePointHeight = changePoint,
                Members = Enumerable.Range(0, n).Select(i => $"xSeat{i:D3}").ToList(),
            });

        private static void Locked(string id, long sats, long drawn = 0, bool unlocked = false, bool blacklisted = false) =>
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState
            {
                LockId = id, SmartContractUID = "lockceiling:other", OwnerAddress = "xSomeoneElse", Amount = sats / (decimal)Btc, AmountSats = sats,
                UnlockedAmount = drawn / (decimal)Btc, UnlockedAmountSats = drawn, IsUnlocked = unlocked, IsBlacklisted = blacklisted,
                EvmDestination = "0x" + new string('2', 40), LockTimestamp = 1,
            });

        private Transaction Lock(long sats)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _holder, ToAddress = _holder, Amount = 0.0M, Fee = 0.00001M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeLock()", ContractUID = Contract, LockId = Guid.NewGuid().ToString("N"),
                    Amount = sats / (decimal)Btc, AmountSats = sats, EvmDestination = "0x" + new string('1', 40),
                }),
            };
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, _key, _pub);
            return tx;
        }

        private static Task<(bool, string)> InBlock(Transaction tx, long height) =>
            TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, height);

        [Fact]
        public async Task ALock_IsTakenUpToOneBitcoinASeat_AndRefusedPastIt_InBlocksAndAtAdmission()
        {
            Assert.Equal(2 * Btc, BridgeLockCeiling.CeilingSats(Height + 1));
            Assert.Equal(150_000_000, BridgeLockCeiling.LockedSats());

            var (fits, fitsWhy) = await InBlock(Lock(50_000_000), Height + 1);          // 1.5 + 0.5 = 2: at the ceiling
            Assert.True(fits, fitsWhy);
            var (over, overWhy) = await InBlock(Lock(50_000_001), Height + 1);
            Assert.False(over);
            Assert.Contains(BridgeLockCeiling.CeilingPrefix, overWhy);

            var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(Lock(60_000_000)); // the next block is 5,001
            Assert.False(admitted);
            Assert.Contains(BridgeLockCeiling.CeilingPrefix, admittedWhy);
        }

        [Fact]
        public async Task BelowSeatRolesHeight_ALockIsJudgedAsBefore()
        {
            Globals.SeatRolesHeight = Height + 2;
            var (ok, why) = await InBlock(Lock(90_000_000), Height + 1);
            Assert.True(ok, why);
        }

        [Fact]
        public void TheLocksOfOneBlock_CountTogether_InBlockValidationAndTheProducersSelection()
        {
            var state = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock(30_000_000), state, Height + 1).Ok);
            var second = BridgeIntraBlockGuard.TryRegister(Lock(30_000_000), state, Height + 1);
            Assert.False(second.Ok);                                                        // 1.5 + 0.3 + 0.3 > 2
            Assert.Contains(BridgeLockCeiling.CeilingPrefix, second.Reason);
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock(20_000_000), state, Height + 1).Ok); // 1.5 + 0.3 + 0.2 = 2

            // The producer's pool passes no height: the block it builds is the next one.
            var pool = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock(50_000_000), pool).Ok);
            Assert.False(BridgeIntraBlockGuard.TryRegister(Lock(1), pool).Ok);
        }

        [Fact]
        public void WhatIsLocked_IsWhatStillBacksVbtcB_BlacklistedLocksIncluded()
        {
            Locked("drawn", 100_000_000, drawn: 60_000_000);   // 0.4 still locked
            Locked("gone", 500_000_000, unlocked: true);       // fully unlocked: nothing
            Locked("black", 10_000_000, blacklisted: true);    // still Bitcoin behind vBTC.b
            Assert.Equal(150_000_000 + 40_000_000 + 10_000_000, BridgeLockCeiling.LockedSats());
        }

        [Fact]
        public async Task APoolAlreadyAboveTheCeiling_IsNotForcedOut_OnlyNewLocksWait()
        {
            Seats(1);                                          // P fell to one seat: the ceiling is 1 BTC, 1.5 is locked
            Assert.Equal(150_000_000, BridgeLockCeiling.LockedSats());
            var (ok, why) = await InBlock(Lock(25_186), Height + 1);
            Assert.False(ok);
            Assert.Contains(BridgeLockCeiling.CeilingPrefix, why);
            Assert.Equal(150_000_000, BridgeLockCeiling.LockedSats());
        }

        [Fact]
        public async Task WithNoSeatsInForce_FromTheHeight_NoLockIsTaken()
        {
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).DeleteAll();
            var (ok, why) = await InBlock(Lock(25_186), Height + 1);
            Assert.False(ok);
            Assert.Contains(BridgeLockCeiling.CeilingPrefix, why);
        }
    }
}
