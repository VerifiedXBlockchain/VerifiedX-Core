using System;
using System.Collections.Generic;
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
            tx.TransactionRating = TransactionRating.A; // as the pool rates it on admission: the producer reads rated entries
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

        /// <summary>
        /// The producer proposes the locks that fit and leaves the rest in the pool: a lock over the ceiling is not invalid,
        /// it fits once locks are drawn or the seats grow. Driven through ProcessTxPool.
        /// </summary>
        [Fact]
        public async Task TheProducer_ProposesTheLocksThatFit_AndKeepsTheRestInThePool()
        {
            var other = new PrivateKey("secp256k1");
            var otherPub = "04" + Convert.ToHexString(other.publicKey().toString()).ToLowerInvariant();
            var otherAddress = AccountData.GetHumanAddress(otherPub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = otherAddress, Balance = 100M, Nonce = 0 });
            var contract = SmartContractStateTrei.GetSmartContractState(Contract)!;
            contract.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = otherAddress, Amount = 5.0M });
            SmartContractStateTrei.UpdateSmartContract(contract);

            var first = Lock(30_000_000);                                 // 1.5 + 0.3 fits
            var second = LockFrom(other, otherPub, otherAddress, 30_000_000); // 1.5 + 0.3 + 0.3 does not
            TransactionData.GetPool().InsertSafe(first);
            TransactionData.GetPool().InsertSafe(second);

            var proposed = await TransactionData.ProcessTxPool();

            Assert.Single(proposed.Where(x => x.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK)); // never both: together they pass the ceiling
            var pooled = TransactionData.GetPool().FindAll().Select(x => x.Hash).ToHashSet();
            Assert.Contains(first.Hash, pooled);
            Assert.Contains(second.Hash, pooled);                          // left for a later block, not deleted
        }

        /// <summary>
        /// A lock the producer took and its closing passes then leave out gives back its room under the ceiling: the holder's
        /// vBTC transfer leaves too little for its lock beside it, so the lock is left out; another sender's lock, held for that
        /// room when its turn came, is offered again and proposed. Driven through ProcessTxPool; the turns are arranged so that
        /// the holder's lock comes first.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]  // with a block's worth of payments that fail their full check besides
        public async Task ALockTheClosingPassesLeaveOut_GivesBackItsRoomUnderTheCeiling(bool inARefill)
        {
            var priorTypeDefined = Globals.TypeDefinedFieldsHeight;
            Globals.TypeDefinedFieldsHeight = long.MaxValue;
            try
            {
                (PrivateKey Key, string Pub, string Address) NewSender(Func<string, bool> where)
                {
                    while (true)
                    {
                        var k = new PrivateKey("secp256k1");
                        var pub = "04" + Convert.ToHexString(k.publicKey().toString()).ToLowerInvariant();
                        var address = AccountData.GetHumanAddress(pub);
                        if (!where(address)) continue;
                        StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = 100M, Nonce = 0 });
                        return (k, pub, address);
                    }
                }
                var other = NewSender(_ => true);
                var contract = SmartContractStateTrei.GetSmartContractState(Contract)!;
                contract.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = other.Address, Amount = 5.0M });
                SmartContractStateTrei.UpdateSmartContract(contract);

                var now = TimeUtil.GetTime();
                // The holder's vBTC transfer leaves too little for its lock beside it: the closing passes leave the lock out.
                var holderTransfer = new Transaction
                {
                    Timestamp = now - 30, FromAddress = _holder, ToAddress = other.Address, Amount = 0.0M, Fee = 0.00001M, Nonce = 0,
                    TransactionType = TransactionType.VBTC_V2_TRANSFER,
                    Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = Contract, FromAddress = _holder, ToAddress = other.Address, Amount = 4.8M }),
                };
                holderTransfer.Build();
                holderTransfer.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(holderTransfer.Hash, _key, _pub);
                holderTransfer.TransactionRating = TransactionRating.A;
                var holderLock = LockFrom(_key, _pub, _holder, 50_000_000, nonce: 1, timestamp: now - 20); // 1.5 + 0.5: the ceiling
                // The other sender's lock is its second transaction of the contract, as the holder's is: the rest lane takes a
                // contract's rows a sender at a time, the first place to the sender this node saw first (the holder's rows are
                // put in the pool first).
                var otherTransfer = new Transaction
                {
                    Timestamp = now - 25, FromAddress = other.Address, ToAddress = _holder, Amount = 0.0M, Fee = 0.00001M, Nonce = 0,
                    TransactionType = TransactionType.VBTC_V2_TRANSFER,
                    Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = Contract, FromAddress = other.Address, ToAddress = _holder, Amount = 0.1M }),
                };
                otherTransfer.Build();
                otherTransfer.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(otherTransfer.Hash, other.Key, other.Pub);
                otherTransfer.TransactionRating = TransactionRating.A;
                var otherLock = LockFrom(other.Key, other.Pub, other.Address, 40_000_000, nonce: 1, timestamp: now - 10); // does not fit beside it
                foreach (var tx in new[] { holderTransfer, otherTransfer, holderLock, otherLock })
                    TransactionData.GetPool().InsertSafe(tx);
                var order = new VerifiedXCore.Utilities.MempoolSizeUtility.BlockCut(TransactionData.GetPool().FindAll().ToList(), Globals.LastBlock?.Hash)
                    .Order(VerifiedXCore.Utilities.MempoolSizeUtility.Lane.Rest).Select(t => t.Hash).ToList();
                Assert.True(order.IndexOf(holderLock.Hash) < order.IndexOf(otherLock.Hash), "the holder's lock comes first");
                if (inARefill)
                {
                    // Payments that fail their full check (a signature of nobody's), older than the rest, together the block's room
                    // but for the four, and one more, the second of one of their senders.
                    static long Size(Transaction t) => VerifiedXCore.Utilities.MempoolSizeUtility.CandidateBytes(t);
                    var four = new[] { holderTransfer, otherTransfer, holderLock }.Sum(t => Size(TransactionData.GetPool().FindOne(x => x.Hash == t.Hash)));
                    var failingSenders = Enumerable.Range(0, 35).Select(_ => NewSender(_ => true).Address).ToList();
                    Transaction Failing(int i, long timestamp, long size, int sender)
                    {
                        Transaction Build(int pad) => new()
                        {
                            Hash = $"failing{i:x56}", FromAddress = failingSenders[sender], ToAddress = other.Address, Amount = 1.0M, Fee = 0.00001M,
                            Nonce = 0, TransactionType = TransactionType.TX, TransactionRating = TransactionRating.A, Timestamp = timestamp, Signature = "s",
                            Data = JsonConvert.SerializeObject(new { Pad = new string('p', pad) }), Id = LiteDB.ObjectId.NewObjectId(),
                        };
                        return Build(1 + (int)Math.Max(0, size - Size(Build(1))));
                    }
                    var fill = VerifiedXCore.Utilities.MempoolSizeUtility.PriorityLaneBytes - four - 100;
                    for (var i = 0; i < 35; i++)
                        TransactionData.GetPool().InsertSafe(Failing(i, now - 100 + i, fill / 35, i));
                    TransactionData.GetPool().InsertSafe(Failing(99, now - 15, 5_300, 34));
                }

                var prechecked = new List<string>();
                TransactionData.PrecheckingForTests = tx => prechecked.Add(tx.Hash);
                var proposed = await TransactionData.ProcessTxPool();

                var hashes = proposed.Select(x => x.Hash).ToHashSet();
                Assert.Contains(holderTransfer.Hash, hashes);
                Assert.DoesNotContain(holderLock.Hash, hashes);
                Assert.Contains(otherLock.Hash, hashes);
                Assert.True(prechecked.IndexOf(holderLock.Hash) < prechecked.IndexOf(otherLock.Hash));
                Assert.Equal(2, prechecked.Count(h => h == otherLock.Hash)); // held for the claim, then offered again
            }
            finally
            {
                TransactionData.PrecheckingForTests = null;
                Globals.TypeDefinedFieldsHeight = priorTypeDefined;
            }
        }

        /// <summary>
        /// A sender's locks that wait over the ceiling do not hold back its ordinary payment: a lock left in the pool for a
        /// later block is not counted as one of the sender's candidates the proposal did not take.
        /// </summary>
        [Fact]
        public async Task LocksWaitingOverTheCeiling_DoNotHoldBackTheSendersPayment()
        {
            var now = TimeUtil.GetTime();
            var locks = Enumerable.Range(0, 3).Select(i => LockFrom(_key, _pub, _holder, 60_000_000, nonce: i, timestamp: now - 30 + i)).ToList();
            foreach (var l in locks) TransactionData.GetPool().InsertSafe(l);
            var payment = new Transaction
            {
                Timestamp = now - 10, FromAddress = _holder, ToAddress = AccountData.GetHumanAddress("04" + Convert.ToHexString(new PrivateKey("secp256k1").publicKey().toString()).ToLowerInvariant()), Amount = (0.1M).ToNormalizeDecimal(), Fee = 0.00001M, Nonce = 3, TransactionType = TransactionType.TX,
            };
            payment.Build();
            payment.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(payment.Hash, _key, _pub);
            payment.TransactionRating = TransactionRating.A;
            TransactionData.GetPool().InsertSafe(payment);

            var proposed = await TransactionData.ProcessTxPool();

            Assert.Equal(new[] { payment.Hash }, proposed.Select(x => x.Hash));
            Assert.All(locks, l => Assert.NotNull(TransactionData.GetPool().FindOne(x => x.Hash == l.Hash))); // they wait
        }

        /// <summary>
        /// From Globals.BridgeLockIdClaimHeight a block takes one lock of an id. Locks of one id from many senders wait without a
        /// full check of each, so they use none of the block's checks and take no room.
        /// </summary>
        [Fact]
        public async Task LocksOfOneId_UseNoneOfTheBlocksChecks()
        {
            var prior = (Globals.BridgeLockIdClaimHeight, MempoolSizeUtility.MaxCandidatesCheckedPerBlock);
            Globals.BridgeLockIdClaimHeight = Height + 1;
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 3;
            try
            {
                var now = TimeUtil.GetTime();
                var contract = SmartContractStateTrei.GetSmartContractState(Contract)!;
                var senders = Enumerable.Range(0, 10).Select(_ =>
                {
                    var k = new PrivateKey("secp256k1");
                    var pub = "04" + Convert.ToHexString(k.publicKey().toString()).ToLowerInvariant();
                    var address = AccountData.GetHumanAddress(pub);
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = 100M, Nonce = 0 });
                    contract.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = address, Amount = 1.0M });
                    return (k, pub, address);
                }).ToList();
                SmartContractStateTrei.UpdateSmartContract(contract);
                Transaction LockOfId((PrivateKey Key, string Pub, string Address) from, long timestamp)
                {
                    var tx = new Transaction
                    {
                        Timestamp = timestamp, FromAddress = from.Address, ToAddress = from.Address, Amount = 0.0M, Fee = 0.00001M, Nonce = 0,
                        TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                        Data = JsonConvert.SerializeObject(new
                        {
                            Function = "VBTCBridgeLock()", ContractUID = Contract, LockId = "one-id", Amount = 0.01M, AmountSats = 1_000_000L, EvmDestination = "0x" + new string('1', 40),
                        }),
                    };
                    tx.Build();
                    tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
                    tx.TransactionRating = TransactionRating.A;
                    return tx;
                }
                var locks = senders.Select((s, i) => LockOfId(s, now - 100 + i)).ToList();
                foreach (var l in locks) TransactionData.GetPool().InsertSafe(l);
                // Payments of senders with nothing to pay with, about 26 KB each and more than a block, older than the honest
                // payment: it gets in only if neither they nor the locks used a check.
                for (var i = 0; i < 42 + 60; i++) // then 60 small ones
                {
                    var k = new PrivateKey("secp256k1");
                    var pub = "04" + Convert.ToHexString(k.publicKey().toString()).ToLowerInvariant();
                    var address = AccountData.GetHumanAddress(pub);
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = 0M, Nonce = 0 });
                    var broke = new Transaction
                    {
                        Timestamp = now - 200 + i, FromAddress = address, ToAddress = _holder, Amount = 1.0M, Fee = 0.00001M, Nonce = 0, TransactionType = TransactionType.TX,
                        Data = i < 42 ? JsonConvert.SerializeObject(new { Pad = new string('p', 26_000) }) : null,
                    };
                    broke.Build();
                    broke.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(broke.Hash, k, pub);
                    broke.TransactionRating = TransactionRating.A;
                    TransactionData.GetPool().InsertSafe(broke);
                }
                var payment = new Transaction
                {
                    Timestamp = now - 10, FromAddress = _holder, ToAddress = AccountData.GetHumanAddress("04" + Convert.ToHexString(new PrivateKey("secp256k1").publicKey().toString()).ToLowerInvariant()), Amount = (0.1M).ToNormalizeDecimal(), Fee = 0.00001M, Nonce = 0, TransactionType = TransactionType.TX,
                };
                payment.Build();
                payment.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(payment.Hash, _key, _pub);
                payment.TransactionRating = TransactionRating.A;
                TransactionData.GetPool().InsertSafe(payment);

                var checkedInFull = new List<string>();
                TransactionData.FullCheckingForTests = tx => checkedInFull.Add(tx.Hash);
                var proposed = await TransactionData.ProcessTxPool();

                Assert.Single(proposed, x => x.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK);
                Assert.Contains(proposed, x => x.Hash == payment.Hash);
                // One lock and the payment checked in full: the other locks of the id and the broke payments used no check.
                Assert.Equal(1, checkedInFull.Count(h => locks.Any(l => l.Hash == h)));
                Assert.Equal(2, checkedInFull.Count);
            }
            finally
            {
                TransactionData.FullCheckingForTests = null;
                (Globals.BridgeLockIdClaimHeight, MempoolSizeUtility.MaxCandidatesCheckedPerBlock) = prior;
            }
        }

        /// <summary>
        /// With nonces enforced (Globals.TXHeightRule4), a replacement at a sender's nonce gives back the replaced lock's room; a
        /// lock the proposal held for that room before its full check is not taken without that check (TakeLeftOut): it is
        /// offered again, checked, and, badly signed, refused and removed, not proposed. The holder's lock, the held lock and
        /// the replacement (a vBTC transfer at the lock's nonce with a higher fee) come in that order.
        /// </summary>
        [Fact]
        public async Task ALockHeldBeforeItsFullCheck_IsNotTakenUncheckedWhenAReplacementFreesItsRoom()
        {
            var prior = Globals.TXHeightRule4;
            Globals.TXHeightRule4 = Height - 1;
            try
            {
                var now = TimeUtil.GetTime();
                var contract = SmartContractStateTrei.GetSmartContractState(Contract)!;
                var k = new PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(k.publicKey().toString()).ToLowerInvariant();
                var other = AccountData.GetHumanAddress(pub);
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = other, Balance = 100M, Nonce = 0 });
                contract.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = other, Amount = 5.0M });
                SmartContractStateTrei.UpdateSmartContract(contract);

                var holderLock = LockFrom(_key, _pub, _holder, 50_000_000, nonce: 0, timestamp: now - 30);   // 1.5 + 0.5: the ceiling; seen first
                var stranger = new PrivateKey("secp256k1");
                var badlySigned = LockFrom(k, pub, other, 40_000_000, nonce: 0, timestamp: now - 20);        // held for that room
                badlySigned.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(badlySigned.Hash, stranger,
                    "04" + Convert.ToHexString(stranger.publicKey().toString()).ToLowerInvariant());
                var replacement = new Transaction
                {
                    Timestamp = now - 10, FromAddress = _holder, ToAddress = other, Amount = 0.0M, Fee = 0.001M, Nonce = 0, TransactionType = TransactionType.VBTC_V2_TRANSFER,
                    Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = Contract, FromAddress = _holder, ToAddress = other, Amount = 0.1M }),
                };
                replacement.Build();
                replacement.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(replacement.Hash, _key, _pub);
                replacement.TransactionRating = TransactionRating.A;
                foreach (var tx in new[] { holderLock, badlySigned, replacement }) TransactionData.GetPool().InsertSafe(tx);
                var order = new VerifiedXCore.Utilities.MempoolSizeUtility.BlockCut(TransactionData.GetPool().FindAll().ToList(), Globals.LastBlock?.Hash)
                    .Order(VerifiedXCore.Utilities.MempoolSizeUtility.Lane.Rest).Select(t => t.Hash).ToList();
                Assert.Equal(new[] { holderLock.Hash, badlySigned.Hash, replacement.Hash }, order);

                var prechecked = new List<string>();
                TransactionData.PrecheckingForTests = tx => prechecked.Add(tx.Hash);
                var proposed = await TransactionData.ProcessTxPool();

                Assert.Contains(proposed, x => x.Hash == replacement.Hash);
                Assert.DoesNotContain(proposed, x => x.Hash == badlySigned.Hash || x.Hash == holderLock.Hash);
                Assert.Equal(2, prechecked.Count(h => h == badlySigned.Hash)); // held, then offered again and checked
                Assert.DoesNotContain(TransactionData.GetPool().FindAll(), x => x.Hash == badlySigned.Hash); // refused and removed
            }
            finally
            {
                TransactionData.PrecheckingForTests = null;
                Globals.TXHeightRule4 = prior;
            }
        }

        /// <summary>
        /// With nonces enforced (Globals.TXHeightRule4), a lock replacing the sender's approved lock at its nonce with a higher fee
        /// is judged without the claims of the one it replaces: 1.5 + 0.3 is approved, then 0.4 at the same nonce fits once the 0.3
        /// is given back, and the replacement, not the older lock, is proposed.
        /// </summary>
        [Fact]
        public async Task AHigherFeeLockAtTheSameNonce_ReplacesTheApprovedOne()
        {
            var prior = Globals.TXHeightRule4;
            Globals.TXHeightRule4 = Height - 1;
            try
            {
                var now = TimeUtil.GetTime();
                var older = LockFrom(_key, _pub, _holder, 30_000_000, nonce: 0, timestamp: now - 20);
                var replacement = LockFrom(_key, _pub, _holder, 40_000_000, nonce: 0, timestamp: now - 10);
                replacement.Fee = 0.001M;
                replacement.Build();
                replacement.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(replacement.Hash, _key, _pub);
                TransactionData.GetPool().InsertSafe(older);
                TransactionData.GetPool().InsertSafe(replacement);

                var proposed = await TransactionData.ProcessTxPool();

                Assert.Contains(proposed, x => x.Hash == replacement.Hash);
                Assert.DoesNotContain(proposed, x => x.Hash == older.Hash);
            }
            finally
            {
                Globals.TXHeightRule4 = prior;
            }
        }

        [Fact]
        public async Task ALockOverTheCeilingOnItsOwn_StaysInThePool()
        {
            var big = Lock(60_000_000);
            TransactionData.GetPool().InsertSafe(big);
            var proposed = await TransactionData.ProcessTxPool();
            Assert.DoesNotContain(proposed, x => x.Hash == big.Hash);
            Assert.NotNull(TransactionData.GetPool().FindOne(x => x.Hash == big.Hash));
        }

        /// <summary>A producer that replaces a selected transaction gives back what it claimed: its room under the ceiling.</summary>
        [Fact]
        public void AReleasedLock_GivesBackItsRoom()
        {
            var state = new BridgeIntraBlockGuard.State();
            var replaced = Lock(30_000_000);
            Assert.True(BridgeIntraBlockGuard.TryRegister(replaced, state, Height + 1).Ok);
            Assert.False(BridgeIntraBlockGuard.TryRegister(Lock(30_000_000), state, Height + 1).Ok);
            BridgeIntraBlockGuard.Release(replaced, state);
            Assert.Equal(0, state.LockedSats);
            Assert.True(BridgeIntraBlockGuard.TryRegister(Lock(30_000_000), state, Height + 1).Ok);
        }

        /// <summary>The same for every claim a bridge transaction makes: a replaced pool unlock gives back its burn.</summary>
        [Fact]
        public void AReleasedBridgeTransaction_GivesBackItsBurn()
        {
            var state = new BridgeIntraBlockGuard.State();
            Transaction Unlock(string hash) => new()
            {
                Hash = hash, TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
                Data = JsonConvert.SerializeObject(new { ExitBurnTxHash = "0x" + new string('c', 64) }),
            };
            var replaced = Unlock("replaced");
            Assert.True(BridgeIntraBlockGuard.TryRegister(replaced, state, Height + 1).Ok);
            Assert.False(BridgeIntraBlockGuard.TryRegister(Unlock("replacement"), state, Height + 1).Ok);
            BridgeIntraBlockGuard.Release(replaced, state);
            Assert.True(BridgeIntraBlockGuard.TryRegister(Unlock("replacement"), state, Height + 1).Ok);
        }

        private static Transaction LockFrom(PrivateKey key, string pub, string address, long sats, long nonce = 0, long? timestamp = null)
        {
            var tx = new Transaction
            {
                Timestamp = timestamp ?? TimeUtil.GetTime(), FromAddress = address, ToAddress = address, Amount = 0.0M, Fee = 0.00001M, Nonce = nonce,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeLock()", ContractUID = Contract, LockId = Guid.NewGuid().ToString("N"),
                    Amount = sats / (decimal)Btc, AmountSats = sats, EvmDestination = "0x" + new string('1', 40),
                }),
            };
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, key, pub);
            tx.TransactionRating = TransactionRating.A;
            return tx;
        }

        /// <summary>
        /// A lock from a sender without the vBTC is refused for its balance before the Bitcoin already locked is summed over
        /// every open lock: the balance is the sender's own row, the sum reads the whole bridge.
        /// </summary>
        [Fact]
        public async Task ALockFromASenderWithoutTheVbtc_IsRefusedForItsBalance_BeforeTheCeilingIsRead()
        {
            var other = new PrivateKey("secp256k1");
            var otherPub = "04" + Convert.ToHexString(other.publicKey().toString()).ToLowerInvariant();
            var otherAddress = AccountData.GetHumanAddress(otherPub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = otherAddress, Balance = 100M, Nonce = 0 });

            var overTheCeiling = LockFrom(other, otherPub, otherAddress, 60_000_000); // 1.5 + 0.6 > 2, and it holds no vBTC
            foreach (var (ok, why) in new[] { await InBlock(overTheCeiling, Height + 1), await TransactionValidatorService.VerifyTX(overTheCeiling) })
            {
                Assert.False(ok);
                Assert.Contains("Insufficient vBTC balance", why);
                Assert.DoesNotContain(BridgeLockCeiling.CeilingPrefix, why);
            }
            // The holder of the vBTC is still held to the ceiling.
            var (held, heldWhy) = await InBlock(Lock(60_000_000), Height + 1);
            Assert.False(held);
            Assert.Contains(BridgeLockCeiling.CeilingPrefix, heldWhy);
        }

        /// <summary>
        /// The Bitcoin locked is summed once for each state of the lock store: kept while the tip and the store stand, read
        /// again once the store's writer writes a lock, the store is replaced, or the tip moves.
        /// </summary>
        [Fact]
        public void TheLockedTotal_IsReadOnceForEachStateOfTheLocks()
        {
            Assert.Equal(150_000_000, BridgeLockCeiling.LockedSats());
            // A row put there by anything but the store's writer is not seen until the store's state moves: the figure is kept.
            Locked("not-through-the-writer", 10_000_000);
            Assert.Equal(150_000_000, BridgeLockCeiling.LockedSats());

            // A draw through the store's writer: read again.
            Assert.True(VBTCBridgeLockState.ApplyPartialUnlock("old-1", 0.5M, 50_000_000));
            Assert.Equal(100_000_000 + 10_000_000, BridgeLockCeiling.LockedSats());
            // A lock inserted by apply: read again.
            var lockTx = new Transaction { Hash = "lock-tx", FromAddress = _holder, Timestamp = 1 };
            Assert.Equal(VBTCBridgeLockState.LockInsert.Inserted,
                VBTCBridgeLockState.InsertFromLockTx(lockTx, Contract, "applied", 0.2M, 20_000_000, "0x" + new string('1', 40), Height + 1));
            Assert.Equal(130_000_000, BridgeLockCeiling.LockedSats());

            // The store replaced (a wipe or a restore marks it so): read again.
            Locked("restored", 1_000_000);
            Assert.Equal(130_000_000, BridgeLockCeiling.LockedSats());
            VBTCBridgeLockState.NoteChanged();
            Assert.Equal(131_000_000, BridgeLockCeiling.LockedSats());

            // A new tip: read again.
            Locked("next-block", 2_000_000);
            Globals.LastBlock = new Block { Height = Height + 1, Hash = "next" };
            Assert.Equal(133_000_000, BridgeLockCeiling.LockedSats());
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
