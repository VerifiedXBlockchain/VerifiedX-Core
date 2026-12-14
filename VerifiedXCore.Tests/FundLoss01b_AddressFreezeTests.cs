using System;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Fund-loss audit item 1 (freeze): from Globals.AddressFreezeHeight nothing is sent from an address in
    /// Globals.FrozenAddresses. Below the height (and for every other sender) validation is unchanged.
    /// </summary>
    [Collection("GlobalCasterState")]
    public class FundLoss01b_AddressFreezeTests : IDisposable
    {
        private const long Gate = 1000;
        private const string Frozen = "RB3eeBH258arkuePCJf5NMVMSaUyhyy9g6";
        private readonly Block _priorLastBlock;
        private readonly long _priorGate;
        private readonly long _priorPrivacyGate;
        // A frozen address this test holds the key of: VerifyTX judges a sender's signature before the freeze.
        private readonly PrivateKey _frozenKey = new PrivateKey("secp256k1");
        private readonly string _frozenPub;
        private readonly string _frozenWithKey;

        public FundLoss01b_AddressFreezeTests()
        {
            _priorLastBlock = Globals.LastBlock;
            _priorGate = Globals.AddressFreezeHeight;
            _priorPrivacyGate = Globals.VbtcPrivacyDisableHeight;
            Globals.AddressFreezeHeight = Gate;
            Globals.VbtcPrivacyDisableHeight = 0;
            _frozenPub = "04" + Convert.ToHexString(_frozenKey.publicKey().toString()).ToLowerInvariant();
            _frozenWithKey = AccountData.GetHumanAddress(_frozenPub);
            Globals.FrozenAddresses.Add(_frozenWithKey);
        }

        public void Dispose()
        {
            Globals.FrozenAddresses.Remove(_frozenWithKey);
            Globals.LastBlock = _priorLastBlock;
            Globals.AddressFreezeHeight = _priorGate;
            Globals.VbtcPrivacyDisableHeight = _priorPrivacyGate;
        }

        /// <summary>A transaction from the frozen address this test holds the key of, signed by it.</summary>
        private Transaction Send(TransactionType type = TransactionType.TX)
        {
            var tx = new Transaction
            {
                TransactionType = type,
                FromAddress = _frozenWithKey,
                ToAddress = "RBdwbhyqwJCTnoNe1n7vTXPJqi5HKc6NTH",
                Amount = 1.0M,
                Fee = 0.00000100M,
                Nonce = 0,
                Timestamp = Utilities.TimeUtil.GetTime(),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _frozenKey, _frozenPub);
            return tx;
        }

        private const string PastTheFreeze = "vBTC privacy transactions are temporarily disabled.";

        /// <summary>
        /// A vBTC shield while vBTC privacy is disabled is refused for that right AFTER the freeze rule: proves a
        /// transaction got past (or was stopped by) the freeze without touching any database. A private transaction
        /// is signed by its sender over its hash at <paramref name="judgedAt"/> (the block's height; admission: tip + 1), which
        /// VerifyTX judges before the freeze: from the frozen address this test holds the key of, or from another sender.
        /// </summary>
        private Transaction DbFreeProbe(bool fromFrozen, long judgedAt)
        {
            var key = fromFrozen ? _frozenKey : new PrivateKey("secp256k1");
            var pub = fromFrozen ? _frozenPub : "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var tx = new Transaction
            {
                TransactionType = TransactionType.VBTC_V2_SHIELD,
                FromAddress = fromFrozen ? _frozenWithKey : AccountData.GetHumanAddress(pub),
                ToAddress = "Shielded_Pool",
                Amount = 0.0M,
                Fee = 0.0M,
                Data = new string('A', 16),
            };
            tx.BuildPrivate(judgedAt);
            tx.Signature = SignatureService.CreateSignature(tx.Hash, key, pub);
            return tx;
        }

        [Fact]
        public void TheMainnetAddressIsListed()
        {
            Assert.Contains(Frozen, Globals.FrozenAddresses);
        }

        [Theory]
        [InlineData(TransactionType.TX)]
        [InlineData(TransactionType.NFT_TX)]
        [InlineData(TransactionType.NFT_SALE)]
        [InlineData(TransactionType.VBTC_V2_TRANSFER)]
        public async Task FrozenSender_IsRefusedAtGate_WhateverTheType(TransactionType type)
        {
            Globals.LastBlock = new Block { Height = Gate - 1 }; // next block = Gate
            var (ok, msg) = await TransactionValidatorService.VerifyTX(Send(type));
            Assert.False(ok);
            Assert.Equal($"Transactions from {_frozenWithKey} are frozen.", msg);
        }

        [Fact]
        public async Task FrozenSender_IsNotRefusedByTheFreeze_BelowGate()
        {
            Globals.LastBlock = new Block { Height = Gate - 2 }; // next block = Gate - 1
            var (ok, msg) = await TransactionValidatorService.VerifyTX(DbFreeProbe(fromFrozen: true, Gate - 1));
            Assert.False(ok);
            Assert.DoesNotContain("frozen", msg);
            Assert.Equal(PastTheFreeze, msg); // got past the freeze
        }

        [Fact]
        public async Task BlockPath_JudgesAtTheBlocksHeight()
        {
            Globals.LastBlock = new Block { Height = Gate + 5000 };
            var (_, historical) = await TransactionValidatorService.VerifyTX(DbFreeProbe(fromFrozen: true, Gate - 1), blockDownloads: true, blockVerify: true, blockHeight: Gate - 1);
            Assert.DoesNotContain("frozen", historical);
            Assert.Equal(PastTheFreeze, historical); // got past the freeze

            Globals.LastBlock = new Block { Height = 10 };
            var (ok, atGate) = await TransactionValidatorService.VerifyTX(DbFreeProbe(fromFrozen: true, Gate), blockVerify: true, blockHeight: Gate);
            Assert.False(ok);
            Assert.Contains("frozen", atGate);
        }

        [Fact]
        public async Task OtherSenders_AreUnaffected()
        {
            Globals.LastBlock = new Block { Height = Gate + 1 };
            var (_, msg) = await TransactionValidatorService.VerifyTX(DbFreeProbe(fromFrozen: false, Gate + 2));
            Assert.DoesNotContain("frozen", msg);
            Assert.Equal(PastTheFreeze, msg); // got past the freeze
        }

        [Fact]
        public void Rule_IsPure()
        {
            Assert.Null(LedgerIntegrityRules.FrozenSender(new Transaction { FromAddress = Frozen }, Gate - 1));
            Assert.NotNull(LedgerIntegrityRules.FrozenSender(new Transaction { FromAddress = Frozen }, Gate));
            Assert.Null(LedgerIntegrityRules.FrozenSender(new Transaction { FromAddress = "RBdwbhyqwJCTnoNe1n7vTXPJqi5HKc6NTH" }, Gate));
            Assert.Null(LedgerIntegrityRules.FrozenSender(new Transaction { FromAddress = Frozen.ToLowerInvariant() }, Gate)); // exact match only, as the ledger keys addresses
        }
    }
}
