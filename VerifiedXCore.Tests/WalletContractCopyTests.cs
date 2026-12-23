using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The wallet's own copy of a contract it reads from code the chain holds (a received Transfer(), a restore, the catch-up
    /// that brings an address in line with the state, the vault backfill): it is kept under the id the chain holds the
    /// contract under, whatever id the code gives, so a contract whose code gives another id at each read is kept once; and it
    /// is kept only within SmartContractData.MaxReadCopyBytes, except a vault the chain reads as one. The pass every start
    /// makes over the copies reads them one at a time. Ordinary contracts, long ones included, are kept as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class WalletContractCopyTests : IDisposable
    {
        private readonly ITestOutputHelper _out;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorPathAudit = Globals.PathAuditRulesHeight;
        private readonly int _priorTimeout = Globals.NFTTimeout;
        private readonly bool _priorIgnoreNfts = Globals.IgnoreIncomingNFTs;
        private readonly List<string> _read = new();
        private const string Minter = "xFixtureMinter";
        private readonly string _owner = "xOwner" + Guid.NewGuid().ToString("N")[..20];

        public WalletContractCopyTests(ITestOutputHelper output)
        {
            _out = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), $"walletCopy_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.NFTTimeout = 15;            // the config default
            Globals.IgnoreIncomingNFTs = false; // the config default
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 100 };
            SmartContractMain.SmartContractData.CreateForTests = text => { lock (_read) _read.Add(text); };
        }

        public void Dispose()
        {
            SmartContractMain.SmartContractData.CreateForTests = null;
            WaitForBackgroundSaves();
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.PathAuditRulesHeight = _priorPathAudit;
            Globals.NFTTimeout = _priorTimeout;
            Globals.IgnoreIncomingNFTs = _priorIgnoreNfts;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // ── Bodies ──────────────────────────────────────────────────────────────────────────────────────────────

        private static string NewUid() => Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
        private static string Source(string body) => NEW29_ContractCodeTests.Source(body);
        private static string Pack(string source) => NEW29_ContractCodeTests.Body(source);

        private static string Plain(string uid, string description = "fixture", string name = "Plain") =>
            VbtcTestContracts.BuildContractData(uid, Minter, null, name: name, description: description);

        /// <summary>Code lines that compute a text of 1,024 x 2^<paramref name="doublings"/> characters into <paramref name="name"/>.</summary>
        private static string Computed(string name, int doublings)
        {
            var code = new StringBuilder($"var {name}Part = \"{new string('a', 1_024)}\"\r\n");
            for (var i = 0; i < doublings; i++) code.Append($"{name}Part = {name}Part + {name}Part\r\n");
            return code.Append($"let {name} = {name}Part\r\n").ToString();
        }

        /// <summary>An ordinary contract whose code computes its description: 512 K characters, past what a copy of its code may take.</summary>
        private static string ComputedDescription(string uid, List<SmartContractFeatures>? features = null)
        {
            var source = Source(VbtcTestContracts.BuildContractData(uid, Minter, features, description: "PLACEHOLDER"));
            const string written = "let Description = \"PLACEHOLDER\"";
            Assert.Contains(written, source);
            return Pack(source.Replace(written, Computed("Description", 9)));
        }

        private static SmartContractFeatures V1Feature() => new()
        {
            FeatureName = FeatureName.Tokenization,
            FeatureFeatures = JObject.FromObject(new TokenizationFeature { AssetName = "v1", AssetTicker = "v1", DepositAddress = "tb1qfixture", PublicKeyProofs = "p", ImageBase = "default" }),
        };

        /// <summary>
        /// A contract whose code gives another id from each of <paramref name="dates"/> on, none of them the one the chain holds
        /// it under (<paramref name="uid"/>).
        /// </summary>
        private static string IdFromTheClock(string uid, IReadOnlyList<DateTime> dates, bool v1 = false)
        {
            var source = Source(VbtcTestContracts.BuildContractData(uid, Minter, v1 ? new List<SmartContractFeatures> { V1Feature() } : null));
            var own = $"let SmartContractUID = \"{uid}\"";
            Assert.Contains(own, source);
            var steps = string.Concat(dates.Select(d => $"if(dateProc(\"{d.Ticks}\") == true)\r\n{{\r\n   theId = \"{NewUid()}\"\r\n}}\r\n"));
            return Pack(source.Replace(own, $"var theId = \"{NewUid()}\"\r\n{steps}let SmartContractUID = theId"));
        }

        // ── The chain and the wallet ─────────────────────────────────────────────────────────────────────────────

        private void State(string uid, string body, string? owner = null) =>
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = Minter, OwnerAddress = owner ?? _owner, IsLocked = false, Nonce = 0,
            });

        private void LocalOwner() =>
            AccountData.GetAccounts().InsertSafe(new Account { Address = _owner, PublicKey = "04", PrivateKey = "0" });

        private static Transaction Transfer(string to, string uid, string body) => new Transaction
        {
            Hash = Guid.NewGuid().ToString("N"), FromAddress = "xSender", ToAddress = to, Amount = 0, Fee = 0, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_TX,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid, Locators = "NA", MD5List = "", Data = body } }),
        };

        /// <summary>A transfer as the receiving wallet takes it from a block, and the wallet's read of its code done.</summary>
        private async Task Receive(Transaction tx)
        {
            int before;
            lock (_read) before = _read.Count;
            await BlockTransactionValidatorService.ProcessIncomingTransactions(tx, new Account { Address = tx.ToAddress }, 500);
            var until = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < until) { lock (_read) if (_read.Count > before) break; await Task.Delay(50); }
            WaitForBackgroundSaves();
        }

        private static void WaitForBackgroundSaves()
        {
            var until = DateTime.UtcNow.AddSeconds(30);
            while (DbBackgroundWork.InsideForTests > 0 && DateTime.UtcNow < until) Thread.Sleep(50);
        }

        /// <summary>The catch-up a block's contract work runs for an address (WalletContractWork.BringInLineAsync).</summary>
        private static Task BringInLine(string address, string uid)
        {
            var bring = typeof(BlockTransactionValidatorService).Assembly.GetType("VerifiedXCore.Services.WalletContractWork")!
                .GetMethod("BringInLineAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
            return (Task)bring.Invoke(null, new object[] { address, new Dictionary<string, bool> { [uid] = false } })!;
        }

        private static List<SmartContractMain> Copies() => SmartContractMain.SmartContractData.GetSCs().FindAll().ToList();

        private static async Task Until(DateTime at)
        {
            var wait = at - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
        }

        // ── The texts a copy keeps ──────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AReceivedContract_WhoseCodeComputesTextsPastACopysSize_KeepsNoCopy()
        {
            var uid = NewUid();
            var body = ComputedDescription(uid);
            Assert.Equal(524_288, SmartContractMain.GenerateSmartContractInMemory(body).Description.Length);
            Assert.True(524_288 > SmartContractMain.SmartContractData.ReadCopyLimit(body));
            State(uid, body);

            await Receive(Transfer(_owner, uid, body));

            Assert.NotEmpty(_read);
            Assert.Empty(Copies());
        }

        [Fact]
        public async Task ARestore_KeepsNoCopy_NorAV1Record_OfAContractWhoseCodeComputesTextsPastACopysSize()
        {
            var uid = NewUid();
            State(uid, ComputedDescription(uid, new List<SmartContractFeatures> { V1Feature() }));

            await AccountData.RestoreSmartContractsForAddress(_owner);

            Assert.Empty(Copies());
            Assert.Empty(TokenizedBitcoin.GetDb()!.FindAll());
        }

        [Fact]
        public async Task AReceivedContract_WithLongWrittenTexts_IsKeptWithThem()
        {
            var uid = NewUid();
            var description = string.Join(" ", Enumerable.Range(0, 2_000).Select(i => $"line {i:D5}."));
            var body = Plain(uid, description, name: new string('n', 2_000));
            State(uid, body);

            await Receive(Transfer(_owner, uid, body));

            var copy = Assert.Single(Copies());
            Assert.Equal(uid, copy.SmartContractUID);
            Assert.Equal(description, copy.Description);
            Assert.Equal(new string('n', 2_000), copy.Name);
            _out.WriteLine($"stored: {SmartContractMain.SmartContractData.StoredLength(copy):N0} bytes");
        }

        /// <summary>The largest kind of contract the node itself writes (StoredContractReadBudgetTests) fits a copy six times over.</summary>
        [Fact]
        public async Task ARestore_KeepsTheLargestKindOfContractTheNodeWrites_WithAllItsFeatures()
        {
            var uid = NewUid();
            var evolve = Enumerable.Range(1, 25).Select(i => new EvolvingFeature
            {
                EvolutionState = i, Name = "state" + i, Description = "state " + i + " of a long evolving collectible",
                IsDynamic = true, EvolveDate = new DateTime(2025, 1, 1).AddDays(i),
                Properties = new Dictionary<string, string> { ["color"] = "blue" + i, ["power"] = (i * 10).ToString() },
                SmartContractAsset = new SmartContractAsset { Name = "asset" + i + ".png", Location = "", AssetAuthorName = "artist", FileSize = 1000 + i, Extension = ".png" },
            }).ToList();
            var assets = Enumerable.Range(1, 25).Select(i => new MultiAssetFeature { AssetId = new Guid(i, 0, 0, new byte[8]), AssetAuthorName = "artist", FileName = "extra" + i + ".png", Location = "Asset Folder", Extension = ".png", FileSize = 2000 + i }).ToList();
            State(uid, VbtcTestContracts.BuildContractData(uid, Minter, new List<SmartContractFeatures>
            {
                new() { FeatureName = FeatureName.Royalty, FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = Minter }) },
                new() { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(evolve) },
                new() { FeatureName = FeatureName.MultiAsset, FeatureFeatures = JArray.FromObject(assets) },
            }, name: "Largest", description: new string('d', 4_000)));

            await AccountData.RestoreSmartContractsForAddress(_owner);

            var copy = Assert.Single(Copies());
            Assert.Equal(uid, copy.SmartContractUID);
            Assert.Equal(3, copy.Features!.Count);
            var stored = SmartContractMain.SmartContractData.StoredLength(copy);
            _out.WriteLine($"stored: {stored:N0} bytes");
            Assert.True(stored * 6 < SmartContractMain.SmartContractData.MaxReadCopyBytes, $"{stored}");
        }

        [Fact]
        public async Task AVaultTheChainReadsAsOne_IsKeptPastACopysSize_AndAnOrdinaryContractAsLongIsNot()
        {
            Globals.PathAuditRulesHeight = 0;
            var longName = new string('v', 160_000);
            var vaultUid = NewUid();
            var vault = Source(VbtcTestContracts.VaultContractData(vaultUid, Minter, "tb1qfixture"));
            vault = Pack(vault.Replace("let Name = \"vBTC\"", $"let Name = \"{longName}\""));
            State(vaultUid, vault);
            Assert.NotNull(VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(vaultUid));
            var plainUid = NewUid();
            var plain = Plain(plainUid, name: longName);
            State(plainUid, plain);

            await Receive(Transfer(_owner, vaultUid, vault));
            await Receive(Transfer(_owner, plainUid, plain));

            var copy = Assert.Single(Copies());
            Assert.Equal(vaultUid, copy.SmartContractUID);
            Assert.Equal(longName, copy.Name);
        }

        private static string Evolving(string uid, string second) => VbtcTestContracts.BuildContractData(uid, Minter, new List<SmartContractFeatures>
        {
            new()
            {
                FeatureName = FeatureName.Evolving,
                FeatureFeatures = JArray.FromObject(new[]
                {
                    new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first" },
                    new EvolvingFeature { EvolutionState = 2, Name = "two", Description = second },
                }),
            },
        });

        /// <summary>
        /// A copy the wallet holds of a contract that evolves takes the evolve states the chain's code gives when the catch-up
        /// brings it in line, within the size of a copy of that code; past it the copy goes, rather than keep states the chain
        /// no longer has (the wallet's transfer rebuilds the code from its copy).
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACatchUp_GivesAHeldCopyTheChainsEvolveStates_OrRemovesACopyThatWouldGrowPastItsSize(bool computed)
        {
            LocalOwner();
            var uid = NewUid();
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(Evolving(uid, "second")), null);
            var chain = Evolving(uid, "second, evolved");
            if (computed)
            {
                var source = Source(chain);
                const string written = "  var description = \"second, evolved\"";
                Assert.Contains(written, source);
                var grown = $"  var description = \"{new string('a', 1_024)}\"" + string.Concat(Enumerable.Repeat("\r\n  description = description + description", 9));
                chain = Pack(source.Replace(written, grown));
                Assert.True(SmartContractMain.SmartContractData.StoredLength(SmartContractMain.GenerateSmartContractInMemory(chain)) > SmartContractMain.SmartContractData.ReadCopyLimit(chain));
            }
            State(uid, chain);

            await BringInLine(_owner, uid);

            if (computed)
            {
                Assert.Empty(Copies());
                return;
            }
            var copy = Assert.Single(Copies());
            Assert.Contains("second, evolved", JsonConvert.SerializeObject(copy.Features));
        }

        private static readonly string[] Words = "amber river silent copper meadow lantern harbor violet canyon ember falcon glacier hollow juniper marble orchid prairie quartz saffron thistle velvet willow zephyr cobalt drift fable garnet heron ivory jasper kestrel lilac mosaic nectar opal pebble quill raven sable tundra umber vesper wren yarrow".Split(' ');

        /// <summary>Prose of <paramref name="chars"/> characters, the same for the same seed.</summary>
        private static string Prose(int chars, int seed)
        {
            var random = new Random(seed);
            var text = new StringBuilder();
            while (text.Length < chars) text.Append(Words[random.Next(Words.Length)]).Append(random.Next(10) == 0 ? ". " : " ");
            return text.ToString(0, chars);
        }

        /// <summary>
        /// A collection the node writes itself: 25 evolve states, each with a text they share of <paramref name="shared"/>
        /// characters and a line of its own, in the state <paramref name="current"/> (none when null).
        /// </summary>
        private static string Collection(string uid, int shared, int? current = null)
        {
            var body = VbtcTestContracts.BuildContractData(uid, Minter, new List<SmartContractFeatures>
            {
                new()
                {
                    FeatureName = FeatureName.Evolving,
                    FeatureFeatures = JArray.FromObject(Enumerable.Range(1, 25).Select(i => new EvolvingFeature
                    {
                        EvolutionState = i, Name = $"Stage {i}", Description = Prose(shared, 7) + " " + Prose(80, 100 + i),
                        Properties = new Dictionary<string, string> { ["level"] = i.ToString(), ["element"] = Words[i % Words.Length] },
                        SmartContractAsset = new SmartContractAsset { Name = $"stage{i}.png", Location = "", AssetAuthorName = "artist", FileSize = 1000 + i, Extension = ".png" },
                    }).ToList()),
                },
            }, name: "Collection", description: "An evolving collectible");
            if (current == null) return body;
            var source = Source(body);
            var line = source.Split('\n').First(l => l.StartsWith("var EvolutionaryState =", StringComparison.Ordinal)).TrimEnd('\r');
            return Pack(source.Replace(line, $"var EvolutionaryState = \"{{*{current}}}\""));
        }

        /// <summary>Whether the node's mint route takes a mint of <paramref name="body"/> (its size check, 30 KiB).</summary>
        private static bool MintFits(string uid, string body) => TransactionValidatorService.VerifyTXSize(new Transaction
        {
            Timestamp = TimeUtil.GetTime(), FromAddress = Minter, ToAddress = Minter, Amount = 0, Fee = 0.0001M, Nonce = 1,
            TransactionType = TransactionType.NFT_MINT, Hash = new string('a', 64), Signature = new string('s', 200),
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body } }),
        }, LedgerIntegrityRules.DefaultMaxTxSizeBytes);

        /// <summary>
        /// A collection whose 25 states share one long text packs into a small mint, and its copy is larger than
        /// MaxReadCopyBytes: it is kept at the receiver and at a restore, as a copy may take more for more code.
        /// </summary>
        [Theory]
        [InlineData(5_000)]
        [InlineData(12_000)]
        public async Task ACollectionSharingALongTextInEachState_IsKept_PastTheLeastLimit(int shared)
        {
            var uid = NewUid();
            var body = Collection(uid, shared);
            Assert.True(MintFits(uid, body));
            var stored = SmartContractMain.SmartContractData.StoredLength(SmartContractMain.GenerateSmartContractInMemory(body));
            _out.WriteLine($"code {body.Length:N0} characters, copy {stored:N0} bytes ({(double)stored / body.Length:N1} a character)");
            Assert.True(stored > SmartContractMain.SmartContractData.MaxReadCopyBytes);
            State(uid, body);

            await Receive(Transfer(_owner, uid, body));
            Assert.Equal(uid, Assert.Single(Copies()).SmartContractUID);

            SmartContractMain.SmartContractData.DeleteSmartContract(uid);
            await AccountData.RestoreSmartContractsForAddress(_owner);
            Assert.Equal(uid, Assert.Single(Copies()).SmartContractUID);
        }

        /// <summary>A large honest copy (kept by an earlier build, or the minter's own) still takes the chain's evolve state at a catch-up.</summary>
        [Fact]
        public async Task ACatchUp_GivesALargeHeldCopyTheChainsEvolveState()
        {
            LocalOwner();
            var uid = NewUid();
            var held = SmartContractMain.GenerateSmartContractInMemory(Collection(uid, 5_000, current: 0));
            Assert.True(SmartContractMain.SmartContractData.StoredLength(held) > SmartContractMain.SmartContractData.MaxReadCopyBytes);
            SmartContractMain.SmartContractData.SaveSmartContract(held, null);
            State(uid, Collection(uid, 5_000, current: 3));

            await BringInLine(_owner, uid);

            var copy = Assert.Single(Copies());
            var states = JArray.Parse(JsonConvert.SerializeObject(copy.Features))[0]["FeatureFeatures"]!;
            Assert.Equal(3, (int?)states.FirstOrDefault(x => (bool?)x["IsCurrentState"] == true)?["EvolutionState"]);
        }

        // ── The id a copy is kept under ─────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AContractWhoseIdChangesWithTheClock_IsKeptOnce_UnderTheChainsId_ThroughEachCatchUp(bool v1)
        {
            LocalOwner();
            var dates = new[] { DateTime.UtcNow.AddSeconds(2), DateTime.UtcNow.AddSeconds(4) };
            var uid = NewUid();
            var body = IdFromTheClock(uid, dates, v1);
            State(uid, body);
            var other = NewUid();
            State(other, Plain(other));

            await Receive(Transfer(_owner, uid, body));
            foreach (var date in dates)
            {
                await Until(date.AddMilliseconds(300));
                await BringInLine(_owner, other); // a catch-up set off by another contract
                WaitForBackgroundSaves();
            }
            await AccountData.RestoreSmartContractsForAddress(_owner, onlyMissing: true);

            var copies = Copies().Where(c => c.SmartContractUID != other).ToList();
            Assert.Equal(uid, Assert.Single(copies).SmartContractUID);
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(other));
            var records = TokenizedBitcoin.GetDb()!.FindAll().ToList();
            if (v1) Assert.Equal(uid, Assert.Single(records).SmartContractUID);
            else Assert.Empty(records);
        }

        [Fact]
        public async Task AFreshRestore_KeepsAContractWhoseCodeGivesAnotherId_UnderTheChainsId()
        {
            var uid = NewUid();
            State(uid, IdFromTheClock(uid, Array.Empty<DateTime>()));

            await AccountData.RestoreSmartContractsForAddress(_owner);
            await AccountData.RestoreSmartContractsForAddress(_owner);

            Assert.Equal(uid, Assert.Single(Copies()).SmartContractUID);
        }

        [Fact]
        public async Task AnOrdinaryContract_IsKeptOnceUnderItsId_ThroughRestoresAndCatchUps_WithItsTexts()
        {
            LocalOwner();
            var uid = NewUid();
            State(uid, Plain(uid, "an ordinary description"));

            await AccountData.RestoreSmartContractsForAddress(_owner);
            await BringInLine(_owner, uid);
            await AccountData.RestoreSmartContractsForAddress(_owner, onlyMissing: true);

            var copy = Assert.Single(Copies());
            Assert.Equal(uid, copy.SmartContractUID);
            Assert.Equal("an ordinary description", copy.Description);
            Assert.Equal(Minter, copy.MinterAddress);
        }

        // ── Routes that answer about copies ─────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AddingAnNftFromTheNetwork_SaysWhetherItsCopyWasKept()
        {
            LocalOwner();
            var controller = new VerifiedXCore.Controllers.SCV1Controller();
            var computed = NewUid();
            State(computed, ComputedDescription(computed));
            var plain = NewUid();
            State(plain, Plain(plain, "kept"));

            var refused = JObject.Parse(await controller.AddNFTDataFromNetwork(computed));
            var created = JObject.Parse(await controller.AddNFTDataFromNetwork(plain));

            Assert.False((bool)refused["Success"]!);
            Assert.True((bool)created["Success"]!, created.ToString());
            Assert.Equal(plain, Assert.Single(Copies()).SmartContractUID);
        }

        /// <summary>Copies an earlier build kept large, owned here: what the wallet's list routes hold at once while they answer.</summary>
        private (List<string> Uids, int Chars) LargeCopiesOwnedHere(int copies)
        {
            LocalOwner();
            const int chars = 4 << 20;
            var uids = new List<string>();
            for (var i = 0; i < copies; i++)
            {
                var uid = NewUid();
                State(uid, Plain(uid, name: "Large" + i));
                var copy = SmartContractMain.GenerateSmartContractInMemory(Plain(uid, name: "Large" + i));
                copy.Description = new string((char)('a' + i % 26), chars);
                SmartContractMain.SmartContractData.GetSCs().Insert(copy); // as an earlier build kept it
                uids.Add(uid);
            }
            Assert.Equal(copies, SmartContractMain.SmartContractData.GetSCs().FindAll().Count()); // read once: the store's own page cache is warm
            return (uids, chars);
        }

        /// <summary>The most memory (after a full collection each time it is sampled) held while <paramref name="run"/> runs.</summary>
        private static async Task<(long Held, T Result)> HeldWhile<T>(Func<Task<T>> run)
        {
            var baseline = GC.GetTotalMemory(true);
            long peak = baseline;
            using var stop = new CancellationTokenSource();
            var sampler = Task.Run(() => { while (!stop.IsCancellationRequested) peak = Math.Max(peak, GC.GetTotalMemory(true)); });
            var result = await run();
            stop.Cancel();
            await sampler;
            return (peak - baseline, result);
        }

        [Theory]
        [InlineData("all")]
        [InlineData("not tokens")]
        [InlineData("search")]
        public async Task TheListRoutes_HoldOneCopyAtATime_AndStillListEveryContractOwnedHere(string route)
        {
            const int copies = 24;
            var (uids, chars) = LargeCopiesOwnedHere(copies);
            var controller = new VerifiedXCore.Controllers.SCV1Controller();

            var (held, json) = await HeldWhile(() => route switch
            {
                "all" => controller.GetAllSmartContracts(1, ""),
                "not tokens" => controller.GetAllSmartContracts(pageNumber: 1, excludeToken: false, tokensOnly: false, search: ""),
                _ => controller.GetAllSmartContracts(1, "large"),
            });

            _out.WriteLine($"held at most {held / 1e6:N0} MB over {copies} copies of {2.0 * chars / 1e6:N0} MB each");
            Assert.True(held < 6L * 2 * chars, $"{held}");
            var answer = JObject.Parse(json);
            Assert.Equal(copies, (int)answer["Count"]!);
            var listed = ((JArray)answer["Results"]!).Select(r => (string)r["SmartContractUID"]!).ToList();
            Assert.Equal(9, listed.Count);
            Assert.All(listed, uid => Assert.Contains(uid, uids));
        }

        [Fact]
        public async Task SearchingTheWalletsCopies_FindsThemByIdNameDescriptionAndWord()
        {
            var a = NewUid();
            var b = NewUid();
            foreach (var (uid, name, description) in new[] { (a, "Amber Fox", "a red animal"), (b, "Blue Whale", "a large amber sea animal") })
            {
                State(uid, Plain(uid, description, name));
                SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(Plain(uid, description, name)), null);
            }

            Assert.Equal(new[] { b }, (await NFTSearchUtility.Search(b.Split(':')[0])).Select(x => x.SmartContractUID));
            Assert.Equal(new[] { a, b }, (await NFTSearchUtility.Search("amber")).Select(x => x.SmartContractUID));
            Assert.Equal(new[] { b, b }, (await NFTSearchUtility.Search("whale sea")).Select(x => x.SmartContractUID));
            Assert.Empty(await NFTSearchUtility.Search("zebra"));
        }

        [Fact]
        public async Task TheBalancesRoute_StillShowsATokenOfACopyHeldHere()
        {
            LocalOwner();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner, Balance = 1M, Nonce = 0 });
            var uid = NewUid();
            var body = VbtcTestContracts.TokenContractData(uid, Minter, 1_000, decimals: 3, tokenName: "Fixture Token");
            State(uid, body);
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body), null);

            var answer = JObject.Parse(await new VerifiedXCore.Controllers.V2Controller().GetBalances());

            var token = answer.SelectTokens("$..TokenAccounts[*]").Single(t => (string)t["SmartContractUID"]! == uid);
            Assert.Equal("Fixture Token", (string)token["TokenName"]!);
            Assert.Equal("FXT", (string)token["TokenTicker"]!);
            Assert.Equal(3, (int)token["DecimalPlaces"]!);
        }

        // ── More routes that read chain code into a copy ────────────────────────────────────────────────────────

        [Theory]
        [InlineData("reserve received transfer")]
        [InlineData("owner change")]
        [InlineData("balance pass")]
        public async Task AContractWhoseCodeGivesAnotherId_IsKeptUnderTheChainsId_OnMoreRoutes(string route)
        {
            var uid = NewUid();
            var body = IdFromTheClock(uid, Array.Empty<DateTime>());
            switch (route)
            {
                case "reserve received transfer":
                {
                    var reserve = new ReserveAccount { Address = "xRBX" + Guid.NewGuid().ToString("N")[..30] };
                    State(uid, body, reserve.Address);
                    await BlockTransactionValidatorService.ProcessIncomingReserveTransactions(Transfer(reserve.Address, uid, body), reserve, 500);
                    break;
                }
                case "owner change":
                    State(uid, body);
                    await BlockTransactionValidatorService.ProcessIncomingTransactions(new Transaction
                    {
                        Hash = Guid.NewGuid().ToString("N"), FromAddress = "xSender", ToAddress = _owner, Amount = 0, Fee = 0, Nonce = 0,
                        Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_TX,
                        Data = JsonConvert.SerializeObject(new { Function = "TokenContractOwnerChange()", ContractUID = uid }),
                    }, new Account { Address = _owner }, 500);
                    break;
                case "balance pass":
                {
                    var state = new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = Minter, OwnerAddress = "xSomeoneElse", IsLocked = false, Nonce = 0 };
                    VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xSomeoneElse", Amount = 1M });
                    VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "xSomeoneElse", ToAddress = _owner, Amount = 0.5M });
                    SmartContractStateTrei.SaveSmartContract(state);
                    await AccountData.RestoreSmartContractsForAddress(_owner);
                    break;
                }
                default: throw new ArgumentOutOfRangeException(nameof(route));
            }
            var until = DateTime.UtcNow.AddSeconds(20);
            while (Copies().Count == 0 && DateTime.UtcNow < until) await Task.Delay(50);
            WaitForBackgroundSaves();

            Assert.Equal(uid, Assert.Single(Copies()).SmartContractUID);
        }

        // ── The pass every start makes ──────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task TheStartPass_StillRemovesCopiesSentOn_AndKeepsThoseOwnedHere()
        {
            LocalOwner();
            var kept = NewUid();
            State(kept, Plain(kept));
            var sentOn = NewUid();
            State(sentOn, Plain(sentOn), owner: "xSomeoneElse");
            foreach (var uid in new[] { kept, sentOn })
                SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(VbtcTestContracts.BuildContractData(uid, Minter, null)), null);

            await StartupService.UpdateSCOwnership();

            Assert.Equal(kept, Assert.Single(Copies()).SmartContractUID);
        }

        /// <summary>
        /// Copies an earlier build kept at any size: the pass reads them one at a time. The memory it holds at once is sampled
        /// (after a full collection each time) while it runs.
        /// </summary>
        [Fact]
        public async Task TheStartPass_HoldsOneCopyAtATime_NotEveryCopy()
        {
            LocalOwner();
            const int copies = 24, chars = 4 << 20;
            for (var i = 0; i < copies; i++)
            {
                var uid = NewUid();
                State(uid, Plain(uid));
                var copy = SmartContractMain.GenerateSmartContractInMemory(Plain(uid));
                copy.Description = new string((char)('a' + i), chars);
                SmartContractMain.SmartContractData.GetSCs().Insert(copy); // as an earlier build kept it
            }
            Assert.Equal(copies, SmartContractMain.SmartContractData.GetSCs().FindAll().Count()); // read once: the store's own page cache is warm

            var baseline = GC.GetTotalMemory(true);
            long peak = baseline;
            using var stop = new CancellationTokenSource();
            var sampler = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested) peak = Math.Max(peak, GC.GetTotalMemory(true));
            });
            await StartupService.UpdateSCOwnership();
            stop.Cancel();
            await sampler;

            var held = peak - baseline;
            _out.WriteLine($"held at most {held / 1e6:N0} MB while the pass ran over {copies} copies of {2.0 * chars / 1e6:N0} MB each");
            Assert.True(held < 6L * 2 * chars, $"{held}"); // six copies' worth at most, of the 24
            Assert.Equal(copies, SmartContractMain.SmartContractData.GetSCs().Count());
        }
    }
}
