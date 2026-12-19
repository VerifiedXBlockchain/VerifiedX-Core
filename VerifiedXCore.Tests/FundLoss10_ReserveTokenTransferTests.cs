using System;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Fund-loss audit item 10 (Globals.ReserveTokenRulesHeight, owner decision: refuse rather than defer): a reserve
    /// account cannot send or burn fungible tokens. Token votes and every non-reserve sender are untouched.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FundLoss10_ReserveTokenTransferTests : IDisposable
    {
        private const long Gate = 1000;
        private const string Refused = "A reserve account cannot send, burn or mint fungible tokens, hand over, pause or ban";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _priorGate;
        private readonly string _reserve;
        private readonly string _normal;
        // The senders' keys: VerifyTX judges a sender's signature before the rule.
        private static PrivateKey _reserveKey = null!;
        private static string _reservePub = null!;
        private static PrivateKey _normalKey = null!;
        private static string _normalPub = null!;

        public FundLoss10_ReserveTokenTransferTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"fl10_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            _priorGate = Globals.ReserveTokenRulesHeight;
            Globals.ReserveTokenRulesHeight = Gate;
            DbContext.Initialize();
            // Not every key yields the xRBX prefix (the audit's own tests hit this); keep drawing until one does.
            do
            {
                _reserveKey = new PrivateKey("secp256k1");
                _reservePub = "04" + Convert.ToHexString(_reserveKey.publicKey().toString()).ToLowerInvariant();
                _reserve = ReserveAccount.GetHumanAddress(_reservePub);
            } while (!_reserve.StartsWith("xRBX", StringComparison.Ordinal));
            _normalKey = new PrivateKey("secp256k1");
            _normalPub = "04" + Convert.ToHexString(_normalKey.publicKey().toString()).ToLowerInvariant();
            _normal = AccountData.GetHumanAddress(_normalPub);
            // Senders with accounts: a sender without one is refused for that before the rules here.
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _reserve, Balance = 1M, Nonce = 0 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _normal, Balance = 1M, Nonce = 0 });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.ReserveTokenRulesHeight = _priorGate;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Transaction Token(string from, string function, TransactionType type = TransactionType.FTKN_TX, bool arrayForm = false)
        {
            var body = new { Function = function, ContractUID = "token:1", FromAddress = from, ToAddress = "RBdwbhyqwJCTnoNe1n7vTXPJqi5HKc6NTH", Amount = 10M };
            var tx = new Transaction
            {
                FromAddress = from, ToAddress = "RBdwbhyqwJCTnoNe1n7vTXPJqi5HKc6NTH", Amount = 0.0M, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = type,
                Data = arrayForm ? JsonConvert.SerializeObject(new[] { body }) : JsonConvert.SerializeObject(body),
            };
            tx.Build();
            var reserve = from.StartsWith("xRBX", StringComparison.Ordinal);
            tx.Signature = SignatureService.CreateSignature(tx.Hash, reserve ? _reserveKey : _normalKey, reserve ? _reservePub : _normalPub);
            return tx;
        }

        /// <summary>Re-audit (9 Oct 2026): the dispatchers run TokenTransfer() under every contract type and in the array Data form; so does the rule.</summary>
        [Theory]
        [InlineData(TransactionType.NFT_TX, false)]
        [InlineData(TransactionType.SC_TX, false)]
        [InlineData(TransactionType.TKNZ_TX, false)]
        [InlineData(TransactionType.FTKN_TX, true)]
        [InlineData(TransactionType.NFT_TX, true)]
        public async Task ReserveTokenMove_RefusedUnderEveryContractType_AndArrayData(TransactionType type, bool arrayForm)
        {
            Globals.LastBlock = new Block { Height = Gate - 1 };
            foreach (var function in new[] { "TokenTransfer()", "TokenBurn()", "TokenMint()", "TokenContractOwnerChange()", "TokenPause()", "TokenBanAddress()" })
            {
                var (ok, msg) = await TransactionValidatorService.VerifyTX(Token(_reserve, function, type, arrayForm));
                Assert.False(ok);
                Assert.StartsWith(Refused, msg);
                Assert.NotNull(LedgerIntegrityRules.ReserveTokenTransfer(Token(_reserve, function, type, arrayForm), Gate));
                Assert.Null(LedgerIntegrityRules.ReserveTokenTransfer(Token(_reserve, function, type, arrayForm), Gate - 1));
                Assert.Null(LedgerIntegrityRules.ReserveTokenTransfer(Token(_normal, function, type, arrayForm), Gate));
            }
            // A plain TX from a reserve is never a token move, whatever its Data says.
            Assert.Null(LedgerIntegrityRules.ReserveTokenTransfer(Token(_reserve, "TokenTransfer()", TransactionType.TX), Gate));
        }

        [Fact]
        public void ContractFunctionOf_ReadsBothDataForms()
        {
            Assert.Equal("TokenTransfer()", LedgerIntegrityRules.ContractFunctionOf(Token(_reserve, "TokenTransfer()").Data));
            Assert.Equal("TokenTransfer()", LedgerIntegrityRules.ContractFunctionOf(Token(_reserve, "TokenTransfer()", arrayForm: true).Data));
            Assert.Null(LedgerIntegrityRules.ContractFunctionOf("[]"));
            Assert.Null(LedgerIntegrityRules.ContractFunctionOf("not json"));
            Assert.Null(LedgerIntegrityRules.ContractFunctionOf(null));
            Assert.Null(LedgerIntegrityRules.ContractFunctionOf("\"a string\""));
        }

        [Theory]
        [InlineData("TokenTransfer()")]
        [InlineData("TokenBurn()")]
        [InlineData("TokenMint()")]
        [InlineData("TokenContractOwnerChange()")]
        [InlineData("TokenPause()")]
        [InlineData("TokenBanAddress()")]
        public async Task ReserveTokenMove_RefusedAtGate_NotBelow(string function)
        {
            Globals.LastBlock = new Block { Height = Gate - 2 };
            var (_, msgBelow) = await TransactionValidatorService.VerifyTX(Token(_reserve, function));
            Assert.DoesNotContain(Refused, msgBelow);

            Globals.LastBlock = new Block { Height = Gate - 1 };
            var (ok, msg) = await TransactionValidatorService.VerifyTX(Token(_reserve, function));
            Assert.False(ok);
            Assert.StartsWith(Refused, msg);
        }

        [Fact]
        public async Task TokenVoteFromReserve_AndNormalSenders_Untouched()
        {
            Globals.LastBlock = new Block { Height = Gate + 1 };
            var (_, vote) = await TransactionValidatorService.VerifyTX(Token(_reserve, "TokenVoteTopicCast()"));
            Assert.DoesNotContain(Refused, vote);
            var (_, normal) = await TransactionValidatorService.VerifyTX(Token(_normal, "TokenTransfer()"));
            Assert.DoesNotContain(Refused, normal);
        }

        [Fact]
        public async Task BlockPath_JudgesAtTheBlocksHeight()
        {
            Globals.LastBlock = new Block { Height = Gate + 5000 };
            var (_, historical) = await TransactionValidatorService.VerifyTX(Token(_reserve, "TokenTransfer()"), blockDownloads: true, blockVerify: true, blockHeight: Gate - 1);
            Assert.DoesNotContain(Refused, historical);

            Globals.LastBlock = new Block { Height = 10 };
            var (ok, atGate) = await TransactionValidatorService.VerifyTX(Token(_reserve, "TokenTransfer()"), blockVerify: true, blockHeight: Gate);
            Assert.False(ok);
            Assert.StartsWith(Refused, atGate);
        }

        [Fact]
        public void Rule_IsPure()
        {
            Assert.NotNull(LedgerIntegrityRules.ReserveTokenTransfer(Token(_reserve, "TokenTransfer()"), Gate));
            Assert.Null(LedgerIntegrityRules.ReserveTokenTransfer(Token(_reserve, "TokenTransfer()"), Gate - 1));
            Assert.Null(LedgerIntegrityRules.ReserveTokenTransfer(Token(_reserve, "TokenVoteTopicCast()"), Gate));
            Assert.Null(LedgerIntegrityRules.ReserveTokenTransfer(Token(_normal, "TokenTransfer()"), Gate));
        }
    }
}
