using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// GetAllSmartContracts/{pageNumber}/{search} reaches the search overload. The excludeToken overload's two-segment
    /// route used to take it and fail to bind the search text as a bool (400). A contract whose code cannot be read is
    /// listed by its id, and the lists show the wallet's other contracts beside it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class GetAllSmartContractsRouteTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly bool _priorApiEnabled = Startup.APIEnabled;

        public GetAllSmartContractsRouteTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"scroute_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Startup.APIEnabled = true;
        }

        public void Dispose()
        {
            Startup.APIEnabled = _priorApiEnabled;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>Records the route the request was served by (the endpoint stays on the context after the pipeline).</summary>
        private sealed class RouteCapture : IStartupFilter
        {
            public string? Pattern;
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (ctx, nxt) =>
                {
                    await nxt();
                    Pattern = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
                });
                next(app);
            };
        }

        private static async Task<(HttpStatusCode Status, string? Route)> Get(string path)
        {
            var capture = new RouteCapture();
            using var server = new TestServer(new WebHostBuilder()
                .ConfigureServices(s => s.AddSingleton<IStartupFilter>(capture))
                .UseStartup<Startup>());
            var r = await server.CreateClient().GetAsync(path);
            return (r.StatusCode, capture.Pattern);
        }

        private const string Search = "scapi/SCV1/GetAllSmartContracts/{pageNumber}/{**search}";

        [Theory]
        [InlineData("/scapi/SCV1/GetAllSmartContracts/1/abc")]
        [InlineData("/scapi/SCV1/GetAllSmartContracts/1/abc/def")]
        public async Task PageAndSearch_ReachesTheSearchOverload(string path)
        {
            var (status, route) = await Get(path);

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(Search, route);
        }

        [Theory]
        [InlineData("/scapi/SCV1/GetAllSmartContracts/1", "scapi/SCV1/GetAllSmartContracts/{pageNumber}")]
        [InlineData("/scapi/SCV1/GetAllSmartContracts/1/true", "scapi/SCV1/GetAllSmartContracts/{pageNumber}/{excludeToken:bool?}")]
        [InlineData("/scapi/SCV1/GetAllSmartContracts/1/false/true", "scapi/SCV1/GetAllSmartContracts/{pageNumber}/{excludeToken:bool?}/{tokensOnly?}")]
        [InlineData("/scapi/SCV1/GetAllSmartContracts/1/false/false/abc", "scapi/SCV1/GetAllSmartContracts/{pageNumber}/{excludeToken:bool?}/{tokensOnly?}/{**search}")]
        public async Task BoolForms_StillReachTheFilterOverload(string path, string expectedRoute)
        {
            var (status, route) = await Get(path);

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(expectedRoute, route);
        }

        private const string Owner = "xListOwner00000000000000000000000000";

        /// <summary>
        /// Puts a contract the wallet owns on chain with the code <paramref name="stored"/> gives of its readable code, and the
        /// wallet's copy of it, made while its code could be read.
        /// </summary>
        private static string Hold(int number, bool token, bool? dynamicPhases, Func<string, string>? stored)
        {
            var uid = $"{number:x32}:1700000000";
            var name = $"Contract {number}";
            var body = token ? VbtcTestContracts.TokenContractData(uid, Owner, 1000)
                : VbtcTestContracts.BuildContractData(uid, Owner, dynamicPhases is { } dynamic ? Phases(dynamic) : null, name: name);
            var copy = SmartContractMain.GenerateSmartContractInMemory(body);
            copy.IsMinter = true;
            SmartContractMain.SmartContractData.SaveSmartContract(copy, null);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = stored == null ? body : stored(body), MinterAddress = Owner, OwnerAddress = Owner, IsToken = token,
            });
            return uid;
        }

        private static List<SmartContractFeatures> Phases(bool dynamic) => new()
        {
            new SmartContractFeatures
            {
                FeatureName = FeatureName.Evolving,
                FeatureFeatures = JArray.FromObject(new[] { 1, 2 }.Select(state => new EvolvingFeature
                {
                    EvolutionState = state, Name = $"Phase {state}", Description = "a phase", IsDynamic = dynamic, IsCurrentState = state == 1,
                    EvolveBlockHeight = dynamic ? 10 * state : null,
                })),
            },
        };

        /// <summary>Code that does not run, code that takes more to read than one read may, and no code at all.</summary>
        private static readonly Func<string, string>[] CannotBeRead =
        {
            _ => NEW29_ContractCodeTests.Body("let broken = = ("),
            ContractOwnReadsTests.OverTheReadLimits,
            _ => "",
        };

        private static async Task<JObject> List(string path)
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = Owner });
            using var server = new TestServer(new WebHostBuilder().UseStartup<Startup>());
            return JObject.Parse(await server.CreateClient().GetStringAsync(path));
        }

        /// <summary>
        /// The answer lists every contract, newest first: the readable ones as they read, each other by its id with a note, and
        /// with every field a readable one has, as a wallet that misses one drops the whole list.
        /// </summary>
        private static void AssertListsAll(JObject answer, string[] readable, string[] unreadable)
        {
            Assert.Equal(readable.Length + unreadable.Length, (int)answer["Count"]!);
            var results = Assert.IsType<JArray>(answer["Results"]).Cast<JObject>().ToList();
            Assert.Equal(readable.Concat(unreadable).OrderByDescending(uid => uid, StringComparer.Ordinal), results.Select(r => (string)r["SmartContractUID"]!));

            JObject Entry(string uid) => results.Single(r => (string)r["SmartContractUID"]! == uid);
            Assert.All(readable, uid => Assert.DoesNotContain("could not be read", (string)Entry(uid)["Description"]!));
            var whole = Entry(readable[0]);
            foreach (var entry in unreadable.Select(Entry))
            {
                Assert.Equal("Unreadable contract", (string)entry["Name"]!);
                Assert.Contains("could not be read", (string)entry["Description"]!);
                Assert.Equal(Owner, (string)entry["MinterAddress"]!);
                Assert.Equal(whole["IsToken"], entry["IsToken"]);
                Assert.Equal(whole["IsPublished"], entry["IsPublished"]);
                foreach (var field in whole.Properties().Concat(((JObject)whole["SmartContractAsset"]!).Properties()).Where(f => f.Value.Type != JTokenType.Null))
                    Assert.Equal(field.Value.Type, entry.SelectToken(field.Path[(whole.Path.Length + 1)..])!.Type);
            }
        }

        [Theory]
        [InlineData("GetAllSmartContracts/1", false)]
        [InlineData("GetAllSmartContracts/1/contract", false)]
        [InlineData("GetAllSmartContracts/1/true", false)]
        [InlineData("GetAllSmartContracts/1/true/false", false)]
        [InlineData("GetAllSmartContracts/1/false/false/contract", false)]
        [InlineData("GetAllSmartContracts/1/false/true", true)]
        public async Task AContractThatCannotBeRead_IsListedByItsId_BesideTheOthers(string path, bool tokens)
        {
            var first = Hold(1, tokens, null, null);
            var unreadable = CannotBeRead.Select((stored, i) => Hold(2 + i, tokens, null, stored)).ToArray();
            var last = Hold(9, tokens, null, null);

            AssertListsAll(await List("/scapi/SCV1/" + path), new[] { first, last }, unreadable);
        }

        [Theory]
        [InlineData("GetMintedSmartContracts/1")]
        [InlineData("GetMintedSmartContracts/1/contract")]
        public async Task TheMintedList_ListsAContractThatCannotBeRead_BesideTheOthers(string path)
        {
            var first = Hold(1, false, false, null);
            var unreadable = CannotBeRead.Select((stored, i) => Hold(2 + i, false, false, stored)).ToArray();
            Hold(8, false, true, null); // evolves by itself: not in this list, as before
            var last = Hold(9, false, false, null);

            AssertListsAll(await List("/scapi/SCV1/" + path), new[] { first, last }, unreadable);
        }

        /// <summary>The wallet's copy of <paramref name="uid"/> as it is kept when it keeps no texts (past its size or the budget).</summary>
        private static long KeepWithoutTexts(string uid)
        {
            var copies = SmartContractMain.SmartContractData.GetSCs();
            var copy = copies.FindOne(x => x.SmartContractUID == uid);
            var stub = SmartContractMain.SmartContractData.Stub(copy, uid);
            stub.Id = copy.Id;
            Assert.True(copies.Update(stub));
            return copy.Id;
        }

        /// <summary>
        /// Contracts whose copies keep no texts, readable or not, are listed as the others: one that cannot be read by its id, under
        /// its copy's own id, not dropped, and the list not failed by asking whether it is a vault.
        /// </summary>
        [Theory]
        [InlineData("GetAllSmartContracts/1")]
        [InlineData("GetAllSmartContracts/1/true")]
        [InlineData("GetAllSmartContracts/1/false/false")]
        [InlineData("GetAllSmartContracts/1/false/false/contract")]
        public async Task ContractsWhoseCopiesKeepNoTexts_AreListed_ReadableOrNot(string path)
        {
            var first = Hold(1, false, null, null);
            var unreadable = CannotBeRead.Select((stored, i) => Hold(2 + i, false, null, stored)).ToArray();
            var last = Hold(9, false, null, null);
            var ids = new[] { first, last }.Concat(unreadable).ToDictionary(uid => uid, KeepWithoutTexts);

            var answer = await List("/scapi/SCV1/" + path);

            AssertListsAll(answer, new[] { first, last }, unreadable);
            foreach (var entry in answer["Results"]!)
                Assert.Equal(ids[(string)entry["SmartContractUID"]!], (long)entry["Id"]!);
        }

        /// <summary>A page that holds nothing but contracts that cannot be read lists them too.</summary>
        [Fact]
        public async Task APageOfOnlyUnreadableContracts_ListsThem()
        {
            var unreadable = CannotBeRead.Select((stored, i) => Hold(2 + i, false, null, stored)).ToArray();

            var answer = await List("/scapi/SCV1/GetAllSmartContracts/1");

            Assert.Equal(unreadable.Length, (int)answer["Count"]!);
            Assert.Equal(unreadable.Reverse(), answer["Results"]!.Select(r => (string)r["SmartContractUID"]!));
        }
    }
}
