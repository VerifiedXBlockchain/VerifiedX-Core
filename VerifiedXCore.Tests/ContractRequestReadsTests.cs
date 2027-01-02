using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Arbiter;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.DST;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;
using FeeCalcService = VerifiedXCore.Services.FeeCalcService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// However many requests name contracts at once, a few are read at a time, and none begins while a block is judged; the block, and a
    /// transaction offered to the node, wait for none of them. Driven through the routes of the API and of the arbiter.
    /// </summary>
    public class ContractRequestReadsTests : MembershipChainTestBase
    {
        private readonly bool _api = Startup.APIEnabled;
        private readonly (int, bool) _settings = (Globals.NFTTimeout, Globals.OpenAPI);
        private readonly Account? _signer = Globals.ArbiterSigningAddress;
        private readonly (long, long, long) _heights = (Globals.PathAuditRulesHeight, Globals.StoredReadBudgetHeight, Globals.V2TransferMultiHeight);
        private readonly (int, int, int, int, int) _limits = (ContractRequestReads.Places, ContractRequestReads.MostInside, ContractRequestReads.MostAtDoor, ContractRequestReads.DoorWaitMs, ContractRequestReads.GivesWayMs);
        private readonly Func<long> _passClock = VBTCChainView.PassShare.ClockMs;
        private readonly int _mostWaited = VBTCChainView.PassShare.MostWaitedMs;
        private readonly ThreadPoolFloor _floor = ThreadPoolFloor.Now;

        private readonly ManualResetEventSlim _release = new();
        private readonly ConcurrentDictionary<string, bool> _held = new(); // bodies whose read stays until released
        private readonly ConcurrentDictionary<string, bool> _fails = new(); // bodies whose read fails
        private readonly ConcurrentQueue<string> _read = new();            // bodies in the order their reads began
        private int _running, _most;
        private int _readMs;

        public ContractRequestReadsTests()
        {
            Startup.APIEnabled = true;
            (Globals.PathAuditRulesHeight, Globals.StoredReadBudgetHeight) = (1, 1);
            ContractRequestReads.Places = 2;
            SmartContractMain.ForgetRefusedReads();
            SmartContractMain.DecompileForTests = body =>
            {
                _read.Enqueue(body);
                var running = Interlocked.Increment(ref _running);
                for (var most = _most; running > most && Interlocked.CompareExchange(ref _most, running, most) != most; most = _most) { }
                if (_held.ContainsKey(body)) _release.Wait(TimeSpan.FromSeconds(60));
                if (_readMs > 0) Thread.Sleep(_readMs);
                Interlocked.Decrement(ref _running);
                if (_fails.ContainsKey(body)) throw new InvalidOperationException("cannot be read");
            };
        }

        public override void Dispose()
        {
            _release.Set();
            SpinWait.SpinUntil(() => ContractRequestReads.NowForTests == default, 10_000);
            SmartContractMain.DecompileForTests = null;
            (ContractRequestReads.Places, ContractRequestReads.MostInside, ContractRequestReads.MostAtDoor, ContractRequestReads.DoorWaitMs, ContractRequestReads.GivesWayMs) = _limits;
            (VBTCChainView.PassShare.ClockMs, VBTCChainView.PassShare.MostWaitedMs) = (_passClock, _mostWaited);
            (Globals.PathAuditRulesHeight, Globals.StoredReadBudgetHeight, Globals.V2TransferMultiHeight) = _heights;
            Globals.ArbiterSigningAddress = _signer;
            Startup.APIEnabled = _api;
            (Globals.NFTTimeout, Globals.OpenAPI) = _settings;
            base.Dispose();
        }

        private readonly record struct ThreadPoolFloor(int Workers, int Io)
        {
            public static ThreadPoolFloor Now { get { ThreadPool.GetMinThreads(out var workers, out var io); return new(workers, io); } }
        }

        private static int _uids;
        private static string NewUid() => $"5e{Interlocked.Increment(ref _uids):x30}:{TimeUtil.GetTime()}";

        private string Body(string uid, List<SmartContractFeatures>? features = null) => VbtcTestContracts.BuildContractData(uid, Casters[0].Address, features);

        private string Stored(string? body = null, string? uid = null, string? holder = null)
        {
            uid ??= NewUid();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body ?? Body(uid), MinterAddress = Casters[0].Address, OwnerAddress = Casters[0].Address,
                SCStateTreiTokenizationTXes = holder == null ? null : new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = holder, Amount = 1M } },
            });
            return uid;
        }

        private string Vault(string uid) => VbtcTestContracts.VaultContractData(uid, Casters[0].Address, "bc1q" + uid[..32].PadLeft(38, '4'));

        private static void Watched(string uid) => BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = uid[..32], SmartContractUID = uid, KeyUID = uid, Holders = new List<string>(), MinSigners = 1, CreatedAtVfxHeight = 1 });

        private static string KeyOf(V account) => account.Key.secret.ToString("x").TrimStart('0').PadLeft(64, '0');

        private static string BodyOf(string uid) => SmartContractStateTrei.GetSmartContractState(uid)!.ContractData;

        /// <summary>The caller's address is taken from a header of the test's.</summary>
        private sealed class FromHeader : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (HttpContext context, Func<Task> run) =>
                {
                    if (context.Request.Headers.TryGetValue("From-Address", out var from)) context.Connection.RemoteIpAddress = IPAddress.Parse(from);
                    await run();
                });
                next(app);
            };
        }

        private static TestServer Host<T>() where T : class => new(new WebHostBuilder().ConfigureServices(s => s.AddSingleton<IStartupFilter>(new FromHeader())).UseStartup<T>());

        /// <summary>A host with the door and one route.</summary>
        private static TestServer HostOf(RequestDelegate route) => new(new WebHostBuilder().ConfigureServices(s => s.AddRouting().AddSingleton<IStartupFilter>(new FromHeader())).Configure(app =>
        {
            app.UseRouting();
            app.UseContractRequestReads();
            app.UseEndpoints(routes => routes.MapGet("/", route));
        }));

        private static async Task<(HttpStatusCode Status, string Text)> Ask(TestServer host, string path, string? json = null, string from = "10.1.0.1", string? named = null, string? passedOnFor = null)
        {
            using var request = new HttpRequestMessage(json == null ? HttpMethod.Get : HttpMethod.Post, path);
            request.Headers.Add("From-Address", from);
            if (named != null) request.Headers.Host = named;
            if (passedOnFor != null) request.Headers.Add("X-Forwarded-For", passedOnFor);
            if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var answer = await host.CreateClient().SendAsync(request);
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        private static Task<(HttpStatusCode Status, string Text)> AskFor(TestServer api, string uid, string from = "10.1.0.1", string? named = null, string? passedOnFor = null) =>
            Ask(api, "/scapi/SCV1/GetSmartContractData/" + uid, from: from, named: named, passedOnFor: passedOnFor);

        private static async Task Until(Func<bool> so, string what)
        {
            for (var i = 0; i < 3_000 && !so(); i++) await Task.Delay(10);
            Assert.True(so(), $"{what}: {ContractRequestReads.NowForTests}");
        }

        private static (int Inside, int AtDoor, int Reading, int Waiting) Now => ContractRequestReads.NowForTests;

        /// <summary>Requests whose reads take every place, and stay until released.</summary>
        private async Task<Task> TakeEveryPlace(TestServer api, string from = "10.1.0.1")
        {
            var named = Enumerable.Range(0, ContractRequestReads.Places).Select(_ => Stored()).ToList();
            foreach (var uid in named) _held[BodyOf(uid)] = true;
            var asked = named.Select(uid => AskFor(api, uid, from)).ToArray();
            await Until(() => _running == ContractRequestReads.Places, "every place is taken");
            return Task.WhenAll(asked);
        }

        private static VfxTx Signed(VfxTx tx, V by)
        {
            tx.FromAddress = by.Address;
            tx.Timestamp = TimeUtil.GetTime();
            tx.Nonce = StateData.GetSpecificAccountStateTrei(by.Address)?.Nonce ?? 0;
            tx.Fee = 0.00000100M;
            tx.Fee = FeeCalcService.CalculateTXFee(tx) / 1.0000000000000000000000000000M; // as JSON gives it: a last zero is in the hash, and is lost on the way
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        private static (VfxTx Tx, string Body) Mint(V by)
        {
            var uid = NewUid();
            var body = VbtcTestContracts.BuildContractData(uid, by.Address, null);
            return (Signed(new VfxTx { ToAddress = by.Address, TransactionType = TransactionType.NFT_MINT, Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }) }, by), body);
        }

        /// <summary>As a wallet sends it: its data as the call it holds, not as text.</summary>
        private static string Raw(VfxTx tx)
        {
            var sent = JObject.FromObject(tx);
            sent["Data"] = JToken.Parse(tx.Data);
            return sent.ToString();
        }

        // ── A few at a time ─────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ManyRequestsAtOnce_AreAllAnswered_AFewReadsAtATime()
        {
            await Start();
            using var api = Host<Startup>();
            ContractRequestReads.DoorWaitMs = 60_000;
            _readMs = 20;
            var named = Enumerable.Range(0, 60).Select(_ => Stored()).ToList();
            var answers = await Task.WhenAll(named.Select((uid, i) => AskFor(api, uid, $"10.{i % 3}.0.1")));
            Assert.All(answers.Zip(named), a => Assert.Contains($"\"SmartContractUID\":\"{a.Second}\"", a.First.Text));
            Assert.Equal(60, _read.Count);
            Assert.Equal(2, _most);
            await Until(() => Now == default, "nothing is left behind");
        }

        /// <summary>
        /// Each way a request has contract code run or parsed waits for a place, whatever scope the read opens. Meanwhile it keeps no query
        /// open: a block at a height where it waits for every query (each 150th) is judged.
        /// </summary>
        [Theory]
        [InlineData("a contract")]
        [InlineData("a vault the chain watches")]
        [InlineData("a watched vault")]
        [InlineData("a wallet's vaults")]
        [InlineData("a wallet's V1 balances")]
        [InlineData("a wallet's restore")]
        [InlineData("a wallet's restore of what it holds")]
        [InlineData("an evolution")]
        [InlineData("a contract taken from the network")]
        [InlineData("the arbiter's signature")]
        public async Task ARead_WaitsForAPlace_OnEveryRoute(string what)
        {
            await Start();
            using var api = Host<Startup>();
            using var arbiter = Host<ArbiterStartup>();
            var uid = NewUid();
            var vault = Vault(uid);
            using var electrum = new ElectrumCertificateTests.TlsServer("localhost", "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":[\"a\",\"1.4\"]}\n");
            var servers = Globals.ClientSettings;
            var from = "10.1.0.1";
            var (host, path, json, answer) = (api, "/scapi/SCV1/GetSmartContractData/" + uid, (string?)null, $"\"SmartContractUID\":\"{uid}\"");
            switch (what)
            {
                case "a contract":
                    Stored(uid: uid);
                    break;
                case "a vault the chain watches":
                    Stored(vault, uid);
                    Watched(uid);
                    Assert.True(VBTCService.IsKnownVault(uid, Tip + 1));
                    break;
                case "a watched vault":
                    Stored(vault, uid);
                    Watched(uid);
                    (path, answer) = ("/vbtcapi/VBTC/GetVaultBitcoin/" + uid, uid);
                    break;
                case "a wallet's vaults":
                    Stored(vault, uid, holder: Casters[1].Address);
                    (path, answer) = ("/wallet/api/vbtc/" + Casters[1].Address, uid);
                    break;
                case "a wallet's V1 balances":
                    Stored(uid: uid, holder: Casters[1].Address);
                    Globals.ClientSettings = new() { new() { Host = "localhost", Port = electrum.Port, UseSsl = true, CertSha256 = electrum.Fingerprint } };
                    (path, answer) = ("/btcapi/BTCV2/GetAllvBTCBalances/" + Casters[0].Address, uid);
                    break;
                case "a wallet's restore":
                    Stored(uid: uid);
                    (path, json, from, answer) = ("/api/V1/ImportPrivateKey", JsonConvert.SerializeObject(new { PrivateKey = KeyOf(Casters[0]) }), "127.0.0.1", Casters[0].Address);
                    break;
                case "a wallet's restore of what it holds":
                    Stored(uid: uid, holder: Casters[1].Address);
                    (path, json, from, answer) = ("/api/V1/ImportPrivateKey", JsonConvert.SerializeObject(new { PrivateKey = KeyOf(Casters[1]) }), "127.0.0.1", Casters[1].Address);
                    break;
                case "an evolution":
                    Stored(Body(uid, new() { new() { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(new[] { new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first" }, new EvolvingFeature { EvolutionState = 2, Name = "two", Description = "second" } }) } }), uid);
                    (path, answer) = ($"/txapi/TXV1/GetNFTEvolveData/{uid}/{Casters[1].Address}/2", "ChangeEvolveStateSpecific()");
                    break;
                case "a contract taken from the network":
                    Stored(uid: uid);
                    Globals.NFTTimeout = 2;
                    AccountData.GetAccounts().InsertSafe(new Account { Address = Casters[0].Address, PublicKey = Casters[0].Pub, PrivateKey = "00", Balance = 0M });
                    (path, answer) = ("/scapi/SCV1/AddNFTDataFromNetwork/" + uid, "NFT Created.");
                    break;
                case "the arbiter's signature":
                    Stored(uid: uid);
                    var (caller, key, at) = (Casters[0], NewKey(), TimeUtil.GetTime());
                    Globals.ArbiterSigningAddress = new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = new string('1', 64) };
                    (host, path, answer) = (arbiter, "/getsignedmultisig", "Feature");
                    json = JsonConvert.SerializeObject(new PostData.MultiSigSigningPostData
                    {
                        TransactionData = Globals.BTCNetwork.CreateTransaction().ToHex(), ScriptCoinListData = new(), SCUID = uid, VFXAddress = caller.Address, Timestamp = at, UniqueId = "one",
                        Signature = SignatureService.CreateSignature($"{caller.Address}.{at}.one", caller.Key, caller.Pub),
                    });
                    break;
            }
            var held = await TakeEveryPlace(api);
            _read.Clear();

            var asked = Ask(host, path, json, from);
            await Until(() => Now.Waiting == 1 || asked.IsCompleted, "the read waits");
            Globals.ClientSettings = servers;
            await Task.Delay(what == "a contract taken from the network" ? 2_500 : 200); // that one's time to answer in begins with its place
            Assert.False(asked.IsCompleted);
            Assert.Equal((2, 1), (Now.Reading, Now.Waiting));
            Assert.Empty(_read);
            var block = Relayed(NextBlock(null, null));
            block.Height = (Tip / 150 + 1) * 150;
            await Task.Run(() => BlockValidatorService.ValidateBlock(block, false)).WaitAsync(TimeSpan.FromSeconds(20));
            _release.Set();
            Assert.Contains(answer, (await asked.WaitAsync(TimeSpan.FromSeconds(30))).Text);
            await held;
            await Until(() => Now == default, "nothing is left behind");
        }

        /// <summary>
        /// The pass over the wallet's contracts is this node's own, one contract at a time, also when a request began it: it takes no request's
        /// place, and waits for none.
        /// </summary>
        [Fact]
        public async Task ThePassOverAWalletsContracts_IsNoReadOfTheRequestThatBeganIt()
        {
            await Start();
            using var api = Host<Startup>();
            var uid = NewUid();
            Stored(Vault(uid), uid, holder: Casters[1].Address);                        // (the contracts whose reads are held are another's)
            AccountData.GetAccounts().InsertSafe(new Account { Address = Casters[1].Address, PublicKey = Casters[1].Pub, PrivateKey = "00", Balance = 0M });
            var held = await TakeEveryPlace(api);
            var answer = (await Ask(api, "/vbtcapi/VBTC/ResyncVBTCContracts", null).WaitAsync(TimeSpan.FromSeconds(60))).Text;
            Assert.Contains("\"Complete\":true", answer);
            Assert.NotNull(VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetContract(uid));
            Assert.False(held.IsCompleted);
            _release.Set();
            await held;
        }

        /// <summary>A route that reads contract code is held back from its first requests on, before it was seen to read.</summary>
        [Fact]
        public async Task ARoutesFirstRequests_AreHeldBackToo()
        {
            await Start();
            using var api = Host<Startup>();
            using var arbiter = Host<ArbiterStartup>();
            ContractRequestReads.MostInside = 4;
            var named = Enumerable.Range(0, 12).Select(_ => Stored()).ToList();
            foreach (var uid in named) _held[BodyOf(uid)] = true;
            var asked = named.Select((uid, i) => AskFor(api, uid, $"10.{2 + i}.0.1")).ToList();
            await Until(() => Now is (4, 8, 2, 2), "four are let in");
            _release.Set();
            Assert.All(await Task.WhenAll(asked), a => Assert.Equal(HttpStatusCode.OK, a.Status));

            ContractRequestReads.MostInside = ContractRequestReads.MostAtDoor = 0;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Ask(arbiter, "/getsignedmultisig", "{}")).Status);
            Assert.Equal(HttpStatusCode.OK, (await Ask(arbiter, "/")).Status);
            await Until(() => Now == default, "nothing is left behind");
        }

        /// <summary>A read that is not done when its request gives up keeps its place until it is.</summary>
        [Fact]
        public async Task AReadThatOutlastsItsRequest_KeepsItsPlace()
        {
            await Start();
            using var api = Host<Startup>();
            (ContractRequestReads.Places, Globals.NFTTimeout) = (1, 1);
            var uid = Stored();
            AccountData.GetAccounts().InsertSafe(new Account { Address = Casters[0].Address, PublicKey = Casters[0].Pub, PrivateKey = "00", Balance = 0M });
            _held[BodyOf(uid)] = true;
            var text = Encoding.Unicode.GetString(SmartContractUtility.Decompress(Convert.FromBase64String(BodyOf(uid))));
            SmartContractMain.SmartContractData.CreateForTests = read => { if (read == text) _release.Wait(TimeSpan.FromSeconds(60)); };
            try
            {
                Assert.Contains("NFT was not created.", (await Ask(api, "/scapi/SCV1/AddNFTDataFromNetwork/" + uid)).Text);
                Assert.Equal((0, 0, 1, 0), Now);
                var next = AskFor(api, Stored());
                await Until(() => Now.Waiting == 1, "the next one waits for its place");
                _release.Set();
                Assert.Equal(HttpStatusCode.OK, (await next).Status);
                await Until(() => Now == default, "nothing is left behind");
            }
            finally { SmartContractMain.SmartContractData.CreateForTests = null; }
        }

        /// <summary>An evolution that waits for its place has not unpacked the contract: one that cannot be unpacked is not told so yet.</summary>
        [Theory]
        [InlineData("evolve")]
        [InlineData("devolve")]
        [InlineData("to a state")]
        public async Task AnEvolutionThatWaits_HoldsNoText(string what)
        {
            await Start();
            using var api = Host<Startup>();
            using var host = HostOf(async context =>
            {
                var read = what == "evolve" ? EvolvingFeature.GetNewEvolveState("no body") : what == "devolve" ? EvolvingFeature.GetNewDevolveState("no body") : EvolvingFeature.GetNewSpecificState("no body", 1);
                await context.Response.WriteAsync((await Xunit.Record.ExceptionAsync(() => read))?.GetType().Name ?? "read");
            });
            var held = await TakeEveryPlace(api);
            var asked = Ask(host, "/");
            await Until(() => Now.Waiting == 1 || asked.IsCompleted, "the evolution waits");
            Assert.False(asked.IsCompleted);
            _release.Set();
            Assert.Equal("FormatException", (await asked).Text);
            await held;
        }

        // ── Blocks and transactions ─────────────────────────────────────────────────────────────────────────────

        /// <summary>A block and a transaction, also one sent through the API, are judged while requests hold every place and fill the node's room for them.</summary>
        [Fact]
        public async Task ABlockAndATransaction_AreJudged_WhileRequestsHoldEveryPlace()
        {
            await Start();
            using var api = Host<Startup>();
            var held = await TakeEveryPlace(api);
            var waits = AskFor(api, Stored());
            await Until(() => Now.Waiting == 1, "one more waits");
            ContractRequestReads.MostInside = ContractRequestReads.MostAtDoor = 0;

            var (inABlock, itsBody) = Mint(Casters[0]);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, inABlock)), false).WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Contains(itsBody, _read);
            for (var i = 1; i < 3; i++) // the second as the route was seen before
            {
                var (sent, body) = Mint(Casters[i]);
                var (status, text) = await Ask(api, "/txapi/TXV1/SendRawTransaction", Raw(sent)).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Contains("Transaction has been broadcasted.", text);
                Assert.Contains(body, _read);
            }
            Assert.Equal((2, 1), (Now.Reading, Now.Waiting));
            Assert.False(waits.IsCompleted);
            _release.Set();
            await Task.WhenAll(held, waits);
        }

        /// <summary>While a block is judged no read for a request begins, for as long as a request waits for that.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhileABlockIsJudged_ARequestsReadGivesWay_ForAWhile(bool longer)
        {
            await Start();
            using var api = Host<Startup>();
            ContractRequestReads.GivesWayMs = longer ? 200 : 60_000;
            var (mint, itsBody) = Mint(Casters[0]);
            _held[itsBody] = true;
            var block = Relayed(NextBlock(null, null, mint));
            var judged = Task.Run(() => BlockValidatorService.ValidateBlock(block, false));
            await Until(() => _read.Contains(itsBody), "the block is judged");
            Assert.True(ContractReadScope.BlockAtWork);

            var uid = Stored();
            var asked = AskFor(api, uid);
            await Until(() => Now.Reading == 1, "the request has its place");
            if (longer)
                Assert.Contains(uid, (await asked.WaitAsync(TimeSpan.FromSeconds(30))).Text);
            else
            {
                await Task.Delay(500);
                Assert.DoesNotContain(BodyOf(uid), _read);
            }
            Assert.False(judged.IsCompleted);
            _release.Set();
            Assert.True(await judged.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Contains(uid, (await asked.WaitAsync(TimeSpan.FromSeconds(30))).Text);
            Assert.False(ContractReadScope.BlockAtWork);
        }

        /// <summary>Requests that wait for a block together have given way together: they do not wait for it one after another.</summary>
        [Fact]
        public async Task RequestsInLineDuringABlock_GiveWayTogether()
        {
            await Start();
            using var api = Host<Startup>();
            (ContractRequestReads.Places, ContractRequestReads.GivesWayMs) = (1, 3_000);
            await AskFor(api, Stored());
            using (ContractReadScope.Suspend()) // as a node that catches up judges one block after another
            {
                var took = System.Diagnostics.Stopwatch.StartNew();
                await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => AskFor(api, Stored())));
                Assert.InRange(took.ElapsedMilliseconds, 2_900, 9_000); // one after another: 15 seconds
            }
        }

        /// <summary>The requests that wait in line keep no thread from a block: their threads are the pool's to give at once besides those it had.</summary>
        [Fact]
        public async Task RequestsInLine_KeepNoThreadFromABlock()
        {
            await Start();
            using var api = Host<Startup>();
            ContractRequestReads.Places = 1;
            var held = await TakeEveryPlace(api);
            var many = Enumerable.Range(0, 40).Select(i => AskFor(api, Stored(), $"10.{2 + i}.0.1")).ToList();
            await Until(() => Now.Waiting == 40, "forty more wait");
            Assert.Equal(_floor.Workers + 40, ThreadPoolFloor.Now.Workers);
            _release.Set();
            await Task.WhenAll(many.Append(held));
            await Until(() => Now == default, "nothing is left behind");
            Assert.Equal(_floor, ThreadPoolFloor.Now);
        }

        /// <summary>A request that waits for a vault's code waits before it takes what a block needs to read the same vault.</summary>
        [Fact]
        public async Task AVaultARequestWaitsToRead_IsReadForABlockMeanwhile()
        {
            await Start();
            var priorLimits = Globals.ContractRunLimitsHeight;
            try
            {
                using var api = Host<Startup>();
                var uid = NewUid();
                Stored(Vault(uid), uid);
                Watched(uid);
                Globals.ContractRunLimitsHeight = 2; // made before it: read behind the vault's lock
                var held = await TakeEveryPlace(api);
                var asked = Ask(api, "/vbtcapi/VBTC/GetVaultBitcoin/" + uid);
                await Until(() => Now.Waiting == 1 || asked.IsCompleted, "the request waits");
                Assert.Equal(1, Now.Waiting);
                var vault = await Task.Run(() =>
                {
                    using var asABlock = ContractReadScope.Suspend();
                    using var clock = ContractClock.ForBlock(null, Tip + 1);
                    return VBTCChainView.GetVault(uid);
                }).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.NotNull(vault);
                _release.Set();
                Assert.Contains(uid, (await asked.WaitAsync(TimeSpan.FromSeconds(30))).Text);
                await held;
            }
            finally { Globals.ContractRunLimitsHeight = priorLimits; }
        }

        /// <summary>A read a request makes of a watched vault is no block at work: other requests do not give way to it.</summary>
        [Fact]
        public async Task ARequestsReadOfAWatchedVault_IsNoBlock()
        {
            await Start();
            using var api = Host<Startup>();
            var uid = NewUid();
            Stored(Vault(uid), uid);
            Watched(uid);
            _held[BodyOf(uid)] = true;
            var asked = Ask(api, "/vbtcapi/VBTC/GetVaultBitcoin/" + uid);
            await Until(() => _running == 1, "the vault is read");
            Assert.False(ContractReadScope.BlockAtWork);
            _release.Set();
            Assert.Contains(uid, (await asked.WaitAsync(TimeSpan.FromSeconds(30))).Text);
        }

        // ── Answers ─────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>The time an answer may take of a pass over an address's vaults is its own reads', not its wait for a place or a block.</summary>
        [Fact]
        public async Task WaitingForAPlace_CostsAnAnswerNoneOfItsTime()
        {
            await Start();
            using var api = Host<Startup>();
            VBTCChainView.PassShare.ClockMs = () => Environment.TickCount64; // as production has it
            for (var i = 0; i < 3; i++) { var uid = NewUid(); Stored(Vault(uid), uid, holder: Casters[1].Address); }
            var held = await TakeEveryPlace(api);
            var asked = Ask(api, "/vbtcapi/VBTC/GetAllVBTCBalances/" + Casters[1].Address);
            await Until(() => Now.Waiting == 1, "the first read waits");
            await Task.Delay(VBTCChainView.PassShare.MostMs + 500);
            _release.Set();
            var answer = JObject.Parse((await asked.WaitAsync(TimeSpan.FromSeconds(30))).Text);
            Assert.True((bool)answer["Complete"]!, answer.ToString());
            Assert.Equal(3M, (decimal)answer["TotalBalance"]!);
            await held;
        }

        /// <summary>
        /// An answer over many vaults whose reads waited long for others' says it is not complete and is given then, while its caller still
        /// waits for it: a list, and a plan to pay, which takes no more vaults than it must and so is not made of the first it read. What was
        /// read is kept: asked again, they get further.
        /// </summary>
        [Fact]
        public async Task AnAnswerWhoseReadsWaitedLong_IsGivenInParts()
        {
            await Start();
            using var api = Host<Startup>();
            var holder = Casters[1].Address;
            for (var i = 0; i < 6; i++) { var uid = NewUid(); Stored(Vault(uid), uid, holder: holder); }
            (ContractRequestReads.Places, VBTCChainView.PassShare.MostWaitedMs) = (1, 300);

            async Task<JObject> WhileOthersRead(string path, string? json = null)
            {
                _release.Reset();
                var held = await TakeEveryPlace(api);
                var asked = Ask(api, path, json, from: "10.2.0.1");
                await Until(() => Now.Waiting == 1 || asked.IsCompleted, "its read waits");
                await Task.Delay(400);
                _release.Set();
                var answer = JObject.Parse((await asked.WaitAsync(TimeSpan.FromSeconds(30))).Text);
                await held;
                return answer;
            }

            var (list, plan) = ("/vbtcapi/VBTC/GetAllVBTCBalances/" + holder, JsonConvert.SerializeObject(new { FromAddress = holder, ToAddress = Casters[2].Address, TotalAmount = 2M }));
            var first = await WhileOthersRead(list);
            Assert.False((bool)first["Complete"]!, first.ToString());
            Assert.InRange(first["Contracts"]!.Count(), 1, 2);
            var refused = await WhileOthersRead("/vbtcapi/VBTC/GetRawTransferVBTCMultiData", plan);
            Assert.False((bool)refused["Success"]!, refused.ToString());
            Assert.Contains("try again in a moment", (string?)refused["Message"]);

            var asks = 0;
            for (var complete = false; !complete; complete = (bool)JObject.Parse((await Ask(api, list, from: "10.2.0.1")).Text)["Complete"]!) Assert.True(++asks < 4);
            Globals.V2TransferMultiHeight = 1;
            var made = JObject.Parse((await Ask(api, "/vbtcapi/VBTC/GetRawTransferVBTCMultiData", plan, from: "10.2.0.1")).Text);
            Assert.True((bool)made["Success"]!, made.ToString());
        }

        /// <summary>The view of the transactions that wait is that, and no pass a producer makes over them, which reads the code of each.</summary>
        [Fact]
        public async Task TheViewOfThePool_ReadsNoCode()
        {
            await Start();
            using var api = Host<Startup>();
            var (mint, body) = Mint(Casters[0]);
            Assert.Contains("Transaction has been broadcasted.", (await Ask(api, "/txapi/TXV1/SendRawTransaction", Raw(mint))).Text);
            _read.Clear();
            Assert.Contains(mint.Hash, (await Ask(api, "/txapi/TXV1/TestMempool")).Text);
            Assert.DoesNotContain(body, _read);
        }

        // ── The door ────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>With as many requests in as the node works on, the next one of the same caller waits before anything is done for it, and is then told so; another caller has room.</summary>
        [Fact]
        public async Task WithNoRoom_ARequestIsToldTheNodeIsBusy_BeforeAnythingIsDoneForIt()
        {
            await Start();
            using var api = Host<Startup>();
            await AskFor(api, Stored()); // the route was seen to read
            (ContractRequestReads.MostInside, ContractRequestReads.DoorWaitMs) = (5, 200); // room for one of each caller's
            var first = Stored();
            _held[BodyOf(first)] = true;
            var held = AskFor(api, first);
            await Until(() => _running == 1, "the first is read");

            var second = Stored();
            var (status, text) = await AskFor(api, second);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            Assert.Equal(JsonConvert.SerializeObject(new { Success = false, Message = ContractRequestReads.Busy }), text);
            Assert.DoesNotContain(BodyOf(second), _read);
            Assert.Contains(second, (await AskFor(api, second, from: "10.2.0.1")).Text);

            ContractRequestReads.DoorWaitMs = 60_000;
            var third = Stored();
            var waits = AskFor(api, third);
            await Until(() => Now.AtDoor == 1, "the next waits at the door");
            using (var gone = new CancellationTokenSource(100)) // one whose caller goes away leaves the door
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Get, "/scapi/SCV1/GetSmartContractData/" + third) { Headers = { { "From-Address", "10.1.0.1" } } }, gone.Token));
            await Until(() => Now.AtDoor == 1, "it left");
            ContractRequestReads.MostAtDoor = 1;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await AskFor(api, third).WaitAsync(TimeSpan.FromSeconds(30))).Status);
            Assert.Equal((1, 0), (Now.Inside, Now.Waiting));
            Assert.DoesNotContain(BodyOf(third), _read);
            _release.Set();
            Assert.Contains(first, (await held).Text);
            Assert.Contains(third, (await waits.WaitAsync(TimeSpan.FromSeconds(30))).Text);
            await Until(() => Now == default, "nothing is left behind");
        }

        /// <summary>
        /// A request that waits for something else, a key ceremony say, keeps its room: with others let in meanwhile, all of them could go on to
        /// read together, more than the store takes at once.
        /// </summary>
        [Fact]
        public async Task ARequestKeepsItsRoom_UntilItIsAnswered()
        {
            await Start();
            var (goesOn, uid) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Stored());
            using var host = HostOf(async context =>
            {
                if (context.Request.Query.ContainsKey("long")) await goesOn.Task;
                SmartContractMain.ReadStored(SmartContractStateTrei.GetSmartContractState(uid)!);
                await context.Response.WriteAsync("done");
            });
            await Ask(host, "/"); // the route was seen to read
            (ContractRequestReads.MostInside, ContractRequestReads.DoorWaitMs) = (4, 4_000);
            var asked = Enumerable.Range(0, 12).Select(i => Ask(host, "/?long=1", from: $"10.{2 + i}.0.1")).ToList();
            await Until(() => Now.Inside == 4 && Now.AtDoor == 8, "four wait for something else, the others for room");
            await Until(() => Now.AtDoor == 0, "no room came free");
            Assert.Equal(4, Now.Inside);
            goesOn.SetResult();
            var answers = await Task.WhenAll(asked);
            Assert.Equal((4, 8), (answers.Count(a => a.Text == "done"), answers.Count(a => a.Status == HttpStatusCode.ServiceUnavailable)));
            await Until(() => Now == default, "nothing is left behind");
        }

        /// <summary>The wallet of this machine is answered however many others ask, and first of those that wait; what a proxy on it passes on for others is not.</summary>
        [Fact]
        public async Task ThisMachinesOwnRequests_FindRoomAndAPlace()
        {
            await Start();
            using var api = Host<Startup>();
            ContractRequestReads.Places = 1;
            Globals.OpenAPI = true;
            var held = await TakeEveryPlace(api);
            var others = Enumerable.Range(0, 5).Select(i => AskFor(api, Stored(), $"10.{2 + i}.0.1")).ToList();
            await Until(() => Now.Waiting == 5, "five others wait");
            ContractRequestReads.MostInside = ContractRequestReads.MostAtDoor = 0;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await AskFor(api, Stored(), from: "10.9.0.1")).Status);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await AskFor(api, Stored(), from: "127.0.0.1", named: "node.example")).Status);
            var uid = Stored();
            var own = AskFor(api, uid, from: "127.0.0.1");
            await Until(() => Now.Waiting == 6, "its own waits");
            _read.Clear();
            _release.Set();
            Assert.Contains(uid, (await own.WaitAsync(TimeSpan.FromSeconds(30))).Text);
            await Task.WhenAll(others.Append(held));
            Assert.Equal(BodyOf(uid), _read.First());
        }

        /// <summary>What a proxy on this machine passes on for others comes from this machine's address too, and takes none of the room kept for its owner's wallet.</summary>
        [Theory]
        [InlineData("node.example", null)]
        [InlineData(null, "10.9.0.1")] // it names this machine as the host, and says whom it asks for
        public async Task ThisMachinesOwnRequests_FindRoomBesideAProxysOnIt(string? named, string? passedOnFor)
        {
            await Start();
            using var api = Host<Startup>();
            Globals.OpenAPI = true;
            (ContractRequestReads.MostInside, ContractRequestReads.DoorWaitMs) = (40, 500);
            var held = await TakeEveryPlace(api);
            var passedOn = Enumerable.Range(0, 40).Select(_ => AskFor(api, Stored(), from: "127.0.0.1", named: named, passedOnFor: passedOnFor)).ToList();
            await Until(() => passedOn.Any(a => a.IsCompleted), "the proxy's find no more room"); // more than the eight rooms of this machine's own
            Assert.True(Now.Inside >= 8, Now.ToString());
            var uid = Stored();
            var own = AskFor(api, uid, from: "127.0.0.1");
            await Task.Delay(1_000);
            Assert.False(own.IsCompleted, own.IsCompleted ? own.Result.Text : "");
            _release.Set();
            Assert.Contains(uid, (await own.WaitAsync(TimeSpan.FromSeconds(30))).Text);
            await Task.WhenAll(passedOn.Append(held));
        }

        /// <summary>
        /// A signature or a new address reads no contract code, and is given however many of its caller's requests wait for something else.
        /// In an HD wallet a new address's contracts are looked for, as they are for a restore: that is held back.
        /// </summary>
        [Fact]
        public async Task ARouteThatReadsNoCode_IsNotHeldBack()
        {
            var hd = Globals.HDWallet;
            await Start();
            using var api = Host<Startup>();
            ContractRequestReads.MostInside = ContractRequestReads.MostAtDoor = 0;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await AskFor(api, Stored())).Status);
            Assert.Equal(HttpStatusCode.OK, (await Ask(api, "/api/V1/GetNewAddress")).Status);
            Assert.Equal(HttpStatusCode.OK, (await Ask(api, "/api/V1/CreateSignatureFromPrivateKey", JsonConvert.SerializeObject(new { PrivateKey = KeyOf(Casters[0]), Message = "a text" }), "127.0.0.1")).Status);
            Globals.HDWallet = true;
            try { Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Ask(api, "/api/V1/GetNewAddress")).Status); }
            finally { Globals.HDWallet = hd; }
        }

        /// <summary>One caller's many waiting reads do not keep another's waiting.</summary>
        [Fact]
        public async Task APlaceGoesToTheCallerThatHasReadLeast()
        {
            await Start();
            using var api = Host<Startup>();
            ContractRequestReads.Places = 1;
            var held = await TakeEveryPlace(api);
            var many = new List<Task>();
            for (var i = 0; i < 8; i++)
            {
                many.Add(AskFor(api, Stored()));
                await Until(() => Now.Waiting == i + 1, "one more waits");
            }
            var uid = Stored();
            var other = AskFor(api, uid, from: "10.2.0.1");
            await Until(() => Now.Waiting == 9, "the other caller's waits");
            _read.Clear();
            _release.Set();
            await Task.WhenAll(many.Append(held).Append(other));
            Assert.InRange(_read.ToList().IndexOf(BodyOf(uid)), 0, 1);
        }

        /// <summary>Work a request began and left running is this node's own, not the request's: it takes no place.</summary>
        [Fact]
        public async Task WorkThatOutlivesItsRequest_TakesNoPlace()
        {
            await Start();
            using var api = Host<Startup>();
            var (body, answered) = (BodyOf(Stored()), new TaskCompletionSource());
            Task? work = null;
            using var host = HostOf(context =>
            {
                work = Task.Run(async () => { await answered.Task; SmartContractMain.GenerateSmartContractInMemory(body); });
                return context.Response.WriteAsync("begun");
            });
            var held = await TakeEveryPlace(api);
            Assert.Equal("begun", (await Ask(host, "/")).Text);
            await Until(() => Now.Inside == 2, "its request has ended");
            answered.SetResult();
            await work!.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains(body, _read);
            _release.Set();
            await held;
        }

        /// <summary>
        /// The loop that fetches the pictures of a shop's listings goes on after the request that connected to the shop, over as many
        /// contracts as the shop names. Its reads take places in turn with the requests', and none of their rooms. A contract that cannot be
        /// read is not read again in each round, and does not keep the loop from the listings after it.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task AShopsListings_AreReadInTurn_AndOneThatFailsNotInEachRound(bool oneOfSeveralShops, bool disconnected)
        {
            await Start();
            using var api = Host<Startup>();
            var (fails, reads) = (Stored(), Stored());
            _fails[BodyOf(fails)] = true;
            var data = new DecShopData { DecShop = new DecShop { ListingCount = 2 }, Listings = new() { new Listing { Id = 1, SmartContractUID = fails }, new Listing { Id = 2, SmartContractUID = reads } } };
            var connection = new ShopConnection { ShopURL = "vfx://a-shop", LastReceiveMessage = TimeUtil.GetTime() };
            var (clients, shop, locked) = (Globals.ConnectedClients, Globals.DecShopData, Globals.AssetDownloadLock);
            using var stop = new CancellationTokenSource();
            Task? loop = null;
            using var host = HostOf(context => // as the route that connects to a shop begins it
            {
                loop = Task.Run(() => oneOfSeveralShops ? DSTMultiClient.GetShopListingAssets(stop.Token, Casters[0].Address, connection) : DSTClient.GetShopListingAssets(stop.Token, Casters[0].Address));
                return context.Response.WriteAsync("begun");
            });
            try
            {
                (Globals.ConnectedClients, Globals.DecShopData, Globals.AssetDownloadLock) = (new() { ["a-shop"] = new DSTConnection { LastReceiveMessage = TimeUtil.GetTime() } }, data, true); // (nothing is fetched)
                (Globals.MultiDecShopData[connection.ShopURL], DSTMultiClient.ShopConnections[connection.ShopURL]) = (data, connection);
                var held = await TakeEveryPlace(api);
                _read.Clear();
                Assert.Equal("begun", (await Ask(host, "/")).Text);
                await Until(() =>
                {
                    var fetched = oneOfSeveralShops ? DSTMultiClient.AssetDownloadQueue : DSTClient.AssetDownloadQueue; // (made anew as the loop begins)
                    fetched[fails] = fetched[reads] = true;
                    return Now.Waiting == 1 || _read.Count > 0;
                }, "the loop's read waits for a place");
                Assert.Equal((2, 2, 1), (Now.Inside, Now.Reading, Now.Waiting));
                Assert.Empty(_read);
                if (disconnected) stop.Cancel();
                _release.Set();
                await held;
                if (disconnected)
                {
                    await loop!.WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.Equal(BodyOf(fails), Assert.Single(_read)); // the one it waited for, and no other
                    return;
                }
                await Task.Delay(3_500); // a round begins a second after the last
                Assert.Equal(new[] { BodyOf(fails), BodyOf(reads) }, _read.ToArray());
                Assert.Equal(default, Now);
            }
            finally
            {
                stop.Cancel();
                _release.Set();
                if (loop != null) await loop.WaitAsync(TimeSpan.FromSeconds(30));
                (Globals.ConnectedClients, Globals.DecShopData, Globals.AssetDownloadLock) = (clients, shop, locked);
                Globals.MultiDecShopData.TryRemove(connection.ShopURL, out _);
                DSTMultiClient.ShopConnections.TryRemove(connection.ShopURL, out _);
            }
        }

        /// <summary>A request over many contracts begins no further read once its caller went away; the one it was in goes on, and is not taken for one that failed.</summary>
        [Theory]
        [InlineData("/vbtcapi/VBTC/GetAllVBTCBalances/")]
        [InlineData("/vbtcapi/VBTC/GetContractList/")]
        [InlineData("/scapi/SCV1/GetMintedSmartContracts/1")]
        [InlineData("/scapi/SCV1/GetAllSmartContracts/1")]
        [InlineData("/scapi/SCV1/GetAllSmartContracts/1/false/false")]
        public async Task ARequestWhoseCallerWentAway_BeginsNoFurtherRead(string path)
        {
            await Start();
            using var api = Host<Startup>();
            AccountData.GetAccounts().InsertSafe(new Account { Address = Casters[0].Address, PublicKey = Casters[0].Pub, PrivateKey = "00", Balance = 0M });
            static List<SmartContractFeatures> Evolves() => new() { new() { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(new[] { new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first" }, new EvolvingFeature { EvolutionState = 2, Name = "two", Description = "second" } }) } };
            for (var i = 0; i < 6; i++)
            {
                var uid = NewUid();
                Stored(path.Contains("VBTC") ? Vault(uid) : Body(uid, path.EndsWith("/false") ? null : Evolves()), uid);
                if (path.Contains("VBTC")) continue;
                var copy = SmartContractMain.GenerateSmartContractInMemory(BodyOf(uid));
                copy.IsMinter = true;
                if (path.EndsWith("/false")) SmartContractMain.SmartContractData.GetSCs().InsertSafe(SmartContractMain.SmartContractData.Stub(copy, uid)); // kept without its texts: what it is, its code says
                else SmartContractMain.SmartContractData.SaveSmartContract(copy, null);
            }
            if (path.EndsWith('/')) path += Casters[0].Address;
            var held = await TakeEveryPlace(api, "10.2.0.1");
            _read.Clear();
            using (var gone = new CancellationTokenSource())
            {
                var asked = api.CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Get, path) { Headers = { { "From-Address", "10.1.0.1" } } }, gone.Token);
                await Until(() => Now.Waiting == 1 || asked.IsCompleted, "its first read waits");
                gone.Cancel();
                _release.Set();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
            }
            await held;
            await Until(() => Now == default, "nothing is left behind");
            Assert.Single(_read.Distinct());

            _read.Clear();
            Assert.Contains("SmartContractUID", (await Ask(api, path)).Text); // the same request, waited for
            Assert.InRange(_read.Distinct().Count(), 5, 8); // (those of the held requests are its address's too)
        }

        // ── The one point ───────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Where contract code is run, and where a place for it is taken: a new way to run it fails here, so that it takes one, unless only a
        /// block's apply comes to it.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryWayToRunContractCode_TakesAPlace()
        {
            Assert.Equal(new[]
            {
                "BaseCommand.cs",                                                    // the operator's own command
                "EvolvingFeature.cs", "EvolvingFeature.cs", "EvolvingFeature.cs",    // GetNewEvolveState, GetNewDevolveState, GetNewSpecificState
                "EvolvingFeature.cs", "EvolvingFeature.cs", "EvolvingFeature.cs",    // EvolveNFTAsync, DevolveNFTAsync, EvolveToSpecificStateNFTAsync: a block's apply
                "SmartContractMain.cs", "SmartContractMain.cs",                      // CreateSmartContractAsync, ReadInMemory
            }, FilesWith(@"new TrilliumRepl\b"));
            Assert.Equal(new[]
            {
                "EvolvingFeature.cs", "EvolvingFeature.cs", "EvolvingFeature.cs",
                "LedgerIntegrityRules.cs",                                           // FactsOf, which parses it
                "SCV1Controller.cs",                                                 // AddNFTDataFromNetwork, before its time to answer in runs
                "SmartContractMain.cs", "SmartContractMain.cs",
                "VBTCChainView.cs",                                                  // FromState, before the vault's lock
            }, FilesWith(@"ContractRequestReads\.Place\("));
        }

        /// <summary>
        /// A scope that reads are made in says so where they are this node's own; those that do not are a judgement's or an apply's, whose
        /// reads take no place: each is one of these. A new one fails here.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void AScopeOfThisNodesOwnReads_SaysSo()
        {
            Assert.Equal(new[]
            {
                "AuditReplayScanService.cs", "AuditReplayScanService.cs", "BlockValidatorService.cs", "BlockValidatorService.cs", "FundLossHistoryScanService.cs",
                "LedgerIntegrityRules.cs",                                           // StoredReadUnitsAsJudged, a transaction's units as its block counts them
                "StateData.cs", "StateData.cs",
                "TransactionValidatorService.cs", "TransactionValidatorService.cs",  // VerifyTX, on both sides of the height
                "VBTCWithdrawalStoreRebuildService.cs",
            }, FilesWith(@"ContractReadScope\.(Begin|Suspend)\((?![^;]*[Ff]orItself\))"));
        }

        private static IEnumerable<string> FilesWith(string code, [CallerFilePath] string here = "")
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(here))!, "VerifiedXCore");
            return System.IO.Directory.EnumerateFiles(root, "*.cs", System.IO.SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{System.IO.Path.DirectorySeparatorChar}obj{System.IO.Path.DirectorySeparatorChar}"))
                .SelectMany(f => Regex.Matches(System.IO.File.ReadAllText(f), code).Select(_ => System.IO.Path.GetFileName(f)))
                .OrderBy(f => f, StringComparer.Ordinal);
        }
    }
}
