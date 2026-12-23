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

        /// <summary>An ordinary contract whose code computes its description: 256 K characters, past what a copy may take.</summary>
        private static string ComputedDescription(string uid, List<SmartContractFeatures>? features = null)
        {
            var source = Source(VbtcTestContracts.BuildContractData(uid, Minter, features, description: "PLACEHOLDER"));
            const string written = "let Description = \"PLACEHOLDER\"";
            Assert.Contains(written, source);
            return Pack(source.Replace(written, Computed("Description", 8)));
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
            Assert.Equal(262_144, SmartContractMain.GenerateSmartContractInMemory(body).Description.Length);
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
        /// brings it in line, within the size of a copy: past it the copy keeps the states it has.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACatchUp_GivesAHeldCopyTheChainsEvolveStates_WithinTheSizeOfACopy(bool computed)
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
                var grown = $"  var description = \"{new string('a', 1_024)}\"" + string.Concat(Enumerable.Repeat("\r\n  description = description + description", 8));
                chain = Pack(source.Replace(written, grown));
                Assert.True(SmartContractMain.SmartContractData.StoredLength(SmartContractMain.GenerateSmartContractInMemory(chain)) > SmartContractMain.SmartContractData.MaxReadCopyBytes);
            }
            State(uid, chain);

            await BringInLine(_owner, uid);

            var copy = Assert.Single(Copies());
            var states = JsonConvert.SerializeObject(copy.Features);
            Assert.True(SmartContractMain.SmartContractData.StoredLength(copy) <= SmartContractMain.SmartContractData.MaxReadCopyBytes);
            Assert.Equal(!computed, states.Contains("second, evolved"));
            Assert.Equal(computed, states.Contains("\"second\""));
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
                SmartContractMain.SmartContractData.SaveSmartContract(copy, null);
            }
            Assert.Equal(copies, SmartContractMain.SmartContractData.GetSCs().Count());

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
