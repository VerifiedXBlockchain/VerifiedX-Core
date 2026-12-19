using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Consensus gate that temporarily disables vBTC privacy TXs from
    /// <see cref="Globals.VbtcPrivacyDisableHeight"/> onward. Deterministic under replay:
    /// block validation gates on the block's own height (blockHeight param); mempool
    /// admission gates on the height the tx would mine into (tip + 1).
    /// Mutates Globals.LastBlock, and a shield's sender has an account in the test's own database (its account is checked
    /// before the gate), so serialized via the DbContextSequential collection.
    /// </summary>
    [Collection("DbContextSequential")]
    public class VbtcPrivacyDisableGateTests : IDisposable
    {
        private const string DisabledMessage = "vBTC privacy transactions are temporarily disabled.";

        private readonly Block _originalLastBlock;
        private readonly long _originalDisableHeight;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public VbtcPrivacyDisableGateTests()
        {
            _originalLastBlock = Globals.LastBlock;
            _originalDisableHeight = Globals.VbtcPrivacyDisableHeight;
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vbtcprivacygate_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            Globals.LastBlock = _originalLastBlock;
            Globals.VbtcPrivacyDisableHeight = _originalDisableHeight;
        }

        /// <summary>A timestamp no node takes makes VerifyPrivateTX fail deterministically at its first check after the
        /// Data cap (which is judged before the gate), proving the TX passed (or was stopped by) the disable gate.</summary>
        private const string PastTheGate = "The timestamp of this transaction is too old or too far in the future.";

        /// <summary>A shield is signed by its sender over its hash at <paramref name="blockHeight"/> (admission: tip + 1), and its
        /// sender has an account, as VerifyTX checks before the gate; the other types carry a placeholder hash, checked only
        /// after it.</summary>
        private static Transaction MakeTx(TransactionType type, long? blockHeight = null)
        {
            var tx = new Transaction
            {
                TransactionType = type,
                FromAddress = "someAddress",
                ToAddress = "Shielded_Pool",
                Amount = 0.0M,
                Fee = 0.0M,
                Hash = "vbtc_privacy_gate_test_" + type,
                Data = new string('A', 16)
            };
            if (PrivateTransactionTypes.IsTransparentShield(type))
            {
                var key = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                tx.FromAddress = VerifiedXCore.Data.AccountData.GetHumanAddress(pub);
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = tx.FromAddress, Balance = 10M, Nonce = 0 });
                tx.BuildPrivate(blockHeight ?? Globals.LastBlock.Height + 1);
                tx.Signature = SignatureService.CreateSignature(tx.Hash, key, pub);
            }
            return tx;
        }

        [Theory]
        [InlineData(TransactionType.VBTC_V2_SHIELD)]
        [InlineData(TransactionType.VBTC_V2_UNSHIELD)]
        [InlineData(TransactionType.VBTC_V2_PRIVATE_TRANSFER)]
        public async Task VerifyTX_RejectsVbtcPrivacyTypes_WhenGateActive(TransactionType type)
        {
            Globals.VbtcPrivacyDisableHeight = 1000;
            Globals.LastBlock = new Block { Height = 1001 };

            var (ok, message) = await TransactionValidatorService.VerifyTX(MakeTx(type));

            Assert.False(ok);
            Assert.Equal(DisabledMessage, message);
        }

        [Theory]
        [InlineData(TransactionType.VBTC_V2_SHIELD)]
        [InlineData(TransactionType.VBTC_V2_UNSHIELD)]
        [InlineData(TransactionType.VBTC_V2_PRIVATE_TRANSFER)]
        public async Task VerifyTX_AllowsVbtcPrivacyTypes_BelowGateBoundary(TransactionType type)
        {
            Globals.VbtcPrivacyDisableHeight = 1000;
            Globals.LastBlock = new Block { Height = 998 }; // next block = 999 < gate

            var (ok, message) = await TransactionValidatorService.VerifyTX(MakeTx(type));

            Assert.False(ok);
            Assert.NotEqual(DisabledMessage, message);
            Assert.Equal(PastTheGate, message);
        }

        [Theory]
        [InlineData(TransactionType.VBTC_V2_SHIELD)]
        [InlineData(TransactionType.VBTC_V2_UNSHIELD)]
        [InlineData(TransactionType.VBTC_V2_PRIVATE_TRANSFER)]
        public async Task VerifyTX_MempoolRejects_WhenNextBlockWouldCrossGate(TransactionType type)
        {
            Globals.VbtcPrivacyDisableHeight = 1000;
            Globals.LastBlock = new Block { Height = 999 }; // next block = 1000 >= gate

            var (ok, message) = await TransactionValidatorService.VerifyTX(MakeTx(type));

            Assert.False(ok);
            Assert.Equal(DisabledMessage, message);
        }

        /// <summary>Replay determinism: a historical block below the gate must revalidate the
        /// same way regardless of the live chain tip.</summary>
        [Theory]
        [InlineData(TransactionType.VBTC_V2_SHIELD)]
        [InlineData(TransactionType.VBTC_V2_UNSHIELD)]
        [InlineData(TransactionType.VBTC_V2_PRIVATE_TRANSFER)]
        public async Task VerifyTX_BlockPath_UsesBlockHeightNotTip_AllowsHistorical(TransactionType type)
        {
            Globals.VbtcPrivacyDisableHeight = 1000;
            Globals.LastBlock = new Block { Height = 5000 }; // tip far past the gate

            var (ok, message) = await TransactionValidatorService.VerifyTX(MakeTx(type, 500), blockHeight: 500);

            Assert.False(ok);
            Assert.NotEqual(DisabledMessage, message);
            Assert.Equal(PastTheGate, message);
        }

        [Theory]
        [InlineData(TransactionType.VBTC_V2_SHIELD)]
        [InlineData(TransactionType.VBTC_V2_UNSHIELD)]
        [InlineData(TransactionType.VBTC_V2_PRIVATE_TRANSFER)]
        public async Task VerifyTX_BlockPath_RejectsAtOrAboveGate_EvenWhenTipBelow(TransactionType type)
        {
            Globals.VbtcPrivacyDisableHeight = 1000;
            Globals.LastBlock = new Block { Height = 10 }; // tip below the gate

            var (ok, message) = await TransactionValidatorService.VerifyTX(MakeTx(type, 1000), blockHeight: 1000);

            Assert.False(ok);
            Assert.Equal(DisabledMessage, message);
        }

        [Theory]
        [InlineData(TransactionType.VBTC_V2_SHIELD)]
        [InlineData(TransactionType.VBTC_V2_UNSHIELD)]
        [InlineData(TransactionType.VBTC_V2_PRIVATE_TRANSFER)]
        public async Task VerifyTX_AllowsVbtcPrivacyTypes_WhenGateAtSentinel(TransactionType type)
        {
            Globals.VbtcPrivacyDisableHeight = 999_999_999_999L;
            Globals.LastBlock = new Block { Height = 5_000_000 };

            var (ok, message) = await TransactionValidatorService.VerifyTX(MakeTx(type));

            Assert.False(ok);
            Assert.NotEqual(DisabledMessage, message);
        }

        [Theory]
        [InlineData(TransactionType.VFX_SHIELD)]
        [InlineData(TransactionType.VFX_UNSHIELD)]
        [InlineData(TransactionType.VFX_PRIVATE_TRANSFER)]
        public async Task VerifyTX_VfxPrivacyTypes_UnaffectedByGate(TransactionType type)
        {
            Globals.VbtcPrivacyDisableHeight = 1000;
            Globals.LastBlock = new Block { Height = 1001 };

            var (ok, message) = await TransactionValidatorService.VerifyTX(MakeTx(type));

            Assert.False(ok);
            Assert.NotEqual(DisabledMessage, message);
            Assert.Equal(PastTheGate, message);
        }

        [Fact]
        public void IsVbtcPrivateTransaction_MatchesOnlyVbtcPrivacyTypes()
        {
            Assert.True(PrivateTransactionTypes.IsVbtcPrivateTransaction(TransactionType.VBTC_V2_SHIELD));
            Assert.True(PrivateTransactionTypes.IsVbtcPrivateTransaction(TransactionType.VBTC_V2_UNSHIELD));
            Assert.True(PrivateTransactionTypes.IsVbtcPrivateTransaction(TransactionType.VBTC_V2_PRIVATE_TRANSFER));

            Assert.False(PrivateTransactionTypes.IsVbtcPrivateTransaction(TransactionType.VFX_SHIELD));
            Assert.False(PrivateTransactionTypes.IsVbtcPrivateTransaction(TransactionType.VFX_UNSHIELD));
            Assert.False(PrivateTransactionTypes.IsVbtcPrivateTransaction(TransactionType.VFX_PRIVATE_TRANSFER));
            Assert.False(PrivateTransactionTypes.IsVbtcPrivateTransaction(TransactionType.VBTC_V2_TRANSFER));
        }
    }
}
