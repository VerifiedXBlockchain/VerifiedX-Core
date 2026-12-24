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
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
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
        private readonly int _nftTimeout = Globals.NFTTimeout;
        private readonly Account? _signer = Globals.ArbiterSigningAddress;
        private readonly (long, long) _heights = (Globals.PathAuditRulesHeight, Globals.StoredReadBudgetHeight);
        private readonly (int, int, int, int, int) _limits = (ContractRequestReads.Places, ContractRequestReads.MostInside, ContractRequestReads.MostAtDoor, ContractRequestReads.DoorWaitMs, ContractRequestReads.GivesWayMs);

        private readonly ManualResetEventSlim _release = new();
        private readonly ConcurrentDictionary<string, bool> _held = new(); // bodies whose read stays until released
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
            };
        }

        public override void Dispose()
        {
            _release.Set();
            SpinWait.SpinUntil(() => ContractRequestReads.NowForTests == default, 10_000);
            SmartContractMain.DecompileForTests = null;
            (ContractRequestReads.Places, ContractRequestReads.MostInside, ContractRequestReads.MostAtDoor, ContractRequestReads.DoorWaitMs, ContractRequestReads.GivesWayMs) = _limits;
            (Globals.PathAuditRulesHeight, Globals.StoredReadBudgetHeight) = _heights;
            Globals.ArbiterSigningAddress = _signer;
            Startup.APIEnabled = _api;
            Globals.NFTTimeout = _nftTimeout;
            base.Dispose();
        }

        private static int _uids;
        private static string NewUid() => $"5e{Interlocked.Increment(ref _uids):x30}:{TimeUtil.GetTime()}";

        private string Body(string uid, List<SmartContractFeatures>? features = null) => VbtcTestContracts.BuildContractData(uid, Casters[0].Address, features);

        private string Stored(string? body = null, string? uid = null)
        {
            uid ??= NewUid();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body ?? Body(uid), MinterAddress = Casters[0].Address, OwnerAddress = Casters[0].Address });
            return uid;
        }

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
        private static TestServer HostOf(RequestDelegate route) => new(new WebHostBuilder().ConfigureServices(s => s.AddRouting()).Configure(app =>
        {
            app.UseRouting();
            app.UseContractRequestReads();
            app.UseEndpoints(routes => routes.MapGet("/", route));
        }));

        private static async Task<(HttpStatusCode Status, string Text)> Ask(TestServer host, string path, string? json = null, string from = "10.1.0.1")
        {
            using var request = new HttpRequestMessage(json == null ? HttpMethod.Get : HttpMethod.Post, path);
            request.Headers.Add("From-Address", from);
            if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var answer = await host.CreateClient().SendAsync(request);
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        private static Task<(HttpStatusCode Status, string Text)> AskFor(TestServer api, string uid, string from = "10.1.0.1") => Ask(api, "/scapi/SCV1/GetSmartContractData/" + uid, from: from);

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
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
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

        /// <summary>Each way a request has contract code run or parsed waits for a place, whatever scope the read opens.</summary>
        [Theory]
        [InlineData("a contract")]
        [InlineData("a vault the chain watches")]
        [InlineData("a wallet's vault record")]
        [InlineData("a wallet's restore")]
        [InlineData("an evolution")]
        [InlineData("a contract taken from the network")]
        [InlineData("the arbiter's signature")]
        public async Task ARead_WaitsForAPlace_OnEveryRoute(string what)
        {
            await Start();
            using var api = Host<Startup>();
            using var arbiter = Host<ArbiterStartup>();
            var uid = NewUid();
            var vault = VbtcTestContracts.VaultContractData(uid, Casters[0].Address, "bc1q" + uid[..32].PadLeft(38, '4'));
            var (host, path, json, answer) = (api, "/scapi/SCV1/GetSmartContractData/" + uid, (string?)null, $"\"SmartContractUID\":\"{uid}\"");
            switch (what)
            {
                case "a contract":
                    Stored(uid: uid);
                    break;
                case "a vault the chain watches":
                    Stored(vault, uid);
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = uid[..32], SmartContractUID = uid, KeyUID = uid, Holders = new List<string>(), MinSigners = 1, CreatedAtVfxHeight = 1 });
                    Assert.True(VBTCService.IsKnownVault(uid, Tip + 1));
                    break;
                case "a wallet's vault record":
                    Stored(vault, uid);
                    AccountData.GetAccounts().InsertSafe(new Account { Address = Casters[0].Address, PublicKey = Casters[0].Pub, PrivateKey = "00", Balance = 0M });
                    Assert.True(VBTCService.IsVbtcV2Contract(SmartContractStateTrei.GetSmartContractState(uid))); // kept: what is read now is its record
                    (path, answer) = ("/vbtcapi/VBTC/ResyncVBTCContracts", "\"Success\":true");
                    break;
                case "a wallet's restore":
                    Stored(uid: uid);
                    (path, answer) = ("/api/V1/ImportPrivateKey/" + Casters[0].Key.secret.ToString("x").TrimStart('0').PadLeft(64, '0'), Casters[0].Address);
                    break;
                case "an evolution":
                    Stored(Body(uid, new() { new() { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(new[] { new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first" }, new EvolvingFeature { EvolutionState = 2, Name = "two", Description = "second" } }) } }), uid);
                    (path, answer) = ($"/txapi/TXV1/GetNFTEvolveData/{uid}/{Casters[1].Address}/2", "ChangeEvolveStateSpecific()");
                    break;
                case "a contract taken from the network":
                    Stored(uid: uid);
                    Globals.NFTTimeout = 60;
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

            var asked = Ask(host, path, json);
            await Until(() => Now.Waiting == 1 || asked.IsCompleted, "the read waits");
            await Task.Delay(200);
            Assert.False(asked.IsCompleted);
            Assert.Equal((2, 1), (Now.Reading, Now.Waiting));
            Assert.Empty(_read);
            _release.Set();
            Assert.Contains(answer, (await asked.WaitAsync(TimeSpan.FromSeconds(30))).Text);
            await held;
            await Until(() => Now == default, "nothing is left behind");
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

        /// <summary>
        /// Every 150 blocks a block first waits until the queries this node has open are read to their end. A request that reads contracts
        /// within one does not wait for that block meanwhile.
        /// </summary>
        [Fact]
        public async Task ABlockThatWaitsForARequestsQuery_IsNotWaitedForByIt()
        {
            await Start();
            ContractRequestReads.GivesWayMs = 600_000;
            var named = Enumerable.Range(0, 3).Select(_ => Stored()).ToList();
            _held[BodyOf(named[0])] = true;
            using var host = HostOf(context =>
            {
                foreach (var state in SmartContractStateTrei.GetSCST().Query().ToEnumerable())
                    if (named.Contains(state.SmartContractUID)) SmartContractMain.ReadStored(state);
                return context.Response.WriteAsync("read");
            });
            var asked = Ask(host, "/");
            await Until(() => _running == 1, "the first is read");
            var block = Relayed(NextBlock(null, null));
            block.Height = (Tip / 150 + 1) * 150;
            var judged = Task.Run(() => BlockValidatorService.ValidateBlock(block, false));
            await Task.Delay(500);
            Assert.False(judged.IsCompleted); // it waits for the query
            _release.Set();
            Assert.Equal("read", (await asked.WaitAsync(TimeSpan.FromSeconds(30))).Text);
            await judged.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(3, _read.Count);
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

        // ── The one point ───────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Where contract code is run, and where a place for it is taken: a new way to run it fails here, so that it takes one, unless only a
        /// block's apply comes to it.
        /// </summary>
        [Fact]
        public void EveryWayToRunContractCode_TakesAPlace()
        {
            Assert.Equal(new[]
            {
                "BaseCommand.cs",                                                    // the operator's own command
                "EvolvingFeature.cs", "EvolvingFeature.cs", "EvolvingFeature.cs",    // GetNewEvolveState, GetNewDevolveState, GetNewSpecificState
                "EvolvingFeature.cs", "EvolvingFeature.cs", "EvolvingFeature.cs",    // EvolveNFTAsync, DevolveNFTAsync, EvolveToSpecificStateNFTAsync: a block's apply
                "SmartContractMain.cs", "SmartContractMain.cs",                      // CreateSmartContractAsync, ReadInMemory
            }, FilesWith(@"new TrilliumRepl\(\)"));
            Assert.Equal(new[]
            {
                "EvolvingFeature.cs", "EvolvingFeature.cs", "EvolvingFeature.cs",
                "LedgerIntegrityRules.cs",                                           // FactsOf, which parses it
                "SmartContractMain.cs", "SmartContractMain.cs",
            }, FilesWith(@"ContractRequestReads\.Place\(\)"));
        }

        /// <summary>
        /// A scope that reads are made in says so where they are this node's own; those that do not are a judgement's or an apply's, whose
        /// reads take no place: each is one of these. A new one fails here.
        /// </summary>
        [Fact]
        public void AScopeOfThisNodesOwnReads_SaysSo()
        {
            Assert.Equal(new[]
            {
                "AuditReplayScanService.cs", "AuditReplayScanService.cs", "BlockValidatorService.cs", "BlockValidatorService.cs", "FundLossHistoryScanService.cs",
                "LedgerIntegrityRules.cs",                                           // StoredReadUnitsAsJudged, a transaction's units as its block counts them
                "StateData.cs", "StateData.cs",
                "TransactionValidatorService.cs", "TransactionValidatorService.cs",  // VerifyTX, on both sides of the height
                "VBTCWithdrawalStoreRebuildService.cs",
            }, FilesWith(@"ContractReadScope\.(Begin|Suspend)\((?![^;]*ForItself\))"));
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
