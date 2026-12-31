using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using FeeCalcService = VerifiedXCore.Services.FeeCalcService;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Globals.SameBlockReadsHeight: the rules that judge a block's transactions together read Data as each transaction's own
    /// rules read it, and Data they cannot read is refused, text written as a date that no date can hold included. The pool and
    /// a producer hold to it at every height, a block from the height on.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SameBlockReadsTests : IDisposable
    {
        internal const string OddText = "/Date(9999999999999999)/";
        private const long H = 2_000;
        private const string V2 = "7b7b7b7b7b7b7b7b7b7b7b7b7b7b7b7b:1790500000";
        private const string BtcDest = "tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly (long, long, long, long, long, long) _priorHeights = Heights;
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _holder = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _reserve;
        private readonly (PrivateKey Key, string Pub, string Address) _recovery = NewKey();

        private static (long, long, long, long, long, long) Heights
        {
            get => (Globals.SameBlockReadsHeight, Globals.DataDatesAsTextHeight, Globals.WithdrawalEscrowHeight, Globals.ReserveRecoverRulesHeight, Globals.PathAuditRulesHeight, Globals.CanonicalReadsHeight);
            set => (Globals.SameBlockReadsHeight, Globals.DataDatesAsTextHeight, Globals.WithdrawalEscrowHeight, Globals.ReserveRecoverRulesHeight, Globals.PathAuditRulesHeight, Globals.CanonicalReadsHeight) = value;
        }

        public SameBlockReadsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"sbr_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = H - 1, Hash = "tip", Timestamp = TimeUtil.GetTime() - 10 };
            // A network where the transactions' own rules keep date-shaped text as text, as on the testnets.
            Heights = (long.MaxValue, 1, 1, 1, 1, long.MaxValue);

            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = V2, ContractData = VbtcTestContracts.VbtcV2ContractData, MinterAddress = _owner.Address, OwnerAddress = _owner.Address,
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = _holder.Address, Amount = 1.0M } },
            });
            do _reserve = NewKey(reserve: true); while (!_reserve.Address.StartsWith("xRBX", StringComparison.Ordinal));
            var accounts = StateData.GetAccountStateTrei();
            foreach (var k in new[] { _owner, _holder, _recovery })
                accounts.InsertSafe(new AccountStateTrei { Key = k.Address, Balance = 100M, Nonce = 0 });
            accounts.InsertSafe(new AccountStateTrei { Key = _reserve.Address, Balance = 1000M, Nonce = 0, RecoveryAccount = _recovery.Address });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Heights = _priorHeights;
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey, string, string) NewKey() => NewKey(reserve: false);

        private static (PrivateKey, string, string) NewKey(bool reserve)
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, reserve ? ReserveAccount.GetHumanAddress(pub) : AccountData.GetHumanAddress(pub));
        }

        private static Transaction Signed((PrivateKey Key, string Pub, string Address) signer, string to, TransactionType type, object? data, long nonce = 0, decimal amount = 0M, long? unlock = null)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = to, Amount = amount, Fee = 0, Nonce = nonce, TransactionType = type,
                Data = data is null or string ? (string?)data : JsonConvert.SerializeObject(data), UnlockTime = unlock,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        private Transaction Lock(decimal amount, string id, string note, long nonce = 0) =>
            Signed(_holder, _holder.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                new { Function = "VBTCBridgeLock()", ContractUID = V2, LockId = id, Amount = amount, AmountSats = (long)(amount * 100_000_000M), EvmDestination = "0x" + new string('1', 40), Note = note }, nonce);

        private Transaction Withdrawal(decimal amount, string note, long nonce = 0) =>
            Signed(_holder, _holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = V2, RequestorAddress = _holder.Address, BTCAddress = BtcDest, Amount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString(), Note = note }, nonce);

        private Transaction MultiWithdrawal(decimal amount, string note, long nonce = 0) =>
            Signed(_holder, _holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = VBTCService.MultiWithdrawalFunction, RequestorAddress = _holder.Address, BTCAddress = BtcDest, Inputs = new[] { new { SCUID = V2, Amount = amount } }, TotalAmount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString(), Note = note }, nonce);

        /// <summary>A Recover() as a wallet writes it, or with a field more (<paramref name="note"/>).</summary>
        private Transaction Recover(string? note)
        {
            var now = TimeUtil.GetTime();
            var sig = SignatureService.CreateSignature($"{now}{_recovery.Address}", _recovery.Key, _recovery.Pub);
            object data = note == null
                ? new { Function = "Recover()", RecoveryAddress = _recovery.Address, RecoverySigScript = sig, SignatureTime = now }
                : new { Function = "Recover()", RecoveryAddress = _recovery.Address, RecoverySigScript = sig, SignatureTime = now, Note = note };
            return Signed(_reserve, "Reserve_Base", TransactionType.RESERVE, data);
        }

        private Transaction ReserveSend(decimal amount) =>
            Signed(_reserve, _owner.Address, TransactionType.TX, null, 1, amount, TimeUtil.GetTime() + 25 * 3600);

        private Transaction[] Pair(string pair, string note) => pair switch
        {
            "locks" => new[] { Lock(1.0M, "lock-a", note), Lock(1.0M, "lock-b", note, 1) },
            "withdrawals" => new[] { Withdrawal(1.0M, note), Withdrawal(1.0M, note, 1) },
            "multi withdrawals" => new[] { MultiWithdrawal(1.0M, note), MultiWithdrawal(1.0M, note, 1) },
            "lock and withdrawal" => new[] { Lock(1.0M, "lock-a", note), Withdrawal(1.0M, note, 1) },
            _ => new[] { Recover(note), ReserveSend(900.0M) },
        };

        private static async Task<(bool Ok, string Reason)> Verify(Transaction tx, long? blockHeight) =>
            await TransactionValidatorService.VerifyTX(tx, blockVerify: blockHeight != null, blockHeight: blockHeight);

        private static (bool Ok, string Reason) Guard(long? height, params Transaction[] txs)
        {
            var state = new SameBlockDebitGuard.State { BlockHeight = height };
            foreach (var tx in txs)
                if (SameBlockDebitGuard.TryRegister(tx, state) is { Ok: false } refused)
                    return refused;
            return (true, "");
        }

        private static bool IsUnreadable(string reason) => reason.StartsWith(TransactionValidatorService.UnreadableDataPrefix, StringComparison.Ordinal);

        [Theory]
        [InlineData("locks")]
        [InlineData("withdrawals")]
        [InlineData("multi withdrawals")]
        [InlineData("lock and withdrawal")]
        [InlineData("recover and send")]
        public async Task FromTheHeight_WhatABlocksTransactionsSpendTogether_IsReadAsTheirOwnRulesReadIt(string pair)
        {
            var plain = Pair(pair, "x");
            foreach (var tx in plain)
                Assert.True((await Verify(tx, H)).Ok, (await Verify(tx, H)).Reason);
            Assert.False(Guard(H, plain).Ok);

            // Below the height a transaction with text no date can hold keeps the verdict it had.
            var odd = Pair(pair, OddText);
            foreach (var tx in odd)
                Assert.True((await Verify(tx, H)).Ok, (await Verify(tx, H)).Reason);

            // From it the guard reads what the two spend, and the transaction itself is refused.
            Globals.SameBlockReadsHeight = H;
            var (together, reason) = Guard(H, odd);
            Assert.False(together);
            Assert.StartsWith(SameBlockDebitGuard.ReasonPrefix, reason);
            Assert.True(Guard(H, odd[0]).Ok);
            var (valid, why) = await Verify(odd[0], H);
            Assert.False(valid);
            Assert.True(IsUnreadable(why), why);
            foreach (var tx in plain)
                Assert.True((await Verify(tx, H)).Ok, (await Verify(tx, H)).Reason);
            Assert.False(Guard(H, plain).Ok);
        }

        [Theory]
        [InlineData("locks")]
        [InlineData("withdrawals")]
        [InlineData("multi withdrawals")]
        [InlineData("recover and send")]
        public async Task ThePoolAndAProducer_RefuseThem_WithTheHeightUnset(string pair)
        {
            var odd = Pair(pair, OddText);
            var (admitted, reason) = await Verify(odd[0], blockHeight: null);
            Assert.False(admitted);
            Assert.True(IsUnreadable(reason), reason);
            Assert.False(Guard(null, odd).Ok);
            Assert.True(SameBlockDebitGuard.DropSameBlockOverspends(odd.ToList()).Count < 2);

            var plain = Pair(pair, "x");
            if (pair == "recover and send")
            {
                // Taken only as a wallet writes it: one with a field more is refused, though it can be read. A block may hold it (the test above).
                var (taken, why) = await Verify(plain[0], blockHeight: null);
                Assert.False(taken);
                Assert.StartsWith("A Recover() names nothing but what a wallet writes in one: ", why);
                plain[0] = Recover(null);
            }
            foreach (var tx in plain)
                Assert.True((await Verify(tx, blockHeight: null)).Ok, (await Verify(tx, blockHeight: null)).Reason);
        }

        /// <summary>Every kind of transaction whose text its sender chose is held to it; those that quote others' text are not.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public async Task EveryKindOfTransaction_IsHeldToIt_ButThoseThatQuoteOthers()
        {
            foreach (var type in Enum.GetValues<TransactionType>())
            {
                var tx = new Transaction
                {
                    FromAddress = _holder.Address, ToAddress = _holder.Address, TransactionType = type, Timestamp = TimeUtil.GetTime(), Fee = 0.00001M,
                    Data = JsonConvert.SerializeObject(new { Function = "x", ContractUID = V2, Note = OddText }), Hash = "h", Signature = "s",
                };
                var quotes = type is TransactionType.VALIDATOR_EVIDENCE or TransactionType.VBTC_V2_BRIDGE_BURN_REFUND || BtcAttestTx.IsAttestationType(type);
                Assert.Equal(quotes, ConsensusData.DateTextRefusal(tx) == null);

                Globals.SameBlockReadsHeight = H;
                var refusal = quotes ? null : ConsensusData.DateTextRefusal(tx);
                foreach (var (at, held) in new[] { ((long?)null, true), (H, true), (H - 1, false) })
                {
                    var (ok, reason) = await Verify(tx, at);
                    Assert.False(ok); // unsigned: refused one way or another
                    Assert.True((reason == refusal) == (held && !quotes), $"{type} at {at}: {reason}");
                }
            }
        }

        [Theory]
        [InlineData("{\"a\":\"/Date(9999999999999999)/\"}", true)]
        [InlineData("{\"a\":\"\\/Date(9999999999999999)\\/\"}", true)]
        [InlineData("{\"a\":\"\\u002fDate(9999999999999999)/\"}", true)]
        [InlineData("[{\"a\":[1,{\"b\":\"/Date(-9999999999999999)/\"}]}]", true)]
        [InlineData("{'a':'/Date(9999999999999999)/'}", true)]
        [InlineData("\"/Date(9999999999999999)/\"", true)]
        [InlineData("{\"/Date(9999999999999999)/\":1}", false)]              // a name is never read as a date
        [InlineData("{\"a\":\"see /Date(9999999999999999)/\"}", false)]     // nor is part of a text
        [InlineData("{\"a\":\"/Date(0)/\",\"b\":\"2024-01-01T00:00:00+14:00\",\"c\":\"0001-01-01T00:00:00+14:00\"}", false)]
        [InlineData("/Date(9999999999999999)/", false)]                      // a memo, not JSON
        [InlineData("{\"a\":\"/Date(9999999999999999)/\"", false)]          // not JSON to any reader
        [InlineData("just a memo", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void OnlyTextNoDateCanHold_IsRefused_HoweverItIsWritten(string? data, bool refused)
        {
            Assert.Equal(refused, ConsensusData.DateTextRefusal(new Transaction { TransactionType = TransactionType.TX, Data = data }) != null);
        }

        /// <summary>A guard whose read fails refuses, from the height and at admission; below the height verdicts stay as they were.</summary>
        [Fact]
        public void ATransactionWhoseDebitOrCallCannotBeRead_IsRefused()
        {
            var unread = new[]
            {
                Signed(_holder, _holder.Address, TransactionType.VBTC_V2_BRIDGE_LOCK, new { ContractUID = V2, Amount = "x" }),
                Signed(_holder, _holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, new { ContractUID = V2, Amount = "x" }),
                Signed(_holder, _holder.Address, TransactionType.VBTC_V2_TRANSFER, new { ContractUID = V2, Amount = "x" }),
                Signed(_holder, _holder.Address, TransactionType.TKNZ_TX, "{\"Function\":\"TransferVBTCV2()\",\"ContractUID\":\"" + V2 + "\",\"Amount\":\"x\"}"),
                Signed(_reserve, "Reserve_Base", TransactionType.RESERVE, "{\"Function\":"),
            };
            Globals.SameBlockReadsHeight = H;
            foreach (var tx in unread)
                foreach (var at in new long?[] { H, null })
                    Assert.True(IsUnreadable(Guard(at, tx).Reason), $"{tx.TransactionType} at {at}: {Guard(at, tx).Reason}");
            foreach (var tx in unread)
                Assert.True(Guard(H - 1, tx).Ok);

            // Plain text calls nothing, and a transaction with no Data moves only its amount.
            Assert.True(Guard(H, Signed(_holder, _owner.Address, TransactionType.NFT_TX, "a memo"), Signed(_holder, _owner.Address, TransactionType.TX, null, 1, 1M),
                Signed(_holder, _owner.Address, TransactionType.TX, "{\"a memo\":", 2, 1M)).Ok);
        }

        [Fact]
        public void TheBridgesBlockGuard_RefusesDataItCannotRead_FromTheHeight()
        {
            var tx = new Transaction { TransactionType = TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, Data = "{\"BaseBurnTxHash\":", FromAddress = _holder.Address, Hash = "h" };
            Assert.True(BridgeIntraBlockGuard.TryRegister(tx, new BridgeIntraBlockGuard.State(), H).Ok);
            Globals.SameBlockReadsHeight = H;
            var (ok, reason) = BridgeIntraBlockGuard.TryRegister(tx, new BridgeIntraBlockGuard.State(), H);
            Assert.False(ok);
            Assert.True(IsUnreadable(reason), reason);
            Assert.True(BridgeIntraBlockGuard.TryRegister(tx, new BridgeIntraBlockGuard.State(), H - 1).Ok);

            // A refund carries the destination its burner named: one is taken whatever that says, a second of the burn is not.
            Transaction Refund(string hash) => new()
            {
                TransactionType = TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, FromAddress = _holder.Address, Hash = hash,
                Data = JsonConvert.SerializeObject(new { Function = BridgeBurnRefundRules.Function, BaseBurnTxHash = "0x" + new string('a', 64), Destination = OddText }),
            };
            var state = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(Refund("r1"), state, H).Ok);
            Assert.StartsWith("Duplicate Base burn", BridgeIntraBlockGuard.TryRegister(Refund("r2"), state, H).Reason);

            // So too where the height comes before the one from which the transactions' own rules keep dates as text.
            Globals.DataDatesAsTextHeight = long.MaxValue;
            state = new BridgeIntraBlockGuard.State();
            Assert.True(BridgeIntraBlockGuard.TryRegister(Refund("r1"), state, H).Ok);
            Assert.StartsWith("Duplicate Base burn", BridgeIntraBlockGuard.TryRegister(Refund("r2"), state, H).Reason);
        }

        /// <summary>One waiting before the node took this version: the producer's pass over the pool ends, and leaves it out.</summary>
        [Fact]
        public async Task AWaitingRecoverWithSuchText_HoldsUpNoPoolPass_AndIsNotProposed()
        {
            var recover = Recover(OddText);
            recover.TransactionRating = TransactionRating.A;
            Assert.True(MempoolEvictionUtility.IsDeadlineBound(recover));
            Assert.Single(MempoolSizeUtility.SizeMempoolDown(new List<Transaction> { recover }));
            var broken = Signed(_reserve, "Reserve_Base", TransactionType.RESERVE, "{\"Function\":{}}");
            Assert.False(MempoolEvictionUtility.IsDeadlineBound(broken));

            var send = Signed(_holder, _owner.Address, TransactionType.TX, null, 0, 1.0M);
            send.TransactionRating = TransactionRating.A;
            TransactionData.GetPool().InsertSafe(recover);
            TransactionData.GetPool().InsertSafe(send);
            Assert.Equal(send.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash);
        }

        /// <summary>Where the transactions' own rules are yet to keep date-shaped text as text, these rules start no later.</summary>
        [Fact]
        public void OnMainnet_TheHeightIsNoLaterThanTheOneThatKeepsDatesAsText()
        {
            Heights = _priorHeights;
            Assert.True(Globals.SameBlockReadsHeight <= Globals.DataDatesAsTextHeight,
                $"SameBlockReadsHeight {Globals.SameBlockReadsHeight} is set later than DataDatesAsTextHeight {Globals.DataDatesAsTextHeight}");
        }
    }

    /// <summary>Driven through BlockValidatorService.ValidateBlock, with the block's transactions as a producer signs and sends them.</summary>
    [Collection("DbContextSequential")]
    public class SameBlockReadsBlockTests : MembershipChainTestBase
    {
        private const string Vault = "sameblockreads:1";
        private readonly (long, long) _prior = (Globals.SameBlockReadsHeight, Globals.DataDatesAsTextHeight);

        public SameBlockReadsBlockTests()
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Vault, OwnerAddress = "xContractOwnerNotAHolder000000001", ContractData = VbtcTestContracts.VbtcV2ContractData,
                SCStateTreiTokenizationTXes = Casters.Select(c => new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = c.Address, Amount = 1.0M }).ToList(),
            });
            Globals.DataDatesAsTextHeight = 1;
        }

        public override void Dispose()
        {
            (Globals.SameBlockReadsHeight, Globals.DataDatesAsTextHeight) = _prior;
            base.Dispose();
        }

        private static VfxTx LockAll(V holder, string lockId, string note)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = holder.Address, ToAddress = holder.Address, Amount = 0.0M, Fee = 0.00001M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeLock()", ContractUID = Vault, LockId = lockId, Amount = 1.0M, AmountSats = 100_000_000,
                    EvmDestination = "0x" + new string('1', 40), Note = note,
                }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, holder.Key, holder.Pub);
            return tx;
        }

        private static decimal Held(V holder) => VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(Vault), holder.Address);

        [Fact]
        public async Task FromTheHeight_ABlockIsRefusedForSuchText_AndBelowItTakenAsBefore()
        {
            await Start();
            var tip = Globals.LastBlock;
            Globals.SameBlockReadsHeight = tip.Height + 1;
            var since = DateTime.UtcNow;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, LockAll(Casters[0], "lock-a", SameBlockReadsTests.OddText))), false));
            Assert.Equal(new[] { TxStep }, StepsSince(since));                 // refused for its transactions
            Assert.Same(tip, Globals.LastBlock);
            Assert.Equal(1.0M, Held(Casters[0]));

            // The same lock with plain text: taken.
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, LockAll(Casters[0], "lock-c", "x"))), false));
            Assert.Equal(0M, Held(Casters[0]));

            // Below the height a block with such text is taken, as it was before.
            Globals.SameBlockReadsHeight = Globals.LastBlock.Height + 2;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, LockAll(Casters[1], "lock-d", SameBlockReadsTests.OddText))), false));
            Assert.Equal(0M, Held(Casters[1]));
        }
    }
}
