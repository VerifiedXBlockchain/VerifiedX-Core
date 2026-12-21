using System.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// NEW-04 (found by the independent review; not in the audit; same class as VX-02): TokenTransfer(), TokenBurn() and
    /// TokenVoteTopicCast() took the holder from the transaction DATA ("FromAddress") and never compared it with the
    /// signer. The apply debited that holder, so anyone could sign a transaction moving or burning any holder's
    /// fungible tokens, or cast their vote. A negative Amount passed the balance check and minted.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NEW04_TokenSenderBindingTests : IDisposable
    {
        private const string TokenX = "4f1d0c2a9b8e4c7d8e1f2a3b4c5d6e7f:1790200000";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly (PrivateKey Key, string Pub, string Address) _victim = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _attacker = NewKey();

        public NEW04_TokenSenderBindingTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"new04_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 100 };

            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = TokenX,
                ContractData = VbtcTestContracts.TokenContractData(TokenX, _victim.Address, 1000),
                MinterAddress = _victim.Address,
                OwnerAddress = _victim.Address,
                IsToken = true,
                TokenDetails = new TokenDetails { TokenName = "X", TokenTicker = "X", StartingSupply = 1000, CurrentSupply = 1000, ContractOwner = _victim.Address, DecimalPlaces = 2, TokenBurnable = true },
            });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = _victim.Address, Balance = 100M, Nonce = 0,
                TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount(TokenX, "X", "X", 1000M, 2, 0) },
            });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = _attacker.Address, Balance = 100M, Nonce = 0,
                TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount(TokenX, "X", "X", 5M, 2, 0) },
            });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey, string, string) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        /// <summary>A token TX shaped exactly as TokenContractService builds it, signed by <paramref name="signer"/>.</summary>
        private static Transaction TokenTx((PrivateKey Key, string Pub, string Address) signer, string to, TransactionType type, object data)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = signer.Address,
                ToAddress = to,
                Amount = 0.0M,
                Fee = 0,
                Nonce = 0,
                TransactionType = type,
                Data = JsonConvert.SerializeObject(data),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        private Transaction Transfer((PrivateKey, string, string Address) signer, string dataFrom, string to, decimal amount) =>
            TokenTx(signer, to, TransactionType.FTKN_TX,
                new { Function = "TokenTransfer()", ContractUID = TokenX, FromAddress = dataFrom, ToAddress = to, Amount = amount, TokenTicker = "X", TokenName = "X" });

        [Fact]
        public async Task NEW04_PoC_AttackerSignsTransferOfTheVictimsTokens_Refused()
        {
            var (ok, message) = await TransactionValidatorService.VerifyTX(Transfer(_attacker, _victim.Address, _attacker.Address, 1000M));
            Assert.False(ok);
            Assert.Contains("FromAddress must be the transaction signer", message);
        }

        [Fact]
        public async Task NEW04_Control_HolderTransfersOwnTokens_Accepted()
        {
            var (ok, message) = await TransactionValidatorService.VerifyTX(Transfer(_victim, _victim.Address, _attacker.Address, 10M));
            Assert.True(ok, message);
        }

        [Fact]
        public async Task NEW04_NegativeAmount_Refused()
        {
            var (ok, message) = await TransactionValidatorService.VerifyTX(Transfer(_attacker, _attacker.Address, _victim.Address, -500M));
            Assert.False(ok);
            Assert.Contains("greater than zero", message);
        }

        [Fact]
        public async Task NEW04_CreditToADifferentAddressThanTheTransaction_Refused()
        {
            var tx = TokenTx(_victim, _attacker.Address, TransactionType.FTKN_TX,
                new { Function = "TokenTransfer()", ContractUID = TokenX, FromAddress = _victim.Address, ToAddress = "xSOMEONE_ELSE", Amount = 1M, TokenTicker = "X", TokenName = "X" });
            var (ok, message) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(ok);
            Assert.Contains("ToAddress must be", message);
        }

        [Fact]
        public async Task NEW04_PoC_AttackerBurnsTheVictimsTokens_Refused()
        {
            var tx = TokenTx(_attacker, "Token_Base", TransactionType.FTKN_BURN,
                new { Function = "TokenBurn()", ContractUID = TokenX, FromAddress = _victim.Address, Amount = 1000M, TokenTicker = "X", TokenName = "X" });
            var (ok, message) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(ok);
            Assert.Contains("FromAddress must be the transaction signer", message);
        }

        [Fact]
        public async Task NEW04_NegativeBurn_Refused()
        {
            var tx = TokenTx(_attacker, "Token_Base", TransactionType.FTKN_BURN,
                new { Function = "TokenBurn()", ContractUID = TokenX, FromAddress = _attacker.Address, Amount = -1000M, TokenTicker = "X", TokenName = "X" });
            var (ok, message) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(ok);
            Assert.Contains("greater than zero", message);
        }

        [Fact]
        public async Task NEW04_PoC_AttackerCastsTheVictimsVote_Refused()
        {
            var tx = TokenTx(_attacker, _victim.Address, TransactionType.FTKN_TX,
                new { Function = "TokenVoteTopicCast()", ContractUID = TokenX, FromAddress = _victim.Address, TopicUID = "topic-1", VoteType = 1 });
            var (ok, message) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(ok);
            Assert.Contains("vote FromAddress must be the transaction signer", message);
        }

        // ── Follow-up: the legacy "Token_Base" shape in the chain history (replay scan) ─────

        [Fact]
        public async Task NEW04_FollowUp_LegacyTokenBaseShape_StillAccepted()
        {
            // Older wallets sent TokenTransfer() to "Token_Base" with the recipient only in the data; 193 testnet
            // transactions have this shape, so refusing it would stop a resync.
            var tx = TokenTx(_victim, "Token_Base", TransactionType.FTKN_TX,
                new { Function = "TokenTransfer()", ContractUID = TokenX, FromAddress = _victim.Address, ToAddress = _attacker.Address, Amount = 10M, TokenTicker = "X", TokenName = "X" });
            var (ok, message) = await TransactionValidatorService.VerifyTX(tx);
            Assert.True(ok, message);
        }

        [Fact]
        public async Task NEW04_FollowUp_LegacyTokenBaseShape_StillBoundToTheSigner()
        {
            var tx = TokenTx(_attacker, "Token_Base", TransactionType.FTKN_TX,
                new { Function = "TokenTransfer()", ContractUID = TokenX, FromAddress = _victim.Address, ToAddress = _attacker.Address, Amount = 10M, TokenTicker = "X", TokenName = "X" });
            var (ok, message) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(ok);
            Assert.Contains("FromAddress must be the transaction signer", message);
        }

        // ── NEW-09 (third review): a token transfer to oneself minted ──────────────────────

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NEW09_PoC_TokenTransferToSelf_Refused(bool legacyShape)
        {
            // StateData.TokenTransfer loads from/to as two copies and saves the stale recipient copy last: a self
            // transfer of 100 turned 100 into 200 with CurrentSupply unchanged (found by the third review, PoC H/B).
            var tx = TokenTx(_victim, legacyShape ? "Token_Base" : _victim.Address, TransactionType.FTKN_TX,
                new { Function = "TokenTransfer()", ContractUID = TokenX, FromAddress = _victim.Address, ToAddress = _victim.Address, Amount = 100M, TokenTicker = "X", TokenName = "X" });
            var (ok, message) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(ok);
            Assert.Contains("own address", message);
        }

        // ── NEW-12 (fourth review): apply handlers ran without await ───────────────────────

        private static decimal TokenBalanceOf(string address) =>
            StateData.GetSpecificAccountStateTrei(address)?.TokenAccounts?.FirstOrDefault(t => t.SmartContractUID == TokenX)?.Balance ?? 0M;

        [Fact]
        public async Task NEW12_TokenTransferApply_IsCompleteWhenUpdateTreisReturns()
        {
            // TokenTransfer (and nine other async apply handlers) was started without await, so UpdateTreis returned -
            // and the next transaction or block was applied - while its account writes were still pending.
            var tx = Transfer(_victim, _victim.Address, _attacker.Address, 10M);
            tx.Height = 101;
            var block = new Block { Height = 101, StateRoot = "root", Transactions = new List<Transaction> { tx } };
            Assert.True(await StateData.UpdateTreis(block));
            Assert.Equal(990M, TokenBalanceOf(_victim.Address));
            Assert.Equal(15M, TokenBalanceOf(_attacker.Address));
        }

        /// <summary>
        /// Two transfers of one sender's ADNR in one block both pass validation (each read against the state before the
        /// block); the second found no name at apply and looped for good, and once NEW-12 awaited it every node stopped
        /// on that block (fifth review, round 26).
        /// </summary>
        [Fact]
        public async Task TwoTransfersOfOneAdnr_InOneBlock_DoNotStopTheBlock()
        {
            Adnr.GetAdnr()!.InsertSafe(new Adnr { Address = _victim.Address, Name = "victimname.vfx", TxHash = "h", Timestamp = 1 });
            VerifiedXCore.Models.Transaction Move(string to, long nonce) => new()
            {
                FromAddress = _victim.Address, ToAddress = to, Amount = 0M, Fee = 0M, Nonce = nonce, Timestamp = 1_700_000_000,
                TransactionType = TransactionType.ADNR, Data = "{\"Function\":\"AdnrTransfer()\"}", Hash = "adnr" + nonce, Height = 101,
            };
            var block = new Block { Height = 101, StateRoot = "root", Transactions = new List<VerifiedXCore.Models.Transaction> { Move(_attacker.Address, 0), Move(_victim.Address + "x", 1) } };
            var apply = StateData.UpdateTreis(block);
            Assert.Same(apply, await Task.WhenAny(apply, Task.Delay(10_000)));
            Assert.Equal(_attacker.Address, Adnr.GetAdnr()!.FindOne(x => x.Name == "victimname.vfx").Address);
        }

        [Theory]
        [InlineData("upper")]
        [InlineData("softhyphen")]
        public async Task NEW09_FollowUp_AliasOfTheSendersOwnAddress_Refused(string kind)
        {
            // Fourth review (PoC R4_NEW09_Bypass_LegacyShape_AliasedSelf: 1000 -> 2000): the legacy "Token_Base" shape
            // skips the recipient binding, and the apply resolves an aliased recipient to the sender's own account.
            var alias = kind == "upper" ? _victim.Address.ToUpperInvariant() : _victim.Address.Insert(3, "­");
            var tx = TokenTx(_victim, "Token_Base", TransactionType.FTKN_TX,
                new { Function = "TokenTransfer()", ContractUID = TokenX, FromAddress = _victim.Address, ToAddress = alias, Amount = 100M, TokenTicker = "X", TokenName = "X" });
            var (ok, message) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(ok);
            Assert.Contains("own account", message);
        }

        [Fact]
        public async Task NEW09_FollowUp2_SenderRecordKeyedByAnAlias_Refused()
        {
            // Fifth review (PoC R5_New09_AliasKeyedRecord_BypassesResolvesToSender: 100 -> 200): the sender's own record
            // was created under an alias key, so its Key differed from the sender's address text.
            var a = NewKey();
            var alias = a.Item3.Insert(5, "­");
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = alias, Balance = 100M, Nonce = 0,
                TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount(TokenX, "X", "X", 100M, 2, 0) },
            });
            Assert.Equal(alias, StateData.GetSpecificAccountStateTrei(a.Item3)!.Key); // the lookup of A lands on the alias record
            var tx = TokenTx(a, "Token_Base", TransactionType.FTKN_TX,
                new { Function = "TokenTransfer()", ContractUID = TokenX, FromAddress = a.Item3, ToAddress = alias, Amount = 100M, TokenTicker = "X", TokenName = "X" });
            var (ok, message) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(ok);
            Assert.Contains("own account", message);
        }
    }
}
