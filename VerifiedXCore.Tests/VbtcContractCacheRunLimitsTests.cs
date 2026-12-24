using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The answers VBTCService keeps for "is this a vBTC V2 contract" and "is this a legacy V1 contract" record whether the
    /// code was read with the run limits (everywhere but a block below Globals.ContractRunLimitsHeight). Code can catch what a
    /// limit does to it and run on to another answer, or fail for it, so neither kind of read takes an answer, or a failure,
    /// of the other; nor does a block take a failure of a read this node made for itself. A fresh node and one that read the
    /// contract before answer alike.
    /// </summary>
    [Collection("DbContextSequential")]
    public class VbtcContractCacheRunLimitsTests : IDisposable
    {
        private const long LimitsFrom = 2_000;
        private const long OldBlock = LimitsFrom - 1; // read with no limit on each run
        private const string Minter = "xVbtcCacheMinter";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorRunLimits = Globals.ContractRunLimitsHeight;
        private readonly long _priorPathAudit = Globals.PathAuditRulesHeight;
        private readonly long _priorRoyalty = Globals.RoyaltyRewriteRulesHeight;
        private readonly Func<long> _priorClock = VBTCService.DecompileClockMs;
        private readonly Dictionary<string, int> _reads = new(StringComparer.Ordinal);

        public VbtcContractCacheRunLimitsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vbtc_cache_runlimits_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ContractRunLimitsHeight = LimitsFrom;
            Globals.PathAuditRulesHeight = long.MaxValue; // the vault reading as before that rule: the code is run to ask
            Globals.LastBlock = new Block { Height = 1_000 };
            VBTCService.DecompileClockMs = () => 5_000_000; // failures fall within one hold
            SmartContractMain.DecompileForTests = text => { lock (_reads) _reads[text] = _reads.GetValueOrDefault(text) + 1; };
        }

        public void Dispose()
        {
            SmartContractMain.DecompileForTests = null;
            VBTCService.DecompileClockMs = _priorClock;
            Globals.ContractRunLimitsHeight = _priorRunLimits;
            Globals.PathAuditRulesHeight = _priorPathAudit;
            Globals.RoyaltyRewriteRulesHeight = _priorRoyalty;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private int Reads(string body) { lock (_reads) return _reads.GetValueOrDefault(body); }

        private static string NewUid() => Guid.NewGuid().ToString("N") + ":1790900100";

        private static SmartContractStateTrei State(string uid, string body) =>
            new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = Minter, OwnerAddress = Minter };

        private static string Vault(string uid) =>
            VbtcTestContracts.VaultContractData(uid, Minter, "bc1pvaultaddress000000000000000000000000000000000000000000");

        private static string LegacyV1(string uid) => VbtcTestContracts.BuildContractData(uid, Minter, new List<SmartContractFeatures>
        {
            new SmartContractFeatures
            {
                FeatureName = FeatureName.Tokenization,
                FeatureFeatures = JObject.FromObject(new TokenizationFeature
                {
                    AssetName = "Bitcoin", AssetTicker = "BTC", DepositAddress = "bc1qarbitermultisigdepositaddress000000000000000",
                    PublicKeyProofs = "[]", ImageBase = "default",
                }),
            },
        }, name: "vBTC Token");

        /// <summary>
        /// The body with code that builds 8 million characters: past the string limit of a run, small enough to run in full
        /// without the limits.
        /// </summary>
        private static string PastTheRunLimits(string body) => NEW29_ContractCodeTests.WithCode(body,
            "var payload = \"" + new string('x', 125) + "\"\n" + string.Concat(Enumerable.Repeat("payload = payload + payload\n", 16)));

        private static T InOldBlock<T>(Func<T> read)
        {
            using (ContractClock.ForBlock(null, OldBlock))
                return read();
        }

        // ── An answer read without the run limits ──────────────────────────────────────────────────────────────

        [Fact]
        public void AVaultAnswerReadWithoutRunLimits_IsNotTakenByAReadWithThem()
        {
            var uid = NewUid();
            var body = PastTheRunLimits(Vault(uid));
            var vault = State(uid, body);

            Assert.True(InOldBlock(() => VBTCService.IsVbtcV2Contract(vault))); // runs in full without the limits
            var unlimited = Reads(body);

            // With the limits the code is read again, and stops: not a vault, as on a node that never read it.
            Assert.False(VBTCService.IsVbtcV2Contract(vault));
            Assert.True(Reads(body) > unlimited, "a read with the run limits reads the code itself");

            // The old block still gets its own answer.
            Assert.True(InOldBlock(() => VBTCService.IsVbtcV2Contract(vault)));
        }

        [Fact]
        public void AV1AnswerReadWithoutRunLimits_IsNotTakenByAReadWithThem()
        {
            var uid = NewUid();
            var body = PastTheRunLimits(LegacyV1(uid));
            var contract = State(uid, body);

            Assert.True(InOldBlock(() => VBTCService.IsVbtcV1Contract(contract)));
            var unlimited = Reads(body);

            Assert.False(VBTCService.IsVbtcV1Contract(contract));
            Assert.True(Reads(body) > unlimited, "a read with the run limits reads the code itself");
            Assert.True(InOldBlock(() => VBTCService.IsVbtcV1Contract(contract)));
        }

        // ── Which answers are taken ─────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void AContractIsReadOnceWithRunLimitsAndOnceWithout_ForEachCheck()
        {
            var (vaultUid, legacyUid) = (NewUid(), NewUid());
            foreach (var (contract, check) in new (SmartContractStateTrei, Func<SmartContractStateTrei?, bool>)[]
                { (State(vaultUid, Vault(vaultUid)), VBTCService.IsVbtcV2Contract), (State(legacyUid, LegacyV1(legacyUid)), VBTCService.IsVbtcV1Contract) })
                for (var i = 0; i < 3; i++)
                {
                    Assert.True(check(contract));
                    Assert.Equal(i == 0 ? 1 : 2, Reads(contract.ContractData));
                    Assert.True(InOldBlock(() => check(contract)));
                    Assert.Equal(2, Reads(contract.ContractData));
                }
        }

        // ── What the run limits made ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The contract in <paramref name="body"/>, whose code makes a text longer than a run may and catches the fault of that: it then lists
        /// no features, or with <paramref name="fails"/> fails for another reason. Without the limits it reads as it says.
        /// </summary>
        internal static string CatchingTheTextLimit(string body, bool fails) => CatchingTheTextLimit(body, fails, "GetNFTFeatures", "");

        /// <summary>As above, but it is <paramref name="function"/> that then returns something else: <paramref name="instead"/>.</summary>
        private static string CatchingTheTextLimit(string body, bool fails, string function, string instead)
        {
            var source = NEW29_ContractCodeTests.Source(body);
            var id = new System.Text.RegularExpressions.Regex(@"function GetNFTId\(\)[^{]*\{").Match(source);
            var other = new System.Text.RegularExpressions.Regex(@"function " + function + @"\(\)[^{]*\{").Match(source);
            Assert.True(id.Success && other.Success && id.Index < other.Index);
            return NEW29_ContractCodeTests.Body(source
                .Insert(other.Index + other.Length, "\nif within == 1 { return \"" + instead + "\" }\n")
                .Insert(id.Index + id.Length, "\ngetTokenDetails(Heavy(), \"T\", 2, 1, false, false, \"0\", \"0\")\n" + (fails ? "var q = 1 / (1 - within)\n" : ""))
                .Insert(id.Index, "var Long = \"x\"\n" + string.Concat(Enumerable.Repeat("Long = Long + Long\n", 21))
                    + "var within = 0\nfunction Heavy() : string {\nwithin = 1\nlet longer = Long + Long + Long\nwithin = 0\nreturn \"T\" }\n"));
        }

        /// <summary>
        /// Whether a contract is a vault, whether it is a V1 contract and what royalty it has: asked of the same code with the run limits and
        /// without, each read gets its own answer, whichever came first and however often it was asked.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void WhatTheRunLimitsMakeOfCode_DoesNotDecideAReadWithout_NorTheOtherWay(bool fails, bool oldBlockFirst)
        {
            Globals.RoyaltyRewriteRulesHeight = 1;
            var (vaultUid, legacyUid, royaltyUid) = (NewUid(), NewUid(), NewUid());
            var vault = State(vaultUid, CatchingTheTextLimit(Vault(vaultUid), fails));
            var legacy = State(legacyUid, CatchingTheTextLimit(LegacyV1(legacyUid), fails));
            SmartContractStateTrei.SaveSmartContract(State(royaltyUid, CatchingTheTextLimit(VbtcTestContracts.BuildContractData(royaltyUid, Minter, new List<SmartContractFeatures>
            {
                new() { FeatureName = FeatureName.Royalty, FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = Minter }) },
            }), fails)));
            var withoutRoyalty = new Transaction
            {
                TransactionType = TransactionType.NFT_TX, FromAddress = Minter, ToAddress = Minter,
                Data = Newtonsoft.Json.JsonConvert.SerializeObject(new[] { new { Function = "Evolve()", ContractUID = royaltyUid, Data = VbtcTestContracts.BuildContractData(royaltyUid, Minter, null) } }),
            };

            for (var i = 0; i < 8; i++) // each four times: a failure is held on the third
                if (i % 2 == (oldBlockFirst ? 0 : 1))
                {
                    Assert.True(InOldBlock(() => VBTCService.IsVbtcV2Contract(vault)));
                    Assert.True(InOldBlock(() => VBTCService.IsVbtcV1Contract(legacy)));
                    Assert.Contains("cannot be changed", InOldBlock(() => LedgerIntegrityRules.RoyaltyUnchangedByRewrite(withoutRoyalty, OldBlock)));
                }
                else
                {
                    Assert.False(VBTCService.IsVbtcV2Contract(vault));
                    Assert.False(VBTCService.IsVbtcV1Contract(legacy));
                    Assert.Null(LedgerIntegrityRules.RoyaltyUnchangedByRewrite(withoutRoyalty, LimitsFrom));
                }
        }

        /// <summary>What a vault's code says of the vault is kept apart too: here whether it is self-custodial.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void WhatTheRunLimitsMakeOfAVault_IsNotTakenByAReadWithout_NorTheOtherWay(bool oldBlockFirst)
        {
            Globals.PathAuditRulesHeight = 1;
            var uid = NewUid();
            var vault = State(uid, CatchingTheTextLimit(Vault(uid), fails: false, "GetIsStC", "true"));
            for (var i = 0; i < 4; i++)
                if (i % 2 == (oldBlockFirst ? 0 : 1))
                    Assert.False(InOldBlock(() => VBTCService.ResolveContractIsS3C(uid, vault)));
                else
                    Assert.True(VBTCService.ResolveContractIsS3C(uid, vault));
        }

        /// <summary>
        /// A read this node makes for itself, for an API request say, can fail for this node's own reasons. Held for a while, it
        /// answers this node alone: a block reads the contract, with the same limits or without.
        /// </summary>
        [Theory]
        [InlineData(OldBlock)]
        [InlineData(LimitsFrom)]
        public void AFailureOfANodesOwnRead_IsNotTakenByABlock(long height)
        {
            var (vaultUid, legacyUid) = (NewUid(), NewUid());
            var (vault, legacy) = (State(vaultUid, Vault(vaultUid)), State(legacyUid, LegacyV1(legacyUid)));
            var count = SmartContractMain.DecompileForTests;
            var asked = 0;
            SmartContractMain.DecompileForTests = _ => { asked++; throw new InvalidOperationException("this node's"); };
            for (var i = 0; i < 4; i++)
                Assert.False(VBTCService.IsVbtcV2Contract(vault) || VBTCService.IsVbtcV1Contract(legacy));
            Assert.Equal(6, asked); // held from the third on, for this node's own reads
            SmartContractMain.DecompileForTests = count;

            using (ContractClock.ForBlock(null, height))
                Assert.True(VBTCService.IsVbtcV2Contract(vault) && VBTCService.IsVbtcV1Contract(legacy));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AFailureHeldForReadsWithRunLimits_DoesNotDecideAReadWithout(bool inBlocks)
        {
            using var limited = inBlocks ? ContractClock.ForBlock(null, LimitsFrom) : null; // or this node's own reads
            var uid = NewUid();
            var body = PastTheRunLimits(Vault(uid));
            var vault = State(uid, body);
            for (var i = 0; i < 3; i++)
                Assert.False(VBTCService.IsVbtcV2Contract(vault)); // stopped by the limits three times: now held
            var reads = Reads(body);
            Assert.False(VBTCService.IsVbtcV2Contract(vault));
            Assert.Equal(reads, Reads(body)); // held for reads with the limits

            Assert.True(InOldBlock(() => VBTCService.IsVbtcV2Contract(vault))); // read in full, as a fresh node reads it

            var v1Uid = NewUid();
            var v1 = State(v1Uid, PastTheRunLimits(LegacyV1(v1Uid)));
            for (var i = 0; i < 3; i++)
                Assert.False(VBTCService.IsVbtcV1Contract(v1));
            Assert.True(InOldBlock(() => VBTCService.IsVbtcV1Contract(v1)));
        }
    }
}
