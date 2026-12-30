using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
    /// is kept only within SmartContractData.ReadCopyLimit of the code it was read from, except a vault the chain reads as one. The pass every start
    /// makes over the copies reads them one at a time. Ordinary contracts, long ones included, are kept as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class WalletContractCopyTests : IDisposable
    {
        private readonly ITestOutputHelper _out;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorPathAudit = Globals.PathAuditRulesHeight;
        private readonly long _priorV1Retirement = Globals.VbtcV1RetirementHeight;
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
            NFTAssetFileUtility.AssetRootForTests = _tempRoot; // the contracts' asset folders too, not the node's own
            Globals.NFTTimeout = 15;            // the config default
            Globals.IgnoreIncomingNFTs = false; // the config default
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 100 };
            Globals.VbtcV1RetirementHeight = long.MaxValue; // V1 records are still made below it; the tests of retirement set it
            SmartContractMain.SmartContractData.CreateForTests = text => { lock (_read) _read.Add(text); };
            typeof(SmartContractMain.SmartContractData).GetMethod("ForgetReceivedTotal", BindingFlags.NonPublic | BindingFlags.Static)?.Invoke(null, null);
        }

        public void Dispose()
        {
            NFTAssetFileUtility.AssetRootForTests = null;
            typeof(SmartContractMain.SmartContractData).GetMethod("ForgetReceivedTotal", BindingFlags.NonPublic | BindingFlags.Static)?.Invoke(null, null);
            SmartContractMain.SmartContractData.CreateForTests = null;
            WaitForBackgroundSaves();
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.PathAuditRulesHeight = _priorPathAudit;
            Globals.VbtcV1RetirementHeight = _priorV1Retirement;
            Globals.NFTTimeout = _priorTimeout;
            Globals.IgnoreIncomingNFTs = _priorIgnoreNfts;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // ── Bodies ──────────────────────────────────────────────────────────────────────────────────────────────

        private static string NewUid() => Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
        private static string Source(string body) => NEW29_ContractCodeTests.Source(body);

        /// <summary>
        /// Code packed as small as it gets. How much a copy may take and whether a mint fits go by the packed size, and at the node's
        /// own level .NET packs text that repeats to several times the size on Windows that it has elsewhere (one character 160,000
        /// times: 1,912 characters against 464), so these tests found another limit there than on the build server.
        /// </summary>
        private static string Pack(string source)
        {
            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.SmallestSize, leaveOpen: true)) gzip.Write(Encoding.Unicode.GetBytes(source));
            return Convert.ToBase64String(packed.ToArray());
        }

        private static string Plain(string uid, string description = "fixture", string name = "Plain") =>
            Pack(Source(VbtcTestContracts.BuildContractData(uid, Minter, null, name: name, description: description)));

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

        /// <summary>An address here with its key and funds, so a transfer it makes is signed and judged in full.</summary>
        private static (EllipticCurve.PrivateKey Key, string Pub, string Address) FundedAddressHere()
        {
            var key = new EllipticCurve.PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var address = AccountData.GetHumanAddress(pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = address, PublicKey = pub, PrivateKey = "0" + key.secret.ToString("x"), Balance = 100M });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = 100M, Nonce = 0 });
            return (key, pub, address);
        }

        private static string AnotherAddress()
        {
            var key = new EllipticCurve.PrivateKey("secp256k1");
            return AccountData.GetHumanAddress("04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant());
        }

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

        /// <summary>
        /// The catch-up a block's contract work runs for an address, through its own queue (WalletContractWork.RunAsync): a piece
        /// for a transaction naming <paramref name="uid"/> finds no place while another runs, so it is left out, and once the
        /// queue is done the address is brought in line with the state.
        /// </summary>
        internal static async Task BringInLine(string address, string uid)
        {
            var prior = WalletContractWork.MostWaiting;
            var hold = new SemaphoreSlim(0);
            try
            {
                using (WalletContractWork.BeginBlock()) await WalletContractWork.RunAsync("x", () => hold.WaitAsync(TimeSpan.FromSeconds(60)));
                WalletContractWork.MostWaiting = 0;
                using (WalletContractWork.BeginBlock()) await WalletContractWork.RunAsync(Transfer(address, uid, "unused"), address, () => Task.CompletedTask);
            }
            finally
            {
                WalletContractWork.MostWaiting = prior;
                hold.Release();
            }
            for (var i = 0; i < 600 && WalletContractWork.RunningForTests; i++) await Task.Delay(50);
            Assert.False(WalletContractWork.RunningForTests, "the wallet's contract work did not finish");
        }

        private static List<SmartContractMain> Copies() => SmartContractMain.SmartContractData.GetSCs().FindAll().ToList();

        /// <summary>A copy that keeps no texts: the contract's id, a short name, no description, a few hundred bytes.</summary>
        private static void AssertKeepsNoTexts(SmartContractMain copy, string uid)
        {
            Assert.Equal(uid, copy.SmartContractUID);
            Assert.True((bool)(typeof(SmartContractMain).GetProperty("TextsOnChain")?.GetValue(copy) ?? false), "keeps no texts");
            Assert.True(string.IsNullOrEmpty(copy.Description));
            Assert.True((copy.Name?.Length ?? 0) <= 128);
            Assert.True(Stored(copy) < 2_048, $"{Stored(copy)}");
        }

        // The limit as this file states it (SmartContractData.MaxReadCopyBytes and ReadCopyBytesPerCodeChar), measured here as the
        // store writes a copy's texts, so the file also builds and runs against a build without them.
        private const int LeastLimit = 16 * 1024;
        private const int FormerFixedLimit = 128 * 1024;
        private static long LimitFor(string code) => Math.Max(LeastLimit, 64L * code.Length);

        private static long Stored(SmartContractMain copy)
        {
            var mapper = LiteDB.BsonMapper.Global;
            return LiteDB.BsonSerializer.Serialize(new LiteDB.BsonDocument
            {
                ["Name"] = copy.Name, ["Description"] = copy.Description, ["MinterAddress"] = copy.MinterAddress, ["MinterName"] = copy.MinterName,
                ["SmartContractUID"] = copy.SmartContractUID,
                ["SmartContractAsset"] = mapper.Serialize(typeof(SmartContractAsset), copy.SmartContractAsset),
                ["Properties"] = mapper.Serialize(typeof(Dictionary<string, string>), copy.Properties),
                ["Features"] = mapper.Serialize(typeof(List<SmartContractFeatures>), copy.Features),
            }).LongLength;
        }

        /// <summary>Where a node without a folder of its own keeps the source of a copy (SmartContractData.SaveSCLocaly), by its whole id.</summary>
        private static string DefaultSourceFile(string uid) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "rbx",
            Globals.IsTestNet ? "SmartContractsTestNet" : "SmartContracts", uid.Replace(':', '_') + ".trlm");

        private static async Task Until(DateTime at)
        {
            var wait = at - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
        }

        // ── The texts a copy keeps ──────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AReceivedContract_WhoseCodeComputesTextsPastACopysSize_KeepsACopyWithoutTexts()
        {
            var uid = NewUid();
            var body = ComputedDescription(uid);
            Assert.Equal(524_288, SmartContractMain.GenerateSmartContractInMemory(body).Description.Length);
            Assert.True(524_288 > LimitFor(body));
            State(uid, body);

            await Receive(Transfer(_owner, uid, body));

            Assert.NotEmpty(_read);
            AssertKeepsNoTexts(Assert.Single(Copies()), uid);
        }

        [Fact]
        public async Task ARestore_KeepsACopyWithoutTexts_AndNoV1Record_OfAContractWhoseCodeComputesTextsPastACopysSize()
        {
            var uid = NewUid();
            State(uid, ComputedDescription(uid, new List<SmartContractFeatures> { V1Feature() }));

            await AccountData.RestoreSmartContractsForAddress(_owner);

            AssertKeepsNoTexts(Assert.Single(Copies()), uid);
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
            // A contract it was sent writes no source file (nothing reads one), in this node's folder or elsewhere.
            await Task.Delay(300);
            var folder = Path.GetDirectoryName(SourceFile(uid))!;
            Assert.Empty(Directory.Exists(folder) ? Directory.GetFiles(folder) : Array.Empty<string>());
            Assert.False(File.Exists(DefaultSourceFile(uid)));
            Assert.Equal(new string('n', 2_000), copy.Name);
            _out.WriteLine($"stored: {Stored(copy):N0} bytes");
        }

        /// <summary>The largest kind of contract the node itself writes (StoredContractReadBudgetTests) fits a copy of its code many times over.</summary>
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
            var body = VbtcTestContracts.BuildContractData(uid, Minter, new List<SmartContractFeatures>
            {
                new() { FeatureName = FeatureName.Royalty, FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = Minter }) },
                new() { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(evolve) },
                new() { FeatureName = FeatureName.MultiAsset, FeatureFeatures = JArray.FromObject(assets) },
            }, name: "Largest", description: new string('d', 4_000));
            State(uid, body);

            await AccountData.RestoreSmartContractsForAddress(_owner);

            var copy = Assert.Single(Copies());
            Assert.Equal(uid, copy.SmartContractUID);
            Assert.Equal(3, copy.Features!.Count);
            var stored = Stored(copy);
            _out.WriteLine($"stored: {stored:N0} bytes");
            Assert.True(stored * 3 < LimitFor(body), $"{stored} of {LimitFor(body)}");
        }

        /// <summary>
        /// A vault whose code holds or computes texts past what a copy of that code may take: its copy is kept with those texts
        /// cut (the wallet's vault routes need it; its key, address and ceremony stay whole), on each route that keeps one, and
        /// its record is still made from the chain's vault. An ordinary contract as long keeps no copy.
        /// </summary>
        [Theory]
        [InlineData("received transfer", false)]
        [InlineData("received transfer", true)]
        [InlineData("restore", true)]
        [InlineData("start backfill", true)]
        public async Task AVaultsCopyPastItsSize_IsKeptWithItsTextsCut_AndAnOrdinaryContractKeepsNone(string route, bool computed)
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var vaultUid = NewUid();
            var source = Source(VbtcTestContracts.VaultContractData(vaultUid, Minter, "tb1qfixture"));
            const string written = "let Name = \"vBTC\"";
            Assert.Contains(written, source);
            var vault = Pack(source.Replace(written, computed ? Computed("Name", 9) : $"let Name = \"{new string('v', 320_000)}\""));
            State(vaultUid, vault);
            Assert.NotNull(VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(vaultUid));
            Assert.True(Stored(SmartContractMain.GenerateSmartContractInMemory(vault)) > LimitFor(vault));
            var plainUid = NewUid();
            var plain = Plain(plainUid, name: new string('v', 320_000));
            State(plainUid, plain);

            switch (route)
            {
                case "received transfer":
                    await Receive(Transfer(_owner, vaultUid, vault));
                    await Receive(Transfer(_owner, plainUid, plain));
                    break;
                case "restore":
                    await AccountData.RestoreSmartContractsForAddress(_owner);
                    break;
                default:
                    await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();
                    break;
            }

            var copy = Assert.Single(Copies(), c => c.SmartContractUID == vaultUid);
            Assert.Equal(1_024, copy.Name.Length);
            Assert.True(Stored(copy) <= LimitFor(vault), $"{Stored(copy)}");
            if (route == "received transfer") AssertKeepsNoTexts(Assert.Single(Copies(), c => c.SmartContractUID == plainUid), plainUid);
            if (route != "received transfer") Assert.Equal("tb1qfixture", VBTCContractV2.GetContract(vaultUid)?.DepositAddress);
        }

        /// <summary>
        /// A vault past its size whose property keys are the same in their first 1,024 characters: the cut keeps the first of
        /// them and the copy is kept, on the routes that read the properties.
        /// </summary>
        [Theory]
        [InlineData("received transfer")]
        [InlineData("restore")]
        public async Task AVaultsCopyWhosePropertyKeysCutAlike_IsStillKept(string route)
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var source = Source(VbtcTestContracts.VaultContractData(uid, Minter, "tb1qfixture"));
            const string written = "let Name = \"vBTC\"";
            Assert.Contains(written, source);
            var shared = new string('k', 1_100);
            var properties = new Dictionary<string, string> { [shared + "1"] = "one", [shared + "2"] = "two", ["short"] = "three" };
            var vault = Pack(source.Replace(written, $"let Name = \"{new string('v', 320_000)}\"\r\nlet Properties = \"{properties.ToTrilliumStringFromDict()}\""));
            State(uid, vault);
            Assert.NotNull(VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(uid));
            Assert.Equal(3, SmartContractMain.GenerateSmartContractInMemory(vault).Properties?.Count);

            if (route == "restore") await AccountData.RestoreSmartContractsForAddress(_owner);
            else await Receive(Transfer(_owner, uid, vault));

            var copy = Assert.Single(Copies());
            Assert.Equal(uid, copy.SmartContractUID);
            Assert.Equal(1_024, copy.Name.Length);
            Assert.Equal(2, copy.Properties!.Count);
            Assert.Equal("one", copy.Properties[shared[..1_024]]);
            Assert.Equal("three", copy.Properties["short"]);
        }

        /// <summary>Contracts of every kind the node writes fit a copy of their code with room to spare.</summary>
        [Fact]
        public void TheKindsOfContractTheNodeWrites_FitACopyOfTheirCode()
        {
            var bodies = new List<string>
            {
                Plain(NewUid()),
                Plain(NewUid(), Prose(25_000, 3), name: Prose(2_000, 4)),
                Collection(NewUid(), 5_000),
                Collection(NewUid(), 12_000),
                Evolving(NewUid(), "second"),
                VbtcTestContracts.VaultContractData(NewUid(), Minter, "tb1qfixture"),
                VbtcTestContracts.TokenContractData(NewUid(), Minter, 1_000),
            };
            foreach (var body in bodies)
            {
                var stored = Stored(SmartContractMain.GenerateSmartContractInMemory(body));
                _out.WriteLine($"code {body.Length:N0} characters, copy {stored:N0} bytes, limit {LimitFor(body):N0}");
                Assert.True(stored * 3 <= LimitFor(body) * 2, $"{stored} of {LimitFor(body)}");
            }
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
        public async Task ACatchUp_GivesAHeldCopyTheChainsEvolveStates_OrKeepsNoTextsOfACopyThatWouldGrowPastItsSize(bool computed)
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
                Assert.True(Stored(SmartContractMain.GenerateSmartContractInMemory(chain)) > LimitFor(chain));
            }
            State(uid, chain);

            await BringInLine(_owner, uid);

            if (computed)
            {
                AssertKeepsNoTexts(Assert.Single(Copies()), uid); // still listed and transferable, not with states the chain no longer has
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
            var source = Source(body);
            if (current == null) return Pack(source);
            var line = source.Split('\n').First(l => l.StartsWith("var EvolutionaryState =", StringComparison.Ordinal)).TrimEnd('\r');
            return Pack(source.Replace(line, $"var EvolutionaryState = \"{{*{current}}}\""));
        }

        /// <summary>A copy of <see cref="Collection"/> with its texts: under its id, with its 25 evolve states.</summary>
        private static void AssertWholeCollection(SmartContractMain copy, string uid)
        {
            Assert.Equal(uid, copy.SmartContractUID);
            Assert.False(KeepsNoTexts(copy));
            var states = JArray.Parse(JsonConvert.SerializeObject(copy.Features))[0]["FeatureFeatures"]!;
            Assert.Equal(25, states.Count());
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
            var stored = Stored(SmartContractMain.GenerateSmartContractInMemory(body));
            _out.WriteLine($"code {body.Length:N0} characters, copy {stored:N0} bytes ({(double)stored / body.Length:N1} a character)");
            Assert.True(stored > FormerFixedLimit);
            State(uid, body);

            await Receive(Transfer(_owner, uid, body));
            AssertWholeCollection(Assert.Single(Copies()), uid);

            SmartContractMain.SmartContractData.DeleteSmartContract(uid);
            await AccountData.RestoreSmartContractsForAddress(_owner);
            AssertWholeCollection(Assert.Single(Copies()), uid);
        }

        /// <summary>A large honest copy (kept by an earlier build, or the minter's own) still takes the chain's evolve state at a catch-up.</summary>
        [Fact]
        public async Task ACatchUp_GivesALargeHeldCopyTheChainsEvolveState()
        {
            LocalOwner();
            var uid = NewUid();
            var held = SmartContractMain.GenerateSmartContractInMemory(Collection(uid, 5_000, current: 0));
            Assert.True(Stored(held) > FormerFixedLimit);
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
            var dates = new[] { DateTime.UtcNow.AddSeconds(3), DateTime.UtcNow.AddSeconds(6) };
            var uid = NewUid();
            var body = IdFromTheClock(uid, dates, v1);
            State(uid, body);
            var other = NewUid();
            State(other, Plain(other));
            var given = new List<string> { SmartContractMain.GenerateSmartContractInMemory(body).SmartContractUID };

            await Receive(Transfer(_owner, uid, body));
            foreach (var date in dates)
            {
                await Until(date.AddMilliseconds(300));
                given.Add(SmartContractMain.GenerateSmartContractInMemory(body).SmartContractUID);
                await BringInLine(_owner, other); // a catch-up set off by another contract
                WaitForBackgroundSaves();
            }
            Assert.Equal(3, given.Distinct().Count()); // the code gave another id at each date ...
            Assert.DoesNotContain(uid, given);         // ... and never the chain's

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

            var withoutTexts = JObject.Parse(await controller.AddNFTDataFromNetwork(computed));
            var created = JObject.Parse(await controller.AddNFTDataFromNetwork(plain));
            var unreadable = NewUid();
            State(unreadable, "not a contract body");
            var refused = JObject.Parse(await controller.AddNFTDataFromNetwork(unreadable));

            Assert.True((bool)withoutTexts["Success"]!);
            Assert.Contains("read from the chain", (string)withoutTexts["Message"]!);
            Assert.True((bool)created["Success"]!, created.ToString());
            Assert.Equal("NFT Created.", (string)created["Message"]!);
            Assert.False((bool)refused["Success"]!);
            AssertKeepsNoTexts(Assert.Single(Copies(), c => c.SmartContractUID == computed), computed);
            Assert.Equal("kept", Assert.Single(Copies(), c => c.SmartContractUID == plain).Description);
        }

        /// <summary>Adding an NFT from the network waits for the read no longer than NFTTimeout; the read runs on.</summary>
        [Fact]
        public async Task AddingAnNftFromTheNetwork_WaitsNoLongerThanTheTimeout()
        {
            LocalOwner();
            var uid = NewUid();
            State(uid, Plain(uid));
            using var hold = new ManualResetEventSlim(false);
            SmartContractMain.SmartContractData.CreateForTests = _ => hold.Wait(TimeSpan.FromSeconds(20)); // a read that takes long
            Globals.NFTTimeout = 1;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string answer;
            try
            {
                answer = await new VerifiedXCore.Controllers.SCV1Controller().AddNFTDataFromNetwork(uid);
            }
            finally
            {
                clock.Stop();
                hold.Set();
            }
            WaitForBackgroundSaves();

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed}");
            Assert.False((bool)JObject.Parse(answer)["Success"]!);
            Assert.Equal(uid, Assert.Single(Copies()).SmartContractUID); // kept once the read ended
        }

        /// <summary>
        /// The routes that answer with a contract read from the chain's code name it by the chain's id, the one the copy is kept
        /// under and every other route takes, not the id its code gives.
        /// </summary>
        [Fact]
        public async Task TheRoutesThatReadAContractsCode_NameItByTheChainsId()
        {
            LocalOwner();
            var uid = NewUid();
            var body = IdFromTheClock(uid, Array.Empty<DateTime>());
            Assert.NotEqual(uid, SmartContractMain.GenerateSmartContractInMemory(body).SmartContractUID);
            State(uid, body);
            await AccountData.RestoreSmartContractsForAddress(_owner);
            var copy = Assert.Single(Copies());
            var sc = new VerifiedXCore.Controllers.SCV1Controller();

            foreach (var json in new[] { await sc.GetAllSmartContracts(1, ""), await sc.GetAllSmartContracts(pageNumber: 1, excludeToken: false, tokensOnly: false, search: "") })
            {
                var listed = (JObject)Assert.Single((JArray)JObject.Parse(json)["Results"]!);
                Assert.Equal(uid, (string)listed["SmartContractUID"]!);
                Assert.Equal(copy.Id, (long)listed["Id"]!);
            }
            Assert.NotEqual("null", await sc.GetSingleSmartContract(uid));
            Assert.Equal(uid, (string)JObject.Parse(await sc.GetSmartContractData(uid))["SmartContractMain"]!["SmartContractUID"]!);
            var transfer = JArray.Parse(await new VerifiedXCore.Controllers.TXV1Controller().GetNFTTransferData(uid, "xSomeoneElse", "NA"));
            Assert.Equal(uid, (string)transfer[0]["ContractUID"]!);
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
            var samples = 0;
            var running = 0;
            using var stop = new CancellationTokenSource();
            using var sampling = new ManualResetEventSlim(false);
            var sampler = Task.Factory.StartNew(() =>
            {
                // Back-to-back full collections can leave the reader almost no time to advance.
                // Give it a turn between collections, on a separate thread from the sampler.
                while (!stop.IsCancellationRequested)
                {
                    peak = Math.Max(peak, GC.GetTotalMemory(true));
                    if (Volatile.Read(ref running) == 1) Interlocked.Increment(ref samples);
                    sampling.Set();
                    if (stop.Token.WaitHandle.WaitOne(2)) break;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            T result;
            try
            {
                Assert.True(sampling.Wait(TimeSpan.FromSeconds(30)), "the sampler did not start");
                Volatile.Write(ref running, 1);
                result = await run();
            }
            finally
            {
                Volatile.Write(ref running, 0);
                stop.Cancel();
                await sampler;
            }
            // Count only samples taken during the pass, each after a full collection.
            Assert.True(samples >= 8, $"only {samples} samples while it ran");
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
            Assert.Equal(new[] { b }, (await NFTSearchUtility.Search("whale sea")).Select(x => x.SmartContractUID));
            Assert.Empty(await NFTSearchUtility.Search("zebra"));
        }

        private static async Task<JObject> ReadWalletJson(Microsoft.AspNetCore.Mvc.ControllerBase api, Func<Task> write)
        {
            using var output = new MemoryStream();
            api.ControllerContext.HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            api.Response.Body = output;
            await write();
            return JObject.Parse(Encoding.UTF8.GetString(output.ToArray()));
        }

        private static Task<JObject> ReadAllBalances()
        {
            var api = new VerifiedXCore.Controllers.V2Controller();
            return ReadWalletJson(api, () => api.GetBalances());
        }

        [Fact]
        public async Task TheV1WalletList_CutsOldRecordsBeforeTheStartPass_AndContinuesById()
        {
            LocalOwner();
            var db = TokenizedBitcoin.GetDb()!;
            var ids = Enumerable.Range(0, 67).Select(_ => NewUid()).ToArray();
            foreach (var uid in ids)
                db.Insert(new TokenizedBitcoin
                {
                    SmartContractUID = uid, RBXAddress = _owner, DepositAddress = "tb1qfixture",
                    TokenName = new string('N', 500), TokenDescription = new string('D', 500), Balance = 5M, IsPublished = true
                });

            var api = new VerifiedXCore.Bitcoin.Controllers.BTCV2Controller();
            var complete = await ReadWalletJson(api, () => api.GetTokenizedBTCList());
            Assert.Equal(ids, complete["TokenizedList"]!["Result"]!.Select(r => (string)r["SmartContractUID"]!));
            Assert.False(api.Response.Headers.ContainsKey("X-Next"));
            var answer = await ReadWalletJson(api, () => api.GetTokenizedBTCList(0));
            var first = (JArray)answer["TokenizedList"]!["Result"]!;
            Assert.Equal(64, first.Count);
            Assert.Equal(ids.Take(64), first.Select(r => (string)r["SmartContractUID"]!));
            Assert.All(first, r =>
            {
                Assert.Equal(128, ((string)r["TokenName"]!).Length);
                Assert.Equal(128, ((string)r["TokenDescription"]!).Length);
                Assert.Equal(5M, (decimal)r["Balance"]!);
                Assert.True((bool)r["IsPublished"]!);
            });
            Assert.Equal(500, db.FindAll().First().TokenName.Length);
            var after = long.Parse(api.Response.Headers["X-Next"].ToString());
            var last = await ReadWalletJson(api, () => api.GetTokenizedBTCList(after));
            Assert.Equal(ids.Skip(64), last["TokenizedList"]!["Result"]!.Select(r => (string)r["SmartContractUID"]!));
            Assert.False(api.Response.Headers.ContainsKey("X-Next"));
        }

        [Fact]
        public void TheWalletNftList_CutsDisplayTextsAndKeepsIdsInOrder()
        {
            LocalOwner();
            var names = new string('N', 800);
            var ids = Enumerable.Range(0, 67).Select(_ => NewUid()).ToArray();
            foreach (var uid in ids)
            {
                State(uid, Plain(uid));
                SmartContractMain.SmartContractData.GetSCs().Insert(new SmartContractMain
                    { SmartContractUID = uid, Name = names, Description = names, MinterName = names, MinterAddress = Minter });
            }
            var api = new VerifiedXCore.Controllers.WalletController();
            api.ControllerContext.HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            var response = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(api.GetNFTs(_owner, 0));
            var first = JArray.FromObject(response.Value!);
            Assert.Equal(64, first.Count);
            Assert.Equal(ids.Take(64), first.Select(r => (string)r["scUID"]!));
            Assert.All(first, r =>
            {
                Assert.Equal(128, ((string)r["name"]!).Length);
                Assert.Equal(128, ((string)r["description"]!).Length);
                Assert.Equal(128, ((string)r["minterName"]!).Length);
            });
            var after = long.Parse(api.Response.Headers["X-Next"].ToString());
            api.Response.Headers.Clear();
            var last = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(api.GetNFTs(_owner, after));
            Assert.Equal(ids.Skip(64), JArray.FromObject(last.Value!).Select(r => (string)r["scUID"]!));
            Assert.False(api.Response.Headers.ContainsKey("X-Next"));
        }

        [Fact]
        public void WalletNftPagesResumeByIdWithoutReadingTheEarlierPages()
        {
            const long start = 4_500_000_000L;
            var rows = Enumerable.Range(1, 194).Select(i => new SmartContractStateTrei
            {
                Id = start + i, SmartContractUID = "wallet" + i, ContractData = "c",
                OwnerAddress = i == 64 ? _owner.ToUpperInvariant() : _owner,
                LastModifiedHeight = 200 - i
            }).ToList();
            SmartContractStateTrei.GetSCST().InsertBulk(rows);
            var expected = rows.Where(r => r.OwnerAddress == _owner).Select(r => r.Id).ToList();
            var got = new List<long>();
            var previous = ChangeOrder.RowReadForTests;
            var reads = 0;
            ChangeOrder.RowReadForTests = () => reads++;
            try
            {
                long? after = 0;
                for (var page = 0; page < 3; page++)
                {
                    var result = SmartContractStateTrei.GetSmartContractsOwnedByAddress(_owner, after!.Value, out after).ToList();
                    Assert.Equal(64, result.Count);
                    got.AddRange(result.Select(r => r.Id));
                    Assert.Equal(got[^1], after);
                }
                reads = 0;
                var last = SmartContractStateTrei.GetSmartContractsOwnedByAddress(_owner, after!.Value, out var next);
                got.Add(Assert.Single(last).Id);
                Assert.Null(next);
                Assert.Equal(expected, got);
                // The inclusive range can return the cursor and the final row, then the final row once more.
                Assert.InRange(reads, 1, 3);
            }
            finally { ChangeOrder.RowReadForTests = previous; }
        }

        [Fact]
        public async Task TheWalletBalanceList_LimitsTheTokenNameAndIncludesItsDecimals()
        {
            LocalOwner();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner, Balance = 1M, Nonce = 0 });
            var uid = NewUid();
            var body = VbtcTestContracts.TokenContractData(uid, Minter, 1_000, decimals: 3, tokenName: new string('T', 512));
            State(uid, body);
            SmartContractMain.SmartContractData.GetSCs().Insert(SmartContractMain.GenerateSmartContractInMemory(body));

            var api = new VerifiedXCore.Controllers.V2Controller();
            var answer = await ReadWalletJson(api, () => api.GetBalances());
            var token = answer.SelectTokens("$..TokenAccounts[*]").Single(t => (string)t["SmartContractUID"]! == uid);
            Assert.Equal(LedgerIntegrityRules.MaxTokenNameLength, ((string)token["TokenName"]!).Length);
            Assert.Equal("FXT", (string)token["TokenTicker"]!);
            Assert.Equal(3, (int)token["DecimalPlaces"]!);
        }

        [Fact]
        public async Task TheWalletBalanceScans_ReadTheNextRecordAfterWaitingForTheFirst()
        {
            LocalOwner();
            var tokens = TokenizedBitcoin.GetDb()!;
            var vaults = VBTCContractV2.GetDb();
            var a = NewUid();
            var b = NewUid();
            foreach (var uid in new[] { a, b })
            {
                tokens.Insert(new TokenizedBitcoin { SmartContractUID = uid, RBXAddress = _owner, DepositAddress = "tb1qfixture", Balance = 1M });
                vaults.Insert(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = _owner, DepositAddress = "tb1qfixture", Balance = 1M });
            }
            var first = new List<decimal>();
            await VerifiedXCore.Bitcoin.Bitcoin.CheckTokenizedAddresses(async record =>
            {
                first.Add(record.Balance);
                if (record.SmartContractUID != a) return;
                await Task.Yield();
                var changed = tokens.FindOne(x => x.SmartContractUID == b);
                changed.Balance = 2M;
                tokens.Update(changed);
            });
            Assert.Equal(new[] { 1M, 2M }, first);

            var second = new List<decimal>();
            await VerifiedXCore.Bitcoin.Services.VBTCService.ScanVBTCV2Balances(async record =>
            {
                second.Add(record.Balance);
                if (record.SmartContractUID == a)
                {
                    await Task.Yield();
                    var changed = vaults.FindOne(x => x.SmartContractUID == b);
                    changed.Balance = 3M;
                    vaults.Update(changed);
                }
                return record.Balance;
            });
            Assert.Equal(new[] { 1M, 3M }, second);
        }

        [Fact]
        public async Task TheWalletStart_BoundsTheRecordOfAPendingRecipient()
        {
            LocalOwner();
            var uid = NewUid();
            var owner = AnotherAddress();
            State(uid, VbtcTestContracts.VaultContractData(uid, owner, "tb1qfixture"), owner);
            var state = SmartContractStateTrei.GetSmartContractState(uid)!;
            state.NextOwner = _owner;
            SmartContractStateTrei.GetSCST().UpdateSafe(state);
            var vaults = VBTCContractV2.GetDb();
            vaults.Insert(new VBTCContractV2
            {
                SmartContractUID = uid, OwnerAddress = owner, DepositAddress = "tb1qfixture", DKGProof = "legacy",
                ValidatorAddressesSnapshot = new List<string> { "first", "first", "second" }
            });

            await StartupService.UpdateSCOwnership();

            var row = Assert.Single(vaults.FindAll());
            Assert.Equal(owner, row.OwnerAddress);
            Assert.Null(row.DKGProof);
            Assert.Equal(new[] { "first", "second" }, row.ValidatorAddressesSnapshot);
        }

        [Fact]
        public void TheWalletMenu_ListsOnlyPublishedTokensStillWaitingForAnAddress()
        {
            var db = TokenizedBitcoin.GetDb()!;
            var uid = NewUid();
            db.Insert(new TokenizedBitcoin { SmartContractUID = uid, IsPublished = true, RBXAddress = _owner, TokenName = new string('n', 150) });
            db.Insert(new TokenizedBitcoin { SmartContractUID = NewUid(), RBXAddress = _owner });
            db.Insert(new TokenizedBitcoin { SmartContractUID = NewUid(), IsPublished = true, RBXAddress = _owner, DepositAddress = "has one" });
            var row = Assert.Single(TokenizedBitcoin.PublishedWithoutAddress());
            Assert.Equal(uid, row.SmartContractUID);
            Assert.Equal(TokenizedBitcoin.MaxRecordedNameChars, row.TokenName.Length);
        }

        [Fact]
        public void TheWalletScans_CloseTheirReadBetweenRows_AndStopAtTheOriginalEnd()
        {
            var db = TokenizedBitcoin.GetDb();
            var vaults = VBTCContractV2.GetDb();
            var ids = Enumerable.Range(0, 69).Select(_ => NewUid()).ToArray();
            foreach (var uid in ids)
            {
                db.Insert(new TokenizedBitcoin { SmartContractUID = uid, RBXAddress = _owner, DepositAddress = "tb1qfixture", TokenName = "Not for the scan", Balance = 3M });
                vaults.Insert(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = _owner, DKGProof = "not used" });
            }

            var seen = new List<string>();
            foreach (var record in TokenizedBitcoin.Deposits(db))
            {
                Assert.Null(record.TokenName);
                Assert.Equal(3M, record.Balance);
                seen.Add(record.SmartContractUID);
                if (seen.Count == 1)
                    db.Insert(new TokenizedBitcoin { SmartContractUID = NewUid(), RBXAddress = _owner, DepositAddress = "later" });
                Assert.True(db.Delete(record.Id));
            }
            Assert.Equal(ids, seen);
            Assert.Equal("later", Assert.Single(db.FindAll()).DepositAddress);

            seen.Clear();
            foreach (var uid in VBTCContractV2.ContractUids())
            {
                seen.Add(uid);
                if (seen.Count == 1) vaults.Insert(new VBTCContractV2 { SmartContractUID = NewUid(), OwnerAddress = _owner });
                var row = vaults.FindOne(x => x.SmartContractUID == uid);
                Assert.True(vaults.Delete(row.Id));
            }
            Assert.Equal(ids, seen);
            Assert.Single(vaults.FindAll());
        }

        [Fact]
        public void TheWalletScan_WritesOnlyTheBalanceOfTheSameDeposit()
        {
            var vaults = VBTCContractV2.GetDb();
            var uid = NewUid();
            var id = vaults.Insert(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = _owner, DepositAddress = "first" });
            var scanned = vaults.FindById(id);
            var now = vaults.FindById(id);
            now.OwnerAddress = "other";
            now.RequiredThreshold = 7;
            vaults.Update(now);
            scanned.Balance = 3M;
            VBTCContractV2.SaveScannedBalance(scanned);
            now = vaults.FindById(id);
            Assert.Equal(3M, now.Balance);
            Assert.Equal("other", now.OwnerAddress);
            Assert.Equal(7, now.RequiredThreshold);
            now.DepositAddress = "second";
            vaults.Update(now);
            scanned.Balance = 5M;
            VBTCContractV2.SaveScannedBalance(scanned);
            Assert.Equal(3M, vaults.FindById(id).Balance);
        }

        [Fact]
        public async Task TheWalletBalanceList_ContinuesPastNonTokensAndDoesNotRepeatRealHoldings()
        {
            LocalOwner();
            var ids = Enumerable.Range(0, 66).Select(_ => NewUid()).ToArray();
            var holdings = ids.Select((uid, i) => new TokenAccount
            {
                SmartContractUID = uid, TokenName = new string('n', 240), TokenTicker = new string('t', 40),
                Balance = i + 1, LockedBalance = 2M, DecimalPlaces = 3
            }).ToList();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner, Balance = 1M, Nonce = 0, TokenAccounts = holdings });
            var copies = SmartContractMain.SmartContractData.GetSCs();
            for (var i = 0; i < 65; i++)
                copies.Insert(new SmartContractMain { SmartContractUID = NewUid(), Name = "plain" });
            var extra = NewUid();
            foreach (var uid in new[] { ids[0], extra })
            {
                var body = VbtcTestContracts.TokenContractData(uid, Minter, 1_000, decimals: 3, tokenName: "Fixture Token");
                State(uid, body);
                copies.Insert(SmartContractMain.GenerateSmartContractInMemory(body));
            }

            var complete = (await ReadAllBalances()).SelectTokens("$..TokenAccounts[*]").ToList();
            Assert.Equal(ids.Append(extra), complete.Select(t => (string)t["SmartContractUID"]!));
            long after = 0;
            var all = new List<JToken>();
            for (var i = 0; i < 4; i++)
            {
                var api = new VerifiedXCore.Controllers.V2Controller();
                var response = await ReadWalletJson(api, () => api.GetBalances(after));
                var page = response.SelectTokens("$..TokenAccounts[*]").ToList();
                if (i == 0)
                {
                    Assert.Equal(ids.Length, page.Count);
                    // A holding added after the first answer must not shift the continuation over wallet copies.
                    var account = StateData.GetSpecificAccountStateTrei(_owner)!;
                    account.TokenAccounts.Insert(0, new TokenAccount { SmartContractUID = NewUid(), Balance = 4M });
                    StateData.GetAccountStateTrei().UpdateSafe(account);
                }
                all.AddRange(page);
                if (!api.Response.Headers.TryGetValue("X-Next", out var next)) break;
                Assert.NotEqual(after, long.Parse(next.ToString()));
                after = long.Parse(next.ToString());
                Assert.True(i < 3);
            }
            Assert.Equal(ids.Append(extra), all.Select(t => (string)t["SmartContractUID"]!));
            Assert.Equal(1M, (decimal)all[0]["Balance"]!);
            Assert.Equal(2M, (decimal)all[0]["LockedBalance"]!);
            Assert.Equal(3, (int)all[0]["DecimalPlaces"]!);
            Assert.Equal(0M, (decimal)all[^1]["Balance"]!);
            Assert.Equal(LedgerIntegrityRules.MaxTokenNameLength, ((string)all[0]["TokenName"]!).Length);
            Assert.Equal(LedgerIntegrityRules.MaxTokenTickerLength, ((string)all[0]["TokenTicker"]!).Length);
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

            var answer = await ReadAllBalances();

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

        // ── V1 records of contracts whose next owner is here ──────────────────────────────────────────────────────

        /// <summary>A contract an outsider owns whose next owner is an address here (a manual sale, a reserve account's send).</summary>
        private void NextOwnerHere(string uid, string body) =>
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = Minter, OwnerAddress = "xSomeoneElse", NextOwner = _owner, IsLocked = true, Nonce = 0,
            });

        /// <summary>
        /// The catch-up keeps a V1 record for a contract whose next owner is here under the chain's id and within the size of a
        /// copy of its code: one whose code gives another id at each date and computes its texts leaves none, at any catch-up;
        /// an ordinary V1 contract leaves one, under its id.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACatchUp_KeepsV1RecordsOfContractsComingHere_UnderTheChainsId_WithinTheSizeOfACopy(bool computed)
        {
            LocalOwner();
            var dates = new[] { DateTime.UtcNow.AddSeconds(2), DateTime.UtcNow.AddSeconds(4) };
            var uid = NewUid();
            string body;
            if (computed)
            {
                var source = Source(IdFromTheClock(uid, dates, v1: true));
                const string written = "let Description = \"test fixture\"";
                Assert.Contains(written, source);
                body = Pack(source.Replace(written, Computed("Description", 9)));
            }
            else body = VbtcTestContracts.BuildContractData(uid, Minter, new List<SmartContractFeatures> { V1Feature() });
            NextOwnerHere(uid, body);

            await BringInLine(_owner, uid);
            foreach (var date in dates)
            {
                await Until(date.AddMilliseconds(300));
                await BringInLine(_owner, uid);
            }

            var records = TokenizedBitcoin.GetDb()!.FindAll().ToList();
            if (computed)
            {
                Assert.Empty(records);
                AssertKeepsNoTexts(Assert.Single(Copies()), uid);
                return;
            }
            Assert.Equal(uid, Assert.Single(records).SmartContractUID);
            // The pass over V1 records drops the copy of one whose owner is not here (its next owner aside), as before.
            Assert.All(Copies(), c => Assert.Equal(uid, c.SmartContractUID));
        }

        // ── The source written beside a copy ────────────────────────────────────────────────────────────────────

        private string SourceFile(string uid) => Path.Combine(_tempRoot, Globals.IsTestNet ? "RBXTest" : "RBX", Globals.IsTestNet ? "SmartContractsTestNet" : "SmartContracts", uid.Replace(':', '_') + ".trlm");

        private static async Task<bool> Eventually(Func<bool> condition)
        {
            for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
            return condition();
        }

        /// <summary>
        /// A contract this wallet adds (it asks for it), sent away (its copy goes at the next pass) and added again leaves one
        /// source text: it goes with its copy and is written in place. A contract it is only sent writes none.
        /// </summary>
        [Fact]
        public async Task AContractAddedAgainAndAgain_LeavesOneSourceText_ThatGoesWithItsCopy()
        {
            LocalOwner();
            var uid = NewUid();
            var body = Plain(uid, "sent back and forth");
            var file = SourceFile(uid);
            long? length = null;
            State(uid, body);
            for (var round = 0; round < 3; round++)
            {
                var owned = SmartContractStateTrei.GetSmartContractState(uid)!;
                owned.OwnerAddress = _owner;
                SmartContractStateTrei.UpdateSmartContract(owned);
                Assert.True((bool)JObject.Parse(await new VerifiedXCore.Controllers.SCV1Controller().AddNFTDataFromNetwork(uid))["Success"]!);
                Assert.True(await Eventually(() => File.Exists(file) && new FileInfo(file).Length > 0), file); // written behind the save
                await Task.Delay(100);
                length ??= new FileInfo(file).Length;
                Assert.Equal(length, new FileInfo(file).Length);

                // Called back: the owner is someone else again, and the pass every start and catch-up makes drops the copy.
                var state = SmartContractStateTrei.GetSmartContractState(uid)!;
                state.OwnerAddress = "xSomeoneElse";
                SmartContractStateTrei.UpdateSmartContract(state);
                await StartupService.UpdateSCOwnership();
                Assert.Empty(Copies());
                Assert.False(File.Exists(file));
            }
        }

        // ── A refused copy is not read again ────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task CopiesRefusedOnce_AreNotReadAgain_ByTheNextRestoreOrCatchUp()
        {
            LocalOwner();
            var bodies = new HashSet<string>();
            for (var i = 0; i < 20; i++)
            {
                var uid = NewUid();
                var body = ComputedDescription(uid);
                State(uid, body);
                bodies.Add(body);
            }
            var reads = 0;
            SmartContractMain.DecompileForTests = text => { if (bodies.Contains(text)) Interlocked.Increment(ref reads); };
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await AccountData.RestoreSmartContractsForAddress(_owner);
                var firstMs = clock.ElapsedMilliseconds;
                var first = reads;
                Assert.True(first >= bodies.Count);
                clock.Restart();
                await AccountData.RestoreSmartContractsForAddress(_owner, onlyMissing: true);
                var againMs = clock.ElapsedMilliseconds;
                await BringInLine(_owner, NewUid());
                _out.WriteLine($"{bodies.Count} contracts refused: the first restore {firstMs} ms, {first} reads; the next {againMs} ms, {reads - first} reads");
                Assert.Equal(first, reads);
                Assert.Equal(bodies.Count, Copies().Count(c => (bool)(typeof(SmartContractMain).GetProperty("TextsOnChain")?.GetValue(c) ?? false)));
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        // ── What the copies of contracts sent here take together ────────────────────────────────────────────────

        private static void SetReceivedBudget(long bytes) =>
            typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.SetValue(null, bytes);

        private static bool KeepsNoTexts(SmartContractMain copy) => (bool)(typeof(SmartContractMain).GetProperty("TextsOnChain")?.GetValue(copy) ?? false);

        private static long? ReceivedBytes(SmartContractMain copy) => (long?)typeof(SmartContractMain).GetProperty("ReceivedTextBytes")?.GetValue(copy);

        /// <summary>
        /// Past the budget for copies of contracts this wallet was sent, the oldest of them keep no texts (they stay listed and
        /// transferable), the newest keep theirs, and one the wallet asked for keeps its texts and is not counted.
        /// </summary>
        [Fact]
        public async Task CopiesOfContractsSentHere_TakeNoMoreThanTheirBudgetTogether_TheOldestKeepNoTexts()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(1L << 20);
            try
            {
                LocalOwner();
                var asked = NewUid();
                State(asked, Collection(asked, 5_000));
                Assert.True((bool)JObject.Parse(await new VerifiedXCore.Controllers.SCV1Controller().AddNFTDataFromNetwork(asked))["Success"]!);
                var sent = new List<string>();
                for (var i = 0; i < 8; i++)
                {
                    var uid = NewUid();
                    var body = Collection(uid, 5_000);
                    State(uid, body);
                    await Receive(Transfer(_owner, uid, body));
                    sent.Add(uid);
                }

                var copies = Copies().ToDictionary(c => c.SmartContractUID);
                var kept = copies.Values.Sum(c => ReceivedBytes(c) ?? 0);
                _out.WriteLine($"copies of contracts sent here take {kept:N0} bytes together; {sent.Count(u => KeepsNoTexts(copies[u]))} keep no texts");
                Assert.True(kept <= 1L << 20, $"{kept}");
                var measured = copies.Values.Where(c => ReceivedBytes(c) != null).Sum(Stored); // as measured here, not only as counted
                Assert.True(Math.Abs(measured - kept) <= kept / 100, $"{measured} against {kept}");
                AssertKeepsNoTexts(copies[sent[0]], sent[0]);
                Assert.False(KeepsNoTexts(copies[sent[1]])); // only what the newest needed, and a sixty-fourth, was made free
                Assert.False(KeepsNoTexts(copies[sent[^1]]));
                Assert.True(Stored(copies[sent[^1]]) > 100_000);
                Assert.False(KeepsNoTexts(copies[asked]));
                Assert.Null(ReceivedBytes(copies[asked]));

                // Still listed, all nine.
                var listed = JObject.Parse(await new VerifiedXCore.Controllers.SCV1Controller().GetAllSmartContracts(pageNumber: 1, excludeToken: false, tokensOnly: false, search: ""));
                Assert.Equal(9, (int)listed["Count"]!);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>
        /// A counted copy that a catch-up gives the chain's larger evolve states is counted at its new size, and room is made for
        /// it: what the counted copies take together stays within the budget.
        /// </summary>
        [Fact]
        public async Task ACountedCopyGrownByACatchUp_IsCountedAtItsNewSize_AndTheBudgetHolds()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(512 * 1024);
            try
            {
                LocalOwner();
                var uids = new List<string>();
                for (var i = 0; i < 12; i++)
                {
                    var uid = NewUid();
                    var small = Evolving(uid, "second");
                    State(uid, small);
                    await Receive(Transfer(_owner, uid, small));
                    uids.Add(uid);
                }
                Assert.True(Copies().Sum(c => ReceivedBytes(c) ?? 0) < 64 * 1024);

                // The minter evolves each to states of tens of thousands of characters (an Evolve() carries any body).
                foreach (var uid in uids)
                {
                    var state = SmartContractStateTrei.GetSmartContractState(uid)!;
                    state.ContractData = Evolving(uid, Prose(60_000, uid.GetHashCode()));
                    SmartContractStateTrei.UpdateSmartContract(state);
                    await BringInLine(_owner, uid);
                }

                var copies = Copies();
                var counted = copies.Sum(c => ReceivedBytes(c) ?? 0);
                var stored = copies.Where(c => !KeepsNoTexts(c)).Sum(Stored);
                _out.WriteLine($"counted {counted:N0} bytes, the copies with texts take {stored:N0}; {copies.Count(KeepsNoTexts)} keep no texts");
                Assert.True(counted <= 512 * 1024, $"{counted}");
                Assert.True(Math.Abs(stored - counted) < 4_096, $"{stored} against {counted}");
                Assert.Contains(copies, KeepsNoTexts);
                Assert.Equal(12, copies.Count);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>
        /// A copy of a vault this wallet did not create, received or restored, counts like any copy sent here, and after a flood it
        /// keeps no texts. Its honest owner loses nothing: the vault's record stays, the wallet lists it, and a funded ownership
        /// transfer is signed, judged in full and taken, carrying the vault's stored code (its routes read the vault from the chain).
        /// </summary>
        [Theory]
        [InlineData("received transfer")]
        [InlineData("restore")]
        public async Task AVaultsCopy_CountsLikeAnyOther_AndItsOwnersRoutesWorkAfterAFlood(string route)
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            var priorDefault = Globals.VBTCDefaultAssetOnly;
            SetReceivedBudget(200_000);
            Globals.VBTCDefaultAssetOnly = true; // no beacons: the ownership transfer is built at once
            try
            {
                Globals.PathAuditRulesHeight = 0;
                var owner = FundedAddressHere();
                var vaultUid = NewUid();
                var vault = VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qfixture");
                State(vaultUid, vault, owner.Address);
                if (route == "restore") await AccountData.RestoreSmartContractsForAddress(owner.Address);
                else await Receive(Transfer(owner.Address, vaultUid, vault));
                Assert.NotNull(ReceivedBytes(Assert.Single(Copies(), c => c.SmartContractUID == vaultUid))); // counted
                for (var i = 0; i < 4; i++)
                {
                    var uid = NewUid();
                    var body = Collection(uid, 5_000);
                    State(uid, body, owner.Address);
                    await Receive(Transfer(owner.Address, uid, body));
                }

                var copy = Assert.Single(Copies(), c => c.SmartContractUID == vaultUid);
                Assert.True(KeepsNoTexts(copy)); // the oldest, past the budget
                Assert.True(Copies().Sum(c => ReceivedBytes(c) ?? 0) <= 200_000);
                // The vault's record, the wallet's lists and the backfill.
                Assert.Equal("tb1qfixture", VBTCContractV2.GetContract(vaultUid)?.DepositAddress);
                await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();
                Assert.Equal("tb1qfixture", VBTCContractV2.GetContract(vaultUid)?.DepositAddress);
                Assert.Contains(vaultUid, JsonConvert.SerializeObject(VerifiedXCore.BrowserWalletServices.WalletVbtcService.GetVBTCContracts(owner.Address, out _)));
                Assert.Contains(vaultUid, JsonConvert.SerializeObject(VerifiedXCore.BrowserWalletServices.WalletVfxService.GetNFTs(owner.Address)));
                // Its ownership transfer.
                var balance = AccountData.GetSingleAccount(owner.Address)!.Balance;
                Assert.Contains("\"Success\":true", await VerifiedXCore.Bitcoin.Services.VBTCService.TransferOwnership(vaultUid, AnotherAddress()));
                Assert.True(await Eventually(() => TransactionData.GetAll().FindAll().Any(t => t.FromAddress == owner.Address)), "no transfer was built");
                var tx = TransactionData.GetAll().FindAll().Single(t => t.FromAddress == owner.Address);
                Assert.Equal(TransactionStatus.Pending, tx.TransactionStatus);
                Assert.Equal(vault, (string)JArray.Parse(tx.Data!)[0]["Data"]!);
                // The wallet records the outgoing amount and fee as debits before it updates the account.
                var debited = balance + tx.Amount + tx.Fee;
                Assert.True(debited < balance);
                Assert.True(await Eventually(() => AccountData.GetSingleAccount(owner.Address)?.Balance == debited),
                    "the owner balance did not reflect the pending transfer");
            }
            finally
            {
                SetReceivedBudget(prior);
                Globals.VBTCDefaultAssetOnly = priorDefault;
            }
        }

        /// <summary>
        /// A copy without texts has a fixed most size: code that lists the Token feature hundreds of times (past its copy's limit by
        /// those alone) leaves a copy that keeps one token entry and a few kilobytes at the most.
        /// </summary>
        [Fact]
        public async Task ACopyWithoutTexts_KeepsOneTokenEntry_AndAFixedMostSize()
        {
            LocalOwner();
            var uid = NewUid();
            var source = Source(VbtcTestContracts.TokenContractData(uid, Minter, 1_000, tokenName: new string('t', 500)));
            var features = source.Split('\n').First(l => l.StartsWith("let Features = ", StringComparison.Ordinal)).TrimEnd('\r');
            var body = Pack(source.Replace(features, "let Features = \"" + string.Join(":", Enumerable.Repeat("13", 200)) + "\""));
            var read = SmartContractMain.GenerateSmartContractInMemory(body);
            Assert.True(read.Features!.Count(f => f.FeatureName == FeatureName.Token) > 100, $"{read.Features!.Count}");
            Assert.True(Stored(read) > LimitFor(body), $"{Stored(read)} of {LimitFor(body)}"); // past its copy's limit by its token entries alone
            State(uid, body);

            await Receive(Transfer(_owner, uid, body));

            var copy = Assert.Single(Copies());
            AssertKeepsNoTexts(copy, uid);
            Assert.True((copy.Features?.Count ?? 0) <= 1);
            Assert.True(Stored(copy) <= 4_096, $"{Stored(copy)}");
        }

        /// <summary>
        /// A contract whose code names its sender as minter at the mint and an address of this wallet afterwards is no contract
        /// of this wallet's: the chain's record names the sender. Its copy is counted, received, restored or brought in by a
        /// catch-up, and keeps no texts when the budget is used up; the start pass leaves the count as it is.
        /// </summary>
        [Fact]
        public async Task AContractWhoseCodeNamesAnAddressHereAsMinterLater_IsCountedLikeAnyCopySentHere()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(100_000);
            try
            {
                LocalOwner();
                var at = DateTime.UtcNow.AddSeconds(1);
                string MinterLater(string uid)
                {
                    var source = Source(Collection(uid, 2_000));
                    var written = $"let MinterAddress = \"{Minter}\"";
                    Assert.Contains(written, source);
                    return Pack(source.Replace(written, $"var minterNow = \"{Minter}\"\r\nif(dateProc(\"{at.Ticks}\") == true)\r\n{{\r\n   minterNow = \"{_owner}\"\r\n}}\r\nlet MinterAddress = minterNow"));
                }
                var (received, restored, caughtUp) = (NewUid(), NewUid(), NewUid());
                foreach (var uid in new[] { received, restored, caughtUp })
                {
                    Assert.Equal(Minter, SmartContractMain.GenerateSmartContractInMemory(MinterLater(uid)).MinterAddress); // at the mint: the sender
                    State(uid, MinterLater(uid)); // the chain's record names the sender as minter
                }
                await Until(at.AddMilliseconds(300));
                Assert.Equal(_owner, SmartContractMain.GenerateSmartContractInMemory(MinterLater(received)).MinterAddress); // now: an address here

                await Receive(Transfer(_owner, received, MinterLater(received)));
                Assert.NotNull(ReceivedBytes(Assert.Single(Copies(), c => c.SmartContractUID == received)));
                await AccountData.RestoreSmartContractsForAddress(_owner, onlyMissing: true); // brings in the other two, as a catch-up does
                SmartContractMain.SmartContractData.DeleteSmartContract(caughtUp);
                await BringInLine(_owner, caughtUp);
                await StartupService.UpdateSCOwnership();

                var copies = Copies().ToDictionary(c => c.SmartContractUID);
                Assert.Equal(3, copies.Count);
                Assert.All(new[] { received, restored, caughtUp }, uid => Assert.True(ReceivedBytes(copies[uid]) != null || KeepsNoTexts(copies[uid]), uid)); // counted, or past the budget
                Assert.Contains(copies.Values, KeepsNoTexts); // three of about 60 KB do not fit 100 KB together
                Assert.True(copies.Values.Sum(c => ReceivedBytes(c) ?? 0) <= 100_000);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>
        /// The copies of vaults sent here whose texts were cut are counted, so they can be kept without texts too: cut vault copies
        /// that fill the budget give way to a later copy (the oldest is reduced), they do not hold the budget for good.
        /// </summary>
        [Fact]
        public async Task CutVaultCopiesThatFillTheBudget_GiveWayToALaterCopy()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            try
            {
                Globals.PathAuditRulesHeight = 0;
                LocalOwner();
                string CutVault(string uid) => Pack(Source(VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture")).Replace("let Name = \"vBTC\"", $"let Name = \"{new string('v', 320_000)}\""));
                var vaults = new List<string>();
                long each = 0;
                for (var i = 0; i < 3; i++)
                {
                    var uid = NewUid();
                    State(uid, CutVault(uid));
                    if (i == 0)
                    {
                        await Receive(Transfer(_owner, uid, CutVault(uid)));
                        var first = Assert.Single(Copies());
                        Assert.Equal(1_024, first.Name.Length); // cut
                        each = ReceivedBytes(first) ?? 0;
                        Assert.True(each > 0, "a cut vault's copy is counted");
                        SetReceivedBudget(each * 3 + 100); // three cut vaults fill it
                    }
                    else await Receive(Transfer(_owner, uid, CutVault(uid)));
                    vaults.Add(uid);
                }
                var later = NewUid();
                State(later, Plain(later, "a later ordinary copy"));
                await Receive(Transfer(_owner, later, Plain(later, "a later ordinary copy")));

                var copies = Copies().ToDictionary(c => c.SmartContractUID);
                Assert.False(KeepsNoTexts(copies[later])); // the later copy keeps its texts
                Assert.Null(ReceivedBytes(copies[vaults[0]])); // the oldest cut vault gave way: it counts nothing now
                Assert.Empty(copies[vaults[0]].Description ?? "");
                Assert.True(Stored(copies[later]) < each, $"{Stored(copies[later])} against {each}"); // it needs the room a vault took
                Assert.True(copies.Values.Sum(c => ReceivedBytes(c) ?? 0) <= each * 3 + 100);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>
        /// A holder of a V1 balance whose copy is kept without its texts (no room for it) still gets the V1 record, read from the
        /// chain's contract.
        /// </summary>
        [Fact]
        public async Task AV1BalanceHolder_WhoseCopyKeepsNoTexts_StillGetsTheRecord()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(1); // no room for any counted copy: every copy sent here keeps no texts
            try
            {
                Globals.VbtcV1RetirementHeight = 50;
                LocalOwner();
                var held = NewUid();
                var state = new SmartContractStateTrei { SmartContractUID = held, ContractData = VbtcTestContracts.BuildContractData(held, Minter, new List<SmartContractFeatures> { V1Feature() }), MinterAddress = Minter, OwnerAddress = "xSomeoneElse", IsLocked = false, Nonce = 0 };
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xSomeoneElse", Amount = 1M });
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "xSomeoneElse", ToAddress = _owner, Amount = 0.25M });
                SmartContractStateTrei.SaveSmartContract(state);

                await AccountData.RestoreSmartContractsForAddress(_owner);

                Assert.True(KeepsNoTexts(Assert.Single(Copies())));
                var record = Assert.Single(TokenizedBitcoin.GetDb()!.FindAll().ToList());
                Assert.Equal(held, record.SmartContractUID);
                Assert.False(string.IsNullOrEmpty(record.DepositAddress));
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>A draft made here and not minted yet is never removed by the start pass, whatever the length of its id.</summary>
        [Fact]
        public async Task TheStartPass_KeepsADraftMadeHere_WhateverItsIdsLength()
        {
            LocalOwner();
            var draft = SmartContractMain.GenerateSmartContractInMemory(Plain(NewUid()));
            draft.SmartContractUID = new string('d', 2_000); // a draft's id is written by its maker, not read from the chain
            draft.IsPublished = false;
            draft.MinterAddress = _owner;
            SmartContractMain.SmartContractData.GetSCs().Insert(draft);

            await StartupService.UpdateSCOwnership();

            Assert.Equal(draft.SmartContractUID, Assert.Single(Copies()).SmartContractUID);
        }

        /// <summary>
        /// An account that holds V1 vBTC, restored after the V1 retirement, keeps the V1 record of the contract it holds a balance
        /// in (its frozen balance is shown); no record is made for a V1 contract it holds nothing of.
        /// </summary>
        [Fact]
        public async Task ARestoreAfterTheV1Retirement_KeepsTheRecordOfAV1BalanceHeld_AndNoOther()
        {
            Globals.VbtcV1RetirementHeight = 50; // past it (the fixture's tip is 100)
            LocalOwner();
            var held = NewUid();
            var state = new SmartContractStateTrei { SmartContractUID = held, ContractData = VbtcTestContracts.BuildContractData(held, Minter, new List<SmartContractFeatures> { V1Feature() }), MinterAddress = Minter, OwnerAddress = "xSomeoneElse", IsLocked = false, Nonce = 0 };
            VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xSomeoneElse", Amount = 1M });
            VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "xSomeoneElse", ToAddress = _owner, Amount = 0.25M });
            SmartContractStateTrei.SaveSmartContract(state);
            var owned = NewUid();
            State(owned, VbtcTestContracts.BuildContractData(owned, Minter, new List<SmartContractFeatures> { V1Feature() })); // owned, no balance

            await AccountData.RestoreSmartContractsForAddress(_owner);

            var records = TokenizedBitcoin.GetDb()!.FindAll().ToList();
            Assert.Equal(held, Assert.Single(records).SmartContractUID);
        }

        /// <summary>
        /// A contract that names a vault's feature, with a description its code computes, and a function that reads the clock: no
        /// vault to the chain (a vault's code must read the same at every time), so an ordinary contract to it.
        /// </summary>
        private static string FakeVault(string uid)
        {
            var source = Source(VbtcTestContracts.BuildContractData(uid, Minter, new List<SmartContractFeatures>
            {
                new()
                {
                    FeatureName = FeatureName.TokenizationV2,
                    FeatureFeatures = new TokenizationV2Feature
                    {
                        AssetName = "vBTC", AssetTicker = "vBTC", DepositAddress = "tb1qfake", Version = 2,
                        ValidatorAddressesSnapshot = new List<string> { "xV1", "xV2", "xV3" }, FrostGroupPublicKey = "02" + new string('a', 64),
                        RequiredThreshold = 51, DKGProof = "proof", ProofBlockHeight = 1, CeremonyId = uid, ImageBase = "default",
                    },
                },
            }, name: "vBTC", description: "PLACEHOLDER"));
            const string written = "let Description = \"PLACEHOLDER\"";
            Assert.Contains(written, source);
            return Pack(source.Replace(written, Computed("Description", 5)) + "\r\nfunction Later() : bool\r\n{\r\n   return dateProc(\"638000000000000000\")\r\n}\r\n");
        }

        /// <summary>
        /// Copies of contracts that name a vault's feature but are no vault to the chain (their code reads the clock), restored
        /// here, are counted like any copy sent here and leave their texts first when they are the oldest: what the counted
        /// copies take stays within the budget, and the newest honest copy keeps its texts.
        /// </summary>
        [Fact]
        public async Task CopiesThatNameAVaultsFeatureButAreNoVault_AreCountedAndLeaveTheirTextsFirst()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(200_000);
            try
            {
                Globals.PathAuditRulesHeight = 0;
                LocalOwner();
                var fakes = new List<string>();
                for (var i = 0; i < 4; i++)
                {
                    var uid = NewUid();
                    var fake = FakeVault(uid);
                    Assert.Null(VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(uid, fake));
                    var fakeRead = SmartContractMain.GenerateSmartContractInMemory(fake);
                    Assert.Contains(fakeRead.Features!, f => f.FeatureName == FeatureName.TokenizationV2);
                    Assert.True(Stored(fakeRead) <= LimitFor(fake), $"{Stored(fakeRead)} of {LimitFor(fake)}");
                    State(uid, fake);
                    fakes.Add(uid);
                }
                await AccountData.RestoreSmartContractsForAddress(_owner, onlyMissing: true); // as each catch-up does: the reader that keeps the vault's feature
                var honest = new List<string>();
                for (var i = 0; i < 2; i++)
                {
                    var uid = NewUid();
                    var body = Collection(uid, 2_000);
                    State(uid, body);
                    await Receive(Transfer(_owner, uid, body));
                    honest.Add(uid);
                }

                var copies = Copies().ToDictionary(c => c.SmartContractUID);
                var counted = copies.Values.Sum(c => ReceivedBytes(c) ?? 0);
                _out.WriteLine($"counted {counted:N0}; fakes without texts {fakes.Count(u => KeepsNoTexts(copies[u]))} of {fakes.Count}");
                Assert.True(counted <= 200_000, $"{counted}");
                Assert.All(fakes, u => Assert.True(ReceivedBytes(copies[u]) != null || KeepsNoTexts(copies[u]), u)); // each counted, or past
                Assert.True(KeepsNoTexts(copies[fakes[0]]));
                Assert.False(KeepsNoTexts(copies[honest[^1]]));
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>A copy sent here that cannot fit the budget even once every other counted copy keeps no texts keeps none either.</summary>
        [Fact]
        public async Task ACopySentHereThatCannotFitTheBudget_KeepsNoTexts()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(100_000);
            try
            {
                var uid = NewUid();
                var body = Collection(uid, 5_000); // 136 KB
                State(uid, body);
                await Receive(Transfer(_owner, uid, body));

                AssertKeepsNoTexts(Assert.Single(Copies()), uid);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>
        /// A copy kept before the budget existed (no count) of a contract only sent here is counted from its first rewrite, so a
        /// catch-up's larger states cannot grow it past the budget; one the wallet asked for is not counted.
        /// </summary>
        [Fact]
        public async Task AnUncountedCopy_IsCountedFromItsFirstRewrite_UnlessTheWalletAskedForIt()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(200_000);
            try
            {
                LocalOwner();
                var legacy = new List<string>();
                for (var i = 0; i < 4; i++)
                {
                    var uid = NewUid();
                    State(uid, Evolving(uid, "second"));
                    var copy = SmartContractMain.GenerateSmartContractInMemory(Evolving(uid, "second"));
                    copy.IsPublished = true;
                    SmartContractMain.SmartContractData.GetSCs().Insert(copy); // as a build before the budget kept it: no count
                    legacy.Add(uid);
                }
                var asked = NewUid();
                State(asked, Evolving(asked, "second"));
                Assert.True((bool)JObject.Parse(await new VerifiedXCore.Controllers.SCV1Controller().AddNFTDataFromNetwork(asked))["Success"]!);

                foreach (var uid in legacy.Append(asked))
                {
                    var state = SmartContractStateTrei.GetSmartContractState(uid)!;
                    state.ContractData = Evolving(uid, Prose(60_000, uid.GetHashCode()));
                    SmartContractStateTrei.UpdateSmartContract(state);
                    await BringInLine(_owner, uid);
                }

                var copies = Copies().ToDictionary(c => c.SmartContractUID);
                var counted = copies.Values.Sum(c => ReceivedBytes(c) ?? 0);
                var withTexts = legacy.Where(u => !KeepsNoTexts(copies[u])).Sum(u => Stored(copies[u]));
                _out.WriteLine($"counted {counted:N0}; the legacy copies with texts take {withTexts:N0}");
                Assert.True(counted <= 200_000, $"{counted}");
                Assert.True(withTexts <= 200_000, $"{withTexts}");
                Assert.All(legacy, u => Assert.True(ReceivedBytes(copies[u]) != null || KeepsNoTexts(copies[u]), u));
                Assert.Null(ReceivedBytes(copies[asked]));
                Assert.False(KeepsNoTexts(copies[asked]));
                Assert.Contains(copies[asked].Features!, f => f.FeatureName == FeatureName.Evolving);
                Assert.True(Stored(copies[asked]) > 60_000, $"{Stored(copies[asked])}"); // it took the chain's larger states
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>Where the chain's code of a copy without texts cannot be read, its transfer is refused with a message to try again, not sent naming one asset.</summary>
        [Fact]
        public async Task ACopyWithoutTexts_WhoseCodeCannotBeRead_IsRefusedATransfer_ToBeTriedAgain()
        {
            var uid = NewUid();
            var body = ComputedDescription(uid);
            State(uid, body);
            await Receive(Transfer(_owner, uid, body));
            var stub = Assert.Single(Copies());
            AssertKeepsNoTexts(stub, uid);
            var state = SmartContractStateTrei.GetSmartContractState(uid)!;
            state.ContractData = "not a contract body";
            SmartContractStateTrei.UpdateSmartContract(state);

            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => NFTAssetFileUtility.GetAssetListFromSmartContract(stub));
            Assert.Contains("try again", refused.Message);
        }

        /// <summary>
        /// From the V1 retirement height the wallet makes no V1 record for a contract it receives or restores; below it one is made,
        /// and a copy that then loses its texts takes its V1 record with it.
        /// </summary>
        [Fact]
        public async Task V1Records_AreNotMadeFromRetirement_AndGoWithTheirCopysTexts()
        {
            LocalOwner();
            // Below the height (the fixture's): a record is made, and goes when the copy keeps no texts.
            var before = NewUid();
            var v1 = VbtcTestContracts.BuildContractData(before, Minter, new List<SmartContractFeatures> { V1Feature() });
            State(before, v1);
            await Receive(Transfer(_owner, before, v1));
            Assert.Equal(before, Assert.Single(TokenizedBitcoin.GetDb()!.FindAll().ToList()).SmartContractUID);
            typeof(SmartContractMain.SmartContractData).GetMethod("KeepWithoutTexts", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, new object[] { SmartContractMain.SmartContractData.GetSmartContract(before)! });
            Assert.Empty(TokenizedBitcoin.GetDb()!.FindAll());

            // From the height: none, received or restored.
            Globals.VbtcV1RetirementHeight = 50;
            var received = NewUid();
            var receivedBody = VbtcTestContracts.BuildContractData(received, Minter, new List<SmartContractFeatures> { V1Feature() });
            State(received, receivedBody);
            await Receive(Transfer(_owner, received, receivedBody));
            var restored = NewUid();
            State(restored, VbtcTestContracts.BuildContractData(restored, Minter, new List<SmartContractFeatures> { V1Feature() }));
            await AccountData.RestoreSmartContractsForAddress(_owner);
            await BringInLine(_owner, restored);

            Assert.Empty(TokenizedBitcoin.GetDb()!.FindAll());
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(received));
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(restored));
        }

        /// <summary>
        /// A vault whose copy here lacks the vault's feature (or keeps no texts) and has no record gets its record from the chain at
        /// the next catch-up, for an owner here and for a next owner here.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACatchUp_MakesAVaultsMissingRecord_ThoughItsCopyLacksTheFeature(bool nextOwner)
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var vault = VbtcTestContracts.VaultContractData(uid, Minter, "tb1qfixture");
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = vault, MinterAddress = Minter, OwnerAddress = nextOwner ? "xRBXsomereserve" : _owner,
                NextOwner = nextOwner ? _owner : null, IsLocked = nextOwner, Nonce = 0,
            });
            var partial = SmartContractMain.GenerateSmartContractInMemory(vault);
            partial.Features = new List<SmartContractFeatures>(); // as a copy read from a transfer's code is
            SmartContractMain.SmartContractData.SaveSmartContract(partial, null);
            Assert.Null(VBTCContractV2.GetContract(uid));

            await BringInLine(_owner, uid);

            Assert.Equal("tb1qfixture", VBTCContractV2.GetContract(uid)?.DepositAddress);
        }

        /// <summary>A copy read before it was left without its texts, written back afterwards, stays without them and is not counted again.</summary>
        [Fact]
        public async Task ACopyWrittenBackAfterItLostItsTexts_StaysWithoutThem()
        {
            LocalOwner();
            var uid = NewUid();
            var body = Collection(uid, 2_000);
            State(uid, body);
            await Receive(Transfer(_owner, uid, body));
            var readEarlier = Assert.Single(Copies());
            Assert.False(KeepsNoTexts(readEarlier));
            typeof(SmartContractMain.SmartContractData).GetMethod("KeepWithoutTexts", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, new object[] { SmartContractMain.SmartContractData.GetSmartContract(uid)! });

            SmartContractMain.SmartContractData.UpdateSmartContract(readEarlier); // as an evolve that read the copy before would

            var copy = Assert.Single(Copies());
            Assert.True(KeepsNoTexts(copy));
            Assert.Null(ReceivedBytes(copy));
            var total = (long)typeof(SmartContractMain.SmartContractData).GetMethod("ReceivedTotal", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
            Assert.Equal(0, total);
        }

        /// <summary>
        /// The owner's transfer of a vault whose copy has its texts cut carries the vault's stored code byte for byte, which is the
        /// only body a vault's transfer may carry (LedgerIntegrityRules.VaultCodeUnchanged).
        /// </summary>
        [Fact]
        public async Task TheTransferOfAVaultWhoseCopyIsCut_CarriesItsStoredCodeExactly()
        {
            var priorDefault = Globals.VBTCDefaultAssetOnly;
            Globals.VBTCDefaultAssetOnly = true; // no beacons: the transfer is built at once
            try
            {
                Globals.PathAuditRulesHeight = 0;
                LocalOwner();
                var uid = NewUid();
                var source = Source(VbtcTestContracts.VaultContractData(uid, Minter, "tb1qfixture"));
                var vault = Pack(source.Replace("let Name = \"vBTC\"", Computed("Name", 9)));
                State(uid, vault);
                await AccountData.RestoreSmartContractsForAddress(_owner);
                var copy = Assert.Single(Copies());
                Assert.Equal(1_024, copy.Name.Length);
                Assert.NotNull(VBTCContractV2.GetContract(uid));

                var answer = await VerifiedXCore.Bitcoin.Services.VBTCService.TransferOwnership(uid, "xSomeoneElse");
                Assert.Contains("\"Success\":true", answer);
                Assert.True(await Eventually(() => TransactionData.GetAll().FindAll().Any(t => t.FromAddress == _owner)), "no transfer was built");

                var tx = TransactionData.GetAll().FindAll().Single(t => t.FromAddress == _owner); // no balance: kept as failed, after it was built
                Assert.Equal(vault, (string)JArray.Parse(tx.Data!)[0]["Data"]!);
                Assert.Null(LedgerIntegrityRules.VaultCodeUnchanged(tx));
            }
            finally { Globals.VBTCDefaultAssetOnly = priorDefault; }
        }

        /// <summary>
        /// With funds, the owner's transfer of a vault whose copy is cut is signed, judged in full (VerifyTX) and taken: pending,
        /// carrying the vault's stored code exactly.
        /// </summary>
        [Fact]
        public async Task TheFundedTransferOfAVaultWhoseCopyIsCut_IsTaken_CarryingItsStoredCode()
        {
            var priorDefault = Globals.VBTCDefaultAssetOnly;
            Globals.VBTCDefaultAssetOnly = true;
            try
            {
                Globals.PathAuditRulesHeight = 0;
                var owner = FundedAddressHere();
                var uid = NewUid();
                var source = Source(VbtcTestContracts.VaultContractData(uid, Minter, "tb1qfixture"));
                var vault = Pack(source.Replace("let Name = \"vBTC\"", Computed("Name", 9)));
                State(uid, vault, owner.Address);
                await AccountData.RestoreSmartContractsForAddress(owner.Address);
                Assert.Equal(1_024, Assert.Single(Copies()).Name.Length);

                var balance = AccountData.GetSingleAccount(owner.Address)!.Balance;
                Assert.Contains("\"Success\":true", await VerifiedXCore.Bitcoin.Services.VBTCService.TransferOwnership(uid, AnotherAddress()));
                Assert.True(await Eventually(() => TransactionData.GetAll().FindAll().Any(t => t.FromAddress == owner.Address)), "no transfer was built");

                var tx = TransactionData.GetAll().FindAll().Single(t => t.FromAddress == owner.Address);
                Assert.Equal(TransactionStatus.Pending, tx.TransactionStatus);
                Assert.Equal(vault, (string)JArray.Parse(tx.Data!)[0]["Data"]!);
                // The wallet records the outgoing amount and fee as debits before it updates the account.
                var debited = balance + tx.Amount + tx.Fee;
                Assert.True(debited < balance);
                Assert.True(await Eventually(() => AccountData.GetSingleAccount(owner.Address)?.Balance == debited),
                    "the owner balance did not reflect the pending transfer");
            }
            finally { Globals.VBTCDefaultAssetOnly = priorDefault; }
        }

        /// <summary>With funds, the ordinary transfer of a collection whose copy keeps no texts is taken, carrying the chain's code.</summary>
        [Fact]
        public async Task TheFundedTransferOfACollectionWithoutTexts_IsTaken_CarryingTheChainsCode()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(100_000);
            try
            {
                var owner = FundedAddressHere();
                var uid = NewUid();
                var body = Collection(uid, 5_000);
                State(uid, body, owner.Address);
                await Receive(Transfer(owner.Address, uid, body)); // past the budget: kept without texts
                var stub = Assert.Single(Copies());
                Assert.True(KeepsNoTexts(stub));
                Assert.Equal(26, (await NFTAssetFileUtility.GetAssetListFromSmartContract(stub)).Count);

                await SmartContractService.TransferSmartContract(stub, AnotherAddress(), null);

                var tx = Assert.Single(TransactionData.GetAll().FindAll().ToList(), t => t.FromAddress == owner.Address);
                Assert.Equal(TransactionStatus.Pending, tx.TransactionStatus);
                Assert.Equal(body, (string)JArray.Parse(tx.Data!)[0]["Data"]!);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>A restore and the wallet's work saving the same missing copy at once insert it once and count it once.</summary>
        [Fact]
        public async Task TwoSavesOfTheSameMissingCopyAtOnce_InsertItOnce_AndCountItOnce()
        {
            for (var round = 0; round < 10; round++)
            {
                var uid = NewUid();
                var body = Collection(uid, 2_000);
                State(uid, body);
                var reads = Enumerable.Range(0, 4).Select(_ => SmartContractMain.GenerateSmartContractInMemory(body)).ToList();
                typeof(SmartContractMain.SmartContractData).GetMethod("ReceivedTotal", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null); // the total is kept from here
                await Task.WhenAll(reads.Select(read => Task.Run(() => SmartContractMain.SmartContractData.SaveReadCopy(read, uid, body))));

                var copies = Copies().Where(c => c.SmartContractUID == uid).ToList();
                Assert.Single(copies);
                var total = (long)typeof(SmartContractMain.SmartContractData).GetMethod("ReceivedTotal", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
                typeof(SmartContractMain.SmartContractData).GetMethod("ForgetReceivedTotal", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
                var fromTheStore = (long)typeof(SmartContractMain.SmartContractData).GetMethod("ReceivedTotal", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
                Assert.Equal(fromTheStore, total);
            }
        }

        /// <summary>An explicit restore makes a vault's missing record although the wallet holds a copy without the vault's feature.</summary>
        [Fact]
        public async Task AnExplicitRestore_MakesAVaultsMissingRecord_ThoughItsCopyLacksTheFeature()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var vault = VbtcTestContracts.VaultContractData(uid, Minter, "tb1qfixture");
            State(uid, vault);
            var partial = SmartContractMain.GenerateSmartContractInMemory(vault);
            partial.Features = null; // as a copy made from a received transfer's code is (it does not read the vault's feature)
            SmartContractMain.SmartContractData.SaveSmartContract(partial, null);
            Assert.Null(VBTCContractV2.GetContract(uid));

            await AccountData.RestoreSmartContractsForAddress(_owner);

            Assert.Equal("tb1qfixture", VBTCContractV2.GetContract(uid)?.DepositAddress);
        }

        /// <summary>A copy that keeps no texts gives a transfer the checksums of all its contract's assets, as its whole copy did.</summary>
        [Fact]
        public async Task ACopyWithoutTexts_GivesTheChecksumsOfAllItsContractsAssets()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(200_000);
            try
            {
                LocalOwner();
                var uid = NewUid();
                var body = Collection(uid, 5_000);
                State(uid, body);
                await Receive(Transfer(_owner, uid, body));
                foreach (var name in await NFTAssetFileUtility.GetAssetListFromSmartContract(Assert.Single(Copies())))
                {
                    Assert.True(NFTAssetFileUtility.TryResolveAssetPath(name, uid, false, out var path), name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllTextAsync(path, "asset " + name);
                }
                var whole = await MD5Utility.GetMD5FromSmartContract(Assert.Single(Copies()));
                for (var i = 0; i < 2; i++)
                {
                    var other = NewUid();
                    State(other, Collection(other, 5_000));
                    await Receive(Transfer(_owner, other, Collection(other, 5_000)));
                }
                var stub = Assert.Single(Copies(), c => c.SmartContractUID == uid);
                Assert.True(KeepsNoTexts(stub));

                var checksums = await MD5Utility.GetMD5FromSmartContract(stub);

                Assert.Equal(26, checksums.Split("<>").Length);
                Assert.Equal(whole, checksums);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>A copy that keeps no texts names all its contract's assets to a transfer, from the chain's code.</summary>
        [Fact]
        public async Task ACopyWithoutTexts_NamesAllItsContractsAssets()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(200_000);
            try
            {
                LocalOwner();
                var uid = NewUid();
                var body = Collection(uid, 5_000);
                State(uid, body);
                await Receive(Transfer(_owner, uid, body));
                var full = await NFTAssetFileUtility.GetAssetListFromSmartContract(Assert.Single(Copies()));
                for (var i = 0; i < 2; i++)
                {
                    var other = NewUid();
                    State(other, Collection(other, 5_000));
                    await Receive(Transfer(_owner, other, Collection(other, 5_000)));
                }
                var stub = Assert.Single(Copies(), c => c.SmartContractUID == uid);
                Assert.True(KeepsNoTexts(stub));

                var named = await NFTAssetFileUtility.GetAssetListFromSmartContract(stub);

                Assert.Equal(26, full.Count);
                Assert.Equal(full, named);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>
        /// A copy that keeps no texts is transferred with the chain's own code (the ordinary route), not code written from the
        /// copy, so the transfer never cuts the contract's texts on the chain.
        /// </summary>
        [Fact]
        public async Task ATransferOfACopyWithoutTexts_CarriesTheChainsCode()
        {
            LocalOwner();
            var uid = NewUid();
            var body = ComputedDescription(uid);
            State(uid, body);
            await Receive(Transfer(_owner, uid, body));
            var copy = Assert.Single(Copies());
            AssertKeepsNoTexts(copy, uid);

            await SmartContractService.TransferSmartContract(copy, "xSomeoneElse", null); // no balance: kept as a failed transaction

            var tx = Assert.Single(TransactionData.GetAll().FindAll().ToList(), t => t.FromAddress == _owner);
            Assert.Equal(body, (string)JArray.Parse(tx.Data!)[0]["Data"]!);
        }

        // ── What an earlier build left ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Copies and V1 records an earlier build kept under ids their code computed, longer than any id the chain can hold a
        /// contract under, go at the next start pass; a copy owned here stays.
        /// </summary>
        [Fact]
        public async Task TheStartPass_RemovesCopiesAndV1RecordsUnderIdsNoContractCanHave_AndKeepsTheRest()
        {
            LocalOwner();
            var kept = NewUid();
            State(kept, Plain(kept));
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(Plain(kept)), null);
            const int legacy = 8;
            for (var i = 0; i < legacy; i++)
            {
                var computedId = new string((char)('a' + i), 2_031_616);
                var copy = SmartContractMain.GenerateSmartContractInMemory(Plain(NewUid()));
                copy.SmartContractUID = computedId;
                SmartContractMain.SmartContractData.GetSCs().Insert(copy); // as an earlier build kept it
                TokenizedBitcoin.GetDb()!.Insert(new TokenizedBitcoin { SmartContractUID = computedId, RBXAddress = _owner, DepositAddress = "tb1qfixture", TokenName = "v1", TokenDescription = "v1" });
            }
            Assert.Equal(legacy + 1, SmartContractMain.SmartContractData.GetSCs().FindAll().Count()); // read once: the store's page cache is warm
            Assert.Equal(legacy, TokenizedBitcoin.GetDb()!.FindAll().Count());

            // The first pass, which removes them, holds them one at a time: all 16 ids would take 65 MB.
            var (first, _) = await HeldWhile(async () => { await StartupService.UpdateSCOwnership(); return 0; });
            _out.WriteLine($"the first pass held at most {first / 1e6:N0} MB");
            Assert.True(first < 24_000_000, $"{first}");

            Assert.Equal(kept, Assert.Single(Copies()).SmartContractUID);
            Assert.Empty(TokenizedBitcoin.GetDb()!.FindAll());
            await StartupService.UpdateSCOwnership(); // the next pass finds none of them
            Assert.Equal(kept, Assert.Single(Copies()).SmartContractUID);
        }

        /// <summary>A token's copy that keeps no texts still shows the token, with its name, ticker and decimals, in the balances.</summary>
        [Fact]
        public async Task ATokensCopyWithoutTexts_StillShowsInTheBalances()
        {
            LocalOwner();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner, Balance = 1M, Nonce = 0 });
            var uid = NewUid();
            var body = VbtcTestContracts.TokenContractData(uid, Minter, 1_000, decimals: 3, tokenName: "Fixture Token");
            State(uid, body);
            var copy = SmartContractMain.GenerateSmartContractInMemory(body);
            SmartContractMain.SmartContractData.SaveSmartContract(copy, null);
            typeof(SmartContractMain.SmartContractData).GetMethod("KeepWithoutTexts", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, new object[] { SmartContractMain.SmartContractData.GetSmartContract(uid)! });
            Assert.True(KeepsNoTexts(Assert.Single(Copies())));

            var answer = await ReadAllBalances();

            var token = answer.SelectTokens("$..TokenAccounts[*]").Single(t => (string)t["SmartContractUID"]! == uid);
            Assert.Equal("Fixture Token", (string)token["TokenName"]!);
            Assert.Equal("FXT", (string)token["TokenTicker"]!);
            Assert.Equal(3, (int)token["DecimalPlaces"]!);
        }

        /// <summary>Adding an NFT named with another spelling of its id keeps the copy under the chain's own spelling.</summary>
        [Fact]
        public async Task AddingAnNftByAnotherSpellingOfItsId_KeepsItUnderTheChainsId()
        {
            LocalOwner();
            var uid = NewUid();
            State(uid, Plain(uid));
            if (SmartContractStateTrei.GetSmartContractState(uid.ToUpperInvariant()) == null) return; // the store tells spellings apart here: nothing to show

            var answer = JObject.Parse(await new VerifiedXCore.Controllers.SCV1Controller().AddNFTDataFromNetwork(uid.ToUpperInvariant()));

            Assert.True((bool)answer["Success"]!, answer.ToString());
            Assert.Equal(uid, Assert.Single(Copies()).SmartContractUID);
        }

        // ── A vault's record keeps what has a bound ──────────────────────────────────────────────────────────────

        private static readonly string[] Holders = { "xHolderD", "xHolderB", "xHolderA", "xHolderC" }; // not in sorted order

        /// <summary>
        /// A vault whose code names its four validators again and again (the list doubled <paramref name="doublings"/> times) and,
        /// with <paramref name="proofDoublings"/>, a proof of about that many kilobytes.
        /// </summary>
        private static string PaddedVault(string uid, int doublings, int proofDoublings = 0)
        {
            var source = Source(VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture", snapshot: Holders, dkgProof: "proof"));
            var list = $"   var validators = \"{string.Join(",", Holders)}\"";
            Assert.Contains(list, source);
            source = source.Replace(list, list + "\r\n" + string.Concat(Enumerable.Repeat("   validators = validators + \",\" + validators\r\n", doublings)));
            if (proofDoublings > 0)
            {
                const string proof = "   var proof = \"proof\"";
                Assert.Contains(proof, source);
                source = source.Replace(proof, $"   var proof = \"{new string('p', 1_024)}\"\r\n" + string.Concat(Enumerable.Repeat("   proof = proof + proof\r\n", proofDoublings)));
            }
            return Pack(source);
        }

        private static long RecordBytes() =>
            DbContext.DB_vBTC.GetCollection(DbContext.RSRV_VBTC_V2_CONTRACTS).FindAll().Sum(d => LiteDB.BsonSerializer.Serialize(d).LongLength);

        [Fact]
        public void AVaultsRecord_KeepsAnHonestListAsItIs_AndARepeatingOneOncePerNameInTheCeremonysOrder()
        {
            Assert.Equal(Holders, VBTCContractV2.RecordedValidators(Holders.ToList()));
            Assert.Equal(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.Canonical(Holders),
                VBTCContractV2.RecordedValidators(Enumerable.Repeat(Holders, 1_000).SelectMany(h => h).ToList()));
            Assert.Empty(VBTCContractV2.RecordedValidators(null));
            var many = Enumerable.Range(0, 2_000).Select(i => $"xHolder{i:D5}").ToList();
            Assert.Equal(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants, VBTCContractV2.RecordedValidators(many).Count);
        }

        /// <summary>
        /// Tokens of 25 vaults (the most one transfer names) whose code repeats their validators' names thousands of times and pads
        /// the key ceremony's proof: the wallet's records keep each name once and no proof, a few hundred bytes a vault. Every
        /// reader sees the vault as an ordinary one: the signers' order, the count of its validators, the backfill (which finds
        /// the record as the chain's vault says, so writes nothing), and the details route, which shows the chain's proof.
        /// </summary>
        [Fact]
        public async Task TwentyFiveVaultsWithRepeatedValidatorsAndPaddedProofs_LeaveRecordsOfTheirCeremonies_AfterOneTransfer()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uids = Enumerable.Range(0, 25).Select(_ => NewUid()).ToList();
            foreach (var uid in uids)
            {
                var state = new SmartContractStateTrei { SmartContractUID = uid, ContractData = PaddedVault(uid, 12, 8), MinterAddress = "xSender", OwnerAddress = "xSender", IsLocked = false, Nonce = 0 };
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xSender", Amount = 1M });
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "xSender", ToAddress = _owner, Amount = 0.00000001M });
                SmartContractStateTrei.SaveSmartContract(state);
            }
            var chain = SmartContractMain.GenerateSmartContractInMemory(PaddedVault(uids[0], 12, 8));
            var chainFeature = (TokenizationV2Feature)chain.Features!.Single(f => f.FeatureName == FeatureName.TokenizationV2).FeatureFeatures;
            Assert.Equal(4 << 12, chainFeature.ValidatorAddressesSnapshot.Count); // 16,384 names in the vault's code
            Assert.True(chainFeature.DKGProof.Length >= 256 * 1_024, $"{chainFeature.DKGProof.Length}");

            var transfer = new Transaction
            {
                Hash = Guid.NewGuid().ToString("N"), FromAddress = "xSender", ToAddress = _owner, Amount = 0, Fee = 0, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = VerifiedXCore.Bitcoin.Services.VBTCService.MultiTransferFunction,
                    Inputs = uids.Select(u => new VBTCV2MultiTransferInput { SCUID = u, Amount = 0.00000001M / 25 }).ToList(),
                }),
            };
            await BlockTransactionValidatorService.ProcessIncomingTransactions(transfer, new Account { Address = _owner }, 500);
            for (var i = 0; i < 600 && WalletContractWork.RunningForTests; i++) await Task.Delay(50);
            WaitForBackgroundSaves();

            var records = VBTCContractV2.GetDb().FindAll().ToList();
            Assert.Equal(25, records.Count);
            var canonical = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.Canonical(Holders);
            Assert.All(records, r =>
            {
                Assert.Equal(canonical, r.ValidatorAddressesSnapshot);
                Assert.Equal(4, r.TotalRegisteredValidators);
                Assert.True(string.IsNullOrEmpty(r.DKGProof));
                Assert.Equal("tb1qfixture", r.DepositAddress);
            });
            var bytes = RecordBytes();
            Assert.True(bytes <= 25 * 2_048, $"{bytes:N0} bytes of records");

            // The signers' order and the vault's count, as an ordinary vault's.
            var fromRecord = VerifiedXCore.Bitcoin.Services.FrostMPCService.GetContractDkgParticipants(uids[0]);
            Assert.Equal(canonical, fromRecord);
            const string package = "{\"verifying_shares\":{\"01\":\"a\",\"02\":\"b\",\"03\":\"c\",\"04\":\"d\"}}";
            var signers = Holders.Take(3).ToList();
            Assert.Equal(VerifiedXCore.Bitcoin.Services.FrostMPCService.ResolveAggregationOrder(null, chainFeature.ValidatorAddressesSnapshot, package, signers, out _),
                VerifiedXCore.Bitcoin.Services.FrostMPCService.ResolveAggregationOrder(null, fromRecord, package, signers, out var source));
            Assert.Equal("contract DKG participants", source);
            // The backfill finds each record as the chain's vault says: nothing is written again.
            var written = 0;
            VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = _ => Interlocked.Increment(ref written);
            try { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); }
            finally { VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = null; }
            Assert.Equal(0, written);
            Assert.Equal(bytes, RecordBytes());
            // The details route shows the vault's proof, read from the chain.
            var details = JObject.Parse(await new VerifiedXCore.Bitcoin.Controllers.VBTCController().GetContractDetails(uids[0]));
            Assert.True((bool)details["Success"]!, details.ToString());
            Assert.Equal(chainFeature.DKGProof, (string)details["Contract"]!["DKGProof"]!);
        }

        [Fact]
        public async Task DetailsWithoutARecord_KeepTheProofAgainAfterItMakesRoomForOthers()
        {
            var uid = NewUid();
            var body = PaddedVault(uid, 2, 8);
            State(uid, body);
            var api = new VerifiedXCore.Bitcoin.Controllers.VBTCController();
            Assert.True(VerifiedXCore.Bitcoin.Services.VBTCChainView.GetVault(uid)!.ProofInShort);
            for (int i = 0; i < 8; i++)
            {
                var other = NewUid();
                State(other, PaddedVault(other, 2, 8));
                Assert.True(VerifiedXCore.Bitcoin.Services.VBTCChainView.GetVault(other)!.ProofInShort);
            }

            var reads = 0;
            SmartContractMain.DecompileForTests = code => { if (code == body) Interlocked.Increment(ref reads); };
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    var details = JObject.Parse(await api.GetContractDetails(uid));
                    Assert.Equal(new string('p', 1024 * 256), (string)details["Contract"]!["DKGProof"]!);
                }
                Assert.Equal(1, reads);
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ADepositAddressAndItsDetails_ReuseTheProofOfTheSameCode(bool local)
        {
            LocalOwner();
            var uid = NewUid();
            var body = PaddedVault(uid, 2, 8);
            State(uid, body);
            var api = new VerifiedXCore.Bitcoin.Controllers.VBTCController();
            if (local) await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body), null, _owner);
            var vault = VerifiedXCore.Bitcoin.Services.VBTCChainView.GetVault(uid)!;
            Assert.True(vault.ProofInShort);
            var reads = 0;
            SmartContractMain.DecompileForTests = code => { if (code == body) Interlocked.Increment(ref reads); };
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    var deposit = JObject.Parse(await api.GetMPCDepositAddress(uid));
                    Assert.True((bool)deposit["Success"]!, (string?)deposit["Message"]);
                    Assert.Equal(vault.Feature.DepositAddress, (string)deposit["DepositAddress"]!);
                    Assert.Equal(new string('p', 1024 * 256), (string)deposit["DKGProof"]!);
                    var details = JObject.Parse(await api.GetContractDetails(uid));
                    Assert.Equal((string)deposit["DKGProof"]!, (string)details["Contract"]!["DKGProof"]!);
                }
                Assert.Equal(0, reads);
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>
        /// A vault whose code repeats its validators and pads its proof is shown alike by a node with a record of it and by one without: the
        /// details and the deposit address with the contract's own proof, and its validators in the order the record keeps them.
        /// </summary>
        [Fact]
        public async Task APaddedVault_IsShownAlikeWithAndWithoutARecordOfIt()
        {
            LocalOwner();
            var uid = NewUid();
            State(uid, PaddedVault(uid, 12, 8));
            var controller = new VerifiedXCore.Bitcoin.Controllers.VBTCController();
            var read = SmartContractMain.GenerateSmartContractInMemory(PaddedVault(uid, 12, 8));
            var onChain = (TokenizationV2Feature)read.Features!.Single(f => f.FeatureName == FeatureName.TokenizationV2).FeatureFeatures;
            var canonical = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.Canonical(Holders);

            async Task Shown(bool record)
            {
                Assert.Equal(record, VBTCContractV2.GetContract(uid) != null);
                var details = JObject.Parse(await controller.GetContractDetails(uid));
                Assert.True((bool)details["Success"]!, details.ToString());
                Assert.Equal(onChain.DKGProof, (string)details["Contract"]!["DKGProof"]!);
                var deposit = JObject.Parse(await controller.GetMPCDepositAddress(uid));
                Assert.True((bool)deposit["Success"]!, deposit.ToString());
                Assert.Equal(onChain.DKGProof, (string)deposit["DKGProof"]!);
                var listed = Assert.Single((JArray)JObject.Parse(await controller.GetContractList())["Contracts"]!);
                Assert.Equal(canonical, listed["ValidatorAddressesSnapshot"]!.ToObject<List<string>>());
            }

            await Shown(record: false);
            await VBTCContractV2.SaveSmartContract(read, null, _owner);
            await Shown(record: true);
            Assert.Equal(canonical, VBTCContractV2.GetContract(uid)!.ValidatorAddressesSnapshot);
        }

        /// <summary>
        /// A vault whose code gives addresses, a key and validator names far longer than any a vault has: its record keeps none of
        /// them, so no text of the code makes the record large, and the backfill finds it as the chain's vault says.
        /// </summary>
        [Fact]
        public async Task AVaultsRecord_KeepsNoAddressKeyOrNameLongerThanAnyAVaultHas()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var longName = "x" + new string('n', 4_000);
            var body = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1q" + new string('d', 20_000), groupKey: "02" + new string('a', 20_000),
                snapshot: Holders.Concat(Enumerable.Range(0, 50).Select(i => longName + i)));
            State(uid, body);

            await Receive(Transfer(_owner, uid, body));

            var record = VBTCContractV2.GetContract(uid)!;
            Assert.Null(record.DepositAddress);
            Assert.Null(record.FrostGroupPublicKey);
            Assert.Equal(Holders, record.ValidatorAddressesSnapshot);
            Assert.True(RecordBytes() < 2_048, $"{RecordBytes():N0} bytes");
            var written = 0;
            VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = _ => Interlocked.Increment(ref written);
            try { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); }
            finally { VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = null; }
            Assert.Equal(0, written);
        }

        /// <summary>
        /// The wallet's list of NFTs leaves vaults out. A vault's copy that keeps no texts names no feature, so the list asks the
        /// chain's contract: the vault stays out, and an NFT whose copy keeps no texts is still listed.
        /// </summary>
        [Fact]
        public async Task TheNftList_LeavesOutAVaultWhoseCopyKeepsNoTexts_AndListsAnNftWhoseCopyKeepsNone()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(1); // every copy sent here keeps no texts
            try
            {
                Globals.PathAuditRulesHeight = 0;
                LocalOwner();
                var (vault, nft) = (NewUid(), NewUid());
                var vaultBody = VbtcTestContracts.VaultContractData(vault, "xSender", "tb1qfixture");
                State(vault, vaultBody);
                State(nft, Plain(nft));
                await Receive(Transfer(_owner, vault, vaultBody));
                await Receive(Transfer(_owner, nft, Plain(nft)));
                Assert.All(Copies(), c => Assert.True(KeepsNoTexts(c), c.SmartContractUID));

                var listed = await new VerifiedXCore.Controllers.SCV1Controller().GetAllSmartContracts(1, false, false, "");
                Assert.Contains(nft, listed);
                Assert.DoesNotContain(vault, listed);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>
        /// When the total is full, one more copy reduces only a few of the oldest: what it needs and a sixty-fourth of the total,
        /// not a tenth of the store at once.
        /// </summary>
        [Fact]
        public async Task OneMoreCopyWhenTheTotalIsFull_ReducesOnlyWhatItNeedsAndALittleMore()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            try
            {
                LocalOwner();
                var first = NewUid();
                State(first, Collection(first, 2_000));
                await Receive(Transfer(_owner, first, Collection(first, 2_000)));
                var size = ReceivedBytes(Assert.Single(Copies()))!.Value;
                SetReceivedBudget(size * 40);
                for (var i = 1; i < 40; i++)
                {
                    var uid = NewUid();
                    State(uid, Collection(uid, 2_000));
                    await Receive(Transfer(_owner, uid, Collection(uid, 2_000)));
                }
                Assert.DoesNotContain(Copies(), KeepsNoTexts); // 40 fill it exactly

                var last = NewUid();
                State(last, Collection(last, 2_000));
                await Receive(Transfer(_owner, last, Collection(last, 2_000)));

                var copies = Copies();
                Assert.False(KeepsNoTexts(copies.Single(c => c.SmartContractUID == last)));
                var reduced = copies.Count(KeepsNoTexts);
                Assert.InRange(reduced, 1, 2); // its own size and a sixty-fourth of the total; a tenth would have been 5
            }
            finally { SetReceivedBudget(prior); }
        }

        private static int BackfillWrites()
        {
            var written = 0;
            VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = _ => Interlocked.Increment(ref written);
            try { VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts().GetAwaiter().GetResult(); }
            finally { VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = null; }
            return written;
        }

        /// <summary>
        /// A record an earlier build wrote with the vault's proof in it loses the proof at the next start (once: the start after
        /// writes nothing), and the details route shows the chain's.
        /// </summary>
        [Fact]
        public async Task ARecordWrittenWithItsProof_LosesItAtTheNextStart_Once()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var body = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture", snapshot: Holders, dkgProof: "theproof");
            State(uid, body);
            await Receive(Transfer(_owner, uid, body));
            var record = VBTCContractV2.GetContract(uid)!;
            Assert.Equal(Holders, record.ValidatorAddressesSnapshot); // an honest list, as the contract names it
            record.DKGProof = "theproof" + new string(' ', 200_000); // as an earlier build kept it, padded
            record.OwnerAddress = new string('o', 300_000); // and an owner the code computed
            VBTCContractV2.GetDb().UpdateSafe(record);

            Assert.Equal(1, BackfillWrites());
            Assert.True(string.IsNullOrEmpty(VBTCContractV2.GetContract(uid)!.DKGProof));
            Assert.Equal(_owner, VBTCContractV2.GetContract(uid)!.OwnerAddress); // the chain's owner, not an empty one
            Assert.Equal(Holders, VBTCContractV2.GetContract(uid)!.ValidatorAddressesSnapshot);
            Assert.True(RecordBytes() < 2_048, $"{RecordBytes():N0} bytes");
            Assert.Equal(0, BackfillWrites());
            var details = JObject.Parse(await new VerifiedXCore.Bitcoin.Controllers.VBTCController().GetContractDetails(uid));
            Assert.Equal("theproof", (string)details["Contract"]!["DKGProof"]!);
        }

        /// <summary>
        /// A vault changes hands between two addresses here while the backfill makes the wallet's record of it: the record names the owner the
        /// state has afterwards, whether the block came before the record was there or after.
        /// </summary>
        [Fact]
        public async Task ARecordMadeWhileItsVaultChangesHands_NamesTheOwnerItHasThen()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var other = FundedAddressHere().Address;
            var uid = NewUid();
            State(uid, VbtcTestContracts.VaultContractData(uid, Minter, "tb1qfixture", snapshot: Holders, dkgProof: "theproof"));

            var changed = 0;
            VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = id =>
            {
                if (id != uid || Interlocked.Exchange(ref changed, 1) != 0) return;
                Assert.Null(VBTCContractV2.GetContract(uid));
                var state = SmartContractStateTrei.GetSmartContractState(uid)!;
                state.OwnerAddress = other; // as a block that moves it writes it: there is no record to bring along yet
                SmartContractStateTrei.UpdateSmartContract(state);
            };
            try { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); }
            finally { VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = null; }

            Assert.Equal(1, changed);
            Assert.Equal(other, VBTCContractV2.GetContract(uid)!.OwnerAddress);
        }

        /// <summary>
        /// A record an earlier build left with the vault's owner before a sale or a recovery is shown with the state's owner, and names it
        /// from the next start on, with everything else it holds. The record of a vault this node made or expects is not written from the
        /// chain: who made the vault there is compared with it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARecordWithAnEarlierOwner_IsShownWithTheStates_AndNamesItFromTheNextStart(bool madeHere)
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            State(uid, VbtcTestContracts.VaultContractData(uid, Minter, "tb1qfixture", snapshot: Holders, dkgProof: "theproof"));
            VBTCContractV2.GetDb().InsertSafe(new VBTCContractV2
            {
                SmartContractUID = uid, OwnerAddress = "xOwnerBefore", DepositAddress = "tb1qfixture", Balance = 2M, ValidatorAddressesSnapshot = Holders.ToList(),
                CreateTxHash = madeHere ? "created" : null, ActiveWithdrawalRequestHash = "request",
            });

            var details = JObject.Parse(await new VerifiedXCore.Bitcoin.Controllers.VBTCController().GetContractDetails(uid));
            Assert.Equal(_owner, (string)details["Contract"]!["OwnerAddress"]!);
            Assert.Equal("xOwnerBefore", VBTCContractV2.GetContract(uid)!.OwnerAddress); // shown, not written

            await StartupService.UpdateSCOwnership();
            var record = VBTCContractV2.GetContract(uid)!;
            Assert.Equal(madeHere ? "xOwnerBefore" : _owner, record.OwnerAddress);
            Assert.Equal((2M, "request"), (record.Balance, record.ActiveWithdrawalRequestHash));
        }

        /// <summary>
        /// Bringing an old record to its bounded form never writes its owner back from the read it started from: an owner set by
        /// a transfer of the vault between that read and the write stays.
        /// </summary>
        [Fact]
        public async Task BoundingAnOldRecord_LeavesAnOwnerSetMeanwhile()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var body = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture", snapshot: Holders, dkgProof: "theproof");
            State(uid, body);
            await Receive(Transfer(_owner, uid, body));
            var record = VBTCContractV2.GetContract(uid)!;
            record.DKGProof = "theproof" + new string(' ', 10_000); // an earlier build's record: brought to its form at start
            record.OwnerAddress = "xOwnerBefore";
            VBTCContractV2.GetDb().UpdateSafe(record);

            VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = id =>
            {
                var now = VBTCContractV2.GetContract(id)!;
                now.OwnerAddress = "xOwnerAfterTheTransfer"; // as an ownership transfer writes it
                VBTCContractV2.GetDb().UpdateSafe(now);
            };
            try { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); }
            finally { VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = null; }

            var after = VBTCContractV2.GetContract(uid)!;
            Assert.True(string.IsNullOrEmpty(after.DKGProof));
            Assert.Equal("xOwnerAfterTheTransfer", after.OwnerAddress);
        }

        /// <summary>
        /// A record of a vault this wallet made (its creating transaction is there), written by an earlier build from a list that
        /// repeats names: the start brings it to each name once and drops its proof, once, and the next start neither writes nor
        /// finds it different from the chain's vault.
        /// </summary>
        [Fact]
        public async Task AnOwnRecordThatRepeatsNames_IsBoundedOnce_AndThenMatchesTheChain()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var repeated = Enumerable.Repeat(Holders, 200).SelectMany(h => h).ToList();
            var body = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture", snapshot: repeated, dkgProof: "theproof");
            State(uid, body);
            await Receive(Transfer(_owner, uid, body));
            var record = VBTCContractV2.GetContract(uid)!;
            record.ValidatorAddressesSnapshot = repeated; // as an earlier build kept it
            record.DKGProof = "theproof";
            record.CreateTxHash = "made here";
            VBTCContractV2.GetDb().UpdateSafe(record);

            Assert.Equal(1, BackfillWrites()); // the bounding only: no attempt to fill it again from the chain's vault
            var bounded = VBTCContractV2.GetContract(uid)!;
            Assert.Equal(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.Canonical(Holders), bounded.ValidatorAddressesSnapshot);
            Assert.True(string.IsNullOrEmpty(bounded.DKGProof));
            Assert.Equal("made here", bounded.CreateTxHash); // nothing else of the record changes
            Assert.Equal(0, BackfillWrites()); // nor at the next start: no attempt, so no "differs from the chain's vault" line
        }

        /// <summary>
        /// A V1 contract whose code gives a deposit address, name and description far longer than any: the record of a balance held
        /// here keeps no such address and cuts the name and description, whichever writer makes it.
        /// </summary>
        [Fact]
        public async Task AV1Record_KeepsNoOverlongAddress_AndCutsItsTexts()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(1); // the copy keeps no texts: the record is read from the chain (ForV1Record)
            try
            {
                Globals.VbtcV1RetirementHeight = 50;
                LocalOwner();
                var held = NewUid();
                var feature = new SmartContractFeatures
                {
                    FeatureName = FeatureName.Tokenization,
                    FeatureFeatures = JObject.FromObject(new TokenizationFeature { AssetName = "v1", AssetTicker = "v1", DepositAddress = "tb1q" + new string('d', 20_000), PublicKeyProofs = "p", ImageBase = "default" }),
                };
                var state = new SmartContractStateTrei { SmartContractUID = held, ContractData = VbtcTestContracts.BuildContractData(held, Minter, new List<SmartContractFeatures> { feature }, name: new string('N', 5_000)), MinterAddress = Minter, OwnerAddress = "xSomeoneElse", IsLocked = false, Nonce = 0 };
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xSomeoneElse", Amount = 1M });
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "xSomeoneElse", ToAddress = _owner, Amount = 0.25M });
                SmartContractStateTrei.SaveSmartContract(state);

                await AccountData.RestoreSmartContractsForAddress(_owner);

                var record = Assert.Single(TokenizedBitcoin.GetDb()!.FindAll().ToList());
                Assert.Null(record.DepositAddress);
                Assert.True((record.TokenName?.Length ?? 0) <= TokenizedBitcoin.MaxRecordedNameChars);
                Assert.Equal(_owner, record.RBXAddress);
                // The other writer, the same rule.
                var direct = TokenizedBitcoin.NewRecord(new SmartContractMain { SmartContractUID = held, Name = new string('N', 5_000), Description = new string('D', 5_000), MinterAddress = new string('m', 5_000) },
                    new TokenizationFeature { DepositAddress = new string('d', 5_000) }, null);
                Assert.Null(direct.DepositAddress);
                Assert.Null(direct.RBXAddress);
                Assert.Equal(TokenizedBitcoin.MaxRecordedNameChars, direct.TokenName.Length);
                Assert.Equal(TokenizedBitcoin.MaxRecordedNameChars, direct.TokenDescription.Length);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>
        /// The NFT list runs no contract's code to ask whether a plain NFT (a copy with its texts that names no feature) is a vault:
        /// only the page it shows is read.
        /// </summary>
        [Fact]
        public async Task TheNftList_RunsNoCodeForPlainNfts_BeyondThePageItShows()
        {
            LocalOwner();
            for (var i = 0; i < 20; i++)
            {
                var uid = NewUid();
                State(uid, Plain(uid));
                await Receive(Transfer(_owner, uid, Plain(uid)));
            }
            Assert.All(Copies(), c => Assert.False(KeepsNoTexts(c)));
            var decompiles = 0;
            SmartContractMain.DecompileForTests = _ => Interlocked.Increment(ref decompiles);
            string listed;
            try { listed = await new VerifiedXCore.Controllers.SCV1Controller().GetAllSmartContracts(1, false, false, ""); }
            finally { SmartContractMain.DecompileForTests = null; }

            var page = JObject.Parse(listed);
            Assert.Equal(20, (int)page["Count"]!);
            Assert.True(decompiles <= ((JArray)page["Results"]!).Count, $"{decompiles} decompiles for a page of {((JArray)page["Results"]!).Count}");
        }

        /// <summary>The NFT list reads the ids of the wallet's vault and V1 records once a request, and finds both kinds in them.</summary>
        [Fact]
        public async Task TheNftList_ReadsTheIdsOfVaultAndV1RecordsOnce()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var vault = NewUid();
            var body = VbtcTestContracts.VaultContractData(vault, "xSender", "tb1qfixture");
            State(vault, body);
            await Receive(Transfer(_owner, vault, body));
            var v1 = NewUid();
            TokenizedBitcoin.GetDb()!.Insert(new TokenizedBitcoin { SmartContractUID = v1, RBXAddress = _owner, TokenName = "v1", TokenDescription = "" });

            var ids = VerifiedXCore.Controllers.SCV1Controller.VaultRecordIds();

            Assert.Contains(vault, ids);
            Assert.Contains(v1, ids);
            Assert.Equal(2, ids.Count);
        }

        /// <summary>A V1 record an earlier build wrote with overlong texts is brought to the bound once, at the start pass.</summary>
        [Fact]
        public async Task AV1RecordWrittenLong_IsCutOnce_AtTheStartPass()
        {
            LocalOwner();
            var uid = NewUid();
            State(uid, VbtcTestContracts.BuildContractData(uid, Minter, new List<SmartContractFeatures> { V1Feature() }));
            TokenizedBitcoin.GetDb()!.Insert(new TokenizedBitcoin
            {
                SmartContractUID = uid, RBXAddress = _owner, DepositAddress = new string('d', 300_000),
                TokenName = new string('N', 300_000), TokenDescription = new string('D', 300_000), Balance = 5M, IsPublished = true,
            });

            await StartupService.UpdateSCOwnership();

            var record = Assert.Single(TokenizedBitcoin.GetDb()!.FindAll().ToList());
            Assert.Null(record.DepositAddress);
            Assert.Equal(_owner, record.RBXAddress);
            Assert.Equal(TokenizedBitcoin.MaxRecordedNameChars, record.TokenName.Length);
            Assert.Equal(TokenizedBitcoin.MaxRecordedNameChars, record.TokenDescription.Length);
            Assert.True(TokenizedBitcoin.IsBounded(record));
            Assert.Equal(5M, record.Balance); // only its texts were written
            Assert.True(record.IsPublished);
        }

        private static string EvolvingAndAssets(string uid, bool evolving, bool assets)
        {
            var features = new List<SmartContractFeatures>();
            if (evolving)
                features.Add(new() { FeatureName = FeatureName.Evolving, FeatureFeatures = JArray.FromObject(Enumerable.Range(1, 3).Select(i => new EvolvingFeature
                {
                    EvolutionState = i, Name = "state" + i, Description = "state " + i, IsDynamic = false,
                    Properties = new Dictionary<string, string> { ["color"] = "blue" + i },
                    SmartContractAsset = new SmartContractAsset { Name = "asset" + i + ".png", Location = "", AssetAuthorName = "artist", FileSize = 1000 + i, Extension = ".png" },
                })) });
            if (assets)
                features.Add(new() { FeatureName = FeatureName.MultiAsset, FeatureFeatures = JArray.FromObject(Enumerable.Range(1, 3).Select(i => new MultiAssetFeature
                {
                    AssetId = new Guid(i, 0, 0, new byte[8]), AssetAuthorName = "artist", FileName = "extra" + i + ".png", Location = "Asset Folder", Extension = ".png", FileSize = 2000 + i,
                })) });
            return VbtcTestContracts.BuildContractData(uid, Minter, features, name: "Evolving and assets");
        }

        /// <summary>
        /// The single-contract route shows a reduced copy of an evolving, a multi-asset and a combined contract as it shows the
        /// whole copy: the same contract and the same code. Only what is the copy's own may differ: its store id and whether it
        /// keeps its texts and is counted.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task TheSingleContractRoute_ShowsAReducedEvolvingOrMultiAssetCopy_AsTheWholeCopy(bool evolving, bool assets)
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            try
            {
                LocalOwner();
                var uid = NewUid();
                var body = EvolvingAndAssets(uid, evolving, assets);
                State(uid, body);
                var route = new VerifiedXCore.Controllers.SCV1Controller();

                await Receive(Transfer(_owner, uid, body));
                Assert.False(KeepsNoTexts(Assert.Single(Copies())));
                var whole = JArray.Parse(await route.GetSingleSmartContract(uid));

                SmartContractMain.SmartContractData.DeleteSmartContract(uid);
                SetReceivedBudget(1); // the same contract sent again keeps no texts
                await Receive(Transfer(_owner, uid, body));
                Assert.True(KeepsNoTexts(Assert.Single(Copies())));
                var reduced = JArray.Parse(await route.GetSingleSmartContract(uid));

                // The copy's own: its store id, whether it keeps its texts and is counted. And the asset ids, which each read of the
                // code gives anew (the code names no asset id), so two reads of one contract differ in them.
                foreach (var answer in new[] { whole, reduced })
                {
                    foreach (var own in new[] { "Id", "TextsOnChain", "ReceivedTextBytes", "KeptOnRequest" })
                        ((JObject)answer[0]["SmartContract"]!).Remove(own);
                    foreach (var assetId in answer.Descendants().OfType<JProperty>().Where(p => p.Name == "AssetId").ToList())
                        assetId.Remove();
                    // And an empty text, which the store gives back as null (its mapper keeps no empty strings).
                    foreach (var empty in answer.Descendants().OfType<JValue>().Where(v => v.Type == JTokenType.Null || (v.Type == JTokenType.String && (string?)v == "")).ToList())
                        empty.Value = "";
                }
                Assert.Equal(whole.ToString(), reduced.ToString());
                Assert.False(string.IsNullOrEmpty((string?)whole[0]["SmartContractCode"]));
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>
        /// The reader writes the same code from a copy read back from the store (its evolving and multi-asset entries an object[])
        /// as from the contract read from its code (a typed list).
        /// </summary>
        [Fact]
        public async Task TheReader_WritesTheSameCode_FromAStoredCopyAndFromARead()
        {
            LocalOwner();
            var uid = NewUid();
            var body = EvolvingAndAssets(uid, true, true);
            State(uid, body);
            await Receive(Transfer(_owner, uid, body));
            var stored = SmartContractMain.SmartContractData.GetSmartContract(uid)!;
            Assert.All(stored.Features!.Where(f => f.FeatureName is FeatureName.Evolving or FeatureName.MultiAsset), f => Assert.IsType<object[]>(f.FeatureFeatures));
            var read = SmartContractMain.ReadStored(uid, body);
            Assert.All(read.Features!.Where(f => f.FeatureName is FeatureName.Evolving or FeatureName.MultiAsset), f => Assert.IsNotType<object[]>(f.FeatureFeatures));

            var fromStored = (await SmartContractReaderService.ReadSmartContract(stored)).Item1;
            var fromRead = (await SmartContractReaderService.ReadSmartContract(read)).Item1;

            Assert.False(string.IsNullOrEmpty(fromStored));
            Assert.Equal(fromStored, fromRead);
        }

        /// <summary>The single-contract route shows a copy kept without texts as a whole copy is: its texts and its code, from the chain's contract.</summary>
        [Fact]
        public async Task TheSingleContractRoute_ShowsACopyWithoutTexts_WithTheChainsCode()
        {
            var prior = (long)typeof(SmartContractMain.SmartContractData).GetProperty("ReceivedCopiesBudgetBytes")!.GetValue(null)!;
            SetReceivedBudget(1);
            try
            {
                LocalOwner();
                var uid = NewUid();
                State(uid, Plain(uid, "the description"));
                await Receive(Transfer(_owner, uid, Plain(uid, "the description")));
                Assert.True(KeepsNoTexts(Assert.Single(Copies())));

                var shown = (JObject)JArray.Parse(await new VerifiedXCore.Controllers.SCV1Controller().GetSingleSmartContract(uid))[0];
                Assert.Equal("the description", (string)shown["SmartContract"]!["Description"]!);
                Assert.Contains("the description", (string)shown["SmartContractCode"]!);
                Assert.Equal(_owner, (string)shown["CurrentOwner"]!);
            }
            finally { SetReceivedBudget(prior); }
        }

        /// <summary>The health route names a vault's validators each once, however often its code repeats them.</summary>
        [Fact]
        public async Task TheHealthRoute_NamesEachValidatorOnce()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            State(uid, PaddedVault(uid, 6), "xSomeoneElse");
            var health = JObject.Parse(await new VerifiedXCore.Bitcoin.Controllers.VBTCController().GetContractHealth(uid));
            Assert.Equal(4, (int)health["TotalOriginalValidators"]!);
        }

        /// <summary>A vault received by transfer gets its wallet record from the chain at once, though its copy (read from the transfer's code) lacks the vault's feature.</summary>
        [Fact]
        public async Task AVaultReceivedByTransfer_GetsItsRecordAtOnce()
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var vault = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture");
            State(uid, vault);

            await Receive(Transfer(_owner, uid, vault));

            Assert.Equal("tb1qfixture", VBTCContractV2.GetContract(uid)?.DepositAddress);
        }

        // ── The source file is named by the whole id ─────────────────────────────────────────────────────────────

        [Fact]
        public async Task TwoContractsWhoseIdsShareTheirFirstPart_KeepASourceEach_AndOneGoingLeavesTheOther()
        {
            LocalOwner();
            var first = Guid.NewGuid().ToString("N");
            var (a, b) = (first + ":1790000001", first + ":1790000002");
            var controller = new VerifiedXCore.Controllers.SCV1Controller();
            foreach (var uid in new[] { a, b })
            {
                State(uid, Plain(uid, "text of " + uid));
                Assert.True((bool)JObject.Parse(await controller.AddNFTDataFromNetwork(uid))["Success"]!);
            }
            bool Written(string uid) => File.Exists(SourceFile(uid)) && new FileInfo(SourceFile(uid)).Length > 0; // written behind the save
            Assert.True(await Eventually(() => Written(a) && Written(b)));
            await Task.Delay(100);
            Assert.NotEqual(SourceFile(a), SourceFile(b));

            var state = SmartContractStateTrei.GetSmartContractState(a)!;
            state.OwnerAddress = "xSomeoneElse";
            SmartContractStateTrei.UpdateSmartContract(state);
            await StartupService.UpdateSCOwnership();

            Assert.False(File.Exists(SourceFile(a)));
            Assert.True(File.Exists(SourceFile(b)));
            Assert.Contains("text of " + b, await File.ReadAllTextAsync(SourceFile(b)));
        }

        // ── A vault whose linked id its code computes ────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("restore")]
        [InlineData("received transfer")]
        public async Task AVaultWhoseCodeComputesItsLinkedId_KeepsItsCopyAndItsRecord(string route)
        {
            Globals.PathAuditRulesHeight = 0;
            LocalOwner();
            var uid = NewUid();
            var source = Source(VbtcTestContracts.VaultContractData(uid, Minter, "tb1qfixture"));
            const string written = "   var linkedContractUID = \"\"";
            Assert.Contains(written, source);
            var grown = $"   var linkedContractUID = \"{new string('l', 1_024)}\"" + string.Concat(Enumerable.Repeat("\r\n   linkedContractUID = linkedContractUID + linkedContractUID", 9));
            var vault = Pack(source.Replace(written, grown));
            State(uid, vault);
            Assert.NotNull(VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(uid));

            if (route == "restore") await AccountData.RestoreSmartContractsForAddress(_owner);
            else await Receive(Transfer(_owner, uid, vault));

            var copy = Assert.Single(Copies());
            Assert.Equal(uid, copy.SmartContractUID);
            Assert.True(Stored(copy) <= LimitFor(vault), $"{Stored(copy)}");
            if (route == "restore") Assert.Equal("tb1qfixture", VBTCContractV2.GetContract(uid)?.DepositAddress);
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

            var (held, _) = await HeldWhile(async () => { await StartupService.UpdateSCOwnership(); return 0; });
            _out.WriteLine($"held at most {held / 1e6:N0} MB while the pass ran over {copies} copies of {2.0 * chars / 1e6:N0} MB each");
            Assert.True(held < 6L * 2 * chars, $"{held}"); // six copies' worth at most, of the 24
            Assert.Equal(copies, SmartContractMain.SmartContractData.GetSCs().Count());
        }

        /// <summary>The stores as a start finds them: closed and opened again, with nothing of them read yet.</summary>
        private static void OpenStoresAgain()
        {
            WaitForBackgroundSaves();
            DbContext.CloseDB();
            DbContext.Initialize();
        }

        /// <summary>V1 records an earlier build kept with long texts: the start pass reads them one at a time too.</summary>
        [Fact]
        public async Task TheStartPass_HoldsOneV1RecordAtATime_NotEveryRecord()
        {
            LocalOwner();
            const int records = 24, chars = 4 << 20;
            var db = TokenizedBitcoin.GetDb()!;
            for (var i = 0; i < records; i++)
            {
                var uid = NewUid();
                State(uid, Plain(uid));
                db.Insert(new TokenizedBitcoin { SmartContractUID = uid, RBXAddress = _owner, DepositAddress = "tb1qfixture", TokenName = "v1", TokenDescription = new string((char)('a' + i), chars) });
            }
            OpenStoresAgain();

            var (held, _) = await HeldWhile(async () => { await StartupService.UpdateSCOwnership(); return 0; });

            _out.WriteLine($"held at most {held / 1e6:N0} MB while the pass ran over {records} V1 records of {2.0 * chars / 1e6:N0} MB each");
            Assert.True(held < 6L * 2 * chars, $"{held}");
            Assert.Equal(records, TokenizedBitcoin.GetDb()!.Count());
            Assert.All(TokenizedBitcoin.GetDb()!.FindAll(), r => Assert.True(TokenizedBitcoin.IsBounded(r)));
        }

        /// <summary>A start pass that ends early has cut the V1 records it came past, so the next one begins with less.</summary>
        [Fact]
        public async Task AStartPassThatEndsEarly_HasCutTheV1RecordsItRead()
        {
            LocalOwner();
            var uids = Enumerable.Range(0, 3).Select(_ => NewUid()).ToList();
            foreach (var uid in uids) State(uid, Plain(uid));
            TokenizedBitcoin Long(string uid) => new() { SmartContractUID = uid, RBXAddress = _owner, DepositAddress = "tb1qfixture", TokenName = "v1", TokenDescription = new string('D', 300_000), Balance = 2M };
            TokenizedBitcoin.GetDb()!.Insert(Long(uids[0]));
            TokenizedBitcoin.GetDb()!.Insert(Long(new string('i', 200_000)));                  // under an id no contract can have
            var unread = DbContext.DB_Assets.GetCollection(DbContext.RSRV_BITCOIN_TOKENS);
            unread.Insert(new LiteDB.BsonDocument { ["_id"] = 3L, ["SmartContractUID"] = uids[1], ["Balance"] = "no number" }); // one the pass stops at
            TokenizedBitcoin.GetDb()!.Insert(Long(uids[2]));

            await Record.ExceptionAsync(() => StartupService.UpdateSCOwnership());

            var first = TokenizedBitcoin.GetDb()!.FindById(1L);
            Assert.Equal((uids[0], TokenizedBitcoin.MaxRecordedNameChars, 2M), (first.SmartContractUID, first.TokenDescription.Length, first.Balance));
            Assert.Null(TokenizedBitcoin.GetDb()!.FindById(2L));

            unread.Delete(3L);
            await StartupService.UpdateSCOwnership();
            Assert.Equal(new[] { uids[0], uids[2] }, TokenizedBitcoin.GetDb()!.FindAll().Select(r => r.SmartContractUID));
            Assert.All(TokenizedBitcoin.GetDb()!.FindAll(), r => Assert.True(TokenizedBitcoin.IsBounded(r)));
        }
    }
}
