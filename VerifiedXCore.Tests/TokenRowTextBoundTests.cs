using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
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
    /// From Globals.ContractTextBoundHeight a contract's state row carries a token name and ticker no longer than a token
    /// deploy may declare, whichever transaction's change is written: a deploy, a later call, a reserve's settled transfer.
    /// Below it a row keeps them as they are. (Which bodies are deployed as tokens: PathAudit2_VaultIdentityTests.)
    /// </summary>
    [Collection("DbContextSequential")]
    public class TokenRowTextBoundTests : IDisposable
    {
        private const long H = 200;
        private const int NameLimit = LedgerIntegrityRules.MaxTokenNameLength;
        private const int TickerLimit = LedgerIntegrityRules.MaxTokenTickerLength;
        private const int LongName = NameLimit + 6;
        private const int LongTicker = TickerLimit + 4;

        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"rowtext_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly (long Audit, long Row, long Bond) _prior = (Globals.PathAuditRulesHeight, Globals.ContractTextBoundHeight, Globals.ValidatorBondHeight);
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _other = NewKey();

        public TokenRowTextBoundTests()
        {
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.PathAuditRulesHeight = 50;
            Globals.ContractTextBoundHeight = H;
            Globals.ValidatorBondHeight = long.MaxValue;                     // no bonds in this state: a block is applied in full
            Globals.LastBlock = new Block { Height = H - 1 };
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 100M, Nonce = 0, TokenAccounts = new List<TokenAccount>() });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            (Globals.PathAuditRulesHeight, Globals.ContractTextBoundHeight, Globals.ValidatorBondHeight) = _prior;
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

        private Transaction Tx(TransactionType type, string to, object data)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = to, Amount = 0.0M, Fee = 0,
                Nonce = StateData.GetSpecificAccountStateTrei(_owner.Address)!.Nonce, TransactionType = type, Data = JsonConvert.SerializeObject(data),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        private Transaction Deploy(string uid, SmartContractFeatures feature) =>
            Tx(TransactionType.FTKN_MINT, _owner.Address, new[] { new { Function = "TokenDeploy()", ContractUID = uid, Data = VbtcTestContracts.BuildContractData(uid, _owner.Address, new List<SmartContractFeatures> { feature }), MD5List = "NA" } });

        private static SmartContractFeatures Token(string name, string ticker) => new()
        {
            FeatureName = FeatureName.Token,
            FeatureFeatures = Newtonsoft.Json.Linq.JObject.FromObject(new TokenFeature { TokenName = name, TokenTicker = ticker, TokenDecimalPlaces = 2, TokenSupply = 1_000, TokenBurnable = true }),
        };

        private static SmartContractFeatures TokenizationV2(string name, string ticker) => new()
        {
            FeatureName = FeatureName.TokenizationV2,
            FeatureFeatures = new TokenizationV2Feature { AssetName = name, AssetTicker = ticker, DepositAddress = "tb1p", Version = 2, ValidatorAddressesSnapshot = new List<string> { "x" }, FrostGroupPublicKey = "02", RequiredThreshold = 51, DKGProof = "p", ProofBlockHeight = 1, CeremonyId = "c", ImageBase = "default" },
        };

        private static Task<bool> Apply(long height, params Transaction[] txs) =>
            StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = txs.ToList() });

        /// <summary>Applies a block with a transaction block validation accepts at its height.</summary>
        private static async Task ValidateAndApply(long height, Transaction tx)
        {
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, height, TimeUtil.GetTime());
            Assert.True(ok, why);
            Assert.True(await Apply(height, tx));
        }

        private static SmartContractStateTrei Row(string uid) => SmartContractStateTrei.GetSmartContractState(uid)!;
        private static (int, int) TextOf(string uid) => (Row(uid).TokenDetails!.TokenName.Length, Row(uid).TokenDetails!.TokenTicker.Length);

        [Fact]
        public async Task AnOrdinaryToken_IsDeployed_AndKeepsItsNameThroughLaterCalls()
        {
            const string uid = "6b1d0c2a9b8e4c7d8e1f2a3b4c5d6e7f:1790200001";
            var (name, ticker) = (new string('N', NameLimit), new string('T', TickerLimit));
            await ValidateAndApply(H, Deploy(uid, Token(name, ticker)));
            await ValidateAndApply(H + 1, Tx(TransactionType.FTKN_TX, "Token_Base", new { Function = "TokenBanAddress()", ContractUID = uid, FromAddress = _owner.Address, BanAddress = _other.Address }));
            var details = Row(uid).TokenDetails!;
            Assert.Equal((name, ticker, 1_000M), (details.TokenName, details.TokenTicker, details.CurrentSupply));
            Assert.Equal(_other.Address, Assert.Single(details.AddressBlackList!));
        }

        /// <summary>
        /// The first write of a row, as a replay or a rebuild makes it: the block is applied without asking again whether its
        /// transactions are valid. Either feature's name and ticker are held to the limits.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheRowADeployWrites_HoldsItsNameAndTicker_FromTheHeight(bool tokenizationV2)
        {
            SmartContractFeatures Feature() => tokenizationV2
                ? TokenizationV2(new string('n', LongName), new string('t', LongTicker))
                : Token(new string('n', LongName), new string('t', LongTicker));
            var (below, from) = (Guid.NewGuid().ToString("N") + ":1790200002", Guid.NewGuid().ToString("N") + ":1790200003");
            Assert.True(await Apply(H - 1, Deploy(below, Feature())));
            Assert.Equal((LongName, LongTicker), TextOf(below));
            Assert.True(await Apply(H, Deploy(from, Feature())));
            Assert.Equal((new string('n', NameLimit), new string('t', TickerLimit)), (Row(from).TokenDetails!.TokenName, Row(from).TokenDetails!.TokenTicker));
        }

        /// <summary>A token written before the height with a longer name and ticker, that its owner holds some of.</summary>
        private string LongRow(string? owner = null, string? nextOwner = null, decimal startingSupply = 1_000M)
        {
            var uid = Guid.NewGuid().ToString("N") + ":1790200009";
            var tip = Globals.LastBlock;
            Globals.LastBlock = new Block { Height = H - 10 };
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = VbtcTestContracts.TokenContractData(uid, _owner.Address, 1_000), MinterAddress = _owner.Address, OwnerAddress = owner ?? _owner.Address, IsToken = true,
                NextOwner = nextOwner, IsLocked = nextOwner != null,
                TokenDetails = new TokenDetails
                {
                    TokenName = new string('n', LongName), TokenTicker = new string('t', LongTicker), ContractOwner = owner ?? _owner.Address, DecimalPlaces = 2,
                    StartingSupply = startingSupply, CurrentSupply = 1_000M, TokenVoting = true, TokenBurnable = true, TokenMintable = true,
                    TokenTopicList = new List<TokenVoteTopic> { new() { SmartContractUID = uid, TopicUID = "old" + uid, TopicName = "n", TopicDescription = "d", VotingEndDate = TimeUtil.GetTime() + 86_400 } },
                },
            });
            var account = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            account.TokenAccounts!.Add(TokenAccount.CreateTokenAccount(uid, new string('n', LongName), new string('t', LongTicker), 1_000M, 2, 0));
            StateData.GetAccountStateTrei().UpdateSafe(account);
            Globals.LastBlock = tip;
            Assert.Equal((LongName, LongTicker), TextOf(uid));
            return uid;
        }

        /// <summary>
        /// Every call that writes a token contract's row, valid and applied in a block one below the height and at it: it makes
        /// the same change, and from the height the row holds the name and ticker at the limits.
        /// </summary>
        [Theory]
        [InlineData("TokenBanAddress()")]
        [InlineData("TokenVoteTopicCreate()")]
        [InlineData("TokenVoteTopicCast()")]
        [InlineData("TokenPause()")]
        [InlineData("TokenMint()")]
        [InlineData("TokenBurn()")]
        [InlineData("TokenContractOwnerChange()")]
        public async Task EveryCallThatWritesTheRow_HoldsItsNameAndTicker_FromTheHeight(string function)
        {
            Transaction Call(string uid) => Tx(TransactionType.FTKN_TX, function == "TokenContractOwnerChange()" ? _other.Address : "Token_Base", new
            {
                Function = function, ContractUID = uid, FromAddress = _owner.Address, ToAddress = _other.Address, BanAddress = _other.Address, Pause = true, Amount = 5M, TopicUID = "old" + uid, VoteType = VoteType.Yes,
                TokenVoteTopic = new TokenVoteTopic { SmartContractUID = uid, TopicUID = "new", TopicName = "n", TopicDescription = "d", VotingEndDate = TimeUtil.GetTime() + 86_400 },
            });
            string Written(string uid) => JsonConvert.SerializeObject(new
            {
                Row(uid).OwnerAddress, Row(uid).Nonce, Row(uid).TokenDetails!.ContractOwner, Row(uid).TokenDetails!.IsPaused, Row(uid).TokenDetails!.CurrentSupply, Row(uid).TokenDetails!.AddressBlackList,
                Topics = Row(uid).TokenDetails!.TokenTopicList.Select(t => (t.TopicUID == "new", t.VoteYes)),
            });
            var startingSupply = function == "TokenMint()" ? 0M : 1_000M;       // only a token deployed with none is minted

            var below = LongRow(startingSupply: startingSupply);
            var before = Written(below);
            await ValidateAndApply(H - 1, Call(below));
            Assert.NotEqual(before, Written(below));                            // the call wrote the row ...
            Assert.Equal((LongName, LongTicker), TextOf(below));                // ... and left its name whole

            var from = LongRow(startingSupply: startingSupply);
            await ValidateAndApply(H, Call(from));
            Assert.Equal(Written(below), Written(from));
            Assert.Equal((NameLimit, TickerLimit), TextOf(from));
        }

        /// <summary>
        /// A reserve's delayed change of a token contract's owner is written after its block, when the next one is not known:
        /// it follows the rule of the block it settles after, the same live and in a rebuild.
        /// </summary>
        [Theory]
        [InlineData(H - 1, LongName, LongTicker)]
        [InlineData(H, NameLimit, TickerLimit)]
        public async Task ASettledOwnerChange_FollowsTheRuleOfTheBlockItSettlesAfter(long settledAfter, int name, int ticker)
        {
            const string reserve = "xRBXReserveOwner000000000000000000";
            var uid = LongRow(reserve, _other.Address);
            var row = new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = new string('c', 64), FromAddress = reserve, ToAddress = _other.Address, Amount = 0M, TransactionType = TransactionType.FTKN_TX,
                ReserveTransactionStatus = ReserveTransactionStatus.Pending, ConfirmTimestamp = TimeUtil.GetTime() - 10, UnlockTime = TimeUtil.GetTime() - 10, Signature = "s", Height = H - 20,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "TokenContractOwnerChange()", ContractUID = uid, FromAddress = reserve, ToAddress = _other.Address } }),
            };
            ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(row);
            var block = new Block { Height = settledAfter, Timestamp = TimeUtil.GetTime() };
            Globals.LastBlock = block;
            Assert.True(await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { row }, block));
            Assert.Equal(_other.Address, Row(uid).OwnerAddress);
            Assert.Equal((name, ticker), TextOf(uid));
        }

        /// <summary>The asynchronous writer and the writer of several rows at once hold them too.</summary>
        [Fact]
        public async Task TheOtherWritersOfARow_HoldItsNameAndTicker_FromTheHeight()
        {
            var rows = SmartContractStateTrei.GetSCST()!;
            var (one, two) = (LongRow(), LongRow());
            Assert.True(await rows.UpdateSafeAsync(Row(one)));                  // the tip is H - 1: written for the next block
            Assert.Equal((NameLimit, TickerLimit), TextOf(one));
            Assert.Equal(1, rows.UpdateSafe(new[] { Row(two) }));
            Assert.Equal((NameLimit, TickerLimit), TextOf(two));
        }
    }
}
