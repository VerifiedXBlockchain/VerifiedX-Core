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
    /// code was read with the run limits (everywhere but a block below Globals.ContractRunLimitsHeight). An answer read
    /// without them is not taken by a read with them, which reads the code itself; an answer read with them serves a read
    /// without them. A failure of a read the limits stopped is never held for a read without them. A fresh node and one
    /// that read the contract before answer alike.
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
        public void AVaultAnswerReadWithRunLimits_IsTakenByEveryRead_AndOneReadWithoutIsReadOnceAgain()
        {
            var limitedFirst = NewUid();
            var body = Vault(limitedFirst);
            var vault = State(limitedFirst, body);
            Assert.True(VBTCService.IsVbtcV2Contract(vault));
            var reads = Reads(body);
            Assert.True(VBTCService.IsVbtcV2Contract(vault));
            Assert.True(InOldBlock(() => VBTCService.IsVbtcV2Contract(vault))); // a stricter read's answer serves it
            Assert.Equal(reads, Reads(body));

            var unlimitedFirst = NewUid();
            var other = Vault(unlimitedFirst);
            var otherVault = State(unlimitedFirst, other);
            Assert.True(InOldBlock(() => VBTCService.IsVbtcV2Contract(otherVault)));
            var unlimited = Reads(other);
            Assert.True(VBTCService.IsVbtcV2Contract(otherVault));
            Assert.Equal(unlimited + 1, Reads(other)); // read once with the limits ...
            Assert.True(VBTCService.IsVbtcV2Contract(otherVault));
            Assert.True(InOldBlock(() => VBTCService.IsVbtcV2Contract(otherVault)));
            Assert.Equal(unlimited + 1, Reads(other)); // ... and that answer kept for both
        }

        [Fact]
        public void AV1AnswerReadWithRunLimits_IsTakenByEveryRead_AndOneReadWithoutIsReadOnceAgain()
        {
            var limitedFirst = NewUid();
            var body = LegacyV1(limitedFirst);
            var contract = State(limitedFirst, body);
            Assert.True(VBTCService.IsVbtcV1Contract(contract));
            var reads = Reads(body);
            Assert.True(VBTCService.IsVbtcV1Contract(contract));
            Assert.True(InOldBlock(() => VBTCService.IsVbtcV1Contract(contract)));
            Assert.Equal(reads, Reads(body));

            var unlimitedFirst = NewUid();
            var other = LegacyV1(unlimitedFirst);
            var otherContract = State(unlimitedFirst, other);
            Assert.True(InOldBlock(() => VBTCService.IsVbtcV1Contract(otherContract)));
            var unlimited = Reads(other);
            Assert.True(VBTCService.IsVbtcV1Contract(otherContract));
            Assert.Equal(unlimited + 1, Reads(other));
            Assert.True(VBTCService.IsVbtcV1Contract(otherContract));
            Assert.True(InOldBlock(() => VBTCService.IsVbtcV1Contract(otherContract)));
            Assert.Equal(unlimited + 1, Reads(other));
        }

        // ── A failure the run limits made ───────────────────────────────────────────────────────────────────────

        [Fact]
        public void AFailureHeldForReadsWithRunLimits_DoesNotDecideAReadWithout()
        {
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
