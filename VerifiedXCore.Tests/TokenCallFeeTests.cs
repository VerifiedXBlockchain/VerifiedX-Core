using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.BrowserWalletServices;
using VerifiedXCore.Controllers;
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
    /// The fee of the wallet's token calls: the smallest one, or the one its owner chose, from the smallest to FeeCalcService.MostChosenFee.
    /// Asked of the wallet's own routes, as a client calls them; what was sent is read back from the mempool.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TokenCallFeeTests : IDisposable
    {
        private const string Token = "9f1d0c2a9b8e4c7d8e1f2a3b4c5d6e7f:1790700000";
        private const string Topic = "abcdefgh1790700000";
        private const string ReservePassword = "a reserve's password";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorApi = Startup.APIEnabled;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly SecureString _priorPassword = Globals.EncryptPassword;
        private readonly bool _priorHd = Globals.HDWallet;
        private readonly long _priorReserveRule = Globals.ReserveTokenRulesHeight;
        private readonly long _priorSpelling = Globals.CanonicalInputHeight;
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _other = NewKey();
        private readonly TestServer _server;
        private readonly HttpClient _client;

        public TokenCallFeeTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"tokenfee_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Globals.LastBlock = new Block { Height = 1001, Timestamp = TimeUtil.GetTime() };
            Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new SecureString();
            Globals.HDWallet = false;
            Globals.ReserveAccountUnlockKeys.Clear();
            Startup.APIEnabled = true;

            TokenOwnedBy(_owner.Address);
            Holds(_owner.Address, 1M);
            AccountData.GetAccounts().InsertSafe(new Account { Address = _owner.Address, PublicKey = _owner.Pub, PrivateKey = "0" + _owner.Key.secret.ToString("x"), Balance = 1M });
            _server = new TestServer(new WebHostBuilder().UseStartup<Startup>());
            _client = _server.CreateClient();
        }

        public void Dispose()
        {
            _client.Dispose();
            _server.Dispose();
            Globals.ReserveAccountUnlockKeys.Clear();
            Startup.APIEnabled = _priorApi;
            Globals.IsWalletEncrypted = _priorEncrypted;
            Globals.EncryptPassword = _priorPassword;
            Globals.HDWallet = _priorHd;
            Globals.ReserveTokenRulesHeight = _priorReserveRule;
            Globals.CanonicalInputHeight = _priorSpelling;
            try { DbContext.CloseDB(); } catch { }
            MempoolEvictionUtility.InvalidateAdmissionStats();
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

        /// <summary>A token every call of the wallet is good for: mintable, burnable, with voting and an open topic.</summary>
        private static void TokenOwnedBy(string owner)
        {
            SmartContractStateTrei.DeleteSmartContract(new SmartContractStateTrei { SmartContractUID = Token });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Token, ContractData = VbtcTestContracts.TokenContractData(Token, owner, 0), MinterAddress = owner, OwnerAddress = owner, IsToken = true,
                TokenDetails = new TokenDetails
                {
                    TokenName = "T", TokenTicker = "T", StartingSupply = 0, CurrentSupply = 1000, ContractOwner = owner, DecimalPlaces = 2, TokenBurnable = true, TokenMintable = true, TokenVoting = true,
                    TokenTopicList = new List<TokenVoteTopic> { new TokenVoteTopic { SmartContractUID = Token, TopicUID = Topic, TopicName = "n", TopicDescription = "d", MinimumVoteRequirement = 1, VotingEndDate = TimeUtil.GetTime(3) } },
                },
            });
        }

        private static void Holds(string address, decimal vfx) => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
        {
            Key = address, Balance = vfx, Nonce = 0, TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount(Token, "T", "T", 1000M, 2, 0) },
        });

        public static readonly string[] Calls = { "TransferToken", "BurnToken", "TokenMint", "PauseTokenContract", "BanAddress", "ChangeTokenContractOwnership", "CreateTokenTopic", "CastTokenTopicVote" };

        public static IEnumerable<object[]> EveryCall() => Calls.Select(c => new object[] { c });

        /// <summary>One of the wallet's token calls through its route, with <paramref name="fee"/> as the client writes it (null: no fee named).</summary>
        private async Task<JObject> Call(string call, string? fee, string? from = null)
        {
            from ??= _owner.Address;
            if (call == "CreateTokenTopic")
            {
                var body = new JObject { ["SmartContractUID"] = Token, ["FromAddress"] = from, ["TopicName"] = "A question", ["TopicDescription"] = "Asked of the holders", ["MinimumVoteRequirement"] = 1, ["VotingEndDays"] = 30 };
                var json = body.ToString(Formatting.None);
                if (fee != null) json = json[..^1] + $",\"Fee\":{fee}}}"; // the number as written, not as a decimal prints it
                using var posted = await _client.PostAsync("/tkapi/TKV2/CreateTokenTopic", new StringContent(json, Encoding.UTF8, "application/json"));
                return JObject.Parse(await posted.Content.ReadAsStringAsync());
            }
            var rest = call switch
            {
                "TransferToken" => $"{_other.Address}/10",
                "BurnToken" or "TokenMint" => "10",
                "PauseTokenContract" => "",
                "CastTokenTopicVote" => $"{Topic}/1",
                _ => _other.Address,
            };
            return JObject.Parse(await _client.GetStringAsync($"/tkapi/TKV2/{call}/{Token}/{from}/{rest}".TrimEnd('/') + (fee == null ? "" : $"?fee={fee}")));
        }

        private static List<Transaction> Waiting() => TransactionData.GetPool().FindAll().ToList();

        private static Transaction Sent(JObject answer)
        {
            Assert.True((bool)answer["Success"]!, answer.ToString(Formatting.None));
            return Assert.Single(Waiting());
        }

        /// <summary>The smallest fee, worked out from what was sent as the wallet does before it has one.</summary>
        private static decimal SmallestOf(Transaction sent)
        {
            var unpaid = new Transaction
            {
                Timestamp = sent.Timestamp, FromAddress = sent.FromAddress, ToAddress = sent.ToAddress, Amount = 0.0M, Fee = 0, Nonce = sent.Nonce,
                TransactionType = sent.TransactionType, Data = sent.Data, UnlockTime = sent.UnlockTime,
            };
            return FeeCalcService.CalculateTXFee(unpaid);
        }

        private decimal WalletShows() => AccountData.GetSingleAccount(_owner.Address)!.Balance;

        [Theory]
        [MemberData(nameof(EveryCall))]
        public async Task WithoutAFee_ACallPaysTheSmallest_AsBefore(string call)
        {
            var sent = Sent(await Call(call, null));

            Assert.Equal(SmallestOf(sent), sent.Fee);
            Assert.InRange(sent.Fee, 0.000003M, 0.0001M);
        }

        [Theory]
        [MemberData(nameof(EveryCall))]
        public async Task ACall_PaysTheFeeItsOwnerChose(string call)
        {
            var sent = Sent(await Call(call, "0.0500"));

            Assert.Equal(0.05M, sent.Fee);
            Assert.True(LedgerIntegrityRules.IsCanonicalDecimal(sent.Fee));
            Assert.Equal(sent.GetHash(), sent.Hash);
            Assert.Equal(0.95M, WalletShows()); // the wallet books the fee it paid
        }

        /// <summary>From the height that has one spelling of a fee on, and before it: 0.0500 is taken as 0.05.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(long.MaxValue)]
        public async Task AChosenFee_IsSpelledAsABlockTakesIt_AtEveryHeight(long spelling)
        {
            Globals.CanonicalInputHeight = spelling;

            var sent = Sent(await Call("TransferToken", "0.0500"));

            Assert.Equal(0.05M, sent.Fee);
            var (ok, why) = await TransactionValidatorService.VerifyTX(sent, blockVerify: true, blockHeight: 1002);
            Assert.True(ok, why);
        }

        [Theory]
        [MemberData(nameof(EveryCall))]
        public async Task AFeeBelowTheSmallest_IsRefused_AndTheAnswerNamesTheSmallest(string call)
        {
            var refused = await Call(call, "0.000001");

            Assert.False((bool)refused["Success"]!);
            var named = Regex.Match((string)refused["Message"]!, @"The fee must be at least (\d+\.\d+) VFX, the smallest fee for this transaction\.");
            Assert.True(named.Success, (string?)refused["Message"]);
            Assert.Empty(Waiting());
            Assert.Equal(1M, WalletShows());

            // What it names is taken, and is what the call pays without a fee.
            var sent = Sent(await Call(call, named.Groups[1].Value));
            Assert.Equal(SmallestOf(sent), sent.Fee);
        }

        /// <summary>A typing mistake: the point one place off, a whole number, a comma for the point (which reads as a thousands separator), a sign.</summary>
        [Theory]
        [InlineData("0.10000001", "at most 0.1 VFX")]
        [InlineData("0.5", "at most 0.1 VFX")]
        [InlineData("1", "at most 0.1 VFX")]
        [InlineData("500", "at most 0.1 VFX")]
        [InlineData("0,05", "at most 0.1 VFX")]
        [InlineData("79228162514264337593543950335", "at most 0.1 VFX")]
        [InlineData("0", "at least")]
        [InlineData("-0.05", "at least")]
        [InlineData("0.050000001", "eight decimal places")]
        public async Task AFeeNobodyMeans_IsRefused_AndNothingIsSent(string fee, string why)
        {
            foreach (var call in Calls.Where(c => c != "CreateTokenTopic" || !fee.Contains(',')))
            {
                var refused = await Call(call, fee);
                Assert.False((bool)refused["Success"]!);
                Assert.Contains(why, (string?)refused["Message"]);
            }
            Assert.Empty(Waiting());
            Assert.Equal(1M, WalletShows());
        }

        [Fact]
        public async Task TheHighestFee_IsTaken() => Assert.Equal(0.1M, Sent(await Call("TransferToken", "0.1")).Fee);

        /// <summary>The owner's balance is held against the fee it chose, not the smallest.</summary>
        [Theory]
        [MemberData(nameof(EveryCall))]
        public async Task AFeeItsOwnerCannotPay_IsRefused(string call)
        {
            var accounts = StateData.GetAccountStateTrei();
            var owner = accounts.FindOne(x => x.Key == _owner.Address);
            owner.Balance = 0.01M;
            accounts.UpdateSafe(owner);

            var refused = await Call(call, "0.05");

            Assert.False((bool)refused["Success"]!);
            Assert.Contains("Balance insufficient", (string?)refused["Message"]);
            Assert.Empty(Waiting());
            Assert.Equal(0.005M, Sent(await Call(call, "0.005")).Fee);
        }

        /// <summary>A reserve account that may still send tokens, and one that hands its token contract over.</summary>
        [Theory]
        [InlineData("TransferToken")]
        [InlineData("ChangeTokenContractOwnership")]
        public async Task AReserveAccount_PaysTheFeeItChose(string call)
        {
            Globals.ReserveTokenRulesHeight = long.MaxValue;
            var reserve = AnUnlockedReserve();
            TokenOwnedBy(reserve);

            Assert.Contains("at least", (string?)(await Call(call, "0.000001", reserve))["Message"]);
            Assert.Contains("at most 0.1 VFX", (string?)(await Call(call, "0.2", reserve))["Message"]);
            var sent = Sent(await Call(call, "0.05", reserve));

            Assert.Equal(reserve, sent.FromAddress);
            Assert.Equal(0.05M, sent.Fee);
            Assert.Equal(1.95M, ReserveAccount.GetReserveAccountSingle(reserve)!.AvailableBalance);
        }

        /// <summary>A vote, the one token call a reserve may send at every height: the wallet makes it with the reserve's key in hand.</summary>
        [Fact]
        public async Task AReserveAccount_VotesAtTheFeeItChose()
        {
            Globals.ReserveTokenRulesHeight = 0;
            var reserve = AnUnlockedReserve();
            var sc = SmartContractStateTrei.GetSmartContractState(Token)!;
            var held = StateData.GetSpecificAccountStateTrei(reserve)!.TokenAccounts.Single();
            var key = ReserveAccount.GetReserveAccountSingle(reserve)!.GetPrivKey;

            Assert.Contains("at most 0.1 VFX", (await TokenContractService.CastTokenVoteTopic(sc, held, reserve, Topic, VoteType.Yes, key, fee: 0.2M)).Item2);
            var (ok, message) = await TokenContractService.CastTokenVoteTopic(sc, held, reserve, Topic, VoteType.Yes, key, fee: 0.05M);

            Assert.True(ok, message);
            Assert.Equal(0.05M, Assert.Single(Waiting()).Fee);
        }

        private static string AnUnlockedReserve()
        {
            var address = ReserveAccount.CreateNewReserveAccount(ReservePassword).Address;
            for (var i = 0; i < 100 && ReserveAccount.GetReserveAccountSingle(address) == null; i++) Task.Delay(20).Wait(); // saved without await
            Holds(address, 2M);
            var rows = ReserveAccount.GetReserveAccountsDb()!;
            var row = rows.FindOne(x => x.Address == address);
            row.AvailableBalance = 2M;
            row.IsNetworkProtected = true;
            rows.UpdateSafe(row);
            Globals.ReserveAccountUnlockKeys[address] = new ReserveAccountUnlockKey { DeleteAfterTime = TimeUtil.GetTime(0, 15), Password = ReservePassword.ToSecureString(), UnlockTimeHours = 24 };
            return address;
        }

        /// <summary>A token transfer signed outside the wallet names its own fee; the raw routes take a higher one as they always did.</summary>
        [Fact]
        public async Task ATransferSignedElsewhere_PaysTheFeeItNames()
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = _other.Address, Amount = 0.0M, Fee = 0.05M, Nonce = 0, TransactionType = TransactionType.FTKN_TX,
                Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = Token, FromAddress = _owner.Address, ToAddress = _other.Address, Amount = 10M, TokenTicker = "T", TokenName = "T" }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            var body = JObject.Parse(JsonConvert.SerializeObject(tx));
            body["Data"] = JToken.Parse(tx.Data);

            foreach (var route in new[] { "VerifyRawTransaction", "SendRawTransaction" })
            {
                using var answered = await _client.PostAsync($"/txapi/TXV1/{route}", new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"));
                var answer = JObject.Parse(await answered.Content.ReadAsStringAsync());
                Assert.True((string?)answer["Result"] == "Success", answer.ToString(Formatting.None));
            }
            Assert.Equal(0.05M, Assert.Single(Waiting()).Fee);
        }

        /// <summary>The browser wallet's token send: the address its page asks is the wallet's route, and the fee typed there is what is paid.</summary>
        [Fact]
        public async Task TheBrowserWalletsPage_SendsTokensAtTheFeeTypedThere()
        {
            var page = BrowserUIService.GetHtml();
            Assert.Contains("id='tok-fee'", page);
            var asks = Regex.Match(page, @"fetch\('(?<route>/tkapi/[^']+/TransferToken/)'\+encodeURIComponent\(scUID\)\+'/'\+encodeURIComponent\(from\)\+'/'\+encodeURIComponent\(to\)\+'/'\+encodeURIComponent\(amt\)\+\(fee\?'(?<fee>\?fee=)'\+encodeURIComponent\(fee\):''\)\)");
            Assert.True(asks.Success);

            var answer = await _client.GetStringAsync($"{asks.Groups["route"].Value}{Uri.EscapeDataString(Token)}/{_owner.Address}/{_other.Address}/10{asks.Groups["fee"].Value}0.05");

            Assert.Equal(0.05M, Sent(JObject.Parse(answer)).Fee);
        }
    }
}
