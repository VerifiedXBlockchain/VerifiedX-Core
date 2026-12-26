using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.P2P;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A raw route answers a transaction as its peers judge it beside its sender's waiting ones: one they refuse for them is
    /// answered "Not broadcast" and stays out of the pool, one they take is sent. Each case is asked of a peer first (the hub
    /// method peers call, over the same pool), then submitted through the route.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class RawSendWaitingOverspendTests : IDisposable
    {
        private const string Vault = "8b7b7b7b7b7b7b7b7b7b7b7b7b7b7b7b:1790500000";
        private const string V1Vault = "8c7c7c7c7c7c7c7c7c7c7c7c7c7c7c7c:1790500001";
        private const string Token = "8d7d7d7d7d7d7d7d7d7d7d7d7d7d7d7d:1790500002";
        private const string Nft = "8e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e:1790500003";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorProofRules = Globals.PrivateTxProofRulesHeight;
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _sender = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _other = NewKey();

        public RawSendWaitingOverspendTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"rawwaiting_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Globals.MempoolNullifiers.Clear();
            PrivateRawTxService.ClearPending();
            Globals.LastBlock = new Block { Height = 1001, Timestamp = TimeUtil.GetTime() };

            // The sender received 1.2 vBTC on a vault it does not own, and 5 of an older one.
            SaveVault(Vault, VbtcTestContracts.VbtcV2ContractData, 1.2M);
            SaveVault(V1Vault, VbtcTestContracts.BuildContractData(V1Vault, _owner.Address, new List<SmartContractFeatures>
            {
                new SmartContractFeatures
                {
                    FeatureName = FeatureName.Tokenization,
                    FeatureFeatures = JObject.FromObject(new TokenizationFeature { AssetName = "vBTC", AssetTicker = "vBTC", DepositAddress = "tb1qfixturedeposit", PublicKeyProofs = "p", ImageBase = "default" }),
                },
            }, name: "V1 Fixture"), 5M);
            // It holds 100 of a token, and owns an NFT.
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Token, ContractData = VbtcTestContracts.TokenContractData(Token, _owner.Address, 1000),
                MinterAddress = _owner.Address, OwnerAddress = _owner.Address, IsToken = true,
                TokenDetails = new TokenDetails { TokenName = "T", TokenTicker = "T", StartingSupply = 1000, CurrentSupply = 1000, ContractOwner = _owner.Address, DecimalPlaces = 2, TokenBurnable = true },
            });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = Nft, ContractData = NftBody, MinterAddress = _sender.Address, OwnerAddress = _sender.Address });
            foreach (var who in new[] { _owner, _sender, _other })
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
                {
                    Key = who.Address, Balance = 120M, Nonce = 0,
                    TokenAccounts = who == _sender ? new List<TokenAccount> { TokenAccount.CreateTokenAccount(Token, "T", "T", 100M, 2, 0) } : null,
                });
        }

        private string? _nftBody;
        private string NftBody => _nftBody ??= VbtcTestContracts.BuildContractData(Nft, _sender.Address, null);

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Globals.MempoolNullifiers.Clear();
            PrivateRawTxService.ClearPending();
            Globals.PrivateTxProofRulesHeight = _priorProofRules;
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

        private void SaveVault(string uid, string contractData, decimal received)
        {
            SmartContractStateTrei.DeleteSmartContract(new SmartContractStateTrei { SmartContractUID = uid });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = contractData, MinterAddress = _owner.Address, OwnerAddress = _owner.Address,
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX>
                {
                    new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = _sender.Address, Amount = received },
                },
            });
        }

        private Transaction Signed(TransactionType type, decimal amount, long nonce, object? data = null, string? to = null)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _sender.Address, ToAddress = to ?? _other.Address, Amount = amount.ToNormalizeDecimal(), Fee = 0, Nonce = nonce,
                TransactionType = type, Data = data is string s ? s : data == null ? null : JsonConvert.SerializeObject(data),
            };
            tx.Fee = decimal.Parse(FeeCalcService.CalculateTXFee(tx).ToString("0.############")); // as a JSON number keeps it
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _sender.Key, _sender.Pub);
            return tx;
        }

        private Transaction Pay(decimal amount, long nonce) => Signed(TransactionType.TX, amount, nonce);

        private Transaction SendVbtc(decimal amount, long nonce) => Signed(TransactionType.VBTC_V2_TRANSFER, 0M, nonce,
            new { Function = "TransferVBTCV2()", ContractUID = Vault, FromAddress = _sender.Address, ToAddress = _other.Address, Amount = amount });

        /// <summary>What another transaction, mined meanwhile, leaves the sender: its VFX balance is now <paramref name="vfx"/>.</summary>
        private void BalanceIsNow(decimal vfx)
        {
            var accounts = StateData.GetAccountStateTrei();
            var account = accounts.FindOne(x => x.Key == _sender.Address);
            account.Balance = vfx;
            accounts.UpdateSafe(account);
        }

        /// <summary>Submits as a wallet does: Data as the JSON value it is.</summary>
        private static async Task<JObject> Submit(Transaction tx)
        {
            var body = JObject.Parse(JsonConvert.SerializeObject(tx));
            if (tx.Data != null) body["Data"] = JToken.Parse(tx.Data);
            return JObject.Parse(await new TXV1Controller().SendRawTransaction(body));
        }

        private static async Task Waits(Transaction tx)
        {
            var answer = await Submit(tx);
            Assert.True((string?)answer["Result"] == "Success", answer.ToString(Formatting.None));
        }

        private static string[] Pooled() => TransactionData.GetPool().FindAll().Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal).ToArray();

        private static int _peer;

        /// <summary>What a peer with this pool answers <paramref name="tx"/>, through the hub method peers call; the pool is left as it was.</summary>
        private static async Task<bool> APeerTakes(Transaction tx)
        {
            var before = Pooled();
            var taken = await ArrivesFromAPeer(tx);
            if (!before.Contains(tx.Hash)) TransactionData.GetPool().DeleteManySafe(x => x.Hash == tx.Hash);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            MempoolNullifierTracker.ReleaseClaimsIfNotPooled(tx.Hash);
            Assert.Equal(before, Pooled());
            return taken;
        }

        /// <summary>Whether this node takes <paramref name="tx"/> from a peer, through the hub method peers call; it waits then.</summary>
        private static async Task<bool> ArrivesFromAPeer(Transaction tx, bool atTheValidatorHub = false)
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse($"172.28.0.{Interlocked.Increment(ref _peer)}"));
            features.Set(connection.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            var copy = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;
            var answer = atTheValidatorHub ? await new P2PValidatorServer { Context = context.Object }.SendTxToMempoolVals(copy) : await new P2PServer { Context = context.Object }.SendTxToMempool(copy);
            return answer is "ATMP" or "AIMP";
        }

        private static void IsNotBroadcast(string? message, params Transaction[] waiting)
        {
            Assert.StartsWith("Not broadcast", message);
            Assert.Equal(waiting.Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal), Pooled());
        }

        /// <summary>Payments of 60 and 50 wait, each within the 100 VFX the sender holds by now and not both.</summary>
        private async Task<Transaction[]> TwoPaymentsWaitThatNoLongerFitTogether()
        {
            var (first, second) = (Pay(60M, 0), Pay(50M, 1));
            await Waits(first);
            await Waits(second);
            BalanceIsNow(100M);
            return new[] { first, second };
        }

        [Fact]
        public async Task SendRawTransaction_WhenWaitingPaymentsNoLongerFitTogether_AnswersNotBroadcast_AsPeersRefuseIt()
        {
            var waiting = await TwoPaymentsWaitThatNoLongerFitTogether();
            var transfer = Pay(1M, 2);
            Assert.False(await APeerTakes(transfer));

            var answer = await Submit(transfer);

            Assert.Equal("Fail", (string?)answer["Result"]);
            IsNotBroadcast((string?)answer["Message"], waiting);
        }

        [Theory]
        [InlineData(9, true)]
        [InlineData(10, false)]
        public async Task SendRawTransaction_BesideWaitingPaymentsThatFit_IsSentWhileAPeerTakesIt(int amount, bool taken)
        {
            var (first, second) = (Pay(60M, 0), Pay(50M, 1));
            await Waits(first);
            await Waits(second);
            var transfer = Pay(amount, 2); // of 120, less the fees
            Assert.Equal(taken, await APeerTakes(transfer));

            var answer = await Submit(transfer);

            Assert.True((string?)answer["Result"] == (taken ? "Success" : "Fail"), answer.ToString(Formatting.None));
            if (!taken) IsNotBroadcast((string?)answer["Message"], first, second);
            Assert.Equal(taken, Pooled().Contains(transfer.Hash));
        }

        [Fact]
        public async Task SendRawTransaction_WhenWaitingVbtcTransfersNoLongerFitTogether_AnswersNotBroadcast_AsPeersRefuseIt()
        {
            var (first, second) = (SendVbtc(0.6M, 0), SendVbtc(0.5M, 1));
            await Waits(first);
            await Waits(second);
            SaveVault(Vault, VbtcTestContracts.VbtcV2ContractData, 1.0M); // less than the two take
            var transfer = SendVbtc(0.1M, 2);
            Assert.False(await APeerTakes(transfer));

            var answer = await Submit(transfer);

            Assert.Equal("Fail", (string?)answer["Result"]);
            IsNotBroadcast((string?)answer["Message"], first, second);
        }

        [Fact]
        public async Task SendRawTransaction_ThatOverspendsWithNothingWaiting_AnswersNotBroadcast_AsPeersRefuseIt()
        {
            var sigInput = "raw" + Guid.NewGuid().ToString("N")[..8];
            var input = new VBTCTransferInput
            {
                SCUID = V1Vault, FromAddress = _sender.Address, Amount = 5M,
                Signature = SignatureService.CreateSignature(sigInput + _other.Address + _sender.Address, _sender.Key, _sender.Pub),
            };
            var transfer = Signed(TransactionType.TKNZ_TX, 0M, 0, new { Function = "TransferCoinMulti()", Inputs = new[] { input, input }, Amount = 10M, SignatureInput = sigInput });
            Assert.True((await TransactionValidatorService.VerifyTX(transfer)).Item1);
            Assert.False(await APeerTakes(transfer));

            var answer = await Submit(transfer);

            Assert.Equal("Fail", (string?)answer["Result"]);
            IsNotBroadcast((string?)answer["Message"]);
            Assert.StartsWith("Not broadcast: by itself it would overspend", (string?)answer["Message"]); // not "submit it again"
        }

        [Fact]
        public async Task SendRawTransferVBTCTx_WhenWaitingPaymentsNoLongerFitTogether_AnswersNotBroadcast_AndKeepsTheBuild()
        {
            var waiting = await TwoPaymentsWaitThatNoLongerFitTogether();
            var api = new VBTCController();
            var built = JObject.Parse(await api.GetRawTransferVBTCData(new VBTCTransferPayload { FromAddress = _sender.Address, ToAddress = _other.Address, SmartContractUID = Vault, Amount = 0.1M }));
            Assert.True((bool?)built["Success"] == true, built.ToString(Formatting.None));
            var hash = (string)built["Hash"]!;
            var signed = new RawVBTCTxSubmission { Hash = hash, Signature = SignatureService.CreateSignature(hash, _sender.Key, _sender.Pub), PublicKey = _sender.Pub };

            var refused = JObject.Parse(await api.SendRawTransferVBTCTx(signed));
            Assert.False((bool)refused["Success"]!);
            IsNotBroadcast((string?)refused["Message"], waiting);

            // Once one of them is mined and the other fits, the same build is sent.
            var mined = waiting[0].Hash;
            Assert.Equal(1, TransactionData.GetPool().DeleteManySafe(x => x.Hash == mined));
            var sent = JObject.Parse(await api.SendRawTransferVBTCTx(signed));
            Assert.True((bool)sent["Success"]!, sent.ToString(Formatting.None));
            Assert.Contains(hash, Pooled());
        }

        [Fact]
        public async Task SendRawPrivateTx_AShieldWhenWaitingPaymentsNoLongerFitTogether_AnswersNotBroadcast_AndKeepsTheBuild()
        {
            Globals.PrivateTxProofRulesHeight = 999_999_999_999; // a shield without a proof: this is about its sender's VFX
            var waiting = await TwoPaymentsWaitThatNoLongerFitTogether();
            var to = ShieldedHdDerivation.DeriveShieldedKeyMaterial(string.Concat(Enumerable.Repeat("01", 64)), ShieldedAddressConstants.DefaultBip44CoinType, 21);
            var build = PrivateRawTxService.BuildShield(_sender.Address, to.ZfxAddress, 2M, null, null, DbContext.DB_Privacy, Globals.LastBlock.Height + 1);
            Assert.True(build.Success, build.Message);
            var signature = SignatureService.CreateSignature(build.Hash!, _sender.Key, _sender.Pub);
            build.Transaction!.Signature = signature;
            Assert.False(await APeerTakes(build.Transaction));

            var api = new PrivacyV1Controller();
            var refused = JObject.Parse(await api.SendRawPrivateTx(new RawPrivateTxSubmission { Hash = build.Hash!, Signature = signature }));
            Assert.False((bool)refused["Success"]!);
            IsNotBroadcast((string?)refused["Message"], waiting);

            var mined = waiting[0].Hash;
            Assert.Equal(1, TransactionData.GetPool().DeleteManySafe(x => x.Hash == mined));
            var sent = JObject.Parse(await api.SendRawPrivateTx(new RawPrivateTxSubmission { Hash = build.Hash!, Signature = signature }));
            Assert.True((bool)sent["Success"]!, sent.ToString(Formatting.None));
            Assert.Contains(build.Hash, Pooled());
        }

        private Transaction SendToken(long nonce) => Signed(TransactionType.NFT_TX, 0M, nonce,
            new { Function = "TokenTransfer()", ContractUID = Token, FromAddress = _sender.Address, ToAddress = _other.Address, Amount = 1M, TokenTicker = "T", TokenName = "T" });

        private Transaction CallNft(string function, TransactionType type, long nonce) => Signed(type, 0M, nonce,
            new[] { new { Function = function, ContractUID = Nft, ToAddress = _other.Address, Data = NftBody, Locators = "NA", MD5List = "NA" } });

        /// <summary>
        /// A token transfer may be sent as an NFT transaction, its Data an object and not the array an NFT call carries. Waiting,
        /// it is no reason to refuse its sender's NFT transfer or burn.
        /// </summary>
        [Theory]
        [InlineData("Transfer()", TransactionType.NFT_TX)]
        [InlineData("Burn()", TransactionType.NFT_BURN)]
        public async Task SendRawTransaction_AnNftCallBesideAWaitingTokenTransferSentAsAnNftTransaction_IsSentAndAPeerTakesIt(string function, TransactionType type)
        {
            await Waits(SendToken(0));
            var call = CallNft(function, type, 1);
            Assert.True(await APeerTakes(call));

            var answer = await Submit(call);

            Assert.True((string?)answer["Result"] == "Success", answer.ToString(Formatting.None));
            Assert.Contains(call.Hash, Pooled());
        }

        /// <summary>A token owner's waiting call that moves no token, with an Amount that is no number, is no reason to refuse its token transfer.</summary>
        [Fact]
        public async Task SendRawTransaction_ATokenTransferBesideAWaitingTokenCallWhoseAmountIsNoNumber_IsSentAndAPeerTakesIt()
        {
            var token = SmartContractStateTrei.GetSmartContractState(Token)!;
            token.TokenDetails!.ContractOwner = _sender.Address;
            SmartContractStateTrei.UpdateSmartContract(token);
            var pause = Signed(TransactionType.NFT_TX, 0M, 0, new { Function = "TokenPause()", ContractUID = Token, FromAddress = _sender.Address, Pause = true, Amount = "none" }, "Token_Base");
            await Waits(pause);
            var send = SendToken(1);
            Assert.True(await APeerTakes(send));

            var answer = await Submit(send);

            Assert.True((string?)answer["Result"] == "Success", answer.ToString(Formatting.None));
            Assert.Contains(send.Hash, Pooled());
        }

        /// <summary>
        /// The producer compares its pool the same way: an NFT call and a token transfer of one sender are both proposed, as
        /// every validator accepts them, whichever comes first, and neither is deleted.
        /// </summary>
        [Theory]
        [InlineData("Transfer()", TransactionType.NFT_TX, false)]
        [InlineData("Transfer()", TransactionType.NFT_TX, true)]
        [InlineData("Burn()", TransactionType.NFT_BURN, false)]
        [InlineData("Burn()", TransactionType.NFT_BURN, true)]
        public async Task AProducer_ProposesAnNftCallAndATokenTransferOfOneSender_AndDeletesNeither(string function, TransactionType type, bool tokenFirst)
        {
            var call = CallNft(function, type, tokenFirst ? 1 : 0);
            var token = SendToken(tokenFirst ? 0 : 1);
            var inOrder = tokenFirst ? new[] { token, call } : new[] { call, token };
            foreach (var tx in inOrder) await Waits(tx);

            var proposed = await TransactionData.ProcessTxPool();

            Assert.Equal(inOrder.Select(x => x.Hash), proposed.Select(x => x.Hash));
            Assert.Equal(2, Pooled().Length);
        }
    }
}
