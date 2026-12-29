using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// GetAllSmartContracts/{pageNumber}/{search} reaches the search overload. The excludeToken overload's two-segment
    /// route used to take it and fail to bind the search text as a bool (400). A contract whose code cannot be read is
    /// listed by its id, and the lists show the wallet's other contracts beside it. An answer has a fixed most size, whatever texts
    /// the contracts' code computes.
    /// </summary>
    [Collection("DbContextSequential")]
    public class GetAllSmartContractsRouteTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly bool _priorApiEnabled = Startup.APIEnabled;
        private readonly long _priorApplied = StateData.StateAppliedThrough;

        public GetAllSmartContractsRouteTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"scroute_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Startup.APIEnabled = true;
            StateData.NoteStateAppliedThrough(StateWriteContext.StampHeight); // what a test stores is stamped with this block: it was applied
        }

        public void Dispose()
        {
            Startup.APIEnabled = _priorApiEnabled;
            StateData.NoteStateAppliedThrough(_priorApplied);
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

        private const string Control = "\u0001"; // six characters in an answer

        /// <summary>
        /// The contract's code with <paramref name="variable"/>, a text it holds, computed instead: <paramref name="filler"/> doubled
        /// <paramref name="doublings"/> times. The rules for a contract a transaction carries take it.
        /// </summary>
        private static string Computing(string body, string variable, string filler, int doublings)
        {
            var source = NEW29_ContractCodeTests.Source(body);
            var computing = new Regex($"(let|var) {variable} = \"[^\"]*\"").Replace(source,
                $"var {variable} = \"{filler}\"\n" + string.Concat(Enumerable.Repeat($"{variable} = {variable} + {variable}\n", doublings))
                + (variable.EndsWith("Properties", StringComparison.Ordinal) ? $"{variable} = \"colour:\" + {variable}\n" : ""), 1);
            Assert.NotEqual(source, computing);
            var stored = NEW29_ContractCodeTests.Body(computing);
            Assert.Null(LedgerIntegrityRules.ContractBodyReadRefusal(stored, false, out _));
            return stored;
        }

        /// <summary>A page at most: nine entries, and what an answer writes beside their texts.</summary>
        private const int MostPageBytes = 9 * (ContractListEntry.MaxBytes + 8 * 1024);

        private static async Task<(JObject Answer, int Bytes)> Measured(string path)
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = Owner });
            using var server = new TestServer(new WebHostBuilder().UseStartup<Startup>());
            var bytes = await server.CreateClient().GetByteArrayAsync("/scapi/SCV1/" + path);
            return (JObject.Parse(Encoding.UTF8.GetString(bytes)), bytes.Length);
        }

        /// <summary>The entry has every field, of the same type, that the contract has as its code is read.</summary>
        private static void AssertHasTheFieldsOf(JToken whole, JToken entry)
        {
            Assert.Equal(whole.Type, entry.Type);
            if (whole is not JObject fields) return;
            foreach (var field in fields.Properties().Where(f => f.Value.Type != JTokenType.Null))
                AssertHasTheFieldsOf(field.Value, entry[field.Name]!);
        }

        /// <summary>
        /// A page of contracts of a few hundred characters that each compute a text of two million: every list answers within a fixed
        /// size, lists each of them with all its fields, and says that its texts are not whole.
        /// </summary>
        [Theory]
        [InlineData("GetAllSmartContracts/1", null)]
        [InlineData("GetAllSmartContracts/1/contract", null)]
        [InlineData("GetAllSmartContracts/1/true/false", null)]
        [InlineData("GetAllSmartContracts/1/false/false/contract", null)]
        [InlineData("GetMintedSmartContracts/1", false)]
        [InlineData("GetMintedSmartContracts/1/contract", false)]
        public async Task APageOfContractsThatComputeLongTexts_AnswersWithinAFixedSize(string path, bool? dynamicPhases)
        {
            var uids = Enumerable.Range(1, 9).Select(i => Hold(i, false, dynamicPhases, body => Computing(body, i % 2 == 0 ? "Name" : "Description", Control, 21))).ToList();

            var (answer, bytes) = await Measured(path);

            Assert.True(bytes <= MostPageBytes, $"{bytes}");
            Assert.Equal(9, (int)answer["Count"]!);
            var results = answer["Results"]!.ToList();
            Assert.Equal(Enumerable.Reverse(uids), results.Select(r => (string)r["SmartContractUID"]!));
            foreach (var entry in results)
            {
                var whole = JObject.Parse(JsonConvert.SerializeObject(SmartContractMain.ReadStored(SmartContractStateTrei.GetSmartContractState((string)entry["SmartContractUID"]!))));
                AssertHasTheFieldsOf(whole, entry);
                var (longText, other) = ((string)whole["Name"]!).Length > 1_000 ? ("Name", "Description") : ("Description", "Name");
                Assert.StartsWith((string)entry[longText]!, (string)whole[longText]!);
                Assert.Equal(ContractListEntry.CutTextChars, ((string)entry[longText]!).Length);
                Assert.Equal(whole[other], entry[other]);
                Assert.True((bool)entry["TextsOnChain"]!);
            }
        }

        /// <summary>
        /// Whatever text of a contract its code computes, in whatever kind of feature, the entry is within the limit and the wallet's
        /// ordinary contract beside it is listed as it reads.
        /// </summary>
        [Theory]
        [InlineData("plain", "MinterName", Control)]
        [InlineData("plain", "FileName", Control)] // the asset's name and its extension
        [InlineData("plain", "AssetAuthorName", Control)]
        [InlineData("plain", "Properties", Control)]
        [InlineData("phases", "description", Control)]
        [InlineData("phases", "assetName", Control)]
        [InlineData("phases", "EvolveStateAProperties", Control)]
        [InlineData("royalty", "RoyaltyPayToAddress", Control)]
        [InlineData("assets", "fileName", Control)]
        [InlineData("assets", "assetAuthorName", Control)]
        [InlineData("token", "TokenName", Control)]
        [InlineData("token", "TokenTicker", Control)]
        [InlineData("token", "TokenImageURL", Control)]
        [InlineData("token", "TokenImageBase", "  ")] // blank, which is no icon a wallet may not draw
        [InlineData("V1", "proofs", Control)]
        [InlineData("V1", "imageBase", Control)]
        [InlineData("vault", "validators", "x,")] // half a million holders
        [InlineData("vault", "proof", Control)]
        [InlineData("vault", "imageBase", Control)]
        public async Task WhateverTextTheCodeComputes_ItsEntryIsWithinTheLimit(string kind, string variable, string filler)
        {
            var ordinary = Hold(1, false, null, null);
            var uid = Hold(2, false, null, _ => Computing(CodeOf(kind), variable, filler, 19));
            var whole = JsonConvert.SerializeObject(SmartContractMain.ReadStored(SmartContractStateTrei.GetSmartContractState(uid)));
            Assert.True(Encoding.UTF8.GetByteCount(whole) > ContractListEntry.MaxBytes, $"{whole.Length}"); // the code did compute it

            var (answer, bytes) = await Measured("GetAllSmartContracts/1");

            Assert.True(bytes <= ContractListEntry.MaxBytes + 16 * 1024, $"{bytes}");
            var results = answer["Results"]!.ToList();
            Assert.Equal(new[] { uid, ordinary }, results.Select(r => (string)r["SmartContractUID"]!));
            Assert.True((bool)results[0]["TextsOnChain"]!);
            Assert.Equal(JObject.Parse(whole)["Features"]?.Count(), results[0]["Features"]?.Count());
            AssertIsAsItReads(results[1], ordinary);
        }

        /// <summary>The code of a contract of each kind, as the node writes it.</summary>
        private static string CodeOf(string kind)
        {
            var uid = $"{2:x32}:1700000000";
            string With(FeatureName name, object feature) => VbtcTestContracts.BuildContractData(uid, Owner, new() { new() { FeatureName = name, FeatureFeatures = feature } });
            string Edited(string body, params (string Old, string New)[] edits) =>
                NEW29_ContractCodeTests.Body(edits.Aggregate(NEW29_ContractCodeTests.Source(body), (code, edit) => { Assert.Contains(edit.Old, code); return code.Replace(edit.Old, edit.New); }));
            var plain = VbtcTestContracts.BuildContractData(uid, Owner, null);
            return kind switch
            {
                "phases" => VbtcTestContracts.BuildContractData(uid, Owner, Phases(false).Select(f => { ((JArray)f.FeatureFeatures)[0]!["Properties"] = new JObject { ["colour"] = "red" }; return f; }).ToList()),
                "royalty" => With(FeatureName.Royalty, JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Flat, RoyaltyAmount = 1, RoyaltyPayToAddress = Owner })),
                "token" => VbtcTestContracts.TokenContractData(uid, Owner, 1000, tokenImageUrl: "https://example.org/icon.png"),
                "vault" => VbtcTestContracts.VaultContractData(uid, Owner, "tb1qfixture"),
                // Kinds the node writes only with files or keys of its own: the same functions, by hand.
                "assets" => Edited(plain, ("let Features = \"\"", "let Features = \"2\"\nlet MultiAssetCount = \"2\""), ("function GetNFTId()",
                    string.Concat("AB".Select(letter => $"function MultiAsset{letter}() : string\n{{\n  var fileSize = \"3\"\n  var fileName = \"{letter}.png\"\n  var assetAuthorName = \"author\"\n  return (fileName + \"|->\" + fileSize + \"|->\" + assetAuthorName)\n}}\n")) + "function GetNFTId()")),
                "V1" => Edited(plain, ("let Features = \"\"", "let Features = \"3\"\nlet AssetName = \"vBTC\"\nlet AssetTicker = \"vBTC\"\nlet DepositAddress = \"tb1qfixture\""), ("function GetNFTId()",
                    "function GetPublicKeyProofs() : string\n{\n  var proofs = \"proofs\"\n  return (proofs)\n}\nfunction GetImageBase() : string\n{\n  var imageBase = \"default\"\n  return (imageBase)\n}\nfunction GetNFTId()")),
                _ => Edited(plain, ("let AssetAuthorName", "let Properties = \"colour:red\"\nlet AssetAuthorName")),
            };
        }

        /// <summary>The entry is what the contract's code reads as, but for the id this node gives the asset at each read and the copy's own id.</summary>
        private static void AssertIsAsItReads(JToken entry, string uid)
        {
            var whole = JObject.Parse(JsonConvert.SerializeObject(SmartContractMain.ReadStored(SmartContractStateTrei.GetSmartContractState(uid))));
            string Plain(JToken contract)
            {
                foreach (var id in contract.SelectTokens("..AssetId").Append(contract["Id"]!).ToList()) id.Replace(0);
                return contract.ToString();
            }
            Assert.Equal(Plain(whole), Plain(JObject.Parse(entry.ToString())));
        }

        /// <summary>
        /// Contracts whose code holds long texts as the node writes it are listed as they read: twenty-five states that share a long
        /// description, a token with an icon, and a vault with as many holders as a transaction can carry.
        /// </summary>
        [Fact]
        public async Task ContractsThatHoldLongTextsInTheirCode_AreListedAsTheyRead()
        {
            var phases = new List<SmartContractFeatures>
            {
                new()
                {
                    FeatureName = FeatureName.Evolving,
                    FeatureFeatures = JArray.FromObject(Enumerable.Range(1, 25).Select(state => new EvolvingFeature
                    {
                        EvolutionState = state, Name = $"Phase {state}", Description = new string('d', 5_000), IsCurrentState = state == 1,
                        Properties = new Dictionary<string, string> { ["colour"] = "red", ["size"] = $"{state}" },
                    })),
                },
            };
            var holders = Enumerable.Range(0, 420).Select(i => $"x{i:x33}").ToArray();
            var proof = Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Concat(holders.Select(h => h + Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(h))) + new string('s', 370)))));
            var uids = new[]
            {
                Hold(1, false, null, _ => VbtcTestContracts.BuildContractData($"{1:x32}:1700000000", Owner, phases, description: new string('w', 20_000))),
                Hold(2, true, null, null),
                Hold(3, false, null, _ => VbtcTestContracts.VaultContractData($"{3:x32}:1700000000", Owner, "tb1qfixture", snapshot: holders, dkgProof: proof)),
            };
            Assert.True(proof.Length > 295_000, $"{proof.Length}"); // what the proof of that many holders takes

            var (answer, _) = await Measured("GetAllSmartContracts/1");

            var results = answer["Results"]!.ToList();
            Assert.Equal(Enumerable.Reverse(uids), results.Select(r => (string)r["SmartContractUID"]!));
            foreach (var entry in results) AssertIsAsItReads(entry, (string)entry["SmartContractUID"]!);
            Assert.StartsWith("data:image/", ((string)results[1].SelectToken("Features[0].FeatureFeatures.TokenImageBase")!).Trim());
        }

        /// <summary>
        /// Past the limit an icon is whole or not there, a short text is whole, every feature and state stays, and what is left out is
        /// what comes last: the entry of a contract with all kinds of features, each with every text far too long.
        /// </summary>
        [Fact]
        public void AnEntryPastTheLimit_KeepsItsFeatures_AndCutsNoIconOrShortText()
        {
            var icon = new string('i', 27_000);
            SmartContractMain Contract() => new()
            {
                Name = new string('n', 500_000), Description = "short", MinterName = "", MinterAddress = Owner, SmartContractUID = "id",
                SmartContractAsset = SmartContractAsset.GetSmartContractAsset("author", "file.png", "Asset Folder", ".png", 3),
                Properties = Enumerable.Range(0, 100_000).ToDictionary(i => $"key {i}", i => $"value {i}"),
                Features = new()
                {
                    new() { FeatureName = FeatureName.Evolving, FeatureFeatures = Enumerable.Range(1, 25).Select(state => new EvolvingFeature { EvolutionState = state, Name = $"Phase {state}", Description = new string('\u4e00', 100_000) }).ToList() },
                    new() { FeatureName = FeatureName.Token, FeatureFeatures = new TokenFeature { TokenName = "Token", TokenTicker = "TKN", TokenImageBase = icon, TokenImageURL = new string('u', 1_000_000) } },
                },
            };
            var entry = Contract();

            ContractListEntry.Fit(entry);

            Assert.True(entry.TextsOnChain);
            Assert.Equal(("short", "", Owner, "file.png"), (entry.Description, entry.MinterName, entry.MinterAddress, entry.SmartContractAsset.Name));
            var states = Assert.IsType<List<EvolvingFeature>>(entry.Features![0].FeatureFeatures);
            Assert.Equal(Enumerable.Range(1, 25).Select(i => $"Phase {i}"), states.Select(s => s.Name));
            Assert.All(states, s => Assert.Equal(ContractListEntry.CutTextChars, s.Description.Length));
            var token = Assert.IsType<TokenFeature>(entry.Features[1].FeatureFeatures);
            Assert.Equal(("Token", "TKN", icon, (string?)null), (token.TokenName, token.TokenTicker, token.TokenImageBase, token.TokenImageURL));
            Assert.InRange(entry.Properties!.Count, 1_000, 99_999);
            Assert.All(entry.Properties.SkipLast(1), p => Assert.Equal(p.Key.Replace("key", "value"), p.Value));
            Assert.StartsWith("key ", entry.Properties.Last().Key); // the last may have no value left, but not another's name
            Assert.InRange(Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(entry)), 1, ContractListEntry.MaxBytes + 8 * 1024);
        }

        /// <summary>A property whose name does not fit any more is left out: none is given under an empty name.</summary>
        [Fact]
        public void PropertiesPastTheLimit_KeepTheirNames()
        {
            var entry = new SmartContractMain { Name = "", Description = "", Properties = Enumerable.Range(0, 1_000).ToDictionary(i => $"{i:d1000}", _ => "") };

            ContractListEntry.Fit(entry);

            Assert.InRange(entry.Properties!.Count, 100, 999);
            Assert.All(entry.Properties.Keys, name => Assert.Equal(1_000, name.Length));
        }

        /// <summary>
        /// A contract that names phases and gives none is listed without that feature: the desktop wallet takes the first phase of each,
        /// and drops the whole list where there is none. The second's code gives two lists of phases, and the texts of the first
        /// phase's properties leave no room for the second list.
        /// </summary>
        [Theory]
        [InlineData("GetAllSmartContracts/1", false)]
        [InlineData("GetAllSmartContracts/1/true/false", false)]
        [InlineData("GetMintedSmartContracts/1", false)]
        [InlineData("GetAllSmartContracts/1", true)]
        [InlineData("GetAllSmartContracts/1/true/false", true)]
        [InlineData("GetMintedSmartContracts/1", true)]
        public async Task AFeatureLeftWithNoPhases_IsNotListed_AndTheContractIs(string path, bool cut)
        {
            string Code(string body)
            {
                var source = NEW29_ContractCodeTests.Source(cut ? CodeOf("phases") : body);
                if (cut) Assert.Contains("let EvolveStateAProperties = ", source);
                var powers = Enumerable.Repeat(10, 70).Concat(Enumerable.Range(0, 10).Reverse()).Concat(new[] { 0, 0 }); // the values are 2 to the power long
                var code = cut
                    ? new Regex("(let|var) EvolveStateAProperties = \"[^\"]*\"").Replace(source, "var LA = \"\u0001\"\n"
                        + string.Concat(Enumerable.Range(1, 10).Select(i => $"var L{(char)('A' + i)} = L{(char)('@' + i)} + L{(char)('@' + i)}\n")) + "var EvolveStateAProperties = \"colour:red\"\n"
                        + string.Concat(powers.Select((power, i) => $"EvolveStateAProperties = EvolveStateAProperties + \"<|>{i}:\" + L{(char)('A' + power)}\n")), 1)
                        .Replace("let Features = \"0\"", "let Features = \"0:0\"")
                    : new Regex(@"(function EvolveStates\(\)[^{]*\{\s*)return[^\n]*").Replace(source, "$1return (\"0\")", 1);
                Assert.NotEqual(source, code);
                var stored = NEW29_ContractCodeTests.Body(code);
                Assert.Null(LedgerIntegrityRules.ContractBodyReadRefusal(stored, false, out _));
                return stored;
            }
            var ordinary = Hold(1, false, false, null);
            var uid = Hold(2, false, false, Code);
            var asRead = SmartContractMain.ReadStored(SmartContractStateTrei.GetSmartContractState(uid)).Features!;
            Assert.Equal(cut ? new[] { 2, 2 } : new[] { 0 }, asRead.Select(f => ((List<EvolvingFeature>)f.FeatureFeatures).Count));

            var (answer, _) = await Measured(path);

            var results = answer["Results"]!.ToList();
            Assert.Equal(new[] { uid, ordinary }, results.Select(r => (string)r["SmartContractUID"]!));
            Assert.Equal(cut, (bool)results[0]["TextsOnChain"]!);
            Assert.Equal(cut ? new[] { 2 } : Array.Empty<int>(), results[0]["Features"]!.Select(f => f["FeatureFeatures"]!.Count()));
            AssertIsAsItReads(results[1], ordinary);
        }

        /// <summary>
        /// A contract that evolves by itself is not in the minted list, nor in its count, whatever of its phases its entry has room for:
        /// none, or only the first, which has no height of its own; and also where only the code in state says so, not the copy. The rest is taken by the address of a token's icon, which is given whole.
        /// </summary>
        [Theory]
        [InlineData("GetMintedSmartContracts/1", 0, false)]
        [InlineData("GetMintedSmartContracts/1/contract", 0, false)]
        [InlineData("GetMintedSmartContracts/1", 1, false)]
        [InlineData("GetMintedSmartContracts/1/contract", 1, false)]
        [InlineData("GetMintedSmartContracts/1", 1, true)]
        public async Task AContractThatEvolvesByItself_IsNotInTheMintedList_WhereItsPhasesAreCut(string path, int phasesLeft, bool theCopySaysSo)
        {
            var phases = Phases(true);
            var first = ((JArray)phases[0].FeatureFeatures)[0]!;
            (first["IsDynamic"], first["EvolveBlockHeight"]) = (false, null);
            var token = new SmartContractFeatures { FeatureName = FeatureName.Token, FeatureFeatures = new TokenFeature { TokenName = "Token", TokenTicker = "TKN", TokenSupply = 1, TokenImageURL = "https://example.org/icon.png" } };
            var ordinary = Hold(1, false, false, null);
            var uid = Hold(2, false, theCopySaysSo, _ => Computing(VbtcTestContracts.BuildContractData($"{2:x32}:1700000000", Owner, phases.Prepend(token).ToList()), "TokenImageURL", new string('u', phasesLeft == 0 ? 6_379 : 6_370), 6));
            var entry = SmartContractMain.ReadStored(SmartContractStateTrei.GetSmartContractState(uid));
            Assert.Equal(new[] { false, true }, Assert.IsType<List<EvolvingFeature>>(entry.Features![1].FeatureFeatures).Select(p => p.IsDynamic));
            ContractListEntry.Fit(entry);
            Assert.Equal(phasesLeft, entry.Features!.Select(f => f.FeatureFeatures).OfType<List<EvolvingFeature>>().Sum(left => left.Count));

            var (answer, _) = await Measured(path);

            Assert.Equal(1, (int)answer["Count"]!);
            AssertIsAsItReads(Assert.Single(answer["Results"]!), ordinary);
        }

        /// <summary>
        /// Every text a contract as read can hold is one the entry counts: each settable text, list and dictionary of texts of the
        /// contract, its asset and each kind of feature is made too long in turn, found by its type, so a new one that is not cut fails here.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryTextAContractCanHold_IsCountedAndCut()
        {
            var kinds = new (FeatureName Name, Func<object> New)[]
            {
                (FeatureName.Evolving, () => new List<EvolvingFeature> { new() { SmartContractAsset = new(), Properties = new() } }),
                (FeatureName.MultiAsset, () => new List<MultiAssetFeature> { new() }),
                (FeatureName.Royalty, () => new RoyaltyFeature()),
                (FeatureName.Token, () => new TokenFeature()),
                (FeatureName.Tokenization, () => new TokenizationFeature()),
                (FeatureName.TokenizationV2, () => new TokenizationV2Feature { ValidatorAddressesSnapshot = new() }),
            };
            SmartContractMain New() => new() { SmartContractAsset = new(), Properties = new(), Features = kinds.Select(k => new SmartContractFeatures { FeatureName = k.Name, FeatureFeatures = k.New() }).ToList() };
            // The setters of every text below a contract, in an order that is the same for each new one.
            static IEnumerable<(string Name, Action Fill)> Texts(object holder)
            {
                foreach (var p in holder.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0 && p.CanWrite))
                {
                    var name = $"{holder.GetType().Name}.{p.Name}";
                    if (name == "SmartContractMain.SmartContractUID") continue; // the chain's, set by the list
                    if (p.PropertyType == typeof(string)) yield return (name, () => p.SetValue(holder, new string('t', 1_000_000)));
                    else if (p.PropertyType == typeof(List<string>)) yield return (name, () => p.SetValue(holder, Enumerable.Repeat("holder", 200_000).ToList()));
                    else if (p.PropertyType == typeof(Dictionary<string, string>)) yield return (name, () => p.SetValue(holder, Enumerable.Range(0, 100_000).ToDictionary(i => $"{i}", _ => "value")));
                    else if (p.GetValue(holder) is System.Collections.IList list) { foreach (var item in list.Cast<object>()) foreach (var text in Texts(item)) yield return text; }
                    else if (p.GetValue(holder) is { } inner && inner.GetType().Namespace!.StartsWith("VerifiedXCore", StringComparison.Ordinal) && inner.GetType().IsClass) foreach (var text in Texts(inner)) yield return text;
                }
            }
            var names = Texts(New()).Select(t => t.Name).ToList();
            Assert.True(names.Count >= 39, string.Join(", ", names)); // each kind's were found

            for (var i = 0; i < names.Count; i++)
            {
                var contract = New();
                Texts(contract).ElementAt(i).Fill();
                Assert.True(JsonConvert.SerializeObject(contract).Length > ContractListEntry.MaxBytes, names[i]);

                ContractListEntry.Fit(contract);

                Assert.True(contract.TextsOnChain, $"{names[i]} is not counted");
                Assert.True(JsonConvert.SerializeObject(contract).Length <= ContractListEntry.MaxBytes + 8 * 1024, $"{names[i]} is not cut");
            }
        }

        /// <summary>A contract that matches a search by its name and by its description, or by several of its words, is listed and counted once.</summary>
        [Theory]
        [InlineData("GetAllSmartContracts/1/contract", 1)]
        [InlineData("GetAllSmartContracts/2/false/false/contract", 2)]
        [InlineData("GetMintedSmartContracts/1/contract", 1)]
        [InlineData("GetAllSmartContracts/2/described%20contract", 2)]        // no text holds both words as they stand: each matches by itself
        [InlineData("GetAllSmartContracts/1/false/false/described%20contract", 1)]
        [InlineData("GetMintedSmartContracts/2/described%20contract", 2)]
        public async Task ASearch_ListsAContractThatMatchesTwiceOnce(string path, int page)
        {
            var held = Enumerable.Range(1, 11).Select(i => Hold(i, false, false, null)).ToList();
            var copies = SmartContractMain.SmartContractData.GetSCs();
            foreach (var copy in copies.FindAll().ToList())
            {
                copy.Description = "A contract, described";
                Assert.True(copies.Update(copy));
            }

            var answer = await List("/scapi/SCV1/" + path);

            Assert.Equal(held.Count, (int)answer["Count"]!);
            var listed = answer["Results"]!.Select(r => (string)r["SmartContractUID"]!).ToList();
            Assert.Equal(page == 1 ? 9 : 2, listed.Count);
            Assert.Equal(listed.Count, listed.Distinct().Count());
        }

        /// <summary>A page that a list does not have is an empty list, as the one right after its end is, and not a text that a reader of a list fails on.</summary>
        [Theory]
        [InlineData("GetAllSmartContracts/{0}")]
        [InlineData("GetAllSmartContracts/{0}/contract")]
        [InlineData("GetAllSmartContracts/{0}/false/false")]
        [InlineData("GetMintedSmartContracts/{0}")]
        public async Task APageThatAListDoesNotHave_IsAnEmptyList(string path)
        {
            foreach (var i in Enumerable.Range(1, 9)) Hold(i, false, false, null);
            Assert.Equal(9, Assert.IsType<JArray>((await List("/scapi/SCV1/" + string.Format(path, 1)))["Results"]).Count);
            foreach (var page in new[] { 2, 3, 1000, 0, -1, int.MaxValue, int.MinValue, int.MaxValue / 9 + 2 })
            {
                var answer = await List("/scapi/SCV1/" + string.Format(path, page));
                Assert.True(answer["Results"] is JArray { Count: 0 }, $"page {page}: {answer}");
                Assert.Equal(0, (int)answer["Count"]!);
            }
        }

        /// <summary>Counts the runs of contract code while <paramref name="ask"/> runs, and tells the first of them.</summary>
        private static async Task<int> RunsOfCode(Func<Task> ask, Action? atTheFirst = null)
        {
            var runs = 0;
            SmartContractMain.DecompileForTests = _ => { if (System.Threading.Interlocked.Increment(ref runs) == 1) atTheFirst?.Invoke(); };
            try { await ask(); }
            finally { SmartContractMain.DecompileForTests = null; }
            return runs;
        }

        /// <summary>
        /// The apply of its owner's Update() of contract <paramref name="number"/> in the next block, which is then applied in full, or in the block
        /// <paramref name="height"/>, which is not yet.
        /// </summary>
        private static void OwnerWrites(int number, string code, long? height = null)
        {
            var at = height ?? StateData.StateAppliedThrough + 1;
            var tx = new Transaction { Hash = $"u{number}", Height = at, FromAddress = "xBuyer", ToAddress = "xBuyer", TransactionType = TransactionType.NFT_TX,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Update()", ContractUID = $"{number:x32}:1700000000", Data = code } }) };
            StateWriteContext.SetHeight(at);
            try { typeof(StateData).GetMethod("UpdateSmartContract", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, new object[] { tx, at }); }
            finally { StateWriteContext.Clear(); }
            if (height == null) StateData.NoteStateAppliedThrough(at);
        }

        private static string Code(int number, bool dynamic) => VbtcTestContracts.BuildContractData($"{number:x32}:1700000000", Owner, Phases(dynamic), name: $"Contract {number}");

        /// <summary>Code whose phases have a height to evolve at until <paramref name="date"/> and none after it, or the other way round.</summary>
        private static string GoesByDate(int number, DateTime date, bool untilTheDate) =>
            NEW29_ContractCodeTests.Body(NEW29_ContractCodeTests.Source(Code(number, false)).Replace("var evolveAtBlock = \"\"", "var evolveAtBlock = AtBlock()")
                + $"\nfunction AtBlock() : string\n{{\n   if(dateProc(\"{date.Ticks}\") == {(untilTheDate ? "false" : "true")})\n   {{\n      return \"20\"\n   }}\n   return \"\"\n}}\n");

        /// <summary>A page of the minted list: the runs of code it took, its count and the numbers of the contracts it shows.</summary>
        private static async Task<(int Runs, int Count, int[] Shown)> MintedPage(int page)
        {
            JObject? answer = null;
            var runs = await RunsOfCode(async () => answer = await List($"/scapi/SCV1/GetMintedSmartContracts/{page}"));
            return (runs, (int)answer!["Count"]!, answer["Results"]!.Select(r => Convert.ToInt32(((string)r["SmartContractUID"]!)[..32], 16)).ToArray());
        }

        private static int[] Down(int from, int to) => Enumerable.Range(to, from - to + 1).Reverse().ToArray();

        /// <summary>
        /// A wallet that holds 400 contracts of 300,000 characters of code each: when the page's first contract is read, the list holds none
        /// of the others, which take 240 MB. The page and the count are those of all of them.
        /// </summary>
        [Theory]
        [InlineData("GetAllSmartContracts/1")]
        [InlineData("GetAllSmartContracts/1/false/false")]
        public async Task APageOfAWalletWithManyLargeContracts_HoldsOnlyWhatItShows(string path)
        {
            var large = Enumerable.Range(1_000, 400).Select(i => $"{i:x32}:1700000000").ToList();
            SmartContractStateTrei.GetSCST().InsertBulk(large.Select(uid => new SmartContractStateTrei { SmartContractUID = uid, ContractData = new string('c', 300_000), MinterAddress = Owner, OwnerAddress = Owner }));
            SmartContractMain.SmartContractData.GetSCs().InsertBulk(large.Select(uid => new SmartContractMain { SmartContractUID = uid, Name = "large", Description = "", IsPublished = true }));
            var page = Enumerable.Range(1, 9).Select(i => Hold(i, false, null, null)).ToList();

            JObject? answer = null;
            long before = GC.GetTotalMemory(true), held = 0;
            var runs = await RunsOfCode(async () => answer = await List("/scapi/SCV1/" + path), () => held = GC.GetTotalMemory(true) - before);

            Assert.Equal(9, runs);
            Assert.True(held < 120_000_000, $"{held}"); // some 50 MB of it is the server this test starts
            Assert.Equal(409, (int)answer!["Count"]!);
            Assert.Equal(Enumerable.Reverse(page), answer["Results"]!.Select(r => (string)r["SmartContractUID"]!));
        }

        /// <summary>
        /// A wallet that minted 180 contracts, a third of which evolve by themselves: each page of its minted list runs the code of the nine it
        /// shows, and the pages together give the others once each, newest first, under the same count. The first request after they were minted
        /// asks the code of each, once.
        /// </summary>
        [Theory]
        [InlineData("")]
        [InlineData("/contract")]
        public async Task TheMintedList_RunsTheCodeOfItsPageOnly(string search)
        {
            var uids = Enumerable.Range(1, 180).Select(i => Hold(i, false, i % 3 == 0, null)).ToList();
            var expected = uids.Where((_, i) => (i + 1) % 3 != 0).Reverse().ToList();
            var listed = new List<string>();

            foreach (var (page, first) in new[] { (1, true), (1, false), (2, false), (14, false) })
            {
                JObject? answer = null;
                var runs = await RunsOfCode(async () => answer = await List($"/scapi/SCV1/GetMintedSmartContracts/{page}{search}"));

                var results = answer!["Results"]!.Select(r => (string)r["SmartContractUID"]!).ToList();
                Assert.Equal(expected.Skip((page - 1) * 9).Take(9), results);
                Assert.Equal(120, (int)answer["Count"]!);
                Assert.Equal(results.Count + (first ? 180 : 0), runs);
            }
            var past = await List($"/scapi/SCV1/GetMintedSmartContracts/15{search}");
            Assert.Equal(0, (int)past["Count"]!);
            Assert.Empty(past["Results"]!);
        }

        /// <summary>
        /// Whether a contract evolves by itself is told by its code: by a date or a height a phase has, whatever the one who minted it wrote as
        /// IsDynamic, which the wallet's copy has. The list has just those whose code, as it is read, says they do not, and asks each once.
        /// </summary>
        [Fact]
        public async Task TheMintedList_HasWhatTheCodeSaysDoesNotEvolveByItself()
        {
            var second = new (bool IsDynamic, DateTime? Date, long? Height)[]
            {
                (false, null, null), (true, null, null), (true, new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), null), (false, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), null),
                (true, null, 10), (false, null, 10), (false, null, 0),
            };
            var expected = new List<string>();
            foreach (var (phase, i) in second.Select((phase, i) => (phase, i + 1)))
            {
                var uid = $"{i:x32}:1700000000";
                List<EvolvingFeature> Minted() => new[] { 1, 2 }.Select(state => new EvolvingFeature
                {
                    EvolutionState = state, Name = $"Phase {state}", Description = "a phase", IsDynamic = phase.IsDynamic, IsCurrentState = state == 1,
                    EvolveDate = state == 2 ? phase.Date : null, EvolveBlockHeight = state == 2 ? phase.Height : null,
                }).ToList();
                Hold(i, false, false, _ => VbtcTestContracts.BuildContractData(uid, Owner, new() { new() { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(Minted()) } }));
                var copies = SmartContractMain.SmartContractData.GetSCs();
                var copy = copies.FindOne(x => x.SmartContractUID == uid);
                copy.Features = new() { new() { FeatureName = FeatureName.Evolving, FeatureFeatures = Minted() } }; // as the wallet that minted it keeps it
                Assert.True(copies.Update(copy));
                var code = SmartContractMain.ReadStored(SmartContractStateTrei.GetSmartContractState(uid));
                if (!((List<EvolvingFeature>)code.Features![0].FeatureFeatures).Any(p => p.IsDynamic)) expected.Insert(0, uid);
            }
            Assert.Equal(2, expected.Count);

            foreach (var asked in new[] { second.Length, 0 })
            {
                JObject? answer = null;
                var runs = await RunsOfCode(async () => answer = await List("/scapi/SCV1/GetMintedSmartContracts/1"));

                Assert.Equal(expected, answer!["Results"]!.Select(r => (string)r["SmartContractUID"]!));
                Assert.Equal(expected.Count, (int)answer["Count"]!);
                Assert.Equal(expected.Count + asked, runs);
            }
        }

        /// <summary>
        /// Contracts the wallet minted and sold, some of which their owner writes other code over: the pages and the count are by the code in
        /// state, that code is run once for each change of a contract, and after that a page runs the code of what it shows. Their copies are
        /// restored, and the code of each is asked once.
        /// </summary>
        [Fact]
        public async Task TheMintedList_GoesByCodeWrittenOverWhatWasMinted_AskedOnceForEachChange()
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = Owner });
            for (var i = 1; i <= 20; i++)
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = $"{i:x32}:1700000000", ContractData = Code(i, false), MinterAddress = Owner, OwnerAddress = "xBuyer", MinterManaged = true, Nonce = 1 });
            await AccountData.RestoreSmartContractsForAddress(Owner);

            Assert.Equal((20 + 9, 20, Down(20, 12)), await MintedPage(1), PageEquality);
            Assert.Equal((9, 20, Down(20, 12)), await MintedPage(1), PageEquality);
            for (var i = 12; i <= 20; i++) OwnerWrites(i, Code(i, true));
            Assert.Equal((9 + 9, 11, Down(11, 3)), await MintedPage(1), PageEquality); // the nine that changed, and the page
            Assert.Equal((9, 11, Down(11, 3)), await MintedPage(1), PageEquality);
            Assert.Equal((2, 11, Down(2, 1)), await MintedPage(2), PageEquality);
            Assert.Equal((0, 0, Array.Empty<int>()), await MintedPage(3), PageEquality);
            OwnerWrites(15, Code(15, false));
            OwnerWrites(16, "not code");
            Assert.Equal((2 + 9, 13, new[] { 16, 15 }.Concat(Down(11, 5)).ToArray()), await MintedPage(1), PageEquality);
            Assert.Equal((9, 13, new[] { 16, 15 }.Concat(Down(11, 5)).ToArray()), await MintedPage(1), PageEquality);
        }

        /// <summary>
        /// The one who minted a contract and still owns it writes other code over it: the list goes by that at the next request, in both
        /// directions, under the same count on every page. Twelve were minted, of which the newest evolves by itself.
        /// </summary>
        [Fact]
        public async Task TheMintedList_GoesByCodeTheMinterWritesOverItsOwnContract()
        {
            for (var i = 1; i <= 12; i++) Hold(i, false, i == 12, null);
            Assert.Equal((9 + 12, 11, Down(11, 3)), await MintedPage(1), PageEquality);
            Assert.Equal((2, 11, Down(2, 1)), await MintedPage(2), PageEquality);

            OwnerWrites(12, Code(12, false));
            Assert.Equal((1 + 3, 12, Down(3, 1)), await MintedPage(2), PageEquality);
            Assert.Equal((9, 12, Down(12, 4)), await MintedPage(1), PageEquality);

            OwnerWrites(11, Code(11, true));
            Assert.Equal((1 + 2, 11, Down(2, 1)), await MintedPage(2), PageEquality);
            Assert.Equal((9, 11, Down(12, 3).Where(i => i != 11).ToArray()), await MintedPage(1), PageEquality);
        }

        /// <summary>
        /// What is noted of a contract holds while the block of its last change stands. A block that is taken back can be followed by another
        /// that changes the contract at the same height: the list goes by that one's code, in both directions.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheMintedList_ForgetsWhatABlockTakenBackHadChanged(bool firstDynamic)
        {
            for (var i = 1; i <= 3; i++) Hold(i, false, false, null);
            var before = StateData.StateAppliedThrough;
            OwnerWrites(3, Code(3, firstDynamic));
            int[] With3(bool dynamic) => dynamic ? Down(2, 1) : Down(3, 1);
            Assert.Equal(With3(firstDynamic), (await MintedPage(1)).Shown);

            StateData.NoteStateAppliedThrough(before); // as a rollback does before it takes the state back
            Assert.Equal(With3(firstDynamic), (await MintedPage(1)).Shown); // asked in between: the row is still that of the block taken back
            OwnerWrites(3, Code(3, !firstDynamic));
            Assert.Equal(before + 1, SmartContractStateTrei.GetSmartContractHolding($"{3:x32}:1700000000")!.LastModifiedHeight);

            var shown = With3(!firstDynamic);
            Assert.Equal((1 + shown.Length, shown.Length, shown), await MintedPage(1), PageEquality);
            Assert.Equal((shown.Length, shown.Length, shown), await MintedPage(1), PageEquality);
        }

        /// <summary>
        /// The wallet brings its copy of a contract in line with the state, and while it reads the contract's code the block of the contract's last
        /// change is taken back: what was noted for that block does not come back with the copy as it is written. Another block then changes the
        /// contract at the same height, and the list goes by that one's code. The copy marked as published keeps no note either.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheMintedList_DoesNotGetBackWhatABlockTakenBackHadChanged_WithACopyWrittenMeanwhile(bool firstDynamic)
        {
            for (var i = 1; i <= 3; i++) Hold(i, false, false, null);
            var uid = $"{3:x32}:1700000000";
            var before = StateData.StateAppliedThrough;
            OwnerWrites(3, Code(3, firstDynamic));
            int[] With3(bool dynamic) => dynamic ? Down(2, 1) : Down(3, 1);
            Assert.Equal(With3(firstDynamic), (await MintedPage(1)).Shown);
            Assert.Equal(before + 1, Copy(uid).PhasesAskedAt);

            Assert.True(await RunsOfCode(() => WalletContractCopyTests.BringInLine(Owner, uid), atTheFirst: () => StateData.NoteStateAppliedThrough(before)) > 0);
            OwnerWrites(3, Code(3, !firstDynamic));
            Assert.Equal(before + 1, SmartContractStateTrei.GetSmartContractHolding(uid)!.LastModifiedHeight);
            Assert.Equal(With3(!firstDynamic), (await MintedPage(1)).Shown);

            Assert.Equal(before + 1, Copy(uid).PhasesAskedAt);
            SmartContractMain.SmartContractData.SetSmartContractIsPublished(uid);
            Assert.Equal((true, null), (Copy(uid).IsPublished, Copy(uid).PhasesAskedAt));
        }

        /// <summary>
        /// A state that misses writes is marked for repair with no work on the wallet's copies before the mark, which a stop must find: their notes
        /// go with the wipe that every rebuild and restore begins with, also of a state marked at a start before the tip was loaded.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhatIsNotedOfTheState_GoesWithTheWipeOfARepair_NotAsTheStateIsMarkedForIt(bool tipLoaded)
        {
            var uid = Hold(1, false, false, null);
            await MintedPage(1);
            (long?, long?) Noted() => SmartContractMain.SmartContractData.GetSCs().FindOne(x => x.SmartContractUID == uid) is var copy ? (copy.PhasesAskedAt, copy.VaultAskedAt) : default;
            var state = SmartContractStateTrei.GetSmartContractHolding(uid)!;
            SmartContractMain.SmartContractData.NoteVault(SmartContractMain.SmartContractData.GetSmartContract(uid)!.Id, state, false);
            var both = ((long?)state.LastModifiedHeight, (long?)state.LastModifiedHeight);
            Assert.Equal(both, Noted());
            var tip = Globals.LastBlock;
            try
            {
                Globals.LastBlock = new Block { Height = tipLoaded ? state.LastModifiedHeight : -1 };
                StateTreiStatusService.SetIncompleteApply("A write of a settlement was lost.");
                Assert.True(StateTreiStatusService.NeedsRepair());
                Assert.True(StateData.StateAppliedThrough < state.LastModifiedHeight);
                Assert.Equal(both, Noted());

                Utilities.BlockRollbackUtility.WipeChainDerivedState();
                Assert.Equal((null, null), Noted());
            }
            finally
            {
                StateTreiStatusService.SetSynced(state.LastModifiedHeight);
                Globals.LastBlock = tip;
            }
        }

        /// <summary>
        /// A change stamped with a block that is not applied yet (the settlement of a reserve's transfer) is not noted: that block can change the
        /// contract again under the same height.
        /// </summary>
        [Fact]
        public async Task TheMintedList_NotesNoChangeOfABlockThatIsNotAppliedYet()
        {
            for (var i = 1; i <= 3; i++) Hold(i, false, false, null);
            var next = StateData.StateAppliedThrough + 1;
            OwnerWrites(3, Code(3, true), next);
            Assert.Equal((3 + 2, 2, Down(2, 1)), await MintedPage(1), PageEquality);
            Assert.Equal((1 + 2, 2, Down(2, 1)), await MintedPage(1), PageEquality);

            OwnerWrites(3, Code(3, false));
            Assert.Equal((1 + 3, 3, Down(3, 1)), await MintedPage(1), PageEquality);
            Assert.Equal((3, 3, Down(3, 1)), await MintedPage(1), PageEquality);
        }

        /// <summary>
        /// A block with two Update() calls of a contract is being applied while a list asks the code: what the first of them wrote is not noted for
        /// the block, also where the second one and the rest of the block are done before the answer is there.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheMintedList_NotesNoCodeReadBetweenTwoChangesOfOneBlock(bool firstDynamic)
        {
            for (var i = 1; i <= 2; i++) Hold(i, false, false, null);
            await MintedPage(1); // asked, both
            var block = StateData.StateAppliedThrough + 1;
            OwnerWrites(2, Code(2, firstDynamic), block);
            await RunsOfCode(() => List("/scapi/SCV1/GetMintedSmartContracts/1"), atTheFirst: () =>
            {
                OwnerWrites(2, Code(2, !firstDynamic), block);
                StateData.NoteStateAppliedThrough(block);
            });

            var shown = firstDynamic ? Down(2, 1) : Down(1, 1);
            Assert.Equal((1 + shown.Length, shown.Length, shown), await MintedPage(1), PageEquality);
            Assert.Equal((shown.Length, shown.Length, shown), await MintedPage(1), PageEquality);
        }

        /// <summary>
        /// A later block writes other code between a list's look at the contract and its read of the code: that code is not noted for the change
        /// before it, which is the contract's last one again once the block is taken back.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheMintedList_NotesNoCodeOfALaterBlockForTheChangeBefore(bool laterDynamic)
        {
            for (var i = 1; i <= 2; i++) Hold(i, false, false, null);
            await MintedPage(1); // asked, both
            OwnerWrites(2, Code(2, !laterDynamic));
            var before = StateData.StateAppliedThrough;
            var written = false;
            SmartContractStateTrei.HeaderReadForTests = uid =>
            {
                if (written || uid != $"{2:x32}:1700000000") return;
                written = true; // the list knows the change before, and reads the code next
                OwnerWrites(2, Code(2, laterDynamic));
            };
            try { await List("/scapi/SCV1/GetMintedSmartContracts/1"); }
            finally { SmartContractStateTrei.HeaderReadForTests = null; }
            Assert.True(written);

            StateData.NoteStateAppliedThrough(before); // the later block is taken back
            OwnerWrites(2, Code(2, !laterDynamic), before);
            var shown = laterDynamic ? Down(2, 1) : Down(1, 1);
            Assert.Equal((1 + shown.Length, shown.Length, shown), await MintedPage(1), PageEquality);
            Assert.Equal((shown.Length, shown.Length, shown), await MintedPage(1), PageEquality);
        }

        /// <summary>
        /// Code can give a phase a height to evolve at until a date, and none after it, or the other way round, with no change of the contract. What
        /// such code said is asked again after a while, and the list and its count then go by what it says now. Code that says the same at any time
        /// is not asked again.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheMintedList_AsksAgainAfterAWhile_WhereTheCodeGoesByTheDate(bool untilTheDate)
        {
            const int all = 11; // the one that goes by the date is on the second page, if any
            int[] SecondPage(bool withIt) => withIt ? Down(2, 1) : Down(2, 2);
            void AnHourPasses()
            {
                long? then = Utilities.TimeUtil.GetTime() - SmartContractMain.SmartContractData.PhasesHoldSeconds, forGood = SmartContractMain.SmartContractData.UntilItChanges;
                SmartContractMain.SmartContractData.GetSCs().UpdateMany(x => new SmartContractMain { PhasesAskedTime = then }, x => x.PhasesAskedTime != forGood);
            }

            for (var i = 1; i <= all; i++) Hold(i, false, false, null);
            await MintedPage(1); // asked, all
            DateTime date;
            for (var lead = 3; ; lead *= 3) // the date is ahead as the code is asked, also on a busy machine
            {
                OwnerWrites(1, GoesByDate(1, date = DateTime.UtcNow.AddSeconds(lead), untilTheDate));
                Assert.Equal((1 + 9, untilTheDate ? all - 1 : all, Down(all, 3)), await MintedPage(1), PageEquality);
                if (DateTime.UtcNow < date) break;
            }
            while (DateTime.UtcNow <= date) await Task.Delay(50);
            Assert.Equal((9, untilTheDate ? all - 1 : all, Down(all, 3)), await MintedPage(1), PageEquality); // not asked at each request

            AnHourPasses();
            var count = untilTheDate ? all : all - 1;
            Assert.Equal((1 + 9, count, Down(all, 3)), await MintedPage(1), PageEquality);
            Assert.Equal((9, count, Down(all, 3)), await MintedPage(1), PageEquality);
            Assert.Equal((untilTheDate ? 2 : 1, count, SecondPage(untilTheDate)), await MintedPage(2), PageEquality);

            OwnerWrites(1, Code(1, false)); // other code, that does not go by the date
            Assert.Equal((1 + 9, all, Down(all, 3)), await MintedPage(1), PageEquality);
            AnHourPasses();
            Assert.Equal((9, all, Down(all, 3)), await MintedPage(1), PageEquality);
        }

        /// <summary>
        /// The code of a page's nine contracts says from a date on that they evolve by themselves, while the list goes by what it said before: they
        /// leave the list as the page is read, the page shows the ones after them, and the count is that of what is left.
        /// </summary>
        [Fact]
        public async Task TheMintedList_FillsItsPage_WhereItsContractsLeaveTheListAsTheyAreRead()
        {
            for (var i = 1; i <= 14; i++) Hold(i, false, false, null);
            await MintedPage(1); // asked, all
            DateTime date;
            for (var lead = 3; ; lead *= 3) // the date is ahead as the code is asked, also on a busy machine
            {
                date = DateTime.UtcNow.AddSeconds(lead);
                for (var i = 6; i <= 14; i++) OwnerWrites(i, GoesByDate(i, date, untilTheDate: false));
                Assert.Equal((9 + 9, 14, Down(14, 6)), await MintedPage(1), PageEquality);
                if (DateTime.UtcNow < date) break;
            }
            while (DateTime.UtcNow <= date) await Task.Delay(50);

            Assert.Equal((9 + 5, 5, Down(5, 1)), await MintedPage(1), PageEquality);
            Assert.Equal((5, 5, Down(5, 1)), await MintedPage(1), PageEquality);
            Assert.Equal((0, 0, Array.Empty<int>()), await MintedPage(2), PageEquality);
            Assert.Equal((0, 0, Array.Empty<int>()), await MintedPage(0), PageEquality);
        }

        /// <summary>A contract from before changes were stamped with their height has none in its row: it is listed, asked once.</summary>
        [Fact]
        public async Task TheMintedList_HasAContractWhoseRowNamesNoHeight()
        {
            for (var i = 1; i <= 2; i++) Hold(i, false, false, null);
            var rows = DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI);
            foreach (var row in rows.FindAll().ToList())
            {
                Assert.True(row.Remove("LastModifiedHeight"));
                rows.Update(row);
            }
            Assert.Equal((2 + 2, 2, Down(2, 1)), await MintedPage(1), PageEquality);
            Assert.Equal((2, 2, Down(2, 1)), await MintedPage(1), PageEquality);
        }

        /// <summary>
        /// A read this node fails for a lack of memory says nothing of the contract, and is asked again at the next request; code that does not run
        /// says so to every node, and is noted.
        /// </summary>
        [Fact]
        public async Task TheMintedList_AsksAgainWhereThisNodeFailedToRead_NotWhereTheCodeDoesNotRun()
        {
            for (var i = 1; i <= 11; i++) Hold(i, false, i == 1, i == 2 ? _ => NEW29_ContractCodeTests.Body("let broken = = (") : null);
            var evolves = SmartContractStateTrei.GetSmartContractState($"{1:x32}:1700000000")!.ContractData;
            JObject? answer = null;
            SmartContractMain.DecompileForTests = code => { if (code == evolves) throw new OutOfMemoryException(); };
            try { answer = await List("/scapi/SCV1/GetMintedSmartContracts/1"); }
            finally { SmartContractMain.DecompileForTests = null; }
            Assert.Equal(11, (int)answer["Count"]!); // listed, as one that cannot be read

            Assert.Equal((1 + 9, 10, Down(11, 3)), await MintedPage(1), PageEquality);
            Assert.Equal((9, 10, Down(11, 3)), await MintedPage(1), PageEquality);
            Assert.Equal((1, 10, new[] { 2 }), await MintedPage(2), PageEquality);
        }

        private static readonly IEqualityComparer<(int Runs, int Count, int[] Shown)> PageEquality = new PagesEqual();
        private sealed class PagesEqual : IEqualityComparer<(int Runs, int Count, int[] Shown)>
        {
            public bool Equals((int Runs, int Count, int[] Shown) a, (int Runs, int Count, int[] Shown) b) => (a.Runs, a.Count) == (b.Runs, b.Count) && a.Shown.SequenceEqual(b.Shown);
            public int GetHashCode((int Runs, int Count, int[] Shown) page) => page.Count;
        }

        /// <summary>
        /// Contracts sent to a wallet whose copies keep no texts: the first list asks the code of each whether it is a vault, and from then on a list
        /// runs the code of the nine it shows. A vault among them stays out, also where its copy lacks the vault's feature, as that of a received
        /// transfer does. The answer holds for that change of the contract, and is written in place: what else the copy got meanwhile stays. A read
        /// this node fails for a lack of memory is no answer.
        /// </summary>
        [Fact]
        public async Task CopiesThatKeepNoTexts_SayWhetherTheyAreVaults_WithoutTheirCode()
        {
            var (budget, rule) = (SmartContractMain.SmartContractData.ReceivedCopiesBudgetBytes, Globals.PathAuditRulesHeight);
            string Vault(string kind, int number, bool withFeatures) =>
                Sent(number, NEW29_ContractCodeTests.Body(NEW29_ContractCodeTests.Source(CodeOf(kind)).Replace($"{2:x32}:1700000000", $"{number:x32}:1700000000")), withFeatures);
            JObject? answer = null;
            async Task Ask() => answer = await List("/scapi/SCV1/GetAllSmartContracts/1/false/false");
            SmartContractMain.SmartContractData.ReceivedCopiesBudgetBytes = 1; // every copy of a contract sent here keeps no texts
            Globals.PathAuditRulesHeight = 0;
            try
            {
                var plain = Enumerable.Range(1, 30).Select(i => Sent(i, VbtcTestContracts.BuildContractData($"{i:x32}:1700000000", "xSender", null))).ToList();
                var vaults = new[] { Vault("V1", 101, true), Vault("vault", 102, true), Vault("vault", 103, false) };
                void AssertThePlainOnes()
                {
                    Assert.Equal(30, (int)answer!["Count"]!);
                    Assert.Equal(Enumerable.Reverse(plain).Take(9), answer["Results"]!.Select(r => (string)r["SmartContractUID"]!));
                }

                await Ask();
                AssertThePlainOnes();
                Assert.All(plain, uid => Assert.False(Copy(uid).OfAVault));
                Assert.All(vaults, uid => Assert.True(Copy(uid).OfAVault));

                Assert.Equal(9, await RunsOfCode(Ask));
                AssertThePlainOnes();

                var noted = Copy(vaults[0]);
                noted.IsPublished = !noted.IsPublished;
                Assert.True(SmartContractMain.SmartContractData.GetSCs().Update(noted));
                SmartContractMain.SmartContractData.NoteVault(noted.Id, SmartContractStateTrei.GetSmartContractHolding(vaults[0])!, false);
                Assert.Equal((noted.IsPublished, false, noted.Name), (Copy(vaults[0]).IsPublished, Copy(vaults[0]).OfAVault, Copy(vaults[0]).Name));

                // Its code changes from a V1 vault's to an ordinary contract's and back, and the second time this node has no memory for the V1 check.
                var v1 = SmartContractStateTrei.GetSmartContractState(vaults[0])!.ContractData;
                OwnerWrites(101, VbtcTestContracts.BuildContractData(vaults[0], "xSender", null));
                await Ask();
                Assert.Equal((31, vaults[0]), ((int)answer!["Count"]!, (string)answer["Results"]![0]!["SmartContractUID"]!));
                OwnerWrites(101, v1);
                var reads = 0;
                SmartContractMain.DecompileForTests = code => { if (code == v1 && ++reads == 2) throw new OutOfMemoryException(); };
                try { await Ask(); }
                finally { SmartContractMain.DecompileForTests = null; }
                Assert.True(reads >= 2, $"{reads}");
                Assert.Equal(31, (int)answer!["Count"]!);
                await Ask();
                AssertThePlainOnes();
            }
            finally { (SmartContractMain.SmartContractData.ReceivedCopiesBudgetBytes, Globals.PathAuditRulesHeight) = (budget, rule); }
        }

        /// <summary>
        /// Contracts sent to a wallet, whose copies keep no texts and whose code does not run, at any height or from one on: a list asks each whether
        /// it is a vault once, and then runs the code of the nine it shows, for an hour. Then it asks again.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CopiesThatKeepNoTexts_WhoseCodeFails_AreAskedOnceInAWhile(bool fromAHeightOn)
        {
            using var _ = new NoTextsKept();
            string Runs(int number) => VbtcTestContracts.BuildContractData($"{number:x32}:1700000000", "xSender", null);
            string Fails(int number) => NEW29_ContractCodeTests.Body(fromAHeightOn
                ? HandedTheHeight(number, false, "if(evoBlock > 499)\n{\nvar fails = 1 / (evoBlock - evoBlock)\n}\n")
                : "var zero = 0\nvar fails = 1 / zero\n" + NEW29_ContractCodeTests.Source(Runs(number)));
            var uids = Enumerable.Range(1, 30).Select(i => Sent(i, Fails(i), copyOf: Runs(i))).ToList();
            Assert.Null(LedgerIntegrityRules.NotTimelessBecause(Fails(1)));
            async Task<int> RunsToList()
            {
                JObject? answer = null;
                var runs = await RunsOfCode(async () => answer = await List("/scapi/SCV1/GetAllSmartContracts/1/false/false"));
                Assert.Equal(30, (int)answer!["Count"]!);
                Assert.Equal(Enumerable.Reverse(uids).Take(9), answer["Results"]!.Select(r => (string)r["SmartContractUID"]!));
                Assert.All(answer["Results"]!, r => Assert.Equal("Unreadable contract", (string)r["Name"]!));
                return runs;
            }

            Assert.True(await RunsToList() >= 30 + 9);
            Assert.Equal(9, await RunsToList());
            Globals.LastBlock = new Block { Height = 501 };
            Assert.Equal(9, await RunsToList());
            AnHourPassesForTheVaultNotes();
            Assert.True(await RunsToList() >= 30 + 9);
            Assert.Equal(9, await RunsToList());
        }

        /// <summary>
        /// An earlier build noted for good that a V1 vault is none, and that an ordinary contract evolves by itself, and said nowhere how long that
        /// holds. Such a note does not hold: the code is asked once more, and both lists are right again.
        /// </summary>
        [Fact]
        public async Task WhatAnEarlierBuildNotedForGood_IsAskedOnceMore()
        {
            using var _ = new NoTextsKept();
            void NotedBefore(string uid, string notedAt, string time, string answer, bool says)
            {
                var copies = DbContext.DB_Assets.GetCollection(DbContext.RSRV_ASSETS);
                var copy = copies.FindAll().Single(c => c["SmartContractUID"] == uid);
                (copy[notedAt], copy[answer]) = (SmartContractStateTrei.GetSmartContractHolding(uid)!.LastModifiedHeight, says);
                copy.Remove(time);
                Assert.True(copies.Update(copy));
            }

            var vault = Sent(2, CodeOf("V1"));
            NotedBefore(vault, "VaultAskedAt", "VaultAskedTime", "OfAVault", false);
            async Task<int> Listed() => (int)(await List("/scapi/SCV1/GetAllSmartContracts/1/false/false"))["Count"]!;
            Assert.Equal(0, await Listed());
            Assert.True(Copy(vault).OfAVault);
            Assert.Equal(0, await RunsOfCode(Listed));

            for (var i = 11; i <= 13; i++) Hold(i, false, false, null);
            for (var i = 11; i <= 13; i++) NotedBefore($"{i:x32}:1700000000", "PhasesAskedAt", "PhasesAskedTime", "EvolvesByItself", i == 12);
            Assert.Equal((3 + 3, 3, Down(13, 11)), await MintedPage(1), PageEquality);
            Assert.Equal((3, 3, Down(13, 11)), await MintedPage(1), PageEquality);
        }

        /// <summary>
        /// The code of a V1 vault takes more to read than one read may while it is handed one height, and less at the next: that it is no vault's is
        /// not kept for good, and the vault leaves the NFT list again.
        /// </summary>
        [Fact]
        public async Task AV1VaultWhoseCodeALimitStoppedAtOneHeight_LeavesTheNftListAgain()
        {
            using var _ = new NoTextsKept();
            var heavy = "if(evoBlock == 500)\n{\nvar long = \"x\"\n" + string.Concat(Enumerable.Repeat("long = long + long\n", 21)) + string.Concat(Enumerable.Repeat("long = long + \"\"\n", 14)) + "}\n";
            Sent(7, NEW29_ContractCodeTests.Body(HandedTheHeight(7, true, heavy)), copyOf: VbtcTestContracts.BuildContractData($"{7:x32}:1700000000", "xSender", null));
            async Task<int> Listed() => (int)(await List("/scapi/SCV1/GetAllSmartContracts/1/false/false"))["Count"]!;

            Assert.Equal(1, await Listed());
            Globals.LastBlock = new Block { Height = 501 };
            AnHourPassesForTheVaultNotes();
            Assert.Equal(0, await Listed());
        }

        /// <summary>
        /// This node has no memory to tell whether the code of a V1 vault goes by the clock: that says nothing of the contract, and the next list
        /// asks again.
        /// </summary>
        [Fact]
        public async Task AV1VaultWhoseCodeThisNodeHadNoMemoryToJudge_IsAskedAgain()
        {
            using var _ = new NoTextsKept();
            var v1 = CodeOf("V1");
            Sent(2, v1);
            async Task<int> Listed() => (int)(await List("/scapi/SCV1/GetAllSmartContracts/1/false/false"))["Count"]!;
            Assert.Equal(0, await Listed()); // the V2 check's answer is kept from now on, by the code

            OwnerWrites(2, v1);
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            var faults = 0;
            LedgerIntegrityRules.ParseFactsForTests = code => { if (code == v1) { faults++; throw new OutOfMemoryException(); } };
            try { await Listed(); }
            finally { LedgerIntegrityRules.ParseFactsForTests = null; }
            Assert.True(faults > 0);
            Assert.Equal(0, await Listed());
        }

        /// <summary>
        /// The tip falls to below Globals.PathAuditRulesHeight, as in a rollback, between a list's look at the rule and its check of a contract that
        /// is a vault's by the older rule only: that answer is not noted, and once the chain is past the height again the list has the contract.
        /// </summary>
        [Theory]
        [InlineData("vault")]
        [InlineData("V1")]
        public async Task ACopyThatKeepsNoTexts_NotesNoAnswerOfTheOlderRule_WhereTheTipFallsMeanwhile(string kind)
        {
            using var _ = new NoTextsKept();
            Globals.PathAuditRulesHeight = 501;
            var uid = Sent(2, NEW29_ContractCodeTests.Body(NEW29_ContractCodeTests.Source(CodeOf(kind)) + "\nfunction Later() : bool\n{\nreturn dateProc(\"1\")\n}\n"));
            async Task<int> Listed() => (int)(await List("/scapi/SCV1/GetAllSmartContracts/1/false/false"))["Count"]!;

            SmartContractStateTrei.HeaderReadForTests = read => { if (read == uid) Globals.LastBlock = new Block { Height = 499 }; };
            try { Assert.Equal(0, await Listed()); }
            finally { SmartContractStateTrei.HeaderReadForTests = null; }
            Assert.Equal(499, Globals.LastBlock.Height);

            Globals.LastBlock = new Block { Height = 500 };
            Assert.Equal(1, await Listed());
        }

        /// <summary>
        /// Until disposed the tip is block 500, every copy of a contract sent here keeps no texts, and code is judged by the rules of
        /// Globals.PathAuditRulesHeight.
        /// </summary>
        private sealed class NoTextsKept : IDisposable
        {
            private readonly (long, long, Block) _prior = (SmartContractMain.SmartContractData.ReceivedCopiesBudgetBytes, Globals.PathAuditRulesHeight, Globals.LastBlock);
            public NoTextsKept()
            {
                (SmartContractMain.SmartContractData.ReceivedCopiesBudgetBytes, Globals.PathAuditRulesHeight, Globals.LastBlock) = (1, 0, new Block { Height = 500 });
                StateData.NoteStateAppliedThrough(StateWriteContext.StampHeight); // what a test stores is stamped with this block
            }
            public void Dispose() => (SmartContractMain.SmartContractData.ReceivedCopiesBudgetBytes, Globals.PathAuditRulesHeight, Globals.LastBlock) = _prior;
        }

        private static void AnHourPassesForTheVaultNotes()
        {
            var copies = DbContext.DB_Assets.GetCollection(DbContext.RSRV_ASSETS);
            foreach (var copy in copies.FindAll().Where(c => c["VaultAskedTime"].IsInt64 && c["VaultAskedTime"].AsInt64 != SmartContractMain.SmartContractData.UntilItChanges).ToList())
            {
                copy["VaultAskedTime"] = copy["VaultAskedTime"].AsInt64 - SmartContractMain.SmartContractData.PhasesHoldSeconds;
                copies.Update(copy);
            }
        }

        /// <summary>
        /// The code of a contract that is handed the chain's height (evoBlock), with <paramref name="atTheHeight"/> run first as it is: an ordinary
        /// contract's or a V1 vault's. Without the conversions the node writes, which are not timeless.
        /// </summary>
        private static string HandedTheHeight(int number, bool v1, string atTheHeight)
        {
            var features = Phases(true);
            if (v1)
                features.Add(new SmartContractFeatures
                {
                    FeatureName = FeatureName.Tokenization,
                    FeatureFeatures = JObject.FromObject(new TokenizationFeature { AssetName = "vBTC", AssetTicker = "vBTC", DepositAddress = "tb1qfixture", PublicKeyProofs = "[]", ImageBase = "default" }),
                });
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData($"{number:x32}:1700000000", "xSender", features));
            var at = source.IndexOf('{', source.IndexOf("function DynamicEvolve(evoDate : int, evoBlock : int) : int", StringComparison.Ordinal)) + 1;
            source = Regex.Replace(Regex.Replace(source.Insert(at, "\n" + atTheHeight), @"\bstring\(\w+\)", "\"0\""), @"\bint\(\w+\)", "0");
            Assert.Null(LedgerIntegrityRules.NotTimelessBecause(NEW29_ContractCodeTests.Body(source)));
            return source;
        }

        private static SmartContractMain Copy(string uid) => SmartContractMain.SmartContractData.GetSCs().FindOne(x => x.SmartContractUID == uid);

        /// <summary>
        /// A contract sent to the wallet, whose copy keeps no texts (ReceivedCopiesBudgetBytes is down), read from <paramref name="copyOf"/> where its own
        /// code does not run now.
        /// </summary>
        private static string Sent(int number, string body, bool withFeatures = true, string? copyOf = null)
        {
            var uid = $"{number:x32}:1700000000";
            var copy = SmartContractMain.GenerateSmartContractInMemory(copyOf ?? body);
            if (!withFeatures) copy.Features = new();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = "xSender", OwnerAddress = Owner });
            Assert.NotNull(SmartContractMain.SmartContractData.SaveReadCopy(copy, uid, body));
            Assert.True(Copy(uid).TextsOnChain);
            Assert.Null(Copy(uid).Features);
            return uid;
        }

        /// <summary>
        /// Code that has the feature of a vault and reads the clock counts as a vault's below Globals.PathAuditRulesHeight only, and nothing of the
        /// contract changes at that height. The list goes by the rule of the block that is next, whatever it said before.
        /// </summary>
        [Theory]
        [InlineData("vault")]
        [InlineData("V1")]
        public async Task ACopyThatKeepsNoTexts_IsAVaultsByTheRuleThatStands_AlsoWhenAnotherWasAsked(string kind)
        {
            var (budget, rule) = (SmartContractMain.SmartContractData.ReceivedCopiesBudgetBytes, Globals.PathAuditRulesHeight);
            var next = VerifiedXCore.Bitcoin.Services.VBTCService.RuleHeight;
            async Task<int> RunsToSay(bool listed)
            {
                JObject? answer = null;
                var runs = await RunsOfCode(async () => answer = await List("/scapi/SCV1/GetAllSmartContracts/1/false/false"));
                Assert.Equal(listed ? 1 : 0, (int)answer!["Count"]!);
                return runs;
            }
            SmartContractMain.SmartContractData.ReceivedCopiesBudgetBytes = 1;
            try
            {
                Globals.PathAuditRulesHeight = next + 1;
                var uid = Sent(2, NEW29_ContractCodeTests.Body(NEW29_ContractCodeTests.Source(CodeOf(kind)) + "\nfunction Later() : bool\n{\nreturn dateProc(\"1\")\n}\n"));
                await RunsToSay(listed: false);
                Assert.Equal(0, await RunsToSay(listed: false)); // the process keeps the answer meanwhile, with the rule it was given by

                Globals.PathAuditRulesHeight = next;
                Assert.Equal(1, await RunsToSay(listed: true)); // the entry
                Assert.False(Copy(uid).OfAVault);

                Globals.PathAuditRulesHeight = next + 1; // the state was taken back to before the height
                await RunsToSay(listed: false);
            }
            finally { (SmartContractMain.SmartContractData.ReceivedCopiesBudgetBytes, Globals.PathAuditRulesHeight) = (budget, rule); }
        }
    }
}
