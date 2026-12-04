using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Block = VerifiedXCore.Models.Block;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault the chain does not watch is frozen from the attestation height, and from then its withdrawal completion is
    /// refused. From then none of its withdrawals is signed and no ceremony is started for one, whether or not the request
    /// took escrow; before it (the migration window) they are signed as before. Driven through the signer's authorization (sign/start) and the coordinator's
    /// CompleteWithdrawal.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrozenLegacyWithdrawalSigningTests : IDisposable
    {
        private static readonly Network Net = Network.TestNet;
        private const long TipHeight = 500;
        private const long EscrowHeight = 300;
        private const long PreEscrowRequestHeight = 200;
        private const long EscrowedRequestHeight = 400;
        private const string Owner = "xWithdrawalOwner000000000000000001";
        private const string PreEscrowWrh = "withdrawal-request-before-escrow";
        private const string EscrowedWrh = "withdrawal-request-under-escrow";
        private const decimal Amount = 0.5M;
        private const string FrozenRefusal = "is not watched by the chain";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Network? _priorNetwork;
        private readonly Block _priorLastBlock;
        private readonly Func<long, string, bool> _priorBlockHoldsRequest;
        private readonly long _priorAttestationHeight = Globals.BitcoinAttestationHeight;
        private readonly long _priorEscrowHeight = Globals.WithdrawalEscrowHeight;
        private readonly BitcoinAddress _vaultAddr = new Key().PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Net);
        private readonly BitcoinAddress _destAddr = new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Net);
        private readonly string _vault = Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();

        public FrozenLegacyWithdrawalSigningTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"frozenlegacy_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorNetwork = Globals.BTCNetwork;
            Globals.BTCNetwork = Net;
            _priorLastBlock = Globals.LastBlock;
            Globals.LastBlock = new Block { Height = TipHeight };
            _priorBlockHoldsRequest = FrostSigningAuthorization.BlockHoldsRequest;
            FrostSigningAuthorization.BlockHoldsRequest = (_, _) => true; // the rows name blocks these tests do not store
            Globals.WithdrawalEscrowHeight = EscrowHeight;
            Globals.BitcoinAttestationHeight = TipHeight + 1; // the freeze holds from the next block
            DbContext.Initialize();

            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = _vault, ContractData = VbtcTestContracts.VaultContractData(_vault, Owner, _vaultAddr.ToString(), "02" + new string('a', 64)),
                MinterAddress = Owner, OwnerAddress = Owner, IsLocked = false, Nonce = 0,
            });
            SaveRow(PreEscrowWrh, PreEscrowRequestHeight);
            SaveRow(EscrowedWrh, EscrowedRequestHeight);
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.BitcoinAttestationHeight = _priorAttestationHeight;
            Globals.WithdrawalEscrowHeight = _priorEscrowHeight;
            Globals.BTCNetwork = _priorNetwork;
            Globals.LastBlock = _priorLastBlock;
            FrostSigningAuthorization.BlockHoldsRequest = _priorBlockHoldsRequest;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private void SaveRow(string wrh, long requestHeight) => Assert.True(VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
        {
            RequestorAddress = Owner, OriginalUniqueId = Guid.NewGuid().ToString("N"), SmartContractUID = _vault, TransactionHash = wrh,
            Amount = Amount, BTCDestination = _destAddr.ToString(), FeeRate = 10, Timestamp = TimeUtil.GetTime(), RequestBlockHeight = requestHeight,
            Status = VBTCWithdrawalStatus.Requested, IsCompleted = false,
        }));

        /// <summary>What a coordinator announces: one vault coin in, the destination paid the amount less the fee, change back to the vault.</summary>
        private FrostSigningStartRequest SigningStart(string wrh)
        {
            var prevTxid = new uint256(RandomUtils.GetBytes(32));
            const long coinSats = 200_000_000;
            var amountSats = (long)(Amount * 100_000_000M);
            const long feeSats = 2_000;
            var tx = Net.CreateTransaction();
            tx.Inputs.Add(new OutPoint(prevTxid, 1));
            tx.Outputs.Add(Money.Satoshis(amountSats - feeSats), _destAddr);
            tx.Outputs.Add(Money.Satoshis(coinSats - amountSats), _vaultAddr);
            var prevouts = new List<PinnedWithdrawalCoin> { new() { TxId = prevTxid.ToString(), Vout = 1, ValueSats = (ulong)coinSats, ScriptPubKeyHex = _vaultAddr.ScriptPubKey.ToHex() } };
            var spent = new[] { new TxOut(Money.Satoshis(coinSats), _vaultAddr.ScriptPubKey) };
            var sighash = Convert.ToHexString(tx.GetSignatureHashTaproot(tx.PrecomputeTransactionData(spent), new TaprootExecutionData(0) { SigHash = TaprootSigHash.Default }).ToBytes()).ToLowerInvariant();
            return new FrostSigningStartRequest
            {
                SessionId = Guid.NewGuid().ToString("N"), SmartContractUID = _vault, WithdrawalRequestHash = wrh, LeaderAddress = Owner, Timestamp = TimeUtil.GetTime(),
                LeaderSignature = "sig", SignerAddresses = new List<string> { "xV1", "xV2", "xV3" }, RequiredThreshold = 2,
                InputIndex = 0, InputCount = 1, UnsignedTxHex = tx.ToHex(), Prevouts = prevouts, AllInputSighashes = new List<string> { sighash }, MessageHash = sighash,
            };
        }

        [Fact]
        public void ASigner_RefusesAFrozenVaultsRequestThatTookNoEscrow_AndAgainAtRoundTwo()
        {
            var (ok, reason) = FrostSigningAuthorization.Authorize(SigningStart(PreEscrowWrh));
            Assert.False(ok);
            Assert.Contains(FrozenRefusal, reason);
            // What Round 2 asks again before it gives the share.
            Assert.Contains(FrozenRefusal, FrostSigningAuthorization.WithdrawalNoLongerSignable(PreEscrowWrh, _vault));
        }

        [Fact]
        public void ASigner_RefusesAFrozenVaultsRequestTakenUnderEscrow_Too()
        {
            var (ok, reason) = FrostSigningAuthorization.Authorize(SigningStart(EscrowedWrh));
            Assert.False(ok);
            Assert.Contains(FrozenRefusal, reason);
            Assert.Contains(FrozenRefusal, FrostSigningAuthorization.WithdrawalNoLongerSignable(EscrowedWrh, _vault));
        }

        [Fact]
        public void BeforeTheFreeze_AnUnwatchedVaultsRequestIsSignedAsBefore()
        {
            Globals.BitcoinAttestationHeight = TipHeight + 2; // the next block is not frozen yet: the migration window
            var (ok, reason) = FrostSigningAuthorization.Authorize(SigningStart(PreEscrowWrh));
            Assert.True(ok, reason);
            (ok, reason) = FrostSigningAuthorization.Authorize(SigningStart(EscrowedWrh));
            Assert.True(ok, reason);
            Assert.Null(FrostSigningAuthorization.WithdrawalNoLongerSignable(EscrowedWrh, _vault));
        }

        [Fact]
        public async Task TheCoordinator_StartsNoCeremony_ForAFrozenVaultsRequestThatTookNoEscrow()
        {
            var (success, vfxTxHash, btcTxHash, error, ceremony) = await VBTCService.CompleteWithdrawal(_vault, PreEscrowWrh);
            Assert.False(success);
            Assert.Contains(FrozenRefusal, error);
            Assert.Equal("", vfxTxHash);
            Assert.Equal("", btcTxHash);
            Assert.Null(ceremony);
        }

        [Fact]
        public async Task TheCoordinator_StartsNoCeremony_ForAFrozenVaultsRequestTakenUnderEscrow()
        {
            var (success, _, _, error, ceremony) = await VBTCService.CompleteWithdrawal(_vault, EscrowedWrh);
            Assert.False(success);
            Assert.Contains(FrozenRefusal, error);
            Assert.Null(ceremony);
        }
    }
}
